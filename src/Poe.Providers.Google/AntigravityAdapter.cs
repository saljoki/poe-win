using System.Collections.Immutable;
using Poe.Contracts;

namespace Poe.Providers.Google;

// The Gemini Developer API is not a route of this adapter: it needs separate owner approval, an API credential and a
// budget, and is a different package. Any other value, or a route paired with the other route's profile, is refused.
public enum AntigravityRoute { Fixture, NativeSubscription }

// What the operator has established for the native subscription route, at enrollment, with evidence recorded outside
// this record (docs/collaboration/google.md lists what each item needs). Every item must be true; any false keeps the
// route off, and the refusal names the first one missing.
public sealed record AntigravityEnrollment(
    // The owner's decision, with first-party evidence, that this orchestration is permitted by the Antigravity terms.
    // Section 6 permits headless use and calling the CLI from another harness, and forbids using it as a raw model
    // proxy for an external agent loop; the page does not say which one a Rooms turn is.
    bool PermissionEstablished,
    // A personal Google AI plan (not Workspace, which has no Antigravity plan) with the CLI signed in through the
    // Google account login, not "Use a Google Cloud project" (pay as you go, which bills every token).
    bool SubscriptionLoginVerified,
    // The dedicated profile's effective useG1Credits is off, and no other paid route (API key model provider, Cloud
    // project, custom model configuration) is configured. The profile check also enforces this before every turn.
    bool NoPaidRouteVerified,
    // The installed client is the version this adapter's vector was verified against, recorded by the operator.
    string? VerifiedClientVersion,
    // C28 policy and the seat runtime's isolation for this provider have passed review.
    bool ContainmentVerified);

// Per room: the operator's approval to send this room's non-sensitive content to Google.
public sealed record AntigravityRoomPolicy(Guid RoomId, bool NonSensitive, bool ExportApproved);

// A Rooms participant backed by the Antigravity CLI. It has no fixed role: the room assigns one per turn and the
// prompt carries it as data. Each turn is a fresh session; the native conversation ID never leaves the transcript.
// Subscription only: no route here spends purchased credits or calls a paid API, and a usage-limit stop is returned
// as UsageLimited for the room to pause, never retried another way.
public sealed class AntigravityAdapter : IProviderAdapter
{
    public const string FixtureProfile = "fixture.antigravity", NativeProfile = "native.antigravity";
    // The client version this adapter's vector and stream rules were verified against: the reviewed pin's version
    // (AntigravityClientPin). None yet, so the native route stays off until an operator verifies an install and the pin
    // is reviewed. The executable itself is checked against the pin before every launch (AntigravityLaunch.Prepare).
    public static string? VerifiedClientVersion => AntigravityClientPin.Pinned?.Version;

    readonly AntigravityRoute route;
    readonly AgentRegistration registration;
    readonly AntigravityEnrollment enrollment;
    readonly Func<Guid, AntigravityRoomPolicy?> roomPolicy;
    readonly ITurnLauncher launcher;
    readonly TimeProvider clock;
    readonly string profile;
    // The seat's durable usage-limit hold (see IAntigravityUsageHold). Every launch is recorded as begun before it starts and as ended
    // after; a launch that was never recorded as ended (a failed write, or a crash) keeps the seat held for every adapter
    // over the same store until the host recovers it. latched also stops this instance after a failed write.
    readonly IAntigravityUsageHold usageHold;
    int latched;
    // This adapter instance's identity in the store: its own launches in flight never hold it.
    readonly Guid owner = Guid.NewGuid();
    readonly object admitGate = new();

    // Public callers get the fixture route only: the launcher is a test double and the profile is fixture.antigravity.
    // The fixture route may keep its hold in memory; the native factories below require the host's durable store.
    public AntigravityAdapter(AgentRegistration registration, Func<Guid, AntigravityRoomPolicy?> roomPolicy, ITurnLauncher launcher, TimeProvider? clock = null,
        IAntigravityUsageHold? usageHold = null)
        : this(AntigravityRoute.Fixture, FixtureProfile, registration, new(true, true, true, null, true), roomPolicy, launcher, clock,
            usageHold ?? new MemoryUsageHold()) { }

    // For the Windows composition root (C27) only, which builds the launcher from an enrolled seat. Always the native
    // subscription route, so a seat launcher is never paired with a route that skips the enrollment gates. It takes only a
    // routine grant (EvaluateRoutine), never pilot eligibility or an AntigravityEnrollment the caller holds or builds.
    internal static AntigravityAdapter ForWindowsSeat(AgentRegistration registration, AntigravityRoutineEnrollment enrollment,
        Func<Guid, AntigravityRoomPolicy?> roomPolicy, ITurnLauncher launcher, TimeProvider? clock, IAntigravityUsageHold usageHold)
    {
        ArgumentNullException.ThrowIfNull(enrollment);
        ArgumentNullException.ThrowIfNull(usageHold);
        return new(AntigravityRoute.NativeSubscription, NativeProfile, registration, enrollment.Items, roomPolicy, launcher, clock, usageHold);
    }

    // For C27 only: the one-time operator pilot. Takes pilot eligibility (never a routine enrollment) and serves exactly
    // the one approved pilot room; every other room is refused. C27 records the grant durably and consumes it once.
    internal static AntigravityAdapter ForPilotSeat(AgentRegistration registration, AntigravityPilotEligibility eligibility, Guid pilotRoom,
        Func<Guid, AntigravityRoomPolicy?> roomPolicy, ITurnLauncher launcher, TimeProvider? clock, IAntigravityUsageHold usageHold)
    {
        ArgumentNullException.ThrowIfNull(eligibility);
        ArgumentNullException.ThrowIfNull(roomPolicy);
        ArgumentNullException.ThrowIfNull(usageHold);
        if (pilotRoom == Guid.Empty) throw new ContractException(ErrorCode.InvalidInput);
        return new(AntigravityRoute.NativeSubscription, NativeProfile, registration, eligibility.Items,
            room => room == pilotRoom ? roomPolicy(room) : null, launcher, clock, usageHold);
    }

    AntigravityAdapter(AntigravityRoute route, string profile, AgentRegistration registration, AntigravityEnrollment enrollment,
        Func<Guid, AntigravityRoomPolicy?> roomPolicy, ITurnLauncher launcher, TimeProvider? clock, IAntigravityUsageHold usageHold)
    {
        if (registration == null) throw new ContractException(ErrorCode.InvalidInput);
        registration.Validate();
        this.route = route; this.profile = profile; this.registration = registration;
        this.enrollment = enrollment ?? throw new ArgumentNullException(nameof(enrollment));
        this.roomPolicy = roomPolicy ?? throw new ArgumentNullException(nameof(roomPolicy));
        this.launcher = launcher ?? throw new ArgumentNullException(nameof(launcher));
        this.clock = clock ?? TimeProvider.System;
        this.usageHold = usageHold ?? throw new ArgumentNullException(nameof(usageHold));
    }

    // Null when the adapter may take turns; otherwise a fixed code naming what is missing.
    internal string? Refusal()
    {
        // Only the two defined pairings: fixture route with the fixture profile, native route with the native profile.
        if (!(route == AntigravityRoute.Fixture && profile == FixtureProfile) && !(route == AntigravityRoute.NativeSubscription && profile == NativeProfile))
            return "provider.unsupported";
        if (!registration.Enabled || registration.PolicyStatus != Entitlement.Permitted || registration.ExecutionProfile != profile)
            return "antigravity.enable-explicitly";
        if (registration.ModelId != AntigravityInvocation.Model) return "antigravity.model-not-verified";
        if (route == AntigravityRoute.NativeSubscription)
        {
            if (!enrollment.PermissionEstablished) return "antigravity.permission-not-established";
            if (!enrollment.SubscriptionLoginVerified) return "antigravity.subscription-login-not-verified";
            if (!enrollment.NoPaidRouteVerified) return "antigravity.paid-route-not-excluded";
            if (enrollment.VerifiedClientVersion == null || enrollment.VerifiedClientVersion != VerifiedClientVersion)
                return "antigravity.client-not-verified";
            if (!enrollment.ContainmentVerified) return "antigravity.containment-not-verified";
        }
        return null;
    }

    AgentRegistration Effective => registration with {
        Enabled = Refusal() == null,
        Capabilities = registration.Capabilities.Where(c => c == Capability.StructuredResponse).ToImmutableArray()
    };

    public Task<AgentRegistration> DiscoverAsync(CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        return Task.FromResult(Effective);
    }

    public Task<ProviderHealth> HealthAsync(CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        return Task.FromResult(Refusal() != null ? ProviderHealth.Denied : UsageHeld ? ProviderHealth.UsageLimited : ProviderHealth.Ready);
    }

    // Whether this seat is paused after a usage-limit stop: this instance's latch or the durable store. A store that cannot
    // be read counts as held, so an unknown state never launches. Only the host releases a hold, in its own store.
    // Held when the store records a hold, when it records a launch that is not one of this instance's own in-flight
    // launches (an earlier adapter's launch whose end was never recorded), when this instance failed to record an end, or
    // when the store cannot be read. Only the host clears a hold or an unended launch, after operator recovery.
    // The latch and the store are read, and the latch written, only under admitGate: UsageHeld is the one reader and
    // Latch the one writer (checked by the offline audit), so admission, a failed End and a failed admission always see
    // each other in a single order. Store calls made under the gate are the admission and End; the provider call is not.
    internal bool UsageHeld
    {
        get
        {
            lock (admitGate)
            {
                if (latched != 0) return true;
                try
                {
                    var state = usageHold.Read();
                    return state is null || state.Held || state.Pending.Any(p => p.Owner != owner);
                }
                catch (Exception) { return true; }
            }
        }
    }

    // Held for this instance's lifetime: a store write whose outcome is unknown leaves the seat blocked locally, and the
    // unended launch it may have left blocks every other adapter over the store.
    void Latch()
    {
        lock (admitGate)
        {
            latched = 1;
        }
    }

    public async Task<TurnResult> InvokeAsync(TurnRequest request, CancellationToken cancellation)
    {
        if (request == null) throw new ContractException(ErrorCode.InvalidInput);
        request.Validate();
        if (Refusal() is { } why) return Stop(TurnStatus.Denied, why);
        if (request.AgentId != registration.AgentId) return Stop(TurnStatus.Denied, "turn.wrong-agent");
        // v1 rooms are Roundtable; other modes arrive with the v2 contract (C26) and mode strategies (C18).
        if (request.Mode != RoomMode.Roundtable) return Stop(TurnStatus.Denied, "turn.mode-not-supported");
        // Text only: tools, streaming and native session resume are never offered.
        if (request.AllowedCapabilities.Any(c => c != Capability.StructuredResponse || !registration.Capabilities.Contains(c)))
            return Stop(TurnStatus.Denied, "turn.capability-not-supported");
        if (roomPolicy(request.RoomId) is not { NonSensitive: true, ExportApproved: true } policy || policy.RoomId != request.RoomId)
            return Stop(TurnStatus.Denied, "room.export-not-approved");
        if (UsageHeld) return Stop(TurnStatus.UsageLimited, "antigravity.usage-hold");
        if (cancellation.IsCancellationRequested) return Stop(TurnStatus.Cancelled);
        if (request.DeadlineUtc - clock.GetUtcNow() <= TimeSpan.Zero) return Stop(TurnStatus.TimedOut);
        // Admitted durably before anything starts, in one store transaction that refuses while the seat is held or another
        // adapter's launch is unended (so a hold committed after the read above still stops this turn). If the store
        // cannot answer, nothing is launched.
        var launch = Guid.NewGuid();
        AntigravityUsageAdmission admission;
        // The hold check, the admission and the latch on an uncertain admission happen under one lock per adapter, so a
        // concurrent turn can never be admitted after another turn's admission became uncertain (its reservation under
        // this owner would otherwise look like this adapter's own). Admitted turns still run concurrently.
        lock (admitGate)
        {
            if (UsageHeld) return Stop(TurnStatus.UsageLimited, "antigravity.usage-hold");
            try { admission = usageHold.TryBegin(owner, launch); }
            // The outcome is unknown: the store may have committed the admission before failing to acknowledge it. This
            // instance latches held, and a reconstructed adapter sees the unended launch under this owner as foreign.
            catch (Exception) { Latch(); return Stop(TurnStatus.UsageLimited, "antigravity.usage-hold-unavailable"); }
        }
        if (admission != AntigravityUsageAdmission.Admitted) { return Stop(TurnStatus.UsageLimited, "antigravity.usage-hold"); }
        // False from the launch until its ending is certain.
        bool ended = true, limited = false;
        try
        {
            // The admission write took time: cancellation and the deadline are checked again, and the timeout is built
            // from the time remaining now, before the launcher is called.
            if (cancellation.IsCancellationRequested) return Stop(TurnStatus.Cancelled);
            var remaining = request.DeadlineUtc - clock.GetUtcNow();
            if (remaining <= TimeSpan.Zero) return Stop(TurnStatus.TimedOut);
            var limit = TimeSpan.FromSeconds(RoomLimits.Pilot.TurnTimeoutSeconds);
            using var deadline = new CancellationTokenSource(remaining < limit ? remaining : limit, clock);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation, deadline.Token);
            try
            {
                ended = false;
                var result = await launcher.LaunchAsync(Effective, request, stop.Token);
                result.Validate();
                // An Unknown outcome is kept as it is, whatever fired meanwhile (Amendment 3).
                if (result.Status == TurnStatus.Unknown) return result;
                ended = true;
                limited = result.Status == TurnStatus.UsageLimited;
                stop.Token.ThrowIfCancellationRequested();
                return result;
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            { ended = true; return Stop(cancellation.IsCancellationRequested ? TurnStatus.Cancelled : TurnStatus.TimedOut); }
        }
        finally
        {
            // An uncertain ending, Unknown or a fault, may have left the client running: the launch stays unended in the store
            // and this instance latches held, so nothing else starts until the operator has recovered the seat. Any other end
            // is recorded durably; a usage-limit stop also records the hold. If the end cannot be recorded, the launch stays
            // recorded as begun in the store (so every later adapter is held) and this instance latches held.
            // Under the same gate as admission, so no admission decides between this End and its failure latch.
            lock (admitGate)
            {
                if (!ended) Latch();
                else try { usageHold.End(launch, limited); }
                catch (Exception) { Latch(); }
            }
        }
    }

    static TurnResult Stop(TurnStatus status, string? code = null) => new(status, null, null, code, []);
}

// The seat's usage-limit hold, kept by the host (C27) in durable storage that survives restarts and lies outside any
// restorable volume. TryBegin admits and records a launch before it starts, atomically with the hold check; End records its end and, for a usage-limit stop, the hold.
// Each must be durable before it returns and must throw if it cannot be. Read reports the hold and every launch begun but
// not ended, and must throw if it cannot read them. The adapter launches nothing while the store records a hold or an
// unended launch of another adapter, or cannot be read. Only the host clears either, after the operator has reviewed the
// unended launches and the plan's quota has reset. The native seat factories require a store; there is no default.
public interface IAntigravityUsageHold
{
    AntigravityUsageHoldState Read();
    // Atomically: refuses (Held, or ForeignLaunch for an unended launch recorded by another owner) or records the launch
    // under this owner, durably, before returning Admitted. Throws if it cannot answer.
    AntigravityUsageAdmission TryBegin(Guid owner, Guid launch);
    void End(Guid launch, bool usageLimited);
}

public enum AntigravityUsageAdmission { Admitted, Held, ForeignLaunch }

public readonly record struct AntigravityPendingLaunch(Guid Launch, Guid Owner);

public sealed record AntigravityUsageHoldState(bool Held, IReadOnlyCollection<AntigravityPendingLaunch> Pending);

// The fixture route's hold: in memory, for offline use only.
sealed class MemoryUsageHold : IAntigravityUsageHold
{
    readonly object gate = new();
    readonly Dictionary<Guid, Guid> pending = [];
    bool held;
    public AntigravityUsageHoldState Read() { lock (gate) return new(held, [.. pending.Select(p => new AntigravityPendingLaunch(p.Key, p.Value))]); }
    public AntigravityUsageAdmission TryBegin(Guid owner, Guid launch)
    {
        lock (gate)
        {
            if (held) return AntigravityUsageAdmission.Held;
            if (pending.Values.Any(o => o != owner)) return AntigravityUsageAdmission.ForeignLaunch;
            pending[launch] = owner;
            return AntigravityUsageAdmission.Admitted;
        }
    }
    public void End(Guid launch, bool usageLimited) { lock (gate) { pending.Remove(launch); held |= usageLimited; } }
}
