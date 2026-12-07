namespace Poe.Memory;

public sealed partial class ProjectMemory
{
    bool noteControlsBound;
    // SQLite commits the attached control DB and main content DB using the same super-journal.
    // Controls contain only note IDs, version floors, retention days and retirement, never the excerpt or source.
    internal void BindNoteControls(string controlPath)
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
        }
        using var tx = db.BeginTransaction();
        cmd.Transaction = tx;
        const long controlApplicationId = 0x504d4331; // PMC1
        long owner = Number("PRAGMA ctl.application_id");
        long version = Number("PRAGMA ctl.user_version");
        var authorityPath = Path.GetFullPath(controlPath);
        cmd.Parameters.AddWithValue("$authority", authorityPath);
        bool bound = Number("SELECT EXISTS(SELECT 1 FROM main.sqlite_schema WHERE name='host_binding')") == 1;
        if (!bound && owner == 0 && version == 0 && Number("SELECT count(*) FROM ctl.sqlite_schema") == 0 &&
            Number("SELECT EXISTS(SELECT 1 FROM heads UNION ALL SELECT 1 FROM notes UNION ALL SELECT 1 FROM retired)") == 0)
        {
            Exec($"""
                CREATE TABLE main.host_binding(singleton INTEGER PRIMARY KEY CHECK(singleton=1), lineage BLOB NOT NULL,
                    generation INTEGER NOT NULL, authority_path TEXT NOT NULL) STRICT;
                INSERT INTO main.host_binding VALUES(1,randomblob(16),0,$authority);
                PRAGMA ctl.application_id={controlApplicationId};
                PRAGMA ctl.user_version=1;
                CREATE TABLE ctl.note_authority(singleton INTEGER PRIMARY KEY CHECK(singleton=1), lineage BLOB NOT NULL, generation INTEGER NOT NULL) STRICT;
                INSERT INTO ctl.note_authority SELECT singleton,lineage,generation FROM main.host_binding;
                CREATE TABLE ctl.note_controls(id TEXT PRIMARY KEY, version INTEGER NOT NULL, retain INTEGER NOT NULL, retired INTEGER NOT NULL CHECK(retired IN (0,1))) STRICT;
                """);
        }
        else if (!bound || owner != controlApplicationId || version != 1 ||
            Number("""
                SELECT count(*) FROM main.host_binding m JOIN ctl.note_authority a ON a.singleton=m.singleton
                WHERE m.singleton=1 AND m.lineage=a.lineage AND m.generation<=a.generation
                """) != 1)
            throw new InvalidOperationException("Missing, unrelated or stale project memory control store");

        cmd.CommandText = "SELECT authority_path FROM main.host_binding WHERE singleton=1";
        if (!string.Equals(cmd.ExecuteScalar() as string, authorityPath,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InvalidOperationException("Use the enrolled independent project memory control path");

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
            UPDATE main.host_binding SET generation=(SELECT generation FROM ctl.note_authority);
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
            INSERT INTO note_controls VALUES(NEW.id,NEW.version,NEW.retain,0);
            """ + advance);
        Exec("""
            CREATE TEMP TRIGGER control_update AFTER UPDATE ON main.notes BEGIN
            UPDATE note_controls SET version=NEW.version,retain=NEW.retain WHERE id=OLD.id AND version=OLD.version AND retired=0 AND NEW.version=OLD.version+1;
            SELECT CASE WHEN changes()<>1 THEN RAISE(ABORT,'Stale note control') END;
            """ + advance);
        Exec("""
            CREATE TEMP TRIGGER control_delete AFTER DELETE ON main.notes BEGIN
            UPDATE note_controls SET retired=1 WHERE id=OLD.id AND version=OLD.version AND retired=0;
            SELECT CASE WHEN changes()<>1 THEN RAISE(ABORT,'Stale note control') END;
            """ + advance);
        tx.Commit();
        noteControlsBound = true;
    }

    // A backup can predate an entire note or its current version. Its approved retention day lives
    // independently of that local row. Retiring it here commits the authority and local tombstone together.
    void ExpireAbsentNotes(Microsoft.Data.Sqlite.SqliteTransaction tx, int today)
    {
        using var cmd = Command("""
            INSERT OR IGNORE INTO main.retired SELECT id FROM ctl.note_controls WHERE retired=0 AND retain<=$day;
            UPDATE ctl.note_controls SET retired=1 WHERE retired=0 AND retain<=$day;
            """, ("$day", today));
        cmd.Transaction = tx;
        if (cmd.ExecuteNonQuery() == 0) return;
        cmd.CommandText = """
            UPDATE ctl.note_authority SET generation=generation+1 WHERE singleton=1;
            UPDATE main.host_binding SET generation=(SELECT generation FROM ctl.note_authority) WHERE singleton=1;
            """;
        cmd.Parameters.Clear();
        cmd.ExecuteNonQuery();
    }
}
