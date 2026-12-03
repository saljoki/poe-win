using Poe.Contracts;

namespace Poe.Contracts.Tests;

// Import this fixture into component tests only. No process, network, clock or model account.
public sealed class FixtureProvider(AgentRegistration registration,Func<TurnRequest,TurnResult> respond) : IProviderAdapter
{
    public Task<AgentRegistration> DiscoverAsync(CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        registration.Validate();
        return Task.FromResult(registration);
    }

    public Task<ProviderHealth> HealthAsync(CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        return Task.FromResult(registration.Enabled && registration.PolicyStatus==Entitlement.Permitted
            ? ProviderHealth.Ready : ProviderHealth.Denied);
    }

    public async Task<TurnResult> InvokeAsync(TurnRequest request,CancellationToken cancellation)
    {
        request.Validate();
        if (await HealthAsync(cancellation)!=ProviderHealth.Ready || registration.AgentId!=request.AgentId ||
            !request.AllowedCapabilities.All(registration.Capabilities.Contains))
            return new(TurnStatus.Denied,null,null,null,"fixture.denied",[]);
        var result=respond(request);
        result.Validate();
        return result;
    }
}
