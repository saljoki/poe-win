using Poe.Contracts;

namespace Poe.Runtime.Windows.Collaboration;

// A Grok or Antigravity seat. Like WindowsSeat it is supplied by the trusted coordinator, never by a turn. It carries no
// digest: the executable is checked against the pin compiled into the client's own package.
internal sealed record ContainedSeat(NativeSeatProvider Provider, Guid AgentId, Guid ProviderId, string ModelId,
    string AccountSid, string Executable, DateTimeOffset OperatorConsentUtc, SeatLimits Limits)
{
    internal string Name => Provider switch {
        NativeSeatProvider.Grok => "grok", NativeSeatProvider.Antigravity => "antigravity", _ => throw new ArgumentOutOfRangeException(nameof(Provider))
    };

    internal void Validate(DateTimeOffset now)
    {
        if (Provider is not (NativeSeatProvider.Grok or NativeSeatProvider.Antigravity) || AgentId == Guid.Empty || ProviderId == Guid.Empty ||
            string.IsNullOrWhiteSpace(ModelId) || ModelId.Length > 128 || !WindowsSeat.LocalAccount(AccountSid) || !WindowsSeat.SafeFile(Executable) ||
            OperatorConsentUtc == default || OperatorConsentUtc.Offset != TimeSpan.Zero || OperatorConsentUtc > now || Limits is null)
            throw new ArgumentException("Invalid contained seat");
        Limits.Validate();
    }

    // Text only: neither client is ever given a tool.
    static bool TextOnly(IEnumerable<Capability> capabilities) => capabilities.All(c => c == Capability.StructuredResponse);

    internal bool Admits(AgentRegistration agent, TurnRequest turn) =>
        agent.Enabled && agent.PolicyStatus == Entitlement.Permitted && agent.AgentId == AgentId && agent.ProviderId == ProviderId &&
        agent.ModelId == ModelId && agent.ExecutionProfile == "fixture." + Name && TextOnly(agent.Capabilities) && Accepts(turn);

    // The worker's own check of the request it read from the pipe.
    internal bool Accepts(TurnRequest turn) => turn.AgentId == AgentId && turn.Mode == RoomMode.Roundtable && TextOnly(turn.AllowedCapabilities);
}

// The host's side of a contained Grok or Antigravity turn (#126). It admits only the fixture profile of the disposable drill, so
// no enrolled seat can reach it: NativeSeats still composes both with a launcher that refuses every turn. A real seat also needs
// a reviewed client pin, the runtime review its package names, an enrolment and an activation like SeatActivation, and an
// owner-approved pilot.
internal sealed class ContainedTurnLauncher : ITurnLauncher
{
    readonly ContainedSeat seat;
    readonly Func<TurnRequest, CancellationToken, Task<TurnResult>> broker;
    readonly TimeProvider clock;

    ContainedTurnLauncher(ContainedSeat seat, Func<TurnRequest, CancellationToken, Task<TurnResult>> broker, TimeProvider? clock)
    {
        ArgumentNullException.ThrowIfNull(seat);
        ArgumentNullException.ThrowIfNull(broker);
        this.clock = clock ?? TimeProvider.System;
        seat.Validate(this.clock.GetUtcNow());
        this.seat = seat; this.broker = broker;
    }

    internal static ContainedTurnLauncher ForBoundaryDrill(ContainedSeat seat, Func<TurnRequest, CancellationToken, Task<TurnResult>> broker,
        TimeProvider? clock = null) => new(seat, broker, clock);

    public async Task<TurnResult> LaunchAsync(AgentRegistration registration, TurnRequest request, CancellationToken cancellation)
    {
        if (registration is null || request is null) throw new ContractException(ErrorCode.InvalidInput);
        registration.Validate();
        request.Validate();
        if (cancellation.IsCancellationRequested) return WindowsTurnLauncher.Stop(TurnStatus.Cancelled, "runtime.cancelled");
        var remaining = request.DeadlineUtc - clock.GetUtcNow();
        if (remaining <= TimeSpan.Zero) return WindowsTurnLauncher.Stop(TurnStatus.TimedOut, "runtime.deadline");
        if (!seat.Admits(registration, request)) return WindowsTurnLauncher.Stop(TurnStatus.Denied, "runtime.containment_unverified");
        return await WindowsTurnLauncher.DispatchAsync(clock, request, remaining, broker, cancellation);
    }
}
