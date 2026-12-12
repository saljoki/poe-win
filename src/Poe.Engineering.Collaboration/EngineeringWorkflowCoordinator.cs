using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using Poe.Contracts;

namespace Poe.Engineering.Collaboration;

/// <summary>
/// C23 collaborative engineering workflow coordinator.
/// Translates approved Room decisions into bounded, digest-pinned engineering specs and disjoint tasks,
/// enforces exact operator plan/spec/artifact digest approval, isolates branch/spec/path-prefix conflicts,
/// delegates overnight queueing, worktree isolation, and draft-only PR publication through narrow seams
/// with transactional versioned durable state recovery, plan-bound operation-identity reconciliation for lost
/// create/cleanup acks, independently authenticated review provenance bound to exact plan/head evidence,
/// and full verified rollback without touching Pipeline.cs or QueueStore.cs.
/// </summary>
public sealed class EngineeringWorkflowCoordinator
{
    public const int MaxTestEvidenceRecords =
        EngineeringFeatureOptions.MaxTasksPerPlanCeiling * EngineeringTaskSpec.MaxVerificationCommands;

    static readonly ConcurrentDictionary<(Guid OwnerId, Guid PlanId), byte> LiveInFlightOwners = [];

    readonly Lock gate = new();
    readonly Guid instanceId = Guid.NewGuid();
    readonly EngineeringFeatureOptions options;
    readonly IOvernightQueueGateway queueGateway;
    readonly IWorktreeIsolationCoordinator worktreeCoordinator;
    readonly IDraftPrAuthority draftPrAuthority;
    readonly IEngineeringWorkflowStateStore? stateStore;
    readonly TimeProvider clock;
    readonly Dictionary<Guid, FileStream> planLeases = [];
    readonly HashSet<Guid> activeLocalInFlightPlans = [];
    CoordinatorState localState = new();

    public bool IsEnabled => options.Enabled;

    public EngineeringWorkflowCoordinator(
        IOvernightQueueGateway queueGateway,
        IWorktreeIsolationCoordinator worktreeCoordinator,
        IDraftPrAuthority draftPrAuthority,
        EngineeringFeatureOptions? options = null,
        TimeProvider? clock = null,
        IEngineeringWorkflowStateStore? stateStore = null)
    {
        this.queueGateway = queueGateway ?? throw new ArgumentNullException(nameof(queueGateway));
        this.worktreeCoordinator = worktreeCoordinator ?? throw new ArgumentNullException(nameof(worktreeCoordinator));
        this.draftPrAuthority = draftPrAuthority ?? throw new ArgumentNullException(nameof(draftPrAuthority));
        this.options = options ?? EngineeringFeatureOptions.Default;
        this.options.Validate();
        this.clock = clock ?? TimeProvider.System;
        this.stateStore = stateStore;

        if (this.stateStore is not null)
        {
            var initial = this.stateStore.Load();
            if (this.options.Enabled && initial is not null && HasAnyCrashedInFlightPlan(initial))
            {
                initial = this.stateStore.Update(current =>
                {
                    var recovered = DeserializeState(current, recoverInFlightAsCrashed: true);
                    return SerializeState(recovered, nextVersion: (current?.Version ?? 0) + 1);
                });
            }
            localState = DeserializeState(initial, recoverInFlightAsCrashed: false);
        }
    }

    public EngineeringPlanSnapshot TranslateRoomDecisionToPlan(
        Caller caller,
        RoomDecisionInput decision,
        IReadOnlyList<EngineeringTaskSpec> tasks)
    {
        RequireEnabled();
        EngineeringValidation.ValidateOperator(caller);
        if (decision is null || tasks is null)
            throw new ContractException(ErrorCode.InvalidInput);

        decision.Validate();
        var normalizedDecision = NormalizeDecision(decision);
        var validatedTasks = ValidateAndCheckTasks(normalizedDecision.BranchScope, tasks);
        var artifactDigests = normalizedDecision.ArtifactRefs
            .Select(a => a.Sha256)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToImmutableArray();

        string specMarkdown = RenderBoundedSpecMarkdown(normalizedDecision, validatedTasks, artifactDigests);
        string specSha = EngineeringValidation.ComputeSha256Hex(specMarkdown);
        string planDigest = EngineeringValidation.ComputePlanDigest(
            normalizedDecision.ProjectId, normalizedDecision.RoomId, normalizedDecision.RoomVersion,
            normalizedDecision.TurnId, normalizedDecision.DecisionMessageId, normalizedDecision.Classification,
            normalizedDecision.Target, normalizedDecision.BranchScope, normalizedDecision.SpecRelativePath,
            specSha, artifactDigests, validatedTasks,
            normalizedDecision.BuilderActorId, normalizedDecision.IndependentReviewerId);

        DateTimeOffset now = UtcNow();
        Guid planId = Guid.NewGuid();

        return ExecuteStateTransaction(state =>
        {
            RequireEnabled();
            var plan = new ManagedPlan(
                planId,
                caller.ActorId,
                normalizedDecision,
                specMarkdown,
                specSha,
                artifactDigests,
                validatedTasks,
                planDigest,
                now);
            state.Plans.Add(planId, plan);
            return ToSnapshot(plan);
        });
    }

    public EngineeringPlanSnapshot RevisePlan(
        Caller caller,
        Guid planId,
        long expectedRevision,
        RoomDecisionInput updatedDecision,
        IReadOnlyList<EngineeringTaskSpec> updatedTasks)
    {
        RequireEnabled();
        EngineeringValidation.ValidateOperator(caller);
        if (planId == Guid.Empty || expectedRevision < 1 || updatedDecision is null || updatedTasks is null)
            throw new ContractException(ErrorCode.InvalidInput);

        updatedDecision.Validate();
        var normalizedDecision = NormalizeDecision(updatedDecision);
        var validatedTasks = ValidateAndCheckTasks(normalizedDecision.BranchScope, updatedTasks);
        var artifactDigests = normalizedDecision.ArtifactRefs
            .Select(a => a.Sha256)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToImmutableArray();

        string specMarkdown = RenderBoundedSpecMarkdown(normalizedDecision, validatedTasks, artifactDigests);
        string specSha = EngineeringValidation.ComputeSha256Hex(specMarkdown);
        string planDigest = EngineeringValidation.ComputePlanDigest(
            normalizedDecision.ProjectId, normalizedDecision.RoomId, normalizedDecision.RoomVersion,
            normalizedDecision.TurnId, normalizedDecision.DecisionMessageId, normalizedDecision.Classification,
            normalizedDecision.Target, normalizedDecision.BranchScope, normalizedDecision.SpecRelativePath,
            specSha, artifactDigests, validatedTasks,
            normalizedDecision.BuilderActorId, normalizedDecision.IndependentReviewerId);

        return ExecuteStateTransaction(state =>
        {
            RequireEnabled();
            var plan = RequireOwnedPlan(state, caller, planId);
            if (IsInFlight(plan) || plan.RollbackUnverified || HasExternalResources(plan))
                throw new ContractException(ErrorCode.InvalidState);
            if (plan.Revision != expectedRevision)
                throw new ContractException(ErrorCode.StaleRevision);
            if (plan.State is not (EngineeringPlanState.Draft or EngineeringPlanState.Approved))
                throw new ContractException(ErrorCode.InvalidState);

            plan.Decision = normalizedDecision;
            plan.SpecMarkdown = specMarkdown;
            plan.SpecSha256 = specSha;
            plan.ArtifactDigests = artifactDigests;
            plan.Tasks = validatedTasks;
            plan.PlanDigest = planDigest;
            plan.Approval = null;
            plan.TestEvidence = ImmutableArray<TestEvidenceRecord>.Empty;
            plan.Review = null;
            plan.State = EngineeringPlanState.Draft;
            plan.Revision++;
            plan.UpdatedUtc = UtcNow();
            plan.StatusNote = "revised.requires_fresh_approval";
            return ToSnapshot(plan);
        });
    }

    public EngineeringPlanSnapshot ApprovePlan(Caller caller, PlanApprovalRecord approval)
    {
        RequireEnabled();
        EngineeringValidation.ValidateOperator(caller);
        if (approval is null) throw new ContractException(ErrorCode.InvalidInput);
        approval.Validate();

        DateTimeOffset now = UtcNow();
        if (approval.ApproverActorId != caller.ActorId ||
            approval.ApprovedUtc > now ||
            approval.ExpiresUtc <= now)
            throw new ContractException(ErrorCode.Denied);

        return ExecuteStateTransaction(state =>
        {
            RequireEnabled();
            var plan = RequireOwnedPlan(state, caller, approval.PlanId);
            if (!IsIndependentOwner(plan, caller.ActorId))
                throw new ContractException(ErrorCode.Denied);
            if (IsInFlight(plan) || plan.RollbackUnverified || HasExternalResources(plan))
                throw new ContractException(ErrorCode.InvalidState);
            if (plan.State != EngineeringPlanState.Draft)
                throw new ContractException(ErrorCode.InvalidState);
            if (plan.Revision != approval.PlanRevision)
                throw new ContractException(ErrorCode.StaleRevision);
            if (state.UsedApprovalIds.Contains(approval.ApprovalId))
                throw new ContractException(ErrorCode.Conflict);

            if (!FixedTimeEquals(approval.ExactPlanDigest, plan.PlanDigest) ||
                !FixedTimeEquals(approval.ExactSpecSha256, plan.SpecSha256) ||
                !approval.ExactArtifactDigests.Order(StringComparer.Ordinal).SequenceEqual(plan.ArtifactDigests, StringComparer.Ordinal))
                throw new ContractException(ErrorCode.Denied);

            state.UsedApprovalIds.Add(approval.ApprovalId);
            plan.Approval = approval;
            plan.State = EngineeringPlanState.Approved;
            plan.Revision++;
            plan.UpdatedUtc = now;
            plan.StatusNote = "approved";
            return ToSnapshot(plan);
        });
    }

    public EngineeringPlanSnapshot RejectPlan(Caller caller, Guid planId, long expectedRevision, string reason)
    {
        RequireEnabled();
        EngineeringValidation.ValidateOperator(caller);
        if (planId == Guid.Empty || expectedRevision < 1)
            throw new ContractException(ErrorCode.InvalidInput);
        EngineeringValidation.ValidateSafeText(reason, 512);

        return ExecuteStateTransaction(state =>
        {
            RequireEnabled();
            var plan = RequireOwnedPlan(state, caller, planId);
            if (IsInFlight(plan) || plan.RollbackUnverified || HasExternalResources(plan))
                throw new ContractException(ErrorCode.InvalidState);
            if (plan.Revision != expectedRevision)
                throw new ContractException(ErrorCode.StaleRevision);
            if (plan.State is not (EngineeringPlanState.Draft or EngineeringPlanState.Approved))
                throw new ContractException(ErrorCode.InvalidState);

            plan.Approval = null;
            plan.State = EngineeringPlanState.Rejected;
            plan.Revision++;
            plan.UpdatedUtc = UtcNow();
            plan.StatusNote = $"rejected: {reason.Trim()}";
            return ToSnapshot(plan);
        });
    }

    public async Task<EngineeringPlanSnapshot> QueueApprovedPlanAsync(
        Caller caller,
        Guid planId,
        long expectedRevision,
        Guid idempotencyKey,
        CancellationToken cancellation = default)
    {
        RequireEnabled();
        EngineeringValidation.ValidateOperator(caller);
        if (planId == Guid.Empty || expectedRevision < 1 || idempotencyKey == Guid.Empty)
            throw new ContractException(ErrorCode.InvalidInput);

        Guid worktreeOpKey = Guid.NewGuid();

        // Atomic versioned read-admit-save BEFORE touching any external authority.
        // If persistence fails (e.g., transient read-only journal), neither localState nor the durable journal is altered.
        var (planSnapshot, wtReq, knownActivePlanIds) = ExecuteStateTransaction(
            state =>
            {
                RequireEnabled();
                cancellation.ThrowIfCancellationRequested();
                var plan = RequireOwnedPlan(state, caller, planId);
                if (IsInFlight(plan) || plan.RollbackUnverified || HasExternalResources(plan))
                    throw new ContractException(ErrorCode.InvalidState);
                if (plan.Revision != expectedRevision)
                    throw new ContractException(ErrorCode.StaleRevision);
                if (plan.State != EngineeringPlanState.Approved || plan.Approval is null)
                    throw new ContractException(ErrorCode.InvalidState);
                if (!IsApprovalLiveAndMatching(plan, UtcNow()))
                    throw new ContractException(ErrorCode.Denied);

                // Reject duplicate caller-supplied queue operation key belonging to another plan BEFORE touching any authority.
                if (state.UsedQueueKeys.TryGetValue(idempotencyKey, out var priorOwnerPlanId) && priorOwnerPlanId != plan.PlanId)
                    throw new ContractException(ErrorCode.Conflict);

                var activeIds = state.Plans.Values
                    .Where(HoldsIsolationReservation)
                    .Select(p => p.PlanId)
                    .ToHashSet();

                if (activeIds.Count >= options.MaxConcurrentPlans)
                    throw new ContractException(ErrorCode.HostBusy);

                foreach (var other in state.Plans.Values)
                {
                    if (other.PlanId == plan.PlanId || !HoldsIsolationReservation(other))
                        continue;
                    if (!string.Equals(other.Decision.Target.FullName, plan.Decision.Target.FullName, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (EngineeringValidation.BranchesConflict(other.Decision.BranchScope.BranchName, plan.Decision.BranchScope.BranchName))
                        throw new ContractException(ErrorCode.Conflict);
                    if (HasReservedPathConflict(other, plan))
                        throw new ContractException(ErrorCode.Conflict);
                }

                plan.QueueingInFlight = true;
                plan.InFlightOwnerId = instanceId;
                plan.Revision++;
                plan.UpdatedUtc = UtcNow();

                var req = new WorktreeLeaseRequest(
                    worktreeOpKey,
                    plan.PlanId,
                    plan.Decision.Target,
                    plan.Decision.BranchScope.BranchName,
                    plan.Decision.BranchScope.AllowedPathPrefixes);

                return (plan, req, activeIds);
            },
            markLocalInFlightPlanId: planId);

        WorktreeLease? lease = null;
        OvernightQueueReceipt? receipt = null;
        bool worktreeDispatched = false;
        bool enqueueDispatched = false;
        try
        {
            // Verify surviving external authorities have no untracked active resources that violate concurrency or overlap
            // (protects fail-closed even if a fresh coordinator is constructed over surviving authorities without a store).
            await EnsureNoUntrackedAuthorityConflictAsync(planSnapshot, knownActivePlanIds, cancellation);

            // Persist the worktree operation identity BEFORE invoking the worktree authority.
            ExecuteStateTransaction(state =>
            {
                RequireEnabled();
                cancellation.ThrowIfCancellationRequested();
                var plan = RequirePlanById(state, planId);
                plan.WorktreeOperationKey = worktreeOpKey;
                return true;
            });

            worktreeDispatched = true;
            lease = await worktreeCoordinator.AcquireWorktreeAsync(wtReq, cancellation);
            if (lease is null ||
                lease.LeaseId == Guid.Empty ||
                lease.PlanId != planSnapshot.PlanId ||
                string.IsNullOrWhiteSpace(lease.IsolatedWorktreePath) ||
                !string.Equals(lease.BranchName, wtReq.BranchName, StringComparison.Ordinal))
                throw new ContractException(ErrorCode.Denied);

            // Re-check cancellation, feature gate, and approval expiry/digests IMMEDIATELY before enqueue.
            cancellation.ThrowIfCancellationRequested();

            OvernightQueueRequest qReq = ExecuteStateTransaction(state =>
            {
                RequireEnabled();
                var plan = RequirePlanById(state, planId);
                if (!IsApprovalLiveAndMatching(plan, UtcNow()))
                    throw new ContractException(ErrorCode.Denied);
                if (state.UsedQueueKeys.TryGetValue(idempotencyKey, out var priorOwner) && priorOwner != plan.PlanId)
                    throw new ContractException(ErrorCode.Conflict);

                // Retain validated lease identity AND both operation keys BEFORE invoking the queue authority.
                plan.WorktreeLeaseId = lease.LeaseId;
                plan.QueueOperationKey = idempotencyKey;
                state.UsedQueueKeys[idempotencyKey] = plan.PlanId;

                return new OvernightQueueRequest(
                    idempotencyKey,
                    plan.PlanId,
                    lease.LeaseId,
                    plan.Decision.Target.Owner,
                    plan.Decision.Target.Repo,
                    plan.Decision.SpecRelativePath,
                    plan.SpecSha256,
                    plan.PlanDigest,
                    lease.BranchName,
                    plan.SpecMarkdown);
            });

            enqueueDispatched = true;
            receipt = await queueGateway.EnqueueSpecAsync(qReq, cancellation);
            if (receipt is null ||
                string.IsNullOrWhiteSpace(receipt.QueueEntryId) ||
                receipt.PlanId != planSnapshot.PlanId ||
                !FixedTimeEquals(receipt.SpecSha256, qReq.SpecSha256) ||
                !FixedTimeEquals(receipt.PlanDigest, qReq.PlanDigest))
                throw new InvalidOperationException("Queue receipt digest or plan mismatch.");

            cancellation.ThrowIfCancellationRequested();

            return ExecuteStateTransaction(state =>
            {
                var plan = RequirePlanById(state, planId);
                DateTimeOffset now = UtcNow();
                plan.QueueingInFlight = false;
                plan.InFlightOwnerId = null;
                plan.WorktreeLeaseId = lease.LeaseId;
                plan.WorktreeOperationKey = worktreeOpKey;
                plan.QueueEntryId = receipt.QueueEntryId;
                plan.QueueOperationKey = idempotencyKey;
                plan.QueuedUtc = now;
                plan.State = EngineeringPlanState.Queued;
                plan.Revision++;
                plan.UpdatedUtc = now;
                plan.StatusNote = "queued";
                return ToSnapshot(plan);
            });
        }
        catch (Exception ex)
        {
            string? knownQueueEntry = receipt is not null &&
                !string.IsNullOrWhiteSpace(receipt.QueueEntryId) &&
                receipt.PlanId == planSnapshot.PlanId
                    ? receipt.QueueEntryId
                    : null;

            var (queueClean, unverifiedQueueEntry, unverifiedQueueKey) = enqueueDispatched
                ? await ReconcileAndWithdrawQueueAsync(planSnapshot, knownQueueEntry, idempotencyKey, "queue.failed_rollback")
                : (true, null, null);

            Guid? knownLeaseId = lease is not null && lease.LeaseId != Guid.Empty && lease.PlanId == planSnapshot.PlanId
                ? lease.LeaseId
                : null;

            // Keep the bound worktree lease alive until queue absence is verified; never release a live job's worktree.
            bool worktreeClean;
            Guid? unverifiedLease;
            Guid? unverifiedWorktreeKey;
            if (!worktreeDispatched)
            {
                (worktreeClean, unverifiedLease, unverifiedWorktreeKey) = (true, null, null);
            }
            else if (!queueClean)
            {
                (worktreeClean, unverifiedLease, unverifiedWorktreeKey) = (false, knownLeaseId, worktreeOpKey);
            }
            else
            {
                (worktreeClean, unverifiedLease, unverifiedWorktreeKey) =
                    await ReconcileAndReleaseWorktreeAsync(planSnapshot, knownLeaseId, worktreeOpKey, "queue.failed_rollback");
            }

            try
            {
                ExecuteStateTransaction(state =>
                {
                    var plan = RequirePlanById(state, planId);
                    plan.QueueingInFlight = false;
                    plan.InFlightOwnerId = null;
                    plan.QueueEntryId = unverifiedQueueEntry;
                    plan.QueueOperationKey = unverifiedQueueKey;
                    plan.WorktreeLeaseId = unverifiedLease;
                    plan.WorktreeOperationKey = unverifiedWorktreeKey;
                    plan.RollbackUnverified = !queueClean || !worktreeClean;
                    plan.StatusNote = plan.RollbackUnverified ? "queue.failed_cleanup_unverified" : "queue.failed";
                    plan.Revision++;
                    plan.UpdatedUtc = UtcNow();
                    return true;
                });
            }
            catch
            {
                // If journal write fails during compensation, finally clears activeLocalInFlightPlans so InspectPlan
                // and RollbackPlanAsync can recover the plan once the journal becomes writable again.
            }

            if (ex is ContractException or OperationCanceledException) throw;
            throw new ContractException(ErrorCode.Unavailable);
        }
        finally
        {
            ClearLocalInFlight(planId);
        }
    }

    /// <summary>
    /// Records plan-bound, head-SHA-bound, post-queue test verification evidence submitted by the plan owner.
    /// Does not accept or trust any reviewer attestation; independent review must be submitted separately by
    /// the authenticated designated reviewer via <see cref="SubmitIndependentReview"/>.
    /// </summary>
    public EngineeringPlanSnapshot RecordTestEvidence(
        Caller caller,
        Guid planId,
        long expectedRevision,
        ImmutableArray<TestEvidenceRecord> testEvidence)
    {
        RequireEnabled();
        EngineeringValidation.ValidateOperator(caller);
        if (planId == Guid.Empty ||
            expectedRevision < 1 ||
            testEvidence.IsDefaultOrEmpty ||
            testEvidence.Length > MaxTestEvidenceRecords)
            throw new ContractException(ErrorCode.InvalidInput);

        foreach (var t in testEvidence)
        {
            if (t is null) throw new ContractException(ErrorCode.InvalidInput);
            t.Validate();
        }

        string batchHeadSha = testEvidence[0].HeadSha;
        if (testEvidence.Any(t => !string.Equals(t.HeadSha, batchHeadSha, StringComparison.Ordinal)))
            throw new ContractException(ErrorCode.InvalidInput);

        return ExecuteStateTransaction(state =>
        {
            RequireEnabled();
            var plan = RequireOwnedPlan(state, caller, planId);
            if (IsInFlight(plan) || plan.RollbackUnverified)
                throw new ContractException(ErrorCode.InvalidState);
            if (plan.Revision != expectedRevision)
                throw new ContractException(ErrorCode.StaleRevision);
            if (plan.State is not (EngineeringPlanState.Queued or EngineeringPlanState.ReadyForDraftPr) ||
                plan.QueuedUtc is not DateTimeOffset queuedUtc)
                throw new ContractException(ErrorCode.InvalidState);

            DateTimeOffset now = UtcNow();
            foreach (var t in testEvidence)
            {
                if (t.PlanId != plan.PlanId ||
                    !FixedTimeEquals(t.PlanDigest, plan.PlanDigest) ||
                    t.RecordedUtc < queuedUtc ||
                    t.RecordedUtc > now)
                    throw new ContractException(ErrorCode.Denied);
            }

            plan.TestEvidence = testEvidence;
            if (plan.Review is not null && !string.Equals(plan.Review.ReviewedHeadSha, batchHeadSha, StringComparison.Ordinal))
                plan.Review = null;

            plan.Revision++;
            plan.UpdatedUtc = now;
            EvaluateReadiness(plan);
            return ToSnapshot(plan);
        });
    }

    /// <summary>
    /// Records an independent review submitted directly by the authenticated designated reviewer caller.
    /// Refuses builder self-attestation or owner spoofing: <paramref name="reviewerCaller"/> must match
    /// <c>IndependentReviewerId</c>, must differ from <c>BuilderActorId</c>, and must match <c>review.ReviewerActorId</c>.
    /// </summary>
    public EngineeringPlanSnapshot SubmitIndependentReview(
        Caller reviewerCaller,
        Guid planId,
        long expectedRevision,
        ReviewHandoffRecord review)
    {
        RequireEnabled();
        EngineeringValidation.ValidateOperator(reviewerCaller);
        if (planId == Guid.Empty || expectedRevision < 1 || review is null)
            throw new ContractException(ErrorCode.InvalidInput);
        review.Validate();

        return ExecuteStateTransaction(state =>
        {
            RequireEnabled();
            if (!state.Plans.TryGetValue(planId, out var plan))
                throw new ContractException(ErrorCode.NotFound);
            if (reviewerCaller.ActorId != plan.Decision.IndependentReviewerId ||
                reviewerCaller.ActorId == plan.Decision.BuilderActorId ||
                review.ReviewerActorId != reviewerCaller.ActorId)
                throw new ContractException(ErrorCode.Denied);

            if (IsInFlight(plan) || plan.RollbackUnverified)
                throw new ContractException(ErrorCode.InvalidState);
            if (plan.Revision != expectedRevision)
                throw new ContractException(ErrorCode.StaleRevision);
            if (plan.State is not (EngineeringPlanState.Queued or EngineeringPlanState.ReadyForDraftPr) ||
                plan.QueuedUtc is not DateTimeOffset queuedUtc)
                throw new ContractException(ErrorCode.InvalidState);

            DateTimeOffset now = UtcNow();
            if (review.PlanId != plan.PlanId ||
                !FixedTimeEquals(review.PlanDigest, plan.PlanDigest) ||
                review.RecordedUtc < queuedUtc ||
                review.RecordedUtc > now)
                throw new ContractException(ErrorCode.Denied);

            plan.Review = review;
            plan.Revision++;
            plan.UpdatedUtc = now;
            EvaluateReadiness(plan);
            return ToSnapshot(plan);
        });
    }

    public async Task<EngineeringPlanSnapshot> PublishDraftPrAsync(
        Caller caller,
        Guid planId,
        long expectedRevision,
        string headSha,
        Guid idempotencyKey,
        CancellationToken cancellation = default)
    {
        RequireEnabled();
        EngineeringValidation.ValidateOperator(caller);
        if (!options.AllowDraftPrPublication)
            throw new ContractException(ErrorCode.Denied);
        if (planId == Guid.Empty || expectedRevision < 1 || idempotencyKey == Guid.Empty)
            throw new ContractException(ErrorCode.InvalidInput);
        EngineeringValidation.ValidateGitSha(headSha);

        // Atomic versioned write BEFORE calling the external PR authority; failed journal write leaves no in-flight state.
        var (planSnapshot, pubReq) = ExecuteStateTransaction(
            state =>
            {
                RequireEnabled();
                cancellation.ThrowIfCancellationRequested();
                var plan = RequireOwnedPlan(state, caller, planId);
                if (IsInFlight(plan) || plan.RollbackUnverified || plan.PrOperationKey is not null || plan.DraftPrNumber is not null)
                    throw new ContractException(ErrorCode.InvalidState);
                if (plan.Revision != expectedRevision)
                    throw new ContractException(ErrorCode.StaleRevision);
                if (plan.State != EngineeringPlanState.ReadyForDraftPr ||
                    plan.Approval is null ||
                    plan.Review is null ||
                    !plan.Review.Approved ||
                    plan.QueuedUtc is not DateTimeOffset queuedUtc)
                    throw new ContractException(ErrorCode.InvalidState);

                // Reject duplicate caller-supplied publish operation key belonging to another plan BEFORE touching PR authority.
                if (state.UsedPublishKeys.TryGetValue(idempotencyKey, out var priorOwnerPlanId) && priorOwnerPlanId != plan.PlanId)
                    throw new ContractException(ErrorCode.Conflict);

                if (plan.Review.PlanId != plan.PlanId ||
                    !FixedTimeEquals(plan.Review.PlanDigest, plan.PlanDigest) ||
                    plan.Review.ReviewerActorId != plan.Decision.IndependentReviewerId ||
                    plan.Review.ReviewerActorId == plan.Decision.BuilderActorId)
                    throw new ContractException(ErrorCode.Denied);

                if (!string.Equals(headSha, plan.Review.ReviewedHeadSha, StringComparison.Ordinal))
                    throw new ContractException(ErrorCode.StaleRevision);

                if (!HasCompletePassingEvidenceForHead(plan, headSha, queuedUtc))
                    throw new ContractException(ErrorCode.StaleRevision);

                if (!IsIndependentOwner(plan, plan.Approval.ApproverActorId) ||
                    !FixedTimeEquals(plan.Approval.ExactPlanDigest, plan.PlanDigest) ||
                    !FixedTimeEquals(plan.Approval.ExactSpecSha256, plan.SpecSha256) ||
                    !plan.Approval.ExactArtifactDigests.Order(StringComparer.Ordinal).SequenceEqual(plan.ArtifactDigests, StringComparer.Ordinal))
                    throw new ContractException(ErrorCode.Denied);

                // Retain PR publish operation identity BEFORE calling the external PR authority.
                plan.PublishingInFlight = true;
                plan.InFlightOwnerId = instanceId;
                plan.PrOperationKey = idempotencyKey;
                state.UsedPublishKeys[idempotencyKey] = plan.PlanId;
                plan.Revision++;
                plan.UpdatedUtc = UtcNow();

                var req = new DraftPrPublishRequest(
                    IdempotencyKey: idempotencyKey,
                    PlanId: plan.PlanId,
                    Target: plan.Decision.Target,
                    BranchName: plan.Decision.BranchScope.BranchName,
                    HeadSha: headSha,
                    Title: plan.Decision.Title,
                    PlanDigest: plan.PlanDigest,
                    SpecSha256: plan.SpecSha256,
                    IndependentReviewerId: plan.Decision.IndependentReviewerId,
                    IsDraft: true,
                    AutoMerge: false,
                    Deploy: false);

                return (plan, req);
            },
            markLocalInFlightPlanId: planId);

        DraftPrReceipt? receipt = null;
        try
        {
            receipt = await draftPrAuthority.PublishDraftPrAsync(pubReq, cancellation);
            if (receipt is null ||
                !receipt.IsDraft ||
                receipt.PullRequestNumber < 1 ||
                receipt.PlanId != planSnapshot.PlanId ||
                !FixedTimeEquals(receipt.PlanDigest, planSnapshot.PlanDigest) ||
                !string.Equals(receipt.HeadSha, headSha, StringComparison.Ordinal) ||
                !EngineeringValidation.IsValidGitHubPullUrl(pubReq.Target, receipt.PullRequestNumber, receipt.Url))
                throw new ContractException(ErrorCode.Denied);

            cancellation.ThrowIfCancellationRequested();

            return ExecuteStateTransaction(state =>
            {
                var plan = RequirePlanById(state, planId);
                plan.PublishingInFlight = false;
                plan.InFlightOwnerId = null;
                plan.PrOperationKey = idempotencyKey;
                plan.DraftPrNumber = receipt.PullRequestNumber;
                plan.DraftPrUrl = receipt.Url;
                plan.State = EngineeringPlanState.PublishedDraftPr;
                plan.Revision++;
                plan.UpdatedUtc = UtcNow();
                plan.StatusNote = "published_draft_pr";
                return ToSnapshot(plan);
            });
        }
        catch (Exception ex)
        {
            int? knownPr = receipt is not null &&
                receipt.PullRequestNumber >= 1 &&
                receipt.PlanId == planSnapshot.PlanId
                    ? receipt.PullRequestNumber
                    : null;

            var (prClean, unverifiedPr, unverifiedPrKey) =
                await ReconcileAndClosePrAsync(planSnapshot, knownPr, idempotencyKey, "publish.invalid_or_lost_ack");

            try
            {
                ExecuteStateTransaction(state =>
                {
                    var plan = RequirePlanById(state, planId);
                    plan.PublishingInFlight = false;
                    plan.InFlightOwnerId = null;
                    plan.DraftPrNumber = unverifiedPr;
                    plan.PrOperationKey = unverifiedPrKey;
                    if (!prClean)
                    {
                        plan.RollbackUnverified = true;
                        plan.StatusNote = "publish.failed_pr_close_unverified";
                    }
                    else
                    {
                        plan.StatusNote = "publish.failed";
                    }
                    plan.Revision++;
                    plan.UpdatedUtc = UtcNow();
                    return true;
                });
            }
            catch
            {
                // Leave durable in-flight state recoverable via InspectPlan / RollbackPlanAsync once journal is writable.
            }

            if (ex is ContractException or OperationCanceledException) throw;
            throw new ContractException(ErrorCode.Unavailable);
        }
        finally
        {
            ClearLocalInFlight(planId);
        }
    }

    public async Task<EngineeringPlanSnapshot> RollbackPlanAsync(
        Caller caller,
        Guid planId,
        long expectedRevision,
        string reason,
        CancellationToken cancellation = default)
    {
        RequireEnabled();
        EngineeringValidation.ValidateOperator(caller);
        if (planId == Guid.Empty || expectedRevision < 1)
            throw new ContractException(ErrorCode.InvalidInput);
        EngineeringValidation.ValidateSafeText(reason, 512);

        // Fast-path idempotent check for an already cleanly rolled-back plan without unnecessary journal writes.
        lock (gate)
        {
            RequireEnabled();
            cancellation.ThrowIfCancellationRequested();
            if (stateStore is not null)
                localState = DeserializeState(stateStore.Load(), recoverInFlightAsCrashed: false);
            if (localState.Plans.TryGetValue(planId, out var existing) &&
                existing.OwnerOperatorId == caller.ActorId &&
                existing.Revision == expectedRevision &&
                existing.State == EngineeringPlanState.RolledBack &&
                !existing.RollbackUnverified &&
                !HasExternalResources(existing) &&
                !IsInFlight(existing))
            {
                return ToSnapshot(existing);
            }
        }

        // Atomic versioned entry transaction; failed journal write leaves no in-flight state.
        var (planSnapshot, queueEntryId, queueOpKey, leaseId, worktreeOpKey, prNumber, prOpKey) =
            ExecuteStateTransaction(
                state =>
                {
                    RequireEnabled();
                    cancellation.ThrowIfCancellationRequested();
                    var plan = RequireOwnedPlan(state, caller, planId);
                    if (IsInFlight(plan) && !IsAbandonedLocalInFlightLocked(plan))
                        throw new ContractException(ErrorCode.InvalidState);
                    if (plan.Revision != expectedRevision)
                        throw new ContractException(ErrorCode.StaleRevision);
                    if (plan.State == EngineeringPlanState.Rejected)
                        throw new ContractException(ErrorCode.InvalidState);

                    plan.QueueingInFlight = false;
                    plan.PublishingInFlight = false;
                    plan.RollbackInFlight = true;
                    plan.InFlightOwnerId = instanceId;
                    plan.Revision++;
                    plan.UpdatedUtc = UtcNow();

                    return (
                        plan,
                        plan.QueueEntryId,
                        plan.QueueOperationKey,
                        plan.WorktreeLeaseId,
                        plan.WorktreeOperationKey,
                        plan.DraftPrNumber,
                        plan.PrOperationKey);
                },
                markLocalInFlightPlanId: planId);

        bool allVerified = true;
        try
        {
            try
            {
                if (prNumber is not null || prOpKey is not null)
                {
                    var (prClean, remPr, remPrKey) = await ReconcileAndClosePrAsync(planSnapshot, prNumber, prOpKey, reason);
                    ExecuteStateTransaction(state =>
                    {
                        var plan = RequirePlanById(state, planId);
                        plan.DraftPrNumber = remPr;
                        plan.PrOperationKey = remPrKey;
                        if (prClean) plan.DraftPrUrl = null;
                        return true;
                    });
                    if (!prClean) allVerified = false;
                }

                bool queueVerifiedClean = true;
                if (queueEntryId is not null || queueOpKey is not null)
                {
                    var (qClean, remQueue, remQueueKey) = await ReconcileAndWithdrawQueueAsync(planSnapshot, queueEntryId, queueOpKey, reason);
                    ExecuteStateTransaction(state =>
                    {
                        var plan = RequirePlanById(state, planId);
                        plan.QueueEntryId = remQueue;
                        plan.QueueOperationKey = remQueueKey;
                        return true;
                    });
                    if (!qClean)
                    {
                        allVerified = false;
                        queueVerifiedClean = false;
                    }
                }

                // Never release a bound worktree lease while the queue or PR could still be live.
                if (leaseId is not null || worktreeOpKey is not null)
                {
                    if (queueVerifiedClean && allVerified)
                    {
                        var (wtClean, remLease, remWtKey) = await ReconcileAndReleaseWorktreeAsync(planSnapshot, leaseId, worktreeOpKey, reason);
                        ExecuteStateTransaction(state =>
                        {
                            var plan = RequirePlanById(state, planId);
                            plan.WorktreeLeaseId = remLease;
                            plan.WorktreeOperationKey = remWtKey;
                            return true;
                        });
                        if (!wtClean) allVerified = false;
                    }
                    else
                    {
                        allVerified = false;
                    }
                }
            }
            finally
            {
                ExecuteStateTransaction(state =>
                {
                    var plan = RequirePlanById(state, planId);
                    plan.RollbackInFlight = false;
                    plan.InFlightOwnerId = null;
                    plan.Approval = null;
                    plan.State = EngineeringPlanState.RolledBack;
                    plan.RollbackUnverified = !allVerified || HasExternalResources(plan);
                    plan.Revision++;
                    plan.UpdatedUtc = UtcNow();
                    plan.StatusNote = !plan.RollbackUnverified ? $"rolled_back: {reason.Trim()}" : "rollback.cleanup_unverified";
                    return true;
                });
            }
        }
        finally
        {
            ClearLocalInFlight(planId);
        }

        lock (gate) return ToSnapshot(RequirePlanById(localState, planId));
    }

    /// <summary>
    /// Auto-merge and automated deployment are unconditionally refused by C23; owner holds merge and deploy authority.
    /// </summary>
    public void RequestAutoMergeOrDeploy(Caller caller, Guid planId)
    {
        EngineeringValidation.ValidateOperator(caller);
        throw new ContractException(ErrorCode.Denied);
    }

    public EngineeringPlanSnapshot? InspectPlan(Caller caller, Guid planId)
    {
        RequireEnabled();
        EngineeringValidation.ValidateOperator(caller);
        if (planId == Guid.Empty) throw new ContractException(ErrorCode.InvalidInput);
        lock (gate)
        {
            RequireEnabled();
            if (stateStore is not null)
                localState = DeserializeState(stateStore.Load(), recoverInFlightAsCrashed: false);
            if (!localState.Plans.TryGetValue(planId, out var plan)) return null;
            if (plan.OwnerOperatorId != caller.ActorId && plan.Decision.IndependentReviewerId != caller.ActorId)
                throw new ContractException(ErrorCode.Denied);
            var snapshot = ToSnapshot(plan);
            if (IsAbandonedLocalInFlightLocked(plan))
                snapshot = snapshot with { RollbackUnverified = true, StatusNote = "recovered.persist_failed_requires_rollback" };
            return snapshot;
        }
    }

    async Task EnsureNoUntrackedAuthorityConflictAsync(
        ManagedPlan plan,
        HashSet<Guid> knownActivePlanIds,
        CancellationToken cancellation)
    {
        ImmutableArray<ActiveWorktreeReservation> activeWorktrees;
        ImmutableArray<ActiveQueueReservation> activeSpecs;
        ImmutableArray<ActiveDraftPrReservation> activePrs;
        try
        {
            activeWorktrees = await worktreeCoordinator.ListActiveWorktreesAsync(cancellation);
            activeSpecs = await queueGateway.ListActiveSpecsAsync(cancellation);
            activePrs = await draftPrAuthority.ListOpenDraftPrsAsync(cancellation);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new ContractException(ErrorCode.Unavailable);
        }

        // Refresh tracked active plans from durable state (excluding this plan) so concurrently admitted tracked plans
        // sharing the same journal are counted once and not double-counted as untracked authority entries.
        var trackedActivePlanIds = knownActivePlanIds;
        if (stateStore is not null)
        {
            var latest = stateStore.Load();
            if (latest is not null && !latest.Plans.IsDefault)
            {
                trackedActivePlanIds = latest.Plans
                    .Where(p => p.PlanId != plan.PlanId && HoldsIsolationReservation(p))
                    .Select(p => p.PlanId)
                    .ToHashSet();
            }
        }

        var untrackedPlanIds = new HashSet<Guid>();
        var candidatePaths = plan.Decision.BranchScope.AllowedPathPrefixes.Add(plan.Decision.SpecRelativePath);
        string targetFull = plan.Decision.Target.FullName;

        if (!activeWorktrees.IsDefault)
        {
            foreach (var wt in activeWorktrees)
            {
                if (wt.PlanId == plan.PlanId || trackedActivePlanIds.Contains(wt.PlanId))
                    continue;
                untrackedPlanIds.Add(wt.PlanId);
                if (string.Equals(wt.Target.FullName, targetFull, StringComparison.OrdinalIgnoreCase))
                {
                    if (EngineeringValidation.BranchesConflict(wt.BranchName, plan.Decision.BranchScope.BranchName))
                        throw new ContractException(ErrorCode.Conflict);
                    if (!wt.AllowedPathPrefixes.IsDefaultOrEmpty && HasPathConflict(wt.AllowedPathPrefixes, candidatePaths))
                        throw new ContractException(ErrorCode.Conflict);
                }
            }
        }

        if (!activeSpecs.IsDefault)
        {
            foreach (var sp in activeSpecs)
            {
                if (sp.PlanId == plan.PlanId || trackedActivePlanIds.Contains(sp.PlanId))
                    continue;
                untrackedPlanIds.Add(sp.PlanId);
                string spTarget = $"{sp.Owner.ToLowerInvariant()}/{sp.Repo.ToLowerInvariant()}";
                if (string.Equals(spTarget, targetFull, StringComparison.OrdinalIgnoreCase))
                {
                    if (EngineeringValidation.BranchesConflict(sp.BranchName, plan.Decision.BranchScope.BranchName))
                        throw new ContractException(ErrorCode.Conflict);
                    if (HasPathConflict([sp.SpecRelativePath], candidatePaths))
                        throw new ContractException(ErrorCode.Conflict);
                }
            }
        }

        if (!activePrs.IsDefault)
        {
            foreach (var pr in activePrs)
            {
                if (pr.PlanId == plan.PlanId || trackedActivePlanIds.Contains(pr.PlanId))
                    continue;
                untrackedPlanIds.Add(pr.PlanId);
                if (string.Equals(pr.Target.FullName, targetFull, StringComparison.OrdinalIgnoreCase) &&
                    EngineeringValidation.BranchesConflict(pr.BranchName, plan.Decision.BranchScope.BranchName))
                    throw new ContractException(ErrorCode.Conflict);
            }
        }

        if (trackedActivePlanIds.Count + untrackedPlanIds.Count >= options.MaxConcurrentPlans)
            throw new ContractException(ErrorCode.HostBusy);
    }

    /// <summary>
    /// Plan-bound queue cleanup with lost-ack reconciliation:
    /// - Preserves <paramref name="operationKey"/> whenever cleanup is unverified.
    /// - Distinguishes confirmed absence (<c>Lookup == null</c>) from authority outage (<c>Lookup</c> throws).
    /// - Refuses to touch any entry belonging to a different <c>PlanId</c>.
    /// </summary>
    async Task<(bool Clean, string? RemainingEntryId, Guid? RemainingOpKey)> ReconcileAndWithdrawQueueAsync(
        ManagedPlan plan,
        string? knownEntryId,
        Guid? operationKey,
        string reason)
    {
        string? attemptedEntryId = null;
        if (!string.IsNullOrWhiteSpace(knownEntryId))
        {
            attemptedEntryId = knownEntryId;
            bool withdrawn;
            try { withdrawn = await queueGateway.WithdrawSpecAsync(knownEntryId, plan.PlanId, plan.PlanDigest, reason, CancellationToken.None); }
            catch { withdrawn = false; }

            if (withdrawn && operationKey is null)
                return (true, null, null);
        }

        if (operationKey is not Guid key)
            return (false, knownEntryId, null);

        OvernightQueueReceipt? found;
        try { found = await queueGateway.LookupEnqueuedSpecAsync(key, CancellationToken.None); }
        catch { return (false, knownEntryId, key); }

        // Confirmed absent on authority (either never committed, or already withdrawn before a lost cleanup ack).
        if (found is null)
            return (true, null, null);

        // Only a foreign plan is out of scope. A malformed receipt may still be live.
        if (found.PlanId != plan.PlanId)
            return (true, null, null);

        if (string.IsNullOrWhiteSpace(found.QueueEntryId))
            return (false, knownEntryId, key);

        if (attemptedEntryId is null || !string.Equals(attemptedEntryId, found.QueueEntryId, StringComparison.Ordinal) ||
            !FixedTimeEquals(found.PlanDigest, plan.PlanDigest))
        {
            try { await queueGateway.WithdrawSpecAsync(found.QueueEntryId, plan.PlanId, found.PlanDigest, reason, CancellationToken.None); }
            catch { /* Lookup must confirm absence even after a lost acknowledgement. */ }

            // Re-check lookup once in case WithdrawSpecAsync succeeded and then threw before returning!
            try
            {
                var after = await queueGateway.LookupEnqueuedSpecAsync(key, CancellationToken.None);
                if (after is null)
                    return (true, null, null);
            }
            catch { /* authority outage -> stay unverified */ }
        }

        return (false, found.QueueEntryId, key);
    }

    /// <summary>
    /// Plan-bound worktree cleanup with lost-ack reconciliation.
    /// </summary>
    async Task<(bool Clean, Guid? RemainingLeaseId, Guid? RemainingOpKey)> ReconcileAndReleaseWorktreeAsync(
        ManagedPlan plan,
        Guid? knownLeaseId,
        Guid? operationKey,
        string reason)
    {
        Guid? validKnown = knownLeaseId is Guid lid && lid != Guid.Empty ? lid : null;
        Guid? attemptedLeaseId = null;

        if (validKnown is Guid targetLeaseId)
        {
            attemptedLeaseId = targetLeaseId;
            bool released;
            try { released = await worktreeCoordinator.ReleaseWorktreeAsync(targetLeaseId, plan.PlanId, reason, CancellationToken.None); }
            catch { released = false; }

            if (released)
                return (true, null, null);
        }

        if (operationKey is not Guid key)
            return (false, validKnown, null);

        WorktreeLease? found;
        try { found = await worktreeCoordinator.LookupWorktreeAsync(key, CancellationToken.None); }
        catch { return (false, validKnown, key); }

        if (found is null)
            return (true, null, null);

        // Key belongs to a different plan -> NEVER release another plan's worktree!
        if (found.PlanId != plan.PlanId)
            return (true, null, null);

        if (found.LeaseId == Guid.Empty)
            return (false, validKnown, key);

        if (attemptedLeaseId is null || attemptedLeaseId.Value != found.LeaseId)
        {
            bool released;
            try { released = await worktreeCoordinator.ReleaseWorktreeAsync(found.LeaseId, plan.PlanId, reason, CancellationToken.None); }
            catch { released = false; }

            if (released)
                return (true, null, null);

            try
            {
                var after = await worktreeCoordinator.LookupWorktreeAsync(key, CancellationToken.None);
                if (after is null)
                    return (true, null, null);
            }
            catch { /* authority outage -> stay unverified */ }
        }

        return (false, found.LeaseId, key);
    }

    /// <summary>
    /// Plan-bound draft PR cleanup with lost-ack reconciliation.
    /// </summary>
    async Task<(bool Clean, int? RemainingPrNumber, Guid? RemainingOpKey)> ReconcileAndClosePrAsync(
        ManagedPlan plan,
        int? knownPrNumber,
        Guid? operationKey,
        string reason)
    {
        RepositoryTarget target = plan.Decision.Target;
        int? validKnown = knownPrNumber is >= 1 ? knownPrNumber : null;
        int? attemptedPr = null;

        if (validKnown is int num)
        {
            attemptedPr = num;
            bool closed;
            try { closed = await draftPrAuthority.CloseDraftPrAsync(target, num, plan.PlanId, plan.PlanDigest, reason, CancellationToken.None); }
            catch { closed = false; }

            if (closed && operationKey is null)
                return (true, null, null);
        }

        if (operationKey is not Guid key)
            return (false, validKnown, null);

        DraftPrReceipt? found;
        try { found = await draftPrAuthority.LookupDraftPrAsync(key, CancellationToken.None); }
        catch { return (false, validKnown, key); }

        if (found is null)
            return (true, null, null);

        // Only a foreign plan is out of scope. A malformed receipt may still be live.
        if (found.PlanId != plan.PlanId)
            return (true, null, null);

        if (found.PullRequestNumber < 1)
            return (false, validKnown, key);

        if (attemptedPr is null || attemptedPr.Value != found.PullRequestNumber ||
            !FixedTimeEquals(found.PlanDigest, plan.PlanDigest))
        {
            try { await draftPrAuthority.CloseDraftPrAsync(target, found.PullRequestNumber, plan.PlanId, found.PlanDigest, reason, CancellationToken.None); }
            catch { /* Lookup must confirm absence even after a lost acknowledgement. */ }

            try
            {
                var after = await draftPrAuthority.LookupDraftPrAsync(key, CancellationToken.None);
                if (after is null)
                    return (true, null, null);
            }
            catch { /* authority outage -> stay unverified */ }
        }

        return (false, found.PullRequestNumber, key);
    }

    TResult ExecuteStateTransaction<TResult>(
        Func<CoordinatorState, TResult> action,
        Guid? markLocalInFlightPlanId = null)
    {
        lock (gate)
        {
            if (stateStore is null)
            {
                var working = DeserializeState(SerializeState(localState, nextVersion: 0), recoverInFlightAsCrashed: false);
                TResult result = action(working);
                localState = working;
                if (markLocalInFlightPlanId is Guid pid)
                {
                    activeLocalInFlightPlans.Add(pid);
                    LiveInFlightOwners[(instanceId, pid)] = 1;
                }
                return result;
            }
            else
            {
                FileStream? lease = null;
                try
                {
                    TResult result = default!;
                    var committed = stateStore.Update(persisted =>
                    {
                        var working = DeserializeState(persisted, recoverInFlightAsCrashed: false);
                        result = action(working);
                        // Acquire under the journal lock BEFORE publishing the reservation.
                        if (markLocalInFlightPlanId is Guid planId && stateStore is FileEngineeringWorkflowStateStore file)
                        {
                            try { lease = file.HoldPlan(planId); }
                            catch (IOException ex) when (FileEngineeringWorkflowStateStore.IsLockContention(ex))
                            {
                                throw new ContractException(ErrorCode.HostBusy);
                            }
                        }
                        return SerializeState(working, nextVersion: (persisted?.Version ?? 0) + 1);
                    });
                    localState = DeserializeState(committed, recoverInFlightAsCrashed: false);
                    if (markLocalInFlightPlanId is Guid pid)
                    {
                        if (lease is not null) planLeases.Add(pid, lease);
                        lease = null;
                        activeLocalInFlightPlans.Add(pid);
                        LiveInFlightOwners[(instanceId, pid)] = 1;
                    }
                    return result;
                }
                finally { lease?.Dispose(); }
            }
        }
    }

    void ClearLocalInFlight(Guid planId)
    {
        lock (gate)
        {
            activeLocalInFlightPlans.Remove(planId);
            LiveInFlightOwners.TryRemove((instanceId, planId), out _);
            if (planLeases.Remove(planId, out var lease)) lease.Dispose();
        }
    }

    bool IsAbandonedLocalInFlightLocked(ManagedPlan p) =>
        IsInFlight(p) &&
        p.InFlightOwnerId == instanceId &&
        !activeLocalInFlightPlans.Contains(p.PlanId);

    bool IsCrashedInFlight(PersistedEngineeringPlan p) =>
        (p.QueueingInFlight || p.PublishingInFlight || p.RollbackInFlight) &&
        !(p.InFlightOwnerId is Guid ownerId && LiveInFlightOwners.ContainsKey((ownerId, p.PlanId))) &&
        !(stateStore is FileEngineeringWorkflowStateStore file && file.PlanIsHeld(p.PlanId));

    bool HasAnyCrashedInFlightPlan(EngineeringWorkflowPersistedState persisted) =>
        !persisted.Plans.IsDefault &&
        persisted.Plans.Any(IsCrashedInFlight);

    CoordinatorState DeserializeState(EngineeringWorkflowPersistedState? persisted, bool recoverInFlightAsCrashed)
    {
        var state = new CoordinatorState();
        if (persisted is null)
            return state;

        if (!persisted.UsedApprovalIds.IsDefault)
        {
            foreach (var aid in persisted.UsedApprovalIds)
                state.UsedApprovalIds.Add(aid);
        }

        if (!persisted.UsedQueueKeys.IsDefault)
        {
            foreach (var kb in persisted.UsedQueueKeys)
                state.UsedQueueKeys[kb.OperationKey] = kb.PlanId;
        }

        if (!persisted.UsedPublishKeys.IsDefault)
        {
            foreach (var kb in persisted.UsedPublishKeys)
                state.UsedPublishKeys[kb.OperationKey] = kb.PlanId;
        }

        if (!persisted.Plans.IsDefault)
        {
            foreach (var p in persisted.Plans)
            {
                bool crashedMidFlight = recoverInFlightAsCrashed && IsCrashedInFlight(p);
                var managed = new ManagedPlan(
                    p.PlanId,
                    p.OwnerOperatorId,
                    NormalizeDecision(p.Decision),
                    p.SpecMarkdown,
                    p.SpecSha256,
                    p.ArtifactDigests.IsDefault ? ImmutableArray<string>.Empty : p.ArtifactDigests,
                    p.Tasks.IsDefault ? ImmutableArray<EngineeringTaskSpec>.Empty : p.Tasks,
                    p.PlanDigest,
                    p.CreatedUtc)
                {
                    Revision = p.Revision,
                    State = p.State,
                    Approval = p.Approval,
                    WorktreeLeaseId = p.WorktreeLeaseId,
                    WorktreeOperationKey = p.WorktreeOperationKey,
                    QueueEntryId = p.QueueEntryId,
                    QueueOperationKey = p.QueueOperationKey,
                    QueuedUtc = p.QueuedUtc,
                    TestEvidence = p.TestEvidence.IsDefault ? ImmutableArray<TestEvidenceRecord>.Empty : p.TestEvidence,
                    Review = p.Review,
                    DraftPrNumber = p.DraftPrNumber,
                    PrOperationKey = p.PrOperationKey,
                    DraftPrUrl = p.DraftPrUrl,
                    QueueingInFlight = !crashedMidFlight && p.QueueingInFlight,
                    PublishingInFlight = !crashedMidFlight && p.PublishingInFlight,
                    RollbackInFlight = !crashedMidFlight && p.RollbackInFlight,
                    InFlightOwnerId = crashedMidFlight ? null : p.InFlightOwnerId,
                    RollbackUnverified = p.RollbackUnverified || crashedMidFlight,
                    StatusNote = crashedMidFlight ? "recovered.interrupted_in_flight_requires_rollback" : p.StatusNote,
                    UpdatedUtc = p.UpdatedUtc
                };
                state.Plans[managed.PlanId] = managed;
            }
        }

        return state;
    }

    static EngineeringWorkflowPersistedState SerializeState(CoordinatorState state, long nextVersion)
    {
        var persistedPlans = state.Plans.Values.Select(p => new PersistedEngineeringPlan(
            p.PlanId,
            p.OwnerOperatorId,
            p.Revision,
            p.Decision,
            p.SpecMarkdown,
            p.SpecSha256,
            p.ArtifactDigests,
            p.Tasks,
            p.PlanDigest,
            p.State,
            p.Approval,
            p.WorktreeLeaseId,
            p.WorktreeOperationKey,
            p.QueueEntryId,
            p.QueueOperationKey,
            p.QueuedUtc,
            p.TestEvidence,
            p.Review,
            p.DraftPrNumber,
            p.PrOperationKey,
            p.DraftPrUrl,
            p.QueueingInFlight,
            p.PublishingInFlight,
            p.RollbackInFlight,
            p.RollbackUnverified,
            p.StatusNote,
            p.CreatedUtc,
            p.UpdatedUtc,
            p.InFlightOwnerId)).ToImmutableArray();

        return new EngineeringWorkflowPersistedState(
            Plans: persistedPlans,
            UsedApprovalIds: [.. state.UsedApprovalIds],
            UsedQueueKeys: [.. state.UsedQueueKeys.Select(kvp => new OperationKeyBinding(kvp.Key, kvp.Value))],
            UsedPublishKeys: [.. state.UsedPublishKeys.Select(kvp => new OperationKeyBinding(kvp.Key, kvp.Value))],
            Version: nextVersion);
    }

    static RoomDecisionInput NormalizeDecision(RoomDecisionInput decision) =>
        decision.ArtifactRefs.IsDefault
            ? decision with { ArtifactRefs = ImmutableArray<ArtifactRef>.Empty }
            : decision;

    bool IsIndependentOwner(ManagedPlan plan, Guid actorId) =>
        !options.OwnerActorIds.IsDefaultOrEmpty && options.OwnerActorIds.Contains(actorId) &&
        actorId == plan.OwnerOperatorId && actorId != plan.Decision.BuilderActorId &&
        actorId != plan.Decision.IndependentReviewerId;

    bool IsApprovalLiveAndMatching(ManagedPlan plan, DateTimeOffset nowUtc) =>
        plan.Approval is not null &&
        IsIndependentOwner(plan, plan.Approval.ApproverActorId) &&
        plan.Approval.ExpiresUtc > nowUtc &&
        FixedTimeEquals(plan.Approval.ExactPlanDigest, plan.PlanDigest) &&
        FixedTimeEquals(plan.Approval.ExactSpecSha256, plan.SpecSha256) &&
        plan.Approval.ExactArtifactDigests.Order(StringComparer.Ordinal).SequenceEqual(plan.ArtifactDigests, StringComparer.Ordinal);

    static void EvaluateReadiness(ManagedPlan plan)
    {
        plan.State = EngineeringPlanState.Queued;
        if (plan.QueuedUtc is not DateTimeOffset queuedUtc)
        {
            plan.StatusNote = "verification.not_queued";
            return;
        }

        if (plan.TestEvidence.IsDefaultOrEmpty)
        {
            plan.StatusNote = plan.Review is { Approved: false } ? "review.changes_requested" : "verification.tests_missing";
            return;
        }

        if (!plan.TestEvidence.All(t => t.Passed && t.ExitCode == 0))
        {
            plan.StatusNote = "verification.tests_failed";
            return;
        }

        string evidenceHeadSha = plan.TestEvidence[0].HeadSha;
        if (!HasCompletePassingEvidenceForHead(plan, evidenceHeadSha, queuedUtc))
        {
            plan.StatusNote = "verification.required_commands_missing";
            return;
        }

        if (plan.Review is null)
        {
            plan.StatusNote = "review.pending";
            return;
        }

        if (!string.Equals(plan.Review.ReviewedHeadSha, evidenceHeadSha, StringComparison.Ordinal))
        {
            plan.StatusNote = "verification.head_sha_mismatch";
            return;
        }

        if (!plan.Review.Approved)
        {
            plan.StatusNote = "review.changes_requested";
            return;
        }

        plan.State = EngineeringPlanState.ReadyForDraftPr;
        plan.StatusNote = "ready_for_draft_pr";
    }

    static bool HasCompletePassingEvidenceForHead(ManagedPlan plan, string headSha, DateTimeOffset queuedUtc)
    {
        if (plan.TestEvidence.IsDefaultOrEmpty)
            return false;

        var passedCommands = new HashSet<string>(StringComparer.Ordinal);
        foreach (var t in plan.TestEvidence)
        {
            if (t.PlanId != plan.PlanId ||
                !FixedTimeEquals(t.PlanDigest, plan.PlanDigest) ||
                !string.Equals(t.HeadSha, headSha, StringComparison.Ordinal) ||
                t.RecordedUtc < queuedUtc ||
                !t.Passed ||
                t.ExitCode != 0)
                return false;

            passedCommands.Add(t.Command.Trim());
        }

        return plan.Tasks
            .SelectMany(t => t.VerificationCommands)
            .All(cmd => passedCommands.Contains(cmd.Trim()));
    }

    ImmutableArray<EngineeringTaskSpec> ValidateAndCheckTasks(BranchScope branchScope, IReadOnlyList<EngineeringTaskSpec> tasks)
    {
        if (tasks.Count is < 1 || tasks.Count > options.MaxTasksPerPlan)
            throw new ContractException(ErrorCode.InvalidInput);

        var seenIds = new HashSet<Guid>();
        var list = ImmutableArray.CreateBuilder<EngineeringTaskSpec>(tasks.Count);
        foreach (var t in tasks)
        {
            if (t is null) throw new ContractException(ErrorCode.InvalidInput);
            t.Validate();
            if (!seenIds.Add(t.TaskId))
                throw new ContractException(ErrorCode.InvalidInput);

            foreach (var p in t.AllowedPathPrefixes)
            {
                if (!EngineeringValidation.IsSubsetOfAny(p, branchScope.AllowedPathPrefixes))
                    throw new ContractException(ErrorCode.Denied);
            }
            list.Add(t);
        }

        for (int i = 0; i < list.Count; i++)
        {
            for (int j = i + 1; j < list.Count; j++)
            {
                if (HasPathConflict(list[i].AllowedPathPrefixes, list[j].AllowedPathPrefixes))
                    throw new ContractException(ErrorCode.Conflict);
            }
        }

        return list.ToImmutable();
    }

    static bool HasReservedPathConflict(ManagedPlan a, ManagedPlan b)
    {
        var pathsA = a.Decision.BranchScope.AllowedPathPrefixes.Add(a.Decision.SpecRelativePath);
        var pathsB = b.Decision.BranchScope.AllowedPathPrefixes.Add(b.Decision.SpecRelativePath);
        return HasPathConflict(pathsA, pathsB);
    }

    static bool HasPathConflict(ImmutableArray<string> a, ImmutableArray<string> b)
    {
        foreach (var pa in a)
            foreach (var pb in b)
                if (EngineeringValidation.PathsOverlap(pa, pb))
                    return true;
        return false;
    }

    static bool IsInFlight(ManagedPlan p) =>
        p.QueueingInFlight || p.PublishingInFlight || p.RollbackInFlight;

    static bool HasExternalResources(ManagedPlan p) =>
        p.WorktreeLeaseId is not null ||
        p.WorktreeOperationKey is not null ||
        p.QueueEntryId is not null ||
        p.QueueOperationKey is not null ||
        p.DraftPrNumber is not null ||
        p.PrOperationKey is not null;

    static bool HoldsIsolationReservation(ManagedPlan p) =>
        IsInFlight(p) ||
        p.RollbackUnverified ||
        HasExternalResources(p) ||
        p.State is EngineeringPlanState.Queued or EngineeringPlanState.ReadyForDraftPr or EngineeringPlanState.PublishedDraftPr;

    static bool HoldsIsolationReservation(PersistedEngineeringPlan p) =>
        p.QueueingInFlight ||
        p.PublishingInFlight ||
        p.RollbackInFlight ||
        p.RollbackUnverified ||
        p.WorktreeLeaseId is not null ||
        p.WorktreeOperationKey is not null ||
        p.QueueEntryId is not null ||
        p.QueueOperationKey is not null ||
        p.DraftPrNumber is not null ||
        p.PrOperationKey is not null ||
        p.State is EngineeringPlanState.Queued or EngineeringPlanState.ReadyForDraftPr or EngineeringPlanState.PublishedDraftPr;

    static string RenderBoundedSpecMarkdown(
        RoomDecisionInput decision,
        ImmutableArray<EngineeringTaskSpec> tasks,
        ImmutableArray<string> artifactDigests)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# {decision.Title.Trim()}");
        sb.AppendLine();
        sb.AppendLine($"- Target: `{decision.Target.FullName}`");
        sb.AppendLine($"- Branch: `{decision.BranchScope.BranchName}`");
        sb.AppendLine($"- Room: `{decision.RoomId:D}` (v{decision.RoomVersion}, {decision.Classification})");
        sb.AppendLine($"- Builder: `{decision.BuilderActorId:D}` | Independent Reviewer: `{decision.IndependentReviewerId:D}`");
        sb.AppendLine($"- Allowed Paths: {string.Join(", ", decision.BranchScope.AllowedPathPrefixes.Select(p => $"`{EngineeringValidation.NormalizePrefix(p)}`"))}");
        if (!artifactDigests.IsEmpty)
            sb.AppendLine($"- Artifact Digests: {string.Join(", ", artifactDigests.Select(d => $"`{d}`"))}");
        sb.AppendLine();
        sb.AppendLine("## Summary");
        sb.AppendLine("> " + decision.Summary.Trim().ReplaceLineEndings("\n> "));
        sb.AppendLine();
        sb.AppendLine("## Independent Tasks");
        foreach (var t in tasks)
        {
            sb.AppendLine($"### {t.Title.Trim()} (`{t.TaskId:D}`)");
            sb.AppendLine("> " + t.Objective.Trim().ReplaceLineEndings("\n> "));
            sb.AppendLine($"- Paths: {string.Join(", ", t.AllowedPathPrefixes.Select(p => $"`{EngineeringValidation.NormalizePrefix(p)}`"))}");
            sb.AppendLine($"- Verify: {string.Join("; ", t.VerificationCommands.Select(c => $"`{c.Trim()}`"))}");
        }
        string markdown = sb.ToString();
        if (EngineeringValidation.GetUtf8ByteCount(markdown) > EngineeringValidation.MaxSpecMarkdownBytes)
            throw new ContractException(ErrorCode.TooLarge);
        return markdown;
    }

    static ManagedPlan RequireOwnedPlan(CoordinatorState state, Caller caller, Guid planId)
    {
        if (!state.Plans.TryGetValue(planId, out var plan))
            throw new ContractException(ErrorCode.NotFound);
        if (plan.OwnerOperatorId != caller.ActorId)
            throw new ContractException(ErrorCode.Denied);
        return plan;
    }

    static ManagedPlan RequirePlanById(CoordinatorState state, Guid planId)
    {
        if (!state.Plans.TryGetValue(planId, out var plan))
            throw new ContractException(ErrorCode.NotFound);
        return plan;
    }

    void RequireEnabled()
    {
        if (!options.Enabled)
            throw new ContractException(ErrorCode.Denied);
    }

    DateTimeOffset UtcNow()
    {
        var now = clock.GetUtcNow();
        return now.Offset == TimeSpan.Zero ? now : now.ToUniversalTime();
    }

    static bool FixedTimeEquals(string left, string right) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(left), Encoding.UTF8.GetBytes(right));

    static EngineeringPlanSnapshot ToSnapshot(ManagedPlan p) => new(
        PlanId: p.PlanId,
        Revision: p.Revision,
        OwnerOperatorId: p.OwnerOperatorId,
        ProjectId: p.Decision.ProjectId,
        RoomId: p.Decision.RoomId,
        RoomVersion: p.Decision.RoomVersion,
        Target: p.Decision.Target,
        BranchScope: p.Decision.BranchScope,
        SpecRelativePath: p.Decision.SpecRelativePath,
        SpecMarkdown: p.SpecMarkdown,
        SpecSha256: p.SpecSha256,
        ArtifactDigests: p.ArtifactDigests,
        Tasks: p.Tasks,
        BuilderActorId: p.Decision.BuilderActorId,
        IndependentReviewerId: p.Decision.IndependentReviewerId,
        PlanDigest: p.PlanDigest,
        State: p.State,
        QueueEntryId: p.QueueEntryId,
        WorktreeLeaseId: p.WorktreeLeaseId,
        ReviewedHeadSha: p.Review?.ReviewedHeadSha,
        DraftPrNumber: p.DraftPrNumber,
        DraftPrUrl: p.DraftPrUrl,
        RollbackUnverified: p.RollbackUnverified,
        StatusNote: p.StatusNote,
        CreatedUtc: p.CreatedUtc,
        UpdatedUtc: p.UpdatedUtc);

    sealed class CoordinatorState
    {
        public Dictionary<Guid, ManagedPlan> Plans { get; } = [];
        public HashSet<Guid> UsedApprovalIds { get; } = [];
        public Dictionary<Guid, Guid> UsedQueueKeys { get; } = [];
        public Dictionary<Guid, Guid> UsedPublishKeys { get; } = [];
    }

    sealed class ManagedPlan(
        Guid planId,
        Guid ownerOperatorId,
        RoomDecisionInput decision,
        string specMarkdown,
        string specSha256,
        ImmutableArray<string> artifactDigests,
        ImmutableArray<EngineeringTaskSpec> tasks,
        string planDigest,
        DateTimeOffset createdUtc)
    {
        public Guid PlanId { get; } = planId;
        public Guid OwnerOperatorId { get; } = ownerOperatorId;
        public long Revision { get; set; } = 1;
        public RoomDecisionInput Decision { get; set; } = decision;
        public string SpecMarkdown { get; set; } = specMarkdown;
        public string SpecSha256 { get; set; } = specSha256;
        public ImmutableArray<string> ArtifactDigests { get; set; } = artifactDigests;
        public ImmutableArray<EngineeringTaskSpec> Tasks { get; set; } = tasks;
        public string PlanDigest { get; set; } = planDigest;
        public EngineeringPlanState State { get; set; } = EngineeringPlanState.Draft;
        public PlanApprovalRecord? Approval { get; set; }
        public Guid? WorktreeLeaseId { get; set; }
        public Guid? WorktreeOperationKey { get; set; }
        public string? QueueEntryId { get; set; }
        public Guid? QueueOperationKey { get; set; }
        public DateTimeOffset? QueuedUtc { get; set; }
        public ImmutableArray<TestEvidenceRecord> TestEvidence { get; set; } = ImmutableArray<TestEvidenceRecord>.Empty;
        public ReviewHandoffRecord? Review { get; set; }
        public int? DraftPrNumber { get; set; }
        public Guid? PrOperationKey { get; set; }
        public string? DraftPrUrl { get; set; }
        public bool QueueingInFlight { get; set; }
        public bool PublishingInFlight { get; set; }
        public bool RollbackInFlight { get; set; }
        public Guid? InFlightOwnerId { get; set; }
        public bool RollbackUnverified { get; set; }
        public string StatusNote { get; set; } = "draft";
        public DateTimeOffset CreatedUtc { get; } = createdUtc;
        public DateTimeOffset UpdatedUtc { get; set; } = createdUtc;
    }
}
