using System.Reflection;
using Microsoft.Data.Sqlite;
using Poe.Memory;
using Poe.Memory.Host;

internal static class EnrolledStartup
{
    const string Content = "project-memory.sqlite", Controls = "project-memory-control.sqlite";

    internal static void Run(Action<bool, string> check)
    {
        var starts = typeof(ProjectMemoryHost).GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Where(method => method.Name == nameof(ProjectMemoryHost.Start)).ToArray();
        check(starts is [var start] && start.GetParameters() is [.., var lineage, var mode] &&
            lineage.ParameterType == typeof(Guid) && !lineage.IsOptional &&
            mode.ParameterType == typeof(MemoryOpenMode) && !mode.IsOptional,
            "the only public static memory host start requires an enrolled lineage and open mode");
        ProvisionAndRestore(check);
        ClockBeforeRecovery(check);
        ClockAtHandoff(check);
        InterruptedEnrollment(check);
        ReopenLegacy(check);
        CompetingEnrollments(check);
    }

    static void ClockBeforeRecovery(Action<bool, string> check)
    {
        foreach (bool committedDelete in new[] { false, true })
        {
            using var f = new Fixture();
            var lineage = f.Freshness.Current!.Lineage;
            ProjectMemoryHost Open(MemoryOpenMode mode) => ProjectMemoryHost.Start(true, f.DirectoryPath,
                f.ControlDirectory, () => [f.Source], f, f.Freshness, f.Clock, lineage, mode)!;
            string state = committedDelete ? "a committed deletion" : "the exact predecessor";
            using (var writer = Open(MemoryOpenMode.ProvisionNew))
            {
                f.Publish(writer, f.Candidate);
                // Lose the reservation reply before SQLite commits, or refuse finalization after it commits.
                f.Freshness.LoseReply = !committedDelete;
                f.Freshness.FailFinalize = committedDelete;
                RetentionLifecycle.Refuses<IOException>(() => writer.Delete(f.Session, f.Candidate.Note, 1), check,
                    $"an interrupted deletion leaves a pending witness with {state}");
            }
            f.Freshness.LoseReply = false;
            f.Freshness.FailFinalize = false;
            var pending = f.Freshness.Current!;
            check(pending.Phase == MemoryCheckpointPhase.Pending, $"{state} has a pending reservation to recover");

            var contentPath = Path.Combine(f.DirectoryPath, Content);
            var controlPath = Path.Combine(f.ControlDirectory, Controls);
            var content = File.ReadAllBytes(contentPath);
            var controls = File.ReadAllBytes(controlPath);
            var sweptDay = f.Clock.Now;
            f.Clock.Now = sweptDay.AddDays(-1);
            int advances = 0;
            f.Freshness.BeforeAdvance = (_, _) => advances++;
            RetentionLifecycle.Refuses<InvalidOperationException>(() => Open(MemoryOpenMode.Reopen).Dispose(), check,
                $"a clock behind the sweep day refuses reopen with {state}");
            check(advances == 0 && f.Freshness.Current == pending &&
                File.ReadAllBytes(contentPath).SequenceEqual(content) && File.ReadAllBytes(controlPath).SequenceEqual(controls),
                $"clock refusal with {state} leaves the pending witness and both databases unchanged without an advance attempt");

            f.Clock.Now = sweptDay;
            using var recovered = Open(MemoryOpenMode.Reopen);
            check(advances == 1 && f.Freshness.Current == (committedDelete ? pending.Committed() : pending.Abandoned()) &&
                recovered.Export(f.Session).Length == (committedDelete ? 0 : 1),
                $"corrected trusted UTC recovers the pending reservation with {state}");
        }
    }

    static void ClockAtHandoff(Action<bool, string> check)
    {
        foreach (var stage in new[] { "reopen replay", "reopen witness read", "provision witness read" })
        {
            using var f = new Fixture();
            var enrolledDay = f.Clock.Now.AddSeconds(1);
            f.Clock.Now = enrolledDay;
            var lineage = f.Freshness.Current!.Lineage;
            ProjectMemoryHost Open(MemoryOpenMode mode, Func<IEnumerable<MemoryRevision>> replay) =>
                ProjectMemoryHost.Start(true, f.DirectoryPath, f.ControlDirectory, replay, f, f.Freshness, f.Clock, lineage, mode)!;
            var mode = stage == "provision witness read" ? MemoryOpenMode.ProvisionNew : MemoryOpenMode.Reopen;
            if (mode == MemoryOpenMode.Reopen) Open(MemoryOpenMode.ProvisionNew, () => []).Dispose();
            void Rewind() => f.Clock.Now = enrolledDay.AddSeconds(-2);
            if (stage != "reopen replay")
                f.Freshness.OnRead = () =>
                {
                    if (f.Clock.Timer is { Disposed: false }) Rewind();
                };
            RetentionLifecycle.Refuses<InvalidOperationException>(() => Open(mode, () =>
            {
                if (stage == "reopen replay") Rewind();
                return [];
            }).Dispose(), check, $"an earlier UTC day during {stage} refuses the host at handoff");
            var checkpoint = f.Freshness.Current!;
            check(f.Clock.Now < enrolledDay && f.Clock.Timer is { Disposed: true } &&
                checkpoint is { Phase: MemoryCheckpointPhase.Committed, Generation: 1 },
                $"refusal after {stage} stops the timer and preserves the original committed enrollment");
            f.Freshness.OnRead = null;
            f.Clock.Now = enrolledDay;
            using var resumed = Open(MemoryOpenMode.Reopen, () => []);
            check(!resumed.Completion.IsCompleted && f.Freshness.Current == checkpoint,
                $"corrected trusted UTC after {stage} reopens the original pair without advancing the witness");
        }
    }

    static void ProvisionAndRestore(Action<bool, string> check)
    {
        using var f = new Fixture();
        var genesis = f.Freshness.Current!;
        int replays = 0;
        ProjectMemoryHost Open(MemoryOpenMode mode, Guid? pin = null, string? content = null, string? controls = null,
            Func<IEnumerable<MemoryRevision>>? replay = null) => ProjectMemoryHost.Start(true, content ?? f.DirectoryPath,
                controls ?? f.ControlDirectory, replay ?? (() => { ++replays; return [f.Source]; }),
                f, f.Freshness, f.Clock, pin ?? genesis.Lineage, mode)!;
        void Refuses(Action action, string name) =>
            RetentionLifecycle.Refuses<InvalidOperationException>(action, check, name);

        check(ProjectMemoryHost.Start(false, "", "", null!, null!, null!, null!, Guid.Empty, (MemoryOpenMode)99) is null,
            "disabled enrolled startup reads no storage, clock, replay or witness");
        RetentionLifecycle.Refuses<ArgumentException>(() => Open(MemoryOpenMode.Reopen, Guid.Empty), check,
            "enabled startup refuses an empty independent enrollment pin");
        RetentionLifecycle.Refuses<ArgumentException>(() => Open((MemoryOpenMode)99), check, "unknown memory open mode refuses");
        Refuses(() => Open(MemoryOpenMode.ProvisionNew, Guid.NewGuid()), "new enrollment refuses another witness lineage");
        Refuses(() => Open(MemoryOpenMode.Reopen), "ordinary reopen cannot create a missing pair at generation zero");
        var contentPath = Path.Combine(f.DirectoryPath, Content);
        var controlPath = Path.Combine(f.ControlDirectory, Controls);
        f.Freshness.Current = new(genesis.Lineage, 1);
        Refuses(() => Open(MemoryOpenMode.ProvisionNew), "new enrollment refuses a previously spent committed checkpoint");
        check(!File.Exists(contentPath) && !File.Exists(controlPath), "spent genesis refuses before creating either local database");
        f.Freshness.Current = new(genesis.Lineage, 1, Guid.NewGuid(), MemoryCheckpointPhase.Pending, 0, null, Guid.NewGuid());
        Refuses(() => Open(MemoryOpenMode.ProvisionNew), "new enrollment refuses a pending reservation");
        f.Freshness.Current = genesis;

        foreach (string path in new[] { contentPath, controlPath })
        {
            foreach (string suffix in new[] { "", "-journal", "-shm", "-wal", "-mj ABCD9" })
            {
                string existing = path + suffix;
                WritePrivate(existing, [23]);
                Refuses(() => Open(MemoryOpenMode.ProvisionNew), $"new enrollment refuses an existing {Path.GetFileName(existing)}");
                check(File.ReadAllBytes(existing).SequenceEqual(new byte[] { 23 }), "refused enrollment leaves the existing file intact");
                File.Delete(existing);
            }
        }
        check(!File.Exists(contentPath) && !File.Exists(controlPath) && replays == 0 && f.Freshness.Current == genesis,
            "failed preflight creates neither database, calls no replay and spends no checkpoint");

        MemoryCheckpoint enrolled;
        using (var first = Open(MemoryOpenMode.ProvisionNew))
        {
            enrolled = f.Freshness.Current!;
            check(enrolled is { Phase: MemoryCheckpointPhase.Committed, Generation: 1, ReservationId: not null } &&
                enrolled.Lineage == genesis.Lineage, "first enrollment durably claims its independent checkpoint before returning");
            f.Publish(first, f.Candidate);
        }
        using var backup = new Fixture();
        string backupPath = Path.Combine(backup.DirectoryPath, Content);
        File.Copy(contentPath, backupPath);
        using (var h = Open(MemoryOpenMode.Reopen))
        {
            check(f.Recall(h).Items.Count == 1, "enrolled reopen recalls the approved cross-room record after replay");
            h.Delete(f.Session, f.Candidate.Note, 1);
        }
        using (var h = Open(MemoryOpenMode.Reopen, content: backup.DirectoryPath))
            check(f.Recall(h).Items.Count == 0 && h.Export(f.Session).Length == 0,
                "content-only recovery preserves independently witnessed retirement");

        using var empty = new Fixture();
        Refuses(() => Open(MemoryOpenMode.ProvisionNew, content: empty.DirectoryPath, controls: empty.ControlDirectory),
            "independent enrollment cannot be spent on a second new pair");
        Refuses(() => Open(MemoryOpenMode.Reopen, content: empty.DirectoryPath), "missing enrolled content refuses");
        Refuses(() => Open(MemoryOpenMode.Reopen, controls: empty.ControlDirectory), "missing enrolled control refuses");
        string emptyContent = Path.Combine(empty.DirectoryPath, Content);
        WritePrivate(emptyContent, []);
        Refuses(() => Open(MemoryOpenMode.Reopen, content: empty.DirectoryPath), "a zero-byte enrolled content replacement refuses");
        using (var unbound = new ProjectMemory(emptyContent)) { }
        Refuses(() => Open(MemoryOpenMode.Reopen, content: empty.DirectoryPath), "nonempty standalone SQLite cannot be adopted on reopen");

        var committed = f.Freshness.Current!;
        IEnumerable<MemoryRevision> ChangedDuringReplay()
        {
            yield return f.Source;
            f.Freshness.Current = committed with { ReservationId = Guid.NewGuid() };
        }
        Refuses(() => Open(MemoryOpenMode.Reopen, replay: ChangedDuringReplay),
            "a witness changed during startup replay prevents publishing the handle");
        f.Freshness.Current = committed;
        using (var reopened = Open(MemoryOpenMode.Reopen))
            check(reopened.Export(f.Session).Length == 0, "failed final readback releases both local leases");
    }

    static void InterruptedEnrollment(Action<bool, string> check)
    {
        using var recovery = new Fixture();
        var initial = recovery.Freshness.Current!;
        ProjectMemoryHost Resume(MemoryOpenMode mode) => ProjectMemoryHost.Start(true, recovery.DirectoryPath,
            recovery.ControlDirectory, () => [recovery.Source], recovery, recovery.Freshness, recovery.Clock, initial.Lineage, mode)!;
        recovery.Freshness.LoseReply = true;
        RetentionLifecycle.Refuses<IOException>(() => Resume(MemoryOpenMode.ProvisionNew), check,
            "lost first enrollment reservation reply withholds the service");
        var pending = recovery.Freshness.Current!;
        recovery.Freshness.LoseReply = false;
        using (var recovered = Resume(MemoryOpenMode.Reopen))
        {
            check(pending.Phase == MemoryCheckpointPhase.Pending && recovery.Freshness.Current!.Phase == MemoryCheckpointPhase.Committed &&
                recovery.Freshness.Current.Lineage == initial.Lineage, "ordinary reopen recovers interrupted provisioning under the original witness");
            recovery.Publish(recovered, recovery.Candidate);
        }
        recovery.Clock.Now = recovery.Clock.Now.AddDays(8);
        using (var swept = Resume(MemoryOpenMode.Reopen))
            check(swept.Export(recovery.Session).Length == 0 && recovery.Recall(swept).Items.Count == 0,
                "restart sweeps retention before an enrolled handle can export or recall");
        recovery.Clock.Now = recovery.Clock.Now.AddDays(-1);
        RetentionLifecycle.Refuses<InvalidOperationException>(() => Resume(MemoryOpenMode.Reopen), check,
            "enrolled reopening refuses UTC earlier than the witnessed retention day");
    }

    static void ReopenLegacy(Action<bool, string> check)
    {
        using var legacy = new Fixture();
        using (var prior = legacy.Start(legacy.Source)) { }
        var old = legacy.Freshness.Current!;
        using (var upgraded = ProjectMemoryHost.Start(true, legacy.DirectoryPath, legacy.ControlDirectory,
            () => [legacy.Source], legacy, legacy.Freshness, legacy.Clock, old.Lineage, MemoryOpenMode.Reopen))
            check(old.Generation == 0 && legacy.Freshness.Current!.Generation == 1,
                "an explicitly enrolled existing binding spends genesis even when today already swept");

        // Both files are valid, non-empty SQLite databases at genesis. Only the missing binding distinguishes
        // these from a prior enrollment. A normal service restart must never adopt the pair.
        using var standalone = new Fixture();
        var unboundContent = Path.Combine(standalone.DirectoryPath, Content);
        var unboundControl = Path.Combine(standalone.ControlDirectory, Controls);
        WritePrivate(unboundContent, []);
        WritePrivate(unboundControl, []);
        using (var library = new ProjectMemory(unboundContent)) { }
        using (var sql = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = unboundControl, Pooling = false }.ToString()))
        {
            sql.Open();
            using var initialize = sql.CreateCommand();
            initialize.CommandText = "VACUUM";
            initialize.ExecuteNonQuery();
        }
        var unused = standalone.Freshness.Current!;
        RetentionLifecycle.Refuses<InvalidOperationException>(() => ProjectMemoryHost.Start(true, standalone.DirectoryPath,
            standalone.ControlDirectory, () => [], standalone, standalone.Freshness, standalone.Clock, unused.Lineage, MemoryOpenMode.Reopen), check,
            "ordinary reopen cannot adopt a standalone pair even at a verified, unspent genesis");
        check(new FileInfo(unboundControl).Length != 0 && standalone.Freshness.Current == unused,
            "refusing standalone SQLite leaves its independent checkpoint unused");
    }

    static void CompetingEnrollments(Action<bool, string> check)
    {
        using var firstPair = new Fixture();
        using var otherPair = new Fixture();
        var shared = firstPair.Freshness;
        var slot = shared.Current!.Lineage;
        ProjectMemoryHost OpenPair(Fixture pair, MemoryOpenMode mode) => ProjectMemoryHost.Start(true,
            pair.DirectoryPath, pair.ControlDirectory, () => [], pair, shared, pair.Clock, slot, mode)!;
        shared.BeforeAdvance = (_, _) =>
        {
            shared.BeforeAdvance = null;
            using var winner = OpenPair(otherPair, MemoryOpenMode.ProvisionNew);
        };
        RetentionLifecycle.Refuses<InvalidOperationException>(() => OpenPair(firstPair, MemoryOpenMode.ProvisionNew), check,
            "competing enrollment cannot return a handle after another pair spent genesis");
        RetentionLifecycle.Refuses<InvalidOperationException>(() => OpenPair(firstPair, MemoryOpenMode.Reopen), check,
            "the losing pair cannot reopen against the winner's enrollment receipt");
        using var winningPair = OpenPair(otherPair, MemoryOpenMode.Reopen);
        check(!winningPair.Completion.IsCompleted, "only the winner's paired databases reopen after a concurrent first enrollment");
    }

    static void WritePrivate(string path, byte[] data)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var stream = new FileStream(path, options);
        stream.Write(data);
    }
}
