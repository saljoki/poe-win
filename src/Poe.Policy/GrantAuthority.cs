using System.Collections.Immutable;
using Poe.Contracts;

namespace Poe.Policy;

// Atomic snapshot of live non-revoked grants together with the exact GrantRevision observed
// under a single lock / read transaction (S5).
public sealed record ActiveGrantSnapshot(ImmutableArray<PolicyGrant> Grants, long GrantRevision);

public interface IGrantAuthority
{
    PolicyGrant Issue(
        GrantScope scope,
        ImmutableArray<string> capabilities,
        ImmutableArray<ResourceScope> resources,
        string policyVersion,
        DateTimeOffset expiresUtc);

    long RevokeGrant(Guid grantId);
    long RevokeScope(Guid roomId, Guid? agentId = null);
    bool IsRevoked(Guid grantId);
    long HighWaterRevision();
    long CurrentRevision(Guid roomId, Guid? agentId = null);
    ActiveGrantSnapshot GetActiveSnapshot(GrantScope target, DateTimeOffset now);
    ImmutableArray<PolicyGrant> GetActiveGrants(GrantScope target, DateTimeOffset now);
}

// Thread-safe in-process grant and revocation authority for fast unit fixtures.
// For restart-durable revision high-water marks and persistent revocations (S4),
// use SqliteGrantAuthority.
public sealed class InMemoryGrantAuthority : IGrantAuthority
{
    readonly object gate = new();
    readonly Dictionary<Guid, PolicyGrant> grants = new();
    readonly HashSet<Guid> revoked = new();
    readonly Dictionary<(Guid RoomId, Guid? AgentId), long> scopeRevisions = new();
    readonly Dictionary<(Guid RoomId, Guid AgentId), long> agentRevokedBefore = new();
    long globalRevision;

    public PolicyGrant Issue(
        GrantScope scope,
        ImmutableArray<string> capabilities,
        ImmutableArray<ResourceScope> resources,
        string policyVersion,
        DateTimeOffset expiresUtc)
    {
        if (scope is null) throw new ContractException(ErrorCode.InvalidInput);
        scope.Validate();
        var canonicalCaps = PolicyCapabilities.Canonical(capabilities);
        var resourceList = resources.IsDefault ? ImmutableArray<ResourceScope>.Empty : resources;

        lock (gate)
        {
            long nextRev = checked(globalRevision + 1);
            if (nextRev > Wire.MaxExactInteger) throw new ContractException(ErrorCode.Conflict);
            var grant = new PolicyGrant(
                Guid.NewGuid(),
                scope,
                canonicalCaps,
                resourceList,
                policyVersion,
                nextRev,
                expiresUtc);
            // Validate before mutating revisions so invalid inputs never bump state.
            grant.Validate();
            BumpRevisionLocked(scope.RoomId, scope.AgentId);
            grants.Add(grant.GrantId, grant);
            return grant;
        }
    }

    public long RevokeGrant(Guid grantId)
    {
        if (grantId == Guid.Empty) throw new ContractException(ErrorCode.InvalidInput);
        lock (gate)
        {
            if (!grants.TryGetValue(grantId, out var grant))
                throw new ContractException(ErrorCode.NotFound);
            revoked.Add(grantId);
            return BumpRevisionLocked(grant.Scope.RoomId, grant.Scope.AgentId);
        }
    }

    public long RevokeScope(Guid roomId, Guid? agentId = null)
    {
        if (roomId == Guid.Empty || agentId == Guid.Empty) throw new ContractException(ErrorCode.InvalidInput);
        lock (gate)
        {
            long rev = BumpRevisionLocked(roomId, agentId);
            foreach (var grant in grants.Values)
            {
                if (grant.Scope.RoomId == roomId && (agentId is null || grant.Scope.AgentId == agentId))
                    revoked.Add(grant.GrantId);
            }
            if (agentId.HasValue)
            {
                // Block any earlier room-wide grant from covering this revoked agent.
                agentRevokedBefore[(roomId, agentId.Value)] = rev;
            }
            return rev;
        }
    }

    public bool IsRevoked(Guid grantId)
    {
        lock (gate) return revoked.Contains(grantId);
    }

    public long HighWaterRevision()
    {
        lock (gate) return globalRevision;
    }

    public long CurrentRevision(Guid roomId, Guid? agentId = null)
    {
        if (roomId == Guid.Empty || agentId == Guid.Empty) throw new ContractException(ErrorCode.InvalidInput);
        lock (gate) return CurrentRevisionLocked(roomId, agentId);
    }

    public ActiveGrantSnapshot GetActiveSnapshot(GrantScope target, DateTimeOffset now)
    {
        if (target is null) throw new ContractException(ErrorCode.InvalidInput);
        target.Validate();
        lock (gate)
        {
            long rev = CurrentRevisionLocked(target.RoomId, target.AgentId);
            long revokedCutoff = target.AgentId.HasValue &&
                agentRevokedBefore.TryGetValue((target.RoomId, target.AgentId.Value), out var cutoff)
                ? cutoff : 0;

            ImmutableArray<PolicyGrant> active = [.. grants.Values
                .Where(g => !revoked.Contains(g.GrantId) &&
                            g.Revision > revokedCutoff &&
                            g.Scope.Covers(target) &&
                            g.IsLive(now))
                .OrderBy(g => g.GrantId)];
            return new ActiveGrantSnapshot(active, rev);
        }
    }

    public ImmutableArray<PolicyGrant> GetActiveGrants(GrantScope target, DateTimeOffset now) =>
        GetActiveSnapshot(target, now).Grants;

    long CurrentRevisionLocked(Guid roomId, Guid? agentId)
    {
        long roomRev = scopeRevisions.TryGetValue((roomId, null), out var r) ? r : 0;
        long agentRev = agentId.HasValue && scopeRevisions.TryGetValue((roomId, agentId), out var a) ? a : 0;
        return Math.Max(roomRev, agentRev);
    }

    long BumpRevisionLocked(Guid roomId, Guid? agentId)
    {
        if (globalRevision >= Wire.MaxExactInteger) throw new ContractException(ErrorCode.Conflict);
        globalRevision++;
        scopeRevisions[(roomId, agentId)] = globalRevision;
        if (agentId is null)
        {
            // A room-wide bump also invalidates every agent-specific revision in that room.
            foreach (var key in scopeRevisions.Keys.Where(k => k.RoomId == roomId).ToArray())
                scopeRevisions[key] = globalRevision;
        }
        return globalRevision;
    }
}
