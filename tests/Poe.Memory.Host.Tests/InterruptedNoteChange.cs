using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Poe.Contracts;
using Poe.Memory;
using Poe.Memory.Host;

// Hold a real SQLite reader on the control file so the worker cannot commit its deletion.
// Synchronize at the independent writer checkpoint before killing the worker.
internal static class InterruptedNoteChange
{
    sealed record Request(string Content, string Controls, string Room, string Message, Guid Note, MemoryCheckpoint Checkpoint);
    sealed class Authority(Room room) : IMemoryAuthority
    {
        readonly OperatorGrant owner = new(Guid.NewGuid(), new(Guid.NewGuid()), room, Classification.Restricted);
        public OperatorGrant ResolveOperator(Guid session, OperatorAction action) => owner;
        public TurnGrant? ResolveTurn(Guid turn) => null;
    }

    sealed class ParentWitness(MemoryCheckpoint current) : IMemoryFreshness
    {
        public MemoryCheckpoint Read() => current;
        public void Advance(MemoryCheckpoint expected, MemoryCheckpoint next)
        {
            if (current != expected) throw new InvalidOperationException("Unexpected checkpoint");
            Console.WriteLine(JsonSerializer.Serialize(next));
            if (Console.ReadLine() != "reserved") throw new IOException("Parent witness unavailable");
            current = next;
            Console.WriteLine("confirmed");
        }
    }

    internal static void Child()
    {
        var data = JsonSerializer.Deserialize<Request>(Console.ReadLine()!)!;
        var room = Wire.Decode<Room>(Convert.FromBase64String(data.Room));
        var msg = Wire.Decode<Message>(Convert.FromBase64String(data.Message));
        using var h = ProjectMemoryHost.Start(true, data.Content, data.Controls,
            () => [new MemoryRevision.Observed(room, msg, 1, SourceChannel.Visible, true)], new Authority(room), new ParentWitness(data.Checkpoint), new ManualClock())!;
        Console.WriteLine("ready");
        if (Console.ReadLine() != "delete") throw new InvalidOperationException("Expected fixture delete signal");
        h.Delete(Guid.NewGuid(), data.Note, 1);
        Console.WriteLine("committed");
    }

    enum KillAt { BeforeReservation, AfterReservation, AfterSqliteCommit, AfterExternalCommit }

    internal static void Run(Action<bool, string> check)
    {
        foreach (var stage in Enum.GetValues<KillAt>()) Run(check, stage);
    }

    static void Run(Action<bool, string> check, KillAt stage)
    {
        using var live = new Fixture();
        using var backup = new Fixture();
        using (var h = live.Start(live.Source)) live.Publish(h, live.Candidate);
        RestoreControls.CopyClosed(live.DirectoryPath, backup.DirectoryPath);
        var start = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true
        };
        if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
        start.ArgumentList.Add("--interrupted-note-change");
        using var child = Process.Start(start)!;
        try
        {
            child.StandardInput.WriteLine(JsonSerializer.Serialize(new Request(live.DirectoryPath, live.ControlDirectory,
                Convert.ToBase64String(Wire.Encode(live.Origin)), Convert.ToBase64String(Wire.Encode(live.Source.Message)), live.Candidate.Note, live.Freshness.Current!)));
            if (child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20)).GetAwaiter().GetResult() != "ready")
                throw new Exception("Memory worker did not start");

            using var ctrl = RestoreControls.Open(live.ControlDirectory, "project-memory-control.sqlite");
            using var reader = ctrl.BeginTransaction(deferred: true);
            using var hold = ctrl.CreateCommand();
            hold.Transaction = reader;
            hold.CommandText = "SELECT generation FROM note_authority";
            _ = hold.ExecuteScalar(); // an active SHARED lock on the authority
            child.StandardInput.WriteLine("delete");
            string ReadLine() => child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20)).GetAwaiter().GetResult()
                ?? throw new IOException("Memory worker exited");
            var next = JsonSerializer.Deserialize<MemoryCheckpoint>(ReadLine())!;
            if (next is not { Generation: 2, Phase: MemoryCheckpointPhase.Pending, ReservationId: not null } || !live.Freshness.Current!.CanAdvanceTo(next)) throw new Exception("Unexpected deletion checkpoint");
            if (stage != KillAt.BeforeReservation)
            {
                live.Freshness.Advance(live.Freshness.Current!, next);
                child.StandardInput.WriteLine("reserved");
                if (ReadLine() != "confirmed") throw new IOException("Worker did not see the parent's reservation");
                if (stage is KillAt.AfterSqliteCommit or KillAt.AfterExternalCommit)
                {
                    // Releasing the reader lets SQLite commit. The child's next CAS is proof
                    // it returned from tx.Commit(); leave its reply blocked until termination.
                    reader.Rollback();
                    var final = JsonSerializer.Deserialize<MemoryCheckpoint>(ReadLine())!;
                    if (final != next with { Phase = MemoryCheckpointPhase.Committed })
                        throw new IOException("Worker attempted to finalize a different reservation");
                    if (stage == KillAt.AfterExternalCommit) live.Freshness.Advance(next, final);
                }
            }
            child.Kill();
            if (!child.WaitForExit(10000)) throw new TimeoutException("Memory worker did not stop");
        }
        finally
        {
            if (!child.HasExited) { child.Kill(); child.WaitForExit(); }
        }
        if (stage is KillAt.AfterSqliteCommit or KillAt.AfterExternalCommit)
        {
            var prior = live.Freshness.Current!;
            using var reopened = live.Start(live.Source);
            check(live.Freshness.Current == prior with { Phase = MemoryCheckpointPhase.Committed } &&
                reopened.Export(live.Session).Length == 0 && live.Recall(reopened).Items.Count == 0,
                "kill at " + stage + " reopens the exact committed receipt without replay");
            return;
        }
        if (stage == KillAt.AfterReservation)
        {
            try { using var unexpected = live.Start(live.Source); }
            catch (InvalidOperationException)
            {
                check(true, "kill after external reservation and before SQLite commit refuses startup");
                return;
            }
            throw new Exception("Rolled-back deletion passed the external reservation");
        }
        using (var recovered = live.Start(live.Source))
        {
            check(live.Recall(recovered).Items.Single().Note == live.Candidate.Note && recovered.Export(live.Session).Length == 1,
                "an interrupted deletion rolls back both content and controls before serving");
            recovered.Delete(live.Session, live.Candidate.Note, 1);
        }
        using var restored = ProjectMemoryHost.Start(true, backup.DirectoryPath, live.ControlDirectory, () => [live.Source], live, live.Freshness, live.Clock)!;
        check(live.Recall(restored).Items.Count == 0 && restored.Export(live.Session).Length == 0,
            "retrying the interrupted deletion prevents resurrection from an earlier backup");
    }
}
