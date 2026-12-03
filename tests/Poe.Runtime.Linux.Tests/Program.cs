using System.Buffers.Binary;
using Poe.Contracts;
using Poe.Runtime.Linux;

internal static class Checks
{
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
        if (!Sandbox.Supported())
            Check((await new LinuxTurnLauncher(req.RoomId, Agent).LaunchAsync(Agent, req, default)).Status == TurnStatus.Denied, "unsupported host has no fallback");
        return 0;
    }
}
