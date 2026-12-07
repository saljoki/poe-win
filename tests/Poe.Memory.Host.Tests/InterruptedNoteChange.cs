using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Poe.Contracts;
using Poe.Memory;
using Poe.Memory.Host;

// Hold a real SQLite reader on the control file so the worker cannot commit its deletion.
// Wait until the worker has the content writer lock before terminating it.
internal static class InterruptedNoteChange
{
    sealed record Request(string Content, string Controls, string Room, string Message, Guid Note);
    sealed class Authority(Room room) : IMemoryAuthority
    {
        readonly OperatorGrant owner = new(Guid.NewGuid(), new(Guid.NewGuid()), room, Classification.Restricted);
        public OperatorGrant ResolveOperator(Guid session, OperatorAction action) => owner;
        public TurnGrant? ResolveTurn(Guid turn) => null;
    }

    internal static void Child()
    {
        var data = JsonSerializer.Deserialize<Request>(Console.ReadLine()!)!;
        var room = Wire.Decode<Room>(Convert.FromBase64String(data.Room));
        var msg = Wire.Decode<Message>(Convert.FromBase64String(data.Message));
        using var h = ProjectMemoryHost.Start(true, data.Content, data.Controls,
            () => [new MemoryRevision.Observed(room, msg, 1, SourceChannel.Visible, true)], new Authority(room), new ManualClock())!;
        Console.WriteLine("ready");
        if (Console.ReadLine() != "delete") throw new InvalidOperationException("Expected fixture delete signal");
        h.Delete(Guid.NewGuid(), data.Note, 1);
        Console.WriteLine("committed");
    }

    internal static void Run(Action<bool, string> check)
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
                Convert.ToBase64String(Wire.Encode(live.Origin)), Convert.ToBase64String(Wire.Encode(live.Source.Message)), live.Candidate.Note)));
            if (child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20)).GetAwaiter().GetResult() != "ready")
                throw new Exception("Memory worker did not start");

            using var ctrl = RestoreControls.Open(live.ControlDirectory, "project-memory-control.sqlite");
            using var reader = ctrl.BeginTransaction(deferred: true);
            using var hold = ctrl.CreateCommand();
            hold.Transaction = reader;
            hold.CommandText = "SELECT generation FROM note_authority";
            _ = hold.ExecuteScalar(); // an active SHARED lock on the authority
            using var probe = RestoreControls.Open(live.DirectoryPath, "project-memory.sqlite");
            child.StandardInput.WriteLine("delete");
            var timer = Stopwatch.StartNew();
            while (true)
            {
                try { using var writer = probe.BeginTransaction(deferred: false); }
                catch (SqliteException e) when (e.SqliteErrorCode is 5 or 6) { break; }
                if (child.HasExited || timer.Elapsed > TimeSpan.FromSeconds(10)) throw new Exception("Memory worker did not acquire its write transaction");
                Thread.Sleep(10);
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
            check(live.Recall(recovered).Items.Single().Note == live.Candidate.Note && recovered.Export(live.Session).Length == 1,
                "an interrupted deletion rolls back both content and controls before serving");
            recovered.Delete(live.Session, live.Candidate.Note, 1);
        }
        using var restored = ProjectMemoryHost.Start(true, backup.DirectoryPath, live.ControlDirectory, () => [live.Source], live, live.Clock)!;
        check(live.Recall(restored).Items.Count == 0 && restored.Export(live.Session).Length == 0,
            "retrying the interrupted deletion prevents resurrection from an earlier backup");
    }
}
