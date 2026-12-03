using System.Buffers.Binary;
using Poe.Contracts;
using Poe.Runtime.Linux;

internal static class Checks
{
    // Advance monotonic time independently of timer delivery, as when its callback is queued.
    sealed class LateTimerClock : TimeProvider
    {
        internal long Ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Ticks;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch + TimeSpan.FromTicks(Ticks);
    }

    internal static readonly AgentRegistration Agent = new(Guid.Parse("3732aaad-1bac-414e-8b2c-fc703d271f64"),
        Guid.Parse("2f84b256-7006-4dbe-a312-b76058051f11"), "synthetic-v1", [Capability.StructuredResponse], "fixture.linux", true, Entitlement.Permitted);
    internal static TurnRequest Request(Guid room) => new(room, Guid.NewGuid(), Agent.AgentId, 1, TurnPurpose.InitialAssessment,
        RoomMode.Roundtable, "Reviewer", new([], false, null), DateTimeOffset.UtcNow.AddMinutes(3), []);
    internal static void Check(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException("FAIL " + description);
        Console.WriteLine("PASS " + description);
    }

    static async Task<int> Main(string[] args)
    {
        if (args.Length != 0) return await NativeDrill.Run(args);
        var req = Request(Guid.NewGuid());
        int calls = 0;
        var launcher = new LinuxTurnLauncher(req.RoomId, Agent, (_, budget, _) => {
            Check(budget <= TimeSpan.FromSeconds(720), "host bounds the provider deadline"); calls++;
            return Task.FromResult(new TurnResult(TurnStatus.Success, "offline", null, null, []));
        }, TimeProvider.System);
        Check((await launcher.LaunchAsync(Agent, req with { DeadlineUtc = DateTimeOffset.UtcNow.AddDays(1) }, default)).Status == TurnStatus.Success, "explicit synthetic registration reaches fixture");
        foreach (var bad in new[] { Agent with { ExecutionProfile = "native.codex" }, Agent with { ModelId = "other" },
            Agent with { Enabled = false }, Agent with { ProviderId = Guid.NewGuid() }, Agent with { AgentId = Guid.NewGuid() },
            Agent with { Capabilities = [Capability.ReadOnlyTools] }, Agent with { PolicyStatus = Entitlement.Unknown } })
            Check((await launcher.LaunchAsync(bad, req, default)).Status == TurnStatus.Denied, "untrusted registration refused");
        foreach (var (registration, offered, rule) in new[] {
            (Agent with { ExecutionProfile = "native.codex" }, Agent with { ExecutionProfile = "native.codex" }, "execution profile must be fixture.linux"),
            (Agent with { ModelId = "another-model" }, Agent with { ModelId = "another-model" }, "enrolled model must be synthetic-v1"),
            (Agent with { PolicyStatus = Entitlement.Denied }, Agent, "enrollment entitlement cannot be upgraded by caller"),
            (Agent with { Capabilities = [Capability.StructuredResponse, Capability.Streaming] },
             Agent with { Capabilities = [Capability.StructuredResponse, Capability.Streaming] }, "only structured-response capability may be enrolled")
        })
        {
            bool dispatched = false;
            var bound = new LinuxTurnLauncher(req.RoomId, registration, (_, _, _) => {
                dispatched = true;
                return Task.FromResult(new TurnResult(TurnStatus.Success, "fixture", null, null, []));
            }, TimeProvider.System);
            Check((await bound.LaunchAsync(offered, req, default)).Status == TurnStatus.Denied && !dispatched, rule);
        }
        var malformed = new LinuxTurnLauncher(req.RoomId, Agent,
            (_, _, _) => Task.FromResult(new TurnResult(TurnStatus.Success, null, null, null, [])), TimeProvider.System);
        Check((await malformed.LaunchAsync(Agent, req, default)).Status == TurnStatus.Denied,
            "malformed successful result is refused before release");
        var argsForTurn = Sandbox.Turn(Guid.NewGuid(), TimeSpan.FromMinutes(1), false).ArgumentList;
        int uts = argsForTurn.IndexOf("--unshare-uts");
        Check(uts >= 0 && argsForTurn.Skip(uts + 1).Take(2).SequenceEqual(["--hostname", "poe-room"]),
            "private UTS namespace has a fixed sandbox hostname");

        foreach (var bad in new[] { req with { RoomId = Guid.NewGuid() }, req with { AgentId = Guid.NewGuid() },
            req with { Mode = RoomMode.Debate }, req with { AllowedCapabilities = [Capability.ReadOnlyTools] } })
            Check((await launcher.LaunchAsync(Agent, bad, default)).Status == TurnStatus.Denied, "room/agent/grant mismatch refused");
        Check((await launcher.LaunchAsync(Agent, req with { DeadlineUtc = DateTimeOffset.UtcNow.AddSeconds(-1) }, default)).Status == TurnStatus.TimedOut, "expired turn refused before dispatch");
        Check((await launcher.LaunchAsync(Agent, req, new(true))).Status == TurnStatus.Cancelled && calls == 1, "pre-cancelled turn never starts");
        using var framed = new MemoryStream();
        await TurnFrame.WriteAsync(framed, req, default); framed.Position = 0;
        Check((await TurnFrame.ReadAsync<TurnRequest>(framed, default)).TurnId == req.TurnId, "frozen v1 IPC round trip");
        foreach (var (size, code) in new[] { (-1, ErrorCode.InvalidInput), (0, ErrorCode.InvalidInput), (Wire.MaxFrameBytes + 1, ErrorCode.TooLarge) })
        {
            var header = new byte[4]; BinaryPrimitives.WriteInt32LittleEndian(header, size);
            try { _ = await TurnFrame.ReadAsync<TurnRequest>(new MemoryStream(header), default); throw new Exception("Invalid length accepted"); }
            catch (ContractException e) { Check(e.Code == code, "bounded IPC length refused before body read"); }
        }
        foreach (var bytes in new[] { new byte[] { 10 }, new byte[] { 4, 0, 0, 0, 1 } })
        {
            try { _ = await TurnFrame.ReadAsync<TurnRequest>(new MemoryStream(bytes), default); throw new Exception("Truncated frame accepted"); }
            catch (EndOfStreamException) { Check(true, "truncated IPC frame refused"); }
        }
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var interrupted = new LinuxTurnLauncher(req.RoomId, Agent, async (_, _, ct) => {
            entered.SetResult(); await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("Cancelled dispatch resumed");
        }, TimeProvider.System);
        using (var caller = new CancellationTokenSource())
        {
            var pending = interrupted.LaunchAsync(Agent, req, caller.Token);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); caller.Cancel();
            Check((await pending).Status == TurnStatus.Cancelled, "in-flight cancellation reaches the running dispatch");
        }
        foreach (var status in new[] { TurnStatus.Success, TurnStatus.Denied })
        {
            var clock = new LateTimerClock();
            var late = new LinuxTurnLauncher(req.RoomId, Agent, (_, budget, _) => {
                clock.Ticks += budget.Ticks;
                return Task.FromResult(new TurnResult(status, status == TurnStatus.Success ? "late fixture" : null, null, null, []));
            }, clock);
            var expired = await late.LaunchAsync(Agent, req with { DeadlineUtc = clock.GetUtcNow().AddMinutes(1) }, default);
            Check(expired.Status == TurnStatus.TimedOut && expired.Answer == null, "drop " + status + " arriving at the deadline before timer delivery");
        }
        var uncertain = new LinuxTurnLauncher(req.RoomId, Agent, (_, _, _) => throw new CleanupUnverifiedException(new IOException()), TimeProvider.System);
        Check((await uncertain.LaunchAsync(Agent, req, default)).Status == TurnStatus.Unknown, "unverified cleanup is an unknown outcome");
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var values = new Dictionary<string,string> { ["pids.max"]="32", ["memory.max"]="268435456", ["memory.swap.max"]="0" };
            foreach (var (name, value) in values) File.WriteAllText(Path.Combine(directory.FullName, name), value);
            Check(Sandbox.LimitsEnforced(directory.FullName), "bounded kernel controls accepted");
            foreach (var (name, value) in values)
            {
                var file = Path.Combine(directory.FullName, name);
                foreach (var invalid in new[] { "max", "-1", "invalid", (long.Parse(value) + 1).ToString() })
                {
                    File.WriteAllText(file, invalid);
                    Check(!Sandbox.LimitsEnforced(directory.FullName), "unenforced " + name + " refused");
                }
                File.Delete(file);
                try { _ = Sandbox.LimitsEnforced(directory.FullName); throw new Exception("Missing resource file accepted"); }
                catch (FileNotFoundException) { Check(true, "missing " + name + " refuses"); }
                File.WriteAllText(file, value);
            }
        }
        finally { directory.Delete(true); }
        string stat = "101 (worker ) name) S " + string.Join(' ', Enumerable.Repeat("0", 18)) + " 120099 0";
        Check(NativeDrill.ParseStat(stat) == (120099UL, "S"), "process identity uses kernel start time after the full comm field");
        if (!Sandbox.Supported())
            Check((await new LinuxTurnLauncher(req.RoomId, Agent).LaunchAsync(Agent, req, default)).Status == TurnStatus.Denied, "unsupported host has no fallback");
        return 0;
    }
}
