using Poe.Contracts;
using Poe.Providers;
using Poe.Providers.Google;
using Poe.Providers.Grok;

namespace Poe.Runtime.Windows.Collaboration;

// A02 (#175): the runtime seam the integrated host (A01, #174) calls to run one native seat turn. It adds no launch path:
// Claude Code and Codex reuse the #63/#64 activated seat (WindowsTurnLauncher.CreateActivatedAdapter: identity binding,
// pinned executable, managed tool-off policy, bounded transcript, job-object cleanup), Antigravity reuses the #164 adapter
// and Grok Build the #114 adapter. What it adds is the durable per-seat usage hold, at-most-one launch per call, Unknown kept as Unknown and
// holding the seat, and a status read that never launches.

// Hold records name the provider, so a value is only ever added.
public enum NativeSeatProvider { Claude, Codex, Antigravity, Grok }
public enum NativeSeatAvailability { Ready, AuthRequired, UsageHeld, Denied, Unavailable, Unknown }
public sealed record NativeSeatStatus(Guid AgentId, NativeSeatProvider Provider, NativeSeatAvailability Availability, string? Code);

/// <summary>One enrolled native seat. The host keeps one instance per seat for its lifetime.</summary>
/// <remarks>InvokeAsync refuses a request for another agent before anything is recorded or launched, admits the launch
/// durably in the seat's usage hold before it starts, calls the seat's launcher at most once and never retries or falls
/// back to a paid route. UsageLimited records the durable hold. Unknown (or a thrown launcher fault) leaves the launch
/// unended in the store, so the seat stays held until the owner reviews it.</remarks>
public interface INativeSeat : IProviderAdapter
{
    Guid AgentId { get; }
    NativeSeatProvider Provider { get; }
    /// <summary>The account the seat's quota belongs to: the provider and the Windows account SID, never a GUID. The host keys
    /// any account hold or quarantine of its own by <see cref="SeatHoldKey.Id"/>.</summary>
    SeatHoldKey HoldKey { get; }
    /// <summary>The seat's availability for the dashboard. Never launches anything.</summary>
    Task<NativeSeatStatus> StatusAsync(CancellationToken cancellation);
}

public static class NativeSeats
{
    public const string HoldCode = "seat.usage_hold", HoldUnreadableCode = "seat.usage_hold_unreadable",
        UnendedCode = "seat.unended_launch", WrongAgentCode = "turn.wrong-agent", AuthCode = "seat.auth_required";

    // Claude Code / Codex through the unchanged #63/#64 activated seat.
    public static INativeSeat Activated(SeatActivation activation, ISeatUsageHold usageHold, TimeProvider? clock = null) =>
        Activated(activation, usageHold, clock, SeatLaunches.Probe, null);

    // Portable checks substitute the process list and the Windows seat request.
    internal static INativeSeat Activated(SeatActivation activation, ISeatUsageHold usageHold, TimeProvider? clock, ISeatProcessProbe processes,
        WindowsTurnLauncher.SeatRequest? request)
    {
        ArgumentNullException.ThrowIfNull(activation);
        ArgumentNullException.ThrowIfNull(usageHold);
        var seat = activation.Seat;
        if (usageHold is SeatUsageHoldFile file && file.Key != SeatHoldKey.For(activation))
            throw new ArgumentException("The usage hold belongs to another seat account or provider.");
        var adapter = WindowsTurnLauncher.CreateActivatedAdapter(activation, Registration(seat),
            (usageHold as SeatUsageHoldFile)?.Recorder(processes), clock, request);
        return new GatedSeat(seat.AgentId, Provider(seat.Family), SeatHoldKey.For(activation), adapter, usageHold, clock);
    }

    // Offline checks: the same seat with a stand-in for the Windows seat request (WindowsTurnLauncher.ForActivationCheck).
    internal static INativeSeat ForCheck(SeatActivation activation, Func<TurnRequest, CancellationToken, Task<TurnResult>> broker,
        ISeatUsageHold usageHold, TimeProvider? clock = null)
    {
        var seat = activation.Seat;
        if (usageHold is SeatUsageHoldFile file && file.Key != SeatHoldKey.For(activation))
            throw new ArgumentException("The usage hold belongs to another seat account or provider.");
        var adapter = NativeAdapter.ForActivatedWindowsSeat(seat.Family, Registration(seat), WindowsTurnLauncher.ForActivationCheck(activation, broker), false, clock);
        return new GatedSeat(seat.AgentId, Provider(seat.Family), SeatHoldKey.For(activation), adapter, usageHold, clock);
    }

    // Antigravity through the #164 adapter with a routine grant. The contained launcher (ContainedTurnLauncher) serves
    // the drill's stand-in only: no enrolment, seat task or reviewed client pin exists, so this seat is always Denied: its own
    // refusal code while the grant is incomplete, otherwise runtime.containment_unverified. Nothing is launched.
    public static INativeSeat Antigravity(AgentRegistration registration, AntigravityRoutineEnrollment enrollment,
        Func<Guid, AntigravityRoomPolicy?> roomPolicy, ISeatUsageHold usageHold, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(registration);
        ArgumentNullException.ThrowIfNull(enrollment);
        ArgumentNullException.ThrowIfNull(roomPolicy);
        ArgumentNullException.ThrowIfNull(usageHold);
        // The native seat needs the durable store, whose key names the seat's account.
        if (usageHold is not SeatUsageHoldFile { Key.Provider: NativeSeatProvider.Antigravity } file)
            throw new ArgumentException("The Antigravity seat needs its own durable usage hold.");
        var adapter = AntigravityAdapter.ForWindowsSeat(registration, enrollment, roomPolicy, UnverifiedLauncher.Instance, clock,
            new AntigravityHoldView(usageHold));
        return new UnlaunchedSeat(registration.AgentId, file.Key, adapter, adapter.Refusal);
    }

    // Grok Build through the #114 adapter with a routine grant. As for Antigravity, there is no enrolment, seat task or
    // reviewed client pin yet, so this seat is always Denied and nothing is launched.
    public static INativeSeat Grok(AgentRegistration registration, GrokEnrollment enrollment,
        Func<Guid, GrokRoomPolicy?> roomPolicy, ISeatUsageHold usageHold, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(registration);
        ArgumentNullException.ThrowIfNull(enrollment);
        ArgumentNullException.ThrowIfNull(roomPolicy);
        ArgumentNullException.ThrowIfNull(usageHold);
        if (usageHold is not SeatUsageHoldFile { Key.Provider: NativeSeatProvider.Grok } file)
            throw new ArgumentException("The Grok seat needs its own durable usage hold.");
        var adapter = GrokAdapter.ForWindowsSeat(registration, enrollment, roomPolicy, UnverifiedLauncher.Instance, clock, new GrokHoldView(usageHold));
        return new UnlaunchedSeat(registration.AgentId, file.Key, adapter, adapter.Refusal);
    }

    internal static AgentRegistration Registration(WindowsSeat seat) => new(seat.AgentId, seat.ProviderId, seat.ModelId,
        [Capability.StructuredResponse], "native." + seat.FamilyName, true, Entitlement.Permitted);

    internal static NativeSeatProvider Provider(NativeFamily family) => family switch {
        NativeFamily.Claude => NativeSeatProvider.Claude, NativeFamily.Codex => NativeSeatProvider.Codex,
        _ => throw new ArgumentOutOfRangeException(nameof(family))
    };

    internal static NativeSeatAvailability Map(ProviderHealth health) => health switch {
        ProviderHealth.Ready => NativeSeatAvailability.Ready, ProviderHealth.AuthRequired => NativeSeatAvailability.AuthRequired,
        ProviderHealth.UsageLimited => NativeSeatAvailability.UsageHeld, ProviderHealth.Denied => NativeSeatAvailability.Denied,
        ProviderHealth.Unavailable => NativeSeatAvailability.Unavailable, _ => NativeSeatAvailability.Unknown
    };

    internal static TurnResult Stop(TurnStatus status, string? code) => new(status, null, null, code, []);

    sealed class UnverifiedLauncher : ITurnLauncher
    {
        internal static readonly UnverifiedLauncher Instance = new();
        public Task<TurnResult> LaunchAsync(AgentRegistration registration, TurnRequest request, CancellationToken cancellation) =>
            Task.FromResult(Stop(TurnStatus.Denied, "runtime.containment_unverified"));
    }

    // The #164 adapter's own hold protocol over the provider-neutral store, so the host keeps one store type.
    internal sealed class AntigravityHoldView(ISeatUsageHold store) : IAntigravityUsageHold
    {
        public AntigravityUsageHoldState Read()
        {
            var state = store.Read() ?? throw new InvalidDataException("Usage hold unreadable.");
            return new(state.Held, [.. state.Pending.Select(p => new AntigravityPendingLaunch(p.Launch, p.Owner))]);
        }
        public AntigravityUsageAdmission TryBegin(Guid owner, Guid launch) => store.TryBegin(owner, launch) switch {
            SeatUsageAdmission.Admitted => AntigravityUsageAdmission.Admitted,
            SeatUsageAdmission.ForeignLaunch => AntigravityUsageAdmission.ForeignLaunch,
            _ => AntigravityUsageAdmission.Held
        };
        public void End(Guid launch, bool usageLimited) => store.End(launch, usageLimited);
    }

    // The #114 adapter's own hold protocol, over the same store.
    internal sealed class GrokHoldView(ISeatUsageHold store) : IGrokUsageHold
    {
        public GrokUsageHoldState Read()
        {
            var state = store.Read() ?? throw new InvalidDataException("Usage hold unreadable.");
            return new(state.Held, [.. state.Pending.Select(p => new GrokPendingLaunch(p.Launch, p.Owner))]);
        }
        public GrokUsageAdmission TryBegin(Guid owner, Guid launch) => store.TryBegin(owner, launch) switch {
            SeatUsageAdmission.Admitted => GrokUsageAdmission.Admitted,
            SeatUsageAdmission.ForeignLaunch => GrokUsageAdmission.ForeignLaunch,
            _ => GrokUsageAdmission.Held
        };
        public void End(Guid launch, bool usageLimited) => store.End(launch, usageLimited);
    }
}

// Claude Code / Codex: the activated NativeAdapter behind the usage-hold protocol of #164, ported unchanged in shape:
// the hold check, admission and any latch happen under one gate per seat; a store that cannot be read is held.
sealed class GatedSeat : INativeSeat
{
    readonly IProviderAdapter inner;
    readonly ISeatUsageHold hold;
    readonly TimeProvider clock;
    readonly Guid owner = Guid.NewGuid();
    readonly object gate = new();
    int latched;
    volatile bool authRequired;

    public Guid AgentId { get; }
    public NativeSeatProvider Provider { get; }
    public SeatHoldKey HoldKey { get; }

    internal GatedSeat(Guid agentId, NativeSeatProvider provider, SeatHoldKey key, IProviderAdapter inner, ISeatUsageHold hold, TimeProvider? clock)
    {
        AgentId = agentId; Provider = provider; HoldKey = key; this.inner = inner; this.hold = hold; this.clock = clock ?? TimeProvider.System;
    }

    // Null when the seat may be admitted; otherwise the refusal code. Only reader of the latch and the store.
    internal string? HoldRefusal()
    {
        lock (gate)
        {
            if (latched != 0) return NativeSeats.UnendedCode;
            SeatUsageHoldState? state;
            try { state = hold.Read(); }
            catch (Exception) { return NativeSeats.HoldUnreadableCode; }
            if (state is null || state.Pending is null) return NativeSeats.HoldUnreadableCode;
            if (state.Held) return NativeSeats.HoldCode;
            return state.Pending.Any(p => p.Owner != owner) ? NativeSeats.UnendedCode : null;
        }
    }

    void Latch() { lock (gate) latched = 1; }

    public Task<AgentRegistration> DiscoverAsync(CancellationToken cancellation) => inner.DiscoverAsync(cancellation);

    public async Task<ProviderHealth> HealthAsync(CancellationToken cancellation)
    {
        var health = await inner.HealthAsync(cancellation);
        if (health != ProviderHealth.Ready) return health;
        return HoldRefusal() switch {
            null => authRequired ? ProviderHealth.AuthRequired : ProviderHealth.Ready,
            NativeSeats.UnendedCode => ProviderHealth.Unknown,
            _ => ProviderHealth.UsageLimited
        };
    }

    public async Task<NativeSeatStatus> StatusAsync(CancellationToken cancellation)
    {
        var health = await inner.HealthAsync(cancellation);
        if (health != ProviderHealth.Ready) return new(AgentId, Provider, NativeSeats.Map(health), "seat.not_ready");
        return HoldRefusal() switch {
            null when authRequired => new(AgentId, Provider, NativeSeatAvailability.AuthRequired, NativeSeats.AuthCode),
            null => new(AgentId, Provider, NativeSeatAvailability.Ready, null),
            NativeSeats.UnendedCode => new(AgentId, Provider, NativeSeatAvailability.Unknown, NativeSeats.UnendedCode),
            var code => new(AgentId, Provider, NativeSeatAvailability.UsageHeld, code)
        };
    }

    public async Task<TurnResult> InvokeAsync(TurnRequest request, CancellationToken cancellation)
    {
        if (request is null) throw new ContractException(ErrorCode.InvalidInput);
        request.Validate();
        if (request.AgentId != AgentId) return NativeSeats.Stop(TurnStatus.Denied, NativeSeats.WrongAgentCode);
        // A seat that reported AuthRequired is not contacted again by this host instance: the owner signs the seat account
        // in and restarts the host (#184 B2: a signed-out seat must not be launched once per new room).
        if (authRequired) return NativeSeats.Stop(TurnStatus.AuthRequired, NativeSeats.AuthCode);
        if (cancellation.IsCancellationRequested) return NativeSeats.Stop(TurnStatus.Cancelled, "runtime.cancelled");
        if (request.DeadlineUtc <= clock.GetUtcNow()) return NativeSeats.Stop(TurnStatus.TimedOut, "runtime.deadline");
        var launch = Guid.NewGuid();
        SeatUsageAdmission admission;
        lock (gate)
        {
            if (HoldRefusal() is { } held) return NativeSeats.Stop(TurnStatus.UsageLimited, held);
            try { admission = hold.TryBegin(owner, launch); }
            // The store may have committed before failing to acknowledge: hold locally; a new host sees it as foreign.
            catch (Exception) { Latch(); return NativeSeats.Stop(TurnStatus.UsageLimited, NativeSeats.HoldUnreadableCode); }
        }
        if (admission != SeatUsageAdmission.Admitted)
            return NativeSeats.Stop(TurnStatus.UsageLimited, admission == SeatUsageAdmission.Held ? NativeSeats.HoldCode : NativeSeats.UnendedCode);
        bool ended = false, limited = false;
        try
        {
            // The admission write took time: check again before anything starts.
            if (cancellation.IsCancellationRequested) { ended = true; return NativeSeats.Stop(TurnStatus.Cancelled, "runtime.cancelled"); }
            if (request.DeadlineUtc <= clock.GetUtcNow()) { ended = true; return NativeSeats.Stop(TurnStatus.TimedOut, "runtime.deadline"); }
            var result = await inner.InvokeAsync(request, cancellation);
            result.Validate();
            // Unknown: the process tree or the outcome is unverified. The launch stays unended, holding the seat.
            if (result.Status == TurnStatus.Unknown) { Latch(); return result; }
            ended = true;
            limited = result.Status == TurnStatus.UsageLimited;
            if (result.Status == TurnStatus.AuthRequired) authRequired = true;
            // The limit is noted for the hold. A caller that stopped the turn, or whose deadline passed, is still told that.
            if (limited && cancellation.IsCancellationRequested) return NativeSeats.Stop(TurnStatus.Cancelled, "runtime.cancelled");
            if (limited && request.DeadlineUtc <= clock.GetUtcNow()) return NativeSeats.Stop(TurnStatus.TimedOut, "runtime.deadline");
            return result;
        }
        // A thrown fault (including a cancellation the adapter did not confirm) has unknown effect: hold the seat.
        catch (Exception) { Latch(); throw; }
        finally
        {
            if (ended)
                lock (gate)
                {
                    try { hold.End(launch, limited); }
                    catch (Exception) { Latch(); }
                }
        }
    }
}

// Antigravity and Grok: the adapter keeps its own hold gate; this seat refuses every launch until a real client is pinned,
// enrolled and reviewed for the contained launcher (#175 blocker).
sealed class UnlaunchedSeat(Guid agentId, SeatHoldKey key, IProviderAdapter adapter, Func<string?> refusal) : INativeSeat
{
    internal const bool SeatLauncherVerified = false;
    public Guid AgentId { get; } = agentId;
    public SeatHoldKey HoldKey { get; } = key;
    public NativeSeatProvider Provider => HoldKey.Provider;

    string Refusal => refusal() ?? "runtime.containment_unverified";

    public async Task<AgentRegistration> DiscoverAsync(CancellationToken cancellation) =>
        (await adapter.DiscoverAsync(cancellation)) with { Enabled = SeatLauncherVerified && refusal() is null };

    public async Task<ProviderHealth> HealthAsync(CancellationToken cancellation)
    {
        var health = await adapter.HealthAsync(cancellation);
        return SeatLauncherVerified ? health : ProviderHealth.Denied;
    }

    public async Task<NativeSeatStatus> StatusAsync(CancellationToken cancellation) =>
        new(AgentId, Provider, NativeSeats.Map(await HealthAsync(cancellation)), SeatLauncherVerified ? null : Refusal);

    public Task<TurnResult> InvokeAsync(TurnRequest request, CancellationToken cancellation)
    {
        if (request is null) throw new ContractException(ErrorCode.InvalidInput);
        request.Validate();
        if (request.AgentId != AgentId) return Task.FromResult(NativeSeats.Stop(TurnStatus.Denied, NativeSeats.WrongAgentCode));
        return SeatLauncherVerified ? adapter.InvokeAsync(request, cancellation)
            : Task.FromResult(NativeSeats.Stop(TurnStatus.Denied, Refusal));
    }
}
