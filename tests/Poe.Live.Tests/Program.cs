using System.Collections.Immutable;
using Poe.Contracts;
using Poe.Live;
using Poe.Policy;

var tests = new (string Name, Func<Task> Run)[]
{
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

    var synthClaude = new SyntheticInteractiveAdapter(InteractiveProtocolKind.ClaudeRemoteControl);
    var synthCodex = new SyntheticInteractiveAdapter(InteractiveProtocolKind.CodexAppServer);
    var mgr = new InteractiveSessionManager(engine, [synthClaude, synthCodex],
        new LiveFeatureOptions(Enabled: true), clock);

    var agent1 = Guid.NewGuid();
    var agent2 = Guid.NewGuid();
    var turn1 = Guid.NewGuid();
    var turn2 = Guid.NewGuid();

    var pin1 = new AgentPolicyPin(agent1, provA, "acct.claude", "claude-fixture", "fixture.synthetic",
        PolicyCapabilities.Canonical([PolicyCapabilities.SessionResume]), 1, true, Entitlement.Permitted,
        TermsAttestation.Permitted, BillingMode.Fixture, false, IsolationTier.PerPairEgressFiltered, true, []);
    var pin2 = new AgentPolicyPin(agent2, provB, "acct.codex", "codex-fixture", "fixture.synthetic",
        PolicyCapabilities.Canonical([PolicyCapabilities.SessionResume]), 1, true, Entitlement.Permitted,
        TermsAttestation.Permitted, BillingMode.Fixture, false, IsolationTier.PerPairEgressFiltered, true, []);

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

        // Symlinked workspace aliasing ws1 blocked on Linux!
        if (!OperatingSystem.IsWindows())
            await AssertContractErrorAsync(ErrorCode.Conflict, () => mgr.LaunchAsync(Build(Guid.NewGuid(), "acct.four", ws1Link)), "Symlinked workspace alias blocked");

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
}

sealed class MutableTimeProvider(DateTimeOffset start) : TimeProvider
{
    DateTimeOffset current = start;
    public void Advance(TimeSpan delta) => current += delta;
    public override DateTimeOffset GetUtcNow() => current;
}
