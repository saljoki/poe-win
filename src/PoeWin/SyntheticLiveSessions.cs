using System.Collections.Immutable;
using Poe.Contracts;
using Poe.Contracts.V2;
using Poe.Live;
using Poe.Policy;

namespace PoeWin;

// One simulated lifecycle in the synthetic workspace, with its own C28 grant.
// The operator action names the exact binding; every other launch input originates here.
internal sealed class SyntheticLiveSessions : IAsyncDisposable
{
    static readonly TimeSpan ApprovalLifetime = TimeSpan.FromMinutes(2);
    static readonly TimeSpan SessionLifetime = TimeSpan.FromMinutes(10);
    static readonly ImmutableArray<string> Capabilities = [PolicyCapabilities.SessionResume];
    readonly Lock gate = new();
    readonly Caller owner;
    readonly RoomSpec room;
    readonly TimeProvider clock;
    readonly AgentPolicyPin pin;
    readonly string pinDigest;
    readonly InteractiveSessionBinding binding;
    readonly string bindingDigest;
    readonly InteractiveSessionManager sessions;
    readonly InMemoryGrantAuthority grants = new();
    readonly Guid turnId = Guid.NewGuid();
    InteractiveSessionApproval? approval;
    bool launched;
    volatile bool disposed;

    internal SyntheticLiveSessions(string directory, Caller owner, RoomSpec room, AgentRegistration registration,
        long enrollmentRevision, SqlitePolicyDecisionLog decisions, TimeProvider clock)
    {
        this.owner = owner;
        this.room = room;
        this.clock = clock;
        var project = room.ProjectId ?? throw new ContractException(ErrorCode.Denied);
        if (room.Classification != Classification.NonSensitive || registration.ExecutionProfile != "fixture.synthetic" ||
            room.Seats[0].AgentId != registration.AgentId || room.Seats[0].ExpectedEnrollmentRevision != enrollmentRevision)
            throw new ContractException(ErrorCode.Denied);
        const string account = "fixture.planner";
        // The fixture has a zero-byte write budget: it holds handles only in memory and never opens the workspace.
        // This in-process fixture simulates egress filtering and a filesystem quota. Never copy this pin to a real adapter.
        pin = new(registration.AgentId, registration.ProviderId, account, registration.ModelId, registration.ExecutionProfile,
            Capabilities, enrollmentRevision, registration.Enabled, registration.PolicyStatus, TermsAttestation.Permitted,
            BillingMode.Fixture, false, IsolationTier.PerPairEgressFiltered, HasFilesystemQuota: true, AcceptedRisks: []);
        pinDigest = pin.ComputeIdentityDigest();
        binding = new(InteractiveProtocolKind.SyntheticFixture, pin.ProviderId, account, pin.AgentId, room.RoomId, project,
            pin.ExecutionProfile, Path.Combine(directory, "synthetic-interactive"));
        bindingDigest = binding.ComputeDigest();
        var policy = HostPolicy.Engine(decisions, owner, project, room.PolicyVersion, grants, clock);
        sessions = new(policy, [new SyntheticInteractiveAdapter { EndpointKindToReturn = InteractiveEndpointKind.LocalStdio }],
            new(Enabled: true, MaxConcurrentSessions: 1), clock);
    }

    internal LiveInventorySnapshot Inventory(Caller caller)
    {
        RequireOwner(caller);
        return sessions.GetInventory(caller);
    }

    internal object Overview(Caller caller)
    {
        lock (gate)
        {
            return new
            {
                inventory = Inventory(caller),
                proposal = launched ? null : new
                {
                    bindingDigest, binding.Protocol, binding.RoomId, binding.ProjectId, binding.AgentId, binding.ProviderId,
                    binding.ProviderAccountRef, binding.ExecutionProfile
                }
            };
        }
    }

    internal InteractiveSessionApproval Confirm(Caller caller, string digest)
    {
        RequireOwner(caller);
        if (!string.Equals(bindingDigest, digest, StringComparison.Ordinal)) throw new ContractException(ErrorCode.Denied);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (launched) throw new ContractException(ErrorCode.Conflict);
            var now = clock.GetUtcNow();
            if (approval is { } pending && pending.ExpiresUtc > now) return pending;
            var confirmed = InteractiveSessionApproval.Create(caller, binding, now, ApprovalLifetime);
            if (confirmed.BindingDigest != bindingDigest) throw new ContractException(ErrorCode.Denied);
            return approval = confirmed;
        }
    }

    internal async Task<InteractiveSessionDescriptor> LaunchAsync(Caller caller, Guid approvalId, CancellationToken cancellation)
    {
        RequireOwner(caller);
        InteractiveSessionApproval confirmed;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            cancellation.ThrowIfCancellationRequested();
            if (launched) throw new ContractException(ErrorCode.Conflict);
            var now = clock.GetUtcNow();
            if (approval is not { } pending || pending.ApprovalId != approvalId || pending.ExpiresUtc <= now)
                throw new ContractException(ErrorCode.Denied);
            confirmed = pending;
            grants.Issue(new(room.RoomId, turnId, pin.AgentId), Capabilities, [], room.PolicyVersion, now + SessionLifetime);
            approval = null;
            launched = true;
        }
        try
        {
            return await sessions.LaunchAsync(new(caller, confirmed, binding, turnId, room.Classification, room.PolicyVersion,
                pin, pinDigest, pin.EnrollmentRevision, Capabilities, SessionLifetime), cancellation);
        }
        catch when (sessions.GetInventory(owner).Sessions.IsEmpty)
        {
            // Refused before a session was reserved, for example because the decision could not be recorded. Nothing can be
            // running, so the operator may confirm and launch again.
            lock (gate)
            {
                grants.RevokeScope(room.RoomId, pin.AgentId);
                launched = false;
            }
            throw;
        }
    }

    internal Task<InteractiveSessionDescriptor> ReconnectAsync(Caller caller, Guid id, long revision, CancellationToken cancellation)
    {
        RequireOwner(caller);
        return sessions.ReconnectAsync(new(caller, id, revision, binding, turnId, room.Classification, room.PolicyVersion,
            pin, pinDigest, pin.EnrollmentRevision, Capabilities), cancellation);
    }

    internal Task<InteractiveSessionDescriptor> ProbeAsync(Caller caller, Guid id, CancellationToken cancellation)
    {
        RequireOwner(caller);
        return sessions.ProbeStatusAsync(caller, id, cancellation);
    }

    internal async Task<InteractiveSessionDescriptor> StopAsync(Caller caller, Guid id, long revision, CancellationToken cancellation)
    {
        RequireOwner(caller);
        var stopped = await sessions.StopAsync(new(caller, id, revision, "fixture.operator_stop"), cancellation);
        if (stopped.State == InteractiveSessionState.Stopped) grants.RevokeScope(room.RoomId, pin.AgentId);
        return stopped;
    }

    void RequireOwner(Caller caller)
    {
        if (caller != owner) throw new ContractException(ErrorCode.Unauthorized);
        ObjectDisposedException.ThrowIf(disposed, this);
    }

    public async ValueTask DisposeAsync()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            grants.RevokeScope(room.RoomId, pin.AgentId);
            approval = null;
        }
        // The application drains requests before disposal. A remaining fixture handle needs only an in-memory stop.
        foreach (var session in sessions.GetInventory(owner).Sessions)
            if (session.State is InteractiveSessionState.Running or InteractiveSessionState.Unknown)
                await sessions.StopAsync(new(owner, session.SessionId, session.Revision, "fixture.host_stopped"));
    }
}
