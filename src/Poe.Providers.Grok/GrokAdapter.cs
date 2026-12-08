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

    internal GrokEnrollment(bool permissionEstablished, bool subscriptionLoginVerified, bool noPaidRouteVerified, string? verifiedClientVersion, bool containmentVerified)
    {
        PermissionEstablished = permissionEstablished; SubscriptionLoginVerified = subscriptionLoginVerified;
        NoPaidRouteVerified = noPaidRouteVerified; VerifiedClientVersion = verifiedClientVersion; ContainmentVerified = containmentVerified;
    }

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
    readonly GrokEnrollment enrollment;
    readonly Func<Guid, GrokRoomPolicy?> roomPolicy;
    readonly ITurnLauncher launcher;
    readonly TimeProvider clock;
    // Set by the first UsageLimited outcome and cleared only by the host (ReleaseUsageHold). While set, no room's turn is
    // launched: a spent weekly pool is never probed again, so a wrong billing attestation cannot turn a retry into spend.
    int usageHold;

    // Public callers get the fixture route only.
    public GrokAdapter(AgentRegistration registration, Func<Guid, GrokRoomPolicy?> roomPolicy, ITurnLauncher launcher, TimeProvider? clock = null)
        : this(false, registration, new(true, true, true, null, true), roomPolicy, launcher, clock) { }

    // For the Windows composition root (C27) only: always the native route, gated on every enrollment item.
    internal static GrokAdapter ForWindowsSeat(AgentRegistration registration, GrokEnrollment enrollment, Func<Guid, GrokRoomPolicy?> roomPolicy,
        ITurnLauncher launcher, TimeProvider? clock) => new(true, registration, enrollment, roomPolicy, launcher, clock);

    // For C27 only: the one-time operator pilot. Takes pilot eligibility (never a routine enrollment) and serves exactly
    // the one approved pilot room; every other room is refused. C27 records the grant durably and consumes it once.
    internal static GrokAdapter ForPilotSeat(AgentRegistration registration, GrokPilotEligibility eligibility, Guid pilotRoom,
        Func<Guid, GrokRoomPolicy?> roomPolicy, ITurnLauncher launcher, TimeProvider? clock)
    {
        ArgumentNullException.ThrowIfNull(eligibility);
        ArgumentNullException.ThrowIfNull(roomPolicy);
        if (pilotRoom == Guid.Empty) throw new ContractException(ErrorCode.InvalidInput);
        return new(true, registration, eligibility.Items, room => room == pilotRoom ? roomPolicy(room) : null, launcher, clock);
    }

    GrokAdapter(bool native, AgentRegistration registration, GrokEnrollment enrollment, Func<Guid, GrokRoomPolicy?> roomPolicy, ITurnLauncher launcher, TimeProvider? clock)
    {
        if (registration == null) throw new ContractException(ErrorCode.InvalidInput);
        registration.Validate();
        this.native = native; this.registration = registration;
        this.enrollment = enrollment ?? throw new ArgumentNullException(nameof(enrollment));
        this.roomPolicy = roomPolicy ?? throw new ArgumentNullException(nameof(roomPolicy));
        this.launcher = launcher ?? throw new ArgumentNullException(nameof(launcher));
        this.clock = clock ?? TimeProvider.System;
    }

    internal string? Refusal()
    {
        if (!registration.Enabled || registration.PolicyStatus != Entitlement.Permitted || registration.ExecutionProfile != (native ? NativeProfile : FixtureProfile))
            return "grok.enable-explicitly";
        if (native)
        {
            if (!enrollment.PermissionEstablished) return "grok.permission-not-established";
            if (!enrollment.SubscriptionLoginVerified) return "grok.subscription-login-not-verified";
            if (!enrollment.NoPaidRouteVerified) return "grok.paid-route-not-excluded";
            if (enrollment.VerifiedClientVersion == null || enrollment.VerifiedClientVersion != VerifiedClientVersion) return "grok.client-not-verified";
            if (!enrollment.ContainmentVerified) return "grok.containment-not-verified";
        }
        return null;
    }

    AgentRegistration Effective => registration with {
        Enabled = Refusal() == null,
        Capabilities = [.. registration.Capabilities.Where(c => c == Capability.StructuredResponse)] };

    public Task<AgentRegistration> DiscoverAsync(CancellationToken cancellation) { cancellation.ThrowIfCancellationRequested(); return Task.FromResult(Effective); }
    public Task<ProviderHealth> HealthAsync(CancellationToken cancellation)
    { cancellation.ThrowIfCancellationRequested(); return Task.FromResult(Refusal() != null ? ProviderHealth.Denied : UsageHeld ? ProviderHealth.UsageLimited : ProviderHealth.Ready); }

    // For C27: whether this seat is paused after a usage-limit stop; the release it calls only after the weekly pool has
    // reset (the operator's action); and the restore it calls at start for a hold it persisted. Nothing here releases it.
    internal bool UsageHeld => Volatile.Read(ref usageHold) != 0;
    internal void ReleaseUsageHold() => Volatile.Write(ref usageHold, 0);
    internal void HoldUsage() => Volatile.Write(ref usageHold, 1);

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
        var remaining = request.DeadlineUtc - clock.GetUtcNow();
        if (remaining <= TimeSpan.Zero) return Stop(TurnStatus.TimedOut);
        var limit = TimeSpan.FromSeconds(RoomLimits.Pilot.TurnTimeoutSeconds);
        using var deadline = new CancellationTokenSource(remaining < limit ? remaining : limit, clock);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation, deadline.Token);
        try
        {
            var result = await launcher.LaunchAsync(Effective, request, stop.Token);
            result.Validate();
            if (result.Status == TurnStatus.UsageLimited) Volatile.Write(ref usageHold, 1);
            if (result.Status == TurnStatus.Unknown) return result;   // Kept whatever fired meanwhile (Amendment 3).
            stop.Token.ThrowIfCancellationRequested();
            return result;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        { return Stop(cancellation.IsCancellationRequested ? TurnStatus.Cancelled : TurnStatus.TimedOut); }
    }

    static TurnResult Stop(TurnStatus status, string? code = null) => new(status, null, null, code, []);
}
