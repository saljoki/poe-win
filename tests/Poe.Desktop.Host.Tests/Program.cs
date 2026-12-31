using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Poe.Contracts;
using Poe.Providers;
using Poe.Runtime.Windows.Collaboration;
using PoeWin;

// This executable is staged outside the production bundle. It cannot invoke an installed provider.
if (args is ["--fixture-state-writer", var local]) return DesktopStateChecks.WriteUntilKilled(local);
if (args.Length == 0)
{
    DesktopStateChecks.Run();
    DesktopEnrollmentChecks.Run();
    // The portable matrix runs every Poe.*.Tests project from the repository root.
    var start = new ProcessStartInfo("pwsh")
    {
        UseShellExecute = false,
        ArgumentList = { "-NoProfile", "-NonInteractive", "-File", "tests/Desktop/PackagedJourney.ps1",
            "-PackageDirectory", "src/Poe.Desktop", "-FixtureHost", Environment.ProcessPath! }
    };
    using var child = Process.Start(start)!;
    await child.WaitForExitAsync();
    return child.ExitCode;
}
if (args is ["--stand-in", var provider, var standInParent, var standInMode])
{
    var request = JsonSerializer.Deserialize<TurnRequest>(await Console.In.ReadToEndAsync())!;
    request.Validate();
    // Test-only launch evidence: one line per stand-in process, written before any answer exists.
    File.AppendAllText(Path.Combine(standInParent, "launches.txt"), $"{provider} {request.Purpose}\n");
    if (standInMode == "gated")
    {
        // Hold the turn open until the journey releases it, so it can close or kill the host mid-turn.
        var release = Path.Combine(standInParent, "release");
        for (var waited = 0; !File.Exists(release); waited += 50)
        {
            if (waited > 40_000) return 9;
            await Task.Delay(50);
        }
    }
    var evidence = request.Context.Messages.Single(m => m.Kind == MessageKind.Evidence).Content;
    if (request.Role != provider || !evidence.Contains("+return x <= 16;") ||
        evidence.Contains("UNSTAGED") || evidence.Contains("UNTRACKED") ||
        request.AllowedCapabilities is not [Capability.StructuredResponse]) return 2;
    var independent = request.Purpose == TurnPurpose.InitialAssessment;
    if (independent == request.Context.Messages.Any(m => m.SenderKind == SenderKind.Agent)) return 3;
    string answer = request.Purpose switch
    {
        TurnPurpose.InitialAssessment => "limit.cs:1 accepts the excluded upper bound 16.",
        TurnPurpose.PeerReply => "Check the regression with x equal to 16.",
        TurnPurpose.Synthesis => "Restore the exclusive bound and test 16.",
        _ => throw new InvalidDataException()
    };
    Console.WriteLine(JsonSerializer.Serialize(new TurnResult(TurnStatus.Success, answer, null, null,
        independent && provider == "Claude" ? ["Confirm whether zero is valid."] : [])));
    return 0;
}
if (args is not ["--fixture-session", var parent, var mode]) return 2;
try
{
    var directory = DesktopSession.PrivateChild(parent, "History");
    var owner = new Caller(new Guid("14f074b8-6d76-411c-84a8-6909cd1b7831"));
    DesktopSeatEnrollment[] seats = mode == "history" ? [] :
        [new Fixture(NativeSeatProvider.Claude, mode, parent).Enrollment, new Fixture(NativeSeatProvider.Codex, mode, parent).Enrollment];
    return await DesktopSession.RunAsync(directory, owner, seats);
}
catch (Exception e) when (e is not OutOfMemoryException) { return 4; }

sealed class Fixture(NativeSeatProvider provider, string mode, string parent) : INativeSeat
{
    public NativeSeatProvider Provider => provider;
    public Guid AgentId => provider == NativeSeatProvider.Claude
        ? new("c95930c5-fd83-4440-bc11-11225816d433") : new("c95930c5-fd83-4440-bc11-11225816d435");
    public SeatHoldKey HoldKey { get; } = SeatHoldKey.Create(provider, "S-1-5-21-100-200-300-1001");
    public DesktopSeatEnrollment Enrollment => new(this, new(AgentId,
        provider == NativeSeatProvider.Claude ? new("717384df-e80f-4883-83a4-9649a16fc15c") : new("717384df-e80f-4883-83a4-9649a16fc15e"),
        "fixture-model", [Capability.StructuredResponse], "attended." + provider.ToString().ToLowerInvariant(),
        true, Entitlement.Permitted), new string('b', 64));
    public Task<AgentRegistration> DiscoverAsync(CancellationToken ct) => Task.FromResult(Enrollment.Approved);
    public Task<ProviderHealth> HealthAsync(CancellationToken ct) => throw new InvalidOperationException();
    // As the real seat: after a signed-out turn it reports AuthRequired until the host restarts.
    bool signedOut;
    public Task<NativeSeatStatus> StatusAsync(CancellationToken ct) => Task.FromResult(signedOut
        ? new NativeSeatStatus(AgentId, Provider, NativeSeatAvailability.AuthRequired, "seat.auth_required")
        : new NativeSeatStatus(AgentId, Provider,
            mode switch { "auth" => NativeSeatAvailability.AuthRequired, "quota" => NativeSeatAvailability.UsageHeld,
                "expired" => NativeSeatAvailability.Denied, "unended" => NativeSeatAvailability.Unknown, _ => NativeSeatAvailability.Ready },
            mode switch { "expired" => AttendedSeats.AuthorizationStaleCode, "unended" => "seat.unended_launch", _ => null }));

    public async Task<TurnResult> InvokeAsync(TurnRequest request, CancellationToken ct)
    {
        if (request.AgentId != AgentId) throw new InvalidDataException();
        if (mode == "signedout")
        {
            signedOut = true;
            return new(TurnStatus.AuthRequired, null, null, "seat.auth_required", []);
        }
        if (mode == "unknown") return new(TurnStatus.Unknown, null, null, "runtime.cleanup_unverified", []);
        // The first reviewer answers, and the second one's turn fails or runs out of time.
        if (provider == NativeSeatProvider.Codex && mode is "failed" or "tool" or "unverified" or "timeout")
            return mode == "timeout" ? new(TurnStatus.TimedOut, null, null, "runtime.deadline", [])
                : new(TurnStatus.Failed, null, null, mode switch { "tool" => NativeTranscript.ToolCall, "unverified" => NativeTranscript.ClientUnverified, _ => NativeTranscript.Failure }, []);
        var info = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
            StandardInputEncoding = new UTF8Encoding(false), CreateNoWindow = true,
            ArgumentList = { "--stand-in", Provider.ToString(), parent, mode }
        };
        using var process = Process.Start(info)!;
        try
        {
            await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(request));
            process.StandardInput.Close();
            var output = await process.StandardOutput.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);
            if (process.ExitCode != 0) throw new InvalidDataException();
            return JsonSerializer.Deserialize<TurnResult>(output)!;
        }
        finally { if (!process.HasExited) process.Kill(true); }
    }
}
