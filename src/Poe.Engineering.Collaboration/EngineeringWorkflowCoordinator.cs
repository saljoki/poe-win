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
/// with operation-identity reconciliation for lost acknowledgements, enforces independently authenticated
/// review provenance bound to exact plan/head evidence, and supports full verified rollback without
/// touching Pipeline.cs or QueueStore.cs.
/// </summary>
public sealed class EngineeringWorkflowCoordinator
{
    public const int MaxTestEvidenceRecords =
        EngineeringFeatureOptions.MaxTasksPerPlanCeiling * EngineeringTaskSpec.MaxVerificationCommands;

    readonly Lock gate = new();
    readonly EngineeringFeatureOptions options;
    readonly IOvernightQueueGateway queueGateway;
    readonly IWorktreeIsolationCoordinator worktreeCoordinator;
    readonly IDraftPrAuthority draftPrAuthority;
    readonly TimeProvider clock;
    readonly Dictionary<Guid, ManagedPlan> plans = [];
    readonly HashSet<Guid> usedApprovalIds = [];

    public bool IsEnabled => options.Enabled;

    public EngineeringWorkflowCoordinator(
        IOvernightQueueGateway queueGateway,
        IWorktreeIsolationCoordinator worktreeCoordinator,
        IDraftPrAuthority draftPrAuthority,
        EngineeringFeatureOptions? options = null,
        TimeProvider? clock = null)
    {
        this.queueGateway = queueGateway ?? throw new ArgumentNullException(nameof(queueGateway));
        this.worktreeCoordinator = worktreeCoordinator ?? throw new ArgumentNullException(nameof(worktreeCoordinator));
        this.draftPrAuthority = draftPrAuthority ?? throw new ArgumentNullException(nameof(draftPrAuthority));
        this.options = options ?? EngineeringFeatureOptions.Default;
        this.options.Validate();
        this.clock = clock ?? TimeProvider.System;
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
        var validatedTasks = ValidateAndCheckTasks(decision.BranchScope, tasks);
        var artifactDigests = decision.ArtifactRefs.IsDefault
            ? ImmutableArray<string>.Empty
            : decision.ArtifactRefs.Select(a => a.Sha256).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToImmutableArray();

        string specMarkdown = RenderBoundedSpecMarkdown(decision, validatedTasks, artifactDigests);
        string specSha = EngineeringValidation.ComputeSha256Hex(specMarkdown);
        string planDigest = EngineeringValidation.ComputePlanDigest(
            decision.ProjectId, decision.RoomId, decision.RoomVersion,
            decision.TurnId, decision.DecisionMessageId, decision.Classification,
            decision.Target, decision.BranchScope, decision.SpecRelativePath,
            specSha, artifactDigests, validatedTasks,
            decision.BuilderActorId, decision.IndependentReviewerId);

        DateTimeOffset now = UtcNow();
        Guid planId = Guid.NewGuid();
        var plan = new ManagedPlan(
            planId,
            caller.ActorId,
            decision,
            specMarkdown,
            specSha,
            artifactDigests,
            validatedTasks,
            planDigest,
            now);

        lock (gate)
        {
            RequireEnabled();
            plans.Add(planId, plan);
            return ToSnapshot(plan);
        }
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
        var validatedTasks = ValidateAndCheckTasks(updatedDecision.BranchScope, updatedTasks);
        var artifactDigests = updatedDecision.ArtifactRefs.IsDefault
            ? ImmutableArray<string>.Empty
            : updatedDecision.ArtifactRefs.Select(a => a.Sha256).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToImmutableArray();

        string specMarkdown = RenderBoundedSpecMarkdown(updatedDecision, validatedTasks, artifactDigests);
        string specSha = EngineeringValidation.ComputeSha256Hex(specMarkdown);
        string planDigest = EngineeringValidation.ComputePlanDigest(
            updatedDecision.ProjectId, updatedDecision.RoomId, updatedDecision.RoomVersion,
            updatedDecision.TurnId, updatedDecision.DecisionMessageId, updatedDecision.Classification,
            updatedDecision.Target, updatedDecision.BranchScope, updatedDecision.SpecRelativePath,
            specSha, artifactDigests, validatedTasks,
            updatedDecision.BuilderActorId, updatedDecision.IndependentReviewerId);

        lock (gate)
        {
            RequireEnabled();
            var plan = RequireOwnedPlanLocked(caller, planId);
            if (IsInFlight(plan) || plan.RollbackUnverified || HasExternalResources(plan))
                throw new ContractException(ErrorCode.InvalidState);
            if (plan.Revision != expectedRevision)
                throw new ContractException(ErrorCode.StaleRevision);
            if (plan.State is not (EngineeringPlanState.Draft or EngineeringPlanState.Approved))
                throw new ContractException(ErrorCode.InvalidState);

            plan.Decision = updatedDecision;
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
        }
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

        lock (gate)
        {
            RequireEnabled();
            var plan = RequireOwnedPlanLocked(caller, approval.PlanId);
            if (IsInFlight(plan) || plan.RollbackUnverified || HasExternalResources(plan))
                throw new ContractException(ErrorCode.InvalidState);
            if (plan.State != EngineeringPlanState.Draft)
                throw new ContractException(ErrorCode.InvalidState);
            if (plan.Revision != approval.PlanRevision)
                throw new ContractException(ErrorCode.StaleRevision);
            if (usedApprovalIds.Contains(approval.ApprovalId))
                throw new ContractException(ErrorCode.Conflict);

            if (!FixedTimeEquals(approval.ExactPlanDigest, plan.PlanDigest) ||
                !FixedTimeEquals(approval.ExactSpecSha256, plan.SpecSha256) ||
                !approval.ExactArtifactDigests.Order(StringComparer.Ordinal).SequenceEqual(plan.ArtifactDigests, StringComparer.Ordinal))
                throw new ContractException(ErrorCode.Denied);

            usedApprovalIds.Add(approval.ApprovalId);
            plan.Approval = approval;
            plan.State = EngineeringPlanState.Approved;
            plan.Revision++;
            plan.UpdatedUtc = now;
            plan.StatusNote = "approved";
            return ToSnapshot(plan);
        }
    }

    public EngineeringPlanSnapshot RejectPlan(Caller caller, Guid planId, long expectedRevision, string reason)
    {
        RequireEnabled();
        EngineeringValidation.ValidateOperator(caller);
        if (planId == Guid.Empty || expectedRevision < 1)
            throw new ContractException(ErrorCode.InvalidInput);
        EngineeringValidation.ValidateSafeText(reason, 512);

        lock (gate)
        {
            RequireEnabled();
            var plan = RequireOwnedPlanLocked(caller, planId);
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
        }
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

        ManagedPlan plan;
        Guid worktreeOpKey = Guid.NewGuid();
        WorktreeLeaseRequest wtReq;

        lock (gate)
        {
            RequireEnabled();
            cancellation.ThrowIfCancellationRequested();
            plan = RequireOwnedPlanLocked(caller, planId);
            if (IsInFlight(plan) || plan.RollbackUnverified || HasExternalResources(plan))
                throw new ContractException(ErrorCode.InvalidState);
            if (plan.Revision != expectedRevision)
                throw new ContractException(ErrorCode.StaleRevision);
            if (plan.State != EngineeringPlanState.Approved || plan.Approval is null)
                throw new ContractException(ErrorCode.InvalidState);
            if (!IsApprovalLiveAndMatchingLocked(plan, UtcNow()))
                throw new ContractException(ErrorCode.Denied);

            int activeCount = plans.Values.Count(HoldsIsolationReservation);
            if (activeCount >= options.MaxConcurrentPlans)
                throw new ContractException(ErrorCode.HostBusy);

            foreach (var other in plans.Values)
            {
                if (other.PlanId == plan.PlanId || !HoldsIsolationReservation(other))
                    continue;
                if (!string.Equals(other.Decision.Target.FullName, plan.Decision.Target.FullName, StringComparison.OrdinalIgnoreCase))
                    continue;
                // Git ref hierarchy conflict (feature/a vs feature/a and feature/a vs feature/a/b).
                if (EngineeringValidation.BranchesConflict(other.Decision.BranchScope.BranchName, plan.Decision.BranchScope.BranchName))
                    throw new ContractException(ErrorCode.Conflict);
                // Effective reserved paths include BOTH AllowedPathPrefixes and SpecRelativePath in both directions.
                if (HasReservedPathConflict(other, plan))
                    throw new ContractException(ErrorCode.Conflict);
            }

            // Retain the worktree operation identity BEFORE invoking the external authority so lost acks can be reconciled.
            plan.QueueingInFlight = true;
            plan.PendingWorktreeKey = worktreeOpKey;
            plan.Revision++;
            plan.UpdatedUtc = UtcNow();

            wtReq = new WorktreeLeaseRequest(
                worktreeOpKey,
                plan.PlanId,
                plan.Decision.Target,
                plan.Decision.BranchScope.BranchName,
                plan.Decision.BranchScope.AllowedPathPrefixes);
        }

        WorktreeLease? lease = null;
        OvernightQueueReceipt? receipt = null;
        bool enqueueDispatched = false;
        try
        {
            lease = await worktreeCoordinator.AcquireWorktreeAsync(wtReq, cancellation);
            if (lease is null ||
                lease.LeaseId == Guid.Empty ||
                string.IsNullOrWhiteSpace(lease.IsolatedWorktreePath) ||
                !string.Equals(lease.BranchName, wtReq.BranchName, StringComparison.Ordinal))
                throw new ContractException(ErrorCode.Denied);

            // Re-check cancellation, feature gate, and approval expiry/digests IMMEDIATELY before enqueue.
            cancellation.ThrowIfCancellationRequested();

            OvernightQueueRequest qReq;
            lock (gate)
            {
                RequireEnabled();
                if (!IsApprovalLiveAndMatchingLocked(plan, UtcNow()))
                    throw new ContractException(ErrorCode.Denied);

                // Retain validated lease identity and queue operation identity BEFORE invoking the queue authority.
                plan.WorktreeLeaseId = lease.LeaseId;
                plan.PendingWorktreeKey = null;
                plan.PendingQueueKey = idempotencyKey;

                qReq = new OvernightQueueRequest(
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
            }

            enqueueDispatched = true;
            receipt = await queueGateway.EnqueueSpecAsync(qReq, cancellation);
            if (receipt is null ||
                string.IsNullOrWhiteSpace(receipt.QueueEntryId) ||
                !FixedTimeEquals(receipt.SpecSha256, qReq.SpecSha256) ||
                !FixedTimeEquals(receipt.PlanDigest, qReq.PlanDigest))
                throw new InvalidOperationException("Queue receipt digest mismatch.");

            cancellation.ThrowIfCancellationRequested();

            lock (gate)
            {
                DateTimeOffset now = UtcNow();
                plan.QueueingInFlight = false;
                plan.WorktreeLeaseId = lease.LeaseId;
                plan.PendingWorktreeKey = null;
                plan.QueueEntryId = receipt.QueueEntryId;
                plan.PendingQueueKey = null;
                plan.QueuedUtc = now;
                plan.State = EngineeringPlanState.Queued;
                plan.Revision++;
                plan.UpdatedUtc = now;
                plan.StatusNote = "queued";
                return ToSnapshot(plan);
            }
        }
        catch (Exception ex)
        {
            var (queueClean, unverifiedQueueEntry, unverifiedQueueKey) =
                await ReconcileAndWithdrawQueueAsync(receipt?.QueueEntryId, enqueueDispatched ? idempotencyKey : null, "queue.failed_rollback");

            Guid? knownLeaseId = lease is not null && lease.LeaseId != Guid.Empty ? lease.LeaseId : null;
            var (worktreeClean, unverifiedLease, unverifiedWorktreeKey) =
                await ReconcileAndReleaseWorktreeAsync(knownLeaseId, worktreeOpKey, "queue.failed_rollback");

            lock (gate)
            {
                plan.QueueingInFlight = false;
                plan.QueueEntryId = unverifiedQueueEntry;
                plan.PendingQueueKey = unverifiedQueueKey;
                plan.WorktreeLeaseId = unverifiedLease;
                plan.PendingWorktreeKey = unverifiedWorktreeKey;
                plan.RollbackUnverified = !queueClean || !worktreeClean;
                plan.StatusNote = plan.RollbackUnverified ? "queue.failed_cleanup_unverified" : "queue.failed";
                plan.Revision++;
                plan.UpdatedUtc = UtcNow();
            }

            if (ex is ContractException or OperationCanceledException) throw;
            throw new ContractException(ErrorCode.Unavailable);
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

        // All evidence records in one verification submission must bind to the exact same head SHA.
        string batchHeadSha = testEvidence[0].HeadSha;
        if (testEvidence.Any(t => !string.Equals(t.HeadSha, batchHeadSha, StringComparison.Ordinal)))
            throw new ContractException(ErrorCode.InvalidInput);

        lock (gate)
        {
            RequireEnabled();
            var plan = RequireOwnedPlanLocked(caller, planId);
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
            // New head evidence invalidates any prior review pinned to a different head SHA.
            if (plan.Review is not null && !string.Equals(plan.Review.ReviewedHeadSha, batchHeadSha, StringComparison.Ordinal))
                plan.Review = null;

            plan.Revision++;
            plan.UpdatedUtc = now;
            EvaluateReadinessLocked(plan);
            return ToSnapshot(plan);
        }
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

        lock (gate)
        {
            RequireEnabled();
            if (!plans.TryGetValue(planId, out var plan))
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
            EvaluateReadinessLocked(plan);
            return ToSnapshot(plan);
        }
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

        ManagedPlan plan;
        DraftPrPublishRequest pubReq;

        lock (gate)
        {
            RequireEnabled();
            cancellation.ThrowIfCancellationRequested();
            plan = RequireOwnedPlanLocked(caller, planId);
            if (IsInFlight(plan) || plan.RollbackUnverified || plan.PendingPrKey is not null || plan.DraftPrNumber is not null)
                throw new ContractException(ErrorCode.InvalidState);
            if (plan.Revision != expectedRevision)
                throw new ContractException(ErrorCode.StaleRevision);
            if (plan.State != EngineeringPlanState.ReadyForDraftPr ||
                plan.Approval is null ||
                plan.Review is null ||
                !plan.Review.Approved ||
                plan.QueuedUtc is not DateTimeOffset queuedUtc)
                throw new ContractException(ErrorCode.InvalidState);

            if (plan.Review.PlanId != plan.PlanId ||
                !FixedTimeEquals(plan.Review.PlanDigest, plan.PlanDigest) ||
                plan.Review.ReviewerActorId != plan.Decision.IndependentReviewerId ||
                plan.Review.ReviewerActorId == plan.Decision.BuilderActorId)
                throw new ContractException(ErrorCode.Denied);

            if (!string.Equals(headSha, plan.Review.ReviewedHeadSha, StringComparison.Ordinal))
                throw new ContractException(ErrorCode.StaleRevision);

            if (!HasCompletePassingEvidenceForHeadLocked(plan, headSha, queuedUtc))
                throw new ContractException(ErrorCode.StaleRevision);

            if (!FixedTimeEquals(plan.Approval.ExactPlanDigest, plan.PlanDigest) ||
                !FixedTimeEquals(plan.Approval.ExactSpecSha256, plan.SpecSha256) ||
                !plan.Approval.ExactArtifactDigests.Order(StringComparer.Ordinal).SequenceEqual(plan.ArtifactDigests, StringComparer.Ordinal))
                throw new ContractException(ErrorCode.Denied);

            // Retain PR publish operation identity BEFORE calling the external PR authority.
            plan.PublishingInFlight = true;
            plan.PendingPrKey = idempotencyKey;
            plan.Revision++;
            plan.UpdatedUtc = UtcNow();

            pubReq = new DraftPrPublishRequest(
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
        }

        DraftPrReceipt? receipt = null;
        try
        {
            receipt = await draftPrAuthority.PublishDraftPrAsync(pubReq, cancellation);
            if (receipt is null ||
                !receipt.IsDraft ||
                receipt.PullRequestNumber < 1 ||
                !EngineeringValidation.IsValidGitHubPullUrl(pubReq.Target, receipt.PullRequestNumber, receipt.Url))
                throw new ContractException(ErrorCode.Denied);

            cancellation.ThrowIfCancellationRequested();

            lock (gate)
            {
                plan.PublishingInFlight = false;
                plan.PendingPrKey = null;
                plan.DraftPrNumber = receipt.PullRequestNumber;
                plan.DraftPrUrl = receipt.Url;
                plan.State = EngineeringPlanState.PublishedDraftPr;
                plan.Revision++;
                plan.UpdatedUtc = UtcNow();
                plan.StatusNote = "published_draft_pr";
                return ToSnapshot(plan);
            }
        }
        catch (Exception ex)
        {
            int? knownPr = receipt is not null && receipt.PullRequestNumber >= 1 ? receipt.PullRequestNumber : null;
            var (prClean, unverifiedPr, unverifiedPrKey) =
                await ReconcileAndClosePrAsync(pubReq.Target, knownPr, idempotencyKey, "publish.invalid_or_lost_ack");

            lock (gate)
            {
                plan.PublishingInFlight = false;
                plan.DraftPrNumber = unverifiedPr;
                plan.PendingPrKey = unverifiedPrKey;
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
            }
            if (ex is ContractException or OperationCanceledException) throw;
            throw new ContractException(ErrorCode.Unavailable);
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

        ManagedPlan plan;
        string? queueEntryId;
        Guid? pendingQueueKey;
        Guid? leaseId;
        Guid? pendingWorktreeKey;
        int? prNumber;
        Guid? pendingPrKey;
        RepositoryTarget target;

        lock (gate)
        {
            RequireEnabled();
            cancellation.ThrowIfCancellationRequested();
            plan = RequireOwnedPlanLocked(caller, planId);
            if (IsInFlight(plan))
                throw new ContractException(ErrorCode.InvalidState);
            if (plan.Revision != expectedRevision)
                throw new ContractException(ErrorCode.StaleRevision);
            if (plan.State == EngineeringPlanState.Rejected)
                throw new ContractException(ErrorCode.InvalidState);
            if (plan.State == EngineeringPlanState.RolledBack && !plan.RollbackUnverified && !HasExternalResources(plan))
                return ToSnapshot(plan);

            plan.RollbackInFlight = true;
            plan.Revision++;
            plan.UpdatedUtc = UtcNow();

            queueEntryId = plan.QueueEntryId;
            pendingQueueKey = plan.PendingQueueKey;
            leaseId = plan.WorktreeLeaseId;
            pendingWorktreeKey = plan.PendingWorktreeKey;
            prNumber = plan.DraftPrNumber;
            pendingPrKey = plan.PendingPrKey;
            target = plan.Decision.Target;
        }

        bool allVerified = true;
        try
        {
            if (prNumber is not null || pendingPrKey is not null)
            {
                var (prClean, remPr, remPrKey) = await ReconcileAndClosePrAsync(target, prNumber, pendingPrKey, reason);
                lock (gate)
                {
                    plan.DraftPrNumber = remPr;
                    plan.PendingPrKey = remPrKey;
                    if (prClean) plan.DraftPrUrl = null;
                }
                if (!prClean) allVerified = false;
            }

            if (queueEntryId is not null || pendingQueueKey is not null)
            {
                var (qClean, remQueue, remQueueKey) = await ReconcileAndWithdrawQueueAsync(queueEntryId, pendingQueueKey, reason);
                lock (gate)
                {
                    plan.QueueEntryId = remQueue;
                    plan.PendingQueueKey = remQueueKey;
                }
                if (!qClean) allVerified = false;
            }

            if (leaseId is not null || pendingWorktreeKey is not null)
            {
                var (wtClean, remLease, remWtKey) = await ReconcileAndReleaseWorktreeAsync(leaseId, pendingWorktreeKey, reason);
                lock (gate)
                {
                    plan.WorktreeLeaseId = remLease;
                    plan.PendingWorktreeKey = remWtKey;
                }
                if (!wtClean) allVerified = false;
            }
        }
        finally
        {
            lock (gate)
            {
                plan.RollbackInFlight = false;
                plan.Approval = null;
                plan.State = EngineeringPlanState.RolledBack;
                plan.RollbackUnverified = !allVerified || HasExternalResources(plan);
                plan.Revision++;
                plan.UpdatedUtc = UtcNow();
                plan.StatusNote = !plan.RollbackUnverified ? $"rolled_back: {reason.Trim()}" : "rollback.cleanup_unverified";
            }
        }

        lock (gate) return ToSnapshot(plan);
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
            if (!plans.TryGetValue(planId, out var plan)) return null;
            if (plan.OwnerOperatorId != caller.ActorId && plan.Decision.IndependentReviewerId != caller.ActorId)
                throw new ContractException(ErrorCode.Denied);
            return ToSnapshot(plan);
        }
    }

    async Task<(bool Clean, string? RemainingEntryId, Guid? RemainingPendingKey)> ReconcileAndWithdrawQueueAsync(
        string? knownEntryId,
        Guid? pendingKey,
        string reason)
    {
        string? entryId = knownEntryId;
        if (string.IsNullOrWhiteSpace(entryId))
        {
            if (pendingKey is not Guid key)
                return (true, null, null);

            OvernightQueueReceipt? found;
            try { found = await queueGateway.LookupEnqueuedSpecAsync(key, CancellationToken.None); }
            catch { return (false, null, key); }

            if (found is null)
                return (true, null, null);
            if (string.IsNullOrWhiteSpace(found.QueueEntryId))
                return (false, null, key);

            entryId = found.QueueEntryId;
        }

        bool withdrawn;
        try { withdrawn = await queueGateway.WithdrawSpecAsync(entryId, reason, CancellationToken.None); }
        catch { withdrawn = false; }

        return withdrawn ? (true, null, null) : (false, entryId, null);
    }

    async Task<(bool Clean, Guid? RemainingLeaseId, Guid? RemainingPendingKey)> ReconcileAndReleaseWorktreeAsync(
        Guid? knownLeaseId,
        Guid? pendingKey,
        string reason)
    {
        Guid? leaseId = knownLeaseId is Guid lid && lid != Guid.Empty ? lid : null;
        if (leaseId is null)
        {
            if (pendingKey is not Guid key)
                return (true, null, null);

            WorktreeLease? found;
            try { found = await worktreeCoordinator.LookupWorktreeAsync(key, CancellationToken.None); }
            catch { return (false, null, key); }

            if (found is null)
                return (true, null, null);
            if (found.LeaseId == Guid.Empty)
                return (false, null, key);

            leaseId = found.LeaseId;
        }

        bool released;
        try { released = await worktreeCoordinator.ReleaseWorktreeAsync(leaseId.Value, reason, CancellationToken.None); }
        catch { released = false; }

        return released ? (true, null, null) : (false, leaseId.Value, null);
    }

    async Task<(bool Clean, int? RemainingPrNumber, Guid? RemainingPendingKey)> ReconcileAndClosePrAsync(
        RepositoryTarget target,
        int? knownPrNumber,
        Guid? pendingKey,
        string reason)
    {
        int? prNum = knownPrNumber is >= 1 ? knownPrNumber : null;
        if (prNum is null)
        {
            if (pendingKey is not Guid key)
                return (true, null, null);

            DraftPrReceipt? found;
            try { found = await draftPrAuthority.LookupDraftPrAsync(key, CancellationToken.None); }
            catch { return (false, null, key); }

            if (found is null)
                return (true, null, null);
            if (found.PullRequestNumber < 1)
                return (false, null, key);

            prNum = found.PullRequestNumber;
        }

        bool closed;
        try { closed = await draftPrAuthority.CloseDraftPrAsync(target, prNum.Value, reason, CancellationToken.None); }
        catch { closed = false; }

        return closed ? (true, null, null) : (false, prNum.Value, null);
    }

    static bool IsApprovalLiveAndMatchingLocked(ManagedPlan plan, DateTimeOffset nowUtc) =>
        plan.Approval is not null &&
        plan.Approval.ExpiresUtc > nowUtc &&
        FixedTimeEquals(plan.Approval.ExactPlanDigest, plan.PlanDigest) &&
        FixedTimeEquals(plan.Approval.ExactSpecSha256, plan.SpecSha256) &&
        plan.Approval.ExactArtifactDigests.Order(StringComparer.Ordinal).SequenceEqual(plan.ArtifactDigests, StringComparer.Ordinal);

    static void EvaluateReadinessLocked(ManagedPlan plan)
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
        if (!HasCompletePassingEvidenceForHeadLocked(plan, evidenceHeadSha, queuedUtc))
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

    static bool HasCompletePassingEvidenceForHeadLocked(ManagedPlan plan, string headSha, DateTimeOffset queuedUtc)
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
        p.PendingWorktreeKey is not null ||
        p.QueueEntryId is not null ||
        p.PendingQueueKey is not null ||
        p.DraftPrNumber is not null ||
        p.PendingPrKey is not null;

    static bool HoldsIsolationReservation(ManagedPlan p) =>
        IsInFlight(p) ||
        p.RollbackUnverified ||
        HasExternalResources(p) ||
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
        sb.AppendLine(decision.Summary.Trim());
        sb.AppendLine();
        sb.AppendLine("## Independent Tasks");
        foreach (var t in tasks)
        {
            sb.AppendLine($"### {t.Title.Trim()} (`{t.TaskId:D}`)");
            sb.AppendLine(t.Objective.Trim());
            sb.AppendLine($"- Paths: {string.Join(", ", t.AllowedPathPrefixes.Select(p => $"`{EngineeringValidation.NormalizePrefix(p)}`"))}");
            sb.AppendLine($"- Verify: {string.Join("; ", t.VerificationCommands.Select(c => $"`{c.Trim()}`"))}");
        }
        string markdown = sb.ToString();
        if (EngineeringValidation.GetUtf8ByteCount(markdown) > EngineeringValidation.MaxSpecMarkdownBytes)
            throw new ContractException(ErrorCode.TooLarge);
        return markdown;
    }

    ManagedPlan RequireOwnedPlanLocked(Caller caller, Guid planId)
    {
        if (!plans.TryGetValue(planId, out var plan))
            throw new ContractException(ErrorCode.NotFound);
        if (plan.OwnerOperatorId != caller.ActorId)
            throw new ContractException(ErrorCode.Denied);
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
        public Guid? PendingWorktreeKey { get; set; }
        public string? QueueEntryId { get; set; }
        public Guid? PendingQueueKey { get; set; }
        public DateTimeOffset? QueuedUtc { get; set; }
        public ImmutableArray<TestEvidenceRecord> TestEvidence { get; set; } = ImmutableArray<TestEvidenceRecord>.Empty;
        public ReviewHandoffRecord? Review { get; set; }
        public int? DraftPrNumber { get; set; }
        public Guid? PendingPrKey { get; set; }
        public string? DraftPrUrl { get; set; }
        public bool QueueingInFlight { get; set; }
        public bool PublishingInFlight { get; set; }
        public bool RollbackInFlight { get; set; }
        public bool RollbackUnverified { get; set; }
        public string StatusNote { get; set; } = "draft";
        public DateTimeOffset CreatedUtc { get; } = createdUtc;
        public DateTimeOffset UpdatedUtc { get; set; } = createdUtc;
    }
}
