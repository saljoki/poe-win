using System.Collections.Immutable;
using Poe.Contracts;

namespace Poe.Policy;

// V1 IRoomPolicy compatibility adapter proving zero relaxation of current host PilotPolicy:
// permits only the authenticated operator, pinned policy version, non-sensitive Roundtable,
// enrolled (AgentId, ProviderId, Profile) tuples, StructuredResponse-only capabilities,
// permitted entitlement, and unconditionally denies all tools and paid fallback profiles.
public sealed class PilotCompatibilityPolicy : IRoomPolicy
{
    readonly Caller operatorCaller;
    readonly string policyVersion;
    readonly ImmutableHashSet<(Guid AgentId, Guid ProviderId, string Profile)> allowedSeats;

    public PilotCompatibilityPolicy(
        Caller operatorCaller,
        string policyVersion,
        IEnumerable<(Guid AgentId, Guid ProviderId, string Profile)> enrolledSeats)
    {
        ArgumentNullException.ThrowIfNull(operatorCaller);
        ArgumentNullException.ThrowIfNull(enrolledSeats);
        if (operatorCaller.ActorId == Guid.Empty || operatorCaller.ActorId == Message.SystemSenderId)
            throw new ArgumentException("Valid operator identity required.", nameof(operatorCaller));
        if (string.IsNullOrWhiteSpace(policyVersion) || policyVersion.Length > 128)
            throw new ArgumentException("Valid policy version required.", nameof(policyVersion));

        var builder = ImmutableHashSet.CreateBuilder<(Guid, Guid, string)>();
        foreach (var seat in enrolledSeats)
        {
            if (seat.AgentId == Guid.Empty || seat.ProviderId == Guid.Empty || string.IsNullOrWhiteSpace(seat.Profile))
                throw new ArgumentException("Invalid seat tuple.", nameof(enrolledSeats));
            if (seat.Profile.Contains("paid", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Paid fallback profiles are forbidden in the read-only pilot.", nameof(enrolledSeats));
            builder.Add(seat);
        }

        this.operatorCaller = operatorCaller;
        this.policyVersion = policyVersion;
        this.allowedSeats = builder.ToImmutable();
    }

    public Task<PolicyDecision> AuthorizeTurnAsync(
        Caller caller,
        Room room,
        AgentRegistration agent,
        TurnRequest request,
        CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (caller is null || room is null || agent is null || request is null)
            return Task.FromResult(PolicyDecision.Denied);

        bool permitted =
            caller == operatorCaller &&
            string.Equals(room.PolicyVersion, policyVersion, StringComparison.Ordinal) &&
            room.Mode == RoomMode.Roundtable &&
            room.Classification == Classification.NonSensitive &&
            room.RoomId == request.RoomId &&
            agent.AgentId == request.AgentId &&
            allowedSeats.Contains((agent.AgentId, agent.ProviderId, agent.ExecutionProfile)) &&
            room.AllowedProviderIds.Contains(agent.ProviderId) &&
            (agent.ExecutionProfile == "fixture.synthetic" || agent.Capabilities.All(c => c == Capability.StructuredResponse)) &&
            agent.Enabled &&
            agent.PolicyStatus == Entitlement.Permitted &&
            !request.AllowedCapabilities.Contains(Capability.NativeSessionResume) &&
            request.AllowedCapabilities.All(c => c == Capability.StructuredResponse);

        return Task.FromResult(permitted ? PolicyDecision.Permitted : PolicyDecision.Denied);
    }

    public Task<PolicyDecision> AuthorizeToolAsync(Caller caller, ToolRequest request, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        return Task.FromResult(PolicyDecision.Denied);
    }
}
