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

    internal static void Stress(Action<bool, string> check)
    {
        var random = new Random(0xC14);
        int abandoned = 0, committed = 0;
        void Require(bool ok, string detail) { if (!ok) throw new Exception(detail); }
        for (int round = 0; round < 150; round++)
        {
            // Allow real process termination to race SQLite's super-journal commit. Also sample
            // the four synchronized sides of the external CAS and commit, including published deletions.
            int sample = random.Next(5);
            bool deletionSurvived = sample == 4
                ? Run(Require, KillAt.AfterReservation, random.Next(5))
                : Run(Require, (KillAt)sample);
            if (deletionSurvived) committed++; else abandoned++;
        }
        check(abandoned > 0 && committed > 0 && abandoned + committed == 150,
            $"150 process kills: {abandoned} rolled-back deletions, {committed} committed deletions, 0 permanent refusals");
    }

    static bool Run(Action<bool, string> check, KillAt stage, int? raceDelay = null)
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
        var predecessor = live.Freshness.Current!;
        MemoryCheckpoint next;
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
            next = JsonSerializer.Deserialize<MemoryCheckpoint>(ReadLine())!;
            if (next is not { Generation: 2, Phase: MemoryCheckpointPhase.Pending, ReservationId: not null } || !live.Freshness.Current!.CanAdvanceTo(next)) throw new Exception("Unexpected deletion checkpoint");
            if (stage != KillAt.BeforeReservation)
            {
                live.Freshness.Advance(live.Freshness.Current!, next);
                child.StandardInput.WriteLine("reserved");
                if (ReadLine() != "confirmed") throw new IOException("Worker did not see the parent's reservation");
                if (raceDelay is int milliseconds)
                {
                    reader.Rollback();
                    Thread.Sleep(milliseconds);
                }
                else if (stage is KillAt.AfterSqliteCommit or KillAt.AfterExternalCommit)
                {
                    // Releasing the reader lets SQLite commit. The child's next CAS is proof
                    // it returned from tx.Commit(); leave its reply blocked until termination.
                    reader.Rollback();
                    var final = JsonSerializer.Deserialize<MemoryCheckpoint>(ReadLine())!;
                    if (final != next.Committed())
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
        using (var recovered = live.Start(live.Source))
        {
            bool deleted = recovered.Export(live.Session).Length == 0;
            if (raceDelay is null)
                check(deleted == (stage is KillAt.AfterSqliteCommit or KillAt.AfterExternalCommit),
                    "restart at " + stage + " honors the durable SQLite outcome");
            if (deleted)
            {
                check(live.Freshness.Current == next.Committed() && live.Recall(recovered).Items.Count == 0,
                    "committed deletion is finalized without replay at " + stage);
                return true;
            }
            var expected = stage == KillAt.BeforeReservation ? predecessor : next.Abandoned();
            check(live.Freshness.Current == expected && live.Recall(recovered).Items.Single().Note == live.Candidate.Note &&
                recovered.Export(live.Session).Length == 1, "rolled-back deletion retains the note under its exact receipt at " + stage);
            recovered.Delete(live.Session, live.Candidate.Note, 1);
        }
        using var restored = ProjectMemoryHost.Start(true, backup.DirectoryPath, live.ControlDirectory, () => [live.Source], live, live.Freshness, live.Clock)!;
        check(live.Recall(restored).Items.Count == 0 && restored.Export(live.Session).Length == 0,
            "retrying the interrupted deletion prevents resurrection from an earlier backup");
        return false;
    }
}
