using System.Text;
using System.Text.Json;
using Poe.Contracts;
using Poe.Providers;
using Poe.Runtime.Windows.Collaboration;

namespace Poe.Rooms.BoundaryFixture;

// #190: the attended seat over a stand-in platform and a runner that counts every process it would start. Each refusal changes
// one thing in a rig that otherwise succeeds, and proves that nothing was launched, approved or admitted that should not be.
// All values are synthetic: no real account, organisation, e-mail, key or code.
internal static class AttendedSeatChecks
{
    const string Sid = "S-1-5-21-1111-2222-3333-1190", OtherSid = "S-1-5-21-1111-2222-3333-1191";
    const string Terms = "terms.check-2026-12-17";
    const string Org = "00000000-0000-4000-8000-000000000190", OtherOrg = "00000000-0000-4000-8000-000000000191";
    const string Canary = "C04-synthetic-secret-not-a-credential";
    static readonly string Good = new('c', 64);

    static string Exe(NativeFamily family) =>
        @"C:\Users\operator\AppData\Local\Programs\Stand-in\" + (family == NativeFamily.Claude ? "claude" : "codex") + ".exe";
    static NativeSeatProvider Provider(NativeFamily family) => family == NativeFamily.Claude ? NativeSeatProvider.Claude : NativeSeatProvider.Codex;
    static string Name(NativeFamily family) => family.ToString().ToLowerInvariant();

    internal static AttendedAuthorization Authorization(NativeFamily family, string terms = Terms) =>
        new(family, terms, DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddDays(30), true,
            family == NativeFamily.Claude ? ["max", "pro"] : ["chatgpt"]);

    static AttendedQualification Qualified(bool live = true, Func<NativeFamily, string?>? unsafeOf = null, Func<NativeFamily, string?>? terms = null) =>
        new(live, terms ?? (_ => Terms), _ => [Good], unsafeOf ?? (_ => null));

    static byte[] U(string text) => Encoding.UTF8.GetBytes(text);

    internal static AttendedProbeOutput ClaudeProbe(string org = Org, string plan = "max", DateTimeOffset? ends = null, string method = "claude.ai") =>
        new(null, 0, U("{\"loggedIn\":true,\"authMethod\":\"" + method + "\",\"apiProvider\":\"firstParty\",\"email\":\"operator@example.invalid\"," +
            "\"orgId\":\"" + org + "\",\"subscriptionType\":\"" + plan + "\",\"loginExpiresAt\":\"" +
            (ends ?? DateTimeOffset.UtcNow.AddDays(1)).UtcDateTime.ToString("O") + "\"}\n"), [], false);
    static AttendedProbeOutput CodexProbe(string line = "Logged in using ChatGPT", int exit = 0) => new(null, exit, [], U(line + "\n"), false);
    static AttendedProbeOutput SignedOut(NativeFamily family) => family == NativeFamily.Claude
        ? new(null, 1, U("{\"loggedIn\":false,\"authMethod\":\"none\",\"apiProvider\":\"firstParty\"}"), [], false)
        : CodexProbe("Not logged in", 1);
    static TurnResult Answer(string text = "Attended answer.") => new(TurnStatus.Success, text, null, null, []);
    static TurnResult Stopped(TurnStatus status, string code) => new(status, null, null, code, []);

    sealed class Platform : IAttendedPlatform
    {
        public bool Contained { get { Interlocked.Increment(ref Reads); return contained; } set => contained = value; }
        bool contained = true;
        public int Reads;
        public Func<AttendedToken> TokenOf = () => new(Sid, false, false);
        public Func<ManagedPolicyFinding?> PolicyOf = () => null;
        public Func<string?> DigestOf = () => Good;
        public AttendedToken Token() { Interlocked.Increment(ref Reads); return TokenOf(); }
        public ManagedPolicyFinding? Policy(NativeFamily family, string operatorSid) { Interlocked.Increment(ref Reads); return PolicyOf(); }
        public string? Digest(string path) { Interlocked.Increment(ref Reads); return DigestOf(); }
    }

    sealed class Runner(NativeFamily family) : IAttendedRunner
    {
        public int Probes, Turns;
        public readonly List<AttendedLaunch> Seen = [];
        public Func<AttendedLaunch, CancellationToken, Task<AttendedProbeOutput>> Probe =
            (_, _) => Task.FromResult(family == NativeFamily.Claude ? ClaudeProbe() : CodexProbe());
        public Func<AttendedLaunch, CancellationToken, Task<TurnResult>> Turn = (_, _) => Task.FromResult(Answer());
        public int Launches => Probes + Turns;
        public Task<AttendedProbeOutput> ProbeAsync(AttendedLaunch launch, CancellationToken cancellation)
        { Interlocked.Increment(ref Probes); lock (Seen) Seen.Add(launch); return Probe(launch, cancellation); }
        public Task<TurnResult> TurnAsync(AttendedLaunch launch, CancellationToken cancellation)
        { Interlocked.Increment(ref Turns); lock (Seen) Seen.Add(launch); return Turn(launch, cancellation); }
    }

    sealed class CountingHold(ISeatUsageHold inner) : ISeatUsageHold
    {
        public int Begins, Ends;
        public SeatUsageHoldState Read() => inner.Read();
        public SeatUsageAdmission TryBegin(Guid owner, Guid launch) { Interlocked.Increment(ref Begins); return inner.TryBegin(owner, launch); }
        public void End(Guid launch, bool usageLimited) { Interlocked.Increment(ref Ends); inner.End(launch, usageLimited); }
    }

    sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    // One seat's configuration. Build composes the seat; building again over the same hold directory is a host restart.
    sealed class Rig
    {
        public readonly NativeFamily Family;
        public readonly Guid Agent = Guid.NewGuid(), ProviderId = Guid.NewGuid();
        public string Executable;
        public AttendedAuthorization? Authorization;
        public AttendedQualification Qualification = Qualified();
        public readonly Platform Platform = new();
        public readonly Runner Runner;
        public readonly string Dir = NativeSeatChecks.NewDirectory();
        public readonly SeatHoldKey Key;
        public SeatUsageHoldFile Record = null!;
        public CountingHold Hold = null!;
        public int Approvals;
        public readonly List<TurnRequest> Approved = [];
        public Func<int, TurnRequest, CancellationToken, ValueTask<bool>> Approve = (_, _, _) => ValueTask.FromResult(true);
        public Func<string, bool> Screen = value => value.Contains(Canary, StringComparison.Ordinal);
        public TimeProvider? Clock;
        public TimeSpan? ApprovalWait;

        // Production refuses Codex as unsafe (ProductionSeats); a rig lifts that to exercise the rest of the Codex path.
        public Rig(NativeFamily family)
        {
            Family = family; Executable = Exe(family); Authorization = Authorization(family); Runner = new(family);
            Key = SeatHoldKey.Create(Provider(family), Sid);
            SeatUsageHoldFile.Initialize(Dir, Key);
        }

        public INativeSeat Build()
        {
            Record = SeatUsageHoldFile.Open(Dir, Key);
            Hold = new CountingHold(Record);
            return AttendedSeats.ForCheck(new(Family, Agent, ProviderId, "operator-default", Executable, Authorization), Sid, Hold,
                (request, cancellation) => { int n = Interlocked.Increment(ref Approvals); lock (Approved) Approved.Add(request); return Approve(n, request, cancellation); },
                Screen, Platform, Runner, Qualification, Clock, ApprovalWait);
        }

        public SeatUsageHoldState Store => SeatUsageHoldFile.Open(Dir, Key).Read();
        public bool Clear => Store is { Held: false, Pending.Count: 0 };
    }

    static TurnRequest Turn(Guid agent, double seconds = 120, TurnPurpose purpose = TurnPurpose.InitialAssessment,
        string content = "Review the summarised change for correctness.", string role = "reviewer")
    {
        var room = Guid.NewGuid();
        int round = purpose switch { TurnPurpose.InitialAssessment => 1, TurnPurpose.PeerReply => 2, _ => 3 };
        var message = new Message(Guid.NewGuid(), room, 1, SenderKind.Operator, Guid.NewGuid(), [], MessageKind.Question, null, null,
            DateTimeOffset.UtcNow, content, [], "operator", Visibility.Room);
        return new(room, Guid.NewGuid(), agent, round, purpose, RoomMode.Roundtable, role, new([message], false, null),
            DateTimeOffset.UtcNow.AddSeconds(seconds), [Capability.StructuredResponse]);
    }

    static void Refuses<T>(Action action, Action<bool, string> check, string message) where T : Exception
    {
        try { action(); check(false, message); }
        catch (T) { check(true, message); }
    }

    internal static async Task Run(Action<bool, string> check)
    {
        Production(check);
        await ProductionSeats(check);
        foreach (var family in new[] { NativeFamily.Claude, NativeFamily.Codex })
        {
            await Identity(check, family);
            await StaticRefusals(check, family);
            await Success(check, family);
            await ApprovalAndPrompt(check, family);
            await Probe(check, family);
            await TurnStops(check, family);
            await Recording(check, family);
            await Transcript(check, family);
        }
        await ClaudeAccount(check);
        await Recheck(check);
        Construction(check);
        Environment(check);
        SourceGuard(check);
    }

    static void Production(Action<bool, string> check)
    {
        var production = AttendedQualification.Production;
        check(!AttendedQualification.LiveExecution && !production.Live, "attended production: the live switch is off in this build");
        check(production.Unsafe(NativeFamily.Codex) == "codex.apply_patch_reads_operator_files" && production.Unsafe(NativeFamily.Claude) is null,
            "attended production: Codex is refused as unsafe under the operator's account; Claude is not");
        check(production.Terms(NativeFamily.Codex) is null && production.Terms(NativeFamily.Claude) == "anthropic.consumer-2025-10-08.code-legal-2026-12-17",
            "attended production: only the reviewed Claude terms revision is current; no Codex terms are");
        check(production.Digests(NativeFamily.Claude).SequenceEqual([NativeInvocation.Pinned(NativeFamily.Claude).Sha256]) &&
            production.Digests(NativeFamily.Codex).SequenceEqual([NativeInvocation.Pinned(NativeFamily.Codex).Sha256]),
            "attended production: only the audited client builds are admitted");
        check(AttendedQualification.MaxRecheckDays == 90 && AttendedQualification.SignInMargin == TimeSpan.FromMinutes(5),
            "attended production: authorisations are rechecked within 90 days; a sign-in must outlast the turn by five minutes");
        check(AttendedQualification.ApprovalWait == TimeSpan.FromSeconds(5),
            "attended production: the host answers each approval within five seconds, from consent it has already recorded");
    }

    // The production catalogue over a machine where everything else qualifies: nothing launches.
    static async Task ProductionSeats(Action<bool, string> check)
    {
        foreach (var (family, code) in new[] { (NativeFamily.Claude, AttendedSeats.LiveDisabledCode), (NativeFamily.Codex, AttendedSeats.ClientUnsafeCode) })
        {
            var rig = new Rig(family) { Qualification = AttendedQualification.Production };
            rig.Authorization = Authorization(family, AttendedQualification.ReviewedTerms(family) ?? "none");
            rig.Platform.DigestOf = () => NativeInvocation.Pinned(family).Sha256;
            var seat = rig.Build();
            var r = await seat.InvokeAsync(Turn(seat.AgentId), default);
            var status = await seat.StatusAsync(default);
            check(r.Status == TurnStatus.Denied && r.DiagnosticCode == code && status.Availability == NativeSeatAvailability.Denied && status.Code == code &&
                !(await seat.DiscoverAsync(default)).Enabled && rig.Runner.Launches == 0 && rig.Hold.Begins == 0 && rig.Approvals == 0,
                Name(family) + " attended production: a qualified machine is still refused with " + code + ", and nothing launches");
        }
        if (OperatingSystem.IsWindows())
        {
            // The public factory on this Windows host, with no owner authorisation: refused before any process.
            var hold = new CountingHold(new NoHold());
            foreach (var (family, code) in new[] { (NativeFamily.Claude, AttendedSeats.AuthorizationMissingCode), (NativeFamily.Codex, AttendedSeats.ClientUnsafeCode) })
            {
                INativeSeat seat;
                try { seat = AttendedSeats.Create(new(family, Guid.NewGuid(), Guid.NewGuid(), "m", Exe(family), null), hold, (_, _) => ValueTask.FromResult(true), _ => false); }
                catch (ArgumentException)
                {
                    using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
                    check(identity.User?.Value.StartsWith("S-1-5-21-", StringComparison.Ordinal) != true,
                        Name(family) + " attended factory: refused only because this account is not a local or domain account");
                    continue;
                }
                var status = await seat.StatusAsync(default);
                var r = await seat.InvokeAsync(Turn(seat.AgentId), default);
                check(status.Availability == NativeSeatAvailability.Denied && status.Code is { } c && (c == code || c == AttendedSeats.ContainmentCode) &&
                    r.Status == TurnStatus.Denied && hold.Begins == 0,
                    Name(family) + " attended factory: on Windows with no authorisation the seat is refused before admission");
            }
        }
        else
            Refuses<PlatformNotSupportedException>(() => AttendedSeats.Create(new(NativeFamily.Claude, Guid.NewGuid(), Guid.NewGuid(), "m", Exe(NativeFamily.Claude),
                null), new NoHold(), (_, _) => ValueTask.FromResult(true), _ => false), check, "attended factory: refused off Windows");
    }

    sealed class NoHold : ISeatUsageHold
    {
        public SeatUsageHoldState Read() => new(false, []);
        public SeatUsageAdmission TryBegin(Guid owner, Guid launch) => throw new InvalidOperationException("No admission expected");
        public void End(Guid launch, bool usageLimited) => throw new InvalidOperationException("No admission expected");
    }

    static async Task Identity(Action<bool, string> check, NativeFamily family)
    {
        string f = Name(family);
        var rig = new Rig(family); var seat = rig.Build();
        check(seat.AgentId == rig.Agent && seat.Provider == Provider(family) && seat.HoldKey == rig.Key && seat.HoldKey.Id == f + "-" + Sid,
            f + " attended: the seat carries its agent, provider and the operator account's hold key");
        var registration = await seat.DiscoverAsync(default);
        check(registration.AgentId == rig.Agent && registration.ProviderId == rig.ProviderId && registration.ModelId == "operator-default" &&
            registration.ExecutionProfile == "attended." + f && registration.Capabilities.SequenceEqual([Capability.StructuredResponse]) &&
            registration.Enabled && registration.PolicyStatus == Entitlement.Permitted,
            f + " attended: discovery is its own attended profile, text only, never a native.* route");
        for (int i = 0; i < 3; i++) { await seat.StatusAsync(default); await seat.HealthAsync(default); await seat.DiscoverAsync(default); }
        check((await seat.StatusAsync(default)) == new NativeSeatStatus(rig.Agent, Provider(family), NativeSeatAvailability.Ready, null) &&
            await seat.HealthAsync(default) == ProviderHealth.Ready && rig.Runner.Launches == 0 && rig.Approvals == 0 && rig.Hold.Begins == 0,
            f + " attended: discovery, health and status start no process, ask no approval and admit nothing");

        var wrong = await seat.InvokeAsync(Turn(Guid.NewGuid()), default);
        check(wrong.Status == TurnStatus.Denied && wrong.DiagnosticCode == NativeSeats.WrongAgentCode && rig.Runner.Launches == 0 && rig.Hold.Begins == 0,
            f + " attended: another agent's turn is refused before admission or launch");
        foreach (var (name, turn) in new (string, TurnRequest)[] {
            ("tools", Turn(rig.Agent) with { AllowedCapabilities = [Capability.StructuredResponse, Capability.ReadOnlyTools] }),
            ("streaming", Turn(rig.Agent) with { AllowedCapabilities = [Capability.Streaming] }),
            ("a debate", Turn(rig.Agent) with { Mode = RoomMode.Debate }) })
        {
            var r = await seat.InvokeAsync(turn, default);
            check(r.Status == TurnStatus.Denied && rig.Runner.Launches == 0 && rig.Approvals == 0 && rig.Clear, f + " attended: a turn asking for " + name + " never launches");
        }
        var expired = await seat.InvokeAsync(Turn(rig.Agent, seconds: -1), default);
        check(expired.Status == TurnStatus.TimedOut && rig.Runner.Launches == 0 && rig.Clear, f + " attended: an expired turn never launches");
        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            var r = await seat.InvokeAsync(Turn(rig.Agent), cancelled.Token);
            check(r.Status == TurnStatus.Cancelled && rig.Runner.Launches == 0 && rig.Clear, f + " attended: a cancelled turn never launches");
        }
    }

    // Every refusal that needs no process: Denied with its code from status and invoke, disabled in discovery, and nothing
    // launched, approved or admitted.
    static async Task StaticRefusals(Action<bool, string> check, NativeFamily family)
    {
        string f = Name(family);
        var now = DateTimeOffset.UtcNow;
        AttendedAuthorization A(Func<AttendedAuthorization, AttendedAuthorization> change) => change(Authorization(family));
        var other = family == NativeFamily.Claude ? NativeFamily.Codex : NativeFamily.Claude;
        var cases = new List<(string Name, string Code, Action<Rig> Setup)> {
            ("live execution off", AttendedSeats.LiveDisabledCode, r => r.Qualification = Qualified(live: false)),
            ("an unsafe client family", AttendedSeats.ClientUnsafeCode, r => r.Qualification = Qualified(unsafeOf: _ => "unsafe")),
            ("an uncontained host", AttendedSeats.ContainmentCode, r => r.Platform.Contained = false),
            ("no owner authorisation", AttendedSeats.AuthorizationMissingCode, r => r.Authorization = null),
            ("overage not attested off", AttendedSeats.BillingUnverifiedCode, r => r.Authorization = A(a => a with { OverageOff = false })),
            ("another family's authorisation", AttendedSeats.AuthorizationStaleCode, r => r.Authorization = A(a => a with { Family = other })),
            ("another terms revision", AttendedSeats.AuthorizationStaleCode, r => r.Authorization = A(a => a with { TermsRevision = Terms + "-old" })),
            ("no reviewed terms for the family", AttendedSeats.AuthorizationStaleCode, r => r.Qualification = Qualified(terms: _ => null)),
            ("a decision in the future", AttendedSeats.AuthorizationStaleCode, r => r.Authorization = A(a => a with { DecidedUtc = now.AddHours(1) })),
            ("a passed recheck date", AttendedSeats.AuthorizationStaleCode,
                r => r.Authorization = A(a => a with { DecidedUtc = now.AddDays(-40), RecheckUtc = now.AddMinutes(-1) })),
            ("a recheck beyond 90 days", AttendedSeats.AuthorizationStaleCode, r => r.Authorization = A(a => a with { RecheckUtc = a.DecidedUtc.AddDays(91) })),
            ("a local-time decision", AttendedSeats.AuthorizationStaleCode, r => r.Authorization = A(a => a with { DecidedUtc = a.DecidedUtc.ToOffset(TimeSpan.FromHours(1)) })),
            ("a local-time recheck", AttendedSeats.AuthorizationStaleCode, r => r.Authorization = A(a => a with { RecheckUtc = a.RecheckUtc.ToOffset(TimeSpan.FromHours(-5)) })),
            ("no decision time", AttendedSeats.AuthorizationStaleCode, r => r.Authorization = A(a => a with { DecidedUtc = default })),
            ("no plans", AttendedSeats.AuthorizationStaleCode, r => r.Authorization = A(a => a with { Plans = [] })),
            ("default plans", AttendedSeats.AuthorizationStaleCode, r => r.Authorization = A(a => a with { Plans = default })),
            ("nine plans", AttendedSeats.AuthorizationStaleCode, r => r.Authorization = A(a => a with { Plans = [.. Enumerable.Range(0, 9).Select(i => "p" + i)] })),
            ("a plan in upper case", AttendedSeats.AuthorizationStaleCode, r => r.Authorization = A(a => a with { Plans = ["Max"] })),
            ("an empty plan", AttendedSeats.AuthorizationStaleCode, r => r.Authorization = A(a => a with { Plans = [""] })),
            ("a null plan", AttendedSeats.AuthorizationStaleCode, r => r.Authorization = A(a => a with { Plans = [null!] })),
            ("a plan with a space", AttendedSeats.AuthorizationStaleCode, r => r.Authorization = A(a => a with { Plans = ["max plan"] })),
            ("an unreadable executable", AttendedSeats.ClientUnqualifiedCode, r => r.Platform.DigestOf = () => null),
            ("an unaudited build", AttendedSeats.ClientUnqualifiedCode, r => r.Platform.DigestOf = () => new string('d', 64)),
            ("an elevated token", AttendedSeats.IdentityUnsafeCode, r => r.Platform.TokenOf = () => new(Sid, true, false)),
            ("a full administrator token", AttendedSeats.IdentityUnsafeCode, r => r.Platform.TokenOf = () => new(Sid, false, true)),
            ("another account", AttendedSeats.IdentityUnsafeCode, r => r.Platform.TokenOf = () => new(OtherSid, false, false)),
            ("an account with no SID", AttendedSeats.IdentityUnsafeCode, r => r.Platform.TokenOf = () => new(null, false, false)),
            ("an unreadable token", AttendedSeats.IdentityUnsafeCode, r => r.Platform.TokenOf = () => throw new UnauthorizedAccessException()),
            ("a managed policy source", AttendedSeats.PolicyCode,
                r => r.Platform.PolicyOf = () => new(ManagedPolicy.AttendedSources.Last(s => s.Family == family), ManagedSourceState.Present)),
            ("an unreadable policy probe", AttendedSeats.PolicyCode, r => r.Platform.PolicyOf = () => throw new IOException()),
            // Order: the first refusal in the documented order wins.
            ("an uncontained host with no authorisation", AttendedSeats.ContainmentCode, r => { r.Platform.Contained = false; r.Authorization = null; }),
            ("an unsafe family with no authorisation", AttendedSeats.ClientUnsafeCode,
                r => { r.Qualification = Qualified(unsafeOf: _ => "unsafe"); r.Authorization = null; }),
            ("live off on an elevated token", AttendedSeats.IdentityUnsafeCode,
                r => { r.Qualification = Qualified(live: false); r.Platform.TokenOf = () => new(Sid, true, false); }),
        };
        string folder = @"C:\Users\operator\AppData\Local\Programs\Stand-in\";
        foreach (var (name, path) in new[] {
            ("a relative path", f + ".exe"), ("Node", folder + "node.exe"), ("a command script", folder + f + ".cmd"),
            ("the other family's client", folder + Name(other) + ".exe"), ("the drill stand-in", folder + "Poe.Rooms.SeatFixture.exe"),
            ("a share", @"\\server\share\" + f + ".exe"), ("a device name", @"C:\CON\" + f + ".exe"), ("a trailing dot", folder + f + ".exe."),
            ("a trailing-dot folder", @"C:\Users\operator.\" + f + ".exe"), ("forward slashes", "C:/Users/operator/" + f + ".exe"),
            ("an alternate stream", folder + f + ".exe:stream"), ("a parent step", @"C:\Users\..\operator\" + f + ".exe"), ("empty", "") })
            cases.Add(("an executable at " + name, AttendedSeats.ClientUnqualifiedCode, r => r.Executable = path));

        foreach (var (name, code, setup) in cases)
        {
            var rig = new Rig(family);
            setup(rig);
            var seat = rig.Build();
            var status = await seat.StatusAsync(default);
            var health = await seat.HealthAsync(default);
            var registration = await seat.DiscoverAsync(default);
            var result = await seat.InvokeAsync(Turn(rig.Agent), default);
            check(result.Status == TurnStatus.Denied && result.DiagnosticCode == code && status.Availability == NativeSeatAvailability.Denied &&
                status.Code == code && health == ProviderHealth.Denied && !registration.Enabled &&
                rig.Runner.Launches == 0 && rig.Approvals == 0 && rig.Hold.Begins == 0 && rig.Clear,
                f + " attended: " + name + " is refused with " + code + " before approval, admission or any launch");
        }
        // Accepted variations, so the table above refuses for the reason it names.
        foreach (var (name, setup) in new (string, Action<Rig>)[] {
            ("an upper-case digest", r => r.Platform.DigestOf = () => Good.ToUpperInvariant()),
            ("a lower-case SID", r => r.Platform.TokenOf = () => new(Sid.ToLowerInvariant(), false, false)),
            ("eight plans", r => r.Authorization = r.Authorization! with { Plans = [.. r.Authorization.Plans, .. Enumerable.Range(0, 8 - r.Authorization.Plans.Length).Select(i => "p" + i)] }),
            ("a recheck at exactly 90 days", r => r.Authorization = r.Authorization! with { RecheckUtc = r.Authorization.DecidedUtc.AddDays(90) }) })
        {
            var rig = new Rig(family); setup(rig);
            check((await rig.Build().StatusAsync(default)).Availability == NativeSeatAvailability.Ready, f + " attended: " + name + " is accepted");
        }
    }

    static async Task Success(Action<bool, string> check, NativeFamily family)
    {
        string f = Name(family);
        {
            var rig = new Rig(family); var seat = rig.Build();
            int pendingAtProbe = -1, pendingAtTurn = -1;
            var probe = rig.Runner.Probe; var answer = rig.Runner.Turn;
            rig.Runner.Probe = (l, c) => { pendingAtProbe = rig.Store.Pending.Count; return probe(l, c); };
            rig.Runner.Turn = (l, c) => { pendingAtTurn = rig.Store.Pending.Count; return answer(l, c); };
            var turn = Turn(rig.Agent);
            var r = await seat.InvokeAsync(turn, default);
            check(r.Status == TurnStatus.Success && r.Answer == "Attended answer." && rig.Runner.Probes == 1 && rig.Runner.Turns == 1,
                f + " attended: a turn starts exactly one login probe and exactly one turn process");
            check(rig.Approvals == 2 && rig.Approved.All(a => ReferenceEquals(a, turn)),
                f + " attended: the host's approval is asked twice, for this exact turn: before anything starts and before the turn process");
            check(pendingAtProbe == 1 && pendingAtTurn == 1 && rig.Clear && rig.Hold.Begins == 1 && rig.Hold.Ends == 1,
                f + " attended: the launch is admitted durably before the probe and ended once after the turn");
            var (p, t) = (rig.Runner.Seen[0], rig.Runner.Seen[1]);
            check(p.Kind == AttendedLaunchKind.Probe && p.Family == family && p.Executable == rig.Executable && p.OperatorSid == Sid &&
                p.Digests.SequenceEqual([Good]) && p.Arguments.SequenceEqual(AttendedLoginProbe.Arguments(family)) && p.Input.Length == 0,
                f + " attended: the probe is the fixed status command of the enrolled executable, with no input");
            check(t.Kind == AttendedLaunchKind.Turn && t.Family == family && t.Executable == rig.Executable && t.OperatorSid == Sid &&
                t.Digests.SequenceEqual([Good]) && t.Arguments.SequenceEqual(NativeInvocation.Arguments(family)),
                f + " attended: the turn is the fixed tool-off vector of the isolated seat");
            string prompt = Encoding.UTF8.GetString(t.Input);
            using var document = JsonDocument.Parse(prompt);
            check(prompt == new RoomPrompt(rig.Screen).Render(turn) &&
                document.RootElement.GetProperty("messages").EnumerateArray().All(m => m.GetProperty("trust").GetString() == "untrusted"),
                f + " attended: the turn's only input is the rendered room prompt, every room message framed as untrusted data");
            check((await seat.StatusAsync(default)).Availability == NativeSeatAvailability.Ready, f + " attended: the seat is Ready after a turn");
        }
        // Initial turns, peer replies and synthesis: each its own probe and turn, the result returned unchanged for the engine to attribute.
        {
            var rig = new Rig(family); var seat = rig.Build();
            var peer = Guid.NewGuid();
            rig.Runner.Turn = (l, _) => Task.FromResult(new TurnResult(TurnStatus.Success, "Reply for " + l.Kind, null, null, [],
                new PeerReply(MessageKind.Question, [peer], null)));
            foreach (var purpose in Enum.GetValues<TurnPurpose>())
            {
                var r = await seat.InvokeAsync(Turn(rig.Agent, purpose: purpose), default);
                check(r.Status == TurnStatus.Success && r.Reply is { } reply && reply.RecipientIds.SequenceEqual([peer]),
                    f + " attended: a " + purpose + " turn returns the client's result unchanged");
            }
            check(rig.Runner.Probes == 3 && rig.Runner.Turns == 3 && rig.Clear, f + " attended: three purposes, three probes, three turns, no retry");
        }
        // Concurrent turns on one seat: each admitted, probed, run and ended once, one at a time. Two clients of one operator
        // profile would otherwise share its sign-in and settings files, and one turn's probe could vouch for another's process.
        {
            var rig = new Rig(family); var seat = rig.Build();
            int active = 0, most = 0, approvalsInside = 0;
            void Enter() { int now = Interlocked.Increment(ref active); int seen; while ((seen = most) < now && Interlocked.CompareExchange(ref most, now, seen) != seen) { } }
            var probe = rig.Runner.Probe;
            rig.Runner.Probe = async (l, c) => { Enter(); try { await Task.Delay(10, c); return await probe(l, c); } finally { Interlocked.Decrement(ref active); } };
            rig.Runner.Turn = async (_, c) => { Enter(); try { await Task.Delay(20, c); return Answer(); } finally { Interlocked.Decrement(ref active); } };
            rig.Approve = (_, _, _) => { if (Volatile.Read(ref active) != 0) Interlocked.Increment(ref approvalsInside); return ValueTask.FromResult(true); };
            var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => seat.InvokeAsync(Turn(rig.Agent), default)));
            check(results.All(r => r.Status == TurnStatus.Success) && rig.Runner.Probes == 6 && rig.Runner.Turns == 6 && rig.Approvals == 12 && rig.Clear,
                f + " attended: concurrent turns are each approved twice, probed and run once");
            check(most == 1 && approvalsInside == 0, f + " attended: one seat runs one probe or turn process at a time, and approves no turn while another runs");
        }
        // A turn waiting for the seat ends at its own deadline with nothing started, and the running turn is unaffected.
        {
            var rig = new Rig(family); var seat = rig.Build();
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            rig.Runner.Turn = async (_, c) => { started.TrySetResult(); await release.Task.WaitAsync(c); return Answer(); };
            var first = seat.InvokeAsync(Turn(rig.Agent), default);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var waiting = await seat.InvokeAsync(Turn(rig.Agent, seconds: 0.5), default);
            check(waiting.Status == TurnStatus.TimedOut && rig.Runner.Probes == 1 && rig.Runner.Turns == 1 && rig.Approvals == 2,
                f + " attended: a turn queued behind a running one times out at its deadline with no approval, probe or process of its own");
            release.SetResult();
            check((await first).Status == TurnStatus.Success && rig.Clear, f + " attended: the running turn completes and both launches end");
        }
        // A turn refused at dispatch does not queue: the static checks run before it waits for the seat.
        {
            var rig = new Rig(family); var seat = rig.Build();
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            rig.Runner.Turn = async (_, c) => { started.TrySetResult(); await release.Task.WaitAsync(c); return Answer(); };
            var first = seat.InvokeAsync(Turn(rig.Agent), default);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            int reads = 0;
            rig.Platform.TokenOf = () => Interlocked.Increment(ref reads) == 1 ? new(Sid, false, false) : new(Sid, true, false);
            var refused = await seat.InvokeAsync(Turn(rig.Agent), default).WaitAsync(TimeSpan.FromSeconds(10));
            rig.Platform.TokenOf = () => new(Sid, false, false);
            release.SetResult();
            check(refused.DiagnosticCode == AttendedSeats.IdentityUnsafeCode && (await first).Status == TurnStatus.Success &&
                rig.Runner.Probes == 1 && rig.Runner.Turns == 1 && rig.Approvals == 2 && rig.Clear,
                f + " attended: a turn refused at dispatch returns at once instead of queueing behind a running turn");
        }
        // The machine changing while a turn waits for the seat: decided again once the seat is free, before approval.
        {
            var rig = new Rig(family); var seat = rig.Build();
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            rig.Runner.Turn = async (_, c) => { started.TrySetResult(); await release.Task.WaitAsync(c); return Answer(); };
            var first = seat.InvokeAsync(Turn(rig.Agent), default);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var queued = seat.InvokeAsync(Turn(rig.Agent), default);
            await Task.Delay(200);
            check(!queued.IsCompleted, f + " attended: a second turn waits while the first runs");
            rig.Platform.PolicyOf = () => new(ManagedPolicy.Sources[0], ManagedSourceState.Present);
            release.SetResult();
            var r = await queued.WaitAsync(TimeSpan.FromSeconds(10));
            check((await first).Status == TurnStatus.Success && r.DiagnosticCode == AttendedSeats.PolicyCode && rig.Runner.Probes == 1 &&
                rig.Runner.Turns == 1 && rig.Approvals == 2 && rig.Clear,
                f + " attended: a managed policy that appears while a turn queues refuses it with no approval or process");
        }
    }

    static async Task ApprovalAndPrompt(Action<bool, string> check, NativeFamily family)
    {
        string f = Name(family);
        foreach (var (name, approve, probes) in new (string, Func<int, TurnRequest, CancellationToken, ValueTask<bool>>, int)[] {
            ("refused before anything starts", (_, _, _) => ValueTask.FromResult(false), 0),
            ("failing before anything starts", (_, _, _) => throw new InvalidOperationException("host"), 0),
            ("faulted before anything starts", (_, _, _) => ValueTask.FromException<bool>(new IOException("host")), 0),
            ("withdrawn after the probe", (n, _, _) => ValueTask.FromResult(n == 1), 1),
            ("failing after the probe", (n, _, _) => n == 1 ? ValueTask.FromResult(true) : throw new InvalidOperationException("host"), 1) })
        {
            var rig = new Rig(family) { Approve = approve }; var seat = rig.Build();
            var r = await seat.InvokeAsync(Turn(rig.Agent), default);
            check(r.Status == TurnStatus.Denied && r.DiagnosticCode == AttendedSeats.ApprovalStaleCode && rig.Runner.Probes == probes && rig.Runner.Turns == 0 &&
                rig.Clear && (await seat.StatusAsync(default)).Availability == NativeSeatAvailability.Ready,
                f + " attended: an approval " + name + " refuses with no turn process and leaves the seat Ready");
        }
        {
            var rig = new Rig(family) { Approve = async (_, _, c) => { await Task.Delay(Timeout.Infinite, c); return true; } };
            var seat = rig.Build();
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
            var r = await seat.InvokeAsync(Turn(rig.Agent), cts.Token);
            check(r.Status == TurnStatus.Cancelled && rig.Runner.Launches == 0 && rig.Clear, f + " attended: cancelling while approval waits launches nothing");
            var timed = await seat.InvokeAsync(Turn(rig.Agent, seconds: 0.4), default);
            check(timed.Status == TurnStatus.TimedOut && rig.Runner.Launches == 0 && rig.Clear, f + " attended: the deadline passing while approval waits launches nothing");
        }
        // Each approval is bounded: a host that does not answer in time refuses the turn, and the probe-to-turn gap stays short.
        foreach (var (name, hangAt, probes) in new[] { ("before anything starts", 1, 0), ("after the probe", 2, 1) })
        {
            var never = new TaskCompletionSource<bool>();
            CancellationToken given = default;
            var rig = new Rig(family) { ApprovalWait = TimeSpan.FromSeconds(1) };
            rig.Approve = (n, _, c) => { if (n != hangAt) return ValueTask.FromResult(true); given = c; return new(never.Task); };
            var seat = rig.Build();
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var r = await seat.InvokeAsync(Turn(rig.Agent), default).WaitAsync(TimeSpan.FromSeconds(30));
            check(r.Status == TurnStatus.Denied && r.DiagnosticCode == AttendedSeats.ApprovalStaleCode && watch.Elapsed < TimeSpan.FromSeconds(10) &&
                rig.Runner.Probes == probes && rig.Runner.Turns == 0 && rig.Clear && given.IsCancellationRequested,
                f + " attended: an approval unanswered " + name + " past its bound refuses, cancels the host's wait and starts no turn process");
        }
        {
            var rig = new Rig(family) { ApprovalWait = TimeSpan.FromSeconds(1) };
            rig.Approve = async (_, _, c) => { await Task.Delay(Timeout.Infinite, c); return true; };
            var seat = rig.Build();
            var r = await seat.InvokeAsync(Turn(rig.Agent), default).WaitAsync(TimeSpan.FromSeconds(30));
            check(r.Status == TurnStatus.Denied && r.DiagnosticCode == AttendedSeats.ApprovalStaleCode && rig.Runner.Launches == 0 && rig.Clear,
                f + " attended: a host that stops waiting at the bound refuses the turn, not cancels it");
        }
        // #191 review: consent that arrives after the bound is not consent. The bound here is one second, not 100 ms, so that the
        // approvals answered at once never race it while other cases hold thread-pool threads. The host's callback may block before it returns its
        // ValueTask; the seat must neither wait for it past the bound nor accept the answer it gives late.
        foreach (var (at, probes) in new[] { (1, 0), (2, 1) })
        {
            string when = at == 1 ? "before anything starts" : "after the probe";
            // Deterministic: the yes is in hand at once, but the seat's clock says the bound has passed.
            {
                var clock = new Clock(DateTimeOffset.UtcNow);
                var rig = new Rig(family) { Clock = clock, ApprovalWait = TimeSpan.FromSeconds(1) };
                rig.Approve = (n, _, _) => { if (n == at) clock.Now += TimeSpan.FromSeconds(2); return ValueTask.FromResult(true); };
                var seat = rig.Build();
                var r = await seat.InvokeAsync(Turn(rig.Agent), default).WaitAsync(TimeSpan.FromSeconds(30));
                check(r.Status == TurnStatus.Denied && r.DiagnosticCode == AttendedSeats.ApprovalStaleCode && rig.Runner.Probes == probes &&
                    rig.Runner.Turns == 0 && rig.Clear,
                    f + " attended: a yes returned " + when + " once the seat's clock is past the bound is refused as stale with no turn process");
            }
            {
                var rig = new Rig(family) { ApprovalWait = TimeSpan.FromSeconds(1) };
                rig.Approve = (n, _, c) => { if (n == at) c.WaitHandle.WaitOne(5000); return ValueTask.FromResult(true); };
                var seat = rig.Build();
                var r = await Task.Run(() => seat.InvokeAsync(Turn(rig.Agent), default)).WaitAsync(TimeSpan.FromSeconds(30));
                check(r.Status == TurnStatus.Denied && r.DiagnosticCode == AttendedSeats.ApprovalStaleCode && rig.Runner.Probes == probes &&
                    rig.Runner.Turns == 0 && rig.Clear,
                    f + " attended: a synchronous yes given " + when + " after the bound expired is refused as stale with no turn process");
            }
            {
                using var latch = new ManualResetEventSlim(false);
                var rig = new Rig(family) { ApprovalWait = TimeSpan.FromSeconds(1) };
                rig.Approve = (n, _, _) => { if (n == at) latch.Wait(); return ValueTask.FromResult(true); };
                var seat = rig.Build();
                try
                {
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    var r = await Task.Run(() => seat.InvokeAsync(Turn(rig.Agent), default)).WaitAsync(TimeSpan.FromSeconds(10));
                    check(r.Status == TurnStatus.Denied && r.DiagnosticCode == AttendedSeats.ApprovalStaleCode && watch.Elapsed < TimeSpan.FromSeconds(5) &&
                        rig.Runner.Probes == probes && rig.Runner.Turns == 0 && rig.Clear,
                        f + " attended: a host callback blocked " + when + " does not hold dispatch past the bound");
                    latch.Set();
                    await Task.Delay(300);
                    check(rig.Runner.Probes == probes && rig.Runner.Turns == 0 && rig.Approvals == at && rig.Clear,
                        f + " attended: the blocked callback answering yes later launches nothing");
                }
                finally { latch.Set(); }
            }
        }
        // A host callback that blocks synchronously still yields to the caller's cancellation and the turn deadline.
        {
            var rig = new Rig(family) { Approve = (_, _, c) => { c.WaitHandle.WaitOne(); return ValueTask.FromResult(true); } };
            var seat = rig.Build();
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
            var r = await Task.Run(() => seat.InvokeAsync(Turn(rig.Agent), cts.Token)).WaitAsync(TimeSpan.FromSeconds(10));
            var timed = await Task.Run(() => seat.InvokeAsync(Turn(rig.Agent, seconds: 0.4), default)).WaitAsync(TimeSpan.FromSeconds(10));
            check(r.Status == TurnStatus.Cancelled && timed.Status == TurnStatus.TimedOut && rig.Runner.Launches == 0 && rig.Clear,
                f + " attended: a blocking approval ends with the caller's cancellation or the deadline, never as consent");
        }
        // Cancellation that arrives while the host approves the probe: nothing starts.
        {
            using var cts = new CancellationTokenSource();
            var rig = new Rig(family) { Approve = (n, _, _) => { if (n == 1) cts.Cancel(); return ValueTask.FromResult(true); } };
            var seat = rig.Build();
            var r = await seat.InvokeAsync(Turn(rig.Agent), cts.Token);
            check(r.Status == TurnStatus.Cancelled && rig.Runner.Launches == 0 && rig.Clear,
                f + " attended: a turn cancelled during the first approval starts no probe");
        }
        // The machine changing while the host approves: the static checks run again before the probe and before the turn.
        foreach (var at in new[] { 1, 2 })
            foreach (var (name, change, code) in new (string, Action<Rig>, string)[] {
                ("a managed policy appearing", r => r.Platform.PolicyOf = () => new(ManagedPolicy.Sources[0], ManagedSourceState.Present), AttendedSeats.PolicyCode),
                ("the token becoming elevated", r => r.Platform.TokenOf = () => new(Sid, true, false), AttendedSeats.IdentityUnsafeCode),
                ("containment lost", r => r.Platform.Contained = false, AttendedSeats.ContainmentCode),
                ("the authorisation passing its recheck date", r => ((Clock)r.Clock!).Now = ((Clock)r.Clock!).Now.AddDays(31), AttendedSeats.AuthorizationStaleCode) })
            {
                var rig = new Rig(family) { Clock = new Clock(DateTimeOffset.UtcNow) };
                rig.Approve = (n, _, _) => { if (n == at) change(rig); return ValueTask.FromResult(true); };
                var seat = rig.Build();
                var r = await seat.InvokeAsync(Turn(rig.Agent), default);
                int probes = at == 1 ? 0 : 1;
                check(r.Status == TurnStatus.Denied && r.DiagnosticCode == code && rig.Runner.Probes == probes && rig.Runner.Turns == 0 &&
                    rig.Approvals == at && rig.Clear,
                    f + " attended: " + name + " during the " + (at == 1 ? "first approval refuses with " + code + " and no process at all"
                        : "second approval refuses with " + code + " and no turn process"));
            }
        foreach (var (name, turn) in new (string, Func<Guid, TurnRequest>)[] {
            ("a host-screened credential in a message", a => Turn(a, content: "Use " + Canary + " here.")),
            ("a credential-shaped key in a message", a => Turn(a, content: "key AIza" + new string('Q', 35))),
            ("a credential in the role", a => Turn(a, role: "reviewer " + Canary)) })
        {
            var rig = new Rig(family); var seat = rig.Build();
            var r = await seat.InvokeAsync(turn(rig.Agent), default);
            check(r.Status == TurnStatus.Denied && r.DiagnosticCode == AttendedSeats.PromptRejectedCode && r.Answer is null &&
                rig.Runner.Launches == 0 && rig.Approvals == 0 && rig.Clear,
                f + " attended: " + name + " is refused before approval or any process, and is not echoed");
        }
    }

    static async Task Probe(Action<bool, string> check, NativeFamily family)
    {
        string f = Name(family);
        var cases = new List<(string Name, TurnStatus Status, string Code, Func<AttendedProbeOutput> Output)> {
            ("an overflowing probe", TurnStatus.Denied, AttendedSeats.BillingUnverifiedCode,
                () => family == NativeFamily.Claude ? ClaudeProbe() with { Overflow = true } : CodexProbe() with { Overflow = true }),
            ("an empty probe", TurnStatus.Denied, AttendedSeats.BillingUnverifiedCode, () => new(null, 0, [], [], false)),
            ("a malformed probe", TurnStatus.Denied, AttendedSeats.BillingUnverifiedCode, () => new(null, 0, U("{\"loggedIn\":"), U("{\"loggedIn\":"), false)),
            ("a probe that timed out", TurnStatus.Denied, AttendedSeats.BillingUnverifiedCode,
                () => AttendedProbeOutput.Stopped(Stopped(TurnStatus.Denied, AttendedSeats.BillingUnverifiedCode))),
            ("an unaudited build under the runner's pin", TurnStatus.Denied, AttendedSeats.ClientUnqualifiedCode,
                () => AttendedProbeOutput.Stopped(Stopped(TurnStatus.Denied, AttendedSeats.ClientUnqualifiedCode))),
            ("an elevated process token", TurnStatus.Denied, AttendedSeats.IdentityUnsafeCode,
                () => AttendedProbeOutput.Stopped(Stopped(TurnStatus.Denied, AttendedSeats.IdentityUnsafeCode))),
            ("a signed-out client", TurnStatus.AuthRequired, NativeSeats.AuthCode, () => SignedOut(family)),
        };
        if (family == NativeFamily.Claude)
        {
            foreach (var method in new[] { "api_key", "api_key_helper", "oauth_token", "third_party" })
                cases.Add(("a " + method + " sign-in", TurnStatus.Denied, AttendedSeats.BillingUnverifiedCode, () => ClaudeProbe(method: method)));
            cases.Add(("an unauthorised plan", TurnStatus.Denied, AttendedSeats.BillingUnverifiedCode, () => ClaudeProbe(plan: "team")));
            cases.Add(("a sign-in ending during the turn", TurnStatus.AuthRequired, NativeSeats.AuthCode, () => ClaudeProbe(ends: DateTimeOffset.UtcNow.AddMinutes(4))));
            cases.Add(("an ended sign-in", TurnStatus.AuthRequired, NativeSeats.AuthCode, () => ClaudeProbe(ends: DateTimeOffset.UtcNow.AddMinutes(-1))));
        }
        else
        {
            cases.Add(("an API-key login", TurnStatus.Denied, AttendedSeats.BillingUnverifiedCode,
                () => CodexProbe("API key configured - sk-proj-***C04x\nsynthetic API-key notice")));
            cases.Add(("an access-token login", TurnStatus.Denied, AttendedSeats.BillingUnverifiedCode, () => CodexProbe("Logged in using access token")));
            cases.Add(("a Bedrock login", TurnStatus.Denied, AttendedSeats.BillingUnverifiedCode, () => CodexProbe("Logged in using Amazon Bedrock API key")));
        }
        foreach (var (name, status, code, output) in cases)
        {
            var rig = new Rig(family);
            rig.Runner.Probe = (_, _) => Task.FromResult(output());
            var seat = rig.Build();
            var r = await seat.InvokeAsync(Turn(rig.Agent), default);
            check(r.Status == status && r.DiagnosticCode == code && r.Answer is null && rig.Runner.Probes == 1 && rig.Runner.Turns == 0 && rig.Clear,
                f + " attended: " + name + " stops with " + status + " " + code + " and no turn process");
        }
        if (family == NativeFamily.Codex)
        {
            var rig = new Rig(family) { Authorization = Authorization(family) with { Plans = ["plus"] } };
            var r = await rig.Build().InvokeAsync(Turn(rig.Agent), default);
            check(r.DiagnosticCode == AttendedSeats.BillingUnverifiedCode && rig.Runner.Turns == 0,
                f + " attended: a ChatGPT sign-in is refused unless the owner authorised the chatgpt plan");
        }
        // Signed out: surfaced once, then not contacted again until the owner signs in and the host restarts.
        {
            var rig = new Rig(family);
            rig.Runner.Probe = (_, _) => Task.FromResult(SignedOut(family));
            var seat = rig.Build();
            await seat.InvokeAsync(Turn(rig.Agent), default);
            var again = await seat.InvokeAsync(Turn(rig.Agent), default);
            var status = await seat.StatusAsync(default);
            check(again.Status == TurnStatus.AuthRequired && status.Availability == NativeSeatAvailability.AuthRequired && status.Code == NativeSeats.AuthCode &&
                rig.Runner.Probes == 1 && rig.Runner.Turns == 0 && rig.Clear,
                f + " attended: after a signed-out probe this host never starts the client again");
            rig.Runner.Probe = (_, _) => Task.FromResult(family == NativeFamily.Claude ? ClaudeProbe() : CodexProbe());
            var restarted = rig.Build();
            var r = await restarted.InvokeAsync(Turn(rig.Agent), default);
            check(r.Status == TurnStatus.Success && rig.Runner.Probes == 2 && rig.Runner.Turns == 1,
                f + " attended: after the operator signs in and the host restarts, the seat runs again");
        }
        // A probe whose cleanup is unverified: Unknown, held across restart, never replayed.
        {
            var rig = new Rig(family);
            rig.Runner.Probe = (_, _) => Task.FromResult(AttendedProbeOutput.Stopped(Stopped(TurnStatus.Unknown, "runtime.cleanup_unverified")));
            var seat = rig.Build();
            var r = await seat.InvokeAsync(Turn(rig.Agent), default);
            check(r.Status == TurnStatus.Unknown && r.DiagnosticCode == "runtime.cleanup_unverified" && rig.Store.Pending.Count == 1 && rig.Runner.Turns == 0,
                f + " attended: an unverified probe cleanup is Unknown and leaves the launch unended");
            var again = await seat.InvokeAsync(Turn(rig.Agent), default);
            var restarted = rig.Build();
            var after = await restarted.InvokeAsync(Turn(rig.Agent), default);
            check(again.Status == TurnStatus.UsageLimited && again.DiagnosticCode == NativeSeats.UnendedCode &&
                after.Status == TurnStatus.UsageLimited && (await restarted.StatusAsync(default)).Availability == NativeSeatAvailability.Unknown &&
                rig.Runner.Probes == 1 && rig.Runner.Turns == 0,
                f + " attended: after Unknown, neither this host nor a restarted one starts anything again");
        }
        // A cancelled or faulted probe.
        {
            var rig = new Rig(family);
            rig.Runner.Probe = async (_, c) => { await Task.Delay(Timeout.Infinite, c); return CodexProbe(); };
            var seat = rig.Build();
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
            var r = await seat.InvokeAsync(Turn(rig.Agent), cts.Token);
            check(r.Status == TurnStatus.Cancelled && rig.Runner.Turns == 0 && rig.Clear, f + " attended: a cancelled probe starts no turn");
        }
        {
            var rig = new Rig(family);
            rig.Runner.Probe = (_, _) => throw new InvalidOperationException("runner fault");
            var seat = rig.Build();
            bool threw = false;
            try { await seat.InvokeAsync(Turn(rig.Agent), default); } catch (InvalidOperationException) { threw = true; }
            var again = await seat.InvokeAsync(Turn(rig.Agent), default);
            check(threw && again.Status == TurnStatus.UsageLimited && rig.Store.Pending.Count == 1 && rig.Runner.Probes == 1 && rig.Runner.Turns == 0,
                f + " attended: a runner fault propagates and holds the seat");
        }
    }

    static async Task TurnStops(Action<bool, string> check, NativeFamily family)
    {
        string f = Name(family);
        // The real runner stops the tree and returns Cancelled when its token fires; the adapter decides timeout or cancellation.
        static async Task<TurnResult> Hang(CancellationToken c)
        {
            try { await Task.Delay(Timeout.Infinite, c); }
            catch (OperationCanceledException) { }
            return Stopped(TurnStatus.Cancelled, "runtime.cancelled");
        }
        {
            var rig = new Rig(family);
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            rig.Runner.Turn = (_, c) => { started.TrySetResult(); return Hang(c); };
            var seat = rig.Build();
            // Two seconds leaves the approvals and probe ample time to reach the turn process on a loaded machine.
            var r = await seat.InvokeAsync(Turn(rig.Agent, seconds: 2), default);
            await Task.Delay(200);
            check(r.Status == TurnStatus.TimedOut && rig.Runner.Probes == 1 && rig.Runner.Turns == 1 && rig.Clear,
                f + " attended: the deadline stops the one turn process; no retry, launch ended");
            started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var cts = new CancellationTokenSource();
            var running = seat.InvokeAsync(Turn(rig.Agent), cts.Token);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            cts.Cancel();
            var cancelled = await running.WaitAsync(TimeSpan.FromSeconds(10));
            check(cancelled.Status == TurnStatus.Cancelled && rig.Runner.Turns == 2 && rig.Clear, f + " attended: cancellation stops the one turn process; no retry");
        }
        {
            var rig = new Rig(family);
            using var cts = new CancellationTokenSource();
            rig.Runner.Turn = (_, _) => { cts.Cancel(); return Task.FromResult(Stopped(TurnStatus.Unknown, "runtime.cleanup_unverified")); };
            var seat = rig.Build();
            var r = await seat.InvokeAsync(Turn(rig.Agent), cts.Token);
            var restarted = rig.Build();
            var after = await restarted.InvokeAsync(Turn(rig.Agent), default);
            check(r.Status == TurnStatus.Unknown && rig.Store.Pending.Count == 1 && after.Status == TurnStatus.UsageLimited &&
                after.DiagnosticCode == NativeSeats.UnendedCode && rig.Runner.Probes == 1 && rig.Runner.Turns == 1,
                f + " attended: an unverified turn cleanup stays Unknown through cancellation, and a restarted host does not dispatch it again");
        }
        {
            var rig = new Rig(family);
            rig.Runner.Turn = (_, _) => Task.FromResult(Stopped(TurnStatus.UsageLimited, "provider.usage_limited"));
            var seat = rig.Build();
            var r = await seat.InvokeAsync(Turn(rig.Agent), default);
            var restarted = rig.Build();
            var status = await restarted.StatusAsync(default);
            var after = await restarted.InvokeAsync(Turn(rig.Agent), default);
            check(r.Status == TurnStatus.UsageLimited && rig.Store.Held && status.Availability == NativeSeatAvailability.UsageHeld &&
                after.Status == TurnStatus.UsageLimited && after.DiagnosticCode == NativeSeats.HoldCode && rig.Runner.Probes == 1 && rig.Runner.Turns == 1,
                f + " attended: a usage limit holds the seat durably; a restarted host starts nothing");
        }
        {
            var rig = new Rig(family);
            using var cts = new CancellationTokenSource();
            rig.Runner.Turn = (_, _) => { cts.Cancel(); return Task.FromResult(Stopped(TurnStatus.UsageLimited, "provider.usage_limited")); };
            var r = await rig.Build().InvokeAsync(Turn(rig.Agent), cts.Token);
            var after = await rig.Build().InvokeAsync(Turn(rig.Agent), default);
            check(r.Status == TurnStatus.Cancelled && rig.Store.Held && after.Status == TurnStatus.UsageLimited && after.DiagnosticCode == NativeSeats.HoldCode &&
                rig.Runner.Turns == 1, f + " attended: a usage limit reported by a cancelled turn holds the seat; a restarted host starts nothing");
        }
        {
            var rig = new Rig(family);
            rig.Runner.Turn = (_, _) => Task.FromResult(new TurnResult(TurnStatus.AuthRequired, null, null, null, []));
            var seat = rig.Build();
            await seat.InvokeAsync(Turn(rig.Agent), default);
            var again = await seat.InvokeAsync(Turn(rig.Agent), default);
            check(again.Status == TurnStatus.AuthRequired && rig.Runner.Probes == 1 && rig.Runner.Turns == 1,
                f + " attended: a sign-in lost during the turn latches AuthRequired with no further process");
        }
        {
            var rig = new Rig(family);
            rig.Runner.Turn = (_, _) => throw new IOException("runner fault");
            var seat = rig.Build();
            bool threw = false;
            try { await seat.InvokeAsync(Turn(rig.Agent), default); } catch (IOException) { threw = true; }
            var again = await seat.InvokeAsync(Turn(rig.Agent), default);
            check(threw && again.Status == TurnStatus.UsageLimited && rig.Runner.Turns == 1, f + " attended: a turn fault propagates and holds the seat");
        }
        {
            var rig = new Rig(family);
            rig.Runner.Turn = (_, _) => Task.FromResult(new TurnResult(TurnStatus.Success, null, null, null, []));
            var seat = rig.Build();
            bool threw = false;
            try { await seat.InvokeAsync(Turn(rig.Agent), default); } catch (ContractException) { threw = true; }
            check(threw && (await seat.InvokeAsync(Turn(rig.Agent), default)).Status == TurnStatus.UsageLimited && rig.Runner.Turns == 1,
                f + " attended: a malformed result is refused and holds the seat");
        }
    }

    // #176: the Windows runner gives every client to the seat's record while it is still suspended, and refuses the launch when the
    // record does not take it (the attended drill). Here a stand-in runner does the same between the real seat and its real record.
    static async Task Recording(Action<bool, string> check, NativeFamily family)
    {
        string f = Name(family);
        foreach (var failing in new AttendedLaunchKind?[] { null, AttendedLaunchKind.Probe, AttendedLaunchKind.Turn })
        {
            var rig = new Rig(family); var seat = rig.Build();
            var processes = new SeatLaunchChecks.Listed();
            var (started, _) = rig.Record.Recorder(processes);
            var seen = new List<string>();
            var (probe, turn) = (rig.Runner.Probe, rig.Runner.Turn);
            async Task<T> Run<T>(AttendedLaunch launch, uint pid, Func<Task<T>> client, Func<TurnResult, T> refused)
            {
                if (launch.Kind != failing) processes.Start(pid, f + ".exe");
                try { started(pid); }
                catch (InvalidDataException) { return refused(Stopped(TurnStatus.Denied, "runtime.attestation_failed")); }
                seen.Add(launch.Kind + ": " + string.Join(",", SeatLaunchChecks.Recorded(rig.Dir, rig.Key)!.Select(p => p.Pid + " " + p.Name)));
                var said = await client();
                processes.Stop(pid);
                return said;
            }
            rig.Runner.Probe = (launch, ct) => Run(launch, 5001, () => probe(launch, ct), AttendedProbeOutput.Stopped);
            rig.Runner.Turn = (launch, ct) => Run(launch, 5002, () => turn(launch, ct), r => r);
            var r = await seat.InvokeAsync(Turn(rig.Agent), default);
            if (failing is null)
                check(r.Status == TurnStatus.Success && seen.SequenceEqual([$"Probe: 5001 {f}.exe", $"Turn: 5001 {f}.exe,5002 {f}.exe"]) && rig.Clear &&
                    SeatLaunchChecks.Recorded(rig.Dir, rig.Key) is null,
                    f + " attended: the launch is pending before the login probe, so the record takes the probe's client and then the turn's, and keeps neither afterwards");
            else
                check(r is { Status: TurnStatus.Denied, DiagnosticCode: "runtime.attestation_failed", Answer: null } && seen.Count == (failing == AttendedLaunchKind.Turn ? 1 : 0) &&
                    rig.Runner.Probes == 1 && rig.Runner.Turns == (failing == AttendedLaunchKind.Turn ? 1 : 0) && rig.Clear &&
                    (await seat.StatusAsync(default)).Availability == NativeSeatAvailability.Ready,
                    f + " attended: a " + failing.ToString()!.ToLowerInvariant() + " client that the record does not take refuses the turn once; nothing more starts and the seat is free");
        }
    }

    // The runner's turn path is NativeTranscript.CaptureAsync over the child's pipes; these feed it the bytes a client could write.
    static async Task Transcript(Action<bool, string> check, NativeFamily family)
    {
        string f = Name(family);
        string init = """{"type":"system","subtype":"init","claude_code_version":"2.1.335","tools":[],"mcp_servers":[],"apiKeySource":"none","model":"m","session_id":"s"}""";
        string[] answer = family == NativeFamily.Claude
            ? [init, """{"type":"assistant","parent_tool_use_id":null,"message":{"content":[{"type":"text","text":"synthetic answer"}]}}""",
                """{"type":"result","subtype":"success","is_error":false,"result":"synthetic answer","usage":{"output_tokens":2}}"""]
            : ["""{"type":"thread.started"}""", """{"type":"turn.started"}""", """{"type":"item.completed","item":{"type":"agent_message","text":"synthetic answer"}}""",
                """{"type":"turn.completed","usage":{"input_tokens":3,"output_tokens":2}}"""];
        string tool = family == NativeFamily.Claude
            ? """{"type":"assistant","parent_tool_use_id":null,"message":{"content":[{"type":"tool_use","id":"t","name":"Read","input":{"file_path":"C:\\x"}}]}}"""
            : """{"type":"item.completed","item":{"type":"command_execution","command":"type x","status":"completed"}}""";
        string stderr = "diagnostic " + Canary + " sk-ant-oat01-" + new string('Z', 40) + " C:\\Users\\operator\\secret.txt\n";
        var cases = new List<(string Name, string Stdout, TurnStatus Status, string? Code)> {
            ("a complete answer, with a secret on stderr", string.Join("\n", answer) + "\n", TurnStatus.Success, null),
            ("a tool call", string.Join("\n", answer.Take(answer.Length - 1).Append(tool).Append(answer[^1])) + "\n", TurnStatus.Failed, NativeTranscript.ToolCall),
            ("malformed output", "not json\n", TurnStatus.Failed, null),
            ("no output", "", TurnStatus.Failed, null),
            ("oversized output", string.Join("\n", answer) + "\n" + new string(' ', NativeTranscript.MaxOutputBytes), TurnStatus.Failed, null),
        };
        if (family == NativeFamily.Claude)
            cases.Add(("an API-key session", string.Join("\n", answer).Replace("\"apiKeySource\":\"none\"", "\"apiKeySource\":\"ANTHROPIC_API_KEY\"") + "\n",
                TurnStatus.Failed, NativeTranscript.ClientUnverified));
        foreach (var (name, stdout, status, code) in cases)
        {
            var rig = new Rig(family);
            rig.Runner.Turn = (_, c) => NativeTranscript.CaptureAsync(family, new MemoryStream(U(stdout)), new MemoryStream(U(stderr)), Task.FromResult(0), c);
            var r = await rig.Build().InvokeAsync(Turn(rig.Agent), default);
            string seen = r.ToString() + (r.Answer ?? "") + string.Join(",", r.Disagreements);
            check(r.Status == status && (code is not null ? r.DiagnosticCode == code :
                status == TurnStatus.Success || r.DiagnosticCode is NativeTranscript.Failure or NativeTranscript.ClientUnverified) && (status != TurnStatus.Success || r.Answer == "synthetic answer") &&
                !seen.Contains(Canary, StringComparison.Ordinal) && !seen.Contains("sk-ant", StringComparison.Ordinal) && !seen.Contains("secret.txt", StringComparison.Ordinal),
                f + " attended: the transcript reader gives " + status + " for " + name + ", and nothing from stderr reaches the result");
        }
    }

    // The account binding: the first verified Claude organisation for this host instance; another one refuses.
    static async Task ClaudeAccount(Action<bool, string> check)
    {
        var rig = new Rig(NativeFamily.Claude);
        string org = Org;
        rig.Runner.Probe = (_, _) => Task.FromResult(ClaudeProbe(org: org));
        var seat = rig.Build();
        var first = await seat.InvokeAsync(Turn(rig.Agent), default);
        org = OtherOrg;
        var switched = await seat.InvokeAsync(Turn(rig.Agent), default);
        check(first.Status == TurnStatus.Success && switched.Status == TurnStatus.Denied && switched.DiagnosticCode == AttendedSeats.AccountChangedCode &&
            rig.Runner.Probes == 2 && rig.Runner.Turns == 1 && rig.Clear,
            "claude attended: a different organisation signed in after the first turn is refused with no turn process");
        org = Org;
        check((await seat.InvokeAsync(Turn(rig.Agent), default)).Status == TurnStatus.Success && rig.Runner.Turns == 2,
            "claude attended: the bound organisation is accepted again");
        org = Org.ToUpperInvariant();
        check((await seat.InvokeAsync(Turn(rig.Agent), default)).Status == TurnStatus.Success && rig.Runner.Turns == 3,
            "claude attended: the binding ignores the organisation ID's letter case");
        org = OtherOrg;
        var restarted = rig.Build();
        check((await restarted.InvokeAsync(Turn(rig.Agent), default)).Status == TurnStatus.Success && rig.Runner.Turns == 4,
            "claude attended: a restarted host binds to the account then signed in (desktop-providers.md: residual risks)");
        string keys = string.Join("|", rig.Runner.Seen.Select(l => l.ToString()));
        check(!keys.Contains(Org, StringComparison.OrdinalIgnoreCase) && !keys.Contains("example.invalid", StringComparison.Ordinal),
            "claude attended: no organisation ID or e-mail appears in any launch");
    }

    // Each call re-decides: a change after construction refuses the next status and the next turn, and the launcher checks again
    // after admission, just before the probe.
    static async Task Recheck(Action<bool, string> check)
    {
        {
            var rig = new Rig(NativeFamily.Claude);
            var seat = rig.Build();
            check((await seat.InvokeAsync(Turn(rig.Agent), default)).Status == TurnStatus.Success, "attended recheck: the seat runs while it qualifies");
            rig.Platform.DigestOf = () => new string('e', 64);
            var r = await seat.InvokeAsync(Turn(rig.Agent), default);
            check(r.DiagnosticCode == AttendedSeats.ClientUnqualifiedCode && (await seat.StatusAsync(default)).Code == AttendedSeats.ClientUnqualifiedCode &&
                rig.Runner.Launches == 2, "attended recheck: an executable replaced after construction is refused at the next turn and status");
        }
        {
            var rig = new Rig(NativeFamily.Claude);
            int reads = 0;
            rig.Platform.TokenOf = () => Interlocked.Increment(ref reads) == 1 ? new(Sid, false, false) : new(Sid, true, false);
            var seat = rig.Build();
            var r = await seat.InvokeAsync(Turn(rig.Agent), default);
            check(r.DiagnosticCode == AttendedSeats.IdentityUnsafeCode && rig.Runner.Launches == 0 && rig.Approvals == 0 && rig.Hold.Begins == 1 && rig.Clear,
                "attended recheck: a token that changes between admission and dispatch is refused before approval or any process");
        }
        {
            var clock = new Clock(DateTimeOffset.UtcNow);
            var rig = new Rig(NativeFamily.Claude) { Clock = clock };
            rig.Authorization = rig.Authorization! with { RecheckUtc = clock.Now.AddMinutes(10) };
            var seat = rig.Build();
            check((await seat.StatusAsync(default)).Availability == NativeSeatAvailability.Ready, "attended recheck: an authorisation is current before its recheck date");
            clock.Now = clock.Now.AddMinutes(11);
            var r = await seat.InvokeAsync(Turn(rig.Agent) with { DeadlineUtc = clock.Now.AddMinutes(2) }, default);
            check(r.DiagnosticCode == AttendedSeats.AuthorizationStaleCode && (await seat.StatusAsync(default)).Code == AttendedSeats.AuthorizationStaleCode &&
                rig.Runner.Launches == 0, "attended recheck: an authorisation past its recheck date refuses a running host with no process");
        }
    }

    static void Construction(Action<bool, string> check)
    {
        var options = new AttendedSeatOptions(NativeFamily.Claude, Guid.NewGuid(), Guid.NewGuid(), "m", Exe(NativeFamily.Claude), Authorization(NativeFamily.Claude));
        var dir = NativeSeatChecks.NewDirectory();
        var key = SeatHoldKey.Create(NativeSeatProvider.Claude, Sid);
        SeatUsageHoldFile.Initialize(dir, key);
        var hold = SeatUsageHoldFile.Open(dir, key);
        var platform = new Platform(); var runner = new Runner(NativeFamily.Claude);
        AttendedApproval yes = (_, _) => ValueTask.FromResult(true);
        Func<string, bool> screen = _ => false;
        INativeSeat Make(AttendedSeatOptions o, string sid, ISeatUsageHold h, AttendedApproval? a = null, Func<string, bool>? s = null) =>
            AttendedSeats.ForCheck(o, sid, h, a!, s!, platform, runner, Qualified());
        Refuses<ArgumentException>(() => Make(options, OtherSid, hold, yes, screen), check, "attended construction: another account's hold is refused");
        var codexKey = SeatHoldKey.Create(NativeSeatProvider.Codex, Sid);
        var codexDir = NativeSeatChecks.NewDirectory(); SeatUsageHoldFile.Initialize(codexDir, codexKey);
        Refuses<ArgumentException>(() => Make(options, Sid, SeatUsageHoldFile.Open(codexDir, codexKey), yes, screen), check,
            "attended construction: another provider's hold is refused");
        Refuses<ArgumentException>(() => Make(options, "S-1-12-1-1111111111-2222222222-3333333333-4444444444", new NoHold(), yes, screen), check,
            "attended construction: a Microsoft Entra ID account SID is unsupported, like the isolated seat");
        Refuses<ArgumentException>(() => Make(options, "S-1-5-18", new NoHold(), yes, screen), check, "attended construction: LocalSystem is refused");
        Refuses<ArgumentNullException>(() => Make(options, Sid, null!, yes, screen), check, "attended construction: a hold is required");
        Refuses<ArgumentNullException>(() => Make(options, Sid, hold, null, screen), check, "attended construction: an approval check is required");
        Refuses<ArgumentNullException>(() => Make(options, Sid, hold, yes, null), check, "attended construction: a credential screen is required");
        Refuses<ArgumentNullException>(() => Make(null!, Sid, hold, yes, screen), check, "attended construction: options are required");
        Refuses<ArgumentOutOfRangeException>(() => Make(options with { Family = (NativeFamily)9 }, Sid, hold, yes, screen), check,
            "attended construction: an undefined family is refused");
        var composed = Make(options, Sid, hold, yes, screen);
        check(composed.AgentId == options.AgentId && composed.Provider == NativeSeatProvider.Claude && platform.Reads == 0 && runner.Launches == 0,
            "attended construction: composing a seat reads nothing from the machine and starts nothing");
    }

    static void Environment(Action<bool, string> check)
    {
        bool windows = OperatingSystem.IsWindows();
        string R(string name) => windows ? @"C:\" + name : "/" + name;
        string[] names = ["ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN", "CLAUDE_CODE_OAUTH_TOKEN", "CLAUDE_CONFIG_DIR", "ANTHROPIC_BASE_URL", "ANTHROPIC_PROFILE",
            "CLAUDE_CODE_USE_BEDROCK", "OPENAI_API_KEY", "CODEX_API_KEY", "CODEX_HOME", "OPENAI_BASE_URL", "HTTPS_PROXY", "GITHUB_TOKEN"];
        var previous = names.ToDictionary(n => n, System.Environment.GetEnvironmentVariable);
        try
        {
            foreach (var name in names) System.Environment.SetEnvironmentVariable(name, Canary);
            foreach (var family in new[] { NativeFamily.Claude, NativeFamily.Codex })
            {
                var values = AttendedEnvironment.Build(family, R("Windows"), R("profile"), R("roaming"), R("local"), R("scratch"));
                string[] expected = ["APPDATA", "HOME", "LOCALAPPDATA", "SystemRoot", "TEMP", "TMP", "USERPROFILE", "WINDIR",
                    .. family == NativeFamily.Claude ? new[] { "CLAUDE_CODE_DISABLE_AUTO_MEMORY", "CLAUDE_CODE_DISABLE_CLAUDE_MDS",
                        "CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC", "CLAUDE_CODE_DISABLE_OFFICIAL_MARKETPLACE_AUTOINSTALL" } : []];
                check(values.Keys.Order(StringComparer.OrdinalIgnoreCase).SequenceEqual(expected.Order(StringComparer.OrdinalIgnoreCase), StringComparer.Ordinal) &&
                    !values.Values.Any(v => v.Contains(Canary, StringComparison.Ordinal)) && values["TEMP"] == R("scratch") && values["TMP"] == R("scratch") &&
                    values["USERPROFILE"] == R("profile") && values["HOME"] == R("profile"),
                    Name(family) + " attended environment: an allow-list of profile folders and fixed values; no key, token, base URL, config directory or PATH");
                check(family != NativeFamily.Claude || (values["CLAUDE_CODE_DISABLE_CLAUDE_MDS"] == "1" && values["CLAUDE_CODE_DISABLE_AUTO_MEMORY"] == "1"),
                    Name(family) + " attended environment: the operator's CLAUDE.md, rules and auto memory files are not loaded into the turn");
                string block = AttendedEnvironment.Block(values);
                check(block.EndsWith("\0\0", StringComparison.Ordinal) && block.Split('\0', StringSplitOptions.RemoveEmptyEntries).Length == expected.Length &&
                    block.Split('\0', StringSplitOptions.RemoveEmptyEntries).Select(p => p[..p.IndexOf('=')]).SequenceEqual(
                        expected.Order(StringComparer.OrdinalIgnoreCase), StringComparer.Ordinal),
                    Name(family) + " attended environment: the block is sorted, NUL-separated and double-NUL terminated");
            }
            check(!SeatEnvironment.Fixed(NativeFamily.Claude).ContainsKey("CLAUDE_CODE_DISABLE_CLAUDE_MDS") &&
                !SeatEnvironment.Fixed(NativeFamily.Claude).ContainsKey("CLAUDE_CODE_DISABLE_AUTO_MEMORY"),
                "attended environment: the memory switches are attended-only; the isolated seat's frozen environment is unchanged");
            foreach (var (name, folder) in new[] { ("relative", "scratch"), ("empty", ""), ("an equals sign", R("a=b")), ("a NUL", R("a\0b")) })
                Refuses<InvalidDataException>(() => AttendedEnvironment.Build(NativeFamily.Claude, R("Windows"), R("profile"), R("roaming"), R("local"), folder),
                    check, "attended environment: a " + name + " folder is refused");
        }
        finally
        {
            foreach (var (name, value) in previous) System.Environment.SetEnvironmentVariable(name, value);
        }
    }

    // The attended internals are visible to the host projects. Only AttendedSeats.Create may compose a real seat: no other
    // source project may build a qualification (the live switch), reach ForCheck, or start the Windows runner directly.
    static void SourceGuard(Action<bool, string> check)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "src", "PoeWin", "PoeWin.csproj"))) root = root.Parent;
        check(root is not null, "attended source guard: the repository is found from the test build");
        if (root is null) return;
        var names = new System.Text.RegularExpressions.Regex(
            @"\b(?:AttendedQualification|ForCheck|WindowsAttendedRunner|WindowsAttendedPlatform|IAttendedRunner|IAttendedPlatform|AttendedSeatState|AttendedLauncher|AttendedLaunch|AttendedEnvironment)\b");
        string own = Path.Combine(root.FullName, "src", "Poe.Runtime.Windows.Collaboration") + Path.DirectorySeparatorChar;
        var offending = Directory.EnumerateFiles(Path.Combine(root.FullName, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(file => !file.StartsWith(own, StringComparison.Ordinal) && !file.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar))
            .Where(file => names.IsMatch(File.ReadAllText(file))).Select(file => Path.GetRelativePath(root.FullName, file)).ToArray();
        check(offending.Length == 0, "attended source guard: no host project composes an attended seat around AttendedSeats.Create: " + string.Join(", ", offending));
        check(names.IsMatch("AttendedSeats.ForCheck(") && !names.IsMatch("AttendedSeats.Create(") && !names.IsMatch("AttendedQualificationX"),
            "attended source guard: the pattern matches the internal names and not the public factory");
    }
}
