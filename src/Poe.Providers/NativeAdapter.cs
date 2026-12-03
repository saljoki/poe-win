using System.Collections.Immutable;
using Poe.Contracts;

namespace Poe.Providers;

public enum NativeFamily { Claude, Codex }

// Only a fixture registration can reach the launcher in this release. There is
// no API-key route and the caller cannot select a command, account or endpoint.
public sealed class NativeAdapter : IProviderAdapter
{
    readonly AgentRegistration registration;
    readonly ITurnLauncher launcher;
    readonly bool paidFallback;
    readonly TimeProvider clock;
    readonly string profile;

    public NativeAdapter(NativeFamily family, AgentRegistration registration, ITurnLauncher launcher,
        bool paidFallback = false, TimeProvider? clock = null)
        : this(family switch {
            NativeFamily.Claude => "fixture.claude", NativeFamily.Codex => "fixture.codex",
            _ => throw new ArgumentOutOfRangeException(nameof(family))
        }, registration,launcher,paidFallback,clock) {}

    NativeAdapter(string profile,AgentRegistration registration,ITurnLauncher launcher,bool paidFallback,TimeProvider? clock)
    {
        if (registration == null) throw new ContractException(ErrorCode.InvalidInput);
        registration.Validate();
        this.profile = profile;
        this.registration = registration;
        this.launcher = launcher ?? throw new ArgumentNullException(nameof(launcher));
        this.paidFallback = paidFallback;
        this.clock = clock ?? TimeProvider.System;
    }

    // Deterministic built-in for an unconnected demo. It has no process or I/O.
    public static IProviderAdapter CreateSynthetic(Guid agentId,Guid providerId) =>
        new NativeAdapter("fixture.synthetic",new(agentId,providerId,"synthetic-v1",[Capability.StructuredResponse],
            "fixture.synthetic",true,Entitlement.Permitted),new SyntheticResponder(),false,null);

    sealed class SyntheticResponder : ITurnLauncher
    {
        public Task<TurnResult> LaunchAsync(AgentRegistration registration,TurnRequest request,CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            string answer = request.Purpose switch {
                TurnPurpose.InitialAssessment => "Synthetic initial assessment.",
                TurnPurpose.PeerReply => "Synthetic peer reply.",
                TurnPurpose.Synthesis => "Synthetic synthesis.",
                _ => throw new ContractException(ErrorCode.InvalidInput)
            };
            return Task.FromResult(new TurnResult(TurnStatus.Success,answer,null,null,[]));
        }
    }

    bool Eligible => registration.Enabled && registration.PolicyStatus == Entitlement.Permitted &&
        !paidFallback && registration.ExecutionProfile == profile;

    AgentRegistration Effective => registration with {
        Enabled = Eligible,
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
        return Task.FromResult(Eligible ? ProviderHealth.Ready : ProviderHealth.Denied);
    }

    public async Task<TurnResult> InvokeAsync(TurnRequest request, CancellationToken cancellation)
    {
        if (request == null) throw new ContractException(ErrorCode.InvalidInput);
        request.Validate();
        if (!Eligible || request.Mode != RoomMode.Roundtable || request.AgentId != registration.AgentId ||
            request.AllowedCapabilities.Any(capability => capability != Capability.StructuredResponse ||
                !registration.Capabilities.Contains(capability)))
            return Stop(TurnStatus.Denied);
        if (cancellation.IsCancellationRequested) return Stop(TurnStatus.Cancelled);
        TimeSpan remaining = request.DeadlineUtc - clock.GetUtcNow();
        if (remaining <= TimeSpan.Zero) return Stop(TurnStatus.TimedOut);
        // The trusted launcher enforces process lifetime. Signal both caller cancellation
        // and the absolute deadline even when a turn is already in flight.
        using var deadline = new CancellationTokenSource(remaining < TimeSpan.FromSeconds(RoomLimits.Pilot.TurnTimeoutSeconds) ? remaining : TimeSpan.FromSeconds(RoomLimits.Pilot.TurnTimeoutSeconds),clock);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation,deadline.Token);
        try
        {
            var result = await launcher.LaunchAsync(Effective, request, stop.Token);
            result.Validate();
            // Unverified process-tree cleanup takes precedence even if the deadline or caller fired.
            if (result.Status==TurnStatus.Unknown && result.DiagnosticCode=="runtime.cleanup_unverified") return result;
            stop.Token.ThrowIfCancellationRequested();
            return result;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        { return Stop(cancellation.IsCancellationRequested ? TurnStatus.Cancelled : TurnStatus.TimedOut); }
    }

    internal static TurnResult Stop(TurnStatus status) => new(status,null,null,null,[]);
}
