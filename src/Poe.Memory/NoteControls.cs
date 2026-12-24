namespace Poe.Memory;

public sealed partial class ProjectMemory
{
    bool noteControlsBound;
    // SQLite commits the attached control DB and main content DB using the same super-journal.
    // The control store holds note versions, retention and deletion authority. Excerpts stay in the content file.
    // Returns true when both local files carry the abandonment receipt for this pending reservation.
    internal bool BindNoteControls(string controlPath, Guid lineage, long generation, Guid? reservationId, bool pending,
        long? predecessorGeneration, Guid? predecessorReservationId, Guid? abandonmentId)
    {
        using var attach = Command("ATTACH DATABASE $path AS ctl", ("$path", controlPath));
        attach.ExecuteNonQuery();
        using var cmd = db.CreateCommand();
        long Number(string sql)
        {
            cmd.CommandText = sql;
            return (long)cmd.ExecuteScalar()!;
        }
        void Exec(string sql)
        {
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }
        foreach (var schema in new[] { "main", "ctl" })
        {
            // WAL and MEMORY do not provide cross-file crash atomicity. Use rollback journals with durable deletion.
            cmd.CommandText = $"PRAGMA {schema}.journal_mode";
            if (!Equals(cmd.ExecuteScalar(), "delete")) throw new InvalidOperationException("Rollback journal required for note controls");
            Exec($"PRAGMA {schema}.synchronous=EXTRA");
            if (Number($"PRAGMA {schema}.synchronous") != 3) throw new InvalidOperationException("Durable note controls required");
            // An attached file takes this setting from the main one (ProjectMemory.OverwriteFreed).
            if (Number($"PRAGMA {schema}.secure_delete") != 1) throw new InvalidOperationException("Project memory requires SQLite secure_delete");
        }
        using var tx = db.BeginTransaction();
        cmd.Transaction = tx;
        const long controlApplicationId = 0x504d4331; // PMC1
        long owner = Number("PRAGMA ctl.application_id");
        long version = Number("PRAGMA ctl.user_version");
        var authorityPath = Path.GetFullPath(controlPath);
        cmd.Parameters.AddWithValue("$authority", authorityPath);
        cmd.Parameters.AddWithValue("$lineage", lineage.ToByteArray());
        cmd.Parameters.AddWithValue("$generation", generation);
        cmd.Parameters.AddWithValue("$reservation", (object?)reservationId?.ToByteArray() ?? DBNull.Value);
        bool bound = Number("SELECT EXISTS(SELECT 1 FROM main.sqlite_schema WHERE name='host_binding')") == 1;
        if (!bound && generation == 0 && owner == 0 && version == 0 && Number("SELECT count(*) FROM ctl.sqlite_schema") == 0 &&
            Number("SELECT EXISTS(SELECT 1 FROM heads UNION ALL SELECT 1 FROM notes UNION ALL SELECT 1 FROM retired)") == 0)
        {
            Exec($"""
                CREATE TABLE main.host_binding(singleton INTEGER PRIMARY KEY CHECK(singleton=1), lineage BLOB NOT NULL,
                    generation INTEGER NOT NULL, authority_path TEXT NOT NULL) STRICT;
                INSERT INTO main.host_binding VALUES(1,$lineage,0,$authority);
                PRAGMA ctl.application_id={controlApplicationId};
                PRAGMA ctl.user_version=2;
                CREATE TABLE ctl.note_authority(singleton INTEGER PRIMARY KEY CHECK(singleton=1), lineage BLOB NOT NULL, generation INTEGER NOT NULL) STRICT;
                INSERT INTO ctl.note_authority SELECT singleton,lineage,generation FROM main.host_binding;
                CREATE TABLE ctl.note_controls(id TEXT PRIMARY KEY, version INTEGER NOT NULL, retain INTEGER NOT NULL,
                    retired INTEGER NOT NULL CHECK(retired IN (0,1)), project TEXT, clearance INTEGER) STRICT;
                """);
        }
        else if (!bound || owner != controlApplicationId || version is not (1 or 2 or 3 or 4) ||
            Number("""
                SELECT count(*) FROM main.host_binding m JOIN ctl.note_authority a ON a.singleton=m.singleton
                WHERE m.singleton=1 AND m.lineage=a.lineage AND m.generation<=a.generation
                """) != 1)
            throw new InvalidOperationException("Missing, unrelated or stale project memory control store");

        // A committed content-only backup can predate reservation IDs. A pending write needs
        // matching receipts in both SQLite files before the external CAS can be finalized.
        if (Number("SELECT count(*) FROM main.pragma_table_info('host_binding') WHERE name='reservation'") == 0)
            Exec("ALTER TABLE main.host_binding ADD COLUMN reservation BLOB");
        if (Number("PRAGMA ctl.user_version") < 3)
            Exec("ALTER TABLE ctl.note_authority ADD COLUMN reservation BLOB");
        bool abandoning = false;
        if (pending && predecessorGeneration is long predecessor && abandonmentId is Guid abandoned)
        {
            // The attached files are locked together by this transaction. A foreign clone with the
            // proposed write and a clone with the predecessor must never reach the same terminal receipt.
            cmd.Parameters.AddWithValue("$previous", predecessor);
            cmd.Parameters.AddWithValue("$previousId", (object?)predecessorReservationId?.ToByteArray() ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$abandoned", abandoned.ToByteArray());
            if (Number("""
                SELECT count(*) FROM main.host_binding m JOIN ctl.note_authority a ON a.singleton=m.singleton
                WHERE m.singleton=1 AND m.generation=$previous AND a.generation=$previous
                  AND m.reservation IS $previousId AND a.reservation IS $previousId
                """) == 1)
            {
                Exec("""
                    UPDATE main.host_binding SET generation=$generation,reservation=$abandoned WHERE singleton=1;
                    UPDATE ctl.note_authority SET generation=$generation,reservation=$abandoned WHERE singleton=1;
                    """);
            }
            // Also handles a crash after committing these metadata changes but before the external CAS.
            abandoning = Number("SELECT count(*) FROM ctl.note_authority WHERE singleton=1 AND reservation IS $abandoned") == 1;
            if (abandoning) cmd.Parameters["$reservation"].Value = abandoned.ToByteArray();
        }
        if (Number("SELECT count(*) FROM ctl.note_authority WHERE singleton=1 AND lineage=$lineage AND generation=$generation AND reservation IS $reservation") != 1 ||
            Number("SELECT count(*) FROM main.host_binding WHERE generation=$generation AND reservation IS NOT $reservation") != 0 ||
            (pending && Number("SELECT count(*) FROM main.host_binding WHERE generation=$generation AND reservation IS $reservation") != 1))
            throw new InvalidOperationException("Project memory does not match the independent host checkpoint");

        cmd.CommandText = "SELECT authority_path FROM main.host_binding WHERE singleton=1";
        if (!string.Equals(cmd.ExecuteScalar() as string, authorityPath,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InvalidOperationException("Use the enrolled independent project memory control path");

        // A v1 control store lacked deletion scope. Only an exactly current local revision can
        // attest it during migration. Missing scope stays unknown until that version is recovered.
        if (Number("PRAGMA ctl.user_version") == 1)
            Exec("""
                ALTER TABLE ctl.note_controls ADD COLUMN project TEXT;
                ALTER TABLE ctl.note_controls ADD COLUMN clearance INTEGER;
                PRAGMA ctl.user_version=2;
                """);
        if (Number("PRAGMA ctl.user_version") < 4)
            Exec("""
                ALTER TABLE ctl.note_authority ADD COLUMN swept_day INTEGER CHECK(swept_day BETWEEN 0 AND 3652058);
                PRAGMA ctl.user_version=4;
                """);
        cmd.CommandText = "SELECT swept_day FROM ctl.note_authority WHERE singleton=1";
        if (cmd.ExecuteScalar() is long day)
        {
            HostDay = DateOnly.FromDayNumber(checked((int)day));
            if (utcDay() < HostDay) throw new InvalidOperationException("Trusted clock precedes the last project memory retention sweep");
        }
        Exec("""
            UPDATE ctl.note_controls AS c SET (project,clearance)=(n.project,n.clearance) FROM main.notes AS n
            WHERE c.id=n.id AND c.version=n.version AND c.retired=0 AND c.project IS NULL;
            """);

        // A binding is initialized only for an empty, unclaimed pair. A missing head in a populated store
        // is corruption or the wrong copy. Never seed controls from an old backup.
        if (Number("""
            SELECT EXISTS(
                SELECT 1 FROM main.notes n LEFT JOIN ctl.note_controls c ON c.id=n.id WHERE c.id IS NULL OR c.version<n.version
                UNION ALL SELECT 1 FROM main.retired r LEFT JOIN ctl.note_controls c ON c.id=r.id WHERE c.id IS NULL OR c.retired=0)
            """) != 0) throw new InvalidOperationException("Incomplete project memory note controls");
        Exec("""
            DELETE FROM main.notes WHERE EXISTS(SELECT 1 FROM ctl.note_controls c
                WHERE c.id=notes.id AND (c.retired=1 OR c.version>notes.version));
            INSERT OR IGNORE INTO main.retired SELECT id FROM ctl.note_controls WHERE retired=1;
            UPDATE main.host_binding SET generation=(SELECT generation FROM ctl.note_authority),reservation=(SELECT reservation FROM ctl.note_authority);
            """);

        // Install after reconciliation. Pruning stale local data must never retire a newer authoritative note.
        const string advance = """
            UPDATE note_authority SET generation=generation+1 WHERE singleton=1;
            UPDATE host_binding SET generation=(SELECT generation FROM note_authority) WHERE singleton=1;
            END;
            """;
        // After restoring an old content file, an ID may live only in the authority. Only a fresh ID may
        // be inserted. RAISE(IGNORE) reports zero changed rows to Promote's normal stale-version check.
        Exec("""
            CREATE TEMP TRIGGER control_missing_content BEFORE INSERT ON main.notes
            WHEN NOT EXISTS(SELECT 1 FROM main.notes WHERE id=NEW.id) AND EXISTS(SELECT 1 FROM ctl.note_controls WHERE id=NEW.id)
            BEGIN SELECT RAISE(IGNORE); END;
            """);
        Exec("""
            CREATE TEMP TRIGGER control_insert AFTER INSERT ON main.notes BEGIN
            INSERT INTO note_controls(id,version,retain,retired,project,clearance) VALUES(NEW.id,NEW.version,NEW.retain,0,NEW.project,NEW.clearance);
            """ + advance);
        Exec("""
            CREATE TEMP TRIGGER control_update AFTER UPDATE ON main.notes BEGIN
            UPDATE note_controls SET version=NEW.version,retain=NEW.retain,project=NEW.project,clearance=NEW.clearance WHERE id=OLD.id AND version=OLD.version AND retired=0 AND NEW.version=OLD.version+1;
            SELECT CASE WHEN changes()<>1 THEN RAISE(ABORT,'Stale note control') END;
            """ + advance);
        Exec("""
            CREATE TEMP TRIGGER control_delete AFTER DELETE ON main.notes BEGIN
            UPDATE note_controls SET retired=1,project=NULL,clearance=NULL WHERE id=OLD.id AND version=OLD.version AND retired=0;
            SELECT CASE WHEN changes()<>1 THEN RAISE(ABORT,'Stale note control') END;
            """ + advance);
        tx.Commit();
        RecordForgetting();
        // SQLite rolled this change back, but the text of its note can still be in a free page that it had reused.
        if (abandoning) { using var owe = Command("UPDATE main.wipe SET owed=1"); owe.ExecuteNonQuery(); }
        noteControlsBound = true;
        return abandoning;
    }

    internal Func<long, bool, Guid?>? BeforeControlCommit { private get; set; }

    void CommitNotes(Microsoft.Data.Sqlite.SqliteTransaction tx, bool allowUnchanged = false)
    {
        if (noteControlsBound)
        {
            var fence = BeforeControlCommit ?? throw new InvalidOperationException("Host checkpoint required");
            using var cmd = Command("SELECT generation FROM ctl.note_authority WHERE singleton=1");
            cmd.Transaction = tx;
            if (fence((long)cmd.ExecuteScalar()!, allowUnchanged) is Guid reservation)
            {
                cmd.CommandText = """
                    UPDATE main.host_binding SET reservation=$id WHERE singleton=1;
                    UPDATE ctl.note_authority SET reservation=$id WHERE singleton=1;
                    """;
                cmd.Parameters.AddWithValue("$id", reservation.ToByteArray());
                cmd.ExecuteNonQuery();
            }
        }
        tx.Commit();
        // ProjectMemoryHost wipes after it has published the checkpoint, and never inside a turn.
        if (!noteControlsBound) Wipe();
    }

    // Recovery can retire a missing excerpt only with the same project, version and clearance
    // evidence an ordinary delete would require. A caller cannot re-create it at version one.
    bool RetireAbsentNote(Microsoft.Data.Sqlite.SqliteTransaction tx, Guid id, long version, Session actor)
    {
        using var cmd = Command("""
            UPDATE ctl.note_controls SET retired=1,project=NULL,clearance=NULL
            WHERE id=$id AND version=$version AND retired=0 AND project=$project AND clearance<=$clearance
              AND NOT EXISTS(SELECT 1 FROM main.notes WHERE id=$id);
            """, ("$id", id.ToString()), ("$version", version), ("$project", actor.Project.ToString()), ("$clearance", (int)actor.Clearance));
        cmd.Transaction = tx;
        if (cmd.ExecuteNonQuery() != 1) return false;
        AdvanceControlGeneration(tx);
        return true;
    }

    // A backup can predate an entire note or its current version. Its approved retention day lives
    // independently of that local row. Retiring it here commits the authority and local tombstone together.
    void ExpireAbsentNotes(Microsoft.Data.Sqlite.SqliteTransaction tx, int today)
    {
        using var cmd = Command("""
            INSERT OR IGNORE INTO main.retired SELECT id FROM ctl.note_controls WHERE retired=0 AND retain<=$day;
            UPDATE ctl.note_controls SET retired=1,project=NULL,clearance=NULL WHERE retired=0 AND retain<=$day;
            """, ("$day", today));
        cmd.Transaction = tx;
        if (cmd.ExecuteNonQuery() == 0) return;
        AdvanceControlGeneration(tx);
    }

    // The same external reservation protects all retirements and the UTC day that authorized them.
    // A pristine generation-zero store contains no notes and can record its first day on enrollment.
    void RecordSweptDay(Microsoft.Data.Sqlite.SqliteTransaction tx, int day, long verifiedGeneration, bool claimGenesis)
    {
        using var cmd = Command("UPDATE ctl.note_authority SET swept_day=$day WHERE singleton=1 AND (swept_day IS NULL OR swept_day<$day)",
            ("$day", day));
        cmd.Transaction = tx;
        int changed = cmd.ExecuteNonQuery();
        // Enrolled startup spends generation zero once, even if a previous host already swept today.
        if (!claimGenesis && (changed == 0 || (HostDay is null && verifiedGeneration == 0))) return;
        cmd.CommandText = "SELECT generation FROM ctl.note_authority WHERE singleton=1";
        if ((long)cmd.ExecuteScalar()! == verifiedGeneration) AdvanceControlGeneration(tx);
    }

    void AdvanceControlGeneration(Microsoft.Data.Sqlite.SqliteTransaction tx)
    {
        using var cmd = Command("""
            UPDATE ctl.note_authority SET generation=generation+1 WHERE singleton=1;
            UPDATE main.host_binding SET generation=(SELECT generation FROM ctl.note_authority) WHERE singleton=1;
            """);
        cmd.Transaction = tx;
        cmd.ExecuteNonQuery();
    }
}
