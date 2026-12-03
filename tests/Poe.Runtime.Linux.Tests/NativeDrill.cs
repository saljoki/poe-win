using System.Diagnostics;
using System.Security.Cryptography;
using Poe.Contracts;
using Poe.Collaboration.Store;
using Poe.Runtime.Linux;
using static Checks;

internal static class NativeDrill
{
    const string State = "/var/lib/poe-rooms-linux-drill";
    static string Group(Guid nonce) => Sandbox.Cgroup(nonce);
    static string Boot => File.ReadAllText("/proc/sys/kernel/random/boot_id").Trim();

    internal static async Task<int> Run(string[] args)
    {
        if (args is not (["--native"] or ["--diagnose-unit"] or ["--before-reboot"] or ["--after-reboot"]) || !OperatingSystem.IsLinux() ||
            !Sandbox.Supported() || !File.Exists(State + "/disposable-only")) return 2;
        if (args[0] == "--after-reboot") { await Recover(); return 0; }
        var request = Request(Guid.NewGuid());
        if (args[0] == "--diagnose-unit")
        {
            using var process = Process.Start(Sandbox.Turn(Guid.NewGuid(), TimeSpan.FromSeconds(15), false))!;
            using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var output = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, bound.Token);
            var errors = process.StandardError.BaseStream.CopyToAsync(Console.OpenStandardError(), bound.Token);
            try { await TurnFrame.WriteAsync(process.StandardInput.BaseStream, request, bound.Token); }
            catch (IOException) { }
            await Task.WhenAll(output, errors, process.WaitForExitAsync(bound.Token));
            return process.ExitCode;
        }
        if (args[0] == "--before-reboot") { await LeaveClaim(); return 0; }
        using var canary = File.OpenHandle(State + "/credential.canary", FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Inheritable);
        var answer = await new LinuxTurnLauncher(request.RoomId, Agent).LaunchAsync(Agent, request, default);
        Check(answer.Status == TurnStatus.Success && answer.Answer == "Synthetic Linux assessment.",
            "installed launcher: dynamic UID, zero capabilities, closed host descriptors, private network, no protected state or credentials");
        foreach (bool timeout in new[] { false, true })
        {
            Guid nonce = Guid.NewGuid();
            using var cancel = new CancellationTokenSource();
            var launcher = new LinuxTurnLauncher(request.RoomId, Agent,
                (r, budget, ct) => LinuxTurnLauncher.RunUnitAsync(r, budget, ct, nonce, hold: true), TimeProvider.System);
            var turn = request with { DeadlineUtc = DateTimeOffset.UtcNow.AddSeconds(timeout ? 12 : 70) };
            var task = launcher.LaunchAsync(Agent, turn, cancel.Token);
            int[] pids = await WaitForTree(nonce, task);
            if (!timeout)
            {
                Guid peer = Guid.NewGuid();
                using var stopPeer = new CancellationTokenSource();
                var other = LinuxTurnLauncher.RunUnitAsync(Request(Guid.NewGuid()), TimeSpan.FromSeconds(80), stopPeer.Token, peer, hold: true);
                try
                {
                    var peers = await WaitForTree(peer, other);
                    Check(ChildUid(pids) != ChildUid(peers), "simultaneous rooms have separate host UIDs and exclusive scratch files");
                    cancel.Cancel(); stopPeer.Cancel();
                    try { await other; throw new Exception("Peer cancellation ignored"); }
                    catch (OperationCanceledException) { }
                    await WaitGone(peer, peers);
                }
                finally { stopPeer.Cancel(); cancel.Cancel(); }
            }
            var result = await task.WaitAsync(TimeSpan.FromSeconds(25));
            Check(result.Status == (timeout ? TurnStatus.TimedOut : TurnStatus.Cancelled), "native " + (timeout ? "deadline" : "cancel") + " produces the required stop");
            await WaitGone(nonce, pids);
        }
        return 0;
    }

    static async Task<int[]> WaitForTree(Guid nonce, Task result)
    {
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!bound.IsCancellationRequested)
        {
            if (result.IsCompleted) throw new InvalidOperationException("Held unit exited before its descendant was observed");
            string file = Path.Combine(Group(nonce), "cgroup.procs");
            if (File.Exists(file))
            {
                var pids = File.ReadAllLines(file).Select(int.Parse).ToArray();
                var child = pids.FirstOrDefault(pid => Command(pid).Contains("--child-fixture", StringComparison.Ordinal));
                if (child != 0 && pids.Any(pid => Command(pid).Contains("--hold-fixture", StringComparison.Ordinal)))
                {
                    Check(File.ReadAllText("/proc/" + child + "/status").Split('\n').Any(l => l.StartsWith("Uid:") &&
                        l.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)[1] is var uid && int.Parse(uid) is >= 61184 and <= 65519),
                        "descendant observed under a systemd dynamic UID inside the turn cgroup");
                    Check(Sandbox.LimitsEnforced(Group(nonce)), "actual turn cgroup has finite PID and memory limits and zero swap");
                    return pids;
                }
            }
            await Task.Delay(50, bound.Token);
        }
        throw new TimeoutException();
    }

    static string ChildUid(int[] pids)
    {
        int child = pids.Single(pid => Command(pid).Contains("--child-fixture", StringComparison.Ordinal));
        return File.ReadLines("/proc/" + child + "/status").Single(s => s.StartsWith("Uid:", StringComparison.Ordinal))
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)[1];
    }

    static string Command(int pid)
    {
        try { return File.ReadAllText("/proc/" + pid + "/cmdline"); }
        catch (IOException) { return ""; }
    }
    static async Task WaitGone(Guid nonce, int[] pids)
    {
        var timer = Stopwatch.StartNew();
        while (Directory.Exists(Group(nonce)) || pids.Any(p => Directory.Exists("/proc/" + p)))
        {
            if (timer.Elapsed > TimeSpan.FromSeconds(8))
            {
                foreach (int pid in pids.Where(p => Directory.Exists("/proc/" + p)))
                    Console.Error.WriteLine("Retained test PID: " + File.ReadAllText($"/proc/{pid}/stat"));
                throw new InvalidOperationException("Observed turn process or cgroup still present: " + nonce.ToString("N"));
            }
            await Task.Delay(50);
        }
        Check(true, "turn cgroup removed and all observed processes gone");
    }

    static async Task LeaveClaim()
    {
        var caller = new Caller(Guid.NewGuid());
        var input = new CreateRoom(Guid.NewGuid(), null, "reboot fixture", RoomMode.Roundtable,
            [new(Agent.AgentId, "Reviewer"), new(Guid.NewGuid(), "Peer")], RoomLimits.Pilot, Classification.NonSensitive);
        using var db = new SqliteRoomStore(State);
        var room = new Room(Guid.NewGuid(), null, input.Title, input.Mode, RoomState.Draft, 1, DateTimeOffset.UtcNow,
            input.Participants, input.Limits, input.Classification, "fixture.v1", Visibility.Room, [Agent.ProviderId]);
        room = await db.CreateAsync(caller, input, room, default);
        var brief = new PostMessage(room.Version, Guid.NewGuid(), [], MessageKind.Question, null, "Synthetic reboot brief");
        room = await db.AppendAsync(room.RoomId, room.Version, new(caller.ActorId, brief.IdempotencyKey, "post",
            Convert.ToHexStringLower(SHA256.HashData(Wire.Encode(brief)))), [new MessageWrite(Guid.NewGuid(), SenderKind.Operator,
            caller.ActorId, [], brief.Kind, null, null, brief.Content, [], "fixture", Visibility.Room)], default);
        var start = new RoomCommand(room.Version, Guid.NewGuid());
        room = await db.AppendAsync(room.RoomId, room.Version, new(caller.ActorId, start.IdempotencyKey, "start",
            Convert.ToHexStringLower(SHA256.HashData(Wire.Encode(start)))), [new StateWrite(RoomState.Running, RoomReasons.OperatorStart)], default);
        var req = Request(room.RoomId);
        var claim = await db.ClaimAsync(req, room.Version, default);
        Check(claim.Disposition == ClaimDisposition.Acquired, "before reboot: durable turn acquired");
        Guid nonce = Guid.NewGuid();
        var held = LinuxTurnLauncher.RunUnitAsync(req, TimeSpan.FromMinutes(2), default, nonce, hold: true);
        await WaitForTree(nonce, held);
        File.WriteAllLines(State + "/restart.fixture", [Boot, room.RoomId.ToString("D"), nonce.ToString("D")]);
        // The boot harness powers down this guest with its acquired turn outstanding.
        Console.WriteLine("POE_C10_READY_TO_REBOOT"); Console.Out.Flush();
        await Task.Delay(Timeout.Infinite);
    }

    static async Task Recover()
    {
        string[] saved = File.ReadAllLines(State + "/restart.fixture");
        Check(saved.Length == 3 && Boot != saved[0] && !Directory.Exists(Group(Guid.Parse(saved[2]))), "new boot, previous transient cgroup absent");
        var roomId = Guid.Parse(saved[1]);
        using var db = new SqliteRoomStore(State);
        Check((await db.RecoverIncompleteAsync(default)).SequenceEqual([roomId]), "reboot recovered exactly the one interrupted room");
        var events = (await db.ReadAsync(roomId, 0, 100, default)).Items;
        Check(events.Count(e => e.Kind == EventKind.TurnClaimed) == 1 && events.Count(e => e.Turn?.Status == TurnStatus.Unknown) == 1 &&
            events.Last().State == RoomState.Paused && (await db.RecoverIncompleteAsync(default)).IsEmpty,
            "reboot records Unknown/Paused once without replay");
    }
}
