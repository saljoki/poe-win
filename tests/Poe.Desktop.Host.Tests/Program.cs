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
    var sent = await Console.In.ReadToEndAsync();
    // Left running without a request: it ends with the host that left it.
    if (sent.Length == 0) return 0;
    var request = JsonSerializer.Deserialize<TurnRequest>(sent)!;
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

// The real seat's gate and hold record around a stand-in client, so a stopped or lost turn holds the seat as it does for the owner.
sealed class Fixture : INativeSeat
{
    readonly string mode;
    readonly GatedSeat seat;
    // Kept: with the last reference its input would close, and it would end too early.
    readonly Process? running;
    public DesktopSeatEnrollment Enrollment { get; }
    public Guid AgentId => seat.AgentId;
    public NativeSeatProvider Provider => seat.Provider;
    public SeatHoldKey HoldKey => seat.HoldKey;

    internal Fixture(NativeSeatProvider provider, string mode, string parent)
    {
        this.mode = mode;
        bool claude = provider == NativeSeatProvider.Claude;
        var approved = new AgentRegistration(new(claude ? "c95930c5-fd83-4440-bc11-11225816d433" : "c95930c5-fd83-4440-bc11-11225816d435"),
            new(claude ? "717384df-e80f-4883-83a4-9649a16fc15c" : "717384df-e80f-4883-83a4-9649a16fc15e"),
            "fixture-model", [Capability.StructuredResponse], "attended." + provider.ToString().ToLowerInvariant(), true, Entitlement.Permitted);
        var key = SeatHoldKey.Create(provider, "S-1-5-21-100-200-300-1001");
        var records = DesktopSession.PrivateChild(parent, "SeatHolds");
        if (!File.Exists(Path.Combine(records, key.Id + ".hold.json"))) SeatUsageHoldFile.Initialize(records, key);
        // Windows' own list in the packaged drill, as in production.
        ISeatProcessProbe processes = OperatingSystem.IsWindows() ? SeatLaunches.Probe : new OtherProcesses();
        Client Open(out SeatUsageHoldFile record)
        {
            record = SeatUsageHoldFile.Open(records, key);
            return new(approved, mode, parent, record.Recorder(processes).Started);
        }
        // What an earlier run can leave in the record alone: a launch whose client still runs, or a limit that a turn met too late.
        if (claude && mode is "unended" or "limited-late")
        {
            var earlier = Open(out var left);
            var launch = Guid.NewGuid();
            if (left.TryBegin(Guid.NewGuid(), launch) != SeatUsageAdmission.Admitted) throw new InvalidDataException();
            if (mode == "unended") running = earlier.Start();
            else left.End(launch, usageLimited: true);
        }
        var client = Open(out var own);
        seat = new(approved.AgentId, provider, key, client, own, null);
        Enrollment = new(this, approved, new string('b', 64), null, records, processes);
    }

    public Task<AgentRegistration> DiscoverAsync(CancellationToken ct) => seat.DiscoverAsync(ct);
    public Task<ProviderHealth> HealthAsync(CancellationToken ct) => throw new InvalidOperationException();
    public Task<NativeSeatStatus> StatusAsync(CancellationToken ct) => mode == "expired"
        ? Task.FromResult(new NativeSeatStatus(AgentId, Provider, NativeSeatAvailability.Denied, AttendedSeats.AuthorizationStaleCode)) : seat.StatusAsync(ct);
    public Task<TurnResult> InvokeAsync(TurnRequest request, CancellationToken ct) => seat.InvokeAsync(request, ct);

    sealed class OtherProcesses : ISeatProcessProbe
    {
        public IReadOnlyList<SeatProcess> List() => [.. Process.GetProcesses().Select(p => new SeatProcess((uint)p.Id, 0, p.ProcessName, null))];
    }

    sealed class Client(AgentRegistration approved, string mode, string parent, Action<uint> started) : IProviderAdapter
    {
        readonly string provider = approved.ExecutionProfile == "attended.claude" ? "Claude" : "Codex";
        public Task<AgentRegistration> DiscoverAsync(CancellationToken ct) => Task.FromResult(approved);
        public Task<ProviderHealth> HealthAsync(CancellationToken ct) => Task.FromResult(mode switch
            { "auth" => ProviderHealth.AuthRequired, "quota" => ProviderHealth.UsageLimited, _ => ProviderHealth.Ready });

        // The record has the process before that gets a request.
        internal Process Start()
        {
            var info = new ProcessStartInfo(Environment.ProcessPath!)
            {
                UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
                StandardInputEncoding = new UTF8Encoding(false), CreateNoWindow = true,
                ArgumentList = { "--stand-in", provider, parent, mode }
            };
            var process = Process.Start(info)!;
            started((uint)process.Id);
            return process;
        }

        public async Task<TurnResult> InvokeAsync(TurnRequest request, CancellationToken ct)
        {
            if (mode == "signedout") return new(TurnStatus.AuthRequired, null, null, NativeSeats.AuthCode, []);
            if (mode == "limited") return new(TurnStatus.UsageLimited, null, null, null, []);
            if (mode == "unknown") return new(TurnStatus.Unknown, null, null, "runtime.cleanup_unverified", []);
            // The first reviewer answers, and the second one's turn fails or runs out of time.
            if (provider == "Codex" && mode is "failed" or "tool" or "unverified" or "timeout")
                return mode == "timeout" ? new(TurnStatus.TimedOut, null, null, "runtime.deadline", [])
                    : new(TurnStatus.Failed, null, null, mode switch { "tool" => NativeTranscript.ToolCall, "unverified" => NativeTranscript.ClientUnverified, _ => NativeTranscript.Failure }, []);
            using var process = Start();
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
}
