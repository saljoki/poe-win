# Collaborative Engineering Workflow and Protected Overnight Handoff (C23)

This document describes the C23 collaborative engineering workflow (`src/Poe.Engineering.Collaboration`) for Poe for Windows (`#122`).

## 1. Architecture & Legacy Isolation

- **Disabled by default:** `EngineeringFeatureOptions.Default` sets `Enabled = false` and `AllowDraftPrPublication = false` (contradictory `Enabled == false && AllowDraftPrPublication == true` is rejected). When disabled, all operations fail closed with `ContractException(ErrorCode.Denied)` and make zero calls to the overnight queue, worktree coordinator, or PR authority.
- **No direct writes to legacy `Pipeline.cs` or `QueueStore.cs`:** C23 operates exclusively through three narrow, reviewed seams (`IOvernightQueueGateway`, `IWorktreeIsolationCoordinator`, `IDraftPrAuthority`) that C27 wires at host composition time. `EngineeringValidation.ValidateRelativePathPrefix` strictly validates every path segment (rejecting `.`, `..`, `.git`, leading/trailing whitespace, wildcards, Windows NTFS trailing dots/spaces, absolute paths, and `myAko`) and refuses any path overlapping `src/PoeWin/Pipeline.cs`, `src/PoeWin/QueueStore.cs`, or enclosing directories.
- **Strict repository and governance boundaries:** `RepositoryTarget` unconditionally refuses `saljoki/poe` and any `myAko` target without separate governance. Auto-merge and automated deployment (`RequestAutoMergeOrDeploy`) are unconditionally denied; publication is strictly draft PR only (`IsDraft = true, AutoMerge = false, Deploy = false`) with exact GitHub PR URL validation (`https://github.com/{owner}/{repo}/pull/{number}`) and automatic close on invalid receipts.

## 2. Workflow & Verification Gates

1. **Room Decision -> Bounded Plan (`TranslateRoomDecisionToPlan`):**
   - Validates `RoomDecisionInput` (non-empty scope/version, git-safe branch prefix `poe/*` or `feature/*`, `specs/.../*.md` spec path, `BuilderActorId != IndependentReviewerId`, single-line titles/commands without backticks, credential screening across tokens, prefixed env vars, standalone Bearer tokens, and URL credentials).
   - Verifies every independent task stays strictly within the plan's `BranchScope.AllowedPathPrefixes` and has disjoint non-overlapping write paths against sibling tasks.
   - Enforces consistent command/evidence ceilings (`MaxTasksPerPlan <= 16`, `MaxVerificationCommands <= 8` per task, `MaxTestEvidenceRecords = 128`) so any accepted plan can submit complete verification evidence and publish.
   - Renders bounded spec markdown (32 KiB UTF-8 hard cap) and pins `SpecSha256`, sorted C30 `ArtifactDigests`, and canonical `PlanDigest` (covering project, room, version, turn, decision message, classification, target, branch, paths, spec SHA, artifact digests, tasks, builder, and reviewer).
2. **Exact Digest Approval (`ApprovePlan` / `RevisePlan` / `RejectPlan`):**
   - Requires single-use, non-expired, non-future-dated `PlanApprovalRecord` (max 1h TTL, enforced at approval, before worktree acquisition, and again immediately before enqueue after lease acquisition) matching exact `PlanRevision`, `PlanDigest`, `SpecSha256`, and `ArtifactDigests`.
   - Any `RevisePlan` recomputes digests and invalidates prior approvals back to `Draft`. All mutating methods reject calls while a plan is in-flight (`QueueingInFlight`, `PublishingInFlight`, `RollbackInFlight`), has unresolved external resources/pending operation keys, or has `RollbackUnverified == true`.
   - `RejectPlan` transitions to `Rejected`; rejected or stale plans can never be queued, published, or clobbered by rollback.
3. **Conflict-Isolated Overnight Handoff & Lost-Ack Reconciliation (`QueueApprovedPlanAsync`):**
   - Checks `MaxConcurrentPlans` and blocks any active, in-flight, unresolved-pending, or unverified-rollback plan on the same repository with:
     - **Git ref hierarchy conflicts (`EngineeringValidation.BranchesConflict`):** blocks both exact duplicates (`feature/a` vs `feature/a`) and Git D/F prefix/descendant conflicts (`feature/a` vs `feature/a/b`).
     - **Effective reserved path conflicts (`HasReservedPathConflict`):** checks `PathsOverlap` across the union of `AllowedPathPrefixes` and `SpecRelativePath` in both directions (so reserving `specs/shared/task.md` conflicts with requesting `specs/shared` as a writable scope and vice versa).
   - Retains an operation identity (`WorktreeLeaseRequest.IdempotencyKey` and `OvernightQueueRequest.IdempotencyKey`) **before** invoking each external authority.
   - Validates the returned `WorktreeLease` (`LeaseId != Guid.Empty`, non-empty path, exact `lease.BranchName == requestedBranch`) before enqueue and passes the validated `WorktreeLeaseId` in `OvernightQueueRequest`.
   - Rechecks cancellation, feature gate, and approval expiry/digests immediately after lease acquisition and before enqueue.
   - If an authority commits its effect and throws before returning a receipt (lost acknowledgement), the coordinator reconciles via `LookupWorktreeAsync` / `LookupEnqueuedSpecAsync` / `LookupDraftPrAsync` and cleans up; if lookup or cleanup cannot be verified, `RollbackUnverified` remains `true`, the pending operation key / resource identity is retained, and the isolation reservation stays held until `RollbackPlanAsync` verifies cleanup.
4. **Plan/SHA-Bound Evidence, Independently Authenticated Review & Draft PR Publication (`RecordTestEvidence`, `SubmitIndependentReview`, `PublishDraftPrAsync`):**
   - `RecordTestEvidence` accepts `TestEvidenceRecord` rows strictly bound to `(PlanId, PlanDigest, HeadSha)` with `QueuedUtc <= RecordedUtc <= now` and a single consistent `HeadSha` per submission; new head evidence invalidates any prior review on an older SHA.
   - `SubmitIndependentReview` requires the authenticated designated reviewer (`reviewerCaller.ActorId == IndependentReviewerId && != BuilderActorId && == review.ReviewerActorId`) and binds `ReviewHandoffRecord` to `(PlanId, PlanDigest, ReviewedHeadSha)` with `QueuedUtc <= RecordedUtc <= now`. The plan owner / builder cannot self-attest or spoof the reviewer identity via a payload DTO.
   - `PublishDraftPrAsync` requires `AllowDraftPrPublication == true`, exact `headSha == ReviewedHeadSha`, complete passing post-queue test evidence for `(PlanId, PlanDigest, headSha)` covering every task's required `VerificationCommands`, unchanged approved digests, and strict Draft PR receipt verification (with operation-identity reconciliation on lost acks).
5. **Rollback (`RollbackPlanAsync`):**
   - Serialized via `RollbackInFlight`, reconciles both known resource IDs and unresolved pending operation keys (`PendingPrKey`, `PendingQueueKey`, `PendingWorktreeKey`), closes any opened draft PR (clearing both number and URL), withdraws the queued spec, and releases the worktree lease. If any lookup or cleanup fails, `RollbackUnverified` stays `true` and conflict/concurrency reservations remain held fail-closed until retry verifies cleanup.

## 3. Integration Requirements (C27 / C24)

- **C27 host composition:** Implement `IOvernightQueueGateway` (bridging to `QueueStore`), `IWorktreeIsolationCoordinator`, and `IDraftPrAuthority` with durable idempotency-key lookup (`LookupEnqueuedSpecAsync`, `LookupWorktreeAsync`, `LookupDraftPrAsync`), keeping `EngineeringFeatureOptions.Default` disabled until owner opt-in. Authenticate `Caller` principals at the host boundary before calling `RecordTestEvidence` and `SubmitIndependentReview`.
- **C24 workspace surface:** Pending plan approvals map to C24's `EngineeringSummary.Decisions` (`Digest = plan.PlanDigest`) so operators approve exact plan digests from the local loopback console.

## 4. Limitations

- Offline verification uses deterministic in-memory fixtures (`InMemoryOvernightQueueGateway`, `InMemoryWorktreeCoordinator`, `InMemoryDraftPrAuthority`); real Git/GitHub PR publication and overnight queue wiring remain gated on C27 and owner approval.
