using System.Collections.Immutable;
using Poe.Contracts;

namespace Poe.Providers;

public enum NativeFamily { Claude, Codex }

// The public injectable launcher handles fixture profiles only. Windows enrollment composes
// its own guarded launcher; neither profile selection nor a request supplies a command.
public sealed class NativeAdapter : IProviderAdapter
{
    readonly AgentRegistration registration;
    readonly ITurnLauncher launcher;
    readonly bool paidFallback;
    readonly TimeProvider clock;
    readonly string profile;
    readonly bool pendingClientPolicy;
    readonly bool roomTools;

    public NativeAdapter(NativeFamily family, AgentRegistration registration, ITurnLauncher launcher,
        bool paidFallback = false, TimeProvider? clock = null)
        : this("fixture."+FamilyName(family),registration,launcher,paidFallback,clock) {}

    static string FamilyName(NativeFamily family)=>family switch {
        NativeFamily.Claude=>"claude",NativeFamily.Codex=>"codex",_=>throw new ArgumentOutOfRangeException(nameof(family))
    };

    NativeAdapter(string profile,AgentRegistration registration,ITurnLauncher launcher,bool paidFallback,TimeProvider? clock,bool pendingClientPolicy=false,bool roomTools=false)
    {
        if (registration == null) throw new ContractException(ErrorCode.InvalidInput);
        registration.Validate();
        this.profile = profile;
        this.registration = registration;
        this.launcher = launcher ?? throw new ArgumentNullException(nameof(launcher));
        this.paidFallback = paidFallback;
        this.pendingClientPolicy = pendingClientPolicy;
        this.roomTools = roomTools;
        this.clock = clock ?? TimeProvider.System;
    }

    // Restricted to the Windows composition root so public callers cannot inject a launcher for native.*.
    internal static NativeAdapter ForUnverifiedWindowsSeat(NativeFamily family,AgentRegistration registration,ITurnLauncher launcher,
        bool paidFallback,TimeProvider? clock) => new("native."+FamilyName(family),registration,launcher,paidFallback,clock,pendingClientPolicy:true);

    // Restricted to the Windows composition root. Its launcher is built from a SeatActivation, which
    // carries the seat's consent, its accepted risks and the host's activation settings. roomTools: the launcher opens the
    // room tools for a turn that allows them.
    internal static NativeAdapter ForActivatedWindowsSeat(NativeFamily family,AgentRegistration registration,ITurnLauncher launcher,
        bool paidFallback,TimeProvider? clock,bool roomTools=false) => new("native."+FamilyName(family),registration,launcher,paidFallback,clock,roomTools:roomTools);

    // #190: the attended desktop seat. Its own profile, attended.<family>, keeps it out of every native.* policy. The launcher
    // is the attended launcher composed by AttendedSeats, never a caller's.
    internal static NativeAdapter ForAttendedSeat(NativeFamily family,AgentRegistration registration,ITurnLauncher launcher,TimeProvider? clock) =>
        new("attended."+FamilyName(family),registration,launcher,false,clock);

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

    bool Offers(Capability capability) => capability == Capability.StructuredResponse || roomTools && capability == Capability.ReadOnlyTools;

    AgentRegistration Effective => registration with {
        Enabled = Eligible && !pendingClientPolicy,
        Capabilities = registration.Capabilities.Where(Offers).ToImmutableArray()
    };

    public Task<AgentRegistration> DiscoverAsync(CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        return Task.FromResult(Effective);
    }

    public Task<ProviderHealth> HealthAsync(CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        return Task.FromResult(Eligible && !pendingClientPolicy ? ProviderHealth.Ready : ProviderHealth.Denied);
    }

    public async Task<TurnResult> InvokeAsync(TurnRequest request, CancellationToken cancellation)
    {
        if (request == null) throw new ContractException(ErrorCode.InvalidInput);
        request.Validate();
        if (!Eligible || request.Mode != RoomMode.Roundtable || request.AgentId != registration.AgentId ||
            request.AllowedCapabilities.Any(capability => !Offers(capability) ||
                !registration.Capabilities.Contains(capability)))
            return pendingClientPolicy ? new(TurnStatus.Denied,null,null,"runtime.containment_unverified",[]) : Stop(TurnStatus.Denied);
        if (cancellation.IsCancellationRequested) return Stop(TurnStatus.Cancelled);
        TimeSpan remaining = request.DeadlineUtc - clock.GetUtcNow();
        if (remaining <= TimeSpan.Zero) return Stop(TurnStatus.TimedOut);
        // The trusted launcher enforces process lifetime. Signal both caller cancellation
        // and the absolute deadline even when a turn is already in flight.
        using var deadline = new CancellationTokenSource(remaining < TimeSpan.FromSeconds(RoomLimits.Pilot.TurnTimeoutSeconds) ? remaining : TimeSpan.FromSeconds(RoomLimits.Pilot.TurnTimeoutSeconds),clock);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation,deadline.Token);
        try
        {
            // An enrolled Windows launcher needs the original registration to check the supplied
            // IDs, model and capabilities before returning the version-specific policy refusal.
            var result = await launcher.LaunchAsync(pendingClientPolicy ? registration : Effective, request, stop.Token);
            result.Validate();
            // Both hold the seat, so they take precedence even if the deadline or caller fired: a client that may still be
            // running, and an account at its limit. The seat that records the hold then answers for the stop.
            if (result.Status is TurnStatus.Unknown or TurnStatus.UsageLimited) return result;
            stop.Token.ThrowIfCancellationRequested();
            return result;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        { return Stop(cancellation.IsCancellationRequested ? TurnStatus.Cancelled : TurnStatus.TimedOut); }
    }

    internal static TurnResult Stop(TurnStatus status) => new(status,null,null,null,[]);
}
