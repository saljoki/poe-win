using System.Collections.Immutable;
using Poe.Contracts;

namespace Poe.Engineering.Collaboration;

public sealed record OvernightQueueRequest(
    Guid IdempotencyKey,
    Guid PlanId,
    Guid WorktreeLeaseId,
    string Owner,
    string Repo,
    string SpecRelativePath,
    string SpecSha256,
    string PlanDigest,
    string BranchName,
    string SpecMarkdown);

public sealed record OvernightQueueReceipt(
    string QueueEntryId,
    string SpecSha256,
    string PlanDigest);

/// <summary>
/// Narrow C23->C27 seam to the protected overnight queue (QueueStore / Pipeline) without editing Pipeline.cs or QueueStore.cs directly.
/// Supports idempotency-key lookup so lost acknowledgements can be reconciled before releasing reservations.
/// </summary>
public interface IOvernightQueueGateway
{
    Task<OvernightQueueReceipt> EnqueueSpecAsync(OvernightQueueRequest request, CancellationToken cancellation);
    Task<OvernightQueueReceipt?> LookupEnqueuedSpecAsync(Guid idempotencyKey, CancellationToken cancellation);
    Task<bool> WithdrawSpecAsync(string queueEntryId, string reason, CancellationToken cancellation);
}

public sealed record WorktreeLeaseRequest(
    Guid IdempotencyKey,
    Guid PlanId,
    RepositoryTarget Target,
    string BranchName,
    ImmutableArray<string> AllowedPathPrefixes);

public sealed record WorktreeLease(
    Guid LeaseId,
    string IsolatedWorktreePath,
    string BranchName);

/// <summary>
/// Narrow seam for isolated workspace/worktree provisioning per engineering plan.
/// Supports idempotency-key lookup so lost acknowledgements can be reconciled before releasing reservations.
/// </summary>
public interface IWorktreeIsolationCoordinator
{
    Task<WorktreeLease> AcquireWorktreeAsync(WorktreeLeaseRequest request, CancellationToken cancellation);
    Task<WorktreeLease?> LookupWorktreeAsync(Guid idempotencyKey, CancellationToken cancellation);
    Task<bool> ReleaseWorktreeAsync(Guid leaseId, string reason, CancellationToken cancellation);
}

public sealed record DraftPrPublishRequest(
    Guid IdempotencyKey,
    Guid PlanId,
    RepositoryTarget Target,
    string BranchName,
    string HeadSha,
    string Title,
    string PlanDigest,
    string SpecSha256,
    Guid IndependentReviewerId,
    bool IsDraft,
    bool AutoMerge,
    bool Deploy);

public sealed record DraftPrReceipt(
    int PullRequestNumber,
    string Url,
    bool IsDraft);

/// <summary>
/// Narrow seam to protected draft PR publication authority. Strictly draft-only: auto-merge and deployment are never allowed.
/// Supports idempotency-key lookup so lost acknowledgements can be reconciled before releasing reservations.
/// </summary>
public interface IDraftPrAuthority
{
    Task<DraftPrReceipt> PublishDraftPrAsync(DraftPrPublishRequest request, CancellationToken cancellation);
    Task<DraftPrReceipt?> LookupDraftPrAsync(Guid idempotencyKey, CancellationToken cancellation);
    Task<bool> CloseDraftPrAsync(RepositoryTarget target, int pullRequestNumber, string reason, CancellationToken cancellation);
}

/// <summary>
/// Deterministic offline fixture for IOvernightQueueGateway.
/// </summary>
public sealed class InMemoryOvernightQueueGateway : IOvernightQueueGateway
{
    readonly Lock gate = new();
    readonly Dictionary<Guid, (OvernightQueueRequest Request, OvernightQueueReceipt Receipt)> byKey = [];
    readonly Dictionary<string, (OvernightQueueRequest Request, bool Active)> entries = [];

    public Func<OvernightQueueRequest, CancellationToken, Task<OvernightQueueReceipt>>? OnEnqueue { get; set; }
    public Func<Guid, CancellationToken, Task<OvernightQueueReceipt?>>? OnLookup { get; set; }
    public Func<string, string, CancellationToken, Task<bool>>? OnWithdraw { get; set; }
    public int ActiveCount { get { lock (gate) return entries.Values.Count(e => e.Active); } }

    public Task<OvernightQueueReceipt> EnqueueSpecAsync(OvernightQueueRequest request, CancellationToken cancellation)
    {
        if (OnEnqueue is not null) return OnEnqueue(request, cancellation);
        cancellation.ThrowIfCancellationRequested();
        if (request.IdempotencyKey == Guid.Empty || request.WorktreeLeaseId == Guid.Empty)
            throw new ContractException(ErrorCode.InvalidInput);
        lock (gate)
        {
            if (byKey.TryGetValue(request.IdempotencyKey, out var existing))
            {
                if (existing.Request != request ||
                    !entries.TryGetValue(existing.Receipt.QueueEntryId, out var current) || !current.Active)
                    throw new ContractException(ErrorCode.Conflict);
                return Task.FromResult(existing.Receipt);
            }

            string id = $"{request.Owner.ToLowerInvariant()}/{request.Repo.ToLowerInvariant()}:{request.SpecRelativePath.ToLowerInvariant()}";
            if (entries.TryGetValue(id, out var prior) && prior.Active)
                throw new ContractException(ErrorCode.Conflict);

            var receipt = new OvernightQueueReceipt(id, request.SpecSha256, request.PlanDigest);
            byKey[request.IdempotencyKey] = (request, receipt);
            entries[id] = (request, true);
            return Task.FromResult(receipt);
        }
    }

    public Task<OvernightQueueReceipt?> LookupEnqueuedSpecAsync(Guid idempotencyKey, CancellationToken cancellation)
    {
        if (OnLookup is not null) return OnLookup(idempotencyKey, cancellation);
        cancellation.ThrowIfCancellationRequested();
        lock (gate)
        {
            if (byKey.TryGetValue(idempotencyKey, out var existing) &&
                entries.TryGetValue(existing.Receipt.QueueEntryId, out var current) && current.Active)
                return Task.FromResult<OvernightQueueReceipt?>(existing.Receipt);
            return Task.FromResult<OvernightQueueReceipt?>(null);
        }
    }

    public Task<bool> WithdrawSpecAsync(string queueEntryId, string reason, CancellationToken cancellation)
    {
        if (OnWithdraw is not null) return OnWithdraw(queueEntryId, reason, cancellation);
        lock (gate)
        {
            if (!entries.TryGetValue(queueEntryId, out var existing) || !existing.Active)
                return Task.FromResult(false);
            entries[queueEntryId] = (existing.Request, false);
            return Task.FromResult(true);
        }
    }
}

/// <summary>
/// Deterministic offline fixture for IWorktreeIsolationCoordinator.
/// </summary>
public sealed class InMemoryWorktreeCoordinator : IWorktreeIsolationCoordinator
{
    readonly Lock gate = new();
    readonly Dictionary<Guid, (WorktreeLeaseRequest Req, WorktreeLease Lease)> byKey = [];
    readonly Dictionary<Guid, (WorktreeLeaseRequest Req, WorktreeLease Lease, bool Active)> leases = [];

    public Func<WorktreeLeaseRequest, CancellationToken, Task<WorktreeLease>>? OnAcquire { get; set; }
    public Func<Guid, CancellationToken, Task<WorktreeLease?>>? OnLookup { get; set; }
    public Func<Guid, string, CancellationToken, Task<bool>>? OnRelease { get; set; }
    public int ActiveLeaseCount { get { lock (gate) return leases.Values.Count(l => l.Active); } }

    public Task<WorktreeLease> AcquireWorktreeAsync(WorktreeLeaseRequest request, CancellationToken cancellation)
    {
        if (OnAcquire is not null) return OnAcquire(request, cancellation);
        cancellation.ThrowIfCancellationRequested();
        if (request.IdempotencyKey == Guid.Empty)
            throw new ContractException(ErrorCode.InvalidInput);
        lock (gate)
        {
            if (byKey.TryGetValue(request.IdempotencyKey, out var existing))
            {
                if (existing.Req != request ||
                    !leases.TryGetValue(existing.Lease.LeaseId, out var cur) || !cur.Active)
                    throw new ContractException(ErrorCode.Conflict);
                return Task.FromResult(existing.Lease);
            }

            foreach (var (existingReq, _, active) in leases.Values)
            {
                if (!active) continue;
                if (existingReq.Target.FullName == request.Target.FullName &&
                    EngineeringValidation.BranchesConflict(existingReq.BranchName, request.BranchName))
                    throw new ContractException(ErrorCode.Conflict);
            }

            Guid id = Guid.NewGuid();
            var lease = new WorktreeLease(id, Path.Combine(Path.GetTempPath(), "poe-wt", id.ToString("N")), request.BranchName);
            byKey[request.IdempotencyKey] = (request, lease);
            leases[id] = (request, lease, true);
            return Task.FromResult(lease);
        }
    }

    public Task<WorktreeLease?> LookupWorktreeAsync(Guid idempotencyKey, CancellationToken cancellation)
    {
        if (OnLookup is not null) return OnLookup(idempotencyKey, cancellation);
        cancellation.ThrowIfCancellationRequested();
        lock (gate)
        {
            if (byKey.TryGetValue(idempotencyKey, out var existing) &&
                leases.TryGetValue(existing.Lease.LeaseId, out var cur) && cur.Active)
                return Task.FromResult<WorktreeLease?>(existing.Lease);
            return Task.FromResult<WorktreeLease?>(null);
        }
    }

    public Task<bool> ReleaseWorktreeAsync(Guid leaseId, string reason, CancellationToken cancellation)
    {
        if (OnRelease is not null) return OnRelease(leaseId, reason, cancellation);
        lock (gate)
        {
            if (!leases.TryGetValue(leaseId, out var existing) || !existing.Active)
                return Task.FromResult(false);
            leases[leaseId] = (existing.Req, existing.Lease, false);
            return Task.FromResult(true);
        }
    }
}

/// <summary>
/// Deterministic offline fixture for IDraftPrAuthority.
/// </summary>
public sealed class InMemoryDraftPrAuthority : IDraftPrAuthority
{
    readonly Lock gate = new();
    readonly Dictionary<Guid, (DraftPrPublishRequest Request, DraftPrReceipt Receipt)> byKey = [];
    readonly Dictionary<int, (RepositoryTarget Target, bool Open)> pulls = [];
    int nextNumber = 1000;

    public Func<DraftPrPublishRequest, CancellationToken, Task<DraftPrReceipt>>? OnPublish { get; set; }
    public Func<Guid, CancellationToken, Task<DraftPrReceipt?>>? OnLookup { get; set; }
    public Func<RepositoryTarget, int, string, CancellationToken, Task<bool>>? OnClose { get; set; }
    public int OpenPullCount { get { lock (gate) return pulls.Values.Count(p => p.Open); } }

    public Task<DraftPrReceipt> PublishDraftPrAsync(DraftPrPublishRequest request, CancellationToken cancellation)
    {
        if (!request.IsDraft || request.AutoMerge || request.Deploy)
            throw new ContractException(ErrorCode.Denied);
        if (OnPublish is not null) return OnPublish(request, cancellation);
        cancellation.ThrowIfCancellationRequested();
        if (request.IdempotencyKey == Guid.Empty)
            throw new ContractException(ErrorCode.InvalidInput);
        lock (gate)
        {
            if (byKey.TryGetValue(request.IdempotencyKey, out var existing))
            {
                if (existing.Request != request ||
                    !pulls.TryGetValue(existing.Receipt.PullRequestNumber, out var cur) || !cur.Open)
                    throw new ContractException(ErrorCode.Conflict);
                return Task.FromResult(existing.Receipt);
            }
            int num = ++nextNumber;
            var receipt = new DraftPrReceipt(num, $"https://github.com/{request.Target.FullName}/pull/{num}", IsDraft: true);
            byKey[request.IdempotencyKey] = (request, receipt);
            pulls[num] = (request.Target, true);
            return Task.FromResult(receipt);
        }
    }

    public Task<DraftPrReceipt?> LookupDraftPrAsync(Guid idempotencyKey, CancellationToken cancellation)
    {
        if (OnLookup is not null) return OnLookup(idempotencyKey, cancellation);
        cancellation.ThrowIfCancellationRequested();
        lock (gate)
        {
            if (byKey.TryGetValue(idempotencyKey, out var existing) &&
                pulls.TryGetValue(existing.Receipt.PullRequestNumber, out var cur) && cur.Open)
                return Task.FromResult<DraftPrReceipt?>(existing.Receipt);
            return Task.FromResult<DraftPrReceipt?>(null);
        }
    }

    public Task<bool> CloseDraftPrAsync(RepositoryTarget target, int pullRequestNumber, string reason, CancellationToken cancellation)
    {
        if (OnClose is not null) return OnClose(target, pullRequestNumber, reason, cancellation);
        lock (gate)
        {
            if (!pulls.TryGetValue(pullRequestNumber, out var existing) ||
                existing.Target.FullName != target.FullName || !existing.Open)
                return Task.FromResult(false);
            pulls[pullRequestNumber] = (existing.Target, false);
            return Task.FromResult(true);
        }
    }
}
