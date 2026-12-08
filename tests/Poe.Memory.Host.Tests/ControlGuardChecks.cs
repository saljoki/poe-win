using Poe.Contracts;
using Poe.Memory;
using Poe.Memory.Host;

internal static class ControlGuardChecks
{
    const string Content = "project-memory.sqlite", Controls = "project-memory-control.sqlite";

    static object? Sql(string dir, string file, string sql)
    {
        using var db = RestoreControls.Open(dir, file);
        using var command = db.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    internal static void Run(Action<bool, string> check)
    {
        CheckValues(check);
        RefuseInvalidStartupEvidence(check);
        EnrollAndRestore(check);
        HandleChanges(check);
        RetentionAndGeneration(check);
    }

    static void CheckValues(Action<bool,string> check)
    {
        var zero = new MemoryCheckpoint(Guid.NewGuid(), 0);
        var committed = zero with { Generation = 2, ReservationId = Guid.NewGuid() };
        var pending = new MemoryCheckpoint(committed.Lineage, 3, Guid.NewGuid(), MemoryCheckpointPhase.Pending,
            committed.Generation, committed.ReservationId, Guid.NewGuid());
        foreach (var (name, value) in new (string,MemoryCheckpoint)[] {
            ("empty lineage", zero with { Lineage = Guid.Empty }), ("negative generation", committed with { Generation = -1, ReservationId = null }),
            ("empty reservation", committed with { ReservationId = Guid.Empty }), ("unknown phase", committed with { Phase = (MemoryCheckpointPhase)19 }),
            ("reservation at zero", committed with { Generation = 0 }), ("pending without reservation", pending with { ReservationId = null }) })
            check(!value.IsValid(), "invalid checkpoint refuses " + name);
        check(zero.IsValid() && (committed with { ReservationId = null }).IsValid() && pending.IsValid(), "genesis, legacy committed and pending checkpoints are valid");
        foreach (var (name, next) in new (string,MemoryCheckpoint)[] {
            ("foreign lineage", pending with { Lineage = Guid.NewGuid() }), ("committed successor", pending with { Phase = MemoryCheckpointPhase.Committed }),
            ("same generation", pending with { Generation = committed.Generation }), ("lower generation", pending with { Generation = 1 }),
            ("reused reservation", pending with { ReservationId = committed.ReservationId }), ("invalid successor", pending with { ReservationId = Guid.Empty }) })
            check(!committed.CanAdvanceTo(next), "committed checkpoint refuses " + name);
        var legacy = new MemoryCheckpoint(committed.Lineage, 3, pending.ReservationId, MemoryCheckpointPhase.Pending);
        check(legacy.IsValid() && !committed.CanAdvanceTo(legacy) && legacy.CanAdvanceTo(legacy.Committed()) &&
            !legacy.CanAdvanceTo(pending.Abandoned()), "legacy pending can finish its recorded write only");
        foreach (var checkpoint in new[] { committed, legacy })
        {
            check(!(checkpoint with { PredecessorGeneration = 1 }).IsValid(),
                checkpoint.Phase + " refuses a lone predecessor generation");
            check(!(checkpoint with { PredecessorReservationId = Guid.NewGuid() }).IsValid(),
                checkpoint.Phase + " refuses a lone predecessor receipt");
            check(!(checkpoint with { AbandonmentId = Guid.NewGuid() }).IsValid(),
                checkpoint.Phase + " refuses a lone abandonment receipt");
        }
        foreach (var (name, invalid) in new (string,MemoryCheckpoint)[] {
            ("missing predecessor", pending with { PredecessorGeneration = null }), ("negative predecessor", pending with { PredecessorGeneration = -1 }),
            ("predecessor at target", pending with { PredecessorGeneration = pending.Generation }),
            ("empty predecessor receipt", pending with { PredecessorReservationId = Guid.Empty }),
            ("genesis with predecessor receipt", pending with { PredecessorGeneration = 0 }),
            ("missing abandonment", pending with { AbandonmentId = null }), ("empty abandonment", pending with { AbandonmentId = Guid.Empty }),
            ("shared terminal receipt", pending with { AbandonmentId = pending.ReservationId }),
            ("abandon reuses predecessor", pending with { AbandonmentId = committed.ReservationId }),
            ("commit reuses predecessor", pending with { ReservationId = committed.ReservationId }),
            ("committed with predecessor proof", pending with { Phase = MemoryCheckpointPhase.Committed }) })
            check(!invalid.IsValid(), "checkpoint refuses " + name);
        check(!committed.CanAdvanceTo(pending with { PredecessorGeneration = 1 }) &&
            !committed.CanAdvanceTo(pending with { PredecessorReservationId = Guid.NewGuid() }),
            "reservation must name the actual predecessor generation and receipt");
        check(pending.Committed().ReservationId == pending.ReservationId && pending.Abandoned().ReservationId == pending.AbandonmentId &&
            pending.Committed() != pending.Abandoned(), "the two terminal receipts keep distinct operation identities");
        check(committed.CanAdvanceTo(pending) && pending.CanAdvanceTo(pending.Committed()) && pending.CanAdvanceTo(pending.Abandoned()) &&
            !pending.CanAdvanceTo(committed) && !pending.Abandoned().CanAdvanceTo(pending.Committed()),
            "both allowed terminal checkpoints advance the generation and fence the losing outcome");
        foreach (var terminal in new[] { pending.Committed(), pending.Abandoned() })
        {
            check(!pending.CanAdvanceTo(terminal with { Generation = terminal.Generation + 1 }),
                "a correct terminal receipt cannot publish a different generation");
            check(!pending.CanAdvanceTo(terminal with { Lineage = Guid.NewGuid() }),
                "a correct terminal receipt cannot publish in another lineage");
            check(!pending.CanAdvanceTo(terminal with { Phase = MemoryCheckpointPhase.Pending }),
                "a terminal transition cannot publish another pending phase with the same receipt");
        }
        check(!pending.CanAdvanceTo(pending) && !pending.CanAdvanceTo(pending with { Generation = 4, ReservationId = Guid.NewGuid() }),
            "pending cannot advance to another pending checkpoint");
        check(!committed.CanAdvanceTo(null) && !(committed with { Lineage = Guid.Empty }).CanAdvanceTo(pending with { Lineage = Guid.Empty }),
            "checkpoint transition requires valid endpoints");
        var sharedReceipt = pending with { AbandonmentId = pending.ReservationId };
        check(!sharedReceipt.CanAdvanceTo(pending.Committed()),
            "a pending checkpoint with a shared terminal receipt cannot publish a valid committed successor");
    }

    static void RefuseInvalidStartupEvidence(Action<bool,string> check)
    {
        using (var f = new Fixture())
        {
            using (var host = f.Start(f.Source)) f.Publish(host, f.Candidate);
            var committed = f.Freshness.Current!;
            foreach (var (name, malformed) in new[] {
                ("a committed witness carrying a predecessor generation", committed with { PredecessorGeneration = 0 }),
                ("an undefined witness phase", committed with { Phase = (MemoryCheckpointPhase)19 }) })
            {
                f.Freshness.Current = malformed;
                RetentionLifecycle.Refuses<InvalidOperationException>(() => f.Start(f.Source).Dispose(), check,
                    "startup refuses " + name);
            }
            f.Freshness.Current = committed;
            using var recovered = f.Start(f.Source);
            check(recovered.Export(f.Session).Length == 1, "the same files serve the note with their valid committed witness");
        }

        foreach (var (pragma, value) in new[] { ("user_version", 5), ("application_id", 0x504D4332) })
        {
            using var f = new Fixture();
            using (var host = f.Start(f.Source)) f.Publish(host, f.Candidate);
            Sql(f.ControlDirectory, Controls, $"PRAGMA {pragma}={value}");
            var path = Path.Combine(f.ControlDirectory, Controls);
            var controls = File.ReadAllBytes(path);
            var witness = f.Freshness.Current;
            check(Equals(Sql(f.ControlDirectory, Controls, $"PRAGMA {pragma}"), (long)value),
                "fixture sets unsupported control " + pragma);
            RetentionLifecycle.Refuses<InvalidOperationException>(() => f.Start(f.Source).Dispose(), check,
                "startup refuses unsupported control " + pragma);
            check(controls.SequenceEqual(File.ReadAllBytes(path)) && f.Freshness.Current == witness,
                "refusing unsupported " + pragma + " preserves the control file and witness");
        }
    }

    static void EnrollAndRestore(Action<bool,string> check)
    {
        using (var f = new Fixture())
        {
            using (var unbound = new ProjectMemory(Path.Combine(f.DirectoryPath, Content)))
                unbound.Observe(f.Origin, f.Source.Message, 1, SourceChannel.Visible, true);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(Path.Combine(f.DirectoryPath, Content), UnixFileMode.UserRead | UnixFileMode.UserWrite);
            RetentionLifecycle.Refuses<InvalidOperationException>(() => f.Start(f.Source).Dispose(), check,
                "populated unbound content cannot enroll even with an independent genesis witness");
        }
        using (var f = new Fixture())
        using (var copy = new Fixture())
        {
            using (var h = f.Start(f.Source)) f.Publish(h,f.Candidate);
            RestoreControls.CopyClosed(f.ControlDirectory,copy.ControlDirectory);
            RetentionLifecycle.Refuses<InvalidOperationException>(() => ProjectMemoryHost.Start(true,f.DirectoryPath,copy.ControlDirectory,
                () => [f.Source],f,f.Freshness,f.Clock)!.Dispose(),check,"identical nonempty controls at a new path refuse an enrolled store");
            f.Freshness.Current = f.Freshness.Current! with { Generation = 0, ReservationId = null };
            Sql(f.DirectoryPath,Content,"UPDATE host_binding SET generation=0,reservation=NULL");
            Sql(f.ControlDirectory,Controls,"UPDATE note_authority SET reservation=NULL");
            RetentionLifecycle.Refuses<InvalidOperationException>(() => f.Start(f.Source).Dispose(), check,
                "controls ahead of an otherwise matching legacy witness refuse");
        }
        using (var f = new Fixture())
        using (var prior = new Fixture())
        {
            using (var h = f.Start(f.Source)) f.Publish(h, f.Candidate);
            RestoreControls.CopyClosed(f.DirectoryPath,prior.DirectoryPath);
            using (var h = f.Start(f.Source)) f.Publish(h, f.Candidate with { ExpectedVersion = 1, ProjectWide = false });
            Sql(f.ControlDirectory,Controls,"""
                ALTER TABLE note_authority DROP COLUMN reservation;
                ALTER TABLE note_authority DROP COLUMN swept_day;
                ALTER TABLE note_controls DROP COLUMN project;
                ALTER TABLE note_controls DROP COLUMN clearance;
                PRAGMA user_version=1;
                """);
            Sql(prior.DirectoryPath,Content,"ALTER TABLE host_binding DROP COLUMN reservation");
            f.Freshness.Current = f.Freshness.Current! with { ReservationId = null };
            using var restored = ProjectMemoryHost.Start(true,prior.DirectoryPath,f.ControlDirectory,() => [f.Source],f,f.Freshness,f.Clock)!;
            check(Sql(f.ControlDirectory,Controls,"SELECT project IS NULL AND clearance IS NULL FROM note_controls") is 1L,
                "legacy migration cannot bind deletion scope from the older local version");
            check(Sql(prior.DirectoryPath,Content,"SELECT generation FROM host_binding") is long g && g == f.Freshness.Current!.Generation,
                "restored content records the independently verified control generation");
        }
        using (var f = new Fixture())
        using (var backup = new Fixture())
        {
            using (var h = f.Start(f.Source)) f.Publish(h, f.Candidate);
            RestoreControls.CopyClosed(f.DirectoryPath,backup.DirectoryPath);
            using (var h = f.Start(f.Source)) h.Delete(f.Session,f.Candidate.Note,1);
            check(Sql(f.ControlDirectory,Controls,"SELECT retired=1 AND project IS NULL AND clearance IS NULL FROM note_controls") is 1L,
                "deleting an excerpt clears its retired control's project and clearance");
            using var restored = ProjectMemoryHost.Start(true, backup.DirectoryPath, f.ControlDirectory, () => [f.Source], f, f.Freshness, f.Clock);
            check(Sql(backup.DirectoryPath,Content,"SELECT generation FROM host_binding") is long g && g == f.Freshness.Current!.Generation,
                "binding an older content copy syncs the durable generation without changing the witness");
        }
    }

    static void HandleChanges(Action<bool,string> check)
    {
        foreach (bool providers in new[] { true,false })
        {
            using var f = new Fixture();
            using var host = f.Start(f.Source);
            var owner = f.Owner;
            var receipt = host.Approve(f.Session,f.Candidate);
            f.Owner = owner with { Room = providers ? owner.Room with { AllowedProviderIds = [Guid.NewGuid()] }
                : owner.Room with { Classification = Classification.NonSensitive } };
            _ = host.Export(f.Session);
            f.Owner = owner;
            RetentionLifecycle.Refuses<UnauthorizedAccessException>(() => host.Promote(f.Session,receipt,f.Candidate),check,
                (providers ? "provider-list-only" : "classification-only") + " change invalidates cached approvals");
        }
        using (var f = new Fixture())
        {
            using var h = f.Start(f.Source);
            f.Publish(h,f.Candidate);
            f.Freshness.OnRead = () => f.Clock.Now = f.Current.Turn.DeadlineUtc;
            RetentionLifecycle.Refuses<UnauthorizedAccessException>(() => f.Recall(h), check, "turn expiring during the final witness read cannot receive recall output");
        }
    }

    static void RetentionAndGeneration(Action<bool,string> check)
    {
        using (var f = new Fixture())
        {
            using var host = f.Start(f.Source);
            f.Clock.ReadUnavailable = true;
            RetentionLifecycle.Refuses<IOException>(() => host.Export(f.Session),check,"access cannot deliver while trusted time is unavailable");
            check(host.Completion.IsFaulted,"clock failure on access closes and faults the host");
        }
        using (var f = new Fixture())
        {
            using var host = f.Start(f.Source);
            f.Publish(host,f.Candidate);
            f.Clock.Now = f.Clock.Now.AddDays(8);
            f.Freshness.UnavailableOnAdvance = true;
            RetentionLifecycle.Refuses<IOException>(() => f.Recall(host),check,"access cannot deliver when an overdue sweep cannot reserve");
            check(host.Completion.IsFaulted,"sweep failure on access closes and faults the host");
        }
        using (var f = new Fixture())
        {
            using var host = f.Start(f.Source);
            f.Publish(host, f.Candidate);
            Sql(f.DirectoryPath,Content,"CREATE TRIGGER failed_sweep BEFORE DELETE ON notes BEGIN SELECT RAISE(ABORT,'fixture sweep failure'); END");
            f.Clock.Now = f.Clock.Now.AddDays(8);
            RetentionLifecycle.Refuses<Microsoft.Data.Sqlite.SqliteException>(() => host.Export(f.Session),check,
                "access withholds the result when the local sweep fails before reserving");
            check(host.Completion.IsFaulted, "local sweep failure on access faults supervision");
        }
        using (var f = new Fixture())
        using (var backup = new Fixture())
        {
            var start = f.Clock.Now;
            using (var h = f.Start(f.Source)) f.Publish(h,f.Candidate);
            RestoreControls.CopyClosed(f.DirectoryPath,backup.DirectoryPath);
            RestoreControls.CopyClosed(f.ControlDirectory,backup.ControlDirectory);
            var before = f.Freshness.Current!;
            using (var h = f.Start(f.Source))
            {
                f.Clock.Now = start.AddDays(2);
                h.ExpireRetainedNotes();
                check(f.Freshness.Current!.Generation > before.Generation, "a later UTC floor is externally reserved even when no notes expire");
                var acceptedDay = f.Freshness.Current;
                f.Clock.Now = start;
                h.ExpireRetainedNotes();
                var expired = f.Candidate with { Note = Guid.NewGuid(), ValidUntil = f.Candidate.ValidUntil.AddDays(-3), RetainUntil = f.Candidate.RetainUntil.AddDays(-5) };
                RetentionLifecycle.Refuses<UnauthorizedAccessException>(() => h.Approve(f.Session,expired),check,
                    "a forced sweep during clock rewind preserves the latched day");
                check(f.Freshness.Current == acceptedDay, "a repeat sweep at the high-water day reserves nothing");
            }
            RetentionLifecycle.Refuses<InvalidOperationException>(() => f.Start(f.Source).Dispose(),check,"restart before a persisted day with no expired notes refuses");
            f.Clock.Now = start.AddDays(2);
            using (var h = f.Start(f.Source)) check(h.Export(f.Session).Length == 1,"trusted time at the confirmed high-water day permits restart");
            foreach (var (dir,source) in new[] { (f.DirectoryPath,backup.DirectoryPath),(f.ControlDirectory,backup.ControlDirectory) })
                foreach (var file in Directory.GetFiles(source)) File.Copy(file,Path.Combine(dir,Path.GetFileName(file)),true);
            f.Clock.Now = start;
            RetentionLifecycle.Refuses<InvalidOperationException>(() => f.Start(f.Source).Dispose(),check,"rolling the day and both files back cannot undo a witnessed sweep");
        }
        using (var f = new Fixture())
        {
            var initialDay = f.Clock.Now;
            using (var old = f.Start(f.Source)) f.Publish(old, f.Candidate);
            var initial = f.Freshness.Current!;
            Sql(f.ControlDirectory,Controls,"ALTER TABLE note_authority DROP COLUMN swept_day; PRAGMA user_version=3");
            f.Clock.Now = initialDay.AddDays(1);
            using (var migrated = f.Start(f.Source))
                check(migrated.Export(f.Session).Length == 1 && f.Freshness.Current!.Generation > initial.Generation &&
                    Sql(f.ControlDirectory,Controls,"PRAGMA user_version") is 4L,
                    "v3 migration reserves the first trusted day and preserves a verified current note");
            f.Clock.Now = initialDay;
            RetentionLifecycle.Refuses<InvalidOperationException>(() => f.Start(f.Source).Dispose(),check,"migrated controls refuse a restart before their first confirmed day");
        }
        using (var f = new Fixture())
        {
            using var host = f.Start(f.Source);
            var clockDay = f.Clock.Now;
            f.Clock.Now = clockDay.AddDays(1).AddSeconds(-1);
            f.Clock.AfterRead = () => f.Clock.Now = clockDay.AddDays(1);
            f.Clock.Timer!.FireQueued();
            check(f.Clock.Timer.Due == TimeSpan.Zero, "a midnight that passes during the timer callback schedules immediate catch-up");
            f.Clock.Timer.FireQueued();
            check(f.Clock.Timer.Due == TimeSpan.FromDays(1), "the immediate sweep reschedules the following midnight");
        }
        using (var f = new Fixture())
        {
            var start = f.Clock.Now;
            using var host = f.Start(f.Source);
            f.Publish(host, f.Candidate);
            f.Clock.Now = start.AddDays(7).AddSeconds(-1);
            f.Clock.Timer!.FireQueued();
            check(f.Clock.Timer.Due == TimeSpan.FromSeconds(1), "an early timer reschedules for the next actual UTC midnight");
            f.Clock.Now = start.AddDays(7);
            f.Clock.AfterRead = () => f.Clock.Now = start;
            f.Clock.Timer.FireQueued();
            check(Sql(f.ControlDirectory, Controls, "SELECT retired FROM note_controls") is 1L,
                "expiry uses its sampled UTC day when time moves back during the sweep");
        }
        using (var f = new Fixture())
        {
            using var h = f.Start(f.Source);
            // Fault injection at the real SQL boundary: a missing generation advance must roll back the promotion.
            Sql(f.ControlDirectory,Controls,"""
                CREATE TRIGGER skip_generation BEFORE UPDATE OF generation ON note_authority
                BEGIN SELECT RAISE(IGNORE); END;
                """);
            var before = f.Freshness.Current;
            int attempts = 0;
            f.Freshness.BeforeAdvance = (_, _) => attempts++;
            try { f.Publish(h,f.Candidate); }
            catch (InvalidOperationException error) when (error.Message == "Invalid project memory checkpoint transition")
            {
                check(attempts == 0 && h.Completion.IsFaulted && f.Freshness.Current == before &&
                    Sql(f.DirectoryPath,Content,"SELECT count(*) FROM notes") is 0L,
                    "a non-advancing promotion refuses at the generation fence and rolls back the note");
                return;
            }
            throw new Exception("FAIL non-advancing promotion accepted");
        }
    }
}
