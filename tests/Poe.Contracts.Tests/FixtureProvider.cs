using Poe.Contracts;

namespace Poe.Contracts.Tests;

// Import this fixture into component tests only. No process, network, clock or model account.
public sealed class FixtureProvider(AgentRegistration registration,Func<TurnRequest,TurnResult> respond) : IProviderAdapter
{
    private readonly AgentRegistration registered=registration ?? throw new ContractException(ErrorCode.InvalidInput);
    private readonly Func<TurnRequest,TurnResult> invoke=respond ?? throw new ContractException(ErrorCode.InvalidInput);

    public Task<AgentRegistration> DiscoverAsync(CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        registered.Validate();
        return Task.FromResult(registered);
    }

    public Task<ProviderHealth> HealthAsync(CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        return Task.FromResult(registered.Enabled && registered.PolicyStatus==Entitlement.Permitted
            ? ProviderHealth.Ready : ProviderHealth.Denied);
    }

    public async Task<TurnResult> InvokeAsync(TurnRequest request,CancellationToken cancellation)
    {
        if (request==null) throw new ContractException(ErrorCode.InvalidInput);
        request.Validate();
        if (await HealthAsync(cancellation)!=ProviderHealth.Ready || registered.AgentId!=request.AgentId ||
            !request.AllowedCapabilities.All(registered.Capabilities.Contains))
            return new(TurnStatus.Denied,null,null,"fixture.denied",[]);
        var result=invoke(request) ?? throw new ContractException(ErrorCode.InvalidInput);
        result.Validate();
        return result;
    }
}
