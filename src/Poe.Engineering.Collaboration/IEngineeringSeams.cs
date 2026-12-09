using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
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
    Guid PlanId,
    string SpecSha256,
    string PlanDigest);

public sealed record ActiveQueueReservation(
    string QueueEntryId,
    Guid PlanId,
    string Owner,
    string Repo,
    string SpecRelativePath,
    string BranchName);

/// <summary>
/// Narrow C23->C27 seam to the protected overnight queue (QueueStore / Pipeline) without editing Pipeline.cs or QueueStore.cs directly.
/// Supports plan-bound idempotency-key lookup, plan-bound withdrawal, and active-entry enumeration for crash/restart recovery.
/// </summary>
public interface IOvernightQueueGateway
{
    Task<OvernightQueueReceipt> EnqueueSpecAsync(OvernightQueueRequest request, CancellationToken cancellation);
    Task<OvernightQueueReceipt?> LookupEnqueuedSpecAsync(Guid idempotencyKey, CancellationToken cancellation);
    Task<bool> WithdrawSpecAsync(string queueEntryId, Guid planId, string planDigest, string reason, CancellationToken cancellation);
    Task<ImmutableArray<ActiveQueueReservation>> ListActiveSpecsAsync(CancellationToken cancellation);
}

public sealed record WorktreeLeaseRequest(
    Guid IdempotencyKey,
    Guid PlanId,
    RepositoryTarget Target,
    string BranchName,
    ImmutableArray<string> AllowedPathPrefixes);

public sealed record WorktreeLease(
    Guid LeaseId,
    Guid PlanId,
    string IsolatedWorktreePath,
    string BranchName);

public sealed record ActiveWorktreeReservation(
    Guid LeaseId,
    Guid PlanId,
    RepositoryTarget Target,
    string BranchName,
    ImmutableArray<string> AllowedPathPrefixes);

/// <summary>
/// Narrow seam for isolated workspace/worktree provisioning per engineering plan.
/// Supports plan-bound idempotency-key lookup, plan-bound release, and active-lease enumeration for crash/restart recovery.
/// </summary>
public interface IWorktreeIsolationCoordinator
{
    Task<WorktreeLease> AcquireWorktreeAsync(WorktreeLeaseRequest request, CancellationToken cancellation);
    Task<WorktreeLease?> LookupWorktreeAsync(Guid idempotencyKey, CancellationToken cancellation);
    Task<bool> ReleaseWorktreeAsync(Guid leaseId, Guid planId, string reason, CancellationToken cancellation);
    Task<ImmutableArray<ActiveWorktreeReservation>> ListActiveWorktreesAsync(CancellationToken cancellation);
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
    bool IsDraft,
    Guid PlanId,
    string PlanDigest,
    string HeadSha);

public sealed record ActiveDraftPrReservation(
    int PullRequestNumber,
    Guid PlanId,
    RepositoryTarget Target,
    string BranchName);

/// <summary>
/// Narrow seam to protected draft PR publication authority. Strictly draft-only: auto-merge and deployment are never allowed.
/// Supports plan-bound idempotency-key lookup, plan-bound close, and active-PR enumeration for crash/restart recovery.
/// </summary>
public interface IDraftPrAuthority
{
    Task<DraftPrReceipt> PublishDraftPrAsync(DraftPrPublishRequest request, CancellationToken cancellation);
    Task<DraftPrReceipt?> LookupDraftPrAsync(Guid idempotencyKey, CancellationToken cancellation);
    Task<bool> CloseDraftPrAsync(RepositoryTarget target, int pullRequestNumber, Guid planId, string planDigest, string reason, CancellationToken cancellation);
    Task<ImmutableArray<ActiveDraftPrReservation>> ListOpenDraftPrsAsync(CancellationToken cancellation);
}

public sealed record OperationKeyBinding(Guid OperationKey, Guid PlanId);

public sealed record PersistedEngineeringPlan(
    Guid PlanId,
    Guid OwnerOperatorId,
    long Revision,
    RoomDecisionInput Decision,
    string SpecMarkdown,
    string SpecSha256,
    ImmutableArray<string> ArtifactDigests,
    ImmutableArray<EngineeringTaskSpec> Tasks,
    string PlanDigest,
    EngineeringPlanState State,
    PlanApprovalRecord? Approval,
    Guid? WorktreeLeaseId,
    Guid? WorktreeOperationKey,
    string? QueueEntryId,
    Guid? QueueOperationKey,
    DateTimeOffset? QueuedUtc,
    ImmutableArray<TestEvidenceRecord> TestEvidence,
    ReviewHandoffRecord? Review,
    int? DraftPrNumber,
    Guid? PrOperationKey,
    string? DraftPrUrl,
    bool QueueingInFlight,
    bool PublishingInFlight,
    bool RollbackInFlight,
    bool RollbackUnverified,
    string StatusNote,
    DateTimeOffset CreatedUtc,
    DateTimeOffset UpdatedUtc);

public sealed record EngineeringWorkflowPersistedState(
    ImmutableArray<PersistedEngineeringPlan> Plans,
    ImmutableArray<Guid> UsedApprovalIds,
    ImmutableArray<OperationKeyBinding> UsedQueueKeys,
    ImmutableArray<OperationKeyBinding> UsedPublishKeys);

/// <summary>
/// Durable recovery boundary for C23 coordinator state (reservations, operation keys, used approvals, and rollback state).
/// </summary>
public interface IEngineeringWorkflowStateStore
{
    EngineeringWorkflowPersistedState? Load();
    void Save(EngineeringWorkflowPersistedState state);
}

/// <summary>
/// Thread-safe shared in-memory durable state store fixture for restart/recovery testing.
/// </summary>
public sealed class InMemoryEngineeringWorkflowStateStore : IEngineeringWorkflowStateStore
{
    readonly Lock gate = new();
    EngineeringWorkflowPersistedState? state;

    public EngineeringWorkflowPersistedState? Load()
    {
        lock (gate) return state;
    }

    public void Save(EngineeringWorkflowPersistedState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        lock (gate) this.state = state;
    }
}

/// <summary>
/// Crash-safe atomic JSON file state store for durable coordinator recovery across process restarts.
/// Refuses symlinked state files or parent directories and writes via flushed temp file + atomic rename.
/// </summary>
public sealed class FileEngineeringWorkflowStateStore : IEngineeringWorkflowStateStore
{
    static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() }
    };

    readonly Lock gate = new();
    readonly string filePath;

    public FileEngineeringWorkflowStateStore(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !Path.IsPathFullyQualified(filePath))
            throw new ContractException(ErrorCode.InvalidInput);
        this.filePath = Path.GetFullPath(filePath);
    }

    public EngineeringWorkflowPersistedState? Load()
    {
        lock (gate)
        {
            ValidateNoSymlinkPath();
            if (!File.Exists(filePath))
                return null;
            byte[] json = File.ReadAllBytes(filePath);
            return JsonSerializer.Deserialize<EngineeringWorkflowPersistedState>(json, JsonOptions)
                ?? throw new ContractException(ErrorCode.InvalidState);
        }
    }

    public void Save(EngineeringWorkflowPersistedState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        lock (gate)
        {
            string? dir = Path.GetDirectoryName(filePath);
            if (string.IsNullOrWhiteSpace(dir))
                throw new ContractException(ErrorCode.InvalidInput);
            Directory.CreateDirectory(dir);
            ValidateNoSymlinkPath();

            byte[] payload = JsonSerializer.SerializeToUtf8Bytes(state, JsonOptions);
            string tmpPath = $"{filePath}.{Guid.NewGuid():N}.tmp";
            try
            {
                using (var fs = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    fs.Write(payload, 0, payload.Length);
                    fs.Flush(flushToDisk: true);
                }
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(tmpPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                File.Move(tmpPath, filePath, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            }
        }
    }

    void ValidateNoSymlinkPath()
    {
        string? dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
        {
            var di = new DirectoryInfo(dir);
            if (di.LinkTarget is not null)
                throw new ContractException(ErrorCode.Denied);
        }
        if (File.Exists(filePath))
        {
            var fi = new FileInfo(filePath);
            if (fi.LinkTarget is not null)
                throw new ContractException(ErrorCode.Denied);
        }
    }
}

/// <summary>
/// Deterministic offline fixture for IOvernightQueueGateway.
/// </summary>
public sealed class InMemoryOvernightQueueGateway : IOvernightQueueGateway
{
    readonly Lock gate = new();
    readonly Dictionary<Guid, (OvernightQueueRequest Request, OvernightQueueReceipt Receipt)> byKey = [];
    readonly Dictionary<string, (OvernightQueueRequest Request, OvernightQueueReceipt Receipt, bool Active)> entries = [];

    public Func<OvernightQueueRequest, CancellationToken, Task<OvernightQueueReceipt>>? OnEnqueue { get; set; }
    public Func<Guid, CancellationToken, Task<OvernightQueueReceipt?>>? OnLookup { get; set; }
    public Func<string, Guid, string, string, CancellationToken, Task<bool>>? OnWithdraw { get; set; }
    public int ActiveCount { get { lock (gate) return entries.Values.Count(e => e.Active); } }

    public Task<OvernightQueueReceipt> EnqueueSpecAsync(OvernightQueueRequest request, CancellationToken cancellation)
    {
        if (OnEnqueue is not null) return OnEnqueue(request, cancellation);
        cancellation.ThrowIfCancellationRequested();
        if (request.IdempotencyKey == Guid.Empty || request.PlanId == Guid.Empty || request.WorktreeLeaseId == Guid.Empty)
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

            var receipt = new OvernightQueueReceipt(id, request.PlanId, request.SpecSha256, request.PlanDigest);
            byKey[request.IdempotencyKey] = (request, receipt);
            entries[id] = (request, receipt, true);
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

    public Task<bool> WithdrawSpecAsync(string queueEntryId, Guid planId, string planDigest, string reason, CancellationToken cancellation)
    {
        if (OnWithdraw is not null) return OnWithdraw(queueEntryId, planId, planDigest, reason, cancellation);
        lock (gate)
        {
            if (!entries.TryGetValue(queueEntryId, out var existing) || !existing.Active)
                return Task.FromResult(false);
            if (existing.Receipt.PlanId != planId ||
                !string.Equals(existing.Receipt.PlanDigest, planDigest, StringComparison.Ordinal))
                return Task.FromResult(false);
            entries[queueEntryId] = (existing.Request, existing.Receipt, false);
            return Task.FromResult(true);
        }
    }

    public Task<ImmutableArray<ActiveQueueReservation>> ListActiveSpecsAsync(CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        lock (gate)
        {
            return Task.FromResult(entries.Values
                .Where(e => e.Active)
                .Select(e => new ActiveQueueReservation(
                    e.Receipt.QueueEntryId,
                    e.Request.PlanId,
                    e.Request.Owner,
                    e.Request.Repo,
                    e.Request.SpecRelativePath,
                    e.Request.BranchName))
                .ToImmutableArray());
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
    public Func<Guid, Guid, string, CancellationToken, Task<bool>>? OnRelease { get; set; }
    public int ActiveLeaseCount { get { lock (gate) return leases.Values.Count(l => l.Active); } }

    public Task<WorktreeLease> AcquireWorktreeAsync(WorktreeLeaseRequest request, CancellationToken cancellation)
    {
        if (OnAcquire is not null) return OnAcquire(request, cancellation);
        cancellation.ThrowIfCancellationRequested();
        if (request.IdempotencyKey == Guid.Empty || request.PlanId == Guid.Empty)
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
            var lease = new WorktreeLease(id, request.PlanId, Path.Combine(Path.GetTempPath(), "poe-wt", id.ToString("N")), request.BranchName);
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

    public Task<bool> ReleaseWorktreeAsync(Guid leaseId, Guid planId, string reason, CancellationToken cancellation)
    {
        if (OnRelease is not null) return OnRelease(leaseId, planId, reason, cancellation);
        lock (gate)
        {
            if (!leases.TryGetValue(leaseId, out var existing) || !existing.Active)
                return Task.FromResult(false);
            if (existing.Lease.PlanId != planId)
                return Task.FromResult(false);
            leases[leaseId] = (existing.Req, existing.Lease, false);
            return Task.FromResult(true);
        }
    }

    public Task<ImmutableArray<ActiveWorktreeReservation>> ListActiveWorktreesAsync(CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        lock (gate)
        {
            return Task.FromResult(leases.Values
                .Where(l => l.Active)
                .Select(l => new ActiveWorktreeReservation(
                    l.Lease.LeaseId,
                    l.Lease.PlanId,
                    l.Req.Target,
                    l.Lease.BranchName,
                    l.Req.AllowedPathPrefixes))
                .ToImmutableArray());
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
    readonly Dictionary<int, (RepositoryTarget Target, Guid PlanId, string PlanDigest, string BranchName, bool Open)> pulls = [];
    int nextNumber = 1000;

    public Func<DraftPrPublishRequest, CancellationToken, Task<DraftPrReceipt>>? OnPublish { get; set; }
    public Func<Guid, CancellationToken, Task<DraftPrReceipt?>>? OnLookup { get; set; }
    public Func<RepositoryTarget, int, Guid, string, string, CancellationToken, Task<bool>>? OnClose { get; set; }
    public int OpenPullCount { get { lock (gate) return pulls.Values.Count(p => p.Open); } }

    public Task<DraftPrReceipt> PublishDraftPrAsync(DraftPrPublishRequest request, CancellationToken cancellation)
    {
        if (!request.IsDraft || request.AutoMerge || request.Deploy)
            throw new ContractException(ErrorCode.Denied);
        if (OnPublish is not null) return OnPublish(request, cancellation);
        cancellation.ThrowIfCancellationRequested();
        if (request.IdempotencyKey == Guid.Empty || request.PlanId == Guid.Empty)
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
            var receipt = new DraftPrReceipt(
                num,
                $"https://github.com/{request.Target.FullName}/pull/{num}",
                IsDraft: true,
                PlanId: request.PlanId,
                PlanDigest: request.PlanDigest,
                HeadSha: request.HeadSha);
            byKey[request.IdempotencyKey] = (request, receipt);
            pulls[num] = (request.Target, request.PlanId, request.PlanDigest, request.BranchName, true);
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

    public Task<bool> CloseDraftPrAsync(RepositoryTarget target, int pullRequestNumber, Guid planId, string planDigest, string reason, CancellationToken cancellation)
    {
        if (OnClose is not null) return OnClose(target, pullRequestNumber, planId, planDigest, reason, cancellation);
        lock (gate)
        {
            if (!pulls.TryGetValue(pullRequestNumber, out var existing) ||
                existing.Target.FullName != target.FullName ||
                existing.PlanId != planId ||
                !string.Equals(existing.PlanDigest, planDigest, StringComparison.Ordinal) ||
                !existing.Open)
                return Task.FromResult(false);
            pulls[pullRequestNumber] = (existing.Target, existing.PlanId, existing.PlanDigest, existing.BranchName, false);
            return Task.FromResult(true);
        }
    }

    public Task<ImmutableArray<ActiveDraftPrReservation>> ListOpenDraftPrsAsync(CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        lock (gate)
        {
            return Task.FromResult(pulls
                .Where(kvp => kvp.Value.Open)
                .Select(kvp => new ActiveDraftPrReservation(
                    kvp.Key,
                    kvp.Value.PlanId,
                    kvp.Value.Target,
                    kvp.Value.BranchName))
                .ToImmutableArray());
        }
    }
}
