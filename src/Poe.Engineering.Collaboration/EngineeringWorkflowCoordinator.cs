using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using Poe.Contracts;

namespace Poe.Engineering.Collaboration;

/// <summary>
/// C23 collaborative engineering workflow coordinator.
/// Translates approved Room decisions into bounded, digest-pinned engineering specs and disjoint tasks,
/// enforces exact operator plan/spec/artifact digest approval, isolates branch/spec/path-prefix conflicts,
/// delegates overnight queueing, worktree isolation, and draft-only PR publication through narrow seams,
/// and supports full verified rollback without touching Pipeline.cs or QueueStore.cs.
/// </summary>
public sealed class EngineeringWorkflowCoordinator
{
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
        WorktreeLeaseRequest wtReq;
        OvernightQueueRequest qReq;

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
            if (plan.Approval.ExpiresUtc <= UtcNow() ||
                !FixedTimeEquals(plan.Approval.ExactPlanDigest, plan.PlanDigest) ||
                !FixedTimeEquals(plan.Approval.ExactSpecSha256, plan.SpecSha256) ||
                !plan.Approval.ExactArtifactDigests.Order(StringComparer.Ordinal).SequenceEqual(plan.ArtifactDigests, StringComparer.Ordinal))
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
                if (string.Equals(other.Decision.BranchScope.BranchName, plan.Decision.BranchScope.BranchName, StringComparison.OrdinalIgnoreCase))
                    throw new ContractException(ErrorCode.Conflict);
                if (string.Equals(other.Decision.SpecRelativePath, plan.Decision.SpecRelativePath, StringComparison.OrdinalIgnoreCase))
                    throw new ContractException(ErrorCode.Conflict);
                if (HasPathConflict(other.Decision.BranchScope.AllowedPathPrefixes, plan.Decision.BranchScope.AllowedPathPrefixes))
                    throw new ContractException(ErrorCode.Conflict);
            }

            plan.QueueingInFlight = true;
            plan.Revision++;
            plan.UpdatedUtc = UtcNow();

            wtReq = new WorktreeLeaseRequest(plan.PlanId, plan.Decision.Target, plan.Decision.BranchScope.BranchName, plan.Decision.BranchScope.AllowedPathPrefixes);
            qReq = new OvernightQueueRequest(
                idempotencyKey, plan.PlanId, plan.Decision.Target.Owner, plan.Decision.Target.Repo,
                plan.Decision.SpecRelativePath, plan.SpecSha256, plan.PlanDigest,
                plan.Decision.BranchScope.BranchName, plan.SpecMarkdown);
        }

        WorktreeLease? lease = null;
        OvernightQueueReceipt? receipt = null;
        try
        {
            lease = await worktreeCoordinator.AcquireWorktreeAsync(wtReq, cancellation);
            if (lease is null || lease.LeaseId == Guid.Empty)
                throw new InvalidOperationException("Invalid worktree lease.");

            receipt = await queueGateway.EnqueueSpecAsync(qReq, cancellation);
            if (receipt is null ||
                string.IsNullOrWhiteSpace(receipt.QueueEntryId) ||
                !FixedTimeEquals(receipt.SpecSha256, qReq.SpecSha256) ||
                !FixedTimeEquals(receipt.PlanDigest, qReq.PlanDigest))
                throw new InvalidOperationException("Queue receipt digest mismatch.");

            cancellation.ThrowIfCancellationRequested();

            lock (gate)
            {
                plan.QueueingInFlight = false;
                plan.WorktreeLeaseId = lease.LeaseId;
                plan.QueueEntryId = receipt.QueueEntryId;
                plan.State = EngineeringPlanState.Queued;
                plan.Revision++;
                plan.UpdatedUtc = UtcNow();
                plan.StatusNote = "queued";
                return ToSnapshot(plan);
            }
        }
        catch (Exception ex)
        {
            bool queueClean = true;
            string? unverifiedQueueEntry = null;
            if (!string.IsNullOrWhiteSpace(receipt?.QueueEntryId))
            {
                try { queueClean = await queueGateway.WithdrawSpecAsync(receipt.QueueEntryId, "queue.failed_rollback", CancellationToken.None); }
                catch { queueClean = false; }
                if (!queueClean) unverifiedQueueEntry = receipt.QueueEntryId;
            }

            bool worktreeClean = true;
            Guid? unverifiedLease = null;
            if (lease is not null && lease.LeaseId != Guid.Empty)
            {
                try { worktreeClean = await worktreeCoordinator.ReleaseWorktreeAsync(lease.LeaseId, "queue.failed_rollback", CancellationToken.None); }
                catch { worktreeClean = false; }
                if (!worktreeClean) unverifiedLease = lease.LeaseId;
            }

            lock (gate)
            {
                plan.QueueingInFlight = false;
                plan.QueueEntryId = unverifiedQueueEntry;
                plan.WorktreeLeaseId = unverifiedLease;
                plan.RollbackUnverified = !queueClean || !worktreeClean;
                plan.StatusNote = plan.RollbackUnverified ? "queue.failed_cleanup_unverified" : "queue.failed";
                plan.Revision++;
                plan.UpdatedUtc = UtcNow();
            }

            if (ex is ContractException or OperationCanceledException) throw;
            throw new ContractException(ErrorCode.Unavailable);
        }
    }

    public EngineeringPlanSnapshot RecordVerificationAndReview(
        Caller caller,
        Guid planId,
        long expectedRevision,
        ImmutableArray<TestEvidenceRecord> testEvidence,
        ReviewHandoffRecord review)
    {
        RequireEnabled();
        EngineeringValidation.ValidateOperator(caller);
        if (planId == Guid.Empty || expectedRevision < 1 || testEvidence.IsDefaultOrEmpty || testEvidence.Length > 32 || review is null)
            throw new ContractException(ErrorCode.InvalidInput);

        foreach (var t in testEvidence)
        {
            if (t is null) throw new ContractException(ErrorCode.InvalidInput);
            t.Validate();
        }
        review.Validate();

        lock (gate)
        {
            RequireEnabled();
            var plan = RequireOwnedPlanLocked(caller, planId);
            if (IsInFlight(plan) || plan.RollbackUnverified)
                throw new ContractException(ErrorCode.InvalidState);
            if (plan.Revision != expectedRevision)
                throw new ContractException(ErrorCode.StaleRevision);
            if (plan.State != EngineeringPlanState.Queued)
                throw new ContractException(ErrorCode.InvalidState);

            if (review.ReviewerActorId != plan.Decision.IndependentReviewerId ||
                review.ReviewerActorId == plan.Decision.BuilderActorId)
                throw new ContractException(ErrorCode.Denied);

            plan.TestEvidence = testEvidence;
            plan.Review = review;
            plan.Revision++;
            plan.UpdatedUtc = UtcNow();

            bool allTestsPassed = testEvidence.All(t => t.Passed && t.ExitCode == 0);
            var passedCommands = testEvidence
                .Where(t => t.Passed && t.ExitCode == 0)
                .Select(t => t.Command.Trim())
                .ToHashSet(StringComparer.Ordinal);
            bool requiredCommandsCovered = plan.Tasks
                .SelectMany(t => t.VerificationCommands)
                .All(cmd => passedCommands.Contains(cmd.Trim()));

            if (!allTestsPassed || !requiredCommandsCovered || !review.Approved)
            {
                plan.StatusNote = !allTestsPassed
                    ? "verification.tests_failed"
                    : !requiredCommandsCovered
                        ? "verification.required_commands_missing"
                        : "review.changes_requested";
                return ToSnapshot(plan);
            }

            plan.State = EngineeringPlanState.ReadyForDraftPr;
            plan.StatusNote = "ready_for_draft_pr";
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
            if (IsInFlight(plan) || plan.RollbackUnverified)
                throw new ContractException(ErrorCode.InvalidState);
            if (plan.Revision != expectedRevision)
                throw new ContractException(ErrorCode.StaleRevision);
            if (plan.State != EngineeringPlanState.ReadyForDraftPr ||
                plan.Approval is null ||
                plan.Review is null ||
                !plan.Review.Approved ||
                plan.TestEvidence.IsDefaultOrEmpty ||
                !plan.TestEvidence.All(t => t.Passed && t.ExitCode == 0))
                throw new ContractException(ErrorCode.InvalidState);

            if (!string.Equals(headSha, plan.Review.ReviewedHeadSha, StringComparison.Ordinal))
                throw new ContractException(ErrorCode.StaleRevision);
            if (!FixedTimeEquals(plan.Approval.ExactPlanDigest, plan.PlanDigest) ||
                !FixedTimeEquals(plan.Approval.ExactSpecSha256, plan.SpecSha256) ||
                !plan.Approval.ExactArtifactDigests.Order(StringComparer.Ordinal).SequenceEqual(plan.ArtifactDigests, StringComparer.Ordinal))
                throw new ContractException(ErrorCode.Denied);

            plan.PublishingInFlight = true;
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
            bool prClean = true;
            int? unverifiedPr = null;
            if (receipt is not null && receipt.PullRequestNumber >= 1)
            {
                try { prClean = await draftPrAuthority.CloseDraftPrAsync(pubReq.Target, receipt.PullRequestNumber, "publish.invalid_or_cancelled", CancellationToken.None); }
                catch { prClean = false; }
                if (!prClean) unverifiedPr = receipt.PullRequestNumber;
            }

            lock (gate)
            {
                plan.PublishingInFlight = false;
                if (unverifiedPr is not null)
                {
                    plan.DraftPrNumber = unverifiedPr;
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
        Guid? leaseId;
        int? prNumber;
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
            if (plan.State == EngineeringPlanState.RolledBack && !plan.RollbackUnverified)
                return ToSnapshot(plan);

            plan.RollbackInFlight = true;
            plan.Revision++;
            plan.UpdatedUtc = UtcNow();

            queueEntryId = plan.QueueEntryId;
            leaseId = plan.WorktreeLeaseId;
            prNumber = plan.DraftPrNumber;
            target = plan.Decision.Target;
        }

        bool allVerified = true;
        try
        {
            if (prNumber is int num)
            {
                bool closed = false;
                try { closed = await draftPrAuthority.CloseDraftPrAsync(target, num, reason, CancellationToken.None); }
                catch { closed = false; }
                if (closed)
                {
                    lock (gate)
                    {
                        plan.DraftPrNumber = null;
                        plan.DraftPrUrl = null;
                    }
                }
                else allVerified = false;
            }

            if (queueEntryId is not null)
            {
                bool withdrawn = false;
                try { withdrawn = await queueGateway.WithdrawSpecAsync(queueEntryId, reason, CancellationToken.None); }
                catch { withdrawn = false; }
                if (withdrawn) lock (gate) plan.QueueEntryId = null;
                else allVerified = false;
            }

            if (leaseId is Guid id)
            {
                bool released = false;
                try { released = await worktreeCoordinator.ReleaseWorktreeAsync(id, reason, CancellationToken.None); }
                catch { released = false; }
                if (released) lock (gate) plan.WorktreeLeaseId = null;
                else allVerified = false;
            }
        }
        finally
        {
            lock (gate)
            {
                plan.RollbackInFlight = false;
                plan.Approval = null;
                plan.State = EngineeringPlanState.RolledBack;
                plan.RollbackUnverified = !allVerified;
                plan.Revision++;
                plan.UpdatedUtc = UtcNow();
                plan.StatusNote = allVerified ? $"rolled_back: {reason.Trim()}" : "rollback.cleanup_unverified";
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
            if (plan.OwnerOperatorId != caller.ActorId) throw new ContractException(ErrorCode.Denied);
            return ToSnapshot(plan);
        }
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
        p.WorktreeLeaseId is not null || p.QueueEntryId is not null || p.DraftPrNumber is not null;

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
        public string? QueueEntryId { get; set; }
        public Guid? WorktreeLeaseId { get; set; }
        public ImmutableArray<TestEvidenceRecord> TestEvidence { get; set; }
        public ReviewHandoffRecord? Review { get; set; }
        public int? DraftPrNumber { get; set; }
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
