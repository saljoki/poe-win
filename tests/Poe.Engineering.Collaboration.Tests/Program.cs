using System.Diagnostics;
using System.Collections.Immutable;
using Poe.Contracts;
using Poe.Engineering.Collaboration;

if (args is ["--lock-owner", var lockId])
{
    new FileEngineeringWorkflowStateStore(JournalPath(Guid.ParseExact(lockId, "N"))).Update(_ =>
    {
        Console.WriteLine("locked");
        Console.Out.Flush();
        Thread.Sleep(TimeSpan.FromSeconds(60));
        throw new TimeoutException();
    });
    return 2;
}

if (args is ["--journal-owner", var directoryId])
{
    string path = JournalPath(Guid.ParseExact(directoryId, "N"));
    var wt = new InMemoryWorktreeCoordinator();
    var owner = OpenCoordinator(path, wt);
    var op = new Caller(FixtureOwners()[0]);
    var (decision, tasks) = MakeFixtureDecision(Guid.NewGuid(), Guid.NewGuid());
    var approved = owner.ApprovePlan(op, PlanApprovalRecord.Create(op, owner.TranslateRoomDecisionToPlan(op, decision, tasks),
        FixedNow(), TimeSpan.FromMinutes(20)));
    wt.OnListActive = async ct =>
    {
        Console.WriteLine("reserved");
        Console.Out.Flush();
        await Task.Delay(TimeSpan.FromSeconds(60), ct);
        throw new TimeoutException("Owner was not terminated by the parent");
    };
    await owner.QueueApprovedPlanAsync(op, approved.PlanId, approved.Revision, Guid.NewGuid());
    return 2;
}

static ImmutableArray<Guid> FixtureOwners() =>
    [Guid.Parse("a42f6256-46fa-46b8-a16e-7c8fbc758c74"), Guid.Parse("e20cab13-47e0-4392-95e5-7061ee083512")];

static string JournalPath(Guid id) => Path.Combine(Path.GetTempPath(), $"poe-journal-{id:N}", "state.json");

static EngineeringWorkflowCoordinator OpenCoordinator(string path, InMemoryWorktreeCoordinator wt) =>
    new(new InMemoryOvernightQueueGateway(), wt, new InMemoryDraftPrAuthority(),
        new EngineeringFeatureOptions(Enabled: true, OwnerActorIds: FixtureOwners()), new MutableTimeProvider(FixedNow()),
        new FileEngineeringWorkflowStateStore(path));

static async Task ReleasedAsync(string path)
{
    for (int tries = 200; ; tries--)
    {
        try { using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None); return; }
        catch (IOException) when (tries > 0) { await Task.Delay(50); }
    }
}

static async Task CrossProcessOwnerAsync()
{
    var id = Guid.NewGuid();
    var path = JournalPath(id);
    var directory = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    try
    {
        var early = OpenCoordinator(path, new());
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, RedirectStandardOutput = true };
        if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(MutableTimeProvider).Assembly.Location);
        start.ArgumentList.Add("--journal-owner");
        start.ArgumentList.Add(id.ToString("N"));
        using var child = Process.Start(start)!;
        var store = new FileEngineeringWorkflowStateStore(path);
        try
        {
            Assert(await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30)) == "reserved",
                "owner must pause after reserving");
            var before = store.Load()!;
            var plan = before.Plans.Single();
            Assert(plan.QueueingInFlight && !plan.RollbackUnverified, "active reservation persisted");
            var late = OpenCoordinator(path, new());
            var current = store.Load()!;
            Assert(current.Version == before.Version && current.Plans.Single().QueueingInFlight &&
                !current.Plans.Single().RollbackUnverified, "another process must not recover a live owner");
            foreach (var contender in new[] { early, late })
                await AssertContractErrorAsync(ErrorCode.InvalidState, () => contender.RollbackPlanAsync(
                    new Caller(plan.OwnerOperatorId), plan.PlanId, plan.Revision, "busy"), "live reservation prevents rollback");
        }
        finally
        {
            if (!child.HasExited) child.Kill();
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
        var interrupted = store.Load()!;
        // On Windows the lease can stay open for a moment after its process has ended, and recovery then takes the owner for alive.
        await ReleasedAsync($"{path}.{interrupted.Plans.Single().PlanId:N}.lease");
        _ = Rig(store, EngineeringFeatureOptions.Default);
        Assert(store.Load()!.Version == interrupted.Version && store.Load()!.Plans.Single().QueueingInFlight,
            "disabled startup cannot recover a journal");
        if (OperatingSystem.IsLinux())
        {
            // The journal name fits NAME_MAX, but appending the lease suffix cannot.
            var longPath = Path.Combine(directory.FullName, new string('j', 220));
            File.Copy(path, longPath);
            try
            {
                _ = OpenCoordinator(longPath, new());
                throw new Exception("non-contention IO error must abort recovery");
            }
            catch (PathTooLongException) { }
        }
        _ = OpenCoordinator(path, new());
        var recovered = store.Load()!.Plans.Single();
        Assert(!recovered.QueueingInFlight && recovered.RollbackUnverified && recovered.InFlightOwnerId is null,
            "owner exit releases the lifetime lease and requires verified rollback");
    }
    finally { directory.Delete(true); }
}

var tests = new (string Name, Func<Task> Run)[]
{
    ("IndependentOwnerAndSpec", IndependentOwnerAndSpecAsync),
    ("IndependentReceiptFields", IndependentReceiptFieldsAsync),
    ("AdmissionWithoutAuthorityGuards", AdmissionWithoutAuthorityGuardsAsync),
    ("JournalGuards", JournalGuardsAsync),
    ("CrossProcessOwner", CrossProcessOwnerAsync),
    ("DisabledByDefaultBlocksAllOperationsAndLeavesPipelineUntouched", DisabledByDefaultBlocksAllOperationsAndLeavesPipelineUntouchedAsync),
    ("FullFixtureFlowRoomToPlanToApprovalToQueueToReviewToDraftPr", FullFixtureFlowRoomToPlanToApprovalToQueueToReviewToDraftPrAsync),
    ("RejectedStaleTamperedExpiredFutureAndReplayedApprovalsBlocked", RejectedStaleTamperedExpiredFutureAndReplayedApprovalsBlockedAsync),
    ("ConflictIsolationBranchesSpecsPathsAndMaxConcurrentPlans", ConflictIsolationBranchesSpecsPathsAndMaxConcurrentPlansAsync),
    ("PathHardeningBlocksDotDotSlashWhitespaceNtfsDotsGitGlobsLegacyAndMyAko", PathHardeningBlocksDotDotSlashWhitespaceNtfsDotsGitGlobsLegacyAndMyAkoAsync),
    ("CredentialPatternsBranchRefsMarkdownInjectionAndSpecCap", CredentialPatternsBranchRefsMarkdownInjectionAndSpecCapAsync),
    ("IndependentReviewerThirdPartyRequiredCommandsAndFailingTestsGatePublish", IndependentReviewerThirdPartyRequiredCommandsAndFailingTestsGatePublishAsync),
    ("InFlightConcurrencyGuardsPreventMidFlightRejectReviseDoubleQueueAndRollbackRaces", InFlightConcurrencyGuardsPreventMidFlightRejectReviseDoubleQueueAndRollbackRacesAsync),
    ("QueueReceiptMismatchWithdrawsSpecAndUnverifiedWorktreeRetainsLock", QueueReceiptMismatchWithdrawsSpecAndUnverifiedWorktreeRetainsLockAsync),
    ("BadPrUrlNonDraftReceiptAutoCloseRollbackRetryAndCrossOperatorDenied", BadPrUrlNonDraftReceiptAutoCloseRollbackRetryAndCrossOperatorDeniedAsync),
    ("LostAcknowledgementAllThreeAuthoritiesReconcileAndHoldReservationWithMaxConcurrentPlans1", LostAcknowledgementAllThreeAuthoritiesReconcileAndHoldReservationWithMaxConcurrentPlans1Async),
    ("StaleEvidenceWrongPlanWrongHeadAndBuilderSelfAttestationRefused", StaleEvidenceWrongPlanWrongHeadAndBuilderSelfAttestationRefusedAsync),
    ("WorktreeBranchMismatchRejectedBeforeEnqueueAndRetainsLeaseForCleanup", WorktreeBranchMismatchRejectedBeforeEnqueueAndRetainsLeaseForCleanupAsync),
    ("OverlappingSpecVsWritableScopeAndGitRefBranchPrefixConflictsBlocked", OverlappingSpecVsWritableScopeAndGitRefBranchPrefixConflictsBlockedAsync),
    ("ClockAdvanceDuringLeaseAcquisitionBlocksEnqueueAndFiveByEightCommandPlanPublishes", ClockAdvanceDuringLeaseAcquisitionBlocksEnqueueAndFiveByEightCommandPlanPublishesAsync),
    ("ConflictingOperationKeyNeverCleansUpAnotherPlansQueueOrDraftPr", ConflictingOperationKeyNeverCleansUpAnotherPlansQueueOrDraftPrAsync),
    ("FreshCoordinatorRestartPreservesReservationsRecoveryAndBlocksOverlappingWork", FreshCoordinatorRestartPreservesReservationsRecoveryAndBlocksOverlappingWorkAsync),
    ("LostCleanupAcknowledgementReconcilesConfirmedAbsenceVsAuthorityOutage", LostCleanupAcknowledgementReconcilesConfirmedAbsenceVsAuthorityOutageAsync),
    ("TwoCoordinatorsOnSharedJournalSerializeAdmissionAndPreserveRollbackIdentities", TwoCoordinatorsOnSharedJournalSerializeAdmissionAndPreserveRollbackIdentitiesAsync),
    ("UnverifiedQueueWithdrawalRetainsBoundWorktreeLeaseOnRollbackAndCompensation", UnverifiedQueueWithdrawalRetainsBoundWorktreeLeaseOnRollbackAndCompensationAsync),
    ("TransientJournalWriteFailureDoesNotLeaveCoordinatorStuckInFlight", TransientJournalWriteFailureDoesNotLeaveCoordinatorStuckInFlightAsync),
};

int passed = 0;
foreach (var (name, run) in tests)
{
    try
    {
        await run();
        Console.WriteLine($"PASS {name}");
        passed++;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"FAIL {name}: {ex}");
        return 1;
    }
}

Console.WriteLine($"ALL {passed}/{tests.Length} Poe.Engineering.Collaboration.Tests PASSED");
return 0;

static void Assert(bool cond, string msg)
{
    if (!cond) throw new Exception("Assertion failed: " + msg);
}

static void AssertContractError(ErrorCode expected, Action action, string context)
{
    try { action(); }
    catch (ContractException ex) when (ex.Code == expected) { return; }
    catch (Exception ex) { throw new Exception($"{context}: expected ContractException({expected}), got {ex.GetType().Name}: {ex.Message}"); }
    throw new Exception($"{context}: expected ContractException({expected}), but succeeded.");
}

static async Task AssertContractErrorAsync(ErrorCode expected, Func<Task> action, string context)
{
    try { await action(); }
    catch (ContractException ex) when (ex.Code == expected) { return; }
    catch (Exception ex) { throw new Exception($"{context}: expected ContractException({expected}), got {ex.GetType().Name}: {ex.Message}"); }
    throw new Exception($"{context}: expected ContractException({expected}), but succeeded.");
}

static DateTimeOffset FixedNow() => new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
static string Sha(char c) => new(c, 64);
static string GitSha(char c) => new(c, 40);

static (RoomDecisionInput Decision, ImmutableArray<EngineeringTaskSpec> Tasks) MakeFixtureDecision(
    Guid builderId,
    Guid reviewerId,
    string branch = "feature/c23-fixture",
    string specPath = "specs/c23/task-a.md",
    string pathPrefix = "src/Poe.FeatureA",
    string testPathPrefix = "tests/Poe.FeatureA.Tests",
    string owner = "saljoki",
    string repo = "poe-win",
    string title = "Bounded Feature A",
    string summary = "Implement bounded feature A with offline tests.")
{
    var decision = new RoomDecisionInput(
        ProjectId: Guid.NewGuid(),
        RoomId: Guid.NewGuid(),
        RoomVersion: 3,
        TurnId: Guid.NewGuid(),
        DecisionMessageId: Guid.NewGuid(),
        Title: title,
        Summary: summary,
        Target: new RepositoryTarget(owner, repo),
        BranchScope: new BranchScope(branch, [pathPrefix, testPathPrefix]),
        SpecRelativePath: specPath,
        Classification: Classification.Private,
        BuilderActorId: builderId,
        IndependentReviewerId: reviewerId,
        ArtifactRefs: [new ArtifactRef(Guid.NewGuid(), Sha('a'))]);

    var tasks = ImmutableArray.Create(
        new EngineeringTaskSpec(Guid.NewGuid(), "Implement core", "Add pure logic", [pathPrefix], ["dotnet build -c Release"], 30),
        new EngineeringTaskSpec(Guid.NewGuid(), "Add unit tests", "Add negative tests", [testPathPrefix], ["dotnet test -c Release"], 20));

    return (decision, tasks);
}

static ImmutableArray<TestEvidenceRecord> PassingEvidence(EngineeringPlanSnapshot plan, string headSha, DateTimeOffset now) =>
[
    new TestEvidenceRecord(plan.PlanId, plan.PlanDigest, headSha, "dotnet build -c Release", Passed: true, ExitCode: 0, OutputDigest: Sha('8'), RecordedUtc: now),
    new TestEvidenceRecord(plan.PlanId, plan.PlanDigest, headSha, "dotnet test -c Release", Passed: true, ExitCode: 0, OutputDigest: Sha('9'), RecordedUtc: now)
];

static ReviewHandoffRecord MakeReview(EngineeringPlanSnapshot plan, Guid reviewerId, string headSha, DateTimeOffset now, bool approved = true, string summary = "Verified negative cases.") =>
    new(plan.PlanId, plan.PlanDigest, reviewerId, headSha, approved, summary, now);

static EngineeringPlanSnapshot VerifyAndApproveForPublish(
    EngineeringWorkflowCoordinator coord,
    Caller owner,
    Caller reviewer,
    EngineeringPlanSnapshot queued,
    string headSha,
    DateTimeOffset now)
{
    var withTests = coord.RecordTestEvidence(owner, queued.PlanId, queued.Revision, PassingEvidence(queued, headSha, now));
    return coord.SubmitIndependentReview(reviewer, withTests.PlanId, withTests.Revision, MakeReview(withTests, reviewer.ActorId, headSha, now));
}

static async Task DisabledByDefaultBlocksAllOperationsAndLeavesPipelineUntouchedAsync()
{
    var now = FixedNow();
    var op = new Caller(FixtureOwners()[0]);
    var reviewer = new Caller(Guid.NewGuid());
    var q = new InMemoryOvernightQueueGateway();
    var wt = new InMemoryWorktreeCoordinator();
    var pr = new InMemoryDraftPrAuthority();

    AssertContractError(ErrorCode.InvalidInput,
        () => new EngineeringWorkflowCoordinator(q, wt, pr, new EngineeringFeatureOptions(Enabled: false, AllowDraftPrPublication: true)),
        "Contradictory disabled+publish options rejected");
    AssertContractError(ErrorCode.InvalidInput,
        () => new EngineeringWorkflowCoordinator(q, wt, pr, new EngineeringFeatureOptions(Enabled: true, OwnerActorIds: FixtureOwners(), MaxTasksPerPlan: 0)),
        "MaxTasksPerPlan=0 rejected");
    AssertContractError(ErrorCode.InvalidInput,
        () => new EngineeringWorkflowCoordinator(q, wt, pr, new EngineeringFeatureOptions(Enabled: true, OwnerActorIds: FixtureOwners(), MaxConcurrentPlans: 99)),
        "MaxConcurrentPlans=99 rejected");

    var coord = new EngineeringWorkflowCoordinator(q, wt, pr, options: null, clock: new MutableTimeProvider(now));
    Assert(!coord.IsEnabled, "C23 must be disabled by default");

    var (dec, tasks) = MakeFixtureDecision(Guid.NewGuid(), reviewer.ActorId);
    var fakePlanId = Guid.NewGuid();
    AssertContractError(ErrorCode.Denied, () => coord.TranslateRoomDecisionToPlan(op, dec, tasks), "Translate disabled");
    AssertContractError(ErrorCode.Denied, () => coord.RevisePlan(op, fakePlanId, 1, dec, tasks), "Revise disabled");
    AssertContractError(ErrorCode.Denied, () => coord.ApprovePlan(op, new PlanApprovalRecord(Guid.NewGuid(), fakePlanId, 1, Sha('1'), Sha('2'), [], op.ActorId, now, now.AddMinutes(5))), "Approve disabled");
    AssertContractError(ErrorCode.Denied, () => coord.RejectPlan(op, fakePlanId, 1, "no"), "Reject disabled");
    AssertContractError(ErrorCode.Denied, () => coord.InspectPlan(op, fakePlanId), "Inspect disabled");
    AssertContractError(ErrorCode.Denied, () => coord.RecordTestEvidence(op, fakePlanId, 1, [new TestEvidenceRecord(fakePlanId, Sha('1'), GitSha('1'), "dotnet test", true, 0, Sha('2'), now)]), "RecordTestEvidence disabled");
    AssertContractError(ErrorCode.Denied, () => coord.SubmitIndependentReview(reviewer, fakePlanId, 1, new ReviewHandoffRecord(fakePlanId, Sha('1'), reviewer.ActorId, GitSha('1'), true, "ok", now)), "SubmitIndependentReview disabled");
    await AssertContractErrorAsync(ErrorCode.Denied, () => coord.QueueApprovedPlanAsync(op, fakePlanId, 1, Guid.NewGuid()), "Queue disabled");
    await AssertContractErrorAsync(ErrorCode.Denied, () => coord.PublishDraftPrAsync(op, fakePlanId, 1, GitSha('1'), Guid.NewGuid()), "Publish disabled");
    await AssertContractErrorAsync(ErrorCode.Denied, () => coord.RollbackPlanAsync(op, fakePlanId, 1, "rb"), "Rollback disabled");
    Assert(q.ActiveCount == 0 && wt.ActiveLeaseCount == 0 && pr.OpenPullCount == 0, "Zero seam calls when disabled");
}

static async Task FullFixtureFlowRoomToPlanToApprovalToQueueToReviewToDraftPrAsync()
{
    var now = FixedNow();
    var clock = new MutableTimeProvider(now);
    var op = new Caller(FixtureOwners()[0]);
    var builderId = Guid.NewGuid();
    var reviewer = new Caller(Guid.NewGuid());
    var q = new InMemoryOvernightQueueGateway();
    var wt = new InMemoryWorktreeCoordinator();
    var pr = new InMemoryDraftPrAuthority();

    var coord = new EngineeringWorkflowCoordinator(q, wt, pr,
        new EngineeringFeatureOptions(Enabled: true, OwnerActorIds: FixtureOwners(), AllowDraftPrPublication: true), clock);

    var (dec, tasks) = MakeFixtureDecision(builderId, reviewer.ActorId);
    var draft = coord.TranslateRoomDecisionToPlan(op, dec, tasks);
    Assert(draft.State == EngineeringPlanState.Draft && draft.Revision == 1 && draft.ArtifactDigests.Length == 1,
        "Room decision translated to Draft plan");

    await AssertContractErrorAsync(ErrorCode.InvalidState, () => coord.QueueApprovedPlanAsync(op, draft.PlanId, draft.Revision, Guid.NewGuid()), "Queue unapproved plan denied");

    var approval = PlanApprovalRecord.Create(op, draft, now, TimeSpan.FromMinutes(30));
    var approved = coord.ApprovePlan(op, approval);
    var queued = await coord.QueueApprovedPlanAsync(op, approved.PlanId, approved.Revision, Guid.NewGuid());
    Assert(queued.State == EngineeringPlanState.Queued && q.ActiveCount == 1 && wt.ActiveLeaseCount == 1, "Queued with worktree");

    clock.Advance(TimeSpan.FromMinutes(6));
    string headSha = GitSha('c');
    var ready = VerifyAndApproveForPublish(coord, op, reviewer, queued, headSha, clock.GetUtcNow());
    Assert(ready.State == EngineeringPlanState.ReadyForDraftPr && ready.ReviewedHeadSha == headSha, "Plan ready for draft PR");

    await AssertContractErrorAsync(ErrorCode.StaleRevision, () => coord.PublishDraftPrAsync(op, ready.PlanId, ready.Revision, GitSha('d'), Guid.NewGuid()),
        "Unreviewed head SHA cannot publish");

    var published = await coord.PublishDraftPrAsync(op, ready.PlanId, ready.Revision, headSha, Guid.NewGuid());
    Assert(published.State == EngineeringPlanState.PublishedDraftPr && published.DraftPrNumber is > 0 && pr.OpenPullCount == 1,
        "Verified plan publishes Draft PR cleanly");
}

static async Task RejectedStaleTamperedExpiredFutureAndReplayedApprovalsBlockedAsync()
{
    var now = FixedNow();
    var clock = new MutableTimeProvider(now);
    var op = new Caller(FixtureOwners()[0]);
    var otherOp = new Caller(Guid.NewGuid());
    var builderId = Guid.NewGuid();
    var reviewer = new Caller(Guid.NewGuid());
    var q = new InMemoryOvernightQueueGateway();
    var wt = new InMemoryWorktreeCoordinator();
    var pr = new InMemoryDraftPrAuthority();

    var coord = new EngineeringWorkflowCoordinator(q, wt, pr, new EngineeringFeatureOptions(Enabled: true, OwnerActorIds: FixtureOwners(), AllowDraftPrPublication: false), clock);
    var (dec, tasks) = MakeFixtureDecision(builderId, reviewer.ActorId);
    var draft = coord.TranslateRoomDecisionToPlan(op, dec, tasks);

    // Overlong TTL (>1h), future-dated, already-expired, wrong approver, and tampered digests all fail!
    var goodApproval = PlanApprovalRecord.Create(op, draft, now, TimeSpan.FromMinutes(15));
    AssertContractError(ErrorCode.InvalidInput, () => coord.ApprovePlan(op, goodApproval with { ExpiresUtc = now.AddHours(2) }), "TTL > 1h rejected");
    AssertContractError(ErrorCode.Denied, () => coord.ApprovePlan(op, goodApproval with { ApprovedUtc = now.AddMinutes(1), ExpiresUtc = now.AddMinutes(20) }), "Future-dated approval denied");
    AssertContractError(ErrorCode.Denied, () => coord.ApprovePlan(op, goodApproval with { ApprovedUtc = now.AddMinutes(-20), ExpiresUtc = now.AddMinutes(-1) }), "Expired approval at ApprovePlan denied");
    AssertContractError(ErrorCode.Denied, () => coord.ApprovePlan(op, goodApproval with { ApproverActorId = otherOp.ActorId }), "Mismatched approver denied");
    AssertContractError(ErrorCode.Denied, () => coord.ApprovePlan(op, goodApproval with { ExactPlanDigest = Sha('f') }), "Tampered PlanDigest denied");
    AssertContractError(ErrorCode.Denied, () => coord.ApprovePlan(op, goodApproval with { ExactSpecSha256 = Sha('f') }), "Tampered SpecSha256 denied");
    AssertContractError(ErrorCode.Denied, () => coord.ApprovePlan(op, goodApproval with { ExactArtifactDigests = [Sha('f')] }), "Tampered ArtifactDigests denied");

    // Approve plan, then test single-use ApprovalId replay on a fresh plan!
    var approved = coord.ApprovePlan(op, goodApproval);
    var draftB = coord.TranslateRoomDecisionToPlan(op, dec, tasks);
    var replayedIdApproval = PlanApprovalRecord.Create(op, draftB, now, TimeSpan.FromMinutes(10)) with { ApprovalId = goodApproval.ApprovalId };
    AssertContractError(ErrorCode.Conflict, () => coord.ApprovePlan(op, replayedIdApproval), "Single-use ApprovalId replay must fail with Conflict");

    // Revising invalidates approval and changes digest (including Classification change -> digest changes!)
    var revised = coord.RevisePlan(op, approved.PlanId, approved.Revision, dec with { Classification = Classification.NonSensitive }, tasks);
    Assert(revised.State == EngineeringPlanState.Draft && revised.PlanDigest != draft.PlanDigest, "Classification change must alter PlanDigest and invalidate approval");

    // Expired approval cannot queue even if previously approved
    var approval2 = PlanApprovalRecord.Create(op, revised, now, TimeSpan.FromMinutes(5));
    var approved2 = coord.ApprovePlan(op, approval2);
    clock.Advance(TimeSpan.FromMinutes(6));
    await AssertContractErrorAsync(ErrorCode.Denied, () => coord.QueueApprovedPlanAsync(op, approved2.PlanId, approved2.Revision, Guid.NewGuid()), "Expired approval cannot queue");

    // Rejected plan cannot be queued or rolled back
    var rejected = coord.RejectPlan(op, approved2.PlanId, approved2.Revision, "Scope too wide");
    Assert(rejected.State == EngineeringPlanState.Rejected, "Plan rejected");
    await AssertContractErrorAsync(ErrorCode.InvalidState, () => coord.RollbackPlanAsync(op, rejected.PlanId, rejected.Revision, "nope"), "Rejected plan cannot be clobbered by rollback");
    await AssertContractErrorAsync(ErrorCode.InvalidState, () => coord.QueueApprovedPlanAsync(op, rejected.PlanId, rejected.Revision, Guid.NewGuid()), "Rejected plan cannot queue");

    // Default AllowDraftPrPublication=false blocks publishing even when ReadyForDraftPr
    var fresh = coord.TranslateRoomDecisionToPlan(op, dec, tasks);
    var appFresh = coord.ApprovePlan(op, PlanApprovalRecord.Create(op, fresh, clock.GetUtcNow(), TimeSpan.FromMinutes(20)));
    var qFresh = await coord.QueueApprovedPlanAsync(op, appFresh.PlanId, appFresh.Revision, Guid.NewGuid());
    var rFresh = VerifyAndApproveForPublish(coord, op, reviewer, qFresh, GitSha('a'), clock.GetUtcNow());
    await AssertContractErrorAsync(ErrorCode.Denied, () => coord.PublishDraftPrAsync(op, rFresh.PlanId, rFresh.Revision, GitSha('a'), Guid.NewGuid()), "Default AllowDraftPrPublication=false denies publish");
}

static async Task ConflictIsolationBranchesSpecsPathsAndMaxConcurrentPlansAsync()
{
    var now = FixedNow();
    var op = new Caller(FixtureOwners()[0]);
    var builderId = Guid.NewGuid();
    var reviewerId = Guid.NewGuid();
    var q = new InMemoryOvernightQueueGateway();
    var wt = new InMemoryWorktreeCoordinator();
    var pr = new InMemoryDraftPrAuthority();
    var coord = new EngineeringWorkflowCoordinator(q, wt, pr, new EngineeringFeatureOptions(Enabled: true, OwnerActorIds: FixtureOwners(), MaxConcurrentPlans: 2), new MutableTimeProvider(now));

    var (dec1, tasks1) = MakeFixtureDecision(builderId, reviewerId, branch: "feature/p1", specPath: "specs/c23/p1.md", pathPrefix: "src/Poe.One", testPathPrefix: "tests/Poe.One.Tests");
    var p1 = coord.ApprovePlan(op, PlanApprovalRecord.Create(op, coord.TranslateRoomDecisionToPlan(op, dec1, tasks1), now, TimeSpan.FromMinutes(20)));
    p1 = await coord.QueueApprovedPlanAsync(op, p1.PlanId, p1.Revision, Guid.NewGuid());

    // Duplicate branch ONLY (completely disjoint spec & paths!)
    var (decBranchDup, tasksBranchDup) = MakeFixtureDecision(builderId, reviewerId, branch: "feature/p1", specPath: "specs/c23/p2.md", pathPrefix: "src/Poe.Two", testPathPrefix: "tests/Poe.Two.Tests");
    var pBranchDup = coord.ApprovePlan(op, PlanApprovalRecord.Create(op, coord.TranslateRoomDecisionToPlan(op, decBranchDup, tasksBranchDup), now, TimeSpan.FromMinutes(20)));
    await AssertContractErrorAsync(ErrorCode.Conflict, () => coord.QueueApprovedPlanAsync(op, pBranchDup.PlanId, pBranchDup.Revision, Guid.NewGuid()), "Duplicate branch with disjoint paths blocked");

    // Duplicate SpecRelativePath ONLY (disjoint branch & paths!)
    var (decSpecDup, tasksSpecDup) = MakeFixtureDecision(builderId, reviewerId, branch: "feature/p3", specPath: "specs/c23/p1.md", pathPrefix: "src/Poe.Three", testPathPrefix: "tests/Poe.Three.Tests");
    var pSpecDup = coord.ApprovePlan(op, PlanApprovalRecord.Create(op, coord.TranslateRoomDecisionToPlan(op, decSpecDup, tasksSpecDup), now, TimeSpan.FromMinutes(20)));
    await AssertContractErrorAsync(ErrorCode.Conflict, () => coord.QueueApprovedPlanAsync(op, pSpecDup.PlanId, pSpecDup.Revision, Guid.NewGuid()), "Duplicate spec path with disjoint branch/paths blocked");

    // Overlapping child path ONLY (disjoint branch & spec!)
    var (decPathDup, tasksPathDup) = MakeFixtureDecision(builderId, reviewerId, branch: "feature/p4", specPath: "specs/c23/p4.md", pathPrefix: "src/Poe.One/Sub", testPathPrefix: "tests/Poe.Four.Tests");
    var pPathDup = coord.ApprovePlan(op, PlanApprovalRecord.Create(op, coord.TranslateRoomDecisionToPlan(op, decPathDup, tasksPathDup), now, TimeSpan.FromMinutes(20)));
    await AssertContractErrorAsync(ErrorCode.Conflict, () => coord.QueueApprovedPlanAsync(op, pPathDup.PlanId, pPathDup.Revision, Guid.NewGuid()), "Overlapping child path blocked");

    // Disjoint Plan 2 succeeds (reaches MaxConcurrentPlans=2)
    var (dec2, tasks2) = MakeFixtureDecision(builderId, reviewerId, branch: "feature/p2", specPath: "specs/c23/p2.md", pathPrefix: "src/Poe.Two", testPathPrefix: "tests/Poe.Two.Tests");
    var p2 = coord.ApprovePlan(op, PlanApprovalRecord.Create(op, coord.TranslateRoomDecisionToPlan(op, dec2, tasks2), now, TimeSpan.FromMinutes(20)));
    p2 = await coord.QueueApprovedPlanAsync(op, p2.PlanId, p2.Revision, Guid.NewGuid());

    // Disjoint Plan 3 hits MaxConcurrentPlans -> HostBusy!
    var (dec3, tasks3) = MakeFixtureDecision(builderId, reviewerId, branch: "feature/p5", specPath: "specs/c23/p5.md", pathPrefix: "src/Poe.Five", testPathPrefix: "tests/Poe.Five.Tests");
    var p3 = coord.ApprovePlan(op, PlanApprovalRecord.Create(op, coord.TranslateRoomDecisionToPlan(op, dec3, tasks3), now, TimeSpan.FromMinutes(20)));
    await AssertContractErrorAsync(ErrorCode.HostBusy, () => coord.QueueApprovedPlanAsync(op, p3.PlanId, p3.Revision, Guid.NewGuid()), "MaxConcurrentPlans cap returns HostBusy");

    // Same Repo name under different Owner does NOT collide in InMemoryOvernightQueueGateway
    await coord.RollbackPlanAsync(op, p2.PlanId, p2.Revision, "free slot");
    var (decOtherOrg, tasksOtherOrg) = MakeFixtureDecision(builderId, reviewerId, branch: "feature/p1", specPath: "specs/c23/p1.md", pathPrefix: "src/Poe.One", testPathPrefix: "tests/Poe.One.Tests", owner: "otherorg", repo: "poe-win");
    var pOrg = coord.ApprovePlan(op, PlanApprovalRecord.Create(op, coord.TranslateRoomDecisionToPlan(op, decOtherOrg, tasksOtherOrg), now, TimeSpan.FromMinutes(20)));
    var qOrg = await coord.QueueApprovedPlanAsync(op, pOrg.PlanId, pOrg.Revision, Guid.NewGuid());
    Assert(qOrg.State == EngineeringPlanState.Queued, "Different repo owner must not collide in queue");
}

static Task PathHardeningBlocksDotDotSlashWhitespaceNtfsDotsGitGlobsLegacyAndMyAkoAsync()
{
    var now = FixedNow();
    var op = new Caller(FixtureOwners()[0]);
    var builderId = Guid.NewGuid();
    var reviewerId = Guid.NewGuid();
    var coord = new EngineeringWorkflowCoordinator(new InMemoryOvernightQueueGateway(), new InMemoryWorktreeCoordinator(), new InMemoryDraftPrAuthority(),
        new EngineeringFeatureOptions(Enabled: true, OwnerActorIds: FixtureOwners()), new MutableTimeProvider(now));

    string[] invalidPaths =
    [
        ".",
        "./src/PoeWin/Pipeline.cs",
        "src/./PoeWin/Pipeline.cs",
        " /etc/passwd",
        "src/PoeWin/Pipeline.cs.",
        "src/PoeWin./Pipeline.cs",
        "src/PoeWin /Pipeline.cs",
        "src/*",
        ".git",
        ".git/hooks",
        "../outside",
        "src/../PoeWin",
        "/abs/path",
        "C:/win/path"
    ];
    foreach (var bad in invalidPaths)
    {
        var (d, t) = MakeFixtureDecision(builderId, reviewerId, pathPrefix: bad);
        AssertContractError(ErrorCode.InvalidInput, () => coord.TranslateRoomDecisionToPlan(op, d, t), $"Bad path rejected: '{bad}'");
    }

    foreach (var deniedPath in new[] { "src/PoeWin/Pipeline.cs", "src/PoeWin/QueueStore.cs", "src/PoeWin", "src/myAko/secret" })
    {
        var (d, t) = MakeFixtureDecision(builderId, reviewerId, pathPrefix: deniedPath);
        AssertContractError(ErrorCode.Denied, () => coord.TranslateRoomDecisionToPlan(op, d, t), $"Denied path: '{deniedPath}'");
    }
    var (poeD, poeT) = MakeFixtureDecision(builderId, reviewerId, owner: "saljoki", repo: "poe");
    AssertContractError(ErrorCode.Denied, () => coord.TranslateRoomDecisionToPlan(op, poeD, poeT), "saljoki/poe denied");
    var (akoD, akoT) = MakeFixtureDecision(builderId, reviewerId, owner: "saljoki", repo: "myAko-core");
    AssertContractError(ErrorCode.Denied, () => coord.TranslateRoomDecisionToPlan(op, akoD, akoT), "myAko repo denied");

    var dupTaskId = Guid.NewGuid();
    var (baseD, _) = MakeFixtureDecision(builderId, reviewerId);
    AssertContractError(ErrorCode.InvalidInput, () => coord.TranslateRoomDecisionToPlan(op, baseD, [
        new EngineeringTaskSpec(dupTaskId, "T1", "O1", ["src/Poe.FeatureA"], ["dotnet test"]),
        new EngineeringTaskSpec(dupTaskId, "T2", "O2", ["tests/Poe.FeatureA.Tests"], ["dotnet test"])
    ]), "Duplicate TaskId rejected");

    var dupArtId = Guid.NewGuid();
    var (dArt, tArt) = MakeFixtureDecision(builderId, reviewerId);
    AssertContractError(ErrorCode.InvalidInput, () => coord.TranslateRoomDecisionToPlan(op, dArt with { ArtifactRefs = [new ArtifactRef(dupArtId, Sha('1')), new ArtifactRef(dupArtId, Sha('2'))] }, tArt),
        "Duplicate ArtifactId rejected");

    return Task.CompletedTask;
}

static Task CredentialPatternsBranchRefsMarkdownInjectionAndSpecCapAsync()
{
    var now = FixedNow();
    var op = new Caller(FixtureOwners()[0]);
    var builderId = Guid.NewGuid();
    var reviewerId = Guid.NewGuid();
    var coord = new EngineeringWorkflowCoordinator(new InMemoryOvernightQueueGateway(), new InMemoryWorktreeCoordinator(), new InMemoryDraftPrAuthority(),
        new EngineeringFeatureOptions(Enabled: true, OwnerActorIds: FixtureOwners()), new MutableTimeProvider(now));

    string[] secrets =
    [
        "ghp_1234567890abcdef1234567890abcdef1234",
        "OPENAI_API_KEY=sk1234567890abcdef",
        "DB_PASSWORD=hunter2secret",
        "GITHUB_ACCESS_TOKEN=xyzsecret123",
        "Bearer eyJhbGciOiJIUzI1NiJ9.payload.sig",
        "Clone from https://user:supersecret@github.com/org/repo.git"
    ];
    foreach (var s in secrets)
    {
        var (d, t) = MakeFixtureDecision(builderId, reviewerId, summary: s);
        AssertContractError(ErrorCode.Denied, () => coord.TranslateRoomDecisionToPlan(op, d, t), $"Secret denied: {s[..12]}");
    }

    foreach (var badBranch in new[] { "main", "feature/foo.", "feature/.hidden", "feature/foo.lock/bar", "feature/a..b" })
    {
        var (d, t) = MakeFixtureDecision(builderId, reviewerId, branch: badBranch);
        AssertContractError(ErrorCode.InvalidInput, () => coord.TranslateRoomDecisionToPlan(op, d, t), $"Bad branch rejected: {badBranch}");
    }
    var (badSpecD, badSpecT) = MakeFixtureDecision(builderId, reviewerId, specPath: "outside/spec.md");
    AssertContractError(ErrorCode.InvalidInput, () => coord.TranslateRoomDecisionToPlan(op, badSpecD, badSpecT), "Non-specs/ path rejected");

    var (nlTitleD, nlTitleT) = MakeFixtureDecision(builderId, reviewerId, title: "Title\n# Injected");
    AssertContractError(ErrorCode.InvalidInput, () => coord.TranslateRoomDecisionToPlan(op, nlTitleD, nlTitleT), "Multiline title rejected");
    var (btTitleD, btTitleT) = MakeFixtureDecision(builderId, reviewerId, title: "Title `injected`");
    AssertContractError(ErrorCode.InvalidInput, () => coord.TranslateRoomDecisionToPlan(op, btTitleD, btTitleT), "Backtick title rejected");

    var bigTasks = Enumerable.Range(0, 16).Select(i =>
        new EngineeringTaskSpec(Guid.NewGuid(), $"Task {i}", new string('x', 2000), [$"src/Poe.Big{i}"], ["dotnet test"], 30)).ToArray();
    var bigScope = new BranchScope("feature/big-spec", [.. Enumerable.Range(0, 16).Select(i => $"src/Poe.Big{i}")]);
    var (bigD, _) = MakeFixtureDecision(builderId, reviewerId);
    var bigCoord = new EngineeringWorkflowCoordinator(new InMemoryOvernightQueueGateway(), new InMemoryWorktreeCoordinator(), new InMemoryDraftPrAuthority(),
        new EngineeringFeatureOptions(Enabled: true, OwnerActorIds: FixtureOwners(), MaxTasksPerPlan: 16), new MutableTimeProvider(now));
    AssertContractError(ErrorCode.TooLarge, () => bigCoord.TranslateRoomDecisionToPlan(op, bigD with { BranchScope = bigScope, Summary = new string('s', 3000) }, bigTasks),
        "Oversized spec markdown >32 KiB rejected with TooLarge");

    return Task.CompletedTask;
}

static async Task IndependentReviewerThirdPartyRequiredCommandsAndFailingTestsGatePublishAsync()
{
    var now = FixedNow();
    var op = new Caller(FixtureOwners()[0]);
    var builder = new Caller(Guid.NewGuid());
    var reviewer = new Caller(Guid.NewGuid());
    var randomThirdParty = new Caller(Guid.NewGuid());
    var coord = new EngineeringWorkflowCoordinator(new InMemoryOvernightQueueGateway(), new InMemoryWorktreeCoordinator(), new InMemoryDraftPrAuthority(),
        new EngineeringFeatureOptions(Enabled: true, OwnerActorIds: FixtureOwners(), AllowDraftPrPublication: true), new MutableTimeProvider(now));

    var (dec, tasks) = MakeFixtureDecision(builder.ActorId, reviewer.ActorId);
    var p = coord.TranslateRoomDecisionToPlan(op, dec, tasks);
    p = coord.ApprovePlan(op, PlanApprovalRecord.Create(op, p, now, TimeSpan.FromMinutes(20)));
    p = await coord.QueueApprovedPlanAsync(op, p.PlanId, p.Revision, Guid.NewGuid());

    string headSha = GitSha('1');
    // Builder self-review, owner spoofing reviewer DTO, and undesignated third-party reviewer ALL denied!
    AssertContractError(ErrorCode.Denied, () => coord.SubmitIndependentReview(builder, p.PlanId, p.Revision, MakeReview(p, builder.ActorId, headSha, now)), "Builder self-review denied");
    AssertContractError(ErrorCode.Denied, () => coord.SubmitIndependentReview(op, p.PlanId, p.Revision, MakeReview(p, reviewer.ActorId, headSha, now)), "Owner spoofing designated reviewer DTO denied");
    AssertContractError(ErrorCode.Denied, () => coord.SubmitIndependentReview(randomThirdParty, p.PlanId, p.Revision, MakeReview(p, randomThirdParty.ActorId, headSha, now)), "Undesignated third-party reviewer denied");

    // Missing required task verification command (passing "echo ok" alone is NOT sufficient!)
    var missingCmd = coord.RecordTestEvidence(op, p.PlanId, p.Revision, [new TestEvidenceRecord(p.PlanId, p.PlanDigest, headSha, "echo ok", true, 0, Sha('1'), now)]);
    missingCmd = coord.SubmitIndependentReview(reviewer, missingCmd.PlanId, missingCmd.Revision, MakeReview(missingCmd, reviewer.ActorId, headSha, now));
    Assert(missingCmd.State == EngineeringPlanState.Queued && missingCmd.StatusNote == "verification.required_commands_missing",
        "Missing required task verification commands must block ReadyForDraftPr");

    // Failing test blocks ReadyForDraftPr
    var failing = coord.RecordTestEvidence(op, missingCmd.PlanId, missingCmd.Revision,
        [
            new TestEvidenceRecord(missingCmd.PlanId, missingCmd.PlanDigest, headSha, "dotnet build -c Release", true, 0, Sha('1'), now),
            new TestEvidenceRecord(missingCmd.PlanId, missingCmd.PlanDigest, headSha, "dotnet test -c Release", false, 1, Sha('2'), now)
        ]);
    Assert(failing.State == EngineeringPlanState.Queued && failing.StatusNote == "verification.tests_failed", "Failing test blocks ReadyForDraftPr");
}

static async Task InFlightConcurrencyGuardsPreventMidFlightRejectReviseDoubleQueueAndRollbackRacesAsync()
{
    var now = FixedNow();
    var op = new Caller(FixtureOwners()[0]);
    var builderId = Guid.NewGuid();
    var reviewer = new Caller(Guid.NewGuid());
    var q = new InMemoryOvernightQueueGateway();
    var wt = new InMemoryWorktreeCoordinator();
    var pr = new InMemoryDraftPrAuthority();

    var enteredWt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var releaseWt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    wt.OnAcquire = async (req, ct) =>
    {
        enteredWt.TrySetResult();
        await releaseWt.Task;
        wt.OnAcquire = null;
        return await wt.AcquireWorktreeAsync(req, ct);
    };

    var coord = new EngineeringWorkflowCoordinator(q, wt, pr, new EngineeringFeatureOptions(Enabled: true, OwnerActorIds: FixtureOwners(), AllowDraftPrPublication: true), new MutableTimeProvider(now));
    var (dec, tasks) = MakeFixtureDecision(builderId, reviewer.ActorId);
    var p = coord.ApprovePlan(op, PlanApprovalRecord.Create(op, coord.TranslateRoomDecisionToPlan(op, dec, tasks), now, TimeSpan.FromMinutes(20)));

    var queueTask = coord.QueueApprovedPlanAsync(op, p.PlanId, p.Revision, Guid.NewGuid());
    await enteredWt.Task;
    var inFlightSnap = coord.InspectPlan(op, p.PlanId)!;

    AssertContractError(ErrorCode.InvalidState, () => coord.RejectPlan(op, p.PlanId, inFlightSnap.Revision, "midflight"), "Mid-flight RejectPlan blocked");
    AssertContractError(ErrorCode.InvalidState, () => coord.RevisePlan(op, p.PlanId, inFlightSnap.Revision, dec, tasks), "Mid-flight RevisePlan blocked");
    await AssertContractErrorAsync(ErrorCode.InvalidState, () => coord.QueueApprovedPlanAsync(op, p.PlanId, inFlightSnap.Revision, Guid.NewGuid()), "Double concurrent Queue blocked");
    await AssertContractErrorAsync(ErrorCode.InvalidState, () => coord.RollbackPlanAsync(op, p.PlanId, inFlightSnap.Revision, "midflight"), "Mid-flight Rollback blocked");

    releaseWt.TrySetResult();
    var queued = await queueTask;
    Assert(queued.State == EngineeringPlanState.Queued, "Queue completes cleanly");

    var ready = VerifyAndApproveForPublish(coord, op, reviewer, queued, GitSha('7'), now);
    var enteredWithdraw = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var releaseWithdraw = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    q.OnWithdraw = async (id, pid, digest, reason, ct) =>
    {
        enteredWithdraw.TrySetResult();
        await releaseWithdraw.Task;
        q.OnWithdraw = null;
        return await q.WithdrawSpecAsync(id, pid, digest, reason, ct);
    };

    var rbTask = coord.RollbackPlanAsync(op, ready.PlanId, ready.Revision, "cancel");
    await enteredWithdraw.Task;
    var rbSnap = coord.InspectPlan(op, ready.PlanId)!;
    await AssertContractErrorAsync(ErrorCode.InvalidState, () => coord.PublishDraftPrAsync(op, ready.PlanId, rbSnap.Revision, GitSha('7'), Guid.NewGuid()),
        "Concurrent PublishDraftPrAsync during RollbackInFlight blocked");
    await AssertContractErrorAsync(ErrorCode.InvalidState, () => coord.RollbackPlanAsync(op, ready.PlanId, rbSnap.Revision, "dup"),
        "Concurrent double Rollback blocked");

    releaseWithdraw.TrySetResult();
    var rolled = await rbTask;
    Assert(rolled.State == EngineeringPlanState.RolledBack && !rolled.RollbackUnverified && pr.OpenPullCount == 0, "Rollback completed cleanly without orphaned PR");
}

static async Task QueueReceiptMismatchWithdrawsSpecAndUnverifiedWorktreeRetainsLockAsync()
{
    var now = FixedNow();
    var op = new Caller(FixtureOwners()[0]);
    var builderId = Guid.NewGuid();
    var reviewerId = Guid.NewGuid();
    var q = new InMemoryOvernightQueueGateway();
    var wt = new InMemoryWorktreeCoordinator();
    var pr = new InMemoryDraftPrAuthority();

    q.OnEnqueue = async (req, ct) =>
    {
        q.OnEnqueue = null;
        var real = await q.EnqueueSpecAsync(req, ct);
        return real with { PlanDigest = Sha('0') };
    };
    var coord = new EngineeringWorkflowCoordinator(q, wt, pr, new EngineeringFeatureOptions(Enabled: true, OwnerActorIds: FixtureOwners()), new MutableTimeProvider(now));
    var (dec1, tasks1) = MakeFixtureDecision(builderId, reviewerId, branch: "feature/c4", specPath: "specs/c23/c4.md", pathPrefix: "src/Poe.C4", testPathPrefix: "tests/Poe.C4.Tests");
    var p1 = coord.ApprovePlan(op, PlanApprovalRecord.Create(op, coord.TranslateRoomDecisionToPlan(op, dec1, tasks1), now, TimeSpan.FromMinutes(20)));
    await AssertContractErrorAsync(ErrorCode.Unavailable, () => coord.QueueApprovedPlanAsync(op, p1.PlanId, p1.Revision, Guid.NewGuid()), "Tampered queue receipt fails");
    Assert(q.ActiveCount == 0 && wt.ActiveLeaseCount == 0, "Mismatched receipt must withdraw enqueued spec AND release worktree");

    q.OnEnqueue = (_, _) => throw new IOException("queue offline");
    wt.OnRelease = (_, _, _, _) => Task.FromResult(false);
    var p1Snap = coord.InspectPlan(op, p1.PlanId)!;
    await AssertContractErrorAsync(ErrorCode.Unavailable, () => coord.QueueApprovedPlanAsync(op, p1Snap.PlanId, p1Snap.Revision, Guid.NewGuid()), "Enqueue failure");
    var stuck = coord.InspectPlan(op, p1.PlanId)!;
    Assert(stuck.RollbackUnverified && stuck.WorktreeLeaseId is not null, "Stuck worktree marked RollbackUnverified");

    await AssertContractErrorAsync(ErrorCode.InvalidState, () => coord.QueueApprovedPlanAsync(op, stuck.PlanId, stuck.Revision, Guid.NewGuid()), "Re-queueing plan with RollbackUnverified blocked");

    var (dec2, tasks2) = MakeFixtureDecision(builderId, reviewerId, branch: "feature/c3-other", specPath: "specs/c23/c3b.md", pathPrefix: "src/Poe.C4", testPathPrefix: "tests/Poe.C4Other.Tests");
    var p2 = coord.ApprovePlan(op, PlanApprovalRecord.Create(op, coord.TranslateRoomDecisionToPlan(op, dec2, tasks2), now, TimeSpan.FromMinutes(20)));
    await AssertContractErrorAsync(ErrorCode.Conflict, () => coord.QueueApprovedPlanAsync(op, p2.PlanId, p2.Revision, Guid.NewGuid()), "RollbackUnverified Approved plan MUST hold conflict lock");

    wt.OnRelease = null;
    q.OnEnqueue = null;
    var recovered = await coord.RollbackPlanAsync(op, stuck.PlanId, stuck.Revision, "retry release");
    Assert(recovered.State == EngineeringPlanState.RolledBack && !recovered.RollbackUnverified && wt.ActiveLeaseCount == 0, "Rollback retry clears stuck worktree");
    var p2Queued = await coord.QueueApprovedPlanAsync(op, p2.PlanId, p2.Revision, Guid.NewGuid());
    Assert(p2Queued.State == EngineeringPlanState.Queued, "After verified rollback, competing plan can now queue cleanly");
}

static async Task BadPrUrlNonDraftReceiptAutoCloseRollbackRetryAndCrossOperatorDeniedAsync()
{
    var now = FixedNow();
    var opA = new Caller(FixtureOwners()[0]);
    var opB = new Caller(FixtureOwners()[1]);
    var builderId = Guid.NewGuid();
    var reviewer = new Caller(Guid.NewGuid());
    var q = new InMemoryOvernightQueueGateway();
    var wt = new InMemoryWorktreeCoordinator();
    var pr = new InMemoryDraftPrAuthority();

    int closedPrCount = 0;
    pr.OnPublish = (req, _) => Task.FromResult(new DraftPrReceipt(777, "https://evil.example/phish", IsDraft: false, req.PlanId, req.PlanDigest, req.HeadSha));
    pr.OnClose = (_, num, _, _, _, _) => { if (num == 777) closedPrCount++; return Task.FromResult(true); };

    var coord = new EngineeringWorkflowCoordinator(q, wt, pr, new EngineeringFeatureOptions(Enabled: true, OwnerActorIds: FixtureOwners(), AllowDraftPrPublication: true), new MutableTimeProvider(now));
    var (dec, tasks) = MakeFixtureDecision(builderId, reviewer.ActorId);
    var p = coord.ApprovePlan(opA, PlanApprovalRecord.Create(opA, coord.TranslateRoomDecisionToPlan(opA, dec, tasks), now, TimeSpan.FromMinutes(20)));
    p = await coord.QueueApprovedPlanAsync(opA, p.PlanId, p.Revision, Guid.NewGuid());
    p = VerifyAndApproveForPublish(coord, opA, reviewer, p, GitSha('2'), now);

    await AssertContractErrorAsync(ErrorCode.Denied, () => coord.PublishDraftPrAsync(opA, p.PlanId, p.Revision, GitSha('2'), Guid.NewGuid()), "Non-draft / bad URL PR receipt denied");
    Assert(closedPrCount == 1, "Invalid PR receipt must immediately close accidentally opened PR");

    pr.OnPublish = null;
    pr.OnClose = null;
    var readyAgain = coord.InspectPlan(opA, p.PlanId)!;
    var published = await coord.PublishDraftPrAsync(opA, readyAgain.PlanId, readyAgain.Revision, GitSha('2'), Guid.NewGuid());
    Assert(published.DraftPrUrl is not null, "Valid draft PR URL populated");
    var rolled = await coord.RollbackPlanAsync(opA, published.PlanId, published.Revision, "done");
    Assert(rolled.DraftPrNumber is null && rolled.DraftPrUrl is null && !rolled.RollbackUnverified, "Rollback clears both DraftPrNumber and DraftPrUrl");

    AssertContractError(ErrorCode.Denied, () => coord.RequestAutoMergeOrDeploy(opA, p.PlanId), "Auto-merge/deploy denied");
    AssertContractError(ErrorCode.Denied, () => coord.InspectPlan(opB, p.PlanId), "Cross-operator inspect denied");
    AssertContractError(ErrorCode.Unauthorized, () => coord.InspectPlan(new Caller(Message.SystemSenderId), p.PlanId), "System caller denied");
}

static async Task LostAcknowledgementAllThreeAuthoritiesReconcileAndHoldReservationWithMaxConcurrentPlans1Async()
{
    // Codex Finding 1: Lost acknowledgement across ALL THREE authorities with MaxConcurrentPlans = 1!
    var now = FixedNow();
    var op = new Caller(FixtureOwners()[0]);
    var builderId = Guid.NewGuid();
    var reviewer = new Caller(Guid.NewGuid());

    // --- Case 1A: Worktree authority commits lease, throws before returning receipt ---
    {
        var q = new InMemoryOvernightQueueGateway();
        var wt = new InMemoryWorktreeCoordinator();
        var pr = new InMemoryDraftPrAuthority();
        var coord = new EngineeringWorkflowCoordinator(q, wt, pr, new EngineeringFeatureOptions(Enabled: true, OwnerActorIds: FixtureOwners(), MaxConcurrentPlans: 1), new MutableTimeProvider(now));

        // 1A-i) Immediate reconcile when lookup succeeds: committed lease is found and released immediately!
        wt.OnAcquire = async (req, ct) =>
        {
            wt.OnAcquire = null;
            _ = await wt.AcquireWorktreeAsync(req, ct);
            throw new IOException("lost worktree ack");
        };
        var (d0, t0) = MakeFixtureDecision(builderId, reviewer.ActorId, branch: "feature/wt-imm", specPath: "specs/c23/wt-imm.md", pathPrefix: "src/WtImm", testPathPrefix: "tests/WtImm");
        var p0 = coord.ApprovePlan(op, PlanApprovalRecord.Create(op, coord.TranslateRoomDecisionToPlan(op, d0, t0), now, TimeSpan.FromMinutes(20)));
        await AssertContractErrorAsync(ErrorCode.Unavailable, () => coord.QueueApprovedPlanAsync(op, p0.PlanId, p0.Revision, Guid.NewGuid()), "Worktree lost ack throws Unavailable");
        Assert(wt.ActiveLeaseCount == 0 && !coord.InspectPlan(op, p0.PlanId)!.RollbackUnverified,
            "Worktree lost ack with healthy lookup must immediately reconcile and release committed lease");

        // 1A-ii) Lookup ALSO fails during outage -> reservation MUST stay held under MaxConcurrentPlans=1 until verified cleanup!
        wt.OnAcquire = async (req, ct) =>
        {
            wt.OnAcquire = null;
            _ = await wt.AcquireWorktreeAsync(req, ct);
            throw new IOException("lost worktree ack");
        };
        wt.OnLookup = (_, _) => throw new IOException("worktree lookup offline");

        var (d1, t1) = MakeFixtureDecision(builderId, reviewer.ActorId, branch: "feature/wt-lost", specPath: "specs/c23/wt-lost.md", pathPrefix: "src/WtLost", testPathPrefix: "tests/WtLost");
        var p1 = coord.ApprovePlan(op, PlanApprovalRecord.Create(op, coord.TranslateRoomDecisionToPlan(op, d1, t1), now, TimeSpan.FromMinutes(20)));
        await AssertContractErrorAsync(ErrorCode.Unavailable, () => coord.QueueApprovedPlanAsync(op, p1.PlanId, p1.Revision, Guid.NewGuid()), "Worktree lost ack + lookup fail");
        var stuck = coord.InspectPlan(op, p1.PlanId)!;
        Assert(wt.ActiveLeaseCount == 1 && stuck.RollbackUnverified, "Committed lease stays live and marked RollbackUnverified");

        // Identical conflicting plan MUST NOT be admitted under MaxConcurrentPlans=1!
        var (dDup, tDup) = MakeFixtureDecision(builderId, reviewer.ActorId, branch: "feature/wt-lost", specPath: "specs/c23/wt-lost.md", pathPrefix: "src/WtLost", testPathPrefix: "tests/WtLost");
        var pDup = coord.ApprovePlan(op, PlanApprovalRecord.Create(op, coord.TranslateRoomDecisionToPlan(op, dDup, tDup), now, TimeSpan.FromMinutes(20)));
        await AssertContractErrorAsync(ErrorCode.HostBusy, () => coord.QueueApprovedPlanAsync(op, pDup.PlanId, pDup.Revision, Guid.NewGuid()), "Conflicting request blocked while worktree ack unverified");

        // Rollback while lookup still fails MUST stay RollbackUnverified and keep holding reservation!
        var rbStillStuck = await coord.RollbackPlanAsync(op, stuck.PlanId, stuck.Revision, "attempt while down");
        Assert(rbStillStuck.RollbackUnverified && wt.ActiveLeaseCount == 1, "Rollback must not report clean while worktree lookup fails");
        await AssertContractErrorAsync(ErrorCode.HostBusy, () => coord.QueueApprovedPlanAsync(op, pDup.PlanId, pDup.Revision, Guid.NewGuid()), "Reservation remains held after unverified rollback");

        // Authority recovers -> rollback reconciles by operation key, releases committed lease, frees reservation!
        wt.OnLookup = null;
        var rbVerified = await coord.RollbackPlanAsync(op, rbStillStuck.PlanId, rbStillStuck.Revision, "reconcile");
        Assert(!rbVerified.RollbackUnverified && wt.ActiveLeaseCount == 0, "Verified rollback reconciles and releases committed worktree lease");
        var admitted = await coord.QueueApprovedPlanAsync(op, pDup.PlanId, pDup.Revision, Guid.NewGuid());
        Assert(admitted.State == EngineeringPlanState.Queued && wt.ActiveLeaseCount == 1, "Next plan admitted only after verified worktree cleanup");
    }

    // --- Case 1B: Queue authority commits entry, throws before returning receipt ---
    {
        var q = new InMemoryOvernightQueueGateway();
        var wt = new InMemoryWorktreeCoordinator();
        var pr = new InMemoryDraftPrAuthority();
        var coord = new EngineeringWorkflowCoordinator(q, wt, pr, new EngineeringFeatureOptions(Enabled: true, OwnerActorIds: FixtureOwners(), MaxConcurrentPlans: 1), new MutableTimeProvider(now));

        // 1B-i) Immediate reconcile when lookup succeeds: committed queue entry is found & withdrawn immediately!
        q.OnEnqueue = async (req, ct) =>
        {
            q.OnEnqueue = null;
            _ = await q.EnqueueSpecAsync(req, ct);
            throw new IOException("lost queue ack");
        };
        var (d0, t0) = MakeFixtureDecision(builderId, reviewer.ActorId, branch: "feature/q-imm", specPath: "specs/c23/q-imm.md", pathPrefix: "src/QImm", testPathPrefix: "tests/QImm");
        var p0 = coord.ApprovePlan(op, PlanApprovalRecord.Create(op, coord.TranslateRoomDecisionToPlan(op, d0, t0), now, TimeSpan.FromMinutes(20)));
        await AssertContractErrorAsync(ErrorCode.Unavailable, () => coord.QueueApprovedPlanAsync(op, p0.PlanId, p0.Revision, Guid.NewGuid()), "Queue lost ack throws Unavailable");
        Assert(q.ActiveCount == 0 && wt.ActiveLeaseCount == 0 && !coord.InspectPlan(op, p0.PlanId)!.RollbackUnverified,
            "Queue lost ack with healthy lookup must immediately reconcile and withdraw committed entry");

        // 1B-ii) Lookup ALSO fails during outage -> reservation stays held until verified cleanup!
        q.OnEnqueue = async (req, ct) =>
        {
            q.OnEnqueue = null;
            _ = await q.EnqueueSpecAsync(req, ct);
            throw new IOException("lost queue ack");
        };
        q.OnLookup = (_, _) => throw new IOException("queue lookup offline");

        var (d1, t1) = MakeFixtureDecision(builderId, reviewer.ActorId, branch: "feature/q-lost", specPath: "specs/c23/q-lost.md", pathPrefix: "src/QLost", testPathPrefix: "tests/QLost");
        var p1 = coord.ApprovePlan(op, PlanApprovalRecord.Create(op, coord.TranslateRoomDecisionToPlan(op, d1, t1), now, TimeSpan.FromMinutes(20)));
        await AssertContractErrorAsync(ErrorCode.Unavailable, () => coord.QueueApprovedPlanAsync(op, p1.PlanId, p1.Revision, Guid.NewGuid()), "Queue lost ack + lookup fail");
        var stuck = coord.InspectPlan(op, p1.PlanId)!;
        Assert(q.ActiveCount == 1 && stuck.RollbackUnverified, "Committed queue entry stays live and marked RollbackUnverified");

        var (dDup, tDup) = MakeFixtureDecision(builderId, reviewer.ActorId, branch: "feature/q-lost", specPath: "specs/c23/q-lost.md", pathPrefix: "src/QLost", testPathPrefix: "tests/QLost");
        var pDup = coord.ApprovePlan(op, PlanApprovalRecord.Create(op, coord.TranslateRoomDecisionToPlan(op, dDup, tDup), now, TimeSpan.FromMinutes(20)));
        await AssertContractErrorAsync(ErrorCode.HostBusy, () => coord.QueueApprovedPlanAsync(op, pDup.PlanId, pDup.Revision, Guid.NewGuid()), "Conflicting request blocked while queue ack unverified");

        var rbStillStuck = await coord.RollbackPlanAsync(op, stuck.PlanId, stuck.Revision, "attempt while down");
        Assert(rbStillStuck.RollbackUnverified && q.ActiveCount == 1, "Rollback must not report clean while queue lookup fails");
        await AssertContractErrorAsync(ErrorCode.HostBusy, () => coord.QueueApprovedPlanAsync(op, pDup.PlanId, pDup.Revision, Guid.NewGuid()), "Reservation remains held after unverified queue rollback");

        q.OnLookup = null;
        var rbVerified = await coord.RollbackPlanAsync(op, rbStillStuck.PlanId, rbStillStuck.Revision, "reconcile");
        Assert(!rbVerified.RollbackUnverified && q.ActiveCount == 0 && wt.ActiveLeaseCount == 0, "Verified rollback reconciles and withdraws committed queue entry");
        var admitted = await coord.QueueApprovedPlanAsync(op, pDup.PlanId, pDup.Revision, Guid.NewGuid());
        Assert(admitted.State == EngineeringPlanState.Queued && q.ActiveCount == 1, "Next plan admitted only after verified queue cleanup");
    }

    // --- Case 1C: Draft PR authority commits PR, throws before returning receipt ---
    {
        var q = new InMemoryOvernightQueueGateway();
        var wt = new InMemoryWorktreeCoordinator();
        var pr = new InMemoryDraftPrAuthority();
        var coord = new EngineeringWorkflowCoordinator(q, wt, pr, new EngineeringFeatureOptions(Enabled: true, OwnerActorIds: FixtureOwners(), AllowDraftPrPublication: true, MaxConcurrentPlans: 1), new MutableTimeProvider(now));

        var (d1, t1) = MakeFixtureDecision(builderId, reviewer.ActorId, branch: "feature/pr-lost", specPath: "specs/c23/pr-lost.md", pathPrefix: "src/PrLost", testPathPrefix: "tests/PrLost");
        var p1 = coord.ApprovePlan(op, PlanApprovalRecord.Create(op, coord.TranslateRoomDecisionToPlan(op, d1, t1), now, TimeSpan.FromMinutes(20)));
        p1 = await coord.QueueApprovedPlanAsync(op, p1.PlanId, p1.Revision, Guid.NewGuid());
        string sha = GitSha('e');
        p1 = VerifyAndApproveForPublish(coord, op, reviewer, p1, sha, now);

        // 1C-i) Immediate reconcile when lookup succeeds: committed PR is found & closed immediately!
        pr.OnPublish = async (req, ct) =>
        {
            pr.OnPublish = null;
            _ = await pr.PublishDraftPrAsync(req, ct);
            throw new IOException("lost pr ack");
        };
        await AssertContractErrorAsync(ErrorCode.Unavailable, () => coord.PublishDraftPrAsync(op, p1.PlanId, p1.Revision, sha, Guid.NewGuid()), "PR lost ack throws Unavailable");
        var afterImm = coord.InspectPlan(op, p1.PlanId)!;
        Assert(pr.OpenPullCount == 0 && !afterImm.RollbackUnverified, "PR lost ack with healthy lookup immediately reconciles and closes committed PR");

        // 1C-ii) Lookup ALSO fails during outage -> reservation stays held until verified PR cleanup!
        pr.OnPublish = async (req, ct) =>
        {
            pr.OnPublish = null;
            _ = await pr.PublishDraftPrAsync(req, ct);
            throw new IOException("lost pr ack");
        };
        pr.OnLookup = (_, _) => throw new IOException("pr lookup offline");
        await AssertContractErrorAsync(ErrorCode.Unavailable, () => coord.PublishDraftPrAsync(op, afterImm.PlanId, afterImm.Revision, sha, Guid.NewGuid()), "PR lost ack + lookup fail");
        var stuck = coord.InspectPlan(op, p1.PlanId)!;
        Assert(pr.OpenPullCount == 1 && stuck.RollbackUnverified, "Committed PR stays open and marked RollbackUnverified");

        var (dDup, tDup) = MakeFixtureDecision(builderId, reviewer.ActorId, branch: "feature/pr-lost", specPath: "specs/c23/pr-lost.md", pathPrefix: "src/PrLost", testPathPrefix: "tests/PrLost");
        var pDup = coord.ApprovePlan(op, PlanApprovalRecord.Create(op, coord.TranslateRoomDecisionToPlan(op, dDup, tDup), now, TimeSpan.FromMinutes(20)));

        var rbStillStuck = await coord.RollbackPlanAsync(op, stuck.PlanId, stuck.Revision, "attempt while down");
        Assert(rbStillStuck.RollbackUnverified && pr.OpenPullCount == 1, "Rollback must not report clean while PR lookup fails");
        await AssertContractErrorAsync(ErrorCode.HostBusy, () => coord.QueueApprovedPlanAsync(op, pDup.PlanId, pDup.Revision, Guid.NewGuid()), "Conflicting request blocked while PR cleanup unverified");

        pr.OnLookup = null;
        var rbVerified = await coord.RollbackPlanAsync(op, rbStillStuck.PlanId, rbStillStuck.Revision, "reconcile");
        Assert(!rbVerified.RollbackUnverified && pr.OpenPullCount == 0 && q.ActiveCount == 0 && wt.ActiveLeaseCount == 0,
            "Verified rollback reconciles and closes committed PR and clears all resources");
        var admitted = await coord.QueueApprovedPlanAsync(op, pDup.PlanId, pDup.Revision, Guid.NewGuid());
        Assert(admitted.State == EngineeringPlanState.Queued, "Next plan admitted only after verified PR cleanup");
    }
}

static async Task StaleEvidenceWrongPlanWrongHeadAndBuilderSelfAttestationRefusedAsync()
{
    // Codex Finding 2: owning builder supplies month-old tests, unrelated plan/head evidence, or spoofed review DTO -> ALL REFUSED!
    var now = FixedNow();
    var clock = new MutableTimeProvider(now);
    var op = new Caller(FixtureOwners()[0]);
    var builder = new Caller(Guid.NewGuid());
    var reviewer = new Caller(Guid.NewGuid());
    var coord = new EngineeringWorkflowCoordinator(new InMemoryOvernightQueueGateway(), new InMemoryWorktreeCoordinator(), new InMemoryDraftPrAuthority(),
        new EngineeringFeatureOptions(Enabled: true, OwnerActorIds: FixtureOwners(), AllowDraftPrPublication: true), clock);

    var (dec, tasks) = MakeFixtureDecision(builder.ActorId, reviewer.ActorId);
    var plan = coord.TranslateRoomDecisionToPlan(op, dec, tasks);
    plan = coord.ApprovePlan(op, PlanApprovalRecord.Create(op, plan, now, TimeSpan.FromMinutes(20)));
    plan = await coord.QueueApprovedPlanAsync(op, plan.PlanId, plan.Revision, Guid.NewGuid());

    string shaA = GitSha('a');
    string shaB = GitSha('b');

    // 1) Month-old test evidence (RecordedUtc < QueuedUtc) refused!
    AssertContractError(ErrorCode.Denied,
        () => coord.RecordTestEvidence(op, plan.PlanId, plan.Revision, PassingEvidence(plan, shaA, now.AddDays(-30))),
        "Month-old pre-queue test evidence must be refused");

    // 2) Future-dated test evidence refused!
    AssertContractError(ErrorCode.Denied,
        () => coord.RecordTestEvidence(op, plan.PlanId, plan.Revision, PassingEvidence(plan, shaA, now.AddMinutes(5))),
        "Future-dated test evidence must be refused");

    // 3) Evidence bound to another PlanId or wrong PlanDigest refused!
    AssertContractError(ErrorCode.Denied,
        () => coord.RecordTestEvidence(op, plan.PlanId, plan.Revision,
            [new TestEvidenceRecord(Guid.NewGuid(), plan.PlanDigest, shaA, "dotnet build -c Release", true, 0, Sha('8'), now)]),
        "Evidence for wrong PlanId refused");
    AssertContractError(ErrorCode.Denied,
        () => coord.RecordTestEvidence(op, plan.PlanId, plan.Revision,
            [new TestEvidenceRecord(plan.PlanId, Sha('f'), shaA, "dotnet build -c Release", true, 0, Sha('8'), now)]),
        "Evidence for wrong PlanDigest refused");

    // 4) Mixed head SHAs in a single test-evidence batch refused!
    AssertContractError(ErrorCode.InvalidInput,
        () => coord.RecordTestEvidence(op, plan.PlanId, plan.Revision,
            [
                new TestEvidenceRecord(plan.PlanId, plan.PlanDigest, shaA, "dotnet build -c Release", true, 0, Sha('8'), now),
                new TestEvidenceRecord(plan.PlanId, plan.PlanDigest, shaB, "dotnet test -c Release", true, 0, Sha('9'), now)
            ]),
        "Mixed head SHAs in evidence batch refused");

    // 5) Owning builder attempting self-attestation by supplying a ReviewHandoffRecord naming designated reviewer -> REFUSED!
    AssertContractError(ErrorCode.Denied,
        () => coord.SubmitIndependentReview(builder, plan.PlanId, plan.Revision, MakeReview(plan, reviewer.ActorId, shaA, now)),
        "Builder self-attestation naming designated reviewer in DTO must be refused");
    AssertContractError(ErrorCode.Denied,
        () => coord.SubmitIndependentReview(builder, plan.PlanId, plan.Revision, MakeReview(plan, builder.ActorId, shaA, now)),
        "Builder self-attestation naming self must be refused");

    // 6) Stale-head review / evidence mismatch: tests for shaA + independent review for shaB -> NOT ReadyForDraftPr, neither SHA can publish!
    var withTestsA = coord.RecordTestEvidence(op, plan.PlanId, plan.Revision, PassingEvidence(plan, shaA, now));
    var mismatchedRev = coord.SubmitIndependentReview(reviewer, withTestsA.PlanId, withTestsA.Revision, MakeReview(withTestsA, reviewer.ActorId, shaB, now));
    Assert(mismatchedRev.State == EngineeringPlanState.Queued && mismatchedRev.StatusNote == "verification.head_sha_mismatch",
        $"Evidence/review head SHA mismatch must stay Queued, got {mismatchedRev.State}/{mismatchedRev.StatusNote}");
    await AssertContractErrorAsync(ErrorCode.InvalidState, () => coord.PublishDraftPrAsync(op, mismatchedRev.PlanId, mismatchedRev.Revision, shaA, Guid.NewGuid()), "Cannot publish shaA without review for shaA");
    await AssertContractErrorAsync(ErrorCode.InvalidState, () => coord.PublishDraftPrAsync(op, mismatchedRev.PlanId, mismatchedRev.Revision, shaB, Guid.NewGuid()), "Cannot publish shaB without tests for shaB");

    // 7) Review for shaA matches shaA tests -> ReadyForDraftPr; publishing shaB fails with StaleRevision;
    //    submitting new test evidence for shaB invalidates shaA review back to Queued!
    var readyA = coord.SubmitIndependentReview(reviewer, mismatchedRev.PlanId, mismatchedRev.Revision, MakeReview(mismatchedRev, reviewer.ActorId, shaA, now));
    Assert(readyA.State == EngineeringPlanState.ReadyForDraftPr && readyA.ReviewedHeadSha == shaA, "Matching shaA tests + authenticated review becomes ReadyForDraftPr");
    await AssertContractErrorAsync(ErrorCode.StaleRevision, () => coord.PublishDraftPrAsync(op, readyA.PlanId, readyA.Revision, shaB, Guid.NewGuid()), "Publishing unreviewed head shaB fails StaleRevision");

    var updatedTestsB = coord.RecordTestEvidence(op, readyA.PlanId, readyA.Revision, PassingEvidence(readyA, shaB, now));
    Assert(updatedTestsB.State == EngineeringPlanState.Queued && updatedTestsB.ReviewedHeadSha is null,
        "Recording new head evidence must invalidate old head review");
    await AssertContractErrorAsync(ErrorCode.InvalidState, () => coord.PublishDraftPrAsync(op, updatedTestsB.PlanId, updatedTestsB.Revision, shaA, Guid.NewGuid()), "Invalidated shaA cannot publish");

    // 8) Independent review for shaB now allows publishing shaB cleanly!
    var readyB = coord.SubmitIndependentReview(reviewer, updatedTestsB.PlanId, updatedTestsB.Revision, MakeReview(updatedTestsB, reviewer.ActorId, shaB, now));
    var pubB = await coord.PublishDraftPrAsync(op, readyB.PlanId, readyB.Revision, shaB, Guid.NewGuid());
    Assert(pubB.State == EngineeringPlanState.PublishedDraftPr, "Matched authenticated review + bound evidence for shaB publishes cleanly");
}

static async Task WorktreeBranchMismatchRejectedBeforeEnqueueAndRetainsLeaseForCleanupAsync()
{
    // Codex Finding 3: worktree returning wrong branch rejected BEFORE enqueue, lease identity validated & retained for cleanup!
    var now = FixedNow();
    var op = new Caller(FixtureOwners()[0]);
    var builderId = Guid.NewGuid();
    var reviewerId = Guid.NewGuid();
    var q = new InMemoryOvernightQueueGateway();
    var wt = new InMemoryWorktreeCoordinator();
    var pr = new InMemoryDraftPrAuthority();

    int enqueueCalls = 0;
    Guid observedLeaseIdInQueue = Guid.Empty;
    q.OnEnqueue = async (req, ct) =>
    {
        enqueueCalls++;
        observedLeaseIdInQueue = req.WorktreeLeaseId;
        q.OnEnqueue = null;
        return await q.EnqueueSpecAsync(req, ct);
    };

    // 1) Mismatched branch with working release -> Denied, zero enqueue calls, lease released!
    wt.OnAcquire = async (req, ct) =>
    {
        wt.OnAcquire = null;
        var real = await wt.AcquireWorktreeAsync(req, ct);
        return real with { BranchName = "feature/unapproved" };
    };
    var coord = new EngineeringWorkflowCoordinator(q, wt, pr, new EngineeringFeatureOptions(Enabled: true, OwnerActorIds: FixtureOwners()), new MutableTimeProvider(now));
    var (dec1, tasks1) = MakeFixtureDecision(builderId, reviewerId, branch: "feature/approved", specPath: "specs/c23/b1.md", pathPrefix: "src/B1", testPathPrefix: "tests/B1");
    var p1 = coord.ApprovePlan(op, PlanApprovalRecord.Create(op, coord.TranslateRoomDecisionToPlan(op, dec1, tasks1), now, TimeSpan.FromMinutes(20)));
    await AssertContractErrorAsync(ErrorCode.Denied, () => coord.QueueApprovedPlanAsync(op, p1.PlanId, p1.Revision, Guid.NewGuid()), "Mismatched worktree branch must be Denied");
    Assert(enqueueCalls == 0 && q.ActiveCount == 0 && wt.ActiveLeaseCount == 0,
        "Mismatched branch must be rejected BEFORE enqueue and immediately release the bad lease");

    // 2) Mismatched branch where release fails -> retains WorktreeLeaseId for later RollbackPlanAsync cleanup!
    Guid badLeaseId = Guid.Empty;
    wt.OnAcquire = async (req, ct) =>
    {
        wt.OnAcquire = null;
        var real = await wt.AcquireWorktreeAsync(req, ct);
        badLeaseId = real.LeaseId;
        return real with { BranchName = "feature/unapproved" };
    };
    wt.OnRelease = (_, _, _, _) => Task.FromResult(false);
    var p1Snap = coord.InspectPlan(op, p1.PlanId)!;
    await AssertContractErrorAsync(ErrorCode.Denied, () => coord.QueueApprovedPlanAsync(op, p1Snap.PlanId, p1Snap.Revision, Guid.NewGuid()), "Mismatched branch with failed release Denied");
    var stuck = coord.InspectPlan(op, p1.PlanId)!;
    Assert(enqueueCalls == 0 && stuck.RollbackUnverified && stuck.WorktreeLeaseId == badLeaseId && wt.ActiveLeaseCount == 1,
        "Failed cleanup of mismatched lease must retain lease identity and RollbackUnverified");

    wt.OnRelease = null;
    var cleaned = await coord.RollbackPlanAsync(op, stuck.PlanId, stuck.Revision, "release bad branch lease");
    Assert(!cleaned.RollbackUnverified && cleaned.WorktreeLeaseId is null && wt.ActiveLeaseCount == 0,
        "Rollback cleans up retained mismatched-branch lease");

    // 3) Valid lease passes validated WorktreeLeaseId into OvernightQueueRequest!
    var (dec2, tasks2) = MakeFixtureDecision(builderId, reviewerId, branch: "feature/approved", specPath: "specs/c23/b2.md", pathPrefix: "src/B2", testPathPrefix: "tests/B2");
    var p2 = coord.ApprovePlan(op, PlanApprovalRecord.Create(op, coord.TranslateRoomDecisionToPlan(op, dec2, tasks2), now, TimeSpan.FromMinutes(20)));
    var q2 = await coord.QueueApprovedPlanAsync(op, p2.PlanId, p2.Revision, Guid.NewGuid());
    Assert(enqueueCalls == 1 && observedLeaseIdInQueue != Guid.Empty && observedLeaseIdInQueue == q2.WorktreeLeaseId,
        "OvernightQueueRequest must carry the validated WorktreeLeaseId");
}

static async Task OverlappingSpecVsWritableScopeAndGitRefBranchPrefixConflictsBlockedAsync()
{
    // Codex Finding 4: spec path vs writable scope overlap (both directions) AND Git ref D/F branch overlap (both directions)!
    var now = FixedNow();
    var op = new Caller(FixtureOwners()[0]);
    var builderId = Guid.NewGuid();
    var reviewerId = Guid.NewGuid();
    var coord = new EngineeringWorkflowCoordinator(new InMemoryOvernightQueueGateway(), new InMemoryWorktreeCoordinator(), new InMemoryDraftPrAuthority(),
        new EngineeringFeatureOptions(Enabled: true, OwnerActorIds: FixtureOwners(), MaxConcurrentPlans: 8), new MutableTimeProvider(now));

    // 1) Reserve specs/shared/task.md as SpecRelativePath -> requesting specs/shared as writable AllowedPathPrefix MUST Conflict!
    var (dSpec, tSpec) = MakeFixtureDecision(builderId, reviewerId, branch: "feature/spec-holder", specPath: "specs/shared/task.md", pathPrefix: "src/S1", testPathPrefix: "tests/S1");
    var pSpec = coord.ApprovePlan(op, PlanApprovalRecord.Create(op, coord.TranslateRoomDecisionToPlan(op, dSpec, tSpec), now, TimeSpan.FromMinutes(20)));
    pSpec = await coord.QueueApprovedPlanAsync(op, pSpec.PlanId, pSpec.Revision, Guid.NewGuid());

    var (dWritableDir, tWritableDir) = MakeFixtureDecision(builderId, reviewerId, branch: "feature/scope-writer", specPath: "specs/other/plan2.md", pathPrefix: "specs/shared", testPathPrefix: "tests/S2");
    var pWritableDir = coord.ApprovePlan(op, PlanApprovalRecord.Create(op, coord.TranslateRoomDecisionToPlan(op, dWritableDir, tWritableDir), now, TimeSpan.FromMinutes(20)));
    await AssertContractErrorAsync(ErrorCode.Conflict, () => coord.QueueApprovedPlanAsync(op, pWritableDir.PlanId, pWritableDir.Revision, Guid.NewGuid()),
        "Writable scope specs/shared must conflict with reserved spec specs/shared/task.md");

    // 2) Reverse direction: reserve specs/dir2 as writable scope -> requesting specs/dir2/task.md as SpecRelativePath MUST Conflict!
    var (dDir2, tDir2) = MakeFixtureDecision(builderId, reviewerId, branch: "feature/dir2-writer", specPath: "specs/unrelated/dir2.md", pathPrefix: "specs/dir2", testPathPrefix: "tests/Dir2");
    var pDir2 = coord.ApprovePlan(op, PlanApprovalRecord.Create(op, coord.TranslateRoomDecisionToPlan(op, dDir2, tDir2), now, TimeSpan.FromMinutes(20)));
    pDir2 = await coord.QueueApprovedPlanAsync(op, pDir2.PlanId, pDir2.Revision, Guid.NewGuid());

    var (dSpecInDir2, tSpecInDir2) = MakeFixtureDecision(builderId, reviewerId, branch: "feature/dir2-spec", specPath: "specs/dir2/task.md", pathPrefix: "src/Dir2Spec", testPathPrefix: "tests/Dir2Spec");
    var pSpecInDir2 = coord.ApprovePlan(op, PlanApprovalRecord.Create(op, coord.TranslateRoomDecisionToPlan(op, dSpecInDir2, tSpecInDir2), now, TimeSpan.FromMinutes(20)));
    await AssertContractErrorAsync(ErrorCode.Conflict, () => coord.QueueApprovedPlanAsync(op, pSpecInDir2.PlanId, pSpecInDir2.Revision, Guid.NewGuid()),
        "Spec specs/dir2/task.md must conflict with reserved writable scope specs/dir2");

    // 3) Git ref D/F conflict: feature/a active -> feature/a/b MUST Conflict!
    var (dA, tA) = MakeFixtureDecision(builderId, reviewerId, branch: "feature/a", specPath: "specs/git/a.md", pathPrefix: "src/GitA", testPathPrefix: "tests/GitA");
    var pA = coord.ApprovePlan(op, PlanApprovalRecord.Create(op, coord.TranslateRoomDecisionToPlan(op, dA, tA), now, TimeSpan.FromMinutes(20)));
    pA = await coord.QueueApprovedPlanAsync(op, pA.PlanId, pA.Revision, Guid.NewGuid());

    var (dAB, tAB) = MakeFixtureDecision(builderId, reviewerId, branch: "feature/a/b", specPath: "specs/git/ab.md", pathPrefix: "src/GitAB", testPathPrefix: "tests/GitAB");
    var pAB = coord.ApprovePlan(op, PlanApprovalRecord.Create(op, coord.TranslateRoomDecisionToPlan(op, dAB, tAB), now, TimeSpan.FromMinutes(20)));
    await AssertContractErrorAsync(ErrorCode.Conflict, () => coord.QueueApprovedPlanAsync(op, pAB.PlanId, pAB.Revision, Guid.NewGuid()),
        "Git ref D/F conflict: feature/a/b must conflict with feature/a");

    // 4) Reverse Git ref D/F conflict: feature/x/y active -> feature/x MUST Conflict!
    var (dXY, tXY) = MakeFixtureDecision(builderId, reviewerId, branch: "feature/x/y", specPath: "specs/git/xy.md", pathPrefix: "src/GitXY", testPathPrefix: "tests/GitXY");
    var pXY = coord.ApprovePlan(op, PlanApprovalRecord.Create(op, coord.TranslateRoomDecisionToPlan(op, dXY, tXY), now, TimeSpan.FromMinutes(20)));
    pXY = await coord.QueueApprovedPlanAsync(op, pXY.PlanId, pXY.Revision, Guid.NewGuid());

    var (dX, tX) = MakeFixtureDecision(builderId, reviewerId, branch: "feature/x", specPath: "specs/git/x.md", pathPrefix: "src/GitX", testPathPrefix: "tests/GitX");
    var pX = coord.ApprovePlan(op, PlanApprovalRecord.Create(op, coord.TranslateRoomDecisionToPlan(op, dX, tX), now, TimeSpan.FromMinutes(20)));
    await AssertContractErrorAsync(ErrorCode.Conflict, () => coord.QueueApprovedPlanAsync(op, pX.PlanId, pX.Revision, Guid.NewGuid()),
        "Git ref D/F conflict: feature/x must conflict with feature/x/y");
}

static async Task ClockAdvanceDuringLeaseAcquisitionBlocksEnqueueAndFiveByEightCommandPlanPublishesAsync()
{
    // Codex additional boundary cases:
    // 1) Advancing clock past approval expiry during AcquireWorktreeAsync blocks enqueue & releases lease.
    // 2) Five-task plan with 8 distinct verification commands per task (40 total) translates, verifies, and publishes cleanly!
    var now = FixedNow();
    var clock = new MutableTimeProvider(now);
    var op = new Caller(FixtureOwners()[0]);
    var builderId = Guid.NewGuid();
    var reviewer = new Caller(Guid.NewGuid());
    var q = new InMemoryOvernightQueueGateway();
    var wt = new InMemoryWorktreeCoordinator();
    var pr = new InMemoryDraftPrAuthority();

    int enqueueCalls = 0;
    q.OnEnqueue = async (req, ct) =>
    {
        enqueueCalls++;
        return await q.EnqueueSpecAsync(req, ct);
    };
    wt.OnAcquire = async (req, ct) =>
    {
        wt.OnAcquire = null;
        var lease = await wt.AcquireWorktreeAsync(req, ct);
        clock.Advance(TimeSpan.FromMinutes(15)); // Approval expires during lease acquisition!
        return lease;
    };

    var coord = new EngineeringWorkflowCoordinator(q, wt, pr, new EngineeringFeatureOptions(Enabled: true, OwnerActorIds: FixtureOwners(), AllowDraftPrPublication: true), clock);
    var (dExp, tExp) = MakeFixtureDecision(builderId, reviewer.ActorId, branch: "feature/exp-race", specPath: "specs/c23/exp.md", pathPrefix: "src/Exp", testPathPrefix: "tests/Exp");
    var pExp = coord.ApprovePlan(op, PlanApprovalRecord.Create(op, coord.TranslateRoomDecisionToPlan(op, dExp, tExp), now, TimeSpan.FromMinutes(10)));
    await AssertContractErrorAsync(ErrorCode.Denied, () => coord.QueueApprovedPlanAsync(op, pExp.PlanId, pExp.Revision, Guid.NewGuid()),
        "Approval expiring during worktree acquisition must deny before enqueue");
    Assert(enqueueCalls == 0 && q.ActiveCount == 0 && wt.ActiveLeaseCount == 0,
        "Expired approval during lease acquisition must make zero enqueue calls and release acquired worktree");

    // 2) 5 tasks x 8 distinct commands/task = 40 distinct commands -> accepted AND publishable under consistent 128-row ceiling!
    q.OnEnqueue = null;
    var fiveTasks = Enumerable.Range(1, 5).Select(i => new EngineeringTaskSpec(
        Guid.NewGuid(),
        $"Task {i}",
        $"Implement module {i}",
        [$"src/Mod{i}"],
        [.. Enumerable.Range(1, 8).Select(c => $"dotnet test tests/Mod{i}.Tests --filter Case{c}")],
        20)).ToImmutableArray();

    var fiveDecision = new RoomDecisionInput(
        ProjectId: Guid.NewGuid(),
        RoomId: Guid.NewGuid(),
        RoomVersion: 1,
        TurnId: Guid.NewGuid(),
        DecisionMessageId: Guid.NewGuid(),
        Title: "Five Task Forty Command Plan",
        Summary: "Verifies command and evidence ceilings are consistent.",
        Target: new RepositoryTarget("saljoki", "poe-win"),
        BranchScope: new BranchScope("feature/five-by-eight", [.. Enumerable.Range(1, 5).Select(i => $"src/Mod{i}")]),
        SpecRelativePath: "specs/c23/five-by-eight.md",
        Classification: Classification.Private,
        BuilderActorId: builderId,
        IndependentReviewerId: reviewer.ActorId,
        ArtifactRefs: []);

    var fivePlan = coord.TranslateRoomDecisionToPlan(op, fiveDecision, fiveTasks);
    fivePlan = coord.ApprovePlan(op, PlanApprovalRecord.Create(op, fivePlan, clock.GetUtcNow(), TimeSpan.FromMinutes(30)));
    fivePlan = await coord.QueueApprovedPlanAsync(op, fivePlan.PlanId, fivePlan.Revision, Guid.NewGuid());

    string fortySha = GitSha('9');
    var fortyEvidence = fiveTasks
        .SelectMany(t => t.VerificationCommands)
        .Select(cmd => new TestEvidenceRecord(fivePlan.PlanId, fivePlan.PlanDigest, fortySha, cmd, true, 0, Sha('7'), clock.GetUtcNow()))
        .ToImmutableArray();
    Assert(fortyEvidence.Length == 40, "Expected 40 distinct verification evidence records");

    var withForty = coord.RecordTestEvidence(op, fivePlan.PlanId, fivePlan.Revision, fortyEvidence);
    var reviewedForty = coord.SubmitIndependentReview(reviewer, withForty.PlanId, withForty.Revision, MakeReview(withForty, reviewer.ActorId, fortySha, clock.GetUtcNow()));
    Assert(reviewedForty.State == EngineeringPlanState.ReadyForDraftPr, "40-command plan must reach ReadyForDraftPr");

    var pubForty = await coord.PublishDraftPrAsync(op, reviewedForty.PlanId, reviewedForty.Revision, fortySha, Guid.NewGuid());
    Assert(pubForty.State == EngineeringPlanState.PublishedDraftPr && pr.OpenPullCount == 1, "40-command plan must publish Draft PR cleanly");
}

static async Task ConflictingOperationKeyNeverCleansUpAnotherPlansQueueOrDraftPrAsync()
{
    // Codex Round-2 Finding 1: conflicting caller-supplied operation key MUST NOT withdraw/close another plan's live resource!
    var now = FixedNow();
    var opA = new Caller(FixtureOwners()[0]);
    var opB = new Caller(FixtureOwners()[1]);
    var builderId = Guid.NewGuid();
    var reviewer = new Caller(Guid.NewGuid());

    // 1) Queue key collision: same coordinator AND separate coordinator sharing the same queue authority!
    {
        var q = new InMemoryOvernightQueueGateway();
        var wt = new InMemoryWorktreeCoordinator();
        var pr = new InMemoryDraftPrAuthority();
        var coord1 = new EngineeringWorkflowCoordinator(q, wt, pr, new EngineeringFeatureOptions(Enabled: true, OwnerActorIds: FixtureOwners(), MaxConcurrentPlans: 4), new MutableTimeProvider(now));
        var coord2 = new EngineeringWorkflowCoordinator(q, wt, pr, new EngineeringFeatureOptions(Enabled: true, OwnerActorIds: FixtureOwners(), MaxConcurrentPlans: 4), new MutableTimeProvider(now));

        Guid sharedKey = Guid.NewGuid();
        var (dA, tA) = MakeFixtureDecision(builderId, reviewer.ActorId, branch: "feature/key-a", specPath: "specs/key/a.md", pathPrefix: "src/KeyA", testPathPrefix: "tests/KeyA");
        var pA = coord1.ApprovePlan(opA, PlanApprovalRecord.Create(opA, coord1.TranslateRoomDecisionToPlan(opA, dA, tA), now, TimeSpan.FromMinutes(20)));
        pA = await coord1.QueueApprovedPlanAsync(opA, pA.PlanId, pA.Revision, sharedKey);
        Assert(q.ActiveCount == 1 && wt.ActiveLeaseCount == 1, "Plan A queued cleanly");

        // Same coordinator, disjoint Plan B reusing sharedKey -> Conflict, Plan A MUST remain active!
        var (dB1, tB1) = MakeFixtureDecision(builderId, reviewer.ActorId, branch: "feature/key-b1", specPath: "specs/key/b1.md", pathPrefix: "src/KeyB1", testPathPrefix: "tests/KeyB1");
        var pB1 = coord1.ApprovePlan(opB, PlanApprovalRecord.Create(opB, coord1.TranslateRoomDecisionToPlan(opB, dB1, tB1), now, TimeSpan.FromMinutes(20)));
        await AssertContractErrorAsync(ErrorCode.Conflict, () => coord1.QueueApprovedPlanAsync(opB, pB1.PlanId, pB1.Revision, sharedKey),
            "Same-coordinator duplicate queue key must fail with Conflict");
        Assert(q.ActiveCount == 1 && wt.ActiveLeaseCount == 1, "Plan A's queue entry & worktree must remain active after same-coordinator conflict");

        // Separate coordinator sharing the same authority (exercises catch-path reconciliation on authority Conflict!) -> Plan A MUST STILL remain active!
        var (dB2, tB2) = MakeFixtureDecision(builderId, reviewer.ActorId, branch: "feature/key-b2", specPath: "specs/key/b2.md", pathPrefix: "src/KeyB2", testPathPrefix: "tests/KeyB2");
        var pB2 = coord2.ApprovePlan(opB, PlanApprovalRecord.Create(opB, coord2.TranslateRoomDecisionToPlan(opB, dB2, tB2), now, TimeSpan.FromMinutes(20)));
        await AssertContractErrorAsync(ErrorCode.Conflict, () => coord2.QueueApprovedPlanAsync(opB, pB2.PlanId, pB2.Revision, sharedKey),
            "Cross-coordinator duplicate queue key must fail with Conflict");
        Assert(q.ActiveCount == 1 && wt.ActiveLeaseCount == 1,
            "Plan A's queue entry must remain active (active=1) after Plan B's conflicting queue catch path");
    }

    // 2) Publish key collision between TWO distinct owners in the same repo (same coordinator AND separate coordinator sharing PR authority)!
    {
        var q = new InMemoryOvernightQueueGateway();
        var wt = new InMemoryWorktreeCoordinator();
        var pr = new InMemoryDraftPrAuthority();
        var opts = new EngineeringFeatureOptions(Enabled: true, OwnerActorIds: FixtureOwners(), AllowDraftPrPublication: true, MaxConcurrentPlans: 4);
        var coord1 = new EngineeringWorkflowCoordinator(q, wt, pr, opts, new MutableTimeProvider(now));
        var coord2 = new EngineeringWorkflowCoordinator(q, wt, pr, opts, new MutableTimeProvider(now));

        Guid sharedPubKey = Guid.NewGuid();
        string shaA = GitSha('a');
        string shaB = GitSha('b');

        var (dA, tA) = MakeFixtureDecision(builderId, reviewer.ActorId, branch: "feature/pub-a", specPath: "specs/pub/a.md", pathPrefix: "src/PubA", testPathPrefix: "tests/PubA");
        var pA = coord1.ApprovePlan(opA, PlanApprovalRecord.Create(opA, coord1.TranslateRoomDecisionToPlan(opA, dA, tA), now, TimeSpan.FromMinutes(20)));
        pA = await coord1.QueueApprovedPlanAsync(opA, pA.PlanId, pA.Revision, Guid.NewGuid());
        pA = VerifyAndApproveForPublish(coord1, opA, reviewer, pA, shaA, now);
        pA = await coord1.PublishDraftPrAsync(opA, pA.PlanId, pA.Revision, shaA, sharedPubKey);
        Assert(pA.State == EngineeringPlanState.PublishedDraftPr && pr.OpenPullCount == 1, "Owner A published Draft PR");

        // Owner B on same coordinator reuses sharedPubKey -> Conflict, Owner A's Draft PR remains open!
        var (dB1, tB1) = MakeFixtureDecision(builderId, reviewer.ActorId, branch: "feature/pub-b1", specPath: "specs/pub/b1.md", pathPrefix: "src/PubB1", testPathPrefix: "tests/PubB1");
        var pB1 = coord1.ApprovePlan(opB, PlanApprovalRecord.Create(opB, coord1.TranslateRoomDecisionToPlan(opB, dB1, tB1), now, TimeSpan.FromMinutes(20)));
        pB1 = await coord1.QueueApprovedPlanAsync(opB, pB1.PlanId, pB1.Revision, Guid.NewGuid());
        pB1 = VerifyAndApproveForPublish(coord1, opB, reviewer, pB1, shaB, now);
        await AssertContractErrorAsync(ErrorCode.Conflict, () => coord1.PublishDraftPrAsync(opB, pB1.PlanId, pB1.Revision, shaB, sharedPubKey),
            "Same-coordinator duplicate publish key by Owner B must fail with Conflict");
        Assert(pr.OpenPullCount == 1 && coord1.InspectPlan(opA, pA.PlanId)!.State == EngineeringPlanState.PublishedDraftPr,
            "Owner A's Draft PR must remain open after Owner B's same-coordinator conflict");

        // Owner B on a SEPARATE coordinator sharing the same PR authority reuses sharedPubKey -> exercises catch-path reconciliation!
        var (dB2, tB2) = MakeFixtureDecision(builderId, reviewer.ActorId, branch: "feature/pub-b2", specPath: "specs/pub/b2.md", pathPrefix: "src/PubB2", testPathPrefix: "tests/PubB2");
        var pB2 = coord2.ApprovePlan(opB, PlanApprovalRecord.Create(opB, coord2.TranslateRoomDecisionToPlan(opB, dB2, tB2), now, TimeSpan.FromMinutes(20)));
        pB2 = await coord2.QueueApprovedPlanAsync(opB, pB2.PlanId, pB2.Revision, Guid.NewGuid());
        pB2 = VerifyAndApproveForPublish(coord2, opB, reviewer, pB2, shaB, now);
        await AssertContractErrorAsync(ErrorCode.Conflict, () => coord2.PublishDraftPrAsync(opB, pB2.PlanId, pB2.Revision, shaB, sharedPubKey),
            "Cross-coordinator duplicate publish key by Owner B must fail with Conflict");
        Assert(pr.OpenPullCount == 1 && coord1.InspectPlan(opA, pA.PlanId)!.State == EngineeringPlanState.PublishedDraftPr,
            "Owner A's Draft PR must remain open (open=1) after Owner B's cross-coordinator conflict catch path");
    }
}

static async Task FreshCoordinatorRestartPreservesReservationsRecoveryAndBlocksOverlappingWorkAsync()
{
    // Codex Round-2 Finding 2: Fresh coordinator over surviving authorities MUST preserve reservations, recovery, and block overlapping work!
    var now = FixedNow();
    var op = new Caller(FixtureOwners()[0]);
    var builderId = Guid.NewGuid();
    var reviewerId = Guid.NewGuid();
    string tempDir = Path.Combine(Path.GetTempPath(), $"poe-c23-restart-{Guid.NewGuid():N}");
    Directory.CreateDirectory(tempDir);
    try
    {
        string statePath = Path.Combine(tempDir, "c23-state.json");

        // 1) Durable FileEngineeringWorkflowStateStore across process restart with MaxConcurrentPlans = 1!
        var q = new InMemoryOvernightQueueGateway();
        var wt = new InMemoryWorktreeCoordinator();
        var pr = new InMemoryDraftPrAuthority();
        var store1 = new FileEngineeringWorkflowStateStore(statePath);
        var coord1 = new EngineeringWorkflowCoordinator(q, wt, pr,
            new EngineeringFeatureOptions(Enabled: true, OwnerActorIds: FixtureOwners(), MaxConcurrentPlans: 1), new MutableTimeProvider(now), store1);

        var (d1, t1) = MakeFixtureDecision(builderId, reviewerId, branch: "feature/survive", specPath: "specs/restart/a.md", pathPrefix: "src/SharedScope", testPathPrefix: "tests/SharedScope");
        var p1 = coord1.ApprovePlan(op, PlanApprovalRecord.Create(op, coord1.TranslateRoomDecisionToPlan(op, d1, t1), now, TimeSpan.FromMinutes(20)));
        p1 = await coord1.QueueApprovedPlanAsync(op, p1.PlanId, p1.Revision, Guid.NewGuid());
        Assert(q.ActiveCount == 1 && wt.ActiveLeaseCount == 1, "Coordinator #1 queued Plan 1");

        // Simulate restart: construct fresh Coordinator #2 over a fresh FileEngineeringWorkflowStateStore on the same file + surviving authorities!
        var store2 = new FileEngineeringWorkflowStateStore(statePath);
        var coord2 = new EngineeringWorkflowCoordinator(q, wt, pr,
            new EngineeringFeatureOptions(Enabled: true, OwnerActorIds: FixtureOwners(), MaxConcurrentPlans: 1), new MutableTimeProvider(now), store2);

        var inspected = coord2.InspectPlan(op, p1.PlanId);
        Assert(inspected is not null && inspected.State == EngineeringPlanState.Queued && inspected.QueueEntryId == p1.QueueEntryId,
            "Restarted coordinator must inspect the surviving live plan");

        // Second plan with overlapping write scope under MaxConcurrentPlans=1 MUST be refused!
        var (d2, t2) = MakeFixtureDecision(builderId, reviewerId, branch: "feature/other", specPath: "specs/restart/b.md", pathPrefix: "src/SharedScope/Sub", testPathPrefix: "tests/Other");
        var p2 = coord2.ApprovePlan(op, PlanApprovalRecord.Create(op, coord2.TranslateRoomDecisionToPlan(op, d2, t2), now, TimeSpan.FromMinutes(20)));
        await AssertContractErrorAsync(ErrorCode.HostBusy, () => coord2.QueueApprovedPlanAsync(op, p2.PlanId, p2.Revision, Guid.NewGuid()),
            "Restarted coordinator with MaxConcurrentPlans=1 must refuse second plan");

        // Even with higher MaxConcurrentPlans=4, overlapping write scope MUST fail with Conflict!
        var coord2Wide = new EngineeringWorkflowCoordinator(q, wt, pr,
            new EngineeringFeatureOptions(Enabled: true, OwnerActorIds: FixtureOwners(), MaxConcurrentPlans: 4), new MutableTimeProvider(now), new FileEngineeringWorkflowStateStore(statePath));
        await AssertContractErrorAsync(ErrorCode.Conflict, () => coord2Wide.QueueApprovedPlanAsync(op, p2.PlanId, p2.Revision, Guid.NewGuid()),
            "Restarted coordinator must block overlapping write scope with Conflict");

        // Restarted coordinator CAN roll back Plan 1 and verify cleanup, THEN admit Plan 2!
        var rolled = await coord2.RollbackPlanAsync(op, inspected!.PlanId, inspected.Revision, "post-restart cleanup");
        Assert(rolled.State == EngineeringPlanState.RolledBack && !rolled.RollbackUnverified && q.ActiveCount == 0 && wt.ActiveLeaseCount == 0,
            "Restarted coordinator must cleanly roll back surviving Plan 1");
        var p2Queued = await coord2.QueueApprovedPlanAsync(op, p2.PlanId, p2.Revision, Guid.NewGuid());
        Assert(p2Queued.State == EngineeringPlanState.Queued, "After verified post-restart rollback, Plan 2 is admitted");

        // 2) EVEN WITHOUT passing a shared stateStore (stateStore: null), a fresh coordinator over the SAME surviving authorities
        //    MUST STILL detect untracked live authority reservations and refuse both MaxConcurrentPlans=1 (HostBusy) AND overlapping write scope (Conflict)!
        var statelessFresh1 = new EngineeringWorkflowCoordinator(q, wt, pr,
            new EngineeringFeatureOptions(Enabled: true, OwnerActorIds: FixtureOwners(), MaxConcurrentPlans: 1), new MutableTimeProvider(now));
        var (d3, t3) = MakeFixtureDecision(builderId, reviewerId, branch: "feature/untracked-check", specPath: "specs/restart/c.md", pathPrefix: "src/Disjoint", testPathPrefix: "tests/Disjoint");
        var p3 = statelessFresh1.ApprovePlan(op, PlanApprovalRecord.Create(op, statelessFresh1.TranslateRoomDecisionToPlan(op, d3, t3), now, TimeSpan.FromMinutes(20)));
        await AssertContractErrorAsync(ErrorCode.HostBusy, () => statelessFresh1.QueueApprovedPlanAsync(op, p3.PlanId, p3.Revision, Guid.NewGuid()),
            "Fresh coordinator without store must still enforce MaxConcurrentPlans=1 against surviving authorities");

        var statelessFreshWide = new EngineeringWorkflowCoordinator(q, wt, pr,
            new EngineeringFeatureOptions(Enabled: true, OwnerActorIds: FixtureOwners(), MaxConcurrentPlans: 4), new MutableTimeProvider(now));
        var (d4, t4) = MakeFixtureDecision(builderId, reviewerId, branch: "feature/overlap-check", specPath: "specs/restart/d.md", pathPrefix: "src/SharedScope/Sub/Nested", testPathPrefix: "tests/Overlap");
        var p4 = statelessFreshWide.ApprovePlan(op, PlanApprovalRecord.Create(op, statelessFreshWide.TranslateRoomDecisionToPlan(op, d4, t4), now, TimeSpan.FromMinutes(20)));
        await AssertContractErrorAsync(ErrorCode.Conflict, () => statelessFreshWide.QueueApprovedPlanAsync(op, p4.PlanId, p4.Revision, Guid.NewGuid()),
            "Fresh coordinator without store must still refuse overlapping write scope against surviving authorities");
    }
    finally
    {
        try { Directory.Delete(tempDir, true); } catch { }
    }
}

static async Task LostCleanupAcknowledgementReconcilesConfirmedAbsenceVsAuthorityOutageAsync()
{
    // Codex Round-2 Finding 3: Lost cleanup ack (withdraw/release/close succeeds then throws) MUST NOT permanently lock capacity,
    // while genuine authority outage on lookup MUST stay RollbackUnverified and keep holding the slot!
    var now = FixedNow();
    var op = new Caller(FixtureOwners()[0]);
    var builderId = Guid.NewGuid();
    var reviewer = new Caller(Guid.NewGuid());

    var q = new InMemoryOvernightQueueGateway();
    var wt = new InMemoryWorktreeCoordinator();
    var pr = new InMemoryDraftPrAuthority();
    var coord = new EngineeringWorkflowCoordinator(q, wt, pr,
        new EngineeringFeatureOptions(Enabled: true, OwnerActorIds: FixtureOwners(), AllowDraftPrPublication: true, MaxConcurrentPlans: 1),
        new MutableTimeProvider(now));

    var (d1, t1) = MakeFixtureDecision(builderId, reviewer.ActorId, branch: "feature/clean-ack", specPath: "specs/clean/a.md", pathPrefix: "src/CleanA", testPathPrefix: "tests/CleanA");
    var p1 = coord.ApprovePlan(op, PlanApprovalRecord.Create(op, coord.TranslateRoomDecisionToPlan(op, d1, t1), now, TimeSpan.FromMinutes(20)));
    p1 = await coord.QueueApprovedPlanAsync(op, p1.PlanId, p1.Revision, Guid.NewGuid());
    string sha = GitSha('c');
    p1 = VerifyAndApproveForPublish(coord, op, reviewer, p1, sha, now);
    p1 = await coord.PublishDraftPrAsync(op, p1.PlanId, p1.Revision, sha, Guid.NewGuid());
    Assert(q.ActiveCount == 1 && wt.ActiveLeaseCount == 1 && pr.OpenPullCount == 1, "All three resources live");

    // 1) Make PR close and queue withdraw SUCCEED (remove resources) and THROW before returning,
    //    AND simulate a simultaneous authority lookup outage so first rollback cannot confirm absence!
    //    Because queue absence is NOT yet verified, rollback MUST NOT release the bound worktree yet!
    q.OnWithdraw = async (id, pid, dig, rsn, ct) =>
    {
        q.OnWithdraw = null;
        bool ok = await q.WithdrawSpecAsync(id, pid, dig, rsn, ct);
        Assert(ok, "Withdraw actually deleted queue entry");
        throw new IOException("lost withdraw ack");
    };
    wt.OnRelease = async (lid, pid, rsn, ct) =>
    {
        wt.OnRelease = null;
        bool ok = await wt.ReleaseWorktreeAsync(lid, pid, rsn, ct);
        Assert(ok, "Release actually deleted worktree");
        throw new IOException("lost release ack");
    };
    pr.OnClose = async (tgt, num, pid, dig, rsn, ct) =>
    {
        pr.OnClose = null;
        bool ok = await pr.CloseDraftPrAsync(tgt, num, pid, dig, rsn, ct);
        Assert(ok, "Close actually closed Draft PR");
        throw new IOException("lost close ack");
    };
    q.OnLookup = (_, _) => throw new IOException("queue lookup outage");
    wt.OnLookup = (_, _) => throw new IOException("worktree lookup outage");
    pr.OnLookup = (_, _) => throw new IOException("pr lookup outage");

    var rbOutage1 = await coord.RollbackPlanAsync(op, p1.PlanId, p1.Revision, "lost cleanup acks");
    Assert(q.ActiveCount == 0 && pr.OpenPullCount == 0 && wt.ActiveLeaseCount == 1,
        "PR and queue are physically gone while bound worktree remains intact until queue absence is verified");
    Assert(rbOutage1.RollbackUnverified, "During authority lookup outage, rollback MUST stay RollbackUnverified (cannot confirm absence)");

    // 2) Retry while authority lookup is STILL in outage -> MUST stay RollbackUnverified and keep slot blocked under MaxConcurrentPlans=1!
    var (d2, t2) = MakeFixtureDecision(builderId, reviewer.ActorId, branch: "feature/next-slot", specPath: "specs/clean/b.md", pathPrefix: "src/CleanB", testPathPrefix: "tests/CleanB");
    var p2 = coord.ApprovePlan(op, PlanApprovalRecord.Create(op, coord.TranslateRoomDecisionToPlan(op, d2, t2), now, TimeSpan.FromMinutes(20)));
    await AssertContractErrorAsync(ErrorCode.HostBusy, () => coord.QueueApprovedPlanAsync(op, p2.PlanId, p2.Revision, Guid.NewGuid()),
        "Authority outage during rollback must keep MaxConcurrentPlans=1 slot held");

    var rbOutage2 = await coord.RollbackPlanAsync(op, rbOutage1.PlanId, rbOutage1.Revision, "retry during outage");
    Assert(rbOutage2.RollbackUnverified && wt.ActiveLeaseCount == 1,
        "Retry while lookup still throws must distinguish outage from confirmed absence and keep worktree intact");
    await AssertContractErrorAsync(ErrorCode.HostBusy, () => coord.QueueApprovedPlanAsync(op, p2.PlanId, p2.Revision, Guid.NewGuid()),
        "Slot must remain held while authority outage persists");

    // 3) PR and queue lookups recover (returning null = confirmed absent); NOW worktree release fires and hits its own lost ack + lookup outage!
    int qLookups = 0, wtLookups = 0, prLookups = 0;
    q.OnLookup = (k, ct) => { qLookups++; q.OnLookup = null; return q.LookupEnqueuedSpecAsync(k, ct); };
    pr.OnLookup = (k, ct) => { prLookups++; pr.OnLookup = null; return pr.LookupDraftPrAsync(k, ct); };

    var rbWtOutage = await coord.RollbackPlanAsync(op, rbOutage2.PlanId, rbOutage2.Revision, "confirm pr+queue, lose wt ack");
    Assert(q.ActiveCount == 0 && pr.OpenPullCount == 0 && wt.ActiveLeaseCount == 0,
        "Once queue absence is verified, worktree release runs (physically removing worktree before throwing lost ack)");
    Assert(rbWtOutage.RollbackUnverified && rbWtOutage.QueueEntryId is null && rbWtOutage.DraftPrNumber is null && rbWtOutage.WorktreeLeaseId is not null,
        "PR & queue confirmed absent while worktree lost ack + lookup outage keeps RollbackUnverified and slot held");
    await AssertContractErrorAsync(ErrorCode.HostBusy, () => coord.QueueApprovedPlanAsync(op, p2.PlanId, p2.Revision, Guid.NewGuid()),
        "Slot must remain held while worktree lookup outage persists");

    // 4) Worktree lookup recovers (returns null = confirmed absent) -> rollback verifies cleanly and frees capacity!
    wt.OnLookup = (k, ct) => { wtLookups++; wt.OnLookup = null; return wt.LookupWorktreeAsync(k, ct); };
    var rbRecovered = await coord.RollbackPlanAsync(op, rbWtOutage.PlanId, rbWtOutage.Revision, "reconcile confirmed wt absence");
    Assert(!rbRecovered.RollbackUnverified && rbRecovered.QueueEntryId is null && rbRecovered.WorktreeLeaseId is null && rbRecovered.DraftPrNumber is null,
        "Confirmed absence via preserved operation keys must verify rollback and clear all resource IDs");
    Assert(qLookups == 1 && wtLookups == 1 && prLookups == 1,
        $"Expected reconciliation lookup on all 3 authorities, got q={qLookups}, wt={wtLookups}, pr={prLookups}");

    // Capacity is NOW freed and Plan 2 queues cleanly under MaxConcurrentPlans=1!
    var p2Queued = await coord.QueueApprovedPlanAsync(op, p2.PlanId, p2.Revision, Guid.NewGuid());
    Assert(p2Queued.State == EngineeringPlanState.Queued, "After confirmed absence clears rollback, MaxConcurrentPlans=1 capacity is freed");
}

static async Task TwoCoordinatorsOnSharedJournalSerializeAdmissionAndPreserveRollbackIdentitiesAsync()
{
    // Codex Round-3 Finding 1: Two coordinators on the same real journal MUST serialize read-admit-save,
    // enforce MaxConcurrentPlans and scope isolation, and NEVER overwrite another plan's queued state or rollback identities!
    var now = FixedNow();
    var op = new Caller(FixtureOwners()[0]);
    var builderId = Guid.NewGuid();
    var reviewerId = Guid.NewGuid();
    string tempDir = Path.Combine(Path.GetTempPath(), $"poe-c23-twocoord-{Guid.NewGuid():N}");
    Directory.CreateDirectory(tempDir);
    try
    {
        // --- Case 1: Two coordinators on same real journal at MaxConcurrentPlans = 1 with two overlapping approved plans ---
        {
            string statePath = Path.Combine(tempDir, "shared-limit1.json");
            var q = new InMemoryOvernightQueueGateway();
            var wt = new InMemoryWorktreeCoordinator();
            var pr = new InMemoryDraftPrAuthority();

            var seedCoord = new EngineeringWorkflowCoordinator(q, wt, pr,
                new EngineeringFeatureOptions(Enabled: true, OwnerActorIds: FixtureOwners(), MaxConcurrentPlans: 1),
                new MutableTimeProvider(now),
                new FileEngineeringWorkflowStateStore(statePath));

            var (d1, t1) = MakeFixtureDecision(builderId, reviewerId, branch: "feature/shared-1", specPath: "specs/shared/p1.md", pathPrefix: "src/SharedOverlap", testPathPrefix: "tests/SharedOverlap");
            var (d2, t2) = MakeFixtureDecision(builderId, reviewerId, branch: "feature/shared-2", specPath: "specs/shared/p2.md", pathPrefix: "src/SharedOverlap/Sub", testPathPrefix: "tests/SharedOverlap2");
            var p1 = seedCoord.ApprovePlan(op, PlanApprovalRecord.Create(op, seedCoord.TranslateRoomDecisionToPlan(op, d1, t1), now, TimeSpan.FromMinutes(20)));
            var p2 = seedCoord.ApprovePlan(op, PlanApprovalRecord.Create(op, seedCoord.TranslateRoomDecisionToPlan(op, d2, t2), now, TimeSpan.FromMinutes(20)));

            // Open TWO independent coordinators on the SAME real journal + SAME fixture authorities!
            var coordA = new EngineeringWorkflowCoordinator(q, wt, pr,
                new EngineeringFeatureOptions(Enabled: true, OwnerActorIds: FixtureOwners(), MaxConcurrentPlans: 1),
                new MutableTimeProvider(now),
                new FileEngineeringWorkflowStateStore(statePath));
            var coordB = new EngineeringWorkflowCoordinator(q, wt, pr,
                new EngineeringFeatureOptions(Enabled: true, OwnerActorIds: FixtureOwners(), MaxConcurrentPlans: 1),
                new MutableTimeProvider(now),
                new FileEngineeringWorkflowStateStore(statePath));

            // Hold whichever coordinator reaches ListActiveWorktreesAsync first so the second races concurrently while authority lists are still empty!
            int listEntered = 0;
            var firstAtAuthorityList = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            wt.OnListActive = async ct =>
            {
                Interlocked.Increment(ref listEntered);
                firstAtAuthorityList.TrySetResult();
                await releaseFirst.Task;
                wt.OnListActive = null;
                return await wt.ListActiveWorktreesAsync(ct);
            };

            var taskA = Task.Run(() => coordA.QueueApprovedPlanAsync(op, p1.PlanId, p1.Revision, Guid.NewGuid()));
            await firstAtAuthorityList.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // While coordA is paused at the empty authority list, coordB tries to admit p2 on the same journal -> MUST immediately fail with HostBusy!
            await AssertContractErrorAsync(ErrorCode.HostBusy,
                () => coordB.QueueApprovedPlanAsync(op, p2.PlanId, p2.Revision, Guid.NewGuid()),
                "Second coordinator on same journal must see in-flight reservation and fail with HostBusy at limit 1");

            Assert(Volatile.Read(ref listEntered) == 1, $"Second coordinator must be rejected before reaching authority lists (saw {listEntered})");
            releaseFirst.SetResult();
            var queuedA = await taskA;
            Assert(queuedA.State == EngineeringPlanState.Queued && q.ActiveCount == 1 && wt.ActiveLeaseCount == 1,
                "First coordinator admitted cleanly with exactly 1 queue entry and 1 worktree lease");

            // Reopen a fresh coordinator on the SAME real journal and verify surviving rollback identities!
            var coordReopen = new EngineeringWorkflowCoordinator(q, wt, pr,
                new EngineeringFeatureOptions(Enabled: true, OwnerActorIds: FixtureOwners(), MaxConcurrentPlans: 1),
                new MutableTimeProvider(now),
                new FileEngineeringWorkflowStateStore(statePath));

            var reopenedP1 = coordReopen.InspectPlan(op, p1.PlanId);
            var reopenedP2 = coordReopen.InspectPlan(op, p2.PlanId);
            Assert(reopenedP1 is not null && reopenedP1.State == EngineeringPlanState.Queued &&
                   reopenedP1.QueueEntryId == queuedA.QueueEntryId && reopenedP1.WorktreeLeaseId == queuedA.WorktreeLeaseId,
                "Reopened journal must retain admitted plan's queued state and exact resource identities");
            Assert(reopenedP2 is not null && reopenedP2.State == EngineeringPlanState.Approved && reopenedP2.Revision == p2.Revision,
                "Rejected second plan must remain cleanly Approved in journal");

            var rb1 = await coordReopen.RollbackPlanAsync(op, reopenedP1!.PlanId, reopenedP1.Revision, "reopened cleanup");
            Assert(!rb1.RollbackUnverified && q.ActiveCount == 0 && wt.ActiveLeaseCount == 0,
                "Reopened coordinator must cleanly roll back the surviving plan to 0 active queue/worktree entries");

            // After rollback frees capacity, plan 2 can now be admitted cleanly!
            var queuedP2 = await coordReopen.QueueApprovedPlanAsync(op, reopenedP2!.PlanId, reopenedP2.Revision, Guid.NewGuid());
            Assert(queuedP2.State == EngineeringPlanState.Queued && q.ActiveCount == 1 && wt.ActiveLeaseCount == 1,
                "Plan 2 queues cleanly after verified rollback of Plan 1");
        }

        // --- Case 2: Two coordinators at MaxConcurrentPlans = 2 with OVERLAPPING scopes -> Conflict, no overwrite ---
        {
            string statePath = Path.Combine(tempDir, "shared-overlap.json");
            var q = new InMemoryOvernightQueueGateway();
            var wt = new InMemoryWorktreeCoordinator();
            var pr = new InMemoryDraftPrAuthority();

            var seed = new EngineeringWorkflowCoordinator(q, wt, pr,
                new EngineeringFeatureOptions(Enabled: true, OwnerActorIds: FixtureOwners(), MaxConcurrentPlans: 2),
                new MutableTimeProvider(now),
                new FileEngineeringWorkflowStateStore(statePath));
            var (d1, t1) = MakeFixtureDecision(builderId, reviewerId, branch: "feature/ov-1", specPath: "specs/ov/1.md", pathPrefix: "src/OvRoot", testPathPrefix: "tests/Ov1");
            var (d2, t2) = MakeFixtureDecision(builderId, reviewerId, branch: "feature/ov-2", specPath: "specs/ov/2.md", pathPrefix: "src/OvRoot/Child", testPathPrefix: "tests/Ov2");
            var p1 = seed.ApprovePlan(op, PlanApprovalRecord.Create(op, seed.TranslateRoomDecisionToPlan(op, d1, t1), now, TimeSpan.FromMinutes(20)));
            var p2 = seed.ApprovePlan(op, PlanApprovalRecord.Create(op, seed.TranslateRoomDecisionToPlan(op, d2, t2), now, TimeSpan.FromMinutes(20)));

            var cA = new EngineeringWorkflowCoordinator(q, wt, pr, new EngineeringFeatureOptions(Enabled: true, OwnerActorIds: FixtureOwners(), MaxConcurrentPlans: 2), new MutableTimeProvider(now), new FileEngineeringWorkflowStateStore(statePath));
            var cB = new EngineeringWorkflowCoordinator(q, wt, pr, new EngineeringFeatureOptions(Enabled: true, OwnerActorIds: FixtureOwners(), MaxConcurrentPlans: 2), new MutableTimeProvider(now), new FileEngineeringWorkflowStateStore(statePath));

            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            wt.OnAcquire = async (req, ct) =>
            {
                entered.TrySetResult();
                await release.Task;
                wt.OnAcquire = null;
                return await wt.AcquireWorktreeAsync(req, ct);
            };

            var tA = Task.Run(() => cA.QueueApprovedPlanAsync(op, p1.PlanId, p1.Revision, Guid.NewGuid()));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            await AssertContractErrorAsync(ErrorCode.Conflict,
                () => cB.QueueApprovedPlanAsync(op, p2.PlanId, p2.Revision, Guid.NewGuid()),
                "Overlapping scope on second coordinator must fail with Conflict even at MaxConcurrentPlans=2");

            release.SetResult();
            await tA;
            Assert(q.ActiveCount == 1 && wt.ActiveLeaseCount == 1, "Only first overlapping plan admitted");
        }

        // --- Case 3: Two coordinators at MaxConcurrentPlans = 2 with DISJOINT scopes racing concurrently -> BOTH admitted & NEITHER overwrites the other! ---
        {
            string statePath = Path.Combine(tempDir, "shared-disjoint.json");
            var q = new InMemoryOvernightQueueGateway();
            var wt = new InMemoryWorktreeCoordinator();
            var pr = new InMemoryDraftPrAuthority();

            var seed = new EngineeringWorkflowCoordinator(q, wt, pr,
                new EngineeringFeatureOptions(Enabled: true, OwnerActorIds: FixtureOwners(), MaxConcurrentPlans: 2),
                new MutableTimeProvider(now),
                new FileEngineeringWorkflowStateStore(statePath));
            var (d1, t1) = MakeFixtureDecision(builderId, reviewerId, branch: "feature/disj-1", specPath: "specs/disj/1.md", pathPrefix: "src/DisjA", testPathPrefix: "tests/DisjA");
            var (d2, t2) = MakeFixtureDecision(builderId, reviewerId, branch: "feature/disj-2", specPath: "specs/disj/2.md", pathPrefix: "src/DisjB", testPathPrefix: "tests/DisjB");
            var p1 = seed.ApprovePlan(op, PlanApprovalRecord.Create(op, seed.TranslateRoomDecisionToPlan(op, d1, t1), now, TimeSpan.FromMinutes(20)));
            var p2 = seed.ApprovePlan(op, PlanApprovalRecord.Create(op, seed.TranslateRoomDecisionToPlan(op, d2, t2), now, TimeSpan.FromMinutes(20)));

            var cA = new EngineeringWorkflowCoordinator(q, wt, pr, new EngineeringFeatureOptions(Enabled: true, OwnerActorIds: FixtureOwners(), MaxConcurrentPlans: 2), new MutableTimeProvider(now), new FileEngineeringWorkflowStateStore(statePath));
            var cB = new EngineeringWorkflowCoordinator(q, wt, pr, new EngineeringFeatureOptions(Enabled: true, OwnerActorIds: FixtureOwners(), MaxConcurrentPlans: 2), new MutableTimeProvider(now), new FileEngineeringWorkflowStateStore(statePath));

            // Synchronize BOTH disjoint coordinators inside OnAcquire so they run truly concurrently and interleave journal writes!
            int acquireCount = 0;
            var bothAcquiring = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var hookGate = new Lock();
            wt.OnAcquire = async (req, ct) =>
            {
                if (Interlocked.Increment(ref acquireCount) == 2)
                    bothAcquiring.TrySetResult();
                await bothAcquiring.Task.WaitAsync(TimeSpan.FromSeconds(5));
                lock (hookGate)
                {
                    var prev = wt.OnAcquire;
                    wt.OnAcquire = null;
                    try { return wt.AcquireWorktreeAsync(req, ct).GetAwaiter().GetResult(); }
                    finally { wt.OnAcquire = prev; }
                }
            };

            var results = await Task.WhenAll(
                Task.Run(() => cA.QueueApprovedPlanAsync(op, p1.PlanId, p1.Revision, Guid.NewGuid())),
                Task.Run(() => cB.QueueApprovedPlanAsync(op, p2.PlanId, p2.Revision, Guid.NewGuid())));
            wt.OnAcquire = null;

            Assert(results[0].State == EngineeringPlanState.Queued && results[1].State == EngineeringPlanState.Queued,
                "Both disjoint plans must queue cleanly concurrently");
            Assert(q.ActiveCount == 2 && wt.ActiveLeaseCount == 2, "Both queue entries and leases active");

            // Reopen fresh coordinator and confirm NEITHER plan's queued state or rollback identities were discarded!
            var cReopen = new EngineeringWorkflowCoordinator(q, wt, pr,
                new EngineeringFeatureOptions(Enabled: true, OwnerActorIds: FixtureOwners(), MaxConcurrentPlans: 2),
                new MutableTimeProvider(now),
                new FileEngineeringWorkflowStateStore(statePath));

            var r1 = cReopen.InspectPlan(op, p1.PlanId)!;
            var r2 = cReopen.InspectPlan(op, p2.PlanId)!;
            Assert(r1.State == EngineeringPlanState.Queued && r1.QueueEntryId == results[0].QueueEntryId && r1.WorktreeLeaseId == results[0].WorktreeLeaseId,
                "Plan 1 queued state and rollback identities survived concurrent writes");
            Assert(r2.State == EngineeringPlanState.Queued && r2.QueueEntryId == results[1].QueueEntryId && r2.WorktreeLeaseId == results[1].WorktreeLeaseId,
                "Plan 2 queued state and rollback identities survived concurrent writes");

            var rb1 = await cReopen.RollbackPlanAsync(op, r1.PlanId, r1.Revision, "rb1");
            Assert(!rb1.RollbackUnverified && q.ActiveCount == 1 && wt.ActiveLeaseCount == 1, "Rolling back Plan 1 leaves Plan 2 intact");
            var rb2 = await cReopen.RollbackPlanAsync(op, r2.PlanId, r2.Revision, "rb2");
            Assert(!rb2.RollbackUnverified && q.ActiveCount == 0 && wt.ActiveLeaseCount == 0, "Rolling back Plan 2 clears remaining resources");

            // Also verify optimistic version guard rejects stale Save() directly on FileEngineeringWorkflowStateStore,
            // AND verify cross-process sidecar .lock contention waits cleanly until lock release!
            var rawStore = new FileEngineeringWorkflowStateStore(statePath);
            var loaded = rawStore.Load()!;
            Assert(loaded.Version >= 2, $"Expected monotonic journal version >= 2, got {loaded.Version}");
            AssertContractError(ErrorCode.Conflict, () => rawStore.Save(loaded with { Version = loaded.Version }),
                "Saving stale journal version must fail with Conflict");

            string lockPath = statePath + ".lock";
            var lockHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var holderTask = Task.Run(async () =>
            {
                using var extLock = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                lockHeld.TrySetResult();
                await Task.Delay(80);
            });
            await lockHeld.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var updated = rawStore.Update(cur => cur! with { Version = cur.Version + 1 });
            await holderTask;
            Assert(updated.Version == loaded.Version + 1, "Store update must wait for external sidecar lock and commit next version");
        }
    }
    finally
    {
        try { Directory.Delete(tempDir, true); } catch { }
    }
}

static async Task UnverifiedQueueWithdrawalRetainsBoundWorktreeLeaseOnRollbackAndCompensationAsync()
{
    // Codex Round-3 Finding 2: Unverified queue withdrawal MUST NOT release a live job's bound worktree lease
    // on either RollbackPlanAsync or QueueApprovedPlanAsync compensation; both must remain during outage and clear on recovery!
    var now = FixedNow();
    var op = new Caller(FixtureOwners()[0]);
    var builderId = Guid.NewGuid();
    var reviewerId = Guid.NewGuid();

    // --- Path A: Queued plan rollback with failing withdrawal while lookup still returns the active queue entry ---
    {
        var q = new InMemoryOvernightQueueGateway();
        var wt = new InMemoryWorktreeCoordinator();
        var pr = new InMemoryDraftPrAuthority();
        var coord = new EngineeringWorkflowCoordinator(q, wt, pr,
            new EngineeringFeatureOptions(Enabled: true, OwnerActorIds: FixtureOwners(), MaxConcurrentPlans: 1),
            new MutableTimeProvider(now));

        var (d1, t1) = MakeFixtureDecision(builderId, reviewerId, branch: "feature/keep-wt-rb", specPath: "specs/wtkeep/rb.md", pathPrefix: "src/WtKeepRb", testPathPrefix: "tests/WtKeepRb");
        var p1 = coord.ApprovePlan(op, PlanApprovalRecord.Create(op, coord.TranslateRoomDecisionToPlan(op, d1, t1), now, TimeSpan.FromMinutes(20)));
        p1 = await coord.QueueApprovedPlanAsync(op, p1.PlanId, p1.Revision, Guid.NewGuid());
        Assert(q.ActiveCount == 1 && wt.ActiveLeaseCount == 1 && p1.QueueEntryId is not null && p1.WorktreeLeaseId is not null,
            "Plan queued with live queue entry and bound worktree lease");

        string originalQueueId = p1.QueueEntryId!;
        Guid originalLeaseId = p1.WorktreeLeaseId!.Value;

        int wtReleaseAttempts = 0;
        wt.OnRelease = (lid, pid, rsn, ct) =>
        {
            wtReleaseAttempts++;
            var prev = wt.OnRelease;
            wt.OnRelease = null;
            try { return wt.ReleaseWorktreeAsync(lid, pid, rsn, ct); }
            finally { wt.OnRelease = prev; }
        };
        // Withdrawal fails (returns false) while LookupEnqueuedSpecAsync continues returning the active queue entry!
        q.OnWithdraw = (_, _, _, _, _) => Task.FromResult(false);

        var rbDuringOutage = await coord.RollbackPlanAsync(op, p1.PlanId, p1.Revision, "withdraw failing");
        Assert(rbDuringOutage.RollbackUnverified, "Rollback must be marked RollbackUnverified when withdrawal fails");
        Assert(q.ActiveCount == 1 && wt.ActiveLeaseCount == 1,
            "Both original queue entry AND bound worktree lease MUST remain live during withdrawal failure");
        Assert(wtReleaseAttempts == 0, $"Worktree release must NOT be attempted while queue is still live (attempts={wtReleaseAttempts})");
        Assert(rbDuringOutage.QueueEntryId == originalQueueId && rbDuringOutage.WorktreeLeaseId == originalLeaseId,
            "Original queue entry ID and bound worktree lease ID must remain tracked for recovery");

        // Also verify when WithdrawSpecAsync throws while lookup returns active entry -> lease STILL retained!
        q.OnWithdraw = (_, _, _, _, _) => throw new IOException("withdraw network error");
        var rbDuringThrow = await coord.RollbackPlanAsync(op, rbDuringOutage.PlanId, rbDuringOutage.Revision, "withdraw throwing");
        Assert(rbDuringThrow.RollbackUnverified && q.ActiveCount == 1 && wt.ActiveLeaseCount == 1 && wtReleaseAttempts == 0,
            "Throwing withdrawal with live lookup must still keep queue entry and bound worktree lease intact");

        // Recovery: withdrawal works again -> BOTH original queue entry and bound worktree lease clear cleanly!
        q.OnWithdraw = null;
        var rbRecovered = await coord.RollbackPlanAsync(op, rbDuringThrow.PlanId, rbDuringThrow.Revision, "recover");
        Assert(!rbRecovered.RollbackUnverified && rbRecovered.QueueEntryId is null && rbRecovered.WorktreeLeaseId is null,
            "Recovery rollback must verify clean and clear both queue and worktree IDs");
        Assert(q.ActiveCount == 0 && wt.ActiveLeaseCount == 0 && wtReleaseAttempts == 1,
            $"Both queue entry and bound lease must clear on recovery (wtReleaseAttempts={wtReleaseAttempts})");
    }

    // --- Path B: QueueApprovedPlanAsync compensation when enqueue commits with lost response AND withdrawal fails ---
    {
        var q = new InMemoryOvernightQueueGateway();
        var wt = new InMemoryWorktreeCoordinator();
        var pr = new InMemoryDraftPrAuthority();
        var coord = new EngineeringWorkflowCoordinator(q, wt, pr,
            new EngineeringFeatureOptions(Enabled: true, OwnerActorIds: FixtureOwners(), MaxConcurrentPlans: 1),
            new MutableTimeProvider(now));

        int wtReleaseAttempts = 0;
        wt.OnRelease = (lid, pid, rsn, ct) =>
        {
            wtReleaseAttempts++;
            var prev = wt.OnRelease;
            wt.OnRelease = null;
            try { return wt.ReleaseWorktreeAsync(lid, pid, rsn, ct); }
            finally { wt.OnRelease = prev; }
        };

        // Enqueue commits on authority then throws (lost ack); withdrawal fails while lookup still sees active entry!
        Guid? committedLeaseId = null;
        q.OnEnqueue = async (req, ct) =>
        {
            q.OnEnqueue = null;
            committedLeaseId = req.WorktreeLeaseId;
            _ = await q.EnqueueSpecAsync(req, ct);
            throw new IOException("lost enqueue ack");
        };
        q.OnWithdraw = (_, _, _, _, _) => Task.FromResult(false);

        var (d1, t1) = MakeFixtureDecision(builderId, reviewerId, branch: "feature/keep-wt-comp", specPath: "specs/wtkeep/comp.md", pathPrefix: "src/WtKeepComp", testPathPrefix: "tests/WtKeepComp");
        var p1 = coord.ApprovePlan(op, PlanApprovalRecord.Create(op, coord.TranslateRoomDecisionToPlan(op, d1, t1), now, TimeSpan.FromMinutes(20)));

        await AssertContractErrorAsync(ErrorCode.Unavailable,
            () => coord.QueueApprovedPlanAsync(op, p1.PlanId, p1.Revision, Guid.NewGuid()),
            "Lost enqueue ack throws Unavailable");

        var afterFail = coord.InspectPlan(op, p1.PlanId)!;
        Assert(afterFail.RollbackUnverified, "Compensation with failed withdrawal must mark RollbackUnverified");
        Assert(q.ActiveCount == 1 && wt.ActiveLeaseCount == 1,
            "Committed queue entry AND its bound worktree lease MUST both remain active during compensation outage");
        Assert(wtReleaseAttempts == 0, $"Compensation must NOT release worktree while queue entry is live (attempts={wtReleaseAttempts})");
        Assert(afterFail.QueueEntryId is not null && afterFail.WorktreeLeaseId == committedLeaseId,
            "Coordinator must retain both the discovered queue entry ID and bound worktree lease ID");

        // Recovery: withdrawal succeeds -> BOTH queue entry and worktree lease clear cleanly and slot frees!
        q.OnWithdraw = null;
        var rbRecovered = await coord.RollbackPlanAsync(op, afterFail.PlanId, afterFail.Revision, "compensation recovery");
        Assert(!rbRecovered.RollbackUnverified && q.ActiveCount == 0 && wt.ActiveLeaseCount == 0 && wtReleaseAttempts == 1,
            "Recovery rollback must withdraw committed queue entry and then release its bound worktree lease");

        var (d2, t2) = MakeFixtureDecision(builderId, reviewerId, branch: "feature/after-comp", specPath: "specs/wtkeep/next.md", pathPrefix: "src/WtKeepNext", testPathPrefix: "tests/WtKeepNext");
        var p2 = coord.ApprovePlan(op, PlanApprovalRecord.Create(op, coord.TranslateRoomDecisionToPlan(op, d2, t2), now, TimeSpan.FromMinutes(20)));
        var queued2 = await coord.QueueApprovedPlanAsync(op, p2.PlanId, p2.Revision, Guid.NewGuid());
        Assert(queued2.State == EngineeringPlanState.Queued && q.ActiveCount == 1 && wt.ActiveLeaseCount == 1,
            "Capacity is freed cleanly after verified recovery");
    }
}

static async Task TransientJournalWriteFailureDoesNotLeaveCoordinatorStuckInFlightAsync()
{
    // Codex Round-3 Finding 3: A transient journal write failure on Queue / Publish / Rollback entry (or mid-flight)
    // MUST NOT leave the coordinator stuck in flight with a drifted in-memory revision!
    var now = FixedNow();
    var op = new Caller(FixtureOwners()[0]);
    var builderId = Guid.NewGuid();
    var reviewer = new Caller(Guid.NewGuid());
    string tempDir = Path.Combine(Path.GetTempPath(), $"poe-c23-journal-fail-{Guid.NewGuid():N}");
    Directory.CreateDirectory(tempDir);

    static void SetJournalWriteBlocked(string dir, string path, bool blocked)
    {
        if (!OperatingSystem.IsWindows())
        {
            // A privileged runner can bypass chmod. Make the journal lock a directory
            // in that case so the same real file-store transaction still fails.
            var lockPath = path + ".lock";
            if (!blocked && Directory.Exists(lockPath)) Directory.Delete(lockPath);
            File.SetUnixFileMode(dir, blocked
                ? UnixFileMode.UserRead | UnixFileMode.UserExecute
                : UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            if (blocked)
            {
                try { File.Delete(lockPath); }
                catch (UnauthorizedAccessException) { return; }
                Directory.CreateDirectory(lockPath);
            }
        }
        else if (File.Exists(path))
        {
            File.SetAttributes(path, blocked ? FileAttributes.ReadOnly : FileAttributes.Normal);
        }
    }

    try
    {
        // --- Case 1: Real FileEngineeringWorkflowStateStore write failure on Queue, Publish, and Rollback entry paths ---
        {
            string subDir = Path.Combine(tempDir, "real-fs");
            Directory.CreateDirectory(subDir);
            string statePath = Path.Combine(subDir, "journal.json");

            var q = new InMemoryOvernightQueueGateway();
            var wt = new InMemoryWorktreeCoordinator();
            var pr = new InMemoryDraftPrAuthority();
            var store = new FileEngineeringWorkflowStateStore(statePath);
            var coord = new EngineeringWorkflowCoordinator(q, wt, pr,
                new EngineeringFeatureOptions(Enabled: true, OwnerActorIds: FixtureOwners(), AllowDraftPrPublication: true, MaxConcurrentPlans: 2),
                new MutableTimeProvider(now),
                store);

            // Create and approve two plans on the real file journal.
            var (d1, t1) = MakeFixtureDecision(builderId, reviewer.ActorId, branch: "feature/jfail-1", specPath: "specs/jfail/1.md", pathPrefix: "src/JFail1", testPathPrefix: "tests/JFail1");
            var (d2, t2) = MakeFixtureDecision(builderId, reviewer.ActorId, branch: "feature/jfail-2", specPath: "specs/jfail/2.md", pathPrefix: "src/JFail2", testPathPrefix: "tests/JFail2");
            var p1 = coord.ApprovePlan(op, PlanApprovalRecord.Create(op, coord.TranslateRoomDecisionToPlan(op, d1, t1), now, TimeSpan.FromMinutes(20)));
            var p2 = coord.ApprovePlan(op, PlanApprovalRecord.Create(op, coord.TranslateRoomDecisionToPlan(op, d2, t2), now, TimeSpan.FromMinutes(20)));

            byte[] savedJournal = File.ReadAllBytes(statePath);
            Guid queueKey1 = Guid.NewGuid();

            // 1A) Force real file-store write failure on QueueApprovedPlanAsync before enqueue!
            SetJournalWriteBlocked(subDir, statePath, blocked: true);
            bool queueThrew = false;
            try
            {
                await coord.QueueApprovedPlanAsync(op, p1.PlanId, p1.Revision, queueKey1);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                queueThrew = true;
            }
            finally
            {
                SetJournalWriteBlocked(subDir, statePath, blocked: false);
            }
            Assert(queueThrew, "Real read-only journal must fail QueueApprovedPlanAsync write");
            Assert(q.ActiveCount == 0 && wt.ActiveLeaseCount == 0, "External counts must remain zero on failed journal save");

            // Restore original journal bytes, inspect, and retry QueueApprovedPlanAsync with InspectPlan revision!
            File.WriteAllBytes(statePath, savedJournal);
            var inspected1 = coord.InspectPlan(op, p1.PlanId)!;
            Assert(inspected1.State == EngineeringPlanState.Approved && inspected1.Revision == p1.Revision && !inspected1.RollbackUnverified,
                $"InspectPlan must reflect durable Approved revision {p1.Revision}, got state={inspected1.State} rev={inspected1.Revision}");

            var queued1 = await coord.QueueApprovedPlanAsync(op, inspected1.PlanId, inspected1.Revision, queueKey1);
            Assert(queued1.State == EngineeringPlanState.Queued && q.ActiveCount == 1 && wt.ActiveLeaseCount == 1,
                "Retrying QueueApprovedPlanAsync after journal becomes writable must succeed cleanly");

            // 1B) Also prove RollbackPlanAsync succeeds (not InvalidState) after a failed QueueApprovedPlanAsync journal write on p2!
            SetJournalWriteBlocked(subDir, statePath, blocked: true);
            bool p2QueueThrew = false;
            try
            {
                await coord.QueueApprovedPlanAsync(op, p2.PlanId, p2.Revision, Guid.NewGuid());
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                p2QueueThrew = true;
            }
            finally
            {
                SetJournalWriteBlocked(subDir, statePath, blocked: false);
            }
            Assert(p2QueueThrew, "Real read-only journal must fail p2 QueueApprovedPlanAsync write");
            var inspected2 = coord.InspectPlan(op, p2.PlanId)!;
            Assert(inspected2.State == EngineeringPlanState.Approved && inspected2.Revision == p2.Revision,
                "p2 revision and state must remain durable after failed write");
            var rb2 = await coord.RollbackPlanAsync(op, inspected2.PlanId, inspected2.Revision, "cancel after failed journal write");
            Assert(rb2.State == EngineeringPlanState.RolledBack && !rb2.RollbackUnverified,
                "RollbackPlanAsync after transient queue journal write failure must succeed cleanly");

            // 1C) Transient real journal write failure on PublishDraftPrAsync entry path -> retry with SAME publish key succeeds!
            string sha = GitSha('f');
            var ready1 = VerifyAndApproveForPublish(coord, op, reviewer, queued1, sha, now);
            Guid pubKey = Guid.NewGuid();

            SetJournalWriteBlocked(subDir, statePath, blocked: true);
            bool pubThrew = false;
            try
            {
                await coord.PublishDraftPrAsync(op, ready1.PlanId, ready1.Revision, sha, pubKey);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                pubThrew = true;
            }
            finally
            {
                SetJournalWriteBlocked(subDir, statePath, blocked: false);
            }
            Assert(pubThrew && pr.OpenPullCount == 0, "Failed publish entry journal write must not open PR");

            var inspectedReady = coord.InspectPlan(op, ready1.PlanId)!;
            Assert(inspectedReady.State == EngineeringPlanState.ReadyForDraftPr && inspectedReady.Revision == ready1.Revision,
                "InspectPlan must keep durable ReadyForDraftPr revision after failed publish save");
            var published1 = await coord.PublishDraftPrAsync(op, inspectedReady.PlanId, inspectedReady.Revision, sha, pubKey);
            Assert(published1.State == EngineeringPlanState.PublishedDraftPr && pr.OpenPullCount == 1,
                "Retry PublishDraftPrAsync with same key after journal recovers must succeed");

            // 1D) Transient real journal write failure on RollbackPlanAsync entry path -> retry succeeds!
            SetJournalWriteBlocked(subDir, statePath, blocked: true);
            bool rbThrew = false;
            try
            {
                await coord.RollbackPlanAsync(op, published1.PlanId, published1.Revision, "rb fail");
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                rbThrew = true;
            }
            finally
            {
                SetJournalWriteBlocked(subDir, statePath, blocked: false);
            }
            Assert(rbThrew && pr.OpenPullCount == 1 && q.ActiveCount == 1 && wt.ActiveLeaseCount == 1,
                "Failed rollback entry journal write must not touch external resources");

            var inspectedPub = coord.InspectPlan(op, published1.PlanId)!;
            Assert(inspectedPub.State == EngineeringPlanState.PublishedDraftPr && inspectedPub.Revision == published1.Revision,
                "InspectPlan must keep durable PublishedDraftPr revision after failed rollback entry save");
            var rolled1 = await coord.RollbackPlanAsync(op, inspectedPub.PlanId, inspectedPub.Revision, "rb retry");
            Assert(rolled1.State == EngineeringPlanState.RolledBack && !rolled1.RollbackUnverified &&
                   pr.OpenPullCount == 0 && q.ActiveCount == 0 && wt.ActiveLeaseCount == 0,
                "Retry RollbackPlanAsync after journal recovers must succeed and clean all resources");
        }

        // --- Case 2: Mid-flight journal outage AFTER Transaction #1 already committed QueueingInFlight=true ---
        {
            string statePath = Path.Combine(tempDir, "midflight-fail.json");
            var q = new InMemoryOvernightQueueGateway();
            var wt = new InMemoryWorktreeCoordinator();
            var pr = new InMemoryDraftPrAuthority();
            var wrappedStore = new FailingStateStoreWrapper(new FileEngineeringWorkflowStateStore(statePath));
            var coord = new EngineeringWorkflowCoordinator(q, wt, pr,
                new EngineeringFeatureOptions(Enabled: true, OwnerActorIds: FixtureOwners(), MaxConcurrentPlans: 1),
                new MutableTimeProvider(now),
                wrappedStore);

            var (d1, t1) = MakeFixtureDecision(builderId, reviewer.ActorId, branch: "feature/midfail", specPath: "specs/midfail/1.md", pathPrefix: "src/MidFail", testPathPrefix: "tests/MidFail");
            var p1 = coord.ApprovePlan(op, PlanApprovalRecord.Create(op, coord.TranslateRoomDecisionToPlan(op, d1, t1), now, TimeSpan.FromMinutes(20)));

            // Allow Transaction #1 (QueueingInFlight=true) to commit, then fail the next 2 updates (WorktreeOperationKey + catch cleanup)!
            wrappedStore.SkipThenFail(skipCount: 1, failCount: 2);
            await AssertContractErrorAsync(ErrorCode.Unavailable,
                () => coord.QueueApprovedPlanAsync(op, p1.PlanId, p1.Revision, Guid.NewGuid()),
                "Mid-flight journal write failure throws Unavailable before touching authorities");
            Assert(q.ActiveCount == 0 && wt.ActiveLeaseCount == 0, "No external resources were allocated");

            // Journal is now writable again: same coordinator instance MUST NOT be permanently stuck in flight!
            var inspected = coord.InspectPlan(op, p1.PlanId)!;
            Assert(inspected.RollbackUnverified, "Abandoned local in-flight write failure must surface RollbackUnverified for recovery");
            var recovered = await coord.RollbackPlanAsync(op, inspected.PlanId, inspected.Revision, "recover abandoned in-flight");
            Assert(recovered.State == EngineeringPlanState.RolledBack && !recovered.RollbackUnverified,
                "RollbackPlanAsync on same coordinator instance must recover abandoned local in-flight state once journal is writable");
        }
    }
    finally
    {
        try
        {
            string subDir = Path.Combine(tempDir, "real-fs");
            string statePath = Path.Combine(subDir, "journal.json");
            if (Directory.Exists(subDir))
                SetJournalWriteBlocked(subDir, statePath, blocked: false);
            Directory.Delete(tempDir, true);
        }
        catch { }
    }
}


static (EngineeringWorkflowCoordinator C, InMemoryOvernightQueueGateway Q, InMemoryWorktreeCoordinator W,
    InMemoryDraftPrAuthority P) Rig(IEngineeringWorkflowStateStore? store = null, EngineeringFeatureOptions? options = null)
{
    var q = new InMemoryOvernightQueueGateway();
    var w = new InMemoryWorktreeCoordinator();
    var p = new InMemoryDraftPrAuthority();
    return (new(q, w, p, options ?? new(true, true, OwnerActorIds: FixtureOwners()), new MutableTimeProvider(FixedNow()), store), q, w, p);
}

static EngineeringPlanSnapshot Approved(EngineeringWorkflowCoordinator c, Caller op, Guid reviewer,
    string tag = "a", string? branch = null)
{
    var (d, tasks) = MakeFixtureDecision(Guid.NewGuid(), reviewer, branch ?? $"feature/work-{tag}",
        $"specs/c23/{tag}.md", $"src/Work{tag}", $"tests/Work{tag}");
    var draft = c.TranslateRoomDecisionToPlan(op, d, tasks);
    return c.ApprovePlan(op, PlanApprovalRecord.Create(op, draft, FixedNow(), TimeSpan.FromMinutes(20)));
}

static async Task IndependentOwnerAndSpecAsync()
{
    var op = new Caller(FixtureOwners()[0]);
    var other = new Caller(FixtureOwners()[1]);
    var reviewer = new Caller(Guid.NewGuid());
    var (d, tasks) = MakeFixtureDecision(Guid.NewGuid(), reviewer.ActorId);
    foreach (var role in new[] { "unset", "stranger", "builder", "reviewer" })
    {
        var (host, q, w, _) = Rig(options: role == "unset" ? new(true) : null);
        var actor = role == "stranger" ? new Caller(Guid.NewGuid()) : op;
        var input = role switch
        {
            "builder" => d with { BuilderActorId = actor.ActorId },
            "reviewer" => d with { IndependentReviewerId = actor.ActorId },
            _ => d
        };
        var draft = host.TranslateRoomDecisionToPlan(actor, input, tasks);
        AssertContractError(ErrorCode.Denied, () => host.ApprovePlan(actor,
            PlanApprovalRecord.Create(actor, draft, FixedNow(), TimeSpan.FromMinutes(5))), role);
        Assert(q.ActiveCount == 0 && w.ActiveLeaseCount == 0, "no unauthorized work");
    }

    var (c, _, _, _) = Rig();
    AssertContractError(ErrorCode.Denied, () => c.TranslateRoomDecisionToPlan(op,
        d with { BuilderActorId = reviewer.ActorId }, tasks), "same builder and reviewer");
    AssertContractError(ErrorCode.Denied, () => c.TranslateRoomDecisionToPlan(op, d,
        [tasks[0] with { AllowedPathPrefixes = ["src/Elsewhere"] }]), "outside branch scope");
    foreach (string path in new[] { ".github/workflows", ".gitattributes", "AGENTS.md", "install", "src/Poe.Contracts", "src/PoeWin/LiveLane.cs", "CON", "src/nul.txt", "lpt9", "COM1.log" })
    {
        var (bad, steps) = MakeFixtureDecision(Guid.NewGuid(), reviewer.ActorId, pathPrefix: path);
        AssertContractError(path is "CON" or "src/nul.txt" or "lpt9" or "COM1.log" ? ErrorCode.InvalidInput : ErrorCode.Denied,
            () => c.TranslateRoomDecisionToPlan(op, bad, steps), path);
    }
    const string forged = "intro\r\n## Independent Tasks\r### forged\n- Paths: .github/workflows\n- Verify: fake";
    var plan = c.TranslateRoomDecisionToPlan(op, d with { Summary = forged }, [tasks[0] with { Objective = forged }, tasks[1]]);
    Assert(plan.SpecMarkdown.Split("> intro\n> ## Independent Tasks\n> ### forged\n> - Paths: .github/workflows\n> - Verify: fake").Length == 3,
        "summary and objective cannot inject spec structure");
    AssertContractError(ErrorCode.Denied, () => c.RevisePlan(other, plan.PlanId, plan.Revision, d, tasks), "foreign revise");
    AssertContractError(ErrorCode.Denied, () => c.RejectPlan(other, plan.PlanId, plan.Revision, "no"), "foreign reject");
    AssertContractError(ErrorCode.InvalidInput, () => c.RevisePlan(op, plan.PlanId, plan.Revision, d with { Title = "" }, tasks), "revalidate revision");
    var rejected = c.RejectPlan(op, plan.PlanId, plan.Revision, "no");
    AssertContractError(ErrorCode.InvalidState, () => c.RevisePlan(op, rejected.PlanId, rejected.Revision, d, tasks), "revive rejected");
    var a = Approved(c, op, reviewer.ActorId);
    await AssertContractErrorAsync(ErrorCode.Denied, () => c.QueueApprovedPlanAsync(other, a.PlanId, a.Revision, Guid.NewGuid()), "foreign queue");
    var queued = await c.QueueApprovedPlanAsync(op, a.PlanId, a.Revision, Guid.NewGuid());
    var sha = GitSha('a');
    var now = FixedNow();
    var partial = c.RecordTestEvidence(op, a.PlanId, queued.Revision, [PassingEvidence(queued, sha, now)[0]]);
    var incomplete = c.SubmitIndependentReview(reviewer, a.PlanId, partial.Revision, MakeReview(partial, reviewer.ActorId, sha, now));
    Assert(incomplete.State == EngineeringPlanState.Queued, "one passing command is insufficient");
    var full = c.RecordTestEvidence(op, a.PlanId, incomplete.Revision, PassingEvidence(queued, sha, now));
    var denied = c.SubmitIndependentReview(reviewer, a.PlanId, full.Revision, MakeReview(full, reviewer.ActorId, sha, now, false));
    Assert(denied.State == EngineeringPlanState.Queued, "negative review blocks readiness");
    await AssertContractErrorAsync(ErrorCode.InvalidState, () => c.PublishDraftPrAsync(op, a.PlanId, denied.Revision, sha, Guid.NewGuid()), "negative review");
    var ready = c.SubmitIndependentReview(reviewer, a.PlanId, denied.Revision, MakeReview(denied, reviewer.ActorId, sha, now));
    await AssertContractErrorAsync(ErrorCode.Denied, () => c.PublishDraftPrAsync(other, a.PlanId, ready.Revision, sha, Guid.NewGuid()), "foreign publish");
    await AssertContractErrorAsync(ErrorCode.Denied, () => c.RollbackPlanAsync(other, a.PlanId, ready.Revision, "stop"), "foreign rollback");
    var rolled = await c.RollbackPlanAsync(op, a.PlanId, ready.Revision, "stop");
    AssertContractError(ErrorCode.InvalidState, () => c.RevisePlan(op, rolled.PlanId, rolled.Revision, d, tasks), "revive rolled back");
}


static async Task IndependentReceiptFieldsAsync()
{
    var op = new Caller(FixtureOwners()[0]);
    var reviewer = new Caller(Guid.NewGuid());
    foreach (var field in new[] { "lease-plan", "queue-plan", "queue-spec", "queue-digest", "pr-plan", "pr-draft", "pr-url", "pr-head", "pr-digest" })
    {
        var (c, q, w, p) = Rig();
        var plan = Approved(c, op, reviewer.ActorId);
        var key = Guid.NewGuid();
        int foreignCleanup = 0;
        if (field == "lease-plan")
        {
            w.OnAcquire = async (req, ct) =>
            {
                w.OnAcquire = null;
                return await w.AcquireWorktreeAsync(req with { PlanId = Guid.NewGuid() }, ct);
            };
            w.OnRelease = (_, _, _, _) => { foreignCleanup++; return Task.FromResult(true); };
            await AssertContractErrorAsync(ErrorCode.Denied, () => c.QueueApprovedPlanAsync(op, plan.PlanId, plan.Revision, key), field);
            Assert(foreignCleanup == 0 && w.ActiveLeaseCount == 1 && q.ActiveCount == 0, "foreign lease untouched");
            continue;
        }
        bool publish = field.StartsWith("pr-", StringComparison.Ordinal);
        if (!publish)
        {
            q.OnEnqueue = async (req, ct) =>
            {
                q.OnEnqueue = null;
                return await q.EnqueueSpecAsync(field switch
                {
                    "queue-plan" => req with { PlanId = Guid.NewGuid() },
                    "queue-spec" => req with { SpecSha256 = Sha('0') },
                    _ => req with { PlanDigest = Sha('0') }
                }, ct);
            };
            q.OnWithdraw = (_, _, _, _, _) =>
            {
                if (field == "queue-plan") foreignCleanup++;
                throw new IOException("withdrawal unavailable");
            };
            await AssertContractErrorAsync(ErrorCode.Unavailable, () => c.QueueApprovedPlanAsync(op, plan.PlanId, plan.Revision, key), field);
        }
        else
        {
            var queued = await c.QueueApprovedPlanAsync(op, plan.PlanId, plan.Revision, Guid.NewGuid());
            var sha = GitSha('a');
            var ready = VerifyAndApproveForPublish(c, op, reviewer, queued, sha, FixedNow());
            p.OnPublish = async (req, ct) =>
            {
                p.OnPublish = null;
                var receipt = await p.PublishDraftPrAsync(field switch
                {
                    "pr-plan" => req with { PlanId = Guid.NewGuid() },
                    "pr-digest" => req with { PlanDigest = Sha('0') },
                    "pr-head" => req with { HeadSha = GitSha('b') },
                    _ => req
                }, ct);
                return field switch
                {
                    "pr-draft" => receipt with { IsDraft = false },
                    "pr-url" => receipt with { Url = receipt.Url + "0" },
                    _ => receipt
                };
            };
            p.OnClose = (_, _, _, _, _, _) =>
            {
                if (field == "pr-plan") foreignCleanup++;
                throw new IOException("close unavailable");
            };
            await AssertContractErrorAsync(ErrorCode.Denied, () => c.PublishDraftPrAsync(op, plan.PlanId, ready.Revision, sha, key), field);
        }
        var failed = c.InspectPlan(op, plan.PlanId)!;
        if (field is "queue-plan" or "pr-plan")
        {
            Assert(foreignCleanup == 0 && !failed.RollbackUnverified, field + " foreign resource untouched");
            continue;
        }
        Assert(failed.RollbackUnverified && w.ActiveLeaseCount == 1 && (publish ? p.OpenPullCount : q.ActiveCount) == 1,
            field + " live effect keeps reservation");
        await AssertContractErrorAsync(ErrorCode.InvalidState, () => c.QueueApprovedPlanAsync(op, plan.PlanId, failed.Revision, Guid.NewGuid()), "no duplicate effect");
        q.OnWithdraw = publish ? null : (_, _, _, _, _) => Task.FromResult(true);
        p.OnClose = (_, _, _, _, _, _) => Task.FromResult(true);
        var pending = await c.RollbackPlanAsync(op, plan.PlanId, failed.Revision, "still present");
        Assert(pending.RollbackUnverified && w.ActiveLeaseCount == 1, field + " ack alone cannot prove absence");
        q.OnWithdraw = null;
        p.OnClose = null;
        var clean = await c.RollbackPlanAsync(op, plan.PlanId, pending.Revision, "retry");
        Assert(!clean.RollbackUnverified && w.ActiveLeaseCount == 0 && q.ActiveCount == 0 && p.OpenPullCount == 0,
            field + " verified cleanup");
    }
}


static async Task AdmissionWithoutAuthorityGuardsAsync()
{
    var op = new Caller(FixtureOwners()[0]);
    var reviewer = new Caller(Guid.NewGuid());
    foreach (string source in new[] { "queue", "pr", "worktree", "branch" })
    {
        var (c, q, w, p) = Rig();
        var plan = Approved(c, op, reviewer.ActorId);
        if (source == "queue") q.OnListActive = _ => throw new IOException();
        if (source == "pr") p.OnListActive = _ => throw new IOException();
        if (source == "worktree") w.OnListActive = _ => throw new IOException();
        if (source == "branch") w.OnListActive = _ => Task.FromResult<ImmutableArray<ActiveWorktreeReservation>>(
            [new(Guid.NewGuid(), Guid.NewGuid(), new RepositoryTarget("saljoki", "poe-win"), "feature/work-a", ["src/Other"])]);
        await AssertContractErrorAsync(source == "branch" ? ErrorCode.Conflict : ErrorCode.Unavailable,
            () => c.QueueApprovedPlanAsync(op, plan.PlanId, plan.Revision, Guid.NewGuid()), source);
        Assert(w.ActiveLeaseCount == 0 && q.ActiveCount == 0, "admission failed before effects");
    }

    var store = new InMemoryEngineeringWorkflowStateStore();
    var (first, _, leases, _) = Rig(store);
    var one = Approved(first, op, reviewer.ActorId);
    var queueKey = Guid.NewGuid();
    var publishKey = Guid.NewGuid();
    bool checkedOwner = false;
    leases.OnListActive = _ =>
    {
        var version = store.Load()!.Version;
        Rig(store);
        checkedOwner = store.Load()!.Version == version && store.Load()!.Plans.Single().QueueingInFlight;
        return Task.FromResult(ImmutableArray<ActiveWorktreeReservation>.Empty);
    };
    var queued = await first.QueueApprovedPlanAsync(op, one.PlanId, one.Revision, queueKey);
    Assert(checkedOwner, "second in-process coordinator must preserve a live owner without file leases");
    var sha = GitSha('1');
    var ready = VerifyAndApproveForPublish(first, op, reviewer, queued, sha, FixedNow());
    await first.PublishDraftPrAsync(op, ready.PlanId, ready.Revision, sha, publishKey);

    // Empty authorities cannot see or reject the first coordinator's branch or operation keys.
    var (next, nq, nw, np) = Rig(store);
    var duplicate = Approved(next, op, reviewer.ActorId, "b", "feature/work-a");
    await AssertContractErrorAsync(ErrorCode.Conflict, () => next.QueueApprovedPlanAsync(op, duplicate.PlanId, duplicate.Revision, Guid.NewGuid()), "journal branch");
    var two = Approved(next, op, reviewer.ActorId, "c");
    bool listed = false;
    nw.OnListActive = _ => { listed = true; return Task.FromResult(ImmutableArray<ActiveWorktreeReservation>.Empty); };
    await AssertContractErrorAsync(ErrorCode.Conflict, () => next.QueueApprovedPlanAsync(op, two.PlanId, two.Revision, queueKey), "journal queue key");
    Assert(!listed && nq.ActiveCount == 0, "reject foreign queue key before authorities");
    var second = await next.QueueApprovedPlanAsync(op, two.PlanId, two.Revision, Guid.NewGuid());
    var reviewed = VerifyAndApproveForPublish(next, op, reviewer, second, sha, FixedNow());
    await AssertContractErrorAsync(ErrorCode.Conflict, () => next.PublishDraftPrAsync(op, two.PlanId, reviewed.Revision, sha, publishKey), "journal publish key");
    Assert(np.OpenPullCount == 0, "foreign publish key never dispatched");
    var revoked = Rig(store, new(true, true)).C;
    await AssertContractErrorAsync(ErrorCode.Denied, () => revoked.PublishDraftPrAsync(op, two.PlanId, reviewed.Revision, sha, Guid.NewGuid()), "owner configuration removed at publish");
    await AssertContractErrorAsync(ErrorCode.Denied, () => revoked.QueueApprovedPlanAsync(op, duplicate.PlanId, duplicate.Revision, Guid.NewGuid()), "owner configuration removed at queue");
}


static async Task JournalGuardsAsync()
{
    var id = Guid.NewGuid();
    var path = JournalPath(id);
    var dir = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    try
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, RedirectStandardOutput = true };
        if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(MutableTimeProvider).Assembly.Location);
        start.ArgumentList.Add("--lock-owner");
        start.ArgumentList.Add(id.ToString("N"));
        using var child = Process.Start(start)!;
        try
        {
            Assert(await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30)) == "locked", "journal barrier");
            try
            {
                using var probe = File.Open(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                throw new Exception("child must hold journal lock through Update callback");
            }
            catch (IOException ex) when (ex.HResult is 11 or 35 or 32 or unchecked((int)0x80070020)) { }
        }
        finally
        {
            if (!child.HasExited) child.Kill();
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }

        var op = new Caller(FixtureOwners()[0]);
        var c = OpenCoordinator(path, new());
        var plan = Approved(c, op, Guid.NewGuid());
        string lease = $"{path}.{plan.PlanId:N}.lease";
        using (File.Open(lease, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            await AssertContractErrorAsync(ErrorCode.HostBusy, () => c.QueueApprovedPlanAsync(op, plan.PlanId, plan.Revision, Guid.NewGuid()), "busy lease");
        var link = Path.Combine(dir.FullName, "link");
        try { Directory.CreateSymbolicLink(link, Directory.CreateDirectory(Path.Combine(dir.FullName, "real")).FullName); }
        catch (Exception ex) when (OperatingSystem.IsWindows() && (ex is UnauthorizedAccessException || ex.HResult == unchecked((int)0x80070522)))
        {
            Console.WriteLine("SKIP symlink cases require Windows link privilege");
            return;
        }
        AssertContractError(ErrorCode.Denied, () => OpenCoordinator(Path.Combine(link, "state.json"), new()), "linked directory");
        foreach (var file in new[] { path, path + ".lock", lease })
        {
            File.Move(file, file + ".real");
            File.CreateSymbolicLink(file, file + ".real");
            if (file == lease)
                await AssertContractErrorAsync(ErrorCode.Denied, () => c.QueueApprovedPlanAsync(op, plan.PlanId, plan.Revision, Guid.NewGuid()), "linked lease");
            else
                AssertContractError(ErrorCode.Denied, () => OpenCoordinator(path, new()), "linked " + Path.GetFileName(file));
            File.Delete(file);
            File.Move(file + ".real", file);
        }
    }
    finally { dir.Delete(true); }
}

sealed class FailingStateStoreWrapper(IEngineeringWorkflowStateStore inner) : IEngineeringWorkflowStateStore
{
    int skipRemaining;
    int failRemaining;

    public void SkipThenFail(int skipCount, int failCount)
    {
        skipRemaining = skipCount;
        failRemaining = failCount;
    }

    public EngineeringWorkflowPersistedState? Load() => inner.Load();

    public void Save(EngineeringWorkflowPersistedState state)
    {
        ThrowIfArmed();
        inner.Save(state);
    }

    public EngineeringWorkflowPersistedState Update(Func<EngineeringWorkflowPersistedState?, EngineeringWorkflowPersistedState> mutator)
    {
        ThrowIfArmed();
        return inner.Update(mutator);
    }

    void ThrowIfArmed()
    {
        if (skipRemaining > 0)
        {
            skipRemaining--;
            return;
        }
        if (failRemaining > 0)
        {
            failRemaining--;
            throw new IOException("simulated transient journal write failure");
        }
    }
}

sealed class MutableTimeProvider(DateTimeOffset start) : TimeProvider
{
    DateTimeOffset current = start;
    public void Advance(TimeSpan delta) => current += delta;
    public override DateTimeOffset GetUtcNow() => current;
}
