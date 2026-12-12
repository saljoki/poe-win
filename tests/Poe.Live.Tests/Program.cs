using System.Collections.Immutable;
using Poe.Contracts;
using Poe.Live;
using Poe.Policy;

var tests = new (string Name, Func<Task> Run)[]
{
    ("AdmissionAndLateLaunch", AdmissionAndLateLaunchAsync),
    ("FeatureDisabledByDefaultAllOperationsDeniedAndLegacyLaneIsolated", FeatureDisabledByDefaultAllOperationsDeniedAndLegacyLaneIsolatedAsync),
    ("SyntheticLaunchStatusReconnectStopAcrossMultipleProtocols", SyntheticLaunchStatusReconnectStopAcrossMultipleProtocolsAsync),
    ("UnauthorizedCallerCrossOperatorAndApprovalValidationDenied", UnauthorizedCallerCrossOperatorAndApprovalValidationDeniedAsync),
    ("ReconnectCrossAgentPinSpoofingAndNullAccountPinDenied", ReconnectCrossAgentPinSpoofingAndNullAccountPinDeniedAsync),
    ("C28PolicyEnforcementBillingAndRealProviderGatesOnLaunchAndReconnect", C28PolicyEnforcementBillingAndRealProviderGatesOnLaunchAndReconnectAsync),
    ("WorkspaceIsolationBlocksNestedSymlinkUncRootAndCaseAliasedAccounts", WorkspaceIsolationBlocksNestedSymlinkUncRootAndCaseAliasedAccountsAsync),
    ("CancellationFaultNullResultCleanupAndStopRetryRecovery", CancellationFaultNullResultCleanupAndStopRetryRecoveryAsync),
    ("ReconnectFailurePathsExpiryToctouAndProbeAutoReap", ReconnectFailurePathsExpiryToctouAndProbeAutoReapAsync),
    ("ConcurrentReconnectAndStopRaceSerializedAtomically", ConcurrentReconnectAndStopRaceSerializedAtomicallyAsync),
    ("ForbiddenEndpointsRejectedAndDualHandlesCleanedUp", ForbiddenEndpointsRejectedAndDualHandlesCleanedUpAsync),
    ("NativeHandleAndCredentialRedactionBeforeTruncationAcrossAllPaths", NativeHandleAndCredentialRedactionBeforeTruncationAcrossAllPathsAsync),
    ("BoundedAdapterTimeoutsAndUnknownReconciliationRecovery", BoundedAdapterTimeoutsAndUnknownReconciliationRecoveryAsync),
    ("AllSecurityGuardMutantsAndUnknownStateSemanticsPinned", AllSecurityGuardMutantsAndUnknownStateSemanticsPinnedAsync),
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

Console.WriteLine($"ALL {passed}/{tests.Length} Poe.Live.Tests PASSED");
return 0;

static void Assert(bool cond, string msg)
{
    if (!cond) throw new Exception("Assertion failed: " + msg);
}

static async Task AssertContractErrorAsync(ErrorCode expected, Func<Task> action, string context)
{
    try
    {
        await action();
    }
    catch (ContractException ex) when (ex.Code == expected)
    {
        return;
    }
    catch (Exception ex)
    {
        throw new Exception($"{context}: expected ContractException({expected}), got {ex.GetType().Name}: {ex.Message}");
    }
    throw new Exception($"{context}: expected ContractException({expected}), but succeeded.");
}

static void AssertContractError(ErrorCode expected, Action action, string context)
{
    try
    {
        action();
    }
    catch (ContractException ex) when (ex.Code == expected)
    {
        return;
    }
    catch (Exception ex)
    {
        throw new Exception($"{context}: expected ContractException({expected}), got {ex.GetType().Name}: {ex.Message}");
    }
    throw new Exception($"{context}: expected ContractException({expected}), but succeeded.");
}

static DateTimeOffset FixedNow() => new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

static string TestWorkspace(string name) =>
    Path.Combine(Path.GetTempPath(), "poe-c25-ws", name);

static (CapabilityPolicyEngine Engine, InMemoryGrantAuthority Grants, AgentPolicyPin Pin, string Digest, Guid ProjectId, Guid RoomId, Guid TurnId, string PolicyVersion, MutableTimeProvider Clock)
    CreatePolicyFixture(
        Caller op,
        Guid providerId,
        string? accountRef,
        DateTimeOffset now,
        PolicyProfile profile = PolicyProfile.V2BoundedExtension,
        bool grantSessionResume = true,
        TermsAttestation terms = TermsAttestation.Permitted,
        Entitlement entitlement = Entitlement.Permitted,
        IsolationTier isolation = IsolationTier.PerPairEgressFiltered,
        BillingMode billing = BillingMode.Fixture,
        bool paidOptIn = false,
        string executionProfile = "fixture.synthetic",
        Guid? agentIdOverride = null,
        Guid? projectIdOverride = null,
        Guid? roomIdOverride = null,
        bool registerPrincipal = true)
{
    var clock = new MutableTimeProvider(now);
    var projectId = projectIdOverride ?? Guid.NewGuid();
    var roomId = roomIdOverride ?? Guid.NewGuid();
    var turnId = Guid.NewGuid();
    var agentId = agentIdOverride ?? Guid.NewGuid();
    const string policyVersion = "v2.c25.test";

    var grants = new InMemoryGrantAuthority();
    var otherApprover = new Caller(Guid.NewGuid());
    ImmutableArray<PrincipalBinding> principals = registerPrincipal
        ? [new PrincipalBinding(op, PrincipalRole.Operator, [projectId], CanApproveActions: true)]
        : [new PrincipalBinding(otherApprover, PrincipalRole.Operator, [projectId], CanApproveActions: true)];
    var options = new PolicyEngineOptions(
        Profile: profile,
        ActivePolicyVersion: policyVersion,
        ApproverActorId: registerPrincipal ? op.ActorId : otherApprover.ActorId,
        Principals: principals,
        Destinations: []);

    var engine = new CapabilityPolicyEngine(options, grants, clock);

    var pin = new AgentPolicyPin(
        AgentId: agentId,
        ProviderId: providerId,
        ProviderAccountRef: accountRef,
        ModelId: "fixture-model",
        ExecutionProfile: executionProfile,
        AdvertisedCapabilities: PolicyCapabilities.Canonical([PolicyCapabilities.SessionResume, PolicyCapabilities.TurnText]),
        EnrollmentRevision: 1,
        Enabled: true,
        Entitlement: entitlement,
        Terms: terms,
        Billing: billing,
        PaidApiExplicitOptIn: paidOptIn,
        Isolation: isolation,
        HasFilesystemQuota: true,
        AcceptedRisks: []);

    string digest = pin.ComputeIdentityDigest();

    if (grantSessionResume)
    {
        grants.Issue(
            scope: new GrantScope(roomId, turnId, agentId),
            capabilities: [PolicyCapabilities.SessionResume],
            resources: [],
            policyVersion: policyVersion,
            expiresUtc: now.AddHours(2));
    }

    return (engine, grants, pin, digest, projectId, roomId, turnId, policyVersion, clock);
}

static InteractiveSessionLaunchRequest MakeLaunchRequest(
    Caller op,
    (CapabilityPolicyEngine Engine, InMemoryGrantAuthority Grants, AgentPolicyPin Pin, string Digest, Guid ProjectId, Guid RoomId, Guid TurnId, string PolicyVersion, MutableTimeProvider Clock) fx,
    DateTimeOffset now,
    InteractiveProtocolKind protocol = InteractiveProtocolKind.SyntheticFixture,
    string workspaceName = "ws-a",
    Classification classification = Classification.Private,
    InteractiveSessionApproval? approvalOverride = null,
    TimeSpan? ttl = null,
    string? accountRefOverride = null)
{
    var binding = new InteractiveSessionBinding(
        Protocol: protocol,
        ProviderId: fx.Pin.ProviderId,
        ProviderAccountRef: accountRefOverride ?? fx.Pin.ProviderAccountRef ?? "acct.fallback",
        AgentId: fx.Pin.AgentId,
        RoomId: fx.RoomId,
        ProjectId: fx.ProjectId,
        ExecutionProfile: fx.Pin.ExecutionProfile,
        WorkspacePath: TestWorkspace(workspaceName));

    var approval = approvalOverride ?? InteractiveSessionApproval.Create(op, binding, now, TimeSpan.FromMinutes(10));
    return new InteractiveSessionLaunchRequest(
        Caller: op,
        Approval: approval,
        Binding: binding,
        TurnId: fx.TurnId,
        Classification: classification,
        PolicyVersion: fx.PolicyVersion,
        AgentPin: fx.Pin,
        ExpectedAgentIdentityDigest: fx.Digest,
        ExpectedEnrollmentRevision: 1,
        ConfiguredFeatures: [PolicyCapabilities.SessionResume],
        Ttl: ttl ?? TimeSpan.FromHours(1));
}

static async Task FeatureDisabledByDefaultAllOperationsDeniedAndLegacyLaneIsolatedAsync()
{
    var now = FixedNow();
    var op = new Caller(Guid.NewGuid());
    var fx = CreatePolicyFixture(op, Guid.NewGuid(), "acct.one", now);
    var adapter = new SyntheticInteractiveAdapter();

    // Contradictory options (Enabled: false, AllowRealOfficialInterfaces: true) rejected
    AssertContractError(ErrorCode.InvalidInput,
        () => new InteractiveSessionManager(fx.Engine, [adapter], new LiveFeatureOptions(Enabled: false, AllowRealOfficialInterfaces: true), fx.Clock),
        "Contradictory disabled+real options rejected");
    AssertContractError(ErrorCode.InvalidInput,
        () => new InteractiveSessionManager(fx.Engine, [adapter], new LiveFeatureOptions(Enabled: true, AdapterOperationTimeout: TimeSpan.Zero), fx.Clock),
        "Zero adapter timeout rejected");

    var mgr = new InteractiveSessionManager(fx.Engine, [adapter], options: null, clock: fx.Clock);
    Assert(!mgr.IsEnabled, "C25 must be disabled by default");

    var inv = mgr.GetInventory(op);
    Assert(!inv.Enabled && !inv.RealOfficialInterfacesAllowed && inv.LegacyLiveLaneIsolated && inv.ActiveSessions == 0 && inv.Sessions.IsEmpty,
        "Default-off inventory must report disabled and legacy LiveLane isolated");

    var req = MakeLaunchRequest(op, fx, now);
    AssertContractError(ErrorCode.Denied, () => mgr.Inspect(op, Guid.NewGuid()), "Inspect disabled");
    await AssertContractErrorAsync(ErrorCode.Denied, () => mgr.LaunchAsync(req), "Launch disabled");
    await AssertContractErrorAsync(ErrorCode.Denied, () => mgr.ProbeStatusAsync(op, Guid.NewGuid()), "Probe disabled");
    await AssertContractErrorAsync(ErrorCode.Denied, () => mgr.ReconnectAsync(new InteractiveSessionReconnectRequest(
        op, Guid.NewGuid(), 1, req.Binding, fx.TurnId, Classification.Private, fx.PolicyVersion, fx.Pin, fx.Digest, 1, [PolicyCapabilities.SessionResume])),
        "Reconnect disabled");
    await AssertContractErrorAsync(ErrorCode.Denied, () => mgr.StopAsync(new InteractiveSessionStopRequest(op, Guid.NewGuid(), 1, "stop")), "Stop disabled");
    AssertContractError(ErrorCode.Denied, () => mgr.ReconcileUnknown(new InteractiveSessionReconcileRequest(op, Guid.NewGuid(), 1, "verified")), "Reconcile disabled");
    Assert(adapter.LaunchCalls == 0, "Disabled manager must never invoke adapter");
}

static async Task SyntheticLaunchStatusReconnectStopAcrossMultipleProtocolsAsync()
{
    var now = FixedNow();
    var op = new Caller(Guid.NewGuid());
    var clock = new MutableTimeProvider(now);
    var provA = Guid.NewGuid();
    var provB = Guid.NewGuid();
    var projectId = Guid.NewGuid();
    var roomId = Guid.NewGuid();

    var grants = new InMemoryGrantAuthority();
    const string polVer = "v2.c25.multi";
    var engine = new CapabilityPolicyEngine(
        new PolicyEngineOptions(PolicyProfile.V2BoundedExtension, polVer, op.ActorId,
            [new PrincipalBinding(op, PrincipalRole.Operator, [projectId], CanApproveActions: true)], []),
        grants, clock);

    // B4: Non-SyntheticFixture protocols ALWAYS require explicit AllowRealOfficialInterfaces + non-Fixture billing + SupportsOfficialInteractiveSession.
    var synthClaude = new SyntheticInteractiveAdapter(InteractiveProtocolKind.ClaudeRemoteControl, isRealProvider: false, supportsOfficialInteractiveSession: true);
    var synthCodex = new SyntheticInteractiveAdapter(InteractiveProtocolKind.CodexAppServer, isRealProvider: false, supportsOfficialInteractiveSession: true);
    var mgr = new InteractiveSessionManager(engine, [synthClaude, synthCodex],
        new LiveFeatureOptions(Enabled: true, AllowRealOfficialInterfaces: true), clock);

    var agent1 = Guid.NewGuid();
    var agent2 = Guid.NewGuid();
    var turn1 = Guid.NewGuid();
    var turn2 = Guid.NewGuid();

    var pin1 = new AgentPolicyPin(agent1, provA, "acct.claude", "claude-fixture", "fixture.synthetic",
        PolicyCapabilities.Canonical([PolicyCapabilities.SessionResume]), 1, true, Entitlement.Permitted,
        TermsAttestation.Permitted, BillingMode.Subscription, false, IsolationTier.PerPairEgressFiltered, true, []);
    var pin2 = new AgentPolicyPin(agent2, provB, "acct.codex", "codex-fixture", "fixture.synthetic",
        PolicyCapabilities.Canonical([PolicyCapabilities.SessionResume]), 1, true, Entitlement.Permitted,
        TermsAttestation.Permitted, BillingMode.Subscription, false, IsolationTier.PerPairEgressFiltered, true, []);

    grants.Issue(new GrantScope(roomId, turn1, agent1), [PolicyCapabilities.SessionResume], [], polVer, now.AddHours(2));
    grants.Issue(new GrantScope(roomId, turn2, agent2), [PolicyCapabilities.SessionResume], [], polVer, now.AddHours(2));

    var b1 = new InteractiveSessionBinding(InteractiveProtocolKind.ClaudeRemoteControl, provA, "acct.claude", agent1, roomId, projectId, "fixture.synthetic", TestWorkspace("claude-ws"));
    var b2 = new InteractiveSessionBinding(InteractiveProtocolKind.CodexAppServer, provB, "acct.codex", agent2, roomId, projectId, "fixture.synthetic", TestWorkspace("codex-ws"));

    var s1 = await mgr.LaunchAsync(new InteractiveSessionLaunchRequest(op, InteractiveSessionApproval.Create(op, b1, now, TimeSpan.FromMinutes(10)), b1, turn1,
        Classification.Private, polVer, pin1, pin1.ComputeIdentityDigest(), 1, [PolicyCapabilities.SessionResume], TimeSpan.FromHours(1)));
    var s2 = await mgr.LaunchAsync(new InteractiveSessionLaunchRequest(op, InteractiveSessionApproval.Create(op, b2, now, TimeSpan.FromMinutes(10)), b2, turn2,
        Classification.Private, polVer, pin2, pin2.ComputeIdentityDigest(), 1, [PolicyCapabilities.SessionResume], TimeSpan.FromHours(1)));

    var inv = mgr.GetInventory(op);
    Assert(inv.ActiveSessions == 2 && inv.Sessions.Length == 2, $"Expected 2 active sessions, got {inv.ActiveSessions}");

    var probed = await mgr.ProbeStatusAsync(op, s2.SessionId);
    Assert(probed.State == InteractiveSessionState.Running && synthCodex.ProbeCalls == 1, "Probe must confirm Running");

    var reconnected = await mgr.ReconnectAsync(new InteractiveSessionReconnectRequest(
        op, s2.SessionId, s2.Revision, b2, turn2, Classification.Private, polVer, pin2, pin2.ComputeIdentityDigest(), 1, [PolicyCapabilities.SessionResume]));
    Assert(reconnected.State == InteractiveSessionState.Running && reconnected.ReconnectCount == 1 && reconnected.Revision > s2.Revision,
        "Reconnect must increment reconnectCount and revision");

    await AssertContractErrorAsync(ErrorCode.StaleRevision, () => mgr.ReconnectAsync(new InteractiveSessionReconnectRequest(
        op, s2.SessionId, s2.Revision, b2, turn2, Classification.Private, polVer, pin2, pin2.ComputeIdentityDigest(), 1, [PolicyCapabilities.SessionResume])),
        "Stale revision reconnect rejected");

    // Stale stop revision rejected; control char in reason rejected
    await AssertContractErrorAsync(ErrorCode.StaleRevision, () => mgr.StopAsync(new InteractiveSessionStopRequest(op, reconnected.SessionId, s2.Revision, "stale")), "Stale stop rejected");
    await AssertContractErrorAsync(ErrorCode.InvalidInput, () => mgr.StopAsync(new InteractiveSessionStopRequest(op, reconnected.SessionId, reconnected.Revision, "bad\nreason")), "Control char in stop reason rejected");

    var stopped = await mgr.StopAsync(new InteractiveSessionStopRequest(op, reconnected.SessionId, reconnected.Revision, "operator finished"));
    Assert(stopped.State == InteractiveSessionState.Stopped && synthCodex.AliveHandleCount == 0, "Stop must transition to Stopped and terminate handle");

    // Idempotent stop on Stopped session returns Stopped
    var stoppedAgain = await mgr.StopAsync(new InteractiveSessionStopRequest(op, stopped.SessionId, stopped.Revision, "repeat"));
    Assert(stoppedAgain.State == InteractiveSessionState.Stopped && stoppedAgain.Revision == stopped.Revision, "Idempotent stop returns Stopped");

    await AssertContractErrorAsync(ErrorCode.InvalidState, () => mgr.ReconnectAsync(new InteractiveSessionReconnectRequest(
        op, stopped.SessionId, stopped.Revision, b2, turn2, Classification.Private, polVer, pin2, pin2.ComputeIdentityDigest(), 1, [PolicyCapabilities.SessionResume])),
        "Stopped session cannot reconnect");
}

static async Task UnauthorizedCallerCrossOperatorAndApprovalValidationDeniedAsync()
{
    var now = FixedNow();
    var opA = new Caller(Guid.NewGuid());
    var opB = new Caller(Guid.NewGuid());

    var fx = CreatePolicyFixture(opA, Guid.NewGuid(), "acct.auth", now);
    var adapter = new SyntheticInteractiveAdapter();
    var mgr = new InteractiveSessionManager(fx.Engine, [adapter], new LiveFeatureOptions(Enabled: true), fx.Clock);

    AssertContractError(ErrorCode.Unauthorized, () => mgr.GetInventory(new Caller(Message.SystemSenderId)), "System caller refused");
    AssertContractError(ErrorCode.Unauthorized, () => mgr.GetInventory(new Caller(Guid.Empty)), "Empty caller refused");

    // Unregistered principal maps PolicyOutcome.Unauthorized -> ErrorCode.Unauthorized
    var unregFx = CreatePolicyFixture(opA, Guid.NewGuid(), "acct.unreg", now, registerPrincipal: false);
    var unregMgr = new InteractiveSessionManager(unregFx.Engine, [adapter], new LiveFeatureOptions(Enabled: true), unregFx.Clock);
    await AssertContractErrorAsync(ErrorCode.Unauthorized, () => unregMgr.LaunchAsync(MakeLaunchRequest(opA, unregFx, now)), "Unregistered principal Unauthorized");

    var req = MakeLaunchRequest(opA, fx, now);

    // Approval TTL > 1 hour rejected
    var overlongApproval = new InteractiveSessionApproval(Guid.NewGuid(), opA.ActorId, req.Binding.ComputeDigest(), now, now.AddHours(2));
    await AssertContractErrorAsync(ErrorCode.InvalidInput, () => mgr.LaunchAsync(req with { Approval = overlongApproval }), "Overlong approval TTL rejected");

    // Expired, future-dated, wrong approver, wrong digest all denied
    var expiredApproval = new InteractiveSessionApproval(Guid.NewGuid(), opA.ActorId, req.Binding.ComputeDigest(), now.AddMinutes(-10), now.AddMinutes(-1));
    await AssertContractErrorAsync(ErrorCode.Denied, () => mgr.LaunchAsync(req with { Approval = expiredApproval }), "Expired approval denied");
    var futureApproval = new InteractiveSessionApproval(Guid.NewGuid(), opA.ActorId, req.Binding.ComputeDigest(), now.AddMinutes(5), now.AddMinutes(15));
    await AssertContractErrorAsync(ErrorCode.Denied, () => mgr.LaunchAsync(req with { Approval = futureApproval }), "Future approval denied");
    var wrongApprover = InteractiveSessionApproval.Create(opB, req.Binding, now, TimeSpan.FromMinutes(10));
    await AssertContractErrorAsync(ErrorCode.Denied, () => mgr.LaunchAsync(req with { Approval = wrongApprover }), "Mismatched approver denied");
    var otherBinding = req.Binding with { WorkspacePath = TestWorkspace("other-ws") };
    var wrongDigestApproval = InteractiveSessionApproval.Create(opA, otherBinding, now, TimeSpan.FromMinutes(10));
    await AssertContractErrorAsync(ErrorCode.Denied, () => mgr.LaunchAsync(req with { Approval = wrongDigestApproval }), "Wrong digest approval denied");

    // Binding vs AgentPin mismatch on LaunchAsync denied (AgentId, ProviderId, ExecutionProfile, AccountRef)
    await AssertContractErrorAsync(ErrorCode.Denied, () => mgr.LaunchAsync(MakeLaunchRequest(opA, fx, now, accountRefOverride: "acct.spoofed")), "AccountRef mismatch on launch denied");
    var badProfileBinding = req.Binding with { ExecutionProfile = "native.claude" };
    await AssertContractErrorAsync(ErrorCode.Denied, () => mgr.LaunchAsync(req with { Binding = badProfileBinding, Approval = InteractiveSessionApproval.Create(opA, badProfileBinding, now, TimeSpan.FromMinutes(5)) }), "Profile mismatch on launch denied");

    var session = await mgr.LaunchAsync(req);
    await AssertContractErrorAsync(ErrorCode.Conflict, () => mgr.LaunchAsync(req), "Single-use approval replay rejected");

    // Operator B denied across inspect, probe, stop, reconnect
    Assert(mgr.GetInventory(opB).Sessions.IsEmpty, "OpB inventory isolated");
    AssertContractError(ErrorCode.Denied, () => mgr.Inspect(opB, session.SessionId), "OpB inspect denied");
    await AssertContractErrorAsync(ErrorCode.Denied, () => mgr.ProbeStatusAsync(opB, session.SessionId), "OpB probe denied");
    await AssertContractErrorAsync(ErrorCode.Denied, () => mgr.StopAsync(new InteractiveSessionStopRequest(opB, session.SessionId, session.Revision, "hijack")), "OpB stop denied");
    await AssertContractErrorAsync(ErrorCode.Denied, () => mgr.ReconnectAsync(new InteractiveSessionReconnectRequest(
        opB, session.SessionId, session.Revision, req.Binding, fx.TurnId, Classification.Private, fx.PolicyVersion, fx.Pin, fx.Digest, 1, [PolicyCapabilities.SessionResume])),
        "OpB reconnect denied");
}

static async Task ReconnectCrossAgentPinSpoofingAndNullAccountPinDeniedAsync()
{
    // Regression test for Audit Findings C1 & H2!
    var now = FixedNow();
    var op = new Caller(Guid.NewGuid());
    var clock = new MutableTimeProvider(now);
    var prov = Guid.NewGuid();
    var projectId = Guid.NewGuid();
    var roomId = Guid.NewGuid();
    const string polVer = "v2.c25.c1";

    var grants = new InMemoryGrantAuthority();
    var engine = new CapabilityPolicyEngine(
        new PolicyEngineOptions(PolicyProfile.V2BoundedExtension, polVer, op.ActorId,
            [new PrincipalBinding(op, PrincipalRole.Operator, [projectId], CanApproveActions: true)], []),
        grants, clock);
    var adapter = new SyntheticInteractiveAdapter();
    var mgr = new InteractiveSessionManager(engine, [adapter], new LiveFeatureOptions(Enabled: true), clock);

    // H2: Null AgentPin.ProviderAccountRef MUST be refused on LaunchAsync
    var nullAcctFx = CreatePolicyFixture(op, prov, accountRef: null, now);
    var nullAcctMgr = new InteractiveSessionManager(nullAcctFx.Engine, [adapter], new LiveFeatureOptions(Enabled: true), nullAcctFx.Clock);
    await AssertContractErrorAsync(ErrorCode.Denied, () => nullAcctMgr.LaunchAsync(MakeLaunchRequest(op, nullAcctFx, now, accountRefOverride: "acct.unpinned")),
        "Null AgentPin.ProviderAccountRef must be denied");

    // C1: Launch Agent A, revoke Agent A's grant, then try ReconnectAsync supplying Agent A's binding + Agent B's active pin!
    var agentA = Guid.NewGuid();
    var agentB = Guid.NewGuid();
    var turnA = Guid.NewGuid();
    var turnB = Guid.NewGuid();
    var pinA = new AgentPolicyPin(agentA, prov, "acct.a", "m", "fixture.synthetic", PolicyCapabilities.Canonical([PolicyCapabilities.SessionResume]),
        1, true, Entitlement.Permitted, TermsAttestation.Permitted, BillingMode.Fixture, false, IsolationTier.PerPairEgressFiltered, true, []);
    var pinB = new AgentPolicyPin(agentB, prov, "acct.b", "m", "fixture.synthetic", PolicyCapabilities.Canonical([PolicyCapabilities.SessionResume]),
        1, true, Entitlement.Permitted, TermsAttestation.Permitted, BillingMode.Fixture, false, IsolationTier.PerPairEgressFiltered, true, []);

    grants.Issue(new GrantScope(roomId, turnA, agentA), [PolicyCapabilities.SessionResume], [], polVer, now.AddHours(2));
    grants.Issue(new GrantScope(roomId, turnB, agentB), [PolicyCapabilities.SessionResume], [], polVer, now.AddHours(2));

    var bindingA = new InteractiveSessionBinding(InteractiveProtocolKind.SyntheticFixture, prov, "acct.a", agentA, roomId, projectId, "fixture.synthetic", TestWorkspace("c1-a"));
    var sessionA = await mgr.LaunchAsync(new InteractiveSessionLaunchRequest(
        op, InteractiveSessionApproval.Create(op, bindingA, now, TimeSpan.FromMinutes(10)), bindingA, turnA,
        Classification.Private, polVer, pinA, pinA.ComputeIdentityDigest(), 1, [PolicyCapabilities.SessionResume], TimeSpan.FromHours(1)));

    // Revoke Agent A
    grants.RevokeScope(roomId, agentA);

    // Attempt to reconnect Session A using Agent B's active pin + grant -> MUST BE DENIED!
    await AssertContractErrorAsync(ErrorCode.Denied, () => mgr.ReconnectAsync(new InteractiveSessionReconnectRequest(
        op, sessionA.SessionId, sessionA.Revision, bindingA, turnB, Classification.Private, polVer, pinB, pinB.ComputeIdentityDigest(), 1, [PolicyCapabilities.SessionResume])),
        "C1: Cross-agent pin spoofing on ReconnectAsync must be denied");
    Assert(adapter.ReconnectCalls == 0, "Spoofed reconnect must never invoke adapter");
}

static async Task C28PolicyEnforcementBillingAndRealProviderGatesOnLaunchAndReconnectAsync()
{
    var now = FixedNow();
    var op = new Caller(Guid.NewGuid());
    var prov = Guid.NewGuid();
    var synthAdapter = new SyntheticInteractiveAdapter();

    // 1. ReadOnlyPilot denied
    var pilotFx = CreatePolicyFixture(op, prov, "acct.pilot", now, profile: PolicyProfile.ReadOnlyPilot);
    var pilotMgr = new InteractiveSessionManager(pilotFx.Engine, [synthAdapter], new LiveFeatureOptions(Enabled: true), pilotFx.Clock);
    await AssertContractErrorAsync(ErrorCode.Denied, () => pilotMgr.LaunchAsync(MakeLaunchRequest(op, pilotFx, now, classification: Classification.NonSensitive)), "ReadOnlyPilot denied");

    // 2. Missing grant denied
    var noGrantFx = CreatePolicyFixture(op, prov, "acct.nogrant", now, grantSessionResume: false);
    var noGrantMgr = new InteractiveSessionManager(noGrantFx.Engine, [synthAdapter], new LiveFeatureOptions(Enabled: true), noGrantFx.Clock);
    await AssertContractErrorAsync(ErrorCode.Denied, () => noGrantMgr.LaunchAsync(MakeLaunchRequest(op, noGrantFx, now)), "Missing grant denied");

    // 3. Restricted classification denied
    var validFx = CreatePolicyFixture(op, prov, "acct.valid", now);
    var validMgr = new InteractiveSessionManager(validFx.Engine, [synthAdapter], new LiveFeatureOptions(Enabled: true), validFx.Clock);
    await AssertContractErrorAsync(ErrorCode.Denied, () => validMgr.LaunchAsync(MakeLaunchRequest(op, validFx, now, classification: Classification.Restricted)), "Restricted denied");

    // 4. H4: ExplicitPaidApi without PaidApiExplicitOptIn denied on Launch!
    var unpaidFx = CreatePolicyFixture(op, prov, "acct.unpaid", now, billing: BillingMode.ExplicitPaidApi, paidOptIn: false);
    var unpaidMgr = new InteractiveSessionManager(unpaidFx.Engine, [synthAdapter], new LiveFeatureOptions(Enabled: true), unpaidFx.Clock);
    await AssertContractErrorAsync(ErrorCode.Denied, () => unpaidMgr.LaunchAsync(MakeLaunchRequest(op, unpaidFx, now)), "ExplicitPaidApi without opt-in denied");

    // 5. Real official provider gates (Launch AND Reconnect)
    var realFixtureAdapter = new SyntheticInteractiveAdapter(InteractiveProtocolKind.ClaudeRemoteControl, isRealProvider: true, supportsOfficialInteractiveSession: true);
    var subFx = CreatePolicyFixture(op, prov, "acct.realsub", now, billing: BillingMode.Subscription);

    // 5a. Denied when AllowRealOfficialInterfaces == false
    var mgrNoReal = new InteractiveSessionManager(subFx.Engine, [realFixtureAdapter], new LiveFeatureOptions(Enabled: true, AllowRealOfficialInterfaces: false), subFx.Clock);
    await AssertContractErrorAsync(ErrorCode.Denied, () => mgrNoReal.LaunchAsync(MakeLaunchRequest(op, subFx, now, protocol: InteractiveProtocolKind.ClaudeRemoteControl)), "Real provider denied without opt-in");

    // 5b. Denied when real provider uses BillingMode.Fixture
    var fixRealFx = CreatePolicyFixture(op, prov, "acct.realfix", now, billing: BillingMode.Fixture);
    var mgrOptIn = new InteractiveSessionManager(fixRealFx.Engine, [realFixtureAdapter], new LiveFeatureOptions(Enabled: true, AllowRealOfficialInterfaces: true), fixRealFx.Clock);
    await AssertContractErrorAsync(ErrorCode.Denied, () => mgrOptIn.LaunchAsync(MakeLaunchRequest(op, fixRealFx, now, protocol: InteractiveProtocolKind.ClaudeRemoteControl)), "Real provider with Fixture billing denied");

    // 5c. Denied with ReadOnlyPilotSeat isolation
    var weakIsoFx = CreatePolicyFixture(op, prov, "acct.weakiso", now, billing: BillingMode.Subscription, isolation: IsolationTier.ReadOnlyPilotSeat);
    var mgrWeak = new InteractiveSessionManager(weakIsoFx.Engine, [realFixtureAdapter], new LiveFeatureOptions(Enabled: true, AllowRealOfficialInterfaces: true), weakIsoFx.Clock);
    await AssertContractErrorAsync(ErrorCode.Denied, () => mgrWeak.LaunchAsync(MakeLaunchRequest(op, weakIsoFx, now, protocol: InteractiveProtocolKind.ClaudeRemoteControl, classification: Classification.NonSensitive)), "Real provider with ReadOnlyPilotSeat denied");

    // 5d. Denied with UnenrolledOfficialAdapter (supportsOfficialInteractiveSession: false)
    var unenrolled = new UnenrolledOfficialAdapter(InteractiveProtocolKind.CodexAppServer, supportsOfficialInteractiveSession: false);
    var mgrUnenrolled = new InteractiveSessionManager(subFx.Engine, [unenrolled], new LiveFeatureOptions(Enabled: true, AllowRealOfficialInterfaces: true), subFx.Clock);
    await AssertContractErrorAsync(ErrorCode.Denied, () => mgrUnenrolled.LaunchAsync(MakeLaunchRequest(op, subFx, now, protocol: InteractiveProtocolKind.CodexAppServer)), "Unsupported official adapter denied");

    // 5e. Permitted real fixture launches, then reconnect with downgraded PaidApiExplicitOptIn=false fails!
    var mgrReal = new InteractiveSessionManager(subFx.Engine, [realFixtureAdapter], new LiveFeatureOptions(Enabled: true, AllowRealOfficialInterfaces: true), subFx.Clock);
    var realReq = MakeLaunchRequest(op, subFx, now, protocol: InteractiveProtocolKind.ClaudeRemoteControl);
    var realSess = await mgrReal.LaunchAsync(realReq);
    var unpaidReconnectPin = subFx.Pin with { Billing = BillingMode.ExplicitPaidApi, PaidApiExplicitOptIn = false };
    await AssertContractErrorAsync(ErrorCode.Denied, () => mgrReal.ReconnectAsync(new InteractiveSessionReconnectRequest(
        op, realSess.SessionId, realSess.Revision, realReq.Binding, subFx.TurnId, Classification.Private, subFx.PolicyVersion,
        unpaidReconnectPin, unpaidReconnectPin.ComputeIdentityDigest(), 1, [PolicyCapabilities.SessionResume])),
        "Reconnect with ExplicitPaidApi opt-in false denied");
}

static async Task WorkspaceIsolationBlocksNestedSymlinkUncRootAndCaseAliasedAccountsAsync()
{
    var now = FixedNow();
    var op = new Caller(Guid.NewGuid());
    var clock = new MutableTimeProvider(now);
    var prov = Guid.NewGuid();
    var projectId = Guid.NewGuid();
    var roomId = Guid.NewGuid();
    const string polVer = "v2.c25.iso";
    var grants = new InMemoryGrantAuthority();
    var engine = new CapabilityPolicyEngine(
        new PolicyEngineOptions(PolicyProfile.V2BoundedExtension, polVer, op.ActorId,
            [new PrincipalBinding(op, PrincipalRole.Operator, [projectId], CanApproveActions: true)], []),
        grants, clock);
    var adapter = new SyntheticInteractiveAdapter();
    var mgr = new InteractiveSessionManager(engine, [adapter], new LiveFeatureOptions(Enabled: true, MaxConcurrentSessions: 2), clock);

    string tempRoot = Path.Combine(Path.GetTempPath(), $"poe-c25-iso-{Guid.NewGuid():N}");
    string ws1 = Path.Combine(tempRoot, "ws1");
    string ws1Sub = Path.Combine(ws1, "sub");
    string ws2 = Path.Combine(tempRoot, "ws2");
    string ws1Link = Path.Combine(tempRoot, "ws1-symlink");
    Directory.CreateDirectory(ws1Sub);
    Directory.CreateDirectory(ws2);
    if (!OperatingSystem.IsWindows())
        Directory.CreateSymbolicLink(ws1Link, ws1);

    try
    {
        InteractiveSessionLaunchRequest Build(Guid agentId, string acct, string wsPath)
        {
            var turn = Guid.NewGuid();
            var pin = new AgentPolicyPin(agentId, prov, acct, "model", "fixture.synthetic",
                PolicyCapabilities.Canonical([PolicyCapabilities.SessionResume]), 1, true, Entitlement.Permitted,
                TermsAttestation.Permitted, BillingMode.Fixture, false, IsolationTier.PerPairEgressFiltered, true, []);
            grants.Issue(new GrantScope(roomId, turn, agentId), [PolicyCapabilities.SessionResume], [], polVer, now.AddHours(2));
            var b = new InteractiveSessionBinding(InteractiveProtocolKind.SyntheticFixture, prov, acct, agentId, roomId, projectId, "fixture.synthetic", wsPath);
            return new InteractiveSessionLaunchRequest(op, InteractiveSessionApproval.Create(op, b, now, TimeSpan.FromMinutes(10)), b, turn,
                Classification.Private, polVer, pin, pin.ComputeIdentityDigest(), 1, [PolicyCapabilities.SessionResume], TimeSpan.FromHours(1));
        }

        // UNC, device, and filesystem root paths rejected!
        AssertContractError(ErrorCode.Denied, () => new InteractiveSessionBinding(InteractiveProtocolKind.SyntheticFixture, prov, "acct.u", Guid.NewGuid(), roomId, projectId, "fixture.synthetic", @"\\attacker\share\ws").Validate(), "UNC path rejected");
        AssertContractError(ErrorCode.Denied, () => new InteractiveSessionBinding(InteractiveProtocolKind.SyntheticFixture, prov, "acct.d", Guid.NewGuid(), roomId, projectId, "fixture.synthetic", "//attacker/share/ws").Validate(), "Slash UNC path rejected");
        AssertContractError(ErrorCode.InvalidInput, () => new InteractiveSessionBinding(InteractiveProtocolKind.SyntheticFixture, prov, "acct.r", Guid.NewGuid(), roomId, projectId, "fixture.synthetic", Path.GetPathRoot(tempRoot)!).Validate(), "Root directory rejected");

        var s1 = await mgr.LaunchAsync(Build(Guid.NewGuid(), "Acct.One", ws1));

        // Case-aliased ProviderAccountRef ("acct.one" vs "Acct.One") blocked!
        await AssertContractErrorAsync(ErrorCode.Conflict, () => mgr.LaunchAsync(Build(Guid.NewGuid(), "acct.one", ws2)), "Case-aliased account blocked");

        // Nested child workspace (ws1/sub) and parent workspace (tempRoot) blocked!
        await AssertContractErrorAsync(ErrorCode.Conflict, () => mgr.LaunchAsync(Build(Guid.NewGuid(), "acct.two", ws1Sub)), "Nested child workspace blocked");
        await AssertContractErrorAsync(ErrorCode.Conflict, () => mgr.LaunchAsync(Build(Guid.NewGuid(), "acct.three", tempRoot)), "Enclosing parent workspace blocked");

        // Symlinked workspace aliasing (single, chained relative, absolute-through-symlink, dangling, loop) blocked on Linux!
        if (!OperatingSystem.IsWindows())
        {
            await AssertContractErrorAsync(ErrorCode.Conflict, () => mgr.LaunchAsync(Build(Guid.NewGuid(), "acct.four", ws1Link)), "Symlinked workspace alias blocked");

            // B1 repro 1: root/real/ws, root/l1 -> root/real, root/real/l2 -> ws (relative)
            string realDir = Path.Combine(tempRoot, "real");
            string realWs = Path.Combine(realDir, "ws");
            Directory.CreateDirectory(realWs);
            string l1 = Path.Combine(tempRoot, "l1");
            Directory.CreateSymbolicLink(l1, realDir);
            string l2 = Path.Combine(realDir, "l2");
            Directory.CreateSymbolicLink(l2, "ws");
            // B1 repro 2: root/alias -> root/l1/ws (absolute target through a symlinked directory)
            string aliasThroughL1 = Path.Combine(tempRoot, "alias");
            Directory.CreateSymbolicLink(aliasThroughL1, Path.Combine(l1, "ws"));

            var mgrChain = new InteractiveSessionManager(engine, [adapter], new LiveFeatureOptions(Enabled: true, MaxConcurrentSessions: 4), clock);
            var sReal = await mgrChain.LaunchAsync(Build(Guid.NewGuid(), "acct.chain.a", realWs));
            await AssertContractErrorAsync(ErrorCode.Conflict,
                () => mgrChain.LaunchAsync(Build(Guid.NewGuid(), "acct.chain.b", Path.Combine(l1, "l2"))),
                "B1: Chained relative symlink root/l1/l2 must collide with root/real/ws");
            await AssertContractErrorAsync(ErrorCode.Conflict,
                () => mgrChain.LaunchAsync(Build(Guid.NewGuid(), "acct.chain.c", aliasThroughL1)),
                "B1: Absolute symlink through symlinked dir root/alias -> root/l1/ws must collide with root/real/ws");
            var other = Directory.CreateDirectory(Path.Combine(tempRoot, "other")).FullName;
            var sub = Directory.CreateDirectory(Path.Combine(realDir, "sub")).FullName;
            var link = Path.Combine(other, "link");
            Directory.CreateSymbolicLink(link, sub);
            await AssertContractErrorAsync(ErrorCode.InvalidInput,
                () => mgrChain.LaunchAsync(Build(Guid.NewGuid(), "acct.parent", Path.Combine(link, "..", "ws"))),
                "symlink parent traversal cannot alias a workspace");
            await AssertContractErrorAsync(ErrorCode.InvalidInput,
                () => mgrChain.LaunchAsync(Build(Guid.NewGuid(), "acct.dot", Path.Combine(realDir, ".", "ws"))),
                "raw dot segments are refused");
            await AssertContractErrorAsync(ErrorCode.Conflict,
                () => mgrChain.LaunchAsync(Build(Guid.NewGuid(), "acct.relative", Path.Combine(l1, "l2", "child"))),
                "a relative link in a middle component resolves from its containing directory");
            Directory.CreateDirectory(Path.Combine(other, "ws"));
            foreach (var target in new[] { Path.Combine(link, "..", "ws"), Path.Combine("other", "link", "..", "ws") })
            {
                string alias = Path.Combine(tempRoot, Path.IsPathRooted(target) ? "abs-parent" : "rel-parent");
                Directory.CreateSymbolicLink(alias, target);
                Assert(new DirectoryInfo(alias).LinkTarget == target, "fixture preserves parent traversal in link target");
                await AssertContractErrorAsync(ErrorCode.InvalidInput,
                    () => mgrChain.LaunchAsync(Build(Guid.NewGuid(), "acct.target", alias)),
                    "parent traversal inside link target must refuse before adapter dispatch");
            }
            await mgrChain.StopAsync(new InteractiveSessionStopRequest(op, sReal.SessionId, sReal.Revision, "done"));

            string? launchPath = null, reconnectPath = null;
            var capture = new SyntheticInteractiveAdapter
            {
                OnLaunch = (ctx, _) =>
                {
                    launchPath = ctx.Binding.WorkspacePath;
                    return Task.FromResult(new AdapterLaunchResult(true, "capture", InteractiveEndpointKind.LoopbackAuthenticated, "ok"));
                },
                OnReconnect = (_, handle, binding, _) =>
                {
                    reconnectPath = binding.WorkspacePath;
                    return Task.FromResult(new AdapterReconnectResult(true, handle, InteractiveEndpointKind.LoopbackAuthenticated, "ok"));
                }
            };
            var isolated = new InteractiveSessionManager(engine, [capture], new LiveFeatureOptions(Enabled: true), clock);
            var request = Build(Guid.NewGuid(), "acct.capture", aliasThroughL1);
            var active = await isolated.LaunchAsync(request);
            await isolated.ReconnectAsync(new(op, active.SessionId, active.Revision, request.Binding, request.TurnId,
                Classification.Private, polVer, request.AgentPin, request.AgentPin.ComputeIdentityDigest(), 1, [PolicyCapabilities.SessionResume]));
            Assert(launchPath == realWs && reconnectPath == realWs, "launch and reconnect receive the canonical workspace");

            // B5 dangling symlink refusal
            string danglingWs = Path.Combine(tempRoot, "dangling-ws");
            Directory.CreateSymbolicLink(danglingWs, Path.Combine(tempRoot, "does-not-exist"));
            AssertContractError(ErrorCode.Denied,
                () => new InteractiveSessionBinding(InteractiveProtocolKind.SyntheticFixture, prov, "acct.dang", Guid.NewGuid(), roomId, projectId, "fixture.synthetic", danglingWs).Validate(),
                "B5: Dangling symlink workspace path must be refused");

            // Symlink cycle refused cleanly (hop limit)
            string loopA = Path.Combine(tempRoot, "loop-a");
            string loopB = Path.Combine(tempRoot, "loop-b");
            Directory.CreateSymbolicLink(loopA, loopB);
            Directory.CreateSymbolicLink(loopB, loopA);
            AssertContractError(ErrorCode.Denied,
                () => new InteractiveSessionBinding(InteractiveProtocolKind.SyntheticFixture, prov, "acct.loop", Guid.NewGuid(), roomId, projectId, "fixture.synthetic", loopA).Validate(),
                "Symlink cycle must be refused");
        }

        // Distinct account & disjoint workspace succeeds, 3rd hits MaxConcurrentSessions=2
        var s2 = await mgr.LaunchAsync(Build(Guid.NewGuid(), "acct.two", ws2));
        await AssertContractErrorAsync(ErrorCode.HostBusy, () => mgr.LaunchAsync(Build(Guid.NewGuid(), "acct.three", Path.Combine(tempRoot, "ws3"))), "MaxConcurrentSessions cap enforced");

        await mgr.StopAsync(new InteractiveSessionStopRequest(op, s1.SessionId, s1.Revision, "done"));
        await mgr.StopAsync(new InteractiveSessionStopRequest(op, s2.SessionId, s2.Revision, "done"));
    }
    finally
    {
        try { Directory.Delete(tempRoot, recursive: true); } catch { }
    }
}

static async Task CancellationFaultNullResultCleanupAndStopRetryRecoveryAsync()
{
    var now = FixedNow();
    var op = new Caller(Guid.NewGuid());
    var fx = CreatePolicyFixture(op, Guid.NewGuid(), "acct.cancel", now);

    // 1. Pre-cancelled StopAsync MUST NOT brick a healthy Running session (Audit Finding H8)!
    var healthyAdapter = new SyntheticInteractiveAdapter();
    var mgrHealthy = new InteractiveSessionManager(fx.Engine, [healthyAdapter], new LiveFeatureOptions(Enabled: true), fx.Clock);
    var running = await mgrHealthy.LaunchAsync(MakeLaunchRequest(op, fx, now, workspaceName: "ws-precancel-stop"));
    using var preCancelled = new CancellationTokenSource();
    preCancelled.Cancel();
    bool threwPreCancel = false;
    try { await mgrHealthy.StopAsync(new InteractiveSessionStopRequest(op, running.SessionId, running.Revision, "stop"), preCancelled.Token); }
    catch (OperationCanceledException) { threwPreCancel = true; }
    Assert(threwPreCancel, "Pre-cancelled StopAsync must throw OCE");
    Assert(mgrHealthy.Inspect(op, running.SessionId)!.State == InteractiveSessionState.Running, "Pre-cancelled StopAsync must leave Running session intact");

    // 2. Transient stop failure -> Unknown (holding reservation), then operator RETRIES StopAsync and cleanly recovers to Stopped!
    bool failStop = true;
    var retryAdapter = new SyntheticInteractiveAdapter();
    retryAdapter.OnStop = async (sid, h, reason, ct) =>
    {
        if (failStop) return new AdapterStopResult(false, "transient.still_exiting");
        retryAdapter.OnStop = null;
        return await retryAdapter.StopAsync(sid, h, reason, ct);
    };
    var fxRetry = CreatePolicyFixture(op, Guid.NewGuid(), "acct.retry", now);
    var mgrRetry = new InteractiveSessionManager(fxRetry.Engine, [retryAdapter], new LiveFeatureOptions(Enabled: true), fxRetry.Clock);
    var reqRetry = MakeLaunchRequest(op, fxRetry, now, workspaceName: "ws-retry");
    var sRetry = await mgrRetry.LaunchAsync(reqRetry);
    var unknownAfterFail = await mgrRetry.StopAsync(new InteractiveSessionStopRequest(op, sRetry.SessionId, sRetry.Revision, "stop1"));
    Assert(unknownAfterFail.State == InteractiveSessionState.Unknown, "Unverified stop must enter Unknown");
    await AssertContractErrorAsync(ErrorCode.Conflict, () => mgrRetry.LaunchAsync(MakeLaunchRequest(op, fxRetry, now, workspaceName: "ws-retry")), "Unknown retains reservation");

    // Retry StopAsync after transient condition clears -> succeeds, transitions to Stopped, releases slot!
    failStop = false;
    var recovered = await mgrRetry.StopAsync(new InteractiveSessionStopRequest(op, unknownAfterFail.SessionId, unknownAfterFail.Revision, "stop2"));
    Assert(recovered.State == InteractiveSessionState.Stopped && retryAdapter.AliveHandleCount == 0, "Stop retry from Unknown must recover cleanly to Stopped");
    var relaunched = await mgrRetry.LaunchAsync(MakeLaunchRequest(op, fxRetry, now, workspaceName: "ws-retry"));
    Assert(relaunched.State == InteractiveSessionState.Running, "Released slot after stop recovery can launch cleanly");

    // 3. Null adapter launch result handled safely (never wedges in Launching!)
    var fxNull = CreatePolicyFixture(op, Guid.NewGuid(), "acct.null", now);
    var nullAdapter = new SyntheticInteractiveAdapter { OnLaunch = (_, _) => Task.FromResult<AdapterLaunchResult>(null!) };
    var mgrNull = new InteractiveSessionManager(fxNull.Engine, [nullAdapter], new LiveFeatureOptions(Enabled: true), fxNull.Clock);
    await AssertContractErrorAsync(ErrorCode.Unavailable, () => mgrNull.LaunchAsync(MakeLaunchRequest(op, fxNull, now, workspaceName: "ws-null")), "Null launch result fails safely");
    Assert(mgrNull.GetInventory(op).Sessions[0].State == InteractiveSessionState.Unknown, "Null launch result must transition to Unknown, never stay Launching");
}

static async Task ReconnectFailurePathsExpiryToctouAndProbeAutoReapAsync()
{
    var now = FixedNow();
    var op = new Caller(Guid.NewGuid());
    var fx = CreatePolicyFixture(op, Guid.NewGuid(), "acct.reconnfail", now);

    // 1. C2: ReconnectAsync generic Exception MUST attempt StopAsync on live oldHandle AND transition to Unknown!
    var faultAdapter = new SyntheticInteractiveAdapter
    {
        OnReconnect = (_, _, _, _) => throw new IOException("socket reset")
    };
    var mgrFault = new InteractiveSessionManager(fx.Engine, [faultAdapter], new LiveFeatureOptions(Enabled: true), fx.Clock);
    var req = MakeLaunchRequest(op, fx, now, workspaceName: "ws-reconn-fault");
    var s = await mgrFault.LaunchAsync(req);
    await AssertContractErrorAsync(ErrorCode.Unavailable, () => mgrFault.ReconnectAsync(new InteractiveSessionReconnectRequest(
        op, s.SessionId, s.Revision, req.Binding, fx.TurnId, Classification.Private, fx.PolicyVersion, fx.Pin, fx.Digest, 1, [PolicyCapabilities.SessionResume])),
        "Reconnect exception fails with Unavailable");
    Assert(faultAdapter.StopCalls == 1, "C2: Reconnect exception must invoke StopAsync on live oldHandle");
    Assert(mgrFault.Inspect(op, s.SessionId)!.State == InteractiveSessionState.Unknown, "H1/C2: Interrupted/faulted reconnect must stay Unknown");

    // 2. H6: Expired session denied on ReconnectAsync AND automatically reaped on ProbeStatusAsync!
    var fxExp = CreatePolicyFixture(op, Guid.NewGuid(), "acct.exp", now);
    var expAdapter = new SyntheticInteractiveAdapter();
    var mgrExp = new InteractiveSessionManager(fxExp.Engine, [expAdapter], new LiveFeatureOptions(Enabled: true), fxExp.Clock);
    var reqExp = MakeLaunchRequest(op, fxExp, now, workspaceName: "ws-exp", ttl: TimeSpan.FromMinutes(30));
    var sExp = await mgrExp.LaunchAsync(reqExp);

    fxExp.Clock.Advance(TimeSpan.FromMinutes(31));
    await AssertContractErrorAsync(ErrorCode.Denied, () => mgrExp.ReconnectAsync(new InteractiveSessionReconnectRequest(
        op, sExp.SessionId, sExp.Revision, reqExp.Binding, fxExp.TurnId, Classification.Private, fxExp.PolicyVersion, fxExp.Pin, fxExp.Digest, 1, [PolicyCapabilities.SessionResume])),
        "Expired session must be denied reconnect");

    var reaped = await mgrExp.ProbeStatusAsync(op, sExp.SessionId);
    Assert(reaped.State == InteractiveSessionState.Stopped && expAdapter.StopCalls == 1 && expAdapter.AliveHandleCount == 0,
        "H6: ProbeStatusAsync on expired session must stop and reap it");
}

static async Task ConcurrentReconnectAndStopRaceSerializedAtomicallyAsync()
{
    var now = FixedNow();
    var op = new Caller(Guid.NewGuid());
    var fx = CreatePolicyFixture(op, Guid.NewGuid(), "acct.race", now);
    var gateEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var releaseReconnect = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    var adapter = new SyntheticInteractiveAdapter();
    adapter.OnReconnect = async (sid, h, b, ct) =>
    {
        gateEntered.TrySetResult();
        await releaseReconnect.Task;
        adapter.OnReconnect = null;
        return await adapter.ReconnectAsync(sid, h, b, ct);
    };

    var mgr = new InteractiveSessionManager(fx.Engine, [adapter], new LiveFeatureOptions(Enabled: true), fx.Clock);
    var req = MakeLaunchRequest(op, fx, now, workspaceName: "ws-race");
    var s = await mgr.LaunchAsync(req);

    var reconnectTask = mgr.ReconnectAsync(new InteractiveSessionReconnectRequest(
        op, s.SessionId, s.Revision, req.Binding, fx.TurnId, Classification.Private, fx.PolicyVersion, fx.Pin, fx.Digest, 1, [PolicyCapabilities.SessionResume]));
    await gateEntered.Task;

    // Concurrent StopAsync while Reconnecting must fail with StaleRevision (atomic state transition!)
    await AssertContractErrorAsync(ErrorCode.StaleRevision, () => mgr.StopAsync(new InteractiveSessionStopRequest(op, s.SessionId, s.Revision, "concurrent")),
        "Concurrent stop with old revision while Reconnecting rejected");

    releaseReconnect.TrySetResult();
    var done = await reconnectTask;
    Assert(done.State == InteractiveSessionState.Running && done.ReconnectCount == 1, "Reconnect completes cleanly");
}

static async Task ForbiddenEndpointsRejectedAndDualHandlesCleanedUpAsync()
{
    var now = FixedNow();
    var op = new Caller(Guid.NewGuid());
    var fx = CreatePolicyFixture(op, Guid.NewGuid(), "acct.badep", now);

    foreach (var badKind in new[] { InteractiveEndpointKind.PublicListener, InteractiveEndpointKind.UnauthenticatedListener })
    {
        var adapter = new SyntheticInteractiveAdapter { EndpointKindToReturn = badKind };
        var mgr = new InteractiveSessionManager(fx.Engine, [adapter], new LiveFeatureOptions(Enabled: true), fx.Clock);
        await AssertContractErrorAsync(ErrorCode.Denied, () => mgr.LaunchAsync(MakeLaunchRequest(op, fx, now, workspaceName: $"ws-{badKind}")),
            $"Forbidden endpoint {badKind} must be denied");
        Assert(adapter.StopCalls == 1 && adapter.AliveHandleCount == 0, $"Forbidden endpoint {badKind} cleaned up");
    }

    // Reconnect returning forbidden PublicListener with a rotated new handle cleans up BOTH new and old handles!
    var stoppedHandles = new List<string>();
    var dualAdapter = new SyntheticInteractiveAdapter
    {
        OnReconnect = (_, _, _, _) => Task.FromResult(new AdapterReconnectResult(true, "new-bad-handle", InteractiveEndpointKind.PublicListener, "bad")),
        OnStop = (_, h, _, _) => { stoppedHandles.Add(h); return Task.FromResult(new AdapterStopResult(true, "stopped")); }
    };
    var mgrDual = new InteractiveSessionManager(fx.Engine, [dualAdapter], new LiveFeatureOptions(Enabled: true), fx.Clock);
    var reqDual = MakeLaunchRequest(op, fx, now, workspaceName: "ws-dual-bad");
    var sessDual = await mgrDual.LaunchAsync(reqDual);
    await AssertContractErrorAsync(ErrorCode.Denied, () => mgrDual.ReconnectAsync(new InteractiveSessionReconnectRequest(
        op, sessDual.SessionId, sessDual.Revision, reqDual.Binding, fx.TurnId, Classification.Private, fx.PolicyVersion, fx.Pin, fx.Digest, 1, [PolicyCapabilities.SessionResume])),
        "Reconnect with PublicListener denied");
    Assert(stoppedHandles.Count == 2 && stoppedHandles.Contains("new-bad-handle"), "Both new and old handles must be stopped on forbidden reconnect endpoint");
}

static async Task NativeHandleAndCredentialRedactionBeforeTruncationAcrossAllPathsAsync()
{
    var now = FixedNow();
    var op = new Caller(Guid.NewGuid());
    var fx = CreatePolicyFixture(op, Guid.NewGuid(), "acct.redact", now);
    const string secretHandle = "syn-secret-handle-xyz987";

    // H5: Adapter echoes NativeHandle in Diagnostic -> MUST be redacted!
    // M2: Secret starting past char 190 (truncation-bypass test!) -> MUST be redacted before truncation!
    string longSecretDiag = new string('a', 195) + " sk-ant-api03-1234567890abcdef123456";
    var adapter = new SyntheticInteractiveAdapter
    {
        OnLaunch = (_, _) => Task.FromResult(new AdapterLaunchResult(true, secretHandle, InteractiveEndpointKind.LoopbackAuthenticated, $"attached {secretHandle}")),
        OnProbe = (_, _, _) => Task.FromResult(new AdapterProbeResult(true, false, longSecretDiag)),
        OnReconnect = (_, _, _, _) => Task.FromResult(new AdapterReconnectResult(true, "syn-new-handle-456", InteractiveEndpointKind.LoopbackAuthenticated, "using syn-new-handle-456")),
        OnStop = (_, _, _, _) => Task.FromResult(new AdapterStopResult(true, "Cookie: session=supersecret"))
    };

    var mgr = new InteractiveSessionManager(fx.Engine, [adapter], new LiveFeatureOptions(Enabled: true), fx.Clock);
    var req = MakeLaunchRequest(op, fx, now, workspaceName: "ws-redact");

    var launched = await mgr.LaunchAsync(req);
    Assert(!launched.ToString().Contains(secretHandle, StringComparison.Ordinal) && launched.StatusNote == "redacted",
        "H5: NativeHandle echoed in Launch diagnostic must be redacted");

    var probed = await mgr.ProbeStatusAsync(op, launched.SessionId);
    Assert(!probed.StatusNote.Contains("sk-ant", StringComparison.Ordinal) && probed.StatusNote == "redacted",
        "M2: Secret past char 190 must be redacted before 200-char truncation");

    var reconnected = await mgr.ReconnectAsync(new InteractiveSessionReconnectRequest(
        op, probed.SessionId, probed.Revision, req.Binding, fx.TurnId, Classification.Private, fx.PolicyVersion, fx.Pin, fx.Digest, 1, [PolicyCapabilities.SessionResume]));
    Assert(!reconnected.ToString().Contains("syn-new-handle-456", StringComparison.Ordinal) && reconnected.StatusNote == "redacted",
        "H5: Rotated NativeHandle in Reconnect diagnostic must be redacted");

    var stopped = await mgr.StopAsync(new InteractiveSessionStopRequest(op, reconnected.SessionId, reconnected.Revision, "done"));
    Assert(stopped.StatusNote == "redacted", "Cookie secret in Stop diagnostic must be redacted");

    // Failed launch echoing a 304-char invalid handle MUST also be redacted (Should-fix #1)
    string hugeHandle = "hnd-" + new string('z', 300);
    var failLeakAdapter = new SyntheticInteractiveAdapter
    {
        OnLaunch = (_, _) => Task.FromResult(new AdapterLaunchResult(false, hugeHandle, InteractiveEndpointKind.LoopbackAuthenticated, $"failed on {hugeHandle}"))
    };
    var fxFail = CreatePolicyFixture(op, Guid.NewGuid(), "acct.failleak", now);
    var mgrFail = new InteractiveSessionManager(fxFail.Engine, [failLeakAdapter], new LiveFeatureOptions(Enabled: true), fxFail.Clock);
    await AssertContractErrorAsync(ErrorCode.Unavailable, () => mgrFail.LaunchAsync(MakeLaunchRequest(op, fxFail, now, workspaceName: "ws-fail-leak")),
        "Failed launch with huge handle throws Unavailable");
    var failedDesc = mgrFail.GetInventory(op).Sessions[0];
    Assert(failedDesc.StatusNote == "redacted" && !failedDesc.StatusNote.Contains("zzzz", StringComparison.Ordinal),
        $"Failed launch diagnostic echoing 304-char handle must be redacted, got '{failedDesc.StatusNote}'");
}

static async Task BoundedAdapterTimeoutsAndUnknownReconciliationRecoveryAsync()
{
    var now = FixedNow();
    var op = new Caller(Guid.NewGuid());
    var opOther = new Caller(Guid.NewGuid());

    // 1. B2: Failed reconnect (Succeeded=false, NewNativeHandle=null, e.g. synthetic.session_gone) with verified cleanup of oldHandle
    //    MUST end Faulted (NOT permanent Unknown) and release reservations so relaunch succeeds!
    {
        var fx = CreatePolicyFixture(op, Guid.NewGuid(), "acct.b2reconn", now);
        var adapter = new SyntheticInteractiveAdapter();
        adapter.OnReconnect = (_, _, _, _) => Task.FromResult(new AdapterReconnectResult(false, null, InteractiveEndpointKind.LoopbackAuthenticated, "synthetic.session_gone"));
        var mgr = new InteractiveSessionManager(fx.Engine, [adapter], new LiveFeatureOptions(Enabled: true), fx.Clock);
        var req = MakeLaunchRequest(op, fx, now, workspaceName: "ws-b2-reconn");
        var s = await mgr.LaunchAsync(req);

        await AssertContractErrorAsync(ErrorCode.Unavailable, () => mgr.ReconnectAsync(new InteractiveSessionReconnectRequest(
            op, s.SessionId, s.Revision, req.Binding, fx.TurnId, Classification.Private, fx.PolicyVersion, fx.Pin, fx.Digest, 1, [PolicyCapabilities.SessionResume])),
            "B2: Failed reconnect throws Unavailable");
        var after = mgr.Inspect(op, s.SessionId)!;
        Assert(after.State == InteractiveSessionState.Faulted && after.StatusNote == "reconnect.failed" && adapter.AliveHandleCount == 0,
            $"B2: Verified failed reconnect must settle Faulted/reconnect.failed, got {after.State}/{after.StatusNote}");

        // Same agent/account/workspace can immediately relaunch cleanly!
        var relaunched = await mgr.LaunchAsync(MakeLaunchRequest(op, fx, now, workspaceName: "ws-b2-reconn"));
        Assert(relaunched.State == InteractiveSessionState.Running, "B2: Relaunch after verified Faulted reconnect must succeed");
    }

    // 2. B2: Handle-less Unknown from cancelled launches -> StopAsync keeps Unknown; ReconcileUnknown recovers cleanly!
    {
        var clock = new MutableTimeProvider(now);
        var prov = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var roomId = Guid.NewGuid();
        const string polVer = "v2.c25.b2";
        var grants = new InMemoryGrantAuthority();
        var engine = new CapabilityPolicyEngine(
            new PolicyEngineOptions(PolicyProfile.V2BoundedExtension, polVer, op.ActorId,
                [new PrincipalBinding(op, PrincipalRole.Operator, [projectId], CanApproveActions: true)], []),
            grants, clock);
        var cancelAdapter = new SyntheticInteractiveAdapter
        {
            OnLaunch = async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return null!; }
        };
        var mgr = new InteractiveSessionManager(engine, [cancelAdapter], new LiveFeatureOptions(Enabled: true, MaxConcurrentSessions: 2), clock);

        InteractiveSessionLaunchRequest BuildCancelReq(int idx)
        {
            var agent = Guid.NewGuid();
            var turn = Guid.NewGuid();
            var pin = new AgentPolicyPin(agent, prov, $"acct.c{idx}", "m", "fixture.synthetic",
                PolicyCapabilities.Canonical([PolicyCapabilities.SessionResume]), 1, true, Entitlement.Permitted,
                TermsAttestation.Permitted, BillingMode.Fixture, false, IsolationTier.PerPairEgressFiltered, true, []);
            grants.Issue(new GrantScope(roomId, turn, agent), [PolicyCapabilities.SessionResume], [], polVer, now.AddHours(2));
            var b = new InteractiveSessionBinding(InteractiveProtocolKind.SyntheticFixture, prov, $"acct.c{idx}", agent, roomId, projectId, "fixture.synthetic", TestWorkspace($"ws-b2-c{idx}"));
            return new InteractiveSessionLaunchRequest(op, InteractiveSessionApproval.Create(op, b, now, TimeSpan.FromMinutes(10)), b, turn,
                Classification.Private, polVer, pin, pin.ComputeIdentityDigest(), 1, [PolicyCapabilities.SessionResume], TimeSpan.FromHours(1));
        }

        for (int i = 0; i < 2; i++)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(25));
            bool cancelled = false;
            try { await mgr.LaunchAsync(BuildCancelReq(i), cts.Token); }
            catch (OperationCanceledException) { cancelled = true; }
            Assert(cancelled, "Cancelled launch must throw OCE");
        }
        Assert(mgr.GetInventory(op).UnknownSessions == 2, "Two cancelled launches must sit in Unknown");
        await AssertContractErrorAsync(ErrorCode.HostBusy, () => mgr.LaunchAsync(BuildCancelReq(2)), "Two handle-less Unknowns fill MaxConcurrentSessions=2");

        var unk0 = mgr.GetInventory(op).Sessions[0];
        var unk1 = mgr.GetInventory(op).Sessions[1];

        // Non-owner and stale revision refused on ReconcileUnknown
        AssertContractError(ErrorCode.Denied, () => mgr.ReconcileUnknown(new InteractiveSessionReconcileRequest(opOther, unk0.SessionId, unk0.Revision, "hijack")), "Non-owner reconcile denied");
        AssertContractError(ErrorCode.StaleRevision, () => mgr.ReconcileUnknown(new InteractiveSessionReconcileRequest(op, unk0.SessionId, unk0.Revision + 9, "stale")), "Stale revision reconcile refused");

        // Owner reconciles both handle-less Unknown sessions -> transitions to Faulted and frees slots!
        // Cancellation of the caller can win before the adapter has finished unwinding.
        async Task<InteractiveSessionDescriptor> ReconcileAfterCancellation(InteractiveSessionDescriptor session)
        {
            using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (true)
            {
                try { return mgr.ReconcileUnknown(new(op, session.SessionId, session.Revision, "operator verified no orphan")); }
                catch (ContractException ex) when (ex.Code == ErrorCode.InvalidState) { await Task.Delay(10, watchdog.Token); }
            }
        }
        var rec0 = await ReconcileAfterCancellation(unk0);
        var rec1 = await ReconcileAfterCancellation(unk1);
        Assert(rec0.State == InteractiveSessionState.Faulted && rec1.State == InteractiveSessionState.Faulted && mgr.GetInventory(op).UnknownSessions == 0,
            "ReconcileUnknown must transition handle-less Unknown to Faulted and release slots");

        // Now a fresh launch succeeds instead of HostBusy!
        cancelAdapter.OnLaunch = null;
        var fresh = await mgr.LaunchAsync(BuildCancelReq(3));
        Assert(fresh.State == InteractiveSessionState.Running, "Launch after ReconcileUnknown must succeed");

        // ReconcileUnknown on a Running session is refused with InvalidState
        AssertContractError(ErrorCode.InvalidState, () => mgr.ReconcileUnknown(new InteractiveSessionReconcileRequest(op, fresh.SessionId, fresh.Revision, "nope")),
            "ReconcileUnknown must refuse Running session");
    }

    // 3. B3 exact repro: Launch returns PublicListener and adapter's StopAsync NEVER completes (ignores CancellationToken)!
    //    Bounded AdapterOperationTimeout must unblock LaunchAsync promptly, settle Unknown (NOT Launching), and allow later StopAsync recovery!
    {
        var fx = CreatePolicyFixture(op, Guid.NewGuid(), "acct.b3hang", now);
        bool hangStop = true;
        var hungCleanupAdapter = new SyntheticInteractiveAdapter { EndpointKindToReturn = InteractiveEndpointKind.PublicListener };
        hungCleanupAdapter.OnStop = (sid, h, reason, ct) =>
        {
            if (hangStop) return new TaskCompletionSource<AdapterStopResult>().Task; // ignores ct!
            hungCleanupAdapter.OnStop = null;
            return hungCleanupAdapter.StopAsync(sid, h, reason, ct);
        };
        var mgr = new InteractiveSessionManager(fx.Engine, [hungCleanupAdapter],
            new LiveFeatureOptions(Enabled: true, AdapterOperationTimeout: TimeSpan.FromMilliseconds(120)), fx.Clock);

        using var callerCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await AssertContractErrorAsync(ErrorCode.Denied,
            () => mgr.LaunchAsync(MakeLaunchRequest(op, fx, now, workspaceName: "ws-b3-hang"), callerCts.Token),
            "B3: PublicListener with hung StopAsync must fail cleanly with Denied");
        sw.Stop();
        Assert(sw.Elapsed < TimeSpan.FromSeconds(2), $"B3: Hung cleanup must unblock promptly within timeout, took {sw.Elapsed}");

        var settled = mgr.GetInventory(op).Sessions[0];
        Assert(settled.State == InteractiveSessionState.Unknown, $"B3: Session must settle Unknown (never stay Launching), got {settled.State}");

        // ReconcileUnknown refuses handle-bearing Unknown (operator must use StopAsync!)
        AssertContractError(ErrorCode.InvalidState, () => mgr.ReconcileUnknown(new InteractiveSessionReconcileRequest(op, settled.SessionId, settled.Revision, "has handle")),
            "ReconcileUnknown must refuse Unknown that still has an internal handle");

        // Once adapter recovers, StopAsync cleanly terminates the retained handle and transitions to Stopped!
        hangStop = false;
        var stopped = await mgr.StopAsync(new InteractiveSessionStopRequest(op, settled.SessionId, settled.Revision, "retry after hang"));
        Assert(stopped.State == InteractiveSessionState.Stopped && hungCleanupAdapter.AliveHandleCount == 0,
            "B3: Operator StopAsync retry after hung cleanup timeout must succeed");
    }

    // 4. B3: Hung LaunchAsync, ProbeAsync, ReconnectAsync, and StopAsync all bound by AdapterOperationTimeout -> settle Unknown
    {
        var fx = CreatePolicyFixture(op, Guid.NewGuid(), "acct.b3all", now);
        var hungLaunch = new SyntheticInteractiveAdapter { OnLaunch = (_, _) => new TaskCompletionSource<AdapterLaunchResult>().Task };
        var mgr1 = new InteractiveSessionManager(fx.Engine, [hungLaunch],
            new LiveFeatureOptions(Enabled: true, AdapterOperationTimeout: TimeSpan.FromMilliseconds(80)), fx.Clock);
        await AssertContractErrorAsync(ErrorCode.Unavailable, () => mgr1.LaunchAsync(MakeLaunchRequest(op, fx, now, workspaceName: "ws-b3-launch")), "Hung Launch times out");
        Assert(mgr1.GetInventory(op).Sessions[0].State == InteractiveSessionState.Unknown, "Hung Launch settles Unknown");

        var fx2 = CreatePolicyFixture(op, Guid.NewGuid(), "acct.b3probe", now);
        var hungProbe = new SyntheticInteractiveAdapter { OnProbe = (_, _, _) => new TaskCompletionSource<AdapterProbeResult>().Task };
        var mgr2 = new InteractiveSessionManager(fx2.Engine, [hungProbe],
            new LiveFeatureOptions(Enabled: true, AdapterOperationTimeout: TimeSpan.FromMilliseconds(80)), fx2.Clock);
        var s2 = await mgr2.LaunchAsync(MakeLaunchRequest(op, fx2, now, workspaceName: "ws-b3-probe"));
        var p2 = await mgr2.ProbeStatusAsync(op, s2.SessionId);
        Assert(p2.State == InteractiveSessionState.Unknown && p2.StatusNote == "probe.timeout_unknown", "Hung Probe settles Unknown");

        var fx3 = CreatePolicyFixture(op, Guid.NewGuid(), "acct.b3stop", now);
        var hungStop = new SyntheticInteractiveAdapter { OnStop = (_, _, _, _) => new TaskCompletionSource<AdapterStopResult>().Task };
        var mgr3 = new InteractiveSessionManager(fx3.Engine, [hungStop],
            new LiveFeatureOptions(Enabled: true, AdapterOperationTimeout: TimeSpan.FromMilliseconds(80)), fx3.Clock);
        var s3 = await mgr3.LaunchAsync(MakeLaunchRequest(op, fx3, now, workspaceName: "ws-b3-stop"));
        var st3 = await mgr3.StopAsync(new InteractiveSessionStopRequest(op, s3.SessionId, s3.Revision, "stop"));
        Assert(st3.State == InteractiveSessionState.Unknown && st3.StatusNote == "stop.timeout_cleanup_unverified", "Hung Stop settles Unknown");
    }
}

static async Task AdmissionAndLateLaunchAsync()
{
    var now = FixedNow();
    var op = new Caller(Guid.NewGuid());
    var fx = CreatePolicyFixture(op, Guid.NewGuid(), "acct.late", now);
    var req = MakeLaunchRequest(op, fx, now, workspaceName: "ws-late");
    var real = new SyntheticInteractiveAdapter(isRealProvider: true);
    var disabled = new InteractiveSessionManager(fx.Engine, [real], new LiveFeatureOptions(Enabled: true), fx.Clock);
    await AssertContractErrorAsync(ErrorCode.Denied, () => disabled.LaunchAsync(req), "real fixture protocol needs live opt-in");
    Assert(real.LaunchCalls == 0, "no real launch");

    var late = new TaskCompletionSource<AdapterLaunchResult>(TaskCreationOptions.RunContinuationsAsynchronously);
    var stopped = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    var adapter = new SyntheticInteractiveAdapter
    {
        OnLaunch = (_, _) => late.Task,
        OnStop = (_, handle, _, _) => { stopped.TrySetResult(handle); return Task.FromResult(new AdapterStopResult(true, "ok")); }
    };
    var options = new LiveFeatureOptions(Enabled: true, AdapterOperationTimeout: TimeSpan.FromMilliseconds(300));
    var mgr = new InteractiveSessionManager(fx.Engine, [adapter], options, fx.Clock);
    var launching = mgr.LaunchAsync(req);
    var current = mgr.GetInventory(op).Sessions.Single();
    Assert(current.State == InteractiveSessionState.Launching, "launch barrier");
    AssertContractError(ErrorCode.InvalidState, () => mgr.ReconcileUnknown(new(op, current.SessionId, current.Revision, "verified")),
        "a handle-less launch still owns the reservation");
    await AssertContractErrorAsync(ErrorCode.Unavailable, () => launching, "late launch deadline");
    current = mgr.GetInventory(op).Sessions.Single();
    AssertContractError(ErrorCode.InvalidState, () => mgr.ReconcileUnknown(new(op, current.SessionId, current.Revision, "verified")),
        "pending late launch cannot release the workspace");
    late.SetResult(new(true, "late-handle", InteractiveEndpointKind.LoopbackAuthenticated, "ok"));
    Assert(await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5)) == "late-handle", "late native handle stopped");
    Assert(SpinWait.SpinUntil(() => mgr.Inspect(op, current.SessionId)?.State == InteractiveSessionState.Faulted,
        TimeSpan.FromSeconds(5)), "verified late cleanup releases the reservation");

    var cancelledResult = new TaskCompletionSource<AdapterLaunchResult>(TaskCreationOptions.RunContinuationsAsynchronously);
    var cleanupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var finishCleanup = new TaskCompletionSource<AdapterStopResult>(TaskCreationOptions.RunContinuationsAsynchronously);
    var ignoring = new SyntheticInteractiveAdapter
    {
        OnLaunch = (_, _) => cancelledResult.Task,
        OnStop = (_, _, _, _) => { cleanupStarted.SetResult(); return finishCleanup.Task; }
    };
    var cancelled = new InteractiveSessionManager(fx.Engine, [ignoring], new LiveFeatureOptions(Enabled: true), fx.Clock);
    using var cancel = new CancellationTokenSource();
    var pending = cancelled.LaunchAsync(req, cancel.Token);
    cancel.Cancel();
    try { await pending; throw new Exception("caller cancellation expected"); }
    catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
    var held = cancelled.GetInventory(op).Sessions.Single();
    Assert(held.State == InteractiveSessionState.Unknown, "caller cancellation reserves the unknown launch");
    void AssertHeld() => AssertContractError(ErrorCode.InvalidState,
        () => cancelled.ReconcileUnknown(new(op, held.SessionId, held.Revision, "verified")),
        "cancelled launch must stay reserved until late cleanup completes");
    AssertHeld();
    cancelledResult.SetResult(new(true, "late-cancel", InteractiveEndpointKind.LoopbackAuthenticated, "ok"));
    await cleanupStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
    AssertHeld();
    finishCleanup.SetResult(new(true, "stopped"));
    Assert(SpinWait.SpinUntil(() => cancelled.Inspect(op, held.SessionId)?.State == InteractiveSessionState.Faulted,
        TimeSpan.FromSeconds(5)), "cancelled launch releases its reservation only after verified cleanup");

    foreach (var outcome in new[] { "no-handle", "invalid-handle", "timeout" })
    {
        var f = CreatePolicyFixture(op, Guid.NewGuid(), "acct.reconnect", now);
        var a = new SyntheticInteractiveAdapter
        {
            OnReconnect = async (_, _, _, token) =>
            {
                if (outcome == "timeout") await Task.Delay(Timeout.Infinite, token);
                return new AdapterReconnectResult(outcome == "no-handle", outcome == "no-handle" ? null : "",
                    InteractiveEndpointKind.LoopbackAuthenticated, "unusable");
            }
        };
        var m = new InteractiveSessionManager(f.Engine, [a], options, f.Clock);
        var r = MakeLaunchRequest(op, f, now, workspaceName: "ws-reconnect");
        var launched = await m.LaunchAsync(r);
        await AssertContractErrorAsync(ErrorCode.Unavailable, () => m.ReconnectAsync(new(
            op, launched.SessionId, launched.Revision, r.Binding, f.TurnId, Classification.Private, f.PolicyVersion,
            f.Pin, f.Digest, 1, [PolicyCapabilities.SessionResume])), outcome);
        var unknown = m.Inspect(op, launched.SessionId)!;
        Assert(unknown.State == InteractiveSessionState.Unknown && a.StopCalls == 1, "unconfirmed reconnect stays Unknown: " + outcome);
        foreach (var invalid in new[] { "", "  ", new string('x', 201), "unsafe\ntext" })
            AssertContractError(ErrorCode.InvalidInput, () => m.ReconcileUnknown(new(op, unknown.SessionId, unknown.Revision, invalid)),
                "verification note validation");
    }

    var handle = "abcdefghijklmnopqrstuvwxyz0123456789abcdef";
    foreach (string diagnostic in new[] { handle[..32], handle[9..] })
    {
        var a = new SyntheticInteractiveAdapter
        {
            OnLaunch = (_, _) => Task.FromResult(new AdapterLaunchResult(true, handle, InteractiveEndpointKind.LoopbackAuthenticated, diagnostic))
        };
        var m = new InteractiveSessionManager(fx.Engine, [a], options, fx.Clock);
        var launched = await m.LaunchAsync(req);
        Assert(launched.StatusNote == (diagnostic == handle[..32] ? "redacted" : "running"), "partial handles cannot enter status");
    }
}

static async Task AllSecurityGuardMutantsAndUnknownStateSemanticsPinnedAsync()
{
    var now = FixedNow();
    var op = new Caller(Guid.NewGuid());
    var prov = Guid.NewGuid();

    // 1. B4: Adapter registered for ClaudeRemoteControl claiming IsRealProvider=false, Supports=false, Fixture billing,
    //    with AllowRealOfficialInterfaces=false MUST BE DENIED!
    {
        var fx = CreatePolicyFixture(op, prov, "acct.b4spoof", now, billing: BillingMode.Fixture);
        var spoofAdapter = new SyntheticInteractiveAdapter(InteractiveProtocolKind.ClaudeRemoteControl, isRealProvider: false, supportsOfficialInteractiveSession: false);
        var mgr = new InteractiveSessionManager(fx.Engine, [spoofAdapter], new LiveFeatureOptions(Enabled: true, AllowRealOfficialInterfaces: false), fx.Clock);
        await AssertContractErrorAsync(ErrorCode.Denied,
            () => mgr.LaunchAsync(MakeLaunchRequest(op, fx, now, protocol: InteractiveProtocolKind.ClaudeRemoteControl, workspaceName: "ws-b4")),
            "B4: Non-SyntheticFixture protocol with IsRealProvider=false must still hit real-provider gate");
        Assert(spoofAdapter.LaunchCalls == 0, "B4: Spoofed adapter must never launch");
    }

    // 2. B5: Approval single-use (usedApprovals) AFTER stopping the first session!
    {
        var fx = CreatePolicyFixture(op, prov, "acct.singleuse", now);
        var adapter = new SyntheticInteractiveAdapter();
        var mgr = new InteractiveSessionManager(fx.Engine, [adapter], new LiveFeatureOptions(Enabled: true), fx.Clock);
        var req = MakeLaunchRequest(op, fx, now, workspaceName: "ws-singleuse");
        var s = await mgr.LaunchAsync(req);
        await mgr.StopAsync(new InteractiveSessionStopRequest(op, s.SessionId, s.Revision, "done"));
        // Slot, agent, account, and workspace are ALL free now — ONLY usedApprovals blocks replay!
        await AssertContractErrorAsync(ErrorCode.Conflict, () => mgr.LaunchAsync(req),
            "B5: Replaying consumed ApprovalId after session stopped must still fail with Conflict");
    }

    // 3. B5: Same-agent conflict with DIFFERENT account and DISJOINT workspace!
    {
        var clock = new MutableTimeProvider(now);
        var projectId = Guid.NewGuid();
        var roomId = Guid.NewGuid();
        var sharedAgent = Guid.NewGuid();
        var turn1 = Guid.NewGuid();
        var turn2 = Guid.NewGuid();
        const string polVer = "v2.c25.sameagent";
        var grants = new InMemoryGrantAuthority();
        var engine = new CapabilityPolicyEngine(
            new PolicyEngineOptions(PolicyProfile.V2BoundedExtension, polVer, op.ActorId,
                [new PrincipalBinding(op, PrincipalRole.Operator, [projectId], CanApproveActions: true)], []),
            grants, clock);
        var pin1 = new AgentPolicyPin(sharedAgent, prov, "acct.sa1", "m", "fixture.synthetic",
            PolicyCapabilities.Canonical([PolicyCapabilities.SessionResume]), 1, true, Entitlement.Permitted,
            TermsAttestation.Permitted, BillingMode.Fixture, false, IsolationTier.PerPairEgressFiltered, true, []);
        var pin2 = pin1 with { ProviderAccountRef = "acct.sa2" };
        grants.Issue(new GrantScope(roomId, turn1, sharedAgent), [PolicyCapabilities.SessionResume], [], polVer, now.AddHours(2));
        grants.Issue(new GrantScope(roomId, turn2, sharedAgent), [PolicyCapabilities.SessionResume], [], polVer, now.AddHours(2));
        var adapter = new SyntheticInteractiveAdapter();
        var mgr = new InteractiveSessionManager(engine, [adapter], new LiveFeatureOptions(Enabled: true, MaxConcurrentSessions: 4), clock);
        var b1 = new InteractiveSessionBinding(InteractiveProtocolKind.SyntheticFixture, prov, "acct.sa1", sharedAgent, roomId, projectId, "fixture.synthetic", TestWorkspace("ws-sa1"));
        var b2 = new InteractiveSessionBinding(InteractiveProtocolKind.SyntheticFixture, prov, "acct.sa2", sharedAgent, roomId, projectId, "fixture.synthetic", TestWorkspace("ws-sa2"));
        await mgr.LaunchAsync(new InteractiveSessionLaunchRequest(op, InteractiveSessionApproval.Create(op, b1, now, TimeSpan.FromMinutes(10)), b1, turn1,
            Classification.Private, polVer, pin1, pin1.ComputeIdentityDigest(), 1, [PolicyCapabilities.SessionResume], TimeSpan.FromHours(1)));
        await AssertContractErrorAsync(ErrorCode.Conflict, () => mgr.LaunchAsync(new InteractiveSessionLaunchRequest(
            op, InteractiveSessionApproval.Create(op, b2, now, TimeSpan.FromMinutes(10)), b2, turn2,
            Classification.Private, polVer, pin2, pin2.ComputeIdentityDigest(), 1, [PolicyCapabilities.SessionResume], TimeSpan.FromHours(1))),
            "B5: Same AgentId with different account and disjoint workspace must fail with Conflict");
    }

    // 4. B5: Real-provider gate SupportsOfficialInteractiveSession & Isolation (isolated via PermissiveStubPolicyEngine!)
    {
        var stubEngine = new PermissiveStubPolicyEngine();
        var clock = new MutableTimeProvider(now);
        var noSupportAdapter = new SyntheticInteractiveAdapter(InteractiveProtocolKind.ClaudeRemoteControl, isRealProvider: true, supportsOfficialInteractiveSession: false);
        var okAdapter = new SyntheticInteractiveAdapter(InteractiveProtocolKind.ClaudeRemoteControl, isRealProvider: true, supportsOfficialInteractiveSession: true);
        var subFx = CreatePolicyFixture(op, prov, "acct.gate", now, billing: BillingMode.Subscription, isolation: IsolationTier.PerPairEgressFiltered);
        var mgrNoSupport = new InteractiveSessionManager(stubEngine, [noSupportAdapter], new LiveFeatureOptions(Enabled: true, AllowRealOfficialInterfaces: true), clock);
        await AssertContractErrorAsync(ErrorCode.Denied,
            () => mgrNoSupport.LaunchAsync(MakeLaunchRequest(op, subFx, now, protocol: InteractiveProtocolKind.ClaudeRemoteControl, workspaceName: "ws-nosup")),
            "B5: SupportsOfficialInteractiveSession=false must deny before LaunchAsync");
        Assert(noSupportAdapter.LaunchCalls == 0, "B5: Unsupported adapter must not launch");

        var weakIsoFx = CreatePolicyFixture(op, prov, "acct.weakiso2", now, billing: BillingMode.Subscription, isolation: IsolationTier.ReadOnlyPilotSeat);
        var mgrWeakIso = new InteractiveSessionManager(stubEngine, [okAdapter], new LiveFeatureOptions(Enabled: true, AllowRealOfficialInterfaces: true), clock);
        await AssertContractErrorAsync(ErrorCode.Denied,
            () => mgrWeakIso.LaunchAsync(MakeLaunchRequest(op, weakIsoFx, now, protocol: InteractiveProtocolKind.ClaudeRemoteControl, workspaceName: "ws-weakiso")),
            "B5: Real-provider gate must reject IsolationTier.ReadOnlyPilotSeat independently of C28");
        Assert(okAdapter.LaunchCalls == 0, "B5: Weak isolation must not launch");
    }

    // 5. B5: Binding vs Pin ProviderId mismatch on launch
    {
        var fx = CreatePolicyFixture(op, prov, "acct.provid", now);
        var adapter = new SyntheticInteractiveAdapter();
        var mgr = new InteractiveSessionManager(fx.Engine, [adapter], new LiveFeatureOptions(Enabled: true), fx.Clock);
        var req = MakeLaunchRequest(op, fx, now, workspaceName: "ws-provid");
        var wrongProvBinding = req.Binding with { ProviderId = Guid.NewGuid() };
        await AssertContractErrorAsync(ErrorCode.Denied, () => mgr.LaunchAsync(req with
        {
            Binding = wrongProvBinding,
            Approval = InteractiveSessionApproval.Create(op, wrongProvBinding, now, TimeSpan.FromMinutes(10))
        }), "B5: Mismatched ProviderId between Binding and AgentPin must be denied");
        Assert(adapter.LaunchCalls == 0, "B5: ProviderId mismatch must not launch");
    }

    // 6. B5: Reconnect binding digest mismatch, pin match mismatch (isolated via stub), C28 grant revocation, and cancel forceUnknown!
    {
        var fx = CreatePolicyFixture(op, prov, "acct.rguards", now);
        var adapter = new SyntheticInteractiveAdapter();
        var mgr = new InteractiveSessionManager(fx.Engine, [adapter], new LiveFeatureOptions(Enabled: true), fx.Clock);
        var req = MakeLaunchRequest(op, fx, now, workspaceName: "ws-rguards");
        var s = await mgr.LaunchAsync(req);

        // 6a. Binding digest mismatch (different workspace, same pin)
        var alteredWsBinding = req.Binding with { WorkspacePath = TestWorkspace("ws-rguards-other") };
        await AssertContractErrorAsync(ErrorCode.Denied, () => mgr.ReconnectAsync(new InteractiveSessionReconnectRequest(
            op, s.SessionId, s.Revision, alteredWsBinding, fx.TurnId, Classification.Private, fx.PolicyVersion, fx.Pin, fx.Digest, 1, [PolicyCapabilities.SessionResume])),
            "B5: Reconnect with altered WorkspacePath (digest mismatch) must be denied");

        // 6b. Pin mismatch on reconnect (isolated from C28 using PermissiveStubPolicyEngine)
        var stubMgr = new InteractiveSessionManager(new PermissiveStubPolicyEngine(), [new SyntheticInteractiveAdapter()], new LiveFeatureOptions(Enabled: true), fx.Clock);
        var stubS = await stubMgr.LaunchAsync(req);
        var wrongProfilePin = fx.Pin with { ExecutionProfile = "different.profile" };
        await AssertContractErrorAsync(ErrorCode.Denied, () => stubMgr.ReconnectAsync(new InteractiveSessionReconnectRequest(
            op, stubS.SessionId, stubS.Revision, req.Binding, fx.TurnId, Classification.Private, fx.PolicyVersion,
            wrongProfilePin, wrongProfilePin.ComputeIdentityDigest(), 1, [PolicyCapabilities.SessionResume])),
            "B5: Reconnect with mismatched AgentPin must be denied independently of C28");

        // 6c. C28 policy call on reconnect (same valid binding + pin, grant revoked)
        fx.Grants.RevokeScope(fx.RoomId, fx.Pin.AgentId);
        await AssertContractErrorAsync(ErrorCode.Denied, () => mgr.ReconnectAsync(new InteractiveSessionReconnectRequest(
            op, s.SessionId, s.Revision, req.Binding, fx.TurnId, Classification.Private, fx.PolicyVersion, fx.Pin, fx.Digest, 1, [PolicyCapabilities.SessionResume])),
            "B5: Reconnect after grant revocation must be denied by C28 policy");
        Assert(adapter.ReconnectCalls == 0, "B5: Revoked reconnect must not invoke adapter");

        // 6d. Reconnect cancelled mid-flight -> even when oldHandle stop verifies cleanly, MUST stay Unknown (forceUnknown: true)!
        var fxRc = CreatePolicyFixture(op, prov, "acct.rcancel", now);
        var rcAdapter = new SyntheticInteractiveAdapter();
        rcAdapter.OnReconnect = async (_, _, _, ct) => { await Task.Delay(Timeout.Infinite, ct); return null!; };
        var mgrRc = new InteractiveSessionManager(fxRc.Engine, [rcAdapter], new LiveFeatureOptions(Enabled: true), fxRc.Clock);
        var rcReq = MakeLaunchRequest(op, fxRc, now, workspaceName: "ws-rcancel");
        var sRc = await mgrRc.LaunchAsync(rcReq);
        using var rcCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(25));
        bool rcCancelled = false;
        try
        {
            await mgrRc.ReconnectAsync(new InteractiveSessionReconnectRequest(
                op, sRc.SessionId, sRc.Revision, rcReq.Binding, fxRc.TurnId, Classification.Private, fxRc.PolicyVersion,
                fxRc.Pin, fxRc.Digest, 1, [PolicyCapabilities.SessionResume]), rcCts.Token);
        }
        catch (OperationCanceledException) { rcCancelled = true; }
        Assert(rcCancelled && rcAdapter.StopCalls == 1 && mgrRc.Inspect(op, sRc.SessionId)!.State == InteractiveSessionState.Unknown,
            "B5: Cancelled reconnect must stop oldHandle and still settle Unknown (forceUnknown: true)");
    }

    // 7. B5: All Unknown semantics + Launch-after-start checks + Input bounds!
    {
        // 7a. Cleanup unverified on PublicListener -> Unknown (NOT Faulted)
        var fxCu = CreatePolicyFixture(op, prov, "acct.cu", now);
        var cuAdapter = new SyntheticInteractiveAdapter
        {
            EndpointKindToReturn = InteractiveEndpointKind.PublicListener,
            OnStop = (_, _, _, _) => Task.FromResult(new AdapterStopResult(false, "still_alive"))
        };
        var mgrCu = new InteractiveSessionManager(fxCu.Engine, [cuAdapter], new LiveFeatureOptions(Enabled: true), fxCu.Clock);
        await AssertContractErrorAsync(ErrorCode.Denied, () => mgrCu.LaunchAsync(MakeLaunchRequest(op, fxCu, now, workspaceName: "ws-cu")), "PublicListener denied");
        Assert(mgrCu.GetInventory(op).Sessions[0].State == InteractiveSessionState.Unknown, "B5: Unverified cleanup must settle Unknown, not Faulted");

        // 7b. Stop exception -> Unknown (NOT Stopped)
        var fxSe = CreatePolicyFixture(op, prov, "acct.se", now);
        var seAdapter = new SyntheticInteractiveAdapter { OnStop = (_, _, _, _) => throw new IOException("ipc drop") };
        var mgrSe = new InteractiveSessionManager(fxSe.Engine, [seAdapter], new LiveFeatureOptions(Enabled: true), fxSe.Clock);
        var sSe = await mgrSe.LaunchAsync(MakeLaunchRequest(op, fxSe, now, workspaceName: "ws-se"));
        var resSe = await mgrSe.StopAsync(new InteractiveSessionStopRequest(op, sSe.SessionId, sSe.Revision, "stop"));
        Assert(resSe.State == InteractiveSessionState.Unknown, "B5: Stop exception must settle Unknown, not Stopped");

        // 7c. Stop cancel mid-flight -> Unknown (NOT Stopped)
        var fxSc = CreatePolicyFixture(op, prov, "acct.sc", now);
        var scAdapter = new SyntheticInteractiveAdapter { OnStop = async (_, _, _, ct) => { await Task.Delay(Timeout.Infinite, ct); return null!; } };
        var mgrSc = new InteractiveSessionManager(fxSc.Engine, [scAdapter], new LiveFeatureOptions(Enabled: true), fxSc.Clock);
        var sSc = await mgrSc.LaunchAsync(MakeLaunchRequest(op, fxSc, now, workspaceName: "ws-sc"));
        using var scCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(25));
        bool scCancelled = false;
        try { await mgrSc.StopAsync(new InteractiveSessionStopRequest(op, sSc.SessionId, sSc.Revision, "stop"), scCts.Token); }
        catch (OperationCanceledException) { scCancelled = true; }
        Assert(scCancelled && mgrSc.Inspect(op, sSc.SessionId)!.State == InteractiveSessionState.Unknown, "B5: Stop cancel must settle Unknown, not Stopped");

        // 7d. Probe Unverified=true -> Unknown; Probe exception -> Unknown
        var fxPu = CreatePolicyFixture(op, prov, "acct.pu", now);
        var puAdapter = new SyntheticInteractiveAdapter { OnProbe = (_, _, _) => Task.FromResult(new AdapterProbeResult(true, true, "uncertain")) };
        var mgrPu = new InteractiveSessionManager(fxPu.Engine, [puAdapter], new LiveFeatureOptions(Enabled: true), fxPu.Clock);
        var sPu = await mgrPu.LaunchAsync(MakeLaunchRequest(op, fxPu, now, workspaceName: "ws-pu"));
        Assert((await mgrPu.ProbeStatusAsync(op, sPu.SessionId)).State == InteractiveSessionState.Unknown, "B5: Probe Unverified=true must transition to Unknown");

        var fxPe = CreatePolicyFixture(op, prov, "acct.pe", now);
        var peAdapter = new SyntheticInteractiveAdapter { OnProbe = (_, _, _) => throw new IOException("probe error") };
        var mgrPe = new InteractiveSessionManager(fxPe.Engine, [peAdapter], new LiveFeatureOptions(Enabled: true), fxPe.Clock);
        var sPe = await mgrPe.LaunchAsync(MakeLaunchRequest(op, fxPe, now, workspaceName: "ws-pe"));
        Assert((await mgrPe.ProbeStatusAsync(op, sPe.SessionId)).State == InteractiveSessionState.Unknown, "B5: Probe exception must transition to Unknown");

        // 7e. Expiry reap unverified -> Unknown (NOT Stopped)
        var fxEu = CreatePolicyFixture(op, prov, "acct.eu", now);
        var euAdapter = new SyntheticInteractiveAdapter { OnStop = (_, _, _, _) => Task.FromResult(new AdapterStopResult(false, "hung")) };
        var mgrEu = new InteractiveSessionManager(fxEu.Engine, [euAdapter], new LiveFeatureOptions(Enabled: true), fxEu.Clock);
        var sEu = await mgrEu.LaunchAsync(MakeLaunchRequest(op, fxEu, now, workspaceName: "ws-eu", ttl: TimeSpan.FromMinutes(10)));
        fxEu.Clock.Advance(TimeSpan.FromMinutes(15));
        Assert((await mgrEu.ProbeStatusAsync(op, sEu.SessionId)).State == InteractiveSessionState.Unknown, "B5: Unverified expiry reap must settle Unknown, not Stopped");

        // 7f. Cancelled-after-start ignored by adapter -> stops handle, throws OCE, settles Faulted!
        var fxCas = CreatePolicyFixture(op, prov, "acct.cas", now);
        using var casCts = new CancellationTokenSource();
        var casAdapter = new SyntheticInteractiveAdapter();
        casAdapter.OnLaunch = async (ctx, _) =>
        {
            casCts.Cancel();
            casAdapter.OnLaunch = null;
            return await casAdapter.LaunchAsync(ctx, CancellationToken.None);
        };
        var mgrCas = new InteractiveSessionManager(fxCas.Engine, [casAdapter], new LiveFeatureOptions(Enabled: true), fxCas.Clock);
        bool casThrew = false;
        try { await mgrCas.LaunchAsync(MakeLaunchRequest(op, fxCas, now, workspaceName: "ws-cas"), casCts.Token); }
        catch (OperationCanceledException) { casThrew = true; }
        Assert(casThrew && casAdapter.StopCalls == 1 && mgrCas.GetInventory(op).Sessions[0].State == InteractiveSessionState.Faulted,
            "B5: Cancelled-after-start must clean up handle, throw OCE, and settle Faulted");

        // 7g. Expired-before-ready -> stops handle, throws Denied, settles Faulted!
        var fxEbr = CreatePolicyFixture(op, prov, "acct.ebr", now);
        var ebrAdapter = new SyntheticInteractiveAdapter();
        ebrAdapter.OnLaunch = async (ctx, ct) =>
        {
            fxEbr.Clock.Advance(TimeSpan.FromMinutes(20));
            ebrAdapter.OnLaunch = null;
            return await ebrAdapter.LaunchAsync(ctx, ct);
        };
        var mgrEbr = new InteractiveSessionManager(fxEbr.Engine, [ebrAdapter], new LiveFeatureOptions(Enabled: true), fxEbr.Clock);
        await AssertContractErrorAsync(ErrorCode.Denied, () => mgrEbr.LaunchAsync(MakeLaunchRequest(op, fxEbr, now, workspaceName: "ws-ebr", ttl: TimeSpan.FromMinutes(10))),
            "B5: Expired-before-ready must throw Denied");
        Assert(ebrAdapter.StopCalls == 1 && mgrEbr.GetInventory(op).Sessions[0].State == InteractiveSessionState.Faulted,
            "B5: Expired-before-ready must clean up handle and settle Faulted");

        // 7h. Input bounds: >12h TTL, >256-char / control-char native handle, SystemSenderId as AgentId, control chars in diagnostic note
        var fxIn = CreatePolicyFixture(op, prov, "acct.in", now);
        var inAdapter = new SyntheticInteractiveAdapter();
        var mgrIn = new InteractiveSessionManager(fxIn.Engine, [inAdapter], new LiveFeatureOptions(Enabled: true), fxIn.Clock);
        await AssertContractErrorAsync(ErrorCode.InvalidInput,
            () => mgrIn.LaunchAsync(MakeLaunchRequest(op, fxIn, now, workspaceName: "ws-ttl", ttl: TimeSpan.FromHours(12).Add(TimeSpan.FromSeconds(1)))),
            "B5: Launch TTL > 12h must fail with InvalidInput");

        AssertContractError(ErrorCode.InvalidInput,
            () => new InteractiveSessionBinding(InteractiveProtocolKind.SyntheticFixture, prov, "acct.sys", Message.SystemSenderId, Guid.NewGuid(), Guid.NewGuid(), "fixture.synthetic", TestWorkspace("ws-sys")).Validate(),
            "B5: SystemSenderId as AgentId must be rejected");

        var badHandleAdapter1 = new SyntheticInteractiveAdapter { OnLaunch = (_, _) => Task.FromResult(new AdapterLaunchResult(true, new string('x', 257), InteractiveEndpointKind.LoopbackAuthenticated, "ok")) };
        var mgrBh1 = new InteractiveSessionManager(fxIn.Engine, [badHandleAdapter1], new LiveFeatureOptions(Enabled: true), fxIn.Clock);
        await AssertContractErrorAsync(ErrorCode.Unavailable, () => mgrBh1.LaunchAsync(MakeLaunchRequest(op, fxIn, now, workspaceName: "ws-bh1")), "B5: >256-char native handle rejected");
        Assert(mgrBh1.GetInventory(op).Sessions[0].State == InteractiveSessionState.Unknown, "B5: Invalid handle on Succeeded=true settles Unknown");

        var badHandleAdapter2 = new SyntheticInteractiveAdapter { OnLaunch = (_, _) => Task.FromResult(new AdapterLaunchResult(true, "bad\nhandle", InteractiveEndpointKind.LoopbackAuthenticated, "ok")) };
        var mgrBh2 = new InteractiveSessionManager(fxIn.Engine, [badHandleAdapter2], new LiveFeatureOptions(Enabled: true), fxIn.Clock);
        await AssertContractErrorAsync(ErrorCode.Unavailable, () => mgrBh2.LaunchAsync(MakeLaunchRequest(op, fxIn, now, workspaceName: "ws-bh2")), "B5: Control-char native handle rejected");

        var ctrlNoteAdapter = new SyntheticInteractiveAdapter
        {
            OnLaunch = (_, _) => Task.FromResult(new AdapterLaunchResult(true, "syn-ctrl-1", InteractiveEndpointKind.LoopbackAuthenticated, "ok\r\ninjected"))
        };
        var mgrCtrl = new InteractiveSessionManager(fxIn.Engine, [ctrlNoteAdapter], new LiveFeatureOptions(Enabled: true), fxIn.Clock);
        var ctrlSess = await mgrCtrl.LaunchAsync(MakeLaunchRequest(op, fxIn, now, workspaceName: "ws-ctrl"));
        Assert(ctrlSess.StatusNote == "running", $"B5: Diagnostic with control chars must fall back to 'running', got '{ctrlSess.StatusNote}'");
    }
}

sealed class MutableTimeProvider(DateTimeOffset start) : TimeProvider
{
    DateTimeOffset current = start;
    public void Advance(TimeSpan delta) => current += delta;
    public override DateTimeOffset GetUtcNow() => current;
}

sealed class PermissiveStubPolicyEngine : IPolicyEngine
{
    public PolicyProfile Profile => PolicyProfile.V2BoundedExtension;
    public string ActivePolicyVersion => "v2.c25.stub";
    static PolicyEvaluation Permit(string _) =>
        new(PolicyOutcome.Permitted, "stub.permitted", [PolicyCapabilities.SessionResume], [], [], 1);
    public PolicyEvaluation AuthorizeTurn(TurnAuthorizationRequest request) => Permit(request.PolicyVersion);
    public PolicyEvaluation AuthorizeDelegation(DelegationAuthorizationRequest request) => Permit(request.PolicyVersion);
    public PolicyEvaluation AuthorizeTool(ToolAuthorizationRequest request) => Permit(request.PolicyVersion);
    public PolicyEvaluation AuthorizeEgress(EgressAuthorizationRequest request) => Permit(request.PolicyVersion);
    public PolicyEvaluation AuthorizeMemory(MemoryAuthorizationRequest request) => Permit(request.PolicyVersion);
    public PolicyEvaluation AuthorizeExport(ExportAuthorizationRequest request) => Permit(request.PolicyVersion);
    public PolicyEvaluation AuthorizeSession(SessionAuthorizationRequest request) => Permit(request.PolicyVersion);
}
