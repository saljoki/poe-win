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
   - Renders bounded spec markdown (32 KiB UTF-8 hard cap) and pins `SpecSha256`, sorted C30 `ArtifactDigests`, and canonical `PlanDigest` (covering project, room, version, turn, decision message, classification, target, branch, paths, spec SHA, artifact digests, tasks, builder, and reviewer).
2. **Exact Digest Approval (`ApprovePlan` / `RevisePlan` / `RejectPlan`):**
   - Requires single-use, non-expired, non-future-dated `PlanApprovalRecord` (max 1h TTL, enforced at approval and queueing; overnight execution may exceed 1h before draft PR publication) matching exact `PlanRevision`, `PlanDigest`, `SpecSha256`, and `ArtifactDigests`.
   - Any `RevisePlan` recomputes digests and invalidates prior approvals back to `Draft`. All mutating methods reject calls while a plan is in-flight (`QueueingInFlight`, `PublishingInFlight`, `RollbackInFlight`) or has `RollbackUnverified == true`.
   - `RejectPlan` transitions to `Rejected`; rejected or stale plans can never be queued, published, or clobbered by rollback.
3. **Conflict-Isolated Overnight Handoff (`QueueApprovedPlanAsync`):**
   - Checks `MaxConcurrentPlans` and blocks any active, in-flight, or unverified-rollback plan (regardless of state) on the same repository with a matching `BranchName`, matching `SpecRelativePath`, or overlapping `AllowedPathPrefixes`.
   - Acquires an isolated worktree via `IWorktreeIsolationCoordinator` and enqueues the digest-pinned spec via `IOvernightQueueGateway` (idempotent on `IdempotencyKey`). If queueing or receipt digest validation fails, both the enqueued spec and worktree lease are automatically rolled back (or marked `RollbackUnverified`, retaining conflict isolation locks until `RollbackPlanAsync` verifies cleanup).
4. **Verification, Independent Review & Draft PR Publication (`RecordVerificationAndReview`, `PublishDraftPrAsync`):**
   - Requires passing test evidence (`Passed == true && ExitCode == 0`) covering EVERY task's required `VerificationCommands`, plus approval from the designated `IndependentReviewerId` (`!= BuilderActorId`) pinned to an exact 40-char git `ReviewedHeadSha`.
   - `PublishDraftPrAsync` requires `AllowDraftPrPublication == true`, exact `headSha == ReviewedHeadSha`, unchanged approved digests, and strict GitHub Draft PR receipt verification.
5. **Rollback (`RollbackPlanAsync`):**
   - Serialized via `RollbackInFlight`, closes any opened draft PR (clearing both number and URL), withdraws the queued spec, and releases the worktree lease. If any external cleanup fails, `RollbackUnverified` stays `true` and conflict isolation locks remain held fail-closed until retry succeeds.

## 3. Integration Requirements (C27 / C24)

- **C27 host composition:** Implement `IOvernightQueueGateway` (bridging to `QueueStore`), `IWorktreeIsolationCoordinator`, and `IDraftPrAuthority`, keeping `EngineeringFeatureOptions.Default` disabled until owner opt-in.
- **C24 workspace surface:** Pending plan approvals map to C24's `EngineeringSummary.Decisions` (`Digest = plan.PlanDigest`) so operators approve exact plan digests from the local loopback console.

## 4. Limitations

- Offline verification uses deterministic in-memory fixtures (`InMemoryOvernightQueueGateway`, `InMemoryWorktreeCoordinator`, `InMemoryDraftPrAuthority`); real Git/GitHub PR publication and overnight queue wiring remain gated on C27 and owner approval.
