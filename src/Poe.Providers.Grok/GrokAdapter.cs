using System.Collections.Immutable;
using Poe.Contracts;

namespace Poe.Providers.Grok;

// What the operator has established for the native Grok Build subscription route. Every item must hold; the first
// missing one is named and the route stays off. None is established today (docs/collaboration/grok.md).
public sealed record GrokEnrollment(
    // The owner's decision that Rooms orchestration of Grok Build under the owner's subscription is permitted.
    bool PermissionEstablished,
    // A SuperGrok or X Premium+ account signed in with `grok login` in the dedicated profile; no API key.
    bool SubscriptionLoginVerified,
    // Extra Usage Credits and Auto Top Up are off, and no XAI_API_KEY or other paid route is configured: once the weekly
    // pool is spent, turns stop as UsageLimited instead of buying more usage.
    bool NoPaidRouteVerified,
    // The installed client the ACP fixtures were verified against (see GrokAdapter.VerifiedClientVersion).
    string? VerifiedClientVersion,
    // C28 policy and the C27 seat runtime's isolation for this provider have passed review.
    bool ContainmentVerified);

public sealed record GrokRoomPolicy(Guid RoomId, bool NonSensitive, bool ExportApproved);

// A Rooms participant backed by `grok agent stdio`. No fixed role, a fresh session per turn, text only, no tools.
public sealed class GrokAdapter : IProviderAdapter
{
    public const string FixtureProfile = "fixture.grok", NativeProfile = "native.grok";
    // No client is verified: the ACP fixtures are built from the published protocol, not a recorded install.
    public static readonly string? VerifiedClientVersion = null;

    readonly bool native;
    readonly AgentRegistration registration;
    readonly GrokEnrollment enrollment;
    readonly Func<Guid, GrokRoomPolicy?> roomPolicy;
    readonly ITurnLauncher launcher;
    readonly TimeProvider clock;

    // Public callers get the fixture route only.
    public GrokAdapter(AgentRegistration registration, Func<Guid, GrokRoomPolicy?> roomPolicy, ITurnLauncher launcher, TimeProvider? clock = null)
        : this(false, registration, new(true, true, true, null, true), roomPolicy, launcher, clock) { }

    // For the Windows composition root (C27) only: always the native route, gated on every enrollment item.
    internal static GrokAdapter ForWindowsSeat(AgentRegistration registration, GrokEnrollment enrollment, Func<Guid, GrokRoomPolicy?> roomPolicy,
        ITurnLauncher launcher, TimeProvider? clock) => new(true, registration, enrollment, roomPolicy, launcher, clock);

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
    { cancellation.ThrowIfCancellationRequested(); return Task.FromResult(Refusal() == null ? ProviderHealth.Ready : ProviderHealth.Denied); }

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
            if (result.Status == TurnStatus.Unknown) return result;   // Kept whatever fired meanwhile (Amendment 3).
            stop.Token.ThrowIfCancellationRequested();
            return result;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        { return Stop(cancellation.IsCancellationRequested ? TurnStatus.Cancelled : TurnStatus.TimedOut); }
    }

    static TurnResult Stop(TurnStatus status, string? code = null) => new(status, null, null, code, []);
}
