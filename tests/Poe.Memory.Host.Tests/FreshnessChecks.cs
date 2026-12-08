using Poe.Contracts;
using Poe.Memory.Host;

internal static class FreshnessChecks
{
    const string Content = "project-memory.sqlite";
    const string Controls = "project-memory-control.sqlite";

    static void Refuses(Action action, Action<bool, string> check, string name)
    {
        try { action(); }
        catch (InvalidOperationException) { check(true, name); return; }
        throw new Exception("FAIL " + name);
    }

    static void ReplaceClosed(string source, string target)
    {
        foreach (var file in Directory.GetFiles(target)) File.Delete(file);
        RestoreControls.CopyClosed(source, target);
    }

    static long Sql(string path, string file, string statement)
    {
        using var db = RestoreControls.Open(path, file);
        using var command = db.CreateCommand();
        command.CommandText = statement;
        return Convert.ToInt64(command.ExecuteScalar());
    }

    internal static void Run(Action<bool, string> check)
    {
        foreach (var narrow in new[] { false, true })
        {
            using var live = new Fixture();
            using var saved = new Fixture();
            var original = live.Freshness.Current!;
            using (var h = live.Start(live.Source)) live.Publish(h, live.Candidate);
            check(live.Freshness.Current is { Generation: 1, Phase: MemoryCheckpointPhase.Committed, ReservationId: not null } first && first.Lineage == original.Lineage, "promotion publishes its committed generation");
            RestoreControls.CopyClosed(live.DirectoryPath, saved.DirectoryPath);
            RestoreControls.CopyClosed(live.ControlDirectory, saved.ControlDirectory);
            using (var h = live.Start(live.Source))
            {
                if (narrow) live.Publish(h, live.Candidate with { ExpectedVersion = 1, ProjectWide = false });
                else h.Delete(live.Session, live.Candidate.Note, 1);
            }
            check(live.Freshness.Current is { Generation: 2, Phase: MemoryCheckpointPhase.Committed, ReservationId: not null } second && second.Lineage == original.Lineage, "restriction publishes its committed generation");
            ReplaceClosed(saved.DirectoryPath, live.DirectoryPath);
            ReplaceClosed(saved.ControlDirectory, live.ControlDirectory);
            var operation = narrow ? "narrowing" : "deletion";
            Refuses(() => live.Start(live.Source).Dispose(), check,
                "paired rollback to the enrolled paths refuses before serving after " + operation);
        }

        using (var f = new Fixture())
        {
            var expected = f.Freshness.Current!;
            f.Freshness.Current = null;
            Refuses(() => f.Start().Dispose(), check, "startup needs external freshness even for first enrollment");
            f.Freshness.Current = expected;
            using (var h = f.Start(f.Source)) f.Publish(h, f.Candidate);
            var enrolled = f.Freshness.Current!;
            f.Freshness.Current = enrolled with { Lineage = Guid.NewGuid() };
            Refuses(() => f.Start(f.Source).Dispose(), check, "matching files and generation cannot substitute for the external lineage");
            f.Freshness.Current = null;
            Refuses(() => f.Start(f.Source).Dispose(), check, "missing external evidence cannot certify an existing store");
        }

        using (var f = new Fixture())
        {
            using var h = f.Start(f.Source);
            f.Freshness.DropAdvance = true;
            Refuses(() => f.Publish(h, f.Candidate), check, "a lost acknowledgement is detected before returning success");
            Refuses(() => f.Recall(h), check, "unconfirmed freshness stops recall on the existing handle");
            f.Freshness.DropAdvance = false;
            using var verified = f.Start(f.Source);
            check(verified.Export(f.Session).Length == 0 && f.Freshness.Current!.Generation == 0,
                "failed reservation read-back rolls SQLite back before it can get ahead of the witness");
        }

        foreach (bool empty in new[] { false, true })
        {
            using var f = new Fixture();
            using (var h = f.Start(f.Source)) f.Publish(h, f.Candidate);
            // Keep the trusted witness at exactly the content's current generation: only the missing
            // control file can cause refusal. Reconstructing the rows from the content would pass freshness.
            var path = Path.Combine(f.ControlDirectory, Controls);
            if (empty) File.WriteAllBytes(path, []); else File.Delete(path);
            Refuses(() => f.Start(f.Source).Dispose(), check, empty
                ? "a zero-length control file at its enrolled path refuses startup"
                : "a missing control file at its enrolled path refuses startup");
        }

        using (var f = new Fixture())
        {
            using (var h = f.Start(f.Source))
            {
                f.Freshness.UnavailableOnAdvance = true;
                try { f.Publish(h, f.Candidate); throw new Exception("Fixture unexpectedly acknowledged promotion"); }
                catch (IOException) { check(true, "a failed witness update cannot acknowledge a committed promotion"); }
                Refuses(() => f.Recall(h), check, "witness failure closes the running host");
            }
            f.Freshness.UnavailableOnAdvance = false;
            using var recovered = f.Start(f.Source);
            check(recovered.Export(f.Session).Length == 0, "a rejected checkpoint rolls back the local write and can be retried");
        }
        using (var f = new Fixture())
        {
            using (var h = f.Start(f.Source))
            {
                f.Freshness.LoseReply = true;
                try { f.Publish(h, f.Candidate); throw new Exception("Lost witness response was accepted"); }
                catch (IOException) { check(true, "an ambiguous witness reservation refuses the mutation"); }
            }
            f.Freshness.LoseReply = false;
            var pending = f.Freshness.Current!;
            check(pending.Phase == MemoryCheckpointPhase.Pending && pending.PredecessorGeneration == 0 &&
                pending.PredecessorReservationId is null, "lost reservation reply retains the exact genesis predecessor");
            f.Freshness.FailFinalize = true;
            RetentionLifecycle.Refuses<IOException>(() => f.Start(f.Source).Dispose(), check,
                "unavailable witness withholds startup after the abandonment receipts have committed locally");
            check(f.Freshness.Current == pending, "failed abandonment acknowledgment leaves the reservation pending");
            f.Freshness.FailFinalize = false;
            using var recovered = f.Start(f.Source);
            check(recovered.Export(f.Session).Length == 0 && f.Freshness.Current == pending.Abandoned(),
                "restart finalizes the distinct abandonment receipt without promoting unacknowledged data");
            f.Publish(recovered, f.Candidate);
            check(recovered.Export(f.Session).Length == 1 && f.Freshness.Current!.Generation > pending.Generation,
                "a fresh promotion after abandonment uses a later generation");
        }

        using (var live = new Fixture())
        using (var earlier = new Fixture())
        {
            using (live.Start(live.Source)) { }
            RestoreControls.CopyClosed(live.DirectoryPath, earlier.DirectoryPath);
            using (var h = live.Start(live.Source)) live.Publish(h, live.Candidate);
            var owner = live.Owner;
            using (var restored = ProjectMemoryHost.Start(true, earlier.DirectoryPath, live.ControlDirectory,
                () => [live.Source], live, live.Freshness, live.Clock)!)
            {
                void Delete() => restored.Delete(live.Session, live.Candidate.Note, 1);
                live.Owner = owner with { Clearance = Classification.NonSensitive };
                Refuses(Delete, check, "authority-only deletion enforces the note clearance");
                live.Owner = owner with { Room = owner.Room with { ProjectId = Guid.NewGuid() } };
                Refuses(Delete, check, "authority-only deletion enforces the note project");
                live.Owner = owner;
                Delete();
                check(Sql(live.ControlDirectory,Controls,"SELECT retired=1 AND project IS NULL AND clearance IS NULL FROM note_controls") == 1,
                    "deleting an absent note clears both scope fields in controls");
            }
            using var h2 = live.Start(live.Source);
            check(live.Recall(h2).Items.Count == 0 && h2.Export(live.Session).Length == 0,
                "an authorized recovery delete survives restoring the complete excerpt");
            Refuses(() => live.Publish(h2, live.Candidate), check, "recovery deletion permanently retires that ID");
        }

        DivergentHistory(check);
        LegacyRecovery(check);

        // In these probes the independent witness matches the control file. Exercise each local guard separately.
        using (var f = new Fixture())
        using (var other = new Fixture())
        {
            using (f.Start()) { }
            using (other.Start()) { }
            File.Copy(Path.Combine(other.ControlDirectory, Controls), Path.Combine(f.ControlDirectory, Controls), overwrite: true);
            f.Freshness.Current = other.Freshness.Current;
            Refuses(() => f.Start().Dispose(), check, "another lineage at the enrolled path cannot certify empty content");
        }
        using (var f = new Fixture())
        {
            using (f.Start()) { }
            Sql(f.DirectoryPath, Content, "UPDATE host_binding SET generation=generation+1");
            Refuses(() => f.Start().Dispose(), check, "content ahead of a matching independently witnessed control is refused");
        }
        using (var f = new Fixture())
        {
            using (var h = f.Start(f.Source)) f.Publish(h, f.Candidate);
            Sql(f.ControlDirectory, Controls, "DELETE FROM note_controls");
            Refuses(() => f.Start(f.Source).Dispose(), check, "matching generations cannot certify a note missing from controls");
        }
        using (var live = new Fixture())
        using (var earlier = new Fixture())
        {
            using (live.Start(live.Source)) { }
            RestoreControls.CopyClosed(live.DirectoryPath, earlier.DirectoryPath);
            using (var h = live.Start(live.Source))
            {
                live.Publish(h, live.Candidate);
                h.Delete(live.Session, live.Candidate.Note, 1);
            }
            using (ProjectMemoryHost.Start(true, earlier.DirectoryPath, live.ControlDirectory,
                () => [live.Source], live, live.Freshness, live.Clock)) { }
            using var db = RestoreControls.Open(earlier.DirectoryPath, Content);
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT count(*) FROM retired WHERE id=$id";
            cmd.Parameters.AddWithValue("$id", live.Candidate.Note.ToString());
            check((long)cmd.ExecuteScalar()! == 1, "bind imports the authoritative retired ID into an earlier content copy");
        }
    }

    static void DivergentHistory(Action<bool, string> check)
    {
        using var f = new Fixture();
        using var rejected = new Fixture();
        using (var h = f.Start(f.Source)) f.Publish(h, f.Candidate);
        using (var h = f.Start(f.Source))
        {
            f.Freshness.UnavailableOnAdvance = true;
            try { f.Publish(h, f.Candidate with { ExpectedVersion = 1 }); throw new Exception("Unconfirmed replacement was accepted"); }
            catch (IOException) { }
        }
        // If the local write preceded the witness, this copy would contain a different version 2.
        RestoreControls.CopyClosed(f.DirectoryPath, rejected.DirectoryPath);
        RestoreControls.CopyClosed(f.ControlDirectory, rejected.ControlDirectory);
        f.Freshness.UnavailableOnAdvance = false;
        using (var h = f.Start(f.Source)) f.Publish(h, f.Candidate with { ExpectedVersion = 1, ProjectWide = false });
        ReplaceClosed(rejected.DirectoryPath, f.DirectoryPath);
        using (var restored = f.Start(f.Source))
            check(f.Recall(restored).Items.Count == 0 && restored.Export(f.Session).Length == 0,
                "a content copy from a rejected fork cannot widen an acknowledged revision");
        ReplaceClosed(rejected.DirectoryPath, f.DirectoryPath);
        ReplaceClosed(rejected.ControlDirectory, f.ControlDirectory);
        Refuses(() => f.Start(f.Source).Dispose(), check, "a rejected pair cannot collide with a later acknowledged generation");
    }

    static void LegacyRecovery(Action<bool, string> check)
    {
        using var live = new Fixture();
        using var early = new Fixture();
        using (live.Start(live.Source)) { }
        RestoreControls.CopyClosed(live.DirectoryPath, early.DirectoryPath);
        using (var h = live.Start(live.Source)) live.Publish(h, live.Candidate);
        Sql(live.ControlDirectory, Controls, """
            ALTER TABLE note_authority DROP COLUMN reservation;
            ALTER TABLE note_authority DROP COLUMN swept_day;
            ALTER TABLE note_controls DROP COLUMN project;
            ALTER TABLE note_controls DROP COLUMN clearance;
            PRAGMA user_version=1;
            """);
        Sql(live.DirectoryPath, Content, "ALTER TABLE host_binding DROP COLUMN reservation");
        live.Freshness.Current = live.Freshness.Current! with { ReservationId = null };
        ProjectMemoryHost StartEarly() => ProjectMemoryHost.Start(true, early.DirectoryPath, live.ControlDirectory,
            () => [live.Source], live, live.Freshness, live.Clock)!;
        using (var h = StartEarly())
            Refuses(() => h.Delete(live.Session, live.Candidate.Note, 1), check,
                "legacy authority without a matching excerpt cannot infer deletion scope");
        using (var h = live.Start(live.Source))
            check(live.Recall(h).Items.Single().Note == live.Candidate.Note, "a verified current excerpt supplies legacy deletion scope");
        using (var h = StartEarly()) h.Delete(live.Session, live.Candidate.Note, 1);
        using var after = live.Start(live.Source);
        check(after.Export(live.Session).Length == 0, "legacy recovery deletion survives restore after scope is verified");
    }

}
