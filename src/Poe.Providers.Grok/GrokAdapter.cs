using System.Collections.Immutable;
using Poe.Contracts;

namespace Poe.Providers.Grok;

// What the operator has established for the native Grok Build subscription route. Every item must hold; the first
// missing one is named and the route stays off. There is no public constructor: outside this package an enrollment
// comes only from GrokEnrollmentRecord.EvaluateRoutine, which binds each item to evidence and to the host-owned
// references in GrokApprovals and GrokClientPin (docs/collaboration/grok.md).
public sealed class GrokEnrollment
{
    // The operator record repeats the owner's exact decision (GrokApprovals.OwnerDecision) and is dated between it and now.
    public bool PermissionEstablished { get; }
    // A SuperGrok or X Premium+ account signed in with `grok login` in the dedicated profile; no API key.
    public bool SubscriptionLoginVerified { get; }
    // Extra Usage Credits and Auto Top Up are off, and no XAI_API_KEY or other paid route is configured: once the weekly
    // pool is spent, turns stop as UsageLimited instead of buying more usage. Routine use also needs a clean pilot.
    public bool NoPaidRouteVerified { get; }
    // The installed client matches the reviewed pin (see GrokAdapter.VerifiedClientVersion).
    public string? VerifiedClientVersion { get; }
    // C28 policy and the C27 seat runtime's isolation for this provider have each passed their own approved review.
    public bool ContainmentVerified { get; }

    // Private: an enrollment comes only from evaluating an enrollment record (Routine, or Pilot inside pilot eligibility), so
    // a friend assembly cannot build one with chosen items.
    GrokEnrollment(bool permissionEstablished, bool subscriptionLoginVerified, bool noPaidRouteVerified, string? verifiedClientVersion, bool containmentVerified)
    {
        PermissionEstablished = permissionEstablished; SubscriptionLoginVerified = subscriptionLoginVerified;
        NoPaidRouteVerified = noPaidRouteVerified; VerifiedClientVersion = verifiedClientVersion; ContainmentVerified = containmentVerified;
    }

    internal static GrokEnrollment Routine(GrokEnrollmentRecord record, GrokClientPin? pin, GrokApprovals approvals, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(record);
        var i = record.RoutineItems(pin, approvals, now);
        return new(i.Permission, i.Subscription, i.NoPaidRoute, i.Client, i.Containment);
    }

    internal GrokSeatItems Items => new(PermissionEstablished, SubscriptionLoginVerified, NoPaidRouteVerified, VerifiedClientVersion, ContainmentVerified);

    public override string ToString() => $"GrokEnrollment {{ PermissionEstablished = {PermissionEstablished}, SubscriptionLoginVerified = {SubscriptionLoginVerified}, " +
        $"NoPaidRouteVerified = {NoPaidRouteVerified}, VerifiedClientVersion = {VerifiedClientVersion}, ContainmentVerified = {ContainmentVerified} }}";
}

public sealed record GrokRoomPolicy(Guid RoomId, bool NonSensitive, bool ExportApproved);

// A Rooms participant backed by `grok agent stdio`. No fixed role, a fresh session per turn, text only, no tools.
public sealed class GrokAdapter : IProviderAdapter
{
    public const string FixtureProfile = "fixture.grok", NativeProfile = "native.grok";
    // The reviewed pin's version (GrokClientPin). None yet: the ACP fixtures are built from the published protocol, not a
    // recorded install, so the native route stays off until an operator verifies an install and the pin is reviewed.
    public static string? VerifiedClientVersion => GrokClientPin.Pinned?.Version;

    readonly bool native;
    readonly AgentRegistration registration;
    // Null on the fixture route only; the native factories require one.
    readonly GrokSeatItems? enrollment;
    readonly Func<Guid, GrokRoomPolicy?> roomPolicy;
    readonly ITurnLauncher launcher;
    readonly TimeProvider clock;
    // The seat's durable usage-limit hold (see IGrokUsageHold), plus a latch for this instance if the store fails to record
    // a new hold. While either is set, no room's turn is launched.
    readonly IGrokUsageHold usageHold;
    int latched;
    // This adapter instance's identity in the store: its own launches in flight never hold it.
    readonly Guid owner = Guid.NewGuid();
    readonly object admitGate = new();

    // Public callers get the fixture route only.
    // The fixture route may keep its hold in memory; the native factories below require the host's durable store.
    public GrokAdapter(AgentRegistration registration, Func<Guid, GrokRoomPolicy?> roomPolicy, ITurnLauncher launcher, TimeProvider? clock = null,
        IGrokUsageHold? usageHold = null)
        : this(false, registration, null, roomPolicy, launcher, clock, usageHold ?? new MemoryUsageHold()) { }

    // For the Windows composition root (C27) only: always the native route, gated on every enrollment item.
    internal static GrokAdapter ForWindowsSeat(AgentRegistration registration, GrokEnrollment enrollment, Func<Guid, GrokRoomPolicy?> roomPolicy,
        ITurnLauncher launcher, TimeProvider? clock, IGrokUsageHold usageHold)
    {
        ArgumentNullException.ThrowIfNull(enrollment);
        ArgumentNullException.ThrowIfNull(usageHold);
        return new(true, registration, enrollment.Items, roomPolicy, launcher, clock, usageHold);
    }

    // For C27 only: the one-time operator pilot. Takes pilot eligibility (never a routine enrollment) and serves exactly
    // the one approved pilot room; every other room is refused. C27 records the grant durably and consumes it once.
    internal static GrokAdapter ForPilotSeat(AgentRegistration registration, GrokPilotEligibility eligibility, Guid pilotRoom,
        Func<Guid, GrokRoomPolicy?> roomPolicy, ITurnLauncher launcher, TimeProvider? clock, IGrokUsageHold usageHold)
    {
        ArgumentNullException.ThrowIfNull(eligibility);
        ArgumentNullException.ThrowIfNull(roomPolicy);
        ArgumentNullException.ThrowIfNull(usageHold);
        if (pilotRoom == Guid.Empty) throw new ContractException(ErrorCode.InvalidInput);
        return new(true, registration, eligibility.Items, room => room == pilotRoom ? roomPolicy(room) : null, launcher, clock, usageHold);
    }

    GrokAdapter(bool native, AgentRegistration registration, GrokSeatItems? enrollment, Func<Guid, GrokRoomPolicy?> roomPolicy, ITurnLauncher launcher,
        TimeProvider? clock, IGrokUsageHold usageHold)
    {
        if (registration == null) throw new ContractException(ErrorCode.InvalidInput);
        registration.Validate();
        this.native = native; this.registration = registration;
        this.enrollment = native ? enrollment ?? throw new ArgumentNullException(nameof(enrollment)) : null;
        this.roomPolicy = roomPolicy ?? throw new ArgumentNullException(nameof(roomPolicy));
        this.launcher = launcher ?? throw new ArgumentNullException(nameof(launcher));
        this.clock = clock ?? TimeProvider.System;
        this.usageHold = usageHold ?? throw new ArgumentNullException(nameof(usageHold));
    }

    internal string? Refusal()
    {
        if (!registration.Enabled || registration.PolicyStatus != Entitlement.Permitted || registration.ExecutionProfile != (native ? NativeProfile : FixtureProfile))
            return "grok.enable-explicitly";
        if (native)
        {
            if (enrollment is not { } items) return "grok.enrollment-missing";
            if (!items.PermissionEstablished) return "grok.permission-not-established";
            if (!items.SubscriptionLoginVerified) return "grok.subscription-login-not-verified";
            if (!items.NoPaidRouteVerified) return "grok.paid-route-not-excluded";
            if (items.VerifiedClientVersion == null || items.VerifiedClientVersion != VerifiedClientVersion) return "grok.client-not-verified";
            if (!items.ContainmentVerified) return "grok.containment-not-verified";
        }
        return null;
    }

    AgentRegistration Effective => registration with {
        Enabled = Refusal() == null,
        Capabilities = [.. registration.Capabilities.Where(c => c == Capability.StructuredResponse)] };

    public Task<AgentRegistration> DiscoverAsync(CancellationToken cancellation) { cancellation.ThrowIfCancellationRequested(); return Task.FromResult(Effective); }
    public Task<ProviderHealth> HealthAsync(CancellationToken cancellation)
    { cancellation.ThrowIfCancellationRequested(); return Task.FromResult(Refusal() != null ? ProviderHealth.Denied : UsageHeld ? ProviderHealth.UsageLimited : ProviderHealth.Ready); }

    // Whether this seat is paused after a usage-limit stop: this instance's latch or the durable store. A store that cannot
    // be read counts as held. Only the host releases a hold, in its own store, after the weekly reset.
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
        if (request.Mode != RoomMode.Roundtable) return Stop(TurnStatus.Denied, "turn.mode-not-supported");
        if (request.AllowedCapabilities.Any(c => c != Capability.StructuredResponse || !registration.Capabilities.Contains(c)))
            return Stop(TurnStatus.Denied, "turn.capability-not-supported");
        if (roomPolicy(request.RoomId) is not { NonSensitive: true, ExportApproved: true } policy || policy.RoomId != request.RoomId)
            return Stop(TurnStatus.Denied, "room.export-not-approved");
        if (UsageHeld) return Stop(TurnStatus.UsageLimited, "grok.usage-hold");
        if (cancellation.IsCancellationRequested) return Stop(TurnStatus.Cancelled);
        if (request.DeadlineUtc - clock.GetUtcNow() <= TimeSpan.Zero) return Stop(TurnStatus.TimedOut);
        // Admitted durably before anything starts, in one store transaction that refuses while the seat is held or another
        // adapter's launch is unended (so a hold committed after the read above still stops this turn). If the store
        // cannot answer, nothing is launched.
        var launch = Guid.NewGuid();
        GrokUsageAdmission admission;
        // The hold check, the admission and the latch on an uncertain admission happen under one lock per adapter, so a
        // concurrent turn can never be admitted after another turn's admission became uncertain (its reservation under
        // this owner would otherwise look like this adapter's own). Admitted turns still run concurrently.
        lock (admitGate)
        {
            if (UsageHeld) return Stop(TurnStatus.UsageLimited, "grok.usage-hold");
            try { admission = usageHold.TryBegin(owner, launch); }
            // The outcome is unknown: the store may have committed the admission before failing to acknowledge it. This
            // instance latches held, and a reconstructed adapter sees the unended launch under this owner as foreign.
            catch (Exception) { Latch(); return Stop(TurnStatus.UsageLimited, "grok.usage-hold-unavailable"); }
        }
        if (admission != GrokUsageAdmission.Admitted) { return Stop(TurnStatus.UsageLimited, "grok.usage-hold"); }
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
public interface IGrokUsageHold
{
    GrokUsageHoldState Read();
    // Atomically: refuses (Held, or ForeignLaunch for an unended launch recorded by another owner) or records the launch
    // under this owner, durably, before returning Admitted. Throws if it cannot answer.
    GrokUsageAdmission TryBegin(Guid owner, Guid launch);
    void End(Guid launch, bool usageLimited);
}

public enum GrokUsageAdmission { Admitted, Held, ForeignLaunch }

public readonly record struct GrokPendingLaunch(Guid Launch, Guid Owner);

public sealed record GrokUsageHoldState(bool Held, IReadOnlyCollection<GrokPendingLaunch> Pending);

// The fixture route's hold: in memory, for offline use only.
sealed class MemoryUsageHold : IGrokUsageHold
{
    readonly object gate = new();
    readonly Dictionary<Guid, Guid> pending = [];
    bool held;
    public GrokUsageHoldState Read() { lock (gate) return new(held, [.. pending.Select(p => new GrokPendingLaunch(p.Key, p.Value))]); }
    public GrokUsageAdmission TryBegin(Guid owner, Guid launch)
    {
        lock (gate)
        {
            if (held) return GrokUsageAdmission.Held;
            if (pending.Values.Any(o => o != owner)) return GrokUsageAdmission.ForeignLaunch;
            pending[launch] = owner;
            return GrokUsageAdmission.Admitted;
        }
    }
    public void End(Guid launch, bool usageLimited) { lock (gate) { pending.Remove(launch); held |= usageLimited; } }
}

// The five enrollment items as the seat factories pass them to the adapter. Pilot eligibility holds these rather than a
// GrokEnrollment, so nothing read from pilot eligibility is accepted by the routine seat factory.
internal readonly record struct GrokSeatItems(bool PermissionEstablished, bool SubscriptionLoginVerified, bool NoPaidRouteVerified,
    string? VerifiedClientVersion, bool ContainmentVerified);
