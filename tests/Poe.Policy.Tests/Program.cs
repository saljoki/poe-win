using System.Collections.Immutable;
using Microsoft.Data.Sqlite;
using Poe.Contracts;
using Poe.Policy;

var passed = 0;

void Check(bool condition, string label)
{
    if (!condition) throw new InvalidOperationException("FAIL: " + label);
    passed++;
    Console.WriteLine("PASS " + label);
}

void ExpectOutcome(PolicyEvaluation eval, PolicyOutcome expectedOutcome, string expectedReason, string label)
{
    Check(eval.Outcome == expectedOutcome && string.Equals(eval.ReasonCode, expectedReason, StringComparison.Ordinal),
        $"{label} ({eval.Outcome}/{eval.ReasonCode})");
}

static BudgetSnapshot HealthyBudget(int maxTools = 0, bool hasUnknownUsage = false) =>
    new(RoomCap: 1000, RoomConsumed: 100, ProviderCap: 1000, ProviderConsumed: 100,
        RequestedCeiling: 100, MaxOutputTokens: 2048, MaxToolCalls: maxTools, MaxWallSeconds: 60,
        HasUnknownUsage: hasUnknownUsage);

static string HexDigest(char fill) => new(fill, 64);

// =========================================================================
// 1. C26 f48ba3b byte-for-byte digest parity & ResourceScope alignment (S1)
// =========================================================================
{
    static Guid G(string tail) => Guid.Parse("00000000-0000-4000-8000-" + tail);
    var now = DateTimeOffset.Parse("2026-12-07T09:00:00Z");
    Guid room = G("000000000001"), turn = G("000000000003"), op = G("000000000004");
    Guid codexB = G("0000000000a3"), openAiProvider = G("0000000000b2");
    Guid grantId = G("0000000000c1"), requestId = G("0000000000e1");

    // Pin exact C26 f48ba3b CodexB AgentDescriptor.IdentityDigest() from work-request.json
    var codexBPin = FixturePolicyService.CreateSyntheticPin(
        agentId: codexB,
        providerId: openAiProvider,
        accountRef: "owner-personal",
        modelId: "gpt-5.4-codex",
        executionProfile: "native.codex",
        advertised: [PolicyCapabilities.ToolsRead, PolicyCapabilities.TurnStructured, PolicyCapabilities.TurnText],
        enrollmentRevision: 2);
    const string FrozenCodexBIdentityDigest = "fdf0e1cde5e6237b3acaa9f9990917201beaea96e77ec82a6045107c39b0ed3b";
    Check(codexBPin.ComputeIdentityDigest() == FrozenCodexBIdentityDigest,
        "c26 parity: AgentPolicyPin.ComputeIdentityDigest matches C26 f48ba3b CodexB digest byte-for-byte");

    // Pin exact C26 f48ba3b Fixtures/v2/subject-digest.txt
    var brief = new Message(G("000000000101"), room, 1, SenderKind.Operator, op, [], MessageKind.Question, null, null,
        now.AddMinutes(-5), "Non-sensitive brief: compare LRU and LFU for the build cache.", [], "operator", Visibility.Room);
    var workPayload = new
    {
        RequestId = requestId,
        RoomId = room,
        TurnId = turn,
        AgentId = codexB,
        AgentIdentityDigest = FrozenCodexBIdentityDigest,
        Round = 2,
        Purpose = TurnPurpose.PeerReply,
        Role = "reviewer",
        Context = new ContextSnapshot([brief], false, null),
        DeadlineUtc = now.AddMinutes(10),
        Budget = new { MaxOutputTokens = 4096, MaxToolCalls = 4, MaxWallSeconds = 600 },
        Required = new[] { PolicyCapabilities.ToolsRead, PolicyCapabilities.TurnStructured, PolicyCapabilities.TurnText },
        GrantIds = new[] { grantId },
        Session = (object?)null
    };
    string workDigest = PolicyDigest.Of("work-request", workPayload);
    var frozenSubject = new ApprovalSubject(room, turn, FrozenCodexBIdentityDigest, workDigest, "pilot-v2", 9, 2, 14);
    const string FrozenSubjectDigestTxt = "7e825f5ecc9b1792b70a952e35c6d6d01046b21275d5757507dc54274651c8cc";
    Check(frozenSubject.ComputeDigest() == FrozenSubjectDigestTxt,
        "c26 parity: ApprovalSubject.ComputeDigest matches frozen Fixtures/v2/subject-digest.txt byte-for-byte");

    // C26 ResourceScope validation rules: personal memory cannot be granted room-wide; destination requires Export
    bool rejectedRoomWidePersonal = false;
    try
    {
        new PolicyGrant(Guid.NewGuid(), new GrantScope(room, null, null), [PolicyCapabilities.MemoryPersonalRead],
            [new ResourceScope(ResourceKind.MemoryPersonal, "personal.prefs", ResourceEffect.Read, null, codexB)],
            "pilot-v2", 1, now.AddMinutes(5)).Validate();
    }
    catch (ContractException) { rejectedRoomWidePersonal = true; }
    Check(rejectedRoomWidePersonal, "c26 parity: room-wide MemoryPersonal grant rejected");

    bool rejectedDestRead = false;
    try { new ResourceScope(ResourceKind.Destination, "provider.official", ResourceEffect.Read).Validate(); }
    catch (ContractException) { rejectedDestRead = true; }
    Check(rejectedDestRead, "c26 parity: Destination ResourceScope requires Export effect");

    bool rejectedInvalidPolicyCode = false;
    try { PolicyCode.Validate("bad policy version with spaces"); }
    catch (ContractException) { rejectedInvalidPolicyCode = true; }
    Check(rejectedInvalidPolicyCode, "c26 parity: PolicyVersion enforces Check.Code shape");
}

// =========================================================================
// 2. Capability matrix separation & v1 PilotCompatibilityPolicy zero-relaxation
// =========================================================================
{
    var pilotNonSens = CapabilityMatrix.Resolve(PolicyProfile.ReadOnlyPilot, Classification.NonSensitive);
    Check(pilotNonSens is not null && pilotNonSens.MaxActiveRoomsOnHost == 1 && pilotNonSens.MaxParticipants == 2 &&
          !pilotNonSens.AllowsPaidApiOptIn && pilotNonSens.CeilingCapabilities.SequenceEqual(PolicyCapabilities.ReadOnlyPilotAllowed),
        "matrix: ReadOnlyPilot NonSensitive is locked to 1 room, 2 seats, structured/text only, zero paid API");
    Check(CapabilityMatrix.Resolve(PolicyProfile.ReadOnlyPilot, Classification.Private) is null,
        "matrix: ReadOnlyPilot refuses Private classification");
    Check(CapabilityMatrix.Resolve(PolicyProfile.ReadOnlyPilot, Classification.Restricted) is null,
        "matrix: ReadOnlyPilot refuses Restricted classification");

    var v2Priv = CapabilityMatrix.Resolve(PolicyProfile.V2BoundedExtension, Classification.Private);
    Check(v2Priv is not null && v2Priv.RequiredMinimumIsolation == IsolationTier.PerPairEgressFiltered,
        "matrix: V2 Private requires PerPairEgressFiltered isolation");
    var v2Restr = CapabilityMatrix.Resolve(PolicyProfile.V2BoundedExtension, Classification.Restricted);
    Check(v2Restr is not null && !v2Restr.AllowsPaidApiOptIn &&
          !v2Restr.CeilingCapabilities.Contains(PolicyCapabilities.ArtifactsExport),
        "matrix: V2 Restricted denies paid API and export capability by default");

    // V1 IRoomPolicy zero-relaxation verification
    var op = new Caller(Guid.NewGuid());
    var agentA = Guid.NewGuid();
    var agentB = Guid.NewGuid();
    var provA = Guid.NewGuid();
    var provB = Guid.NewGuid();
    var roomId = Guid.NewGuid();
    var v1Policy = new PilotCompatibilityPolicy(op, "pilot-v1", [
        (agentA, provA, "native.claude"),
        (agentB, provB, "fixture.synthetic")
    ]);
    var room = new Room(roomId, null, "Pilot", RoomMode.Roundtable, RoomState.Running, 1, DateTimeOffset.UtcNow,
        [new Participant(agentA, "author"), new Participant(agentB, "reviewer")],
        RoomLimits.Pilot, Classification.NonSensitive, "pilot-v1", Visibility.Room, [provA, provB]);
    var regA = new AgentRegistration(agentA, provA, "claude-pinned", [Capability.StructuredResponse], "native.claude", true, Entitlement.Permitted);
    var reqA = new TurnRequest(roomId, Guid.NewGuid(), agentA, 1, TurnPurpose.InitialAssessment, RoomMode.Roundtable, "author",
        new ContextSnapshot([], false, null), DateTimeOffset.UtcNow.AddMinutes(5), [Capability.StructuredResponse]);

    Check(await v1Policy.AuthorizeTurnAsync(op, room, regA, reqA, default) == PolicyDecision.Permitted,
        "v1 compat: valid pilot turn permitted");
    Check(await v1Policy.AuthorizeTurnAsync(new Caller(Guid.NewGuid()), room, regA, reqA, default) == PolicyDecision.Denied,
        "v1 compat: spoofed caller denied");
    Check(await v1Policy.AuthorizeTurnAsync(op, room with { Mode = RoomMode.Debate }, regA, reqA, default) == PolicyDecision.Denied,
        "v1 compat: non-Roundtable mode denied");
    Check(await v1Policy.AuthorizeTurnAsync(op, room with { Classification = Classification.Private }, regA, reqA, default) == PolicyDecision.Denied,
        "v1 compat: Private classification denied");
    Check(await v1Policy.AuthorizeTurnAsync(op, room with { PolicyVersion = "other" }, regA, reqA, default) == PolicyDecision.Denied,
        "v1 compat: mismatched policy version denied");
    Check(await v1Policy.AuthorizeTurnAsync(op, room, regA with { Capabilities = [Capability.StructuredResponse, Capability.ReadOnlyTools] }, reqA, default) == PolicyDecision.Denied,
        "v1 compat: live seat advertising extra tool capability denied");
    Check(await v1Policy.AuthorizeTurnAsync(op, room, regA with { PolicyStatus = Entitlement.Unknown }, reqA, default) == PolicyDecision.Denied,
        "v1 compat: Unknown entitlement denied");
    Check(await v1Policy.AuthorizeTurnAsync(op, room, regA, reqA with { AllowedCapabilities = [Capability.ReadOnlyTools] }, default) == PolicyDecision.Denied,
        "v1 compat: requested ReadOnlyTools denied");
    Check(await v1Policy.AuthorizeTurnAsync(op, room, regA, reqA with { AgentId = agentB }, default) == PolicyDecision.Denied,
        "v1 compat: mismatched request AgentId denied");
    var toolReq = new ToolRequest("repo.read", roomId, agentA, reqA.TurnId, ImmutableDictionary<string, string>.Empty, ToolEffect.Read, Guid.NewGuid());
    Check(await v1Policy.AuthorizeToolAsync(op, toolReq, default) == PolicyDecision.Denied,
        "v1 compat: all tool calls denied");

    bool rejectedUnapprovedProfile = false;
    try { _ = new PilotCompatibilityPolicy(op, "pilot-v1", [(agentA, provA, "paidFallback.claude")]); }
    catch (ArgumentException) { rejectedUnapprovedProfile = true; }
    Check(rejectedUnapprovedProfile, "v1 compat: unapproved/paidFallback profile rejected by allowlist at construction");
}

// =========================================================================
// 3. Spoofed actor, identity pinning, runtime advertisement & sibling agents
// =========================================================================
{
    var fx = new FixturePolicyService(PolicyProfile.V2BoundedExtension);
    var sharedProvider = Guid.NewGuid();
    var pinA = FixturePolicyService.CreateSyntheticPin(providerId: sharedProvider, accountRef: "shared.acct",
        advertised: [PolicyCapabilities.TurnText, PolicyCapabilities.TurnStructured]);
    var pinB = FixturePolicyService.CreateSyntheticPin(providerId: sharedProvider, accountRef: "shared.acct",
        advertised: [PolicyCapabilities.TurnText, PolicyCapabilities.TurnStructured]);
    Check(pinA.AgentId != pinB.AgentId && pinA.ComputeIdentityDigest() != pinB.ComputeIdentityDigest(),
        "identity: two agents sharing provider and account have distinct identity digests");

    var roomId = Guid.NewGuid();
    var turnId = Guid.NewGuid();
    var gA = fx.Grants.Issue(new GrantScope(roomId, turnId, pinA.AgentId), [PolicyCapabilities.TurnStructured], [],
        FixturePolicyService.DefaultPolicyVersion, fx.Clock.UtcNow.AddMinutes(10));

    TurnAuthorizationRequest BuildTurn(Caller caller, AgentPolicyPin pin, string? digest = null, long? enrollRev = null,
        long? regRev = null, long? roomVer = null, string? policyVer = null, RuntimeCapabilityAdvertisement? ad = null) =>
        new(caller, fx.ProjectId, roomId, turnId,
            ExpectedRoomVersion: roomVer ?? 1, CurrentRoomVersion: 1,
            RoomMode.Roundtable, Classification.NonSensitive, policyVer ?? FixturePolicyService.DefaultPolicyVersion,
            ParticipantCount: 2, ActiveRoomsOnHost: 1, ActiveTurnsOnSeat: 1,
            ExpectedRegistryRevision: regRev ?? 5, CurrentRegistryRevision: 5,
            pin, digest ?? pin.ComputeIdentityDigest(), enrollRev ?? pin.EnrollmentRevision,
            [sharedProvider], [PolicyCapabilities.TurnStructured], [PolicyCapabilities.TurnStructured], HealthyBudget(),
            RuntimeAdvertisement: ad);

    var okTurn = fx.Engine.AuthorizeTurn(BuildTurn(fx.Operator, pinA));
    Check(okTurn.IsPermitted && okTurn.GrantRevision == gA.Revision,
        "identity & S5: authenticated operator turn permitted and returns atomic GrantRevision");

    // S2: Runtime advertisement may narrow, never widen enrollment ceiling
    var narrowedAd = new RuntimeCapabilityAdvertisement("provider.fixture", 1, [PolicyCapabilities.TurnStructured]);
    Check(fx.Engine.AuthorizeTurn(BuildTurn(fx.Operator, pinA, ad: narrowedAd)).IsPermitted,
        "S2: narrowed RuntimeCapabilityAdvertisement permitted for advertised capability");
    var widenedAd = new RuntimeCapabilityAdvertisement("provider.fixture", 2, [PolicyCapabilities.ToolsRead, PolicyCapabilities.TurnStructured]);
    ExpectOutcome(fx.Engine.AuthorizeTurn(BuildTurn(fx.Operator, pinA, ad: widenedAd)),
        PolicyOutcome.Denied, "policy.advertisement_exceeds_enrollment_ceiling",
        "S2: forged RuntimeCapabilityAdvertisement exceeding enrollment ceiling denied");

    ExpectOutcome(fx.Engine.AuthorizeTurn(BuildTurn(new Caller(Guid.NewGuid()), pinA)),
        PolicyOutcome.Unauthorized, "policy.caller_unknown", "spoofed actor: unknown caller rejected");
    ExpectOutcome(fx.Engine.AuthorizeTurn(BuildTurn(new Caller(Guid.Empty), pinA)),
        PolicyOutcome.Unauthorized, "policy.caller_unauthenticated", "spoofed actor: empty actor rejected");
    ExpectOutcome(fx.Engine.AuthorizeTurn(BuildTurn(new Caller(Message.SystemSenderId), pinA)),
        PolicyOutcome.Unauthorized, "policy.caller_unauthenticated", "spoofed actor: system sender ID rejected");
    ExpectOutcome(fx.Engine.AuthorizeTurn(BuildTurn(fx.Operator, pinA, digest: HexDigest('a'))),
        PolicyOutcome.StaleRevision, "policy.agent_identity_digest_mismatch", "identity: tampered identity digest rejected");
    ExpectOutcome(fx.Engine.AuthorizeTurn(BuildTurn(fx.Operator, pinA, enrollRev: 2)),
        PolicyOutcome.StaleRevision, "policy.enrollment_revision_stale", "identity: stale enrollment revision rejected");
    ExpectOutcome(fx.Engine.AuthorizeTurn(BuildTurn(fx.Operator, pinA, regRev: 4)),
        PolicyOutcome.StaleRevision, "policy.registry_revision_stale", "identity: stale registry revision rejected");
    ExpectOutcome(fx.Engine.AuthorizeTurn(BuildTurn(fx.Operator, pinA, roomVer: 2)),
        PolicyOutcome.StaleRevision, "policy.room_version_stale", "identity: stale room version rejected");
    ExpectOutcome(fx.Engine.AuthorizeTurn(BuildTurn(fx.Operator, pinA, policyVer: "old-policy")),
        PolicyOutcome.StaleRevision, "policy.version_mismatch", "identity: mismatched policy version rejected");

    // Sibling agent B on the SAME provider cannot ride on agent A's grant
    ExpectOutcome(fx.Engine.AuthorizeTurn(BuildTurn(fx.Operator, pinB)),
        PolicyOutcome.UnsupportedCapability, "policy.capability_not_negotiated",
        "cross-provider sibling: agent B sharing provider cannot use agent A's grant");
}

// =========================================================================
// 4. Current per-turn grants, revocation, mutant kills M6 & M8, durable SQLite restart (S4)
// =========================================================================
{
    var fx = new FixturePolicyService(PolicyProfile.V2BoundedExtension);
    var pin = FixturePolicyService.CreateSyntheticPin(advertised: [PolicyCapabilities.TurnStructured, PolicyCapabilities.ToolsRead]);
    var roomId = Guid.NewGuid();
    var otherRoomId = Guid.NewGuid();
    var turn1 = Guid.NewGuid();
    var turn2 = Guid.NewGuid();

    var grant1 = fx.Grants.Issue(
        new GrantScope(roomId, turn1, pin.AgentId),
        [PolicyCapabilities.TurnStructured, PolicyCapabilities.ToolsRead],
        [new ResourceScope(ResourceKind.Tool, "repo.read", ResourceEffect.Read, fx.ProjectId)],
        FixturePolicyService.DefaultPolicyVersion,
        fx.Clock.UtcNow.AddMinutes(5));

    TurnAuthorizationRequest TurnReq(Guid rId, Guid tId, AgentPolicyPin p, ImmutableArray<string> configured, ImmutableArray<string> required) =>
        new(fx.Operator, fx.ProjectId, rId, tId, 1, 1, RoomMode.Roundtable, Classification.NonSensitive,
            FixturePolicyService.DefaultPolicyVersion, 2, 1, 1, 1, 1, p, p.ComputeIdentityDigest(), p.EnrollmentRevision,
            [p.ProviderId], configured, required, HealthyBudget(maxTools: required.Contains(PolicyCapabilities.ToolsRead) ? 4 : 0));

    var ok = fx.Engine.AuthorizeTurn(TurnReq(roomId, turn1, pin,
        [PolicyCapabilities.TurnStructured, PolicyCapabilities.ToolsRead],
        [PolicyCapabilities.TurnStructured, PolicyCapabilities.ToolsRead]));
    Check(ok.IsPermitted && ok.GrantIds.Contains(grant1.GrantId) && ok.GrantRevision == grant1.Revision,
        "grants: 3-layer intersection permits current per-turn grant with atomic GrantRevision");

    ExpectOutcome(fx.Engine.AuthorizeTurn(TurnReq(roomId, turn1, pin,
        [PolicyCapabilities.TurnStructured],
        [PolicyCapabilities.TurnStructured, PolicyCapabilities.ToolsRead])),
        PolicyOutcome.UnsupportedCapability, "policy.capability_not_negotiated",
        "grants: capability absent from host configuration is denied");

    ExpectOutcome(fx.Engine.AuthorizeTurn(TurnReq(roomId, turn2, pin,
        [PolicyCapabilities.TurnStructured, PolicyCapabilities.ToolsRead],
        [PolicyCapabilities.TurnStructured])),
        PolicyOutcome.UnsupportedCapability, "policy.capability_not_negotiated",
        "grants: turn1 grant does not authorize turn2");

    fx.Clock.UtcNow = grant1.ExpiresUtc;
    ExpectOutcome(fx.Engine.AuthorizeTurn(TurnReq(roomId, turn1, pin,
        [PolicyCapabilities.TurnStructured, PolicyCapabilities.ToolsRead],
        [PolicyCapabilities.TurnStructured])),
        PolicyOutcome.UnsupportedCapability, "policy.capability_not_negotiated",
        "grants: grant expired at exact boundary is denied");

    // Agent-specific RevokeScope blocks prior room-wide grant for that agent without breaking sibling
    var pinSibling = FixturePolicyService.CreateSyntheticPin(providerId: pin.ProviderId, advertised: [PolicyCapabilities.TurnStructured]);
    var roomWideGrant = fx.Grants.Issue(
        new GrantScope(roomId, null, null),
        [PolicyCapabilities.TurnStructured],
        [],
        FixturePolicyService.DefaultPolicyVersion,
        fx.Clock.UtcNow.AddMinutes(10));
    Check(fx.Engine.AuthorizeTurn(TurnReq(roomId, turn1, pin, [PolicyCapabilities.TurnStructured], [PolicyCapabilities.TurnStructured])).IsPermitted,
        "grants: room-wide live grant covers agent");

    long revAfterAgentRevoke = fx.Grants.RevokeScope(roomId, pin.AgentId);
    Check(revAfterAgentRevoke > roomWideGrant.Revision, "revocation: RevokeScope monotonically bumps GrantRevision");
    ExpectOutcome(fx.Engine.AuthorizeTurn(TurnReq(roomId, turn1, pin, [PolicyCapabilities.TurnStructured], [PolicyCapabilities.TurnStructured])),
        PolicyOutcome.UnsupportedCapability, "policy.capability_not_negotiated",
        "revocation: agent-specific RevokeScope immediately blocks prior room-wide grant for that agent");
    Check(fx.Engine.AuthorizeTurn(TurnReq(roomId, turn1, pinSibling, [PolicyCapabilities.TurnStructured], [PolicyCapabilities.TurnStructured])).IsPermitted,
        "revocation: agent-specific RevokeScope does not revoke sibling agent");

    // M6 kill: RevokeGrant explicitly bumps revision
    long revBeforeGrantRevoke = fx.Grants.CurrentRevision(roomId, pinSibling.AgentId);
    long revAfterGrantRevoke = fx.Grants.RevokeGrant(roomWideGrant.GrantId);
    Check(fx.Grants.IsRevoked(roomWideGrant.GrantId) && revAfterGrantRevoke > revBeforeGrantRevoke &&
          fx.Grants.CurrentRevision(roomId, pinSibling.AgentId) == revAfterGrantRevoke,
        "M6: RevokeGrant marks grant revoked and strictly advances GrantRevision");
    ExpectOutcome(fx.Engine.AuthorizeTurn(TurnReq(roomId, turn1, pinSibling, [PolicyCapabilities.TurnStructured], [PolicyCapabilities.TurnStructured])),
        PolicyOutcome.UnsupportedCapability, "policy.capability_not_negotiated",
        "revocation: RevokeGrant immediately revokes remaining active grant");

    // M8 kill: Room-wide RevokeScope(roomId, null) revokes all grants in roomId while leaving otherRoomId intact
    var gRoomA1 = fx.Grants.Issue(new GrantScope(roomId, turn1, pin.AgentId), [PolicyCapabilities.TurnStructured], [],
        FixturePolicyService.DefaultPolicyVersion, fx.Clock.UtcNow.AddMinutes(10));
    var gRoomA2 = fx.Grants.Issue(new GrantScope(roomId, turn1, pinSibling.AgentId), [PolicyCapabilities.TurnStructured], [],
        FixturePolicyService.DefaultPolicyVersion, fx.Clock.UtcNow.AddMinutes(10));
    var gRoomB = fx.Grants.Issue(new GrantScope(otherRoomId, turn1, pin.AgentId), [PolicyCapabilities.TurnStructured], [],
        FixturePolicyService.DefaultPolicyVersion, fx.Clock.UtcNow.AddMinutes(10));
    long revAfterRoomRevoke = fx.Grants.RevokeScope(roomId, agentId: null);
    Check(revAfterRoomRevoke > gRoomB.Revision && fx.Grants.IsRevoked(gRoomA1.GrantId) &&
          fx.Grants.IsRevoked(gRoomA2.GrantId) && !fx.Grants.IsRevoked(gRoomB.GrantId),
        "M8: room-wide RevokeScope(room, null) marks every grant in room revoked without touching other rooms");
    ExpectOutcome(fx.Engine.AuthorizeTurn(TurnReq(roomId, turn1, pin, [PolicyCapabilities.TurnStructured], [PolicyCapabilities.TurnStructured])),
        PolicyOutcome.UnsupportedCapability, "policy.capability_not_negotiated",
        "M8: agent A denied after room-wide RevokeScope");
    ExpectOutcome(fx.Engine.AuthorizeTurn(TurnReq(roomId, turn1, pinSibling, [PolicyCapabilities.TurnStructured], [PolicyCapabilities.TurnStructured])),
        PolicyOutcome.UnsupportedCapability, "policy.capability_not_negotiated",
        "M8: agent B denied after room-wide RevokeScope");
    Check(fx.Engine.AuthorizeTurn(TurnReq(otherRoomId, turn1, pin, [PolicyCapabilities.TurnStructured], [PolicyCapabilities.TurnStructured])).IsPermitted,
        "M8: unaffected room B grant stays active after room A RevokeScope");

    // S4: Durable SqliteGrantAuthority persists monotonic high-water revision & revocations across restart
    var tempDir = Directory.CreateTempSubdirectory("poe-policy-s4-");
    try
    {
        var dbPath = Path.Combine(tempDir.FullName, "policy.sqlite");
        string connStr = new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString();
        var opCaller = new Caller(Guid.NewGuid());
        var coordCaller = new Caller(Guid.NewGuid());
        var projId = Guid.NewGuid();
        var s4Room = Guid.NewGuid();
        var s4Turn = Guid.NewGuid();
        var s4Art = Guid.NewGuid();
        var s4Pin = FixturePolicyService.CreateSyntheticPin(advertised: [PolicyCapabilities.ArtifactsExport, PolicyCapabilities.TurnStructured]);
        var s4Origin = new ExportOrigin(projId, s4Room, s4Turn, s4Art, HexDigest('7'), Classification.Private);
        ApprovalRecord preRestartApproval;
        Guid revokedGrantId;
        long preRestartHighWater;

        using (var db = new SqliteConnection(connStr))
        {
            db.Open();
            var sqlGrants = new SqliteGrantAuthority(db);
            var dfx = new FixturePolicyService(PolicyProfile.V2BoundedExtension, grantAuthority: sqlGrants,
                projectId: projId, operatorCaller: opCaller, coordinatorCaller: coordCaller);

            var gExp = sqlGrants.Issue(new GrantScope(s4Room, s4Turn, s4Pin.AgentId),
                [PolicyCapabilities.ArtifactsExport],
                [new ResourceScope(ResourceKind.Artifact, s4Art.ToString("D"), ResourceEffect.Export, projId)],
                FixturePolicyService.DefaultPolicyVersion, dfx.Clock.UtcNow.AddMinutes(30));
            var sub = new ApprovalSubject(s4Room, s4Turn, s4Pin.ComputeIdentityDigest(),
                s4Origin.ComputeRequestDigest(FixturePolicyService.ApprovedExternalExportDestination),
                FixturePolicyService.DefaultPolicyVersion, gExp.Revision, s4Pin.EnrollmentRevision, 1);
            preRestartApproval = dfx.Approve(sub, TimeSpan.FromMinutes(20));

            // Confirm works before restart, then revoke grant
            Check(dfx.Engine.AuthorizeExport(new ExportAuthorizationRequest(
                opCaller, 1, 1, FixturePolicyService.DefaultPolicyVersion, s4Pin, s4Pin.ComputeIdentityDigest(), s4Pin.EnrollmentRevision,
                [PolicyCapabilities.ArtifactsExport], s4Origin, s4Origin, FixturePolicyService.ApprovedExternalExportDestination, preRestartApproval)).IsPermitted,
                "S4: durable export permitted before restart");

            revokedGrantId = gExp.GrantId;
            sqlGrants.RevokeGrant(revokedGrantId);
            preRestartHighWater = sqlGrants.HighWaterRevision();
            Check(preRestartHighWater >= 2, "S4: high-water revision recorded in SQLite");
        }

        // Reopen in fresh connection + fresh SqliteGrantAuthority + fresh CapabilityPolicyEngine (simulated host restart)
        using (var db = new SqliteConnection(connStr))
        {
            db.Open();
            var sqlGrants = new SqliteGrantAuthority(db);
            var dfx = new FixturePolicyService(PolicyProfile.V2BoundedExtension, grantAuthority: sqlGrants,
                projectId: projId, operatorCaller: opCaller, coordinatorCaller: coordCaller);

            Check(sqlGrants.HighWaterRevision() == preRestartHighWater && sqlGrants.IsRevoked(revokedGrantId),
                "S4: restart preserves high-water revision and revoked grant state");

            ExpectOutcome(dfx.Engine.AuthorizeExport(new ExportAuthorizationRequest(
                opCaller, 1, 1, FixturePolicyService.DefaultPolicyVersion, s4Pin, s4Pin.ComputeIdentityDigest(), s4Pin.EnrollmentRevision,
                [PolicyCapabilities.ArtifactsExport], s4Origin, s4Origin, FixturePolicyService.ApprovedExternalExportDestination, preRestartApproval)),
                PolicyOutcome.Denied, "policy.export_grant_missing",
                "S4: revoked grant stays revoked across restart");

            // Reissue grant after restart: revision MUST strictly exceed preRestartHighWater (never resets to 1!)
            var postRestartGrant = sqlGrants.Issue(new GrantScope(s4Room, s4Turn, s4Pin.AgentId),
                [PolicyCapabilities.ArtifactsExport],
                [new ResourceScope(ResourceKind.Artifact, s4Art.ToString("D"), ResourceEffect.Export, projId)],
                FixturePolicyService.DefaultPolicyVersion, dfx.Clock.UtcNow.AddMinutes(30));
            Check(postRestartGrant.Revision == preRestartHighWater + 1,
                "S4: post-restart grant revision continues monotonically past high-water mark (never resets to 1)");

            // Pre-restart approval bound to revision 1 CANNOT be resurrected after restart + reissue
            ExpectOutcome(dfx.Engine.AuthorizeExport(new ExportAuthorizationRequest(
                opCaller, 1, 1, FixturePolicyService.DefaultPolicyVersion, s4Pin, s4Pin.ComputeIdentityDigest(), s4Pin.EnrollmentRevision,
                [PolicyCapabilities.ArtifactsExport], s4Origin, s4Origin, FixturePolicyService.ApprovedExternalExportDestination, preRestartApproval)),
                PolicyOutcome.StaleRevision, "policy.approval_stale_revision",
                "S4: pre-restart approval cannot be resurrected after restart and grant reissue");
        }

        // B3 (N3a, N3b, M8s): SQLite per-agent watermark and room-wide revocation survive reopen
        var s4RoomWm = Guid.NewGuid();
        var s4RoomKeep = Guid.NewGuid();
        var s4TurnWm = Guid.NewGuid();
        var s4PinA = FixturePolicyService.CreateSyntheticPin(advertised: [PolicyCapabilities.TurnStructured]);
        var s4PinB = FixturePolicyService.CreateSyntheticPin(providerId: s4PinA.ProviderId, advertised: [PolicyCapabilities.TurnStructured]);
        Guid sqlRoomGrantA, sqlRoomGrantB, sqlKeepGrant;

        using (var db = new SqliteConnection(connStr))
        {
            db.Open();
            var sqlGrants = new SqliteGrantAuthority(db);
            // Issue room-wide grant and revoke only agent A (writes agent_revocations watermark)
            sqlGrants.Issue(new GrantScope(s4RoomWm, null, null), [PolicyCapabilities.TurnStructured], [],
                FixturePolicyService.DefaultPolicyVersion, fx.Clock.UtcNow.AddMinutes(30));
            sqlGrants.RevokeScope(s4RoomWm, s4PinA.AgentId);

            // Issue grants in a second room and a control room, then room-wide revoke the second room
            var s4RoomAll = Guid.NewGuid();
            sqlRoomGrantA = sqlGrants.Issue(new GrantScope(s4RoomAll, s4TurnWm, s4PinA.AgentId), [PolicyCapabilities.TurnStructured], [],
                FixturePolicyService.DefaultPolicyVersion, fx.Clock.UtcNow.AddMinutes(30)).GrantId;
            sqlRoomGrantB = sqlGrants.Issue(new GrantScope(s4RoomAll, s4TurnWm, s4PinB.AgentId), [PolicyCapabilities.TurnStructured], [],
                FixturePolicyService.DefaultPolicyVersion, fx.Clock.UtcNow.AddMinutes(30)).GrantId;
            sqlKeepGrant = sqlGrants.Issue(new GrantScope(s4RoomKeep, s4TurnWm, s4PinA.AgentId), [PolicyCapabilities.TurnStructured], [],
                FixturePolicyService.DefaultPolicyVersion, fx.Clock.UtcNow.AddMinutes(30)).GrantId;
            sqlGrants.RevokeScope(s4RoomAll, agentId: null);
        }

        using (var db = new SqliteConnection(connStr))
        {
            db.Open();
            var sqlGrants = new SqliteGrantAuthority(db);
            var dfx = new FixturePolicyService(PolicyProfile.V2BoundedExtension, grantAuthority: sqlGrants,
                projectId: projId, operatorCaller: opCaller, coordinatorCaller: coordCaller);

            // N3a & N3b kill: agent A's watermark persists across reopen; sibling B still sees room-wide grant
            var snapA = sqlGrants.GetActiveSnapshot(new GrantScope(s4RoomWm, s4TurnWm, s4PinA.AgentId), dfx.Clock.UtcNow);
            var snapB = sqlGrants.GetActiveSnapshot(new GrantScope(s4RoomWm, s4TurnWm, s4PinB.AgentId), dfx.Clock.UtcNow);
            Check(snapA.Grants.IsEmpty && snapB.Grants.Length == 1,
                "B3 (N3a/N3b): SQLite per-agent revocation watermark blocks agent A and preserves sibling B across reopen");

            ExpectOutcome(dfx.Engine.AuthorizeTurn(new TurnAuthorizationRequest(
                opCaller, projId, s4RoomWm, s4TurnWm, 1, 1, RoomMode.Roundtable, Classification.NonSensitive,
                FixturePolicyService.DefaultPolicyVersion, 2, 1, 1, 1, 1, s4PinA, s4PinA.ComputeIdentityDigest(), 1,
                [s4PinA.ProviderId], [PolicyCapabilities.TurnStructured], [PolicyCapabilities.TurnStructured], HealthyBudget())),
                PolicyOutcome.UnsupportedCapability, "policy.capability_not_negotiated",
                "B3 (N3a/N3b): AuthorizeTurn denies agent A under persisted SQLite watermark after reopen");
            Check(dfx.Engine.AuthorizeTurn(new TurnAuthorizationRequest(
                opCaller, projId, s4RoomWm, s4TurnWm, 1, 1, RoomMode.Roundtable, Classification.NonSensitive,
                FixturePolicyService.DefaultPolicyVersion, 2, 1, 1, 1, 1, s4PinB, s4PinB.ComputeIdentityDigest(), 1,
                [s4PinB.ProviderId], [PolicyCapabilities.TurnStructured], [PolicyCapabilities.TurnStructured], HealthyBudget())).IsPermitted,
                "B3 (N3a/N3b): AuthorizeTurn permits sibling B under room-wide SQLite grant after reopen");

            // M8s kill: room-wide RevokeScope on SQLite persists across reopen while leaving control room intact
            Check(sqlGrants.IsRevoked(sqlRoomGrantA) && sqlGrants.IsRevoked(sqlRoomGrantB) && !sqlGrants.IsRevoked(sqlKeepGrant),
                "B3 (M8s): SQLite room-wide RevokeScope marks all room grants revoked across reopen without affecting other rooms");
            Check(dfx.Engine.AuthorizeTurn(new TurnAuthorizationRequest(
                opCaller, projId, s4RoomKeep, s4TurnWm, 1, 1, RoomMode.Roundtable, Classification.NonSensitive,
                FixturePolicyService.DefaultPolicyVersion, 2, 1, 1, 1, 1, s4PinA, s4PinA.ComputeIdentityDigest(), 1,
                [s4PinA.ProviderId], [PolicyCapabilities.TurnStructured], [PolicyCapabilities.TurnStructured], HealthyBudget())).IsPermitted,
                "B3 (M8s): control room remains permitted on SQLite after another room is room-wide revoked");

            // S4 tamper guard: lowering high_water_revision below stored rows is refused on reopen
            using var tamper = db.CreateCommand();
            tamper.CommandText = "UPDATE policy_meta SET high_water_revision = 0 WHERE singleton = 1";
            tamper.ExecuteNonQuery();
        }
        using (var db = new SqliteConnection(connStr))
        {
            db.Open();
            bool refusedLoweredHighWater = false;
            try { _ = new SqliteGrantAuthority(db); }
            catch (ContractException ex) when (ex.Code == ErrorCode.InvalidState) { refusedLoweredHighWater = true; }
            Check(refusedLoweredHighWater, "S4 tamper: SqliteGrantAuthority refuses lowered high_water_revision on reopen");
        }

        // Foreign and future databases refused by SqliteGrantAuthority
        using var foreign = new SqliteConnection("Data Source=:memory:");
        foreign.Open();
        using (var cmd = foreign.CreateCommand())
        {
            cmd.CommandText = "CREATE TABLE other(x TEXT)";
            cmd.ExecuteNonQuery();
        }
        bool refusedForeign = false;
        try { _ = new SqliteGrantAuthority(foreign); }
        catch (ContractException ex) when (ex.Code == ErrorCode.UnsupportedVersion) { refusedForeign = true; }
        Check(refusedForeign, "S4: SqliteGrantAuthority refuses foreign non-empty SQLite database");
    }
    finally { tempDir.Delete(true); }
}

// =========================================================================
// 5. Paid-fallback denial, provider terms/entitlement & HasUnknownUsage (S3)
// =========================================================================
{
    var v2Fx = new FixturePolicyService(PolicyProfile.V2BoundedExtension);
    var pilotFx = new FixturePolicyService(PolicyProfile.ReadOnlyPilot);
    var roomId = Guid.NewGuid();
    var turnId = Guid.NewGuid();

    TurnAuthorizationRequest BuildBillingTurn(FixturePolicyService fx, AgentPolicyPin pin, bool isFallback,
        BudgetSnapshot? budget = null, Classification cls = Classification.NonSensitive, ImmutableArray<string> required = default)
    {
        var req = required.IsDefault ? ImmutableArray.Create(PolicyCapabilities.TurnStructured) : required;
        fx.Grants.Issue(new GrantScope(roomId, turnId, pin.AgentId), req, [],
            FixturePolicyService.DefaultPolicyVersion, fx.Clock.UtcNow.AddMinutes(10));
        return new(fx.Operator, fx.ProjectId, roomId, turnId, 1, 1, RoomMode.Roundtable, cls,
            FixturePolicyService.DefaultPolicyVersion, 2, 1, 1, 1, 1, pin, pin.ComputeIdentityDigest(), pin.EnrollmentRevision,
            [pin.ProviderId], req, req, budget ?? HealthyBudget(maxTools: req.Contains(PolicyCapabilities.ToolsWrite) ? 2 : 0),
            IsFallbackFromSubscription: isFallback);
    }

    var subPin = FixturePolicyService.CreateSyntheticPin(billing: BillingMode.Subscription,
        advertised: [PolicyCapabilities.TurnStructured, PolicyCapabilities.ToolsWrite, PolicyCapabilities.LimitsExtended]);
    Check(v2Fx.Engine.AuthorizeTurn(BuildBillingTurn(v2Fx, subPin, isFallback: false)).IsPermitted,
        "billing: entitled subscription route permitted");

    var paidOptInPin = FixturePolicyService.CreateSyntheticPin(billing: BillingMode.ExplicitPaidApi, paidApiExplicitOptIn: true);
    ExpectOutcome(v2Fx.Engine.AuthorizeTurn(BuildBillingTurn(v2Fx, paidOptInPin, isFallback: true)),
        PolicyOutcome.Denied, "policy.paid_fallback_denied",
        "paid fallback: automatic fallback from subscription denied even with paid opt-in");
    ExpectOutcome(v2Fx.Engine.AuthorizeTurn(BuildBillingTurn(v2Fx, subPin, isFallback: true)),
        PolicyOutcome.Denied, "policy.paid_fallback_denied",
        "paid fallback: subscription fallback flag denied");

    var paidNoOptInPin = FixturePolicyService.CreateSyntheticPin(billing: BillingMode.ExplicitPaidApi, paidApiExplicitOptIn: false);
    ExpectOutcome(v2Fx.Engine.AuthorizeTurn(BuildBillingTurn(v2Fx, paidNoOptInPin, isFallback: false)),
        PolicyOutcome.Denied, "policy.paid_route_unapproved",
        "paid route: ExplicitPaidApi without explicit operator opt-in denied");

    Check(v2Fx.Engine.AuthorizeTurn(BuildBillingTurn(v2Fx, paidOptInPin, isFallback: false)).IsPermitted,
        "paid route: ExplicitPaidApi with explicit opt-in permitted in V2 NonSensitive when not fallback");
    ExpectOutcome(pilotFx.Engine.AuthorizeTurn(BuildBillingTurn(pilotFx, paidOptInPin, isFallback: false)),
        PolicyOutcome.Denied, "policy.paid_route_unapproved",
        "paid route: ExplicitPaidApi denied in ReadOnlyPilot");
    ExpectOutcome(v2Fx.Engine.AuthorizeTurn(BuildBillingTurn(v2Fx, paidOptInPin, isFallback: false, cls: Classification.Restricted)),
        PolicyOutcome.Denied, "policy.paid_route_unapproved",
        "paid route: ExplicitPaidApi denied in Restricted rooms");

    var unverifiedTermsPin = FixturePolicyService.CreateSyntheticPin(terms: TermsAttestation.Unverified);
    ExpectOutcome(v2Fx.Engine.AuthorizeTurn(BuildBillingTurn(v2Fx, unverifiedTermsPin, isFallback: false)),
        PolicyOutcome.Denied, "policy.provider_terms_unverified",
        "terms: unverified provider terms denied");
    var deniedEntitlementPin = FixturePolicyService.CreateSyntheticPin(entitlement: Entitlement.Denied);
    ExpectOutcome(v2Fx.Engine.AuthorizeTurn(BuildBillingTurn(v2Fx, deniedEntitlementPin, isFallback: false)),
        PolicyOutcome.Denied, "policy.entitlement_not_permitted",
        "entitlement: Denied entitlement rejected");
    var unknownEntitlementPin = FixturePolicyService.CreateSyntheticPin(entitlement: Entitlement.Unknown);
    ExpectOutcome(v2Fx.Engine.AuthorizeTurn(BuildBillingTurn(v2Fx, unknownEntitlementPin, isFallback: false)),
        PolicyOutcome.Denied, "policy.entitlement_not_permitted",
        "entitlement: Unknown entitlement rejected");

    var zeroCapBudget = new BudgetSnapshot(0, 0, 1000, 0, 10, 512, 0, 30, false);
    ExpectOutcome(v2Fx.Engine.AuthorizeTurn(BuildBillingTurn(v2Fx, subPin, isFallback: false, budget: zeroCapBudget)),
        PolicyOutcome.Denied, "policy.budget_exhausted",
        "budget: zero room cap refuses work");
    var exhaustedProviderBudget = new BudgetSnapshot(1000, 100, 500, 450, 100, 512, 0, 30, true);
    ExpectOutcome(v2Fx.Engine.AuthorizeTurn(BuildBillingTurn(v2Fx, subPin, isFallback: false, budget: exhaustedProviderBudget)),
        PolicyOutcome.Denied, "policy.budget_exhausted",
        "budget: insufficient provider cap refuses work");

    // S3: HasUnknownUsage=true blocks write-tool and extended-limit escalation
    ExpectOutcome(v2Fx.Engine.AuthorizeTurn(BuildBillingTurn(v2Fx, subPin, isFallback: false,
        budget: HealthyBudget(maxTools: 2, hasUnknownUsage: true),
        required: [PolicyCapabilities.TurnStructured, PolicyCapabilities.ToolsWrite])),
        PolicyOutcome.Denied, "policy.unknown_usage_blocks_escalation",
        "S3: HasUnknownUsage=true blocks tools.write escalation");
    ExpectOutcome(v2Fx.Engine.AuthorizeTurn(BuildBillingTurn(v2Fx, subPin, isFallback: false,
        budget: HealthyBudget(hasUnknownUsage: true),
        required: [PolicyCapabilities.TurnStructured, PolicyCapabilities.LimitsExtended])),
        PolicyOutcome.Denied, "policy.unknown_usage_blocks_escalation",
        "S3: HasUnknownUsage=true blocks rooms.limits.extended escalation");

    // LocalOperatorOwned (#108#issuecomment-7524541793): non-vendor-billed local inference
    var localPin = FixturePolicyService.CreateSyntheticPin(
        billing: BillingMode.LocalOperatorOwned,
        paidApiExplicitOptIn: false,
        advertised: [PolicyCapabilities.TurnStructured, PolicyCapabilities.ToolsWrite, PolicyCapabilities.LimitsExtended]);
    Check(v2Fx.Engine.AuthorizeTurn(BuildBillingTurn(v2Fx, localPin, isFallback: false, cls: Classification.NonSensitive)).IsPermitted,
        "local billing: LocalOperatorOwned permitted in V2 NonSensitive when entitled and within budget");
    Check(v2Fx.Engine.AuthorizeTurn(BuildBillingTurn(v2Fx, localPin, isFallback: false, cls: Classification.Private)).IsPermitted,
        "local billing: LocalOperatorOwned permitted in V2 Private with PerPairEgressFiltered");
    Check(v2Fx.Engine.AuthorizeTurn(BuildBillingTurn(v2Fx, localPin, isFallback: false, cls: Classification.Restricted)).IsPermitted,
        "local billing: LocalOperatorOwned permitted in V2 Restricted with PerPairEgressFiltered");
    ExpectOutcome(pilotFx.Engine.AuthorizeTurn(BuildBillingTurn(pilotFx, localPin, isFallback: false)),
        PolicyOutcome.Denied, "policy.pilot_local_billing_disabled",
        "local billing: LocalOperatorOwned denied in ReadOnlyPilot");
    ExpectOutcome(v2Fx.Engine.AuthorizeTurn(BuildBillingTurn(v2Fx, localPin, isFallback: true)),
        PolicyOutcome.Denied, "policy.paid_fallback_denied",
        "local billing: IsFallbackFromSubscription=true denied even on LocalOperatorOwned");
    var localPaidConflictPin = localPin with { PaidApiExplicitOptIn = true };
    ExpectOutcome(v2Fx.Engine.AuthorizeTurn(BuildBillingTurn(v2Fx, localPaidConflictPin, isFallback: false)),
        PolicyOutcome.Denied, "policy.local_billing_paid_optin_conflict",
        "local billing: PaidApiExplicitOptIn=true rejected on LocalOperatorOwned");
    ExpectOutcome(v2Fx.Engine.AuthorizeTurn(BuildBillingTurn(v2Fx, localPin, isFallback: false, budget: zeroCapBudget)),
        PolicyOutcome.Denied, "policy.budget_exhausted",
        "local billing: LocalOperatorOwned enforces room BudgetSnapshot cap");
    ExpectOutcome(v2Fx.Engine.AuthorizeTurn(BuildBillingTurn(v2Fx, localPin, isFallback: false, budget: exhaustedProviderBudget)),
        PolicyOutcome.Denied, "policy.budget_exhausted",
        "local billing: LocalOperatorOwned enforces provider BudgetSnapshot cap");
    ExpectOutcome(v2Fx.Engine.AuthorizeTurn(BuildBillingTurn(v2Fx, localPin, isFallback: false,
        budget: HealthyBudget(maxTools: 2, hasUnknownUsage: true),
        required: [PolicyCapabilities.TurnStructured, PolicyCapabilities.ToolsWrite])),
        PolicyOutcome.Denied, "policy.unknown_usage_blocks_escalation",
        "local billing: HasUnknownUsage=true still blocks tools.write escalation on LocalOperatorOwned");
    ExpectOutcome(v2Fx.Engine.AuthorizeTurn(BuildBillingTurn(v2Fx, localPin, isFallback: false,
        budget: HealthyBudget(hasUnknownUsage: true),
        required: [PolicyCapabilities.TurnStructured, PolicyCapabilities.LimitsExtended])),
        PolicyOutcome.Denied, "policy.unknown_usage_blocks_escalation",
        "local billing: HasUnknownUsage=true still blocks rooms.limits.extended escalation on LocalOperatorOwned");

    // Delegation billing enforcement (#108 internal audit F1 & F3):
    var localDelegator = FixturePolicyService.CreateSyntheticPin(
        billing: BillingMode.LocalOperatorOwned,
        advertised: [PolicyCapabilities.TurnStructured, PolicyCapabilities.Delegation]);
    var unapprovedPaidTarget = FixturePolicyService.CreateSyntheticPin(
        billing: BillingMode.ExplicitPaidApi, paidApiExplicitOptIn: false,
        advertised: [PolicyCapabilities.TurnStructured]);
    var approvedPaidTarget = FixturePolicyService.CreateSyntheticPin(
        billing: BillingMode.ExplicitPaidApi, paidApiExplicitOptIn: true,
        advertised: [PolicyCapabilities.TurnStructured]);
    var subTarget = FixturePolicyService.CreateSyntheticPin(
        billing: BillingMode.Subscription,
        advertised: [PolicyCapabilities.TurnStructured]);
    var localPeerTarget = FixturePolicyService.CreateSyntheticPin(
        billing: BillingMode.LocalOperatorOwned,
        advertised: [PolicyCapabilities.TurnStructured]);
    var delCfg = PolicyCapabilities.Canonical([PolicyCapabilities.TurnStructured, PolicyCapabilities.Delegation]);
    v2Fx.Grants.Issue(new GrantScope(roomId, turnId, localDelegator.AgentId), delCfg, [],
        FixturePolicyService.DefaultPolicyVersion, v2Fx.Clock.UtcNow.AddMinutes(10));

    ExpectOutcome(v2Fx.Engine.AuthorizeDelegation(new DelegationAuthorizationRequest(
        v2Fx.Operator, v2Fx.ProjectId, roomId, turnId, Classification.NonSensitive, FixturePolicyService.DefaultPolicyVersion,
        localDelegator, localDelegator.ComputeIdentityDigest(), localDelegator.EnrollmentRevision,
        unapprovedPaidTarget, unapprovedPaidTarget.ComputeIdentityDigest(), unapprovedPaidTarget.EnrollmentRevision,
        [localDelegator.AgentId, unapprovedPaidTarget.AgentId], delCfg, [PolicyCapabilities.TurnStructured], 0, 2, 0, 2)),
        PolicyOutcome.Denied, "policy.paid_route_unapproved",
        "delegation: unapproved ExplicitPaidApi target denied even from LocalOperatorOwned delegator");
    ExpectOutcome(v2Fx.Engine.AuthorizeDelegation(new DelegationAuthorizationRequest(
        v2Fx.Operator, v2Fx.ProjectId, roomId, turnId, Classification.NonSensitive, FixturePolicyService.DefaultPolicyVersion,
        localDelegator, localDelegator.ComputeIdentityDigest(), localDelegator.EnrollmentRevision,
        approvedPaidTarget, approvedPaidTarget.ComputeIdentityDigest(), approvedPaidTarget.EnrollmentRevision,
        [localDelegator.AgentId, approvedPaidTarget.AgentId], delCfg, [PolicyCapabilities.TurnStructured], 0, 2, 0, 2)),
        PolicyOutcome.Denied, "policy.local_billing_cloud_delegation_denied",
        "delegation: LocalOperatorOwned cannot delegate to ExplicitPaidApi cloud target");
    ExpectOutcome(v2Fx.Engine.AuthorizeDelegation(new DelegationAuthorizationRequest(
        v2Fx.Operator, v2Fx.ProjectId, roomId, turnId, Classification.NonSensitive, FixturePolicyService.DefaultPolicyVersion,
        localDelegator, localDelegator.ComputeIdentityDigest(), localDelegator.EnrollmentRevision,
        subTarget, subTarget.ComputeIdentityDigest(), subTarget.EnrollmentRevision,
        [localDelegator.AgentId, subTarget.AgentId], delCfg, [PolicyCapabilities.TurnStructured], 0, 2, 0, 2)),
        PolicyOutcome.Denied, "policy.local_billing_cloud_delegation_denied",
        "delegation: LocalOperatorOwned cannot delegate to Subscription cloud target");
    Check(v2Fx.Engine.AuthorizeDelegation(new DelegationAuthorizationRequest(
        v2Fx.Operator, v2Fx.ProjectId, roomId, turnId, Classification.NonSensitive, FixturePolicyService.DefaultPolicyVersion,
        localDelegator, localDelegator.ComputeIdentityDigest(), localDelegator.EnrollmentRevision,
        localPeerTarget, localPeerTarget.ComputeIdentityDigest(), localPeerTarget.EnrollmentRevision,
        [localDelegator.AgentId, localPeerTarget.AgentId], delCfg, [PolicyCapabilities.TurnStructured], 0, 2, 0, 2)).IsPermitted,
        "delegation: LocalOperatorOwned permitted to delegate to another LocalOperatorOwned peer");

    // PR #168 Blocker B1: verify CheckBillingForCell kills mutants B03 (Tool), B04 (Memory), B05 (Session),
    // B06 (Export), and B08 (Delegation delegator), plus Restricted matrix AllowsPaidApiOptIn=false enforcement.
    {
        var b1Fx = new FixturePolicyService(PolicyProfile.V2BoundedExtension);
        var b1Room = Guid.NewGuid();
        var b1Turn = Guid.NewGuid();
        var b1ArtifactId = Guid.NewGuid();
        var b1SessionId = Guid.NewGuid();
        var b1Caps = PolicyCapabilities.Canonical([
            PolicyCapabilities.TurnStructured,
            PolicyCapabilities.ToolsRead,
            PolicyCapabilities.MemoryProjectRead,
            PolicyCapabilities.SessionResume,
            PolicyCapabilities.ArtifactsExport,
            PolicyCapabilities.Delegation,
            PolicyCapabilities.NetworkEgress
        ]);
        var b1ControlPin = FixturePolicyService.CreateSyntheticPin(billing: BillingMode.Fixture, advertised: b1Caps);
        var b1UnapprovedPaidPin = b1ControlPin with { Billing = BillingMode.ExplicitPaidApi, PaidApiExplicitOptIn = false };
        var b1OptedInPaidPin = b1ControlPin with { Billing = BillingMode.ExplicitPaidApi, PaidApiExplicitOptIn = true };
        var b1TargetPin = FixturePolicyService.CreateSyntheticPin(billing: BillingMode.Fixture, advertised: [PolicyCapabilities.TurnStructured]);

        b1Fx.Grants.Issue(new GrantScope(b1Room, b1Turn, b1ControlPin.AgentId), b1Caps,
            [
                new ResourceScope(ResourceKind.Tool, "repo.read", ResourceEffect.Read, b1Fx.ProjectId),
                new ResourceScope(ResourceKind.MemoryProject, "proj.notes", ResourceEffect.Read, b1Fx.ProjectId),
                new ResourceScope(ResourceKind.Artifact, b1ArtifactId.ToString("D"), ResourceEffect.Export, b1Fx.ProjectId),
                new ResourceScope(ResourceKind.Destination, FixturePolicyService.ManagedOllamaGatewayDestination, ResourceEffect.Export)
            ],
            FixturePolicyService.DefaultPolicyVersion, b1Fx.Clock.UtcNow.AddMinutes(10));

        var b1ToolReq = new ToolRequest("repo.read", b1Room, b1ControlPin.AgentId, b1Turn,
            ImmutableDictionary<string, string>.Empty, ToolEffect.Read, Guid.NewGuid());
        var b1SessionHandle = new SessionBinding(b1SessionId, b1Room, b1ControlPin.AgentId, 1, b1Fx.Clock.UtcNow.AddMinutes(10));
        var b1Origin = new ExportOrigin(b1Fx.ProjectId, b1Room, b1Turn, b1ArtifactId, new string('c', 64), Classification.NonSensitive);
        long b1GrantRev = b1Fx.Grants.CurrentRevision(b1Room, b1ControlPin.AgentId);

        ToolAuthorizationRequest MakeToolReq(AgentPolicyPin p, Classification cls) => new(
            b1Fx.Operator, b1Fx.ProjectId, b1Room, b1Turn, 1, 1, cls, FixturePolicyService.DefaultPolicyVersion,
            p, p.ComputeIdentityDigest(), p.EnrollmentRevision, b1Caps, b1ToolReq, 0, 2, 2, false);
        MemoryAuthorizationRequest MakeMemoryReq(AgentPolicyPin p, Classification cls) => new(
            b1Fx.Operator, b1Fx.ProjectId, b1Room, b1Turn, cls, FixturePolicyService.DefaultPolicyVersion,
            p, p.ComputeIdentityDigest(), p.EnrollmentRevision, b1Caps, ResourceKind.MemoryProject, "proj.notes", ResourceEffect.Read, b1Fx.ProjectId, null);
        SessionAuthorizationRequest MakeSessionReq(AgentPolicyPin p) => new(
            b1Fx.Operator, b1Fx.ProjectId, b1Room, b1Turn, Classification.NonSensitive, FixturePolicyService.DefaultPolicyVersion,
            p, p.ComputeIdentityDigest(), p.EnrollmentRevision, b1Caps, b1SessionHandle, 1);
        ExportAuthorizationRequest MakeExportReq(AgentPolicyPin p)
        {
            var subj = new ApprovalSubject(b1Room, b1Turn, p.ComputeIdentityDigest(),
                b1Origin.ComputeRequestDigest(FixturePolicyService.ApprovedExternalExportDestination),
                FixturePolicyService.DefaultPolicyVersion, b1GrantRev, p.EnrollmentRevision, 1);
            return new(b1Fx.Operator, 1, 1, FixturePolicyService.DefaultPolicyVersion,
                p, p.ComputeIdentityDigest(), p.EnrollmentRevision, b1Caps, b1Origin, b1Origin,
                FixturePolicyService.ApprovedExternalExportDestination, b1Fx.Approve(subj, TimeSpan.FromMinutes(10)));
        }
        DelegationAuthorizationRequest MakeDelegationReq(AgentPolicyPin p) => new(
            b1Fx.Operator, b1Fx.ProjectId, b1Room, b1Turn, Classification.NonSensitive, FixturePolicyService.DefaultPolicyVersion,
            p, p.ComputeIdentityDigest(), p.EnrollmentRevision,
            b1TargetPin, b1TargetPin.ComputeIdentityDigest(), b1TargetPin.EnrollmentRevision,
            [p.AgentId, b1TargetPin.AgentId], b1Caps, [PolicyCapabilities.TurnStructured], 0, 2, 0, 2);

        // Positive controls: Fixture billing passes all 5 sites.
        Check(b1Fx.Engine.AuthorizeTool(MakeToolReq(b1ControlPin, Classification.NonSensitive)).IsPermitted,
            "B03 control: Fixture billing permitted on AuthorizeTool");
        Check(b1Fx.Engine.AuthorizeMemory(MakeMemoryReq(b1ControlPin, Classification.NonSensitive)).IsPermitted,
            "B04 control: Fixture billing permitted on AuthorizeMemory");
        Check(b1Fx.Engine.AuthorizeSession(MakeSessionReq(b1ControlPin)).IsPermitted,
            "B05 control: Fixture billing permitted on AuthorizeSession");
        Check(b1Fx.Engine.AuthorizeExport(MakeExportReq(b1ControlPin)).IsPermitted,
            "B06 control: Fixture billing permitted on AuthorizeExport");
        Check(b1Fx.Engine.AuthorizeDelegation(MakeDelegationReq(b1ControlPin)).IsPermitted,
            "B08 control: Fixture billing permitted on AuthorizeDelegation (delegator)");

        // Negative checks: unapproved ExplicitPaidApi (PaidApiExplicitOptIn=false) denied at all 5 sites!
        ExpectOutcome(b1Fx.Engine.AuthorizeTool(MakeToolReq(b1UnapprovedPaidPin, Classification.NonSensitive)),
            PolicyOutcome.Denied, "policy.paid_route_unapproved",
            "B03: unapproved ExplicitPaidApi denied on AuthorizeTool");
        ExpectOutcome(b1Fx.Engine.AuthorizeMemory(MakeMemoryReq(b1UnapprovedPaidPin, Classification.NonSensitive)),
            PolicyOutcome.Denied, "policy.paid_route_unapproved",
            "B04: unapproved ExplicitPaidApi denied on AuthorizeMemory");
        ExpectOutcome(b1Fx.Engine.AuthorizeSession(MakeSessionReq(b1UnapprovedPaidPin)),
            PolicyOutcome.Denied, "policy.paid_route_unapproved",
            "B05: unapproved ExplicitPaidApi denied on AuthorizeSession");
        ExpectOutcome(b1Fx.Engine.AuthorizeExport(MakeExportReq(b1UnapprovedPaidPin)),
            PolicyOutcome.Denied, "policy.paid_route_unapproved",
            "B06: unapproved ExplicitPaidApi denied on AuthorizeExport");
        ExpectOutcome(b1Fx.Engine.AuthorizeDelegation(MakeDelegationReq(b1UnapprovedPaidPin)),
            PolicyOutcome.Denied, "policy.paid_route_unapproved",
            "B08: unapproved ExplicitPaidApi delegator denied on AuthorizeDelegation");

        // Matrix half: Restricted room (AllowsPaidApiOptIn=false) denies ExplicitPaidApi even with PaidApiExplicitOptIn=true!
        ExpectOutcome(b1Fx.Engine.AuthorizeTool(MakeToolReq(b1OptedInPaidPin, Classification.Restricted)),
            PolicyOutcome.Denied, "policy.paid_route_unapproved",
            "B03 matrix: Restricted room denies ExplicitPaidApi even with PaidApiExplicitOptIn=true on AuthorizeTool");
        ExpectOutcome(b1Fx.Engine.AuthorizeMemory(MakeMemoryReq(b1OptedInPaidPin, Classification.Restricted)),
            PolicyOutcome.Denied, "policy.paid_route_unapproved",
            "B04 matrix: Restricted room denies ExplicitPaidApi even with PaidApiExplicitOptIn=true on AuthorizeMemory");
        ExpectOutcome(b1Fx.Engine.AuthorizeEgress(new EgressAuthorizationRequest(
            b1Fx.Operator, b1Fx.ProjectId, b1Room, b1Turn, FixturePolicyService.DefaultPolicyVersion,
            Classification.Restricted, b1OptedInPaidPin, b1OptedInPaidPin.ComputeIdentityDigest(), b1OptedInPaidPin.EnrollmentRevision,
            b1Caps, FixturePolicyService.ManagedOllamaGatewayDestination, FromProviderProcess: true)),
            PolicyOutcome.Denied, "policy.paid_route_unapproved",
            "B07 matrix: Restricted room denies ExplicitPaidApi even with PaidApiExplicitOptIn=true on AuthorizeEgress");
    }
}

// =========================================================================
// 6. Cross-room, cross-project & cross-agent memory and session isolation
// =========================================================================
{
    var fx = new FixturePolicyService(PolicyProfile.V2BoundedExtension);
    var roomA = Guid.NewGuid();
    var roomB = Guid.NewGuid();
    var turnA = Guid.NewGuid();
    var otherProject = Guid.NewGuid();
    var pinA = FixturePolicyService.CreateSyntheticPin(advertised: [
        PolicyCapabilities.MemoryProjectRead, PolicyCapabilities.MemoryPersonalRead, PolicyCapabilities.SessionResume
    ]);
    var pinB = FixturePolicyService.CreateSyntheticPin(providerId: pinA.ProviderId, advertised: [
        PolicyCapabilities.MemoryProjectRead, PolicyCapabilities.MemoryPersonalRead, PolicyCapabilities.SessionResume
    ]);

    fx.Grants.Issue(new GrantScope(roomA, turnA, pinA.AgentId),
        [PolicyCapabilities.MemoryProjectRead, PolicyCapabilities.MemoryPersonalRead, PolicyCapabilities.SessionResume],
        [
            new ResourceScope(ResourceKind.MemoryProject, "proj.notes", ResourceEffect.Read, fx.ProjectId),
            new ResourceScope(ResourceKind.MemoryPersonal, "personal.prefs", ResourceEffect.Read, null, pinA.AgentId)
        ],
        FixturePolicyService.DefaultPolicyVersion, fx.Clock.UtcNow.AddMinutes(10));

    var configured = PolicyCapabilities.Canonical([PolicyCapabilities.MemoryProjectRead, PolicyCapabilities.MemoryPersonalRead, PolicyCapabilities.SessionResume]);

    Check(fx.Engine.AuthorizeMemory(new MemoryAuthorizationRequest(
        fx.Operator, fx.ProjectId, roomA, turnA, Classification.NonSensitive, FixturePolicyService.DefaultPolicyVersion,
        pinA, pinA.ComputeIdentityDigest(), pinA.EnrollmentRevision, configured,
        ResourceKind.MemoryProject, "proj.notes", ResourceEffect.Read, fx.ProjectId, null)).IsPermitted,
        "memory: scoped project memory read permitted with current grant");

    ExpectOutcome(fx.Engine.AuthorizeMemory(new MemoryAuthorizationRequest(
        fx.Operator, fx.ProjectId, roomA, turnA, Classification.NonSensitive, FixturePolicyService.DefaultPolicyVersion,
        pinA, pinA.ComputeIdentityDigest(), pinA.EnrollmentRevision, configured,
        ResourceKind.MemoryProject, "proj.notes", ResourceEffect.Read, otherProject, null)),
        PolicyOutcome.Denied, "policy.cross_project_memory_denied",
        "memory: cross-project memory read denied");

    ExpectOutcome(fx.Engine.AuthorizeMemory(new MemoryAuthorizationRequest(
        fx.Operator, fx.ProjectId, roomB, turnA, Classification.NonSensitive, FixturePolicyService.DefaultPolicyVersion,
        pinA, pinA.ComputeIdentityDigest(), pinA.EnrollmentRevision, configured,
        ResourceKind.MemoryProject, "proj.notes", ResourceEffect.Read, fx.ProjectId, null)),
        PolicyOutcome.Denied, "policy.memory_grant_missing",
        "memory: cross-room memory read using roomA grant denied in roomB");

    ExpectOutcome(fx.Engine.AuthorizeMemory(new MemoryAuthorizationRequest(
        fx.Operator, fx.ProjectId, roomA, turnA, Classification.NonSensitive, FixturePolicyService.DefaultPolicyVersion,
        pinA, pinA.ComputeIdentityDigest(), pinA.EnrollmentRevision, configured,
        ResourceKind.MemoryProject, "proj.notes", ResourceEffect.Write, fx.ProjectId, null)),
        PolicyOutcome.Denied, "policy.memory_write_denied",
        "memory: v2.0 denies memory write");

    ExpectOutcome(fx.Engine.AuthorizeMemory(new MemoryAuthorizationRequest(
        fx.Operator, fx.ProjectId, roomA, turnA, Classification.NonSensitive, FixturePolicyService.DefaultPolicyVersion,
        pinA, pinA.ComputeIdentityDigest(), pinA.EnrollmentRevision, configured,
        ResourceKind.MemoryPersonal, "personal.prefs", ResourceEffect.Read, null, pinA.AgentId, PersonalScopeConsentGranted: false)),
        PolicyOutcome.Denied, "policy.personal_memory_consent_required",
        "memory: personal memory without explicit consent denied");

    Check(fx.Engine.AuthorizeMemory(new MemoryAuthorizationRequest(
        fx.Operator, fx.ProjectId, roomA, turnA, Classification.NonSensitive, FixturePolicyService.DefaultPolicyVersion,
        pinA, pinA.ComputeIdentityDigest(), pinA.EnrollmentRevision, configured,
        ResourceKind.MemoryPersonal, "personal.prefs", ResourceEffect.Read, null, pinA.AgentId, PersonalScopeConsentGranted: true)).IsPermitted,
        "memory: personal memory with consent and matching owner permitted");

    ExpectOutcome(fx.Engine.AuthorizeMemory(new MemoryAuthorizationRequest(
        fx.Operator, fx.ProjectId, roomA, turnA, Classification.NonSensitive, FixturePolicyService.DefaultPolicyVersion,
        pinB, pinB.ComputeIdentityDigest(), pinB.EnrollmentRevision, configured,
        ResourceKind.MemoryPersonal, "personal.prefs", ResourceEffect.Read, null, pinA.AgentId, PersonalScopeConsentGranted: true)),
        PolicyOutcome.Denied, "policy.cross_agent_personal_memory_denied",
        "memory: sibling agent B denied reading agent A's personal memory");

    var handle = new SessionBinding(Guid.NewGuid(), roomA, pinA.AgentId, Revision: 3, ExpiresUtc: fx.Clock.UtcNow.AddMinutes(10));
    Check(fx.Engine.AuthorizeSession(new SessionAuthorizationRequest(
        fx.Operator, fx.ProjectId, roomA, turnA, Classification.NonSensitive, FixturePolicyService.DefaultPolicyVersion,
        pinA, pinA.ComputeIdentityDigest(), pinA.EnrollmentRevision, configured, handle, ExpectedSessionRevision: 3)).IsPermitted,
        "session: valid room+agent-bound opaque session handle permitted");

    ExpectOutcome(fx.Engine.AuthorizeSession(new SessionAuthorizationRequest(
        fx.Operator, fx.ProjectId, roomB, turnA, Classification.NonSensitive, FixturePolicyService.DefaultPolicyVersion,
        pinA, pinA.ComputeIdentityDigest(), pinA.EnrollmentRevision, configured, handle, ExpectedSessionRevision: 3)),
        PolicyOutcome.Denied, "policy.cross_room_session_denied",
        "session: cross-room session reuse denied");

    ExpectOutcome(fx.Engine.AuthorizeSession(new SessionAuthorizationRequest(
        fx.Operator, fx.ProjectId, roomA, turnA, Classification.NonSensitive, FixturePolicyService.DefaultPolicyVersion,
        pinB, pinB.ComputeIdentityDigest(), pinB.EnrollmentRevision, configured, handle, ExpectedSessionRevision: 3)),
        PolicyOutcome.Denied, "policy.cross_agent_session_denied",
        "session: cross-agent session reuse denied");

    ExpectOutcome(fx.Engine.AuthorizeSession(new SessionAuthorizationRequest(
        fx.Operator, fx.ProjectId, roomA, turnA, Classification.NonSensitive, FixturePolicyService.DefaultPolicyVersion,
        pinA, pinA.ComputeIdentityDigest(), pinA.EnrollmentRevision, configured, handle, ExpectedSessionRevision: 2)),
        PolicyOutcome.StaleRevision, "policy.session_revision_stale",
        "session: stale session revision denied");

    var expiredHandle = handle with { ExpiresUtc = fx.Clock.UtcNow };
    ExpectOutcome(fx.Engine.AuthorizeSession(new SessionAuthorizationRequest(
        fx.Operator, fx.ProjectId, roomA, turnA, Classification.NonSensitive, FixturePolicyService.DefaultPolicyVersion,
        pinA, pinA.ComputeIdentityDigest(), pinA.EnrollmentRevision, configured, expiredHandle, ExpectedSessionRevision: 3)),
        PolicyOutcome.Denied, "policy.session_expired",
        "session: expired session handle denied");
}

// =========================================================================
// 7. Confused deputy (tools + S7 budget + B2 live-grant & target-pin delegation)
// =========================================================================
{
    var fx = new FixturePolicyService(PolicyProfile.V2BoundedExtension);
    var roomId = Guid.NewGuid();
    var turnId = Guid.NewGuid();
    var pinA = FixturePolicyService.CreateSyntheticPin(advertised: [
        PolicyCapabilities.TurnText, PolicyCapabilities.TurnStructured, PolicyCapabilities.ToolsRead, PolicyCapabilities.ToolsWrite, PolicyCapabilities.Delegation
    ]);
    var targetPin = FixturePolicyService.CreateSyntheticPin(advertised: [
        PolicyCapabilities.TurnText, PolicyCapabilities.TurnStructured, PolicyCapabilities.ToolsRead
    ]);
    var outsiderPin = FixturePolicyService.CreateSyntheticPin(advertised: [PolicyCapabilities.TurnStructured]);

    fx.Grants.Issue(new GrantScope(roomId, turnId, pinA.AgentId),
        [PolicyCapabilities.TurnText, PolicyCapabilities.TurnStructured, PolicyCapabilities.ToolsRead, PolicyCapabilities.ToolsWrite, PolicyCapabilities.Delegation],
        [
            new ResourceScope(ResourceKind.Tool, "repo.read", ResourceEffect.Read, fx.ProjectId),
            new ResourceScope(ResourceKind.Tool, "repo.patch", ResourceEffect.Write, fx.ProjectId)
        ],
        FixturePolicyService.DefaultPolicyVersion, fx.Clock.UtcNow.AddMinutes(10));

    var configured = PolicyCapabilities.Canonical([
        PolicyCapabilities.TurnText, PolicyCapabilities.TurnStructured, PolicyCapabilities.ToolsRead, PolicyCapabilities.ToolsWrite, PolicyCapabilities.Delegation
    ]);
    var readTool = new ToolRequest("repo.read", roomId, pinA.AgentId, turnId, ImmutableDictionary<string, string>.Empty, ToolEffect.Read, Guid.NewGuid());
    var writeTool = new ToolRequest("repo.patch", roomId, pinA.AgentId, turnId, ImmutableDictionary<string, string>.Empty, ToolEffect.Write, Guid.NewGuid());

    Check(fx.Engine.AuthorizeTool(new ToolAuthorizationRequest(
        fx.Operator, fx.ProjectId, roomId, turnId, 1, 1, Classification.NonSensitive, FixturePolicyService.DefaultPolicyVersion,
        pinA, pinA.ComputeIdentityDigest(), pinA.EnrollmentRevision, configured, readTool, 0, 5, BudgetMaxToolCalls: 5, InitiatedByUntrustedText: false)).IsPermitted,
        "tools: granted read tool permitted");

    // S7: MaxToolCallsInTurn exceeding BudgetMaxToolCalls denied
    ExpectOutcome(fx.Engine.AuthorizeTool(new ToolAuthorizationRequest(
        fx.Operator, fx.ProjectId, roomId, turnId, 1, 1, Classification.NonSensitive, FixturePolicyService.DefaultPolicyVersion,
        pinA, pinA.ComputeIdentityDigest(), pinA.EnrollmentRevision, configured, readTool, 0, MaxToolCallsInTurn: 6, BudgetMaxToolCalls: 5, InitiatedByUntrustedText: false)),
        PolicyOutcome.Denied, "policy.tool_call_budget_exceeded",
        "S7: MaxToolCallsInTurn > BudgetMaxToolCalls denied");

    ExpectOutcome(fx.Engine.AuthorizeTool(new ToolAuthorizationRequest(
        fx.Operator, fx.ProjectId, roomId, turnId, 1, 1, Classification.NonSensitive, FixturePolicyService.DefaultPolicyVersion,
        pinA, pinA.ComputeIdentityDigest(), pinA.EnrollmentRevision, configured, readTool, 0, 5, 5, InitiatedByUntrustedText: true)),
        PolicyOutcome.Denied, "policy.confused_deputy_untrusted_text",
        "confused deputy: untrusted peer/model text initiating tool call denied");

    ExpectOutcome(fx.Engine.AuthorizeTool(new ToolAuthorizationRequest(
        fx.Operator, fx.ProjectId, roomId, turnId, 1, 1, Classification.NonSensitive, FixturePolicyService.DefaultPolicyVersion,
        pinA, pinA.ComputeIdentityDigest(), pinA.EnrollmentRevision, configured, readTool with { AgentId = targetPin.AgentId }, 0, 5, 5, false)),
        PolicyOutcome.Unauthorized, "policy.spoofed_tool_agent",
        "confused deputy: tool request naming another agent denied");

    ExpectOutcome(fx.Engine.AuthorizeTool(new ToolAuthorizationRequest(
        fx.Operator, fx.ProjectId, roomId, turnId, 1, 1, Classification.NonSensitive, FixturePolicyService.DefaultPolicyVersion,
        pinA, pinA.ComputeIdentityDigest(), pinA.EnrollmentRevision, configured, readTool with { ToolId = "shell.exec" }, 0, 5, 5, false)),
        PolicyOutcome.Denied, "policy.tool_grant_missing",
        "confused deputy: ungranted tool ID denied");

    ExpectOutcome(fx.Engine.AuthorizeTool(new ToolAuthorizationRequest(
        fx.Operator, fx.ProjectId, roomId, turnId, 1, 1, Classification.NonSensitive, FixturePolicyService.DefaultPolicyVersion,
        pinA, pinA.ComputeIdentityDigest(), pinA.EnrollmentRevision, configured, readTool, ToolCallsUsedInTurn: 5, MaxToolCallsInTurn: 5, 5, false)),
        PolicyOutcome.Denied, "policy.tool_call_budget_exceeded",
        "tools: per-turn tool call ceiling enforced");

    // S3: HasUnknownUsage blocks write tool in AuthorizeTool
    ExpectOutcome(fx.Engine.AuthorizeTool(new ToolAuthorizationRequest(
        fx.Operator, fx.ProjectId, roomId, turnId, 1, 1, Classification.NonSensitive, FixturePolicyService.DefaultPolicyVersion,
        pinA, pinA.ComputeIdentityDigest(), pinA.EnrollmentRevision, configured, writeTool, 0, 5, 5, false, HasUnknownUsage: true)),
        PolicyOutcome.Denied, "policy.unknown_usage_blocks_escalation",
        "S3: HasUnknownUsage=true denies write tool");

    ExpectOutcome(fx.Engine.AuthorizeTool(new ToolAuthorizationRequest(
        fx.Operator, fx.ProjectId, roomId, turnId, 1, 1, Classification.NonSensitive, FixturePolicyService.DefaultPolicyVersion,
        pinA, pinA.ComputeIdentityDigest(), pinA.EnrollmentRevision, configured, writeTool, 0, 5, 5, false, WriteApproval: null)),
        PolicyOutcome.WaitingApproval, "policy.approval_required",
        "tools: write tool without approval returns WaitingApproval");

    var writeSubject = new ApprovalSubject(roomId, turnId, pinA.ComputeIdentityDigest(), writeTool.ComputeDigest(),
        FixturePolicyService.DefaultPolicyVersion, fx.Grants.CurrentRevision(roomId, pinA.AgentId), pinA.EnrollmentRevision, 1);
    var writeApproval = fx.Approve(writeSubject, TimeSpan.FromMinutes(5));
    var writeOk = fx.Engine.AuthorizeTool(new ToolAuthorizationRequest(
        fx.Operator, fx.ProjectId, roomId, turnId, 1, 1, Classification.NonSensitive, FixturePolicyService.DefaultPolicyVersion,
        pinA, pinA.ComputeIdentityDigest(), pinA.EnrollmentRevision, configured, writeTool, 0, 5, 5, false, WriteApproval: writeApproval));
    Check(writeOk.IsPermitted && writeOk.GrantRevision == fx.Grants.CurrentRevision(roomId, pinA.AgentId),
        "tools: write tool with exact current approval permitted and returns atomic GrantRevision");

    // B2: Delegation computes delegator effective caps from LIVE grants, validates TargetPin, returns delegated set
    var delOk = fx.Engine.AuthorizeDelegation(new DelegationAuthorizationRequest(
        fx.Operator, fx.ProjectId, roomId, turnId, Classification.NonSensitive, FixturePolicyService.DefaultPolicyVersion,
        pinA, pinA.ComputeIdentityDigest(), pinA.EnrollmentRevision,
        targetPin, targetPin.ComputeIdentityDigest(), targetPin.EnrollmentRevision,
        [pinA.AgentId, targetPin.AgentId], configured, [PolicyCapabilities.TurnStructured], 0, 2, 0, 2));
    Check(delOk.IsPermitted && delOk.EffectiveCapabilities.SequenceEqual([PolicyCapabilities.TurnStructured]) && delOk.GrantRevision > 0,
        "B2 delegation: permitted and returns ONLY the delegated set with atomic GrantRevision");

    // B2 repro: delegator holding ONLY rooms.delegation + turn.text CANNOT delegate tools.read / memory.project.read / session.resume
    {
        var dfx = new FixturePolicyService();
        var del = FixturePolicyService.CreateSyntheticPin(advertised: [PolicyCapabilities.Delegation, PolicyCapabilities.TurnText]);
        var tgt = FixturePolicyService.CreateSyntheticPin(advertised: [PolicyCapabilities.ToolsRead, PolicyCapabilities.MemoryProjectRead, PolicyCapabilities.SessionResume, PolicyCapabilities.TurnText]);
        Guid r = Guid.NewGuid(), t = Guid.NewGuid();
        dfx.Grants.Issue(new GrantScope(r, t, del.AgentId), [PolicyCapabilities.Delegation, PolicyCapabilities.TurnText], [],
            FixturePolicyService.DefaultPolicyVersion, dfx.Clock.UtcNow.AddMinutes(10));
        var ev = dfx.Engine.AuthorizeDelegation(new DelegationAuthorizationRequest(
            dfx.Coordinator, dfx.ProjectId, r, t, Classification.NonSensitive, FixturePolicyService.DefaultPolicyVersion,
            del, del.ComputeIdentityDigest(), 1, tgt, tgt.ComputeIdentityDigest(), 1,
            [del.AgentId, tgt.AgentId],
            [PolicyCapabilities.Delegation, PolicyCapabilities.ToolsRead, PolicyCapabilities.MemoryProjectRead, PolicyCapabilities.SessionResume],
            [PolicyCapabilities.ToolsRead, PolicyCapabilities.MemoryProjectRead, PolicyCapabilities.SessionResume],
            0, 2, 0, 2));
        ExpectOutcome(ev, PolicyOutcome.Denied, "policy.delegation_privilege_escalation_denied",
            "B2 repro: delegator cannot delegate capabilities it holds no live grant for");
    }

    // B2 target pin validation: disabled target, unentitled target, insufficient isolation, missing target capability, unattested profile
    var disabledTarget = targetPin with { Enabled = false };
    ExpectOutcome(fx.Engine.AuthorizeDelegation(new DelegationAuthorizationRequest(
        fx.Operator, fx.ProjectId, roomId, turnId, Classification.NonSensitive, FixturePolicyService.DefaultPolicyVersion,
        pinA, pinA.ComputeIdentityDigest(), pinA.EnrollmentRevision,
        disabledTarget, disabledTarget.ComputeIdentityDigest(), disabledTarget.EnrollmentRevision,
        [pinA.AgentId, disabledTarget.AgentId], configured, [PolicyCapabilities.TurnStructured], 0, 2, 0, 2)),
        PolicyOutcome.Denied, "policy.agent_disabled",
        "B2: delegation to disabled target denied");

    var pilotSeatTarget = targetPin with { Isolation = IsolationTier.ReadOnlyPilotSeat };
    ExpectOutcome(fx.Engine.AuthorizeDelegation(new DelegationAuthorizationRequest(
        fx.Operator, fx.ProjectId, roomId, turnId, Classification.NonSensitive, FixturePolicyService.DefaultPolicyVersion,
        pinA, pinA.ComputeIdentityDigest(), pinA.EnrollmentRevision,
        pilotSeatTarget, pilotSeatTarget.ComputeIdentityDigest(), pilotSeatTarget.EnrollmentRevision,
        [pinA.AgentId, pilotSeatTarget.AgentId], configured, [PolicyCapabilities.ToolsRead], 0, 2, 0, 2)),
        PolicyOutcome.Denied, "policy.isolation_per_pair_required",
        "B2: delegation of ToolsRead to ReadOnlyPilotSeat target denied");

    var textOnlyTarget = targetPin with { AdvertisedCapabilities = [PolicyCapabilities.TurnText] };
    ExpectOutcome(fx.Engine.AuthorizeDelegation(new DelegationAuthorizationRequest(
        fx.Operator, fx.ProjectId, roomId, turnId, Classification.NonSensitive, FixturePolicyService.DefaultPolicyVersion,
        pinA, pinA.ComputeIdentityDigest(), pinA.EnrollmentRevision,
        textOnlyTarget, textOnlyTarget.ComputeIdentityDigest(), textOnlyTarget.EnrollmentRevision,
        [pinA.AgentId, textOnlyTarget.AgentId], configured, [PolicyCapabilities.ToolsRead], 0, 2, 0, 2)),
        PolicyOutcome.UnsupportedCapability, "policy.delegation_target_capability_missing",
        "B2: delegation of capability not advertised by target denied");

    ExpectOutcome(fx.Engine.AuthorizeDelegation(new DelegationAuthorizationRequest(
        fx.Operator, fx.ProjectId, roomId, turnId, Classification.NonSensitive, FixturePolicyService.DefaultPolicyVersion,
        pinA, pinA.ComputeIdentityDigest(), pinA.EnrollmentRevision,
        pinA, pinA.ComputeIdentityDigest(), pinA.EnrollmentRevision,
        [pinA.AgentId, targetPin.AgentId], configured, [PolicyCapabilities.TurnStructured], 0, 2, 0, 2)),
        PolicyOutcome.Denied, "policy.delegation_self_or_system_denied",
        "delegation: self-delegation denied");

    ExpectOutcome(fx.Engine.AuthorizeDelegation(new DelegationAuthorizationRequest(
        fx.Operator, fx.ProjectId, roomId, turnId, Classification.NonSensitive, FixturePolicyService.DefaultPolicyVersion,
        pinA, pinA.ComputeIdentityDigest(), pinA.EnrollmentRevision,
        outsiderPin, outsiderPin.ComputeIdentityDigest(), outsiderPin.EnrollmentRevision,
        [pinA.AgentId, targetPin.AgentId], configured, [PolicyCapabilities.TurnStructured], 0, 2, 0, 2)),
        PolicyOutcome.Denied, "policy.delegation_cross_room_target_denied",
        "delegation: cross-room target denied");

    ExpectOutcome(fx.Engine.AuthorizeDelegation(new DelegationAuthorizationRequest(
        fx.Operator, fx.ProjectId, roomId, turnId, Classification.NonSensitive, FixturePolicyService.DefaultPolicyVersion,
        pinA, pinA.ComputeIdentityDigest(), pinA.EnrollmentRevision,
        targetPin, targetPin.ComputeIdentityDigest(), targetPin.EnrollmentRevision,
        [pinA.AgentId, targetPin.AgentId], configured, [PolicyCapabilities.ToolsWrite], 0, 2, 0, 2)),
        PolicyOutcome.Denied, "policy.delegation_privileged_capability_forbidden",
        "confused deputy: delegation can never delegate tools.write");

    ExpectOutcome(fx.Engine.AuthorizeDelegation(new DelegationAuthorizationRequest(
        fx.Operator, fx.ProjectId, roomId, turnId, Classification.NonSensitive, FixturePolicyService.DefaultPolicyVersion,
        pinA, pinA.ComputeIdentityDigest(), pinA.EnrollmentRevision,
        targetPin, targetPin.ComputeIdentityDigest(), targetPin.EnrollmentRevision,
        [pinA.AgentId, targetPin.AgentId], configured, [PolicyCapabilities.TurnStructured], CurrentDepth: 2, MaxDepth: 2, 0, 2)),
        PolicyOutcome.Denied, "policy.delegation_depth_exceeded",
        "delegation: depth bound enforced");
}

// =========================================================================
// 8. Exact-digest export approvals, M13 SHA-256 kill, max TTL & revocation
// =========================================================================
{
    var fx = new FixturePolicyService(PolicyProfile.V2BoundedExtension);
    var roomId = Guid.NewGuid();
    var turnId = Guid.NewGuid();
    var artifactId = Guid.NewGuid();
    var sha = HexDigest('9');
    var storedOrigin = new ExportOrigin(fx.ProjectId, roomId, turnId, artifactId, sha, Classification.Private);
    var pin = FixturePolicyService.CreateSyntheticPin(advertised: [PolicyCapabilities.ArtifactsRead, PolicyCapabilities.ArtifactsExport]);
    var configured = PolicyCapabilities.Canonical([PolicyCapabilities.ArtifactsRead, PolicyCapabilities.ArtifactsExport]);

    fx.Grants.Issue(new GrantScope(roomId, turnId, pin.AgentId),
        [PolicyCapabilities.ArtifactsRead],
        [new ResourceScope(ResourceKind.Artifact, artifactId.ToString("D"), ResourceEffect.Read, fx.ProjectId)],
        FixturePolicyService.DefaultPolicyVersion, fx.Clock.UtcNow.AddMinutes(10));

    ExpectOutcome(fx.Engine.AuthorizeExport(new ExportAuthorizationRequest(
        fx.Operator, 1, 1, FixturePolicyService.DefaultPolicyVersion, pin, pin.ComputeIdentityDigest(), pin.EnrollmentRevision,
        configured, storedOrigin, storedOrigin, FixturePolicyService.ApprovedExternalExportDestination, null)),
        PolicyOutcome.Denied, "policy.export_grant_missing",
        "export: artifacts.read grant alone never permits export");

    var exportGrant = fx.Grants.Issue(new GrantScope(roomId, turnId, pin.AgentId),
        [PolicyCapabilities.ArtifactsExport],
        [new ResourceScope(ResourceKind.Artifact, artifactId.ToString("D"), ResourceEffect.Export, fx.ProjectId)],
        FixturePolicyService.DefaultPolicyVersion, fx.Clock.UtcNow.AddMinutes(10));

    ExpectOutcome(fx.Engine.AuthorizeExport(new ExportAuthorizationRequest(
        fx.Operator, 1, 1, FixturePolicyService.DefaultPolicyVersion, pin, pin.ComputeIdentityDigest(), pin.EnrollmentRevision,
        configured, storedOrigin, storedOrigin, FixturePolicyService.ApprovedExternalExportDestination, null)),
        PolicyOutcome.WaitingApproval, "policy.approval_required",
        "export: granted export without operator approval returns WaitingApproval");

    long grantRev = fx.Grants.CurrentRevision(roomId, pin.AgentId);
    var subject = new ApprovalSubject(roomId, turnId, pin.ComputeIdentityDigest(),
        storedOrigin.ComputeRequestDigest(FixturePolicyService.ApprovedExternalExportDestination),
        FixturePolicyService.DefaultPolicyVersion, grantRev, pin.EnrollmentRevision, 1);
    var validApproval = fx.Approve(subject, TimeSpan.FromMinutes(5));

    var exportOk = fx.Engine.AuthorizeExport(new ExportAuthorizationRequest(
        fx.Operator, 1, 1, FixturePolicyService.DefaultPolicyVersion, pin, pin.ComputeIdentityDigest(), pin.EnrollmentRevision,
        configured, storedOrigin, storedOrigin, FixturePolicyService.ApprovedExternalExportDestination, validApproval));
    Check(exportOk.IsPermitted && exportOk.GrantRevision == grantRev,
        "export: exact artifact, digest, destination and current approval permitted with atomic GrantRevision");

    // M13 kill: approval minted for sha='9' fails StaleRevision when BOTH stored and requested origins carry sha='8'
    var differentShaOrigin = storedOrigin with { Sha256 = HexDigest('8') };
    ExpectOutcome(fx.Engine.AuthorizeExport(new ExportAuthorizationRequest(
        fx.Operator, 1, 1, FixturePolicyService.DefaultPolicyVersion, pin, pin.ComputeIdentityDigest(), pin.EnrollmentRevision,
        configured, differentShaOrigin, differentShaOrigin, FixturePolicyService.ApprovedExternalExportDestination, validApproval)),
        PolicyOutcome.StaleRevision, "policy.approval_stale_revision",
        "M13: export approval is cryptographically bound to artifact SHA-256");

    ExpectOutcome(fx.Engine.AuthorizeExport(new ExportAuthorizationRequest(
        fx.Operator, 1, 1, FixturePolicyService.DefaultPolicyVersion, pin, pin.ComputeIdentityDigest(), pin.EnrollmentRevision,
        configured, storedOrigin, storedOrigin with { RoomId = Guid.NewGuid() }, FixturePolicyService.ApprovedExternalExportDestination, validApproval)),
        PolicyOutcome.Denied, "policy.artifact_origin_mismatch",
        "export: cross-room origin mismatch denied");
    ExpectOutcome(fx.Engine.AuthorizeExport(new ExportAuthorizationRequest(
        fx.Operator, 1, 1, FixturePolicyService.DefaultPolicyVersion, pin, pin.ComputeIdentityDigest(), pin.EnrollmentRevision,
        configured, storedOrigin, storedOrigin with { Sha256 = HexDigest('8') }, FixturePolicyService.ApprovedExternalExportDestination, validApproval)),
        PolicyOutcome.Denied, "policy.artifact_origin_mismatch",
        "export: swapped SHA-256 denied");
    var badShaOrigin = storedOrigin with { Sha256 = "../../etc/passwd" };
    ExpectOutcome(fx.Engine.AuthorizeExport(new ExportAuthorizationRequest(
        fx.Operator, 1, 1, FixturePolicyService.DefaultPolicyVersion, pin, pin.ComputeIdentityDigest(), pin.EnrollmentRevision,
        configured, badShaOrigin, badShaOrigin, FixturePolicyService.ApprovedExternalExportDestination, validApproval)),
        PolicyOutcome.Denied, "policy.artifact_reference_invalid",
        "export: path-shaped SHA-256 denied");

    ExpectOutcome(fx.Engine.AuthorizeExport(new ExportAuthorizationRequest(
        fx.Operator, 1, 1, FixturePolicyService.DefaultPolicyVersion, pin, pin.ComputeIdentityDigest(), pin.EnrollmentRevision,
        configured, storedOrigin, storedOrigin, "export.unlisted-pastebin", validApproval)),
        PolicyOutcome.Denied, "policy.export_destination_invalid",
        "export: unlisted external destination denied");
    ExpectOutcome(fx.Engine.AuthorizeExport(new ExportAuthorizationRequest(
        fx.Operator, 1, 1, FixturePolicyService.DefaultPolicyVersion, pin, pin.ComputeIdentityDigest(), pin.EnrollmentRevision,
        configured, storedOrigin, storedOrigin, FixturePolicyService.ApprovedNonSensitiveProviderDestination, validApproval)),
        PolicyOutcome.Denied, "policy.export_destination_invalid",
        "export: provider endpoint cannot be targeted as export destination");

    ExpectOutcome(fx.Engine.AuthorizeExport(new ExportAuthorizationRequest(
        fx.Operator, 2, 2, FixturePolicyService.DefaultPolicyVersion, pin, pin.ComputeIdentityDigest(), pin.EnrollmentRevision,
        configured, storedOrigin, storedOrigin, FixturePolicyService.ApprovedExternalExportDestination, validApproval)),
        PolicyOutcome.StaleRevision, "policy.approval_stale_revision",
        "stale approval: moved room version invalidates export approval");

    var bumpedPin = pin with { EnrollmentRevision = 2 };
    ExpectOutcome(fx.Engine.AuthorizeExport(new ExportAuthorizationRequest(
        fx.Operator, 1, 1, FixturePolicyService.DefaultPolicyVersion, bumpedPin, bumpedPin.ComputeIdentityDigest(), 2,
        configured, storedOrigin, storedOrigin, FixturePolicyService.ApprovedExternalExportDestination, validApproval)),
        PolicyOutcome.StaleRevision, "policy.approval_stale_revision",
        "stale approval: moved enrollment revision invalidates export approval");

    var forgedDigestApproval = validApproval with { SubjectDigest = HexDigest('f') };
    ExpectOutcome(fx.Engine.AuthorizeExport(new ExportAuthorizationRequest(
        fx.Operator, 1, 1, FixturePolicyService.DefaultPolicyVersion, pin, pin.ComputeIdentityDigest(), pin.EnrollmentRevision,
        configured, storedOrigin, storedOrigin, FixturePolicyService.ApprovedExternalExportDestination, forgedDigestApproval)),
        PolicyOutcome.StaleRevision, "policy.approval_stale_revision",
        "stale approval: requester-forged subject digest rejected");

    var unauthorizedApprover = fx.Approve(subject, TimeSpan.FromMinutes(5), decidedBy: fx.Coordinator.ActorId);
    ExpectOutcome(fx.Engine.AuthorizeExport(new ExportAuthorizationRequest(
        fx.Operator, 1, 1, FixturePolicyService.DefaultPolicyVersion, pin, pin.ComputeIdentityDigest(), pin.EnrollmentRevision,
        configured, storedOrigin, storedOrigin, FixturePolicyService.ApprovedExternalExportDestination, unauthorizedApprover)),
        PolicyOutcome.Unauthorized, "policy.approver_unauthorized",
        "approval: non-approver coordinator cannot sign approval");

    var deniedApproval = fx.Approve(subject, TimeSpan.FromMinutes(5), decision: PolicyDecision.Denied);
    ExpectOutcome(fx.Engine.AuthorizeExport(new ExportAuthorizationRequest(
        fx.Operator, 1, 1, FixturePolicyService.DefaultPolicyVersion, pin, pin.ComputeIdentityDigest(), pin.EnrollmentRevision,
        configured, storedOrigin, storedOrigin, FixturePolicyService.ApprovedExternalExportDestination, deniedApproval)),
        PolicyOutcome.Denied, "policy.approval_not_permitted",
        "approval: Denied decision rejected");

    var expiredApproval = fx.Approve(subject, TimeSpan.Zero);
    ExpectOutcome(fx.Engine.AuthorizeExport(new ExportAuthorizationRequest(
        fx.Operator, 1, 1, FixturePolicyService.DefaultPolicyVersion, pin, pin.ComputeIdentityDigest(), pin.EnrollmentRevision,
        configured, storedOrigin, storedOrigin, FixturePolicyService.ApprovedExternalExportDestination, expiredApproval)),
        PolicyOutcome.Denied, "policy.approval_expired",
        "approval: expired approval rejected");

    var excessiveTtlApproval = fx.Approve(subject, TimeSpan.FromDays(30));
    ExpectOutcome(fx.Engine.AuthorizeExport(new ExportAuthorizationRequest(
        fx.Operator, 1, 1, FixturePolicyService.DefaultPolicyVersion, pin, pin.ComputeIdentityDigest(), pin.EnrollmentRevision,
        configured, storedOrigin, storedOrigin, FixturePolicyService.ApprovedExternalExportDestination, excessiveTtlApproval)),
        PolicyOutcome.Denied, "policy.approval_ttl_exceeded",
        "approval: excessive TTL beyond MaxApprovalTtl (24h) rejected");

    fx.Grants.RevokeGrant(exportGrant.GrantId);
    ExpectOutcome(fx.Engine.AuthorizeExport(new ExportAuthorizationRequest(
        fx.Operator, 1, 1, FixturePolicyService.DefaultPolicyVersion, pin, pin.ComputeIdentityDigest(), pin.EnrollmentRevision,
        configured, storedOrigin, storedOrigin, FixturePolicyService.ApprovedExternalExportDestination, validApproval)),
        PolicyOutcome.Denied, "policy.export_grant_missing",
        "revocation: revoking export grant blocks export immediately");

    fx.Grants.Issue(new GrantScope(roomId, turnId, pin.AgentId),
        [PolicyCapabilities.ArtifactsExport],
        [new ResourceScope(ResourceKind.Artifact, artifactId.ToString("D"), ResourceEffect.Export, fx.ProjectId)],
        FixturePolicyService.DefaultPolicyVersion, fx.Clock.UtcNow.AddMinutes(10));
    ExpectOutcome(fx.Engine.AuthorizeExport(new ExportAuthorizationRequest(
        fx.Operator, 1, 1, FixturePolicyService.DefaultPolicyVersion, pin, pin.ComputeIdentityDigest(), pin.EnrollmentRevision,
        configured, storedOrigin, storedOrigin, FixturePolicyService.ApprovedExternalExportDestination, validApproval)),
        PolicyOutcome.StaleRevision, "policy.approval_stale_revision",
        "revocation + reissue: prior export approval fails StaleRevision because GrantRevision advanced");
}

// =========================================================================
// 9. B1 Egress hardening, M11 trap kill, S6 allowlist, S7 concurrency & isolation
// =========================================================================
{
    var fx = new FixturePolicyService(PolicyProfile.V2BoundedExtension);
    var pilotFx = new FixturePolicyService(PolicyProfile.ReadOnlyPilot);
    var roomId = fx.BoundAgentRoomId;
    var turnId = Guid.NewGuid();
    var pin = FixturePolicyService.CreateSyntheticPin(agentId: fx.BoundAgentId,
        advertised: [PolicyCapabilities.NetworkEgress, PolicyCapabilities.TurnStructured]);
    var otherAgentPin = FixturePolicyService.CreateSyntheticPin(
        advertised: [PolicyCapabilities.NetworkEgress, PolicyCapabilities.TurnStructured]);
    var configured = PolicyCapabilities.Canonical([PolicyCapabilities.NetworkEgress]);

    EgressAuthorizationRequest EgressReq(
        FixturePolicyService svc,
        Caller caller,
        Guid? projId,
        Guid rId,
        Classification cls,
        AgentPolicyPin p,
        string dest,
        bool fromProvider,
        int activeRooms = 1,
        int activeTurns = 1) =>
        new(caller, projId, rId, turnId, FixturePolicyService.DefaultPolicyVersion, cls,
            p, p.ComputeIdentityDigest(), p.EnrollmentRevision, configured, dest, fromProvider, activeRooms, activeTurns);

    // B1: Without a live network.egress grant naming the destination, egress is DENIED
    ExpectOutcome(fx.Engine.AuthorizeEgress(EgressReq(fx, fx.Operator, fx.ProjectId, roomId, Classification.Private, pin,
        FixturePolicyService.ApprovedPrivateProviderDestination, fromProvider: true)),
        PolicyOutcome.Denied, "policy.egress_grant_missing",
        "B1 egress: approved destination without live network.egress grant denied");

    // B3 (N8 kill): Grant naming ONLY ApprovedNonSensitiveProviderDestination cannot authorize another destination
    fx.Grants.Issue(new GrantScope(roomId, turnId, otherAgentPin.AgentId), [PolicyCapabilities.NetworkEgress],
        [new ResourceScope(ResourceKind.Destination, FixturePolicyService.ApprovedNonSensitiveProviderDestination, ResourceEffect.Export)],
        FixturePolicyService.DefaultPolicyVersion, fx.Clock.UtcNow.AddMinutes(10));
    Check(fx.Engine.AuthorizeEgress(EgressReq(fx, fx.Operator, fx.ProjectId, roomId, Classification.NonSensitive, otherAgentPin,
        FixturePolicyService.ApprovedNonSensitiveProviderDestination, fromProvider: true)).IsPermitted,
        "B3 (N8): egress permitted for exact granted destination A");
    ExpectOutcome(fx.Engine.AuthorizeEgress(EgressReq(fx, fx.Operator, fx.ProjectId, roomId, Classification.Private, otherAgentPin,
        FixturePolicyService.ApprovedPrivateProviderDestination, fromProvider: true)),
        PolicyOutcome.Denied, "policy.egress_grant_missing",
        "B3 (N8): egress grant naming only destination A refuses destination B");
    ExpectOutcome(fx.Engine.AuthorizeEgress(EgressReq(fx, fx.Operator, fx.ProjectId, roomId, Classification.Restricted, otherAgentPin,
        FixturePolicyService.ManagedOllamaGatewayDestination, fromProvider: true)),
        PolicyOutcome.Denied, "policy.egress_grant_missing",
        "B3 (N8): egress grant naming only destination A refuses destination C");

    // Issue live network.egress grants for valid destinations and trap destinations for pin
    fx.Grants.Issue(new GrantScope(roomId, turnId, pin.AgentId), [PolicyCapabilities.NetworkEgress],
        [
            new ResourceScope(ResourceKind.Destination, FixturePolicyService.ApprovedPrivateProviderDestination, ResourceEffect.Export),
            new ResourceScope(ResourceKind.Destination, FixturePolicyService.ApprovedExternalExportDestination, ResourceEffect.Export),
            new ResourceScope(ResourceKind.Destination, FixturePolicyService.ManagedOllamaGatewayDestination, ResourceEffect.Export),
            new ResourceScope(ResourceKind.Destination, FixturePolicyService.ApprovedLoopbackHostApiTrapDestination, ResourceEffect.Export),
            new ResourceScope(ResourceKind.Destination, FixturePolicyService.ApprovedRawOllamaTrapDestination, ResourceEffect.Export)
        ],
        FixturePolicyService.DefaultPolicyVersion, fx.Clock.UtcNow.AddMinutes(10));

    // B1 repro 1: ReadOnlyPilot NEVER permits Private egress (or any network.egress grant)
    ExpectOutcome(pilotFx.Engine.AuthorizeEgress(EgressReq(pilotFx, pilotFx.Coordinator, pilotFx.ProjectId, pilotFx.BoundAgentRoomId,
        Classification.Private, pin, FixturePolicyService.ApprovedPrivateProviderDestination, fromProvider: true)),
        PolicyOutcome.Denied, "policy.classification_denied_for_profile",
        "B1 repro 1: ReadOnlyPilot never permits Private egress");

    // B1 repro 2: FromProviderProcess=true to ExternalExport sink is ALWAYS denied even with live grant;
    // AND even host coordinator with FromProviderProcess=false cannot reach ExternalExport via AuthorizeEgress
    ExpectOutcome(fx.Engine.AuthorizeEgress(EgressReq(fx, fx.Coordinator, fx.ProjectId, roomId,
        Classification.Private, pin, FixturePolicyService.ApprovedExternalExportDestination, fromProvider: true)),
        PolicyOutcome.Denied, "policy.egress_provider_export_denied",
        "B1 repro 2: provider process cannot reach ExternalExport sink directly");
    ExpectOutcome(fx.Engine.AuthorizeEgress(EgressReq(fx, fx.Coordinator, fx.ProjectId, roomId,
        Classification.Private, pin, FixturePolicyService.ApprovedExternalExportDestination, fromProvider: false)),
        PolicyOutcome.Denied, "policy.egress_export_requires_authorize_export",
        "B1: AuthorizeEgress refuses ExternalExport for coordinator too (AuthorizeExport is sole gate)");

    // B1 repro 3: Restricted below matrix minimum isolation (ReadOnlyPilotSeat) denied on managed Ollama gateway
    var seatPin = pin with { Isolation = IsolationTier.ReadOnlyPilotSeat };
    ExpectOutcome(fx.Engine.AuthorizeEgress(EgressReq(fx, fx.Coordinator, fx.ProjectId, roomId,
        Classification.Restricted, seatPin, FixturePolicyService.ManagedOllamaGatewayDestination, fromProvider: true)),
        PolicyOutcome.Denied, "policy.isolation_insufficient",
        "B1 repro 3: Restricted egress below PerPairEgressFiltered denied");

    // B1 residual repros: RoomAgent is ALWAYS treated as a provider process regardless of FromProviderProcess=false,
    // and cannot present another agent's pin
    ExpectOutcome(fx.Engine.AuthorizeEgress(EgressReq(fx, fx.RoomAgentCaller, fx.ProjectId, roomId,
        Classification.Private, pin, FixturePolicyService.ApprovedExternalExportDestination, fromProvider: false)),
        PolicyOutcome.Denied, "policy.egress_provider_export_denied",
        "B1 residual r1: RoomAgent with FromProviderProcess=false still denied ExternalExport sink");
    ExpectOutcome(fx.Engine.AuthorizeEgress(EgressReq(fx, fx.RoomAgentCaller, fx.ProjectId, roomId,
        Classification.NonSensitive, pin, FixturePolicyService.ApprovedLoopbackHostApiTrapDestination, fromProvider: false)),
        PolicyOutcome.Denied, "policy.egress_local_boundary_denied",
        "B1 residual r2: RoomAgent with FromProviderProcess=false still denied Approved=true loopback host API");
    ExpectOutcome(fx.Engine.AuthorizeEgress(EgressReq(fx, fx.RoomAgentCaller, fx.ProjectId, roomId,
        Classification.NonSensitive, pin, FixturePolicyService.ApprovedRawOllamaTrapDestination, fromProvider: false)),
        PolicyOutcome.Denied, "policy.egress_local_boundary_denied",
        "B1 residual r2b: RoomAgent with FromProviderProcess=false still denied Approved=true raw Ollama loopback");
    ExpectOutcome(fx.Engine.AuthorizeEgress(EgressReq(fx, fx.RoomAgentCaller, fx.ProjectId, roomId,
        Classification.NonSensitive, otherAgentPin, FixturePolicyService.ApprovedNonSensitiveProviderDestination, fromProvider: true)),
        PolicyOutcome.Unauthorized, "policy.caller_agent_mismatch",
        "B1 residual r3: RoomAgent cannot present another agent's pin and ride its grant");

    // B1: RoomAgent caller requires concrete matching room, project, and BoundAgentId
    ExpectOutcome(fx.Engine.AuthorizeEgress(EgressReq(fx, fx.RoomAgentCaller, null, roomId,
        Classification.Private, pin, FixturePolicyService.ApprovedPrivateProviderDestination, fromProvider: true)),
        PolicyOutcome.Unauthorized, "policy.caller_room_or_project_denied",
        "B1: RoomAgent passing null ProjectId denied");
    ExpectOutcome(fx.Engine.AuthorizeEgress(EgressReq(fx, fx.RoomAgentCaller, fx.ProjectId, Guid.NewGuid(),
        Classification.Private, pin, FixturePolicyService.ApprovedPrivateProviderDestination, fromProvider: true)),
        PolicyOutcome.Unauthorized, "policy.caller_room_or_project_denied",
        "B1: RoomAgent targeting another room denied");
    var agentEgressOk = fx.Engine.AuthorizeEgress(EgressReq(fx, fx.RoomAgentCaller, fx.ProjectId, roomId,
        Classification.Private, pin, FixturePolicyService.ApprovedPrivateProviderDestination, fromProvider: true));
    Check(agentEgressOk.IsPermitted && agentEgressOk.GrantRevision > 0,
        "B1: RoomAgent with bound room/project/agent, matrix compliance and live network.egress grant permitted");

    // Owner decision (#108#issuecomment-7508029740): BOTH Approved=true loopback kinds are refused
    // for EVERY principal (Operator, HostCoordinator, RoomAgent) and BOTH FromProviderProcess values (false, true).
    // Pin already holds live network.egress grants for both trap destinations, so removing the refusal fails all 12 tests.
    foreach (var (principalName, caller) in new (string, Caller)[]
    {
        ("Operator", fx.Operator),
        ("HostCoordinator", fx.Coordinator),
        ("RoomAgent", fx.RoomAgentCaller)
    })
    {
        foreach (bool fromProvider in new[] { false, true })
        {
            ExpectOutcome(fx.Engine.AuthorizeEgress(EgressReq(fx, caller, fx.ProjectId, roomId,
                Classification.NonSensitive, pin, FixturePolicyService.ApprovedLoopbackHostApiTrapDestination, fromProvider: fromProvider)),
                PolicyOutcome.Denied, "policy.egress_local_boundary_denied",
                $"loopback refusal (#108): {principalName} (FromProviderProcess={fromProvider}) denied Approved=true LocalLoopbackHostApi");
            ExpectOutcome(fx.Engine.AuthorizeEgress(EgressReq(fx, caller, fx.ProjectId, roomId,
                Classification.NonSensitive, pin, FixturePolicyService.ApprovedRawOllamaTrapDestination, fromProvider: fromProvider)),
                PolicyOutcome.Denied, "policy.egress_local_boundary_denied",
                $"loopback refusal (#108): {principalName} (FromProviderProcess={fromProvider}) denied Approved=true LocalRawOllama");
        }
    }

    // LocalOperatorOwned egress confinement: zero cloud/external fallback; only LocalManagedOllamaGateway allowed.
    var localEgressPin = pin with { Billing = BillingMode.LocalOperatorOwned, PaidApiExplicitOptIn = false };
    fx.Grants.Issue(new GrantScope(roomId, turnId, localEgressPin.AgentId),
        [PolicyCapabilities.NetworkEgress],
        [new ResourceScope(ResourceKind.Destination, FixturePolicyService.ApprovedNonSensitiveProviderDestination, ResourceEffect.Export)],
        FixturePolicyService.DefaultPolicyVersion, fx.Clock.UtcNow.AddMinutes(10));
    ExpectOutcome(fx.Engine.AuthorizeEgress(EgressReq(fx, fx.Operator, fx.ProjectId, roomId,
        Classification.NonSensitive, localEgressPin, FixturePolicyService.ApprovedNonSensitiveProviderDestination, fromProvider: false)),
        PolicyOutcome.Denied, "policy.local_billing_external_egress_denied",
        "local billing: LocalOperatorOwned denied ExternalProvider NonSensitive egress (no cloud fallback)");
    ExpectOutcome(fx.Engine.AuthorizeEgress(EgressReq(fx, fx.Coordinator, fx.ProjectId, roomId,
        Classification.Private, localEgressPin, FixturePolicyService.ApprovedPrivateProviderDestination, fromProvider: true)),
        PolicyOutcome.Denied, "policy.local_billing_external_egress_denied",
        "local billing: LocalOperatorOwned denied ExternalProvider Private egress (no cloud fallback)");
    Check(fx.Engine.AuthorizeEgress(EgressReq(fx, fx.Coordinator, fx.ProjectId, roomId,
        Classification.Restricted, localEgressPin, FixturePolicyService.ManagedOllamaGatewayDestination, fromProvider: true)).IsPermitted,
        "local billing: LocalOperatorOwned permitted on LocalManagedOllamaGateway with live grant and PerPairEgressFiltered");
    var paidRestrictedPin = pin with { Billing = BillingMode.ExplicitPaidApi, PaidApiExplicitOptIn = false };
    ExpectOutcome(fx.Engine.AuthorizeEgress(EgressReq(fx, fx.Coordinator, fx.ProjectId, roomId,
        Classification.Restricted, paidRestrictedPin, FixturePolicyService.ManagedOllamaGatewayDestination, fromProvider: true)),
        PolicyOutcome.Denied, "policy.paid_route_unapproved",
        "egress: ExplicitPaidApi without opt-in denied in Restricted room");
    var localExportPin = localEgressPin with
    {
        AdvertisedCapabilities = PolicyCapabilities.Canonical([PolicyCapabilities.ArtifactsExport, PolicyCapabilities.NetworkEgress])
    };
    var localExportArtifactId = Guid.NewGuid();
    var localExportOrigin = new ExportOrigin(fx.ProjectId, roomId, turnId, localExportArtifactId, new string('b', 64), Classification.Private);
    fx.Grants.Issue(new GrantScope(roomId, turnId, localExportPin.AgentId),
        [PolicyCapabilities.ArtifactsExport],
        [new ResourceScope(ResourceKind.Artifact, localExportArtifactId.ToString("D"), ResourceEffect.Export, fx.ProjectId)],
        FixturePolicyService.DefaultPolicyVersion, fx.Clock.UtcNow.AddMinutes(10));
    var localExportSubject = new ApprovalSubject(
        roomId, turnId, localExportPin.ComputeIdentityDigest(),
        localExportOrigin.ComputeRequestDigest(FixturePolicyService.ApprovedExternalExportDestination),
        FixturePolicyService.DefaultPolicyVersion, fx.Grants.CurrentRevision(roomId, localExportPin.AgentId),
        localExportPin.EnrollmentRevision, 1);
    Check(fx.Engine.AuthorizeExport(new ExportAuthorizationRequest(
        fx.Operator, 1, 1, FixturePolicyService.DefaultPolicyVersion,
        localExportPin, localExportPin.ComputeIdentityDigest(), localExportPin.EnrollmentRevision,
        [PolicyCapabilities.ArtifactsExport], localExportOrigin, localExportOrigin,
        FixturePolicyService.ApprovedExternalExportDestination,
        fx.Approve(localExportSubject, TimeSpan.FromMinutes(10)))).IsPermitted,
        "local billing: human-approved AuthorizeExport of LocalOperatorOwned Private artifact permitted with exact grant & approval");

    // Egress unknown / classification / isolation checks
    ExpectOutcome(fx.Engine.AuthorizeEgress(EgressReq(fx, fx.Operator, fx.ProjectId, roomId,
        Classification.NonSensitive, pin, "evil.example", fromProvider: true)),
        PolicyOutcome.Denied, "policy.egress_destination_unknown",
        "egress: unknown external destination denied");
    ExpectOutcome(fx.Engine.AuthorizeEgress(EgressReq(fx, fx.Operator, fx.ProjectId, roomId,
        Classification.Private, pin, FixturePolicyService.ApprovedNonSensitiveProviderDestination, fromProvider: true)),
        PolicyOutcome.Denied, "policy.egress_classification_exceeded",
        "egress: Private data denied on NonSensitive-only provider destination");
    var pairOnlyPin = pin with { Isolation = IsolationTier.PerPairIsolated };
    ExpectOutcome(fx.Engine.AuthorizeEgress(EgressReq(fx, fx.Operator, fx.ProjectId, roomId,
        Classification.Private, pairOnlyPin, FixturePolicyService.ApprovedPrivateProviderDestination, fromProvider: true)),
        PolicyOutcome.Denied, "policy.isolation_insufficient",
        "egress: Private external destination denied without PerPairEgressFiltered isolation");
    Check(fx.Engine.AuthorizeEgress(EgressReq(fx, fx.Operator, fx.ProjectId, roomId,
        Classification.Restricted, pin, FixturePolicyService.ManagedOllamaGatewayDestination, fromProvider: true)).IsPermitted,
        "egress: coordinator-managed Ollama gateway permitted for Restricted room with live grant and PerPairEgressFiltered");

    // S3: EffectiveCapabilities strips any capability whose prerequisite (HasUnknownUsage, isolation, quota) is unmet
    {
        var broadCaps = PolicyCapabilities.Canonical([
            PolicyCapabilities.TurnText, PolicyCapabilities.ToolsRead, PolicyCapabilities.ToolsWrite,
            PolicyCapabilities.MemoryProjectRead, PolicyCapabilities.SessionResume, PolicyCapabilities.LimitsExtended
        ]);
        var weakPin = FixturePolicyService.CreateSyntheticPin(
            isolation: IsolationTier.ReadOnlyPilotSeat, hasFilesystemQuota: false, advertised: broadCaps);
        fx.Grants.Issue(new GrantScope(roomId, turnId, weakPin.AgentId), broadCaps, [],
            FixturePolicyService.DefaultPolicyVersion, fx.Clock.UtcNow.AddMinutes(10));
        var s3Eval = fx.Engine.AuthorizeTurn(new TurnAuthorizationRequest(
            fx.Operator, fx.ProjectId, roomId, turnId, 1, 1, RoomMode.Roundtable, Classification.NonSensitive,
            FixturePolicyService.DefaultPolicyVersion, 2, 1, 1, 1, 1,
            weakPin, weakPin.ComputeIdentityDigest(), 1, [weakPin.ProviderId],
            broadCaps, [PolicyCapabilities.TurnText], HealthyBudget(maxTools: 0, hasUnknownUsage: true)));
        Check(s3Eval.IsPermitted && s3Eval.EffectiveCapabilities.SequenceEqual([PolicyCapabilities.TurnText]),
            "S3: EffectiveCapabilities strips tools.write, rooms.limits.extended, tools.read, memory and session.resume when prerequisites are unmet");

        // Also check PerPairEgressFiltered + quota + HasUnknownUsage=true strips ONLY tools.write and rooms.limits.extended
        var strongPin = FixturePolicyService.CreateSyntheticPin(
            isolation: IsolationTier.PerPairEgressFiltered, hasFilesystemQuota: true, advertised: broadCaps);
        fx.Grants.Issue(new GrantScope(roomId, turnId, strongPin.AgentId), broadCaps, [],
            FixturePolicyService.DefaultPolicyVersion, fx.Clock.UtcNow.AddMinutes(10));
        var s3StrongEval = fx.Engine.AuthorizeTurn(new TurnAuthorizationRequest(
            fx.Operator, fx.ProjectId, roomId, turnId, 1, 1, RoomMode.Roundtable, Classification.NonSensitive,
            FixturePolicyService.DefaultPolicyVersion, 2, 1, 1, 1, 1,
            strongPin, strongPin.ComputeIdentityDigest(), 1, [strongPin.ProviderId],
            broadCaps, [PolicyCapabilities.TurnText], HealthyBudget(maxTools: 0, hasUnknownUsage: true)));
        Check(s3StrongEval.IsPermitted &&
              !s3StrongEval.EffectiveCapabilities.Contains(PolicyCapabilities.ToolsWrite) &&
              !s3StrongEval.EffectiveCapabilities.Contains(PolicyCapabilities.LimitsExtended) &&
              s3StrongEval.EffectiveCapabilities.Contains(PolicyCapabilities.TurnText),
            "S3: HasUnknownUsage=true strips tools.write and rooms.limits.extended from EffectiveCapabilities even on strong isolation");
    }

    // Unsupported isolation, S7 negative ActiveTurnsOnSeat, seat reuse, filesystem quota & S6 fail-closed profile allowlist
    TurnAuthorizationRequest IsolationTurn(AgentPolicyPin p, Classification cls, int activeRooms, int activeTurns,
        ImmutableArray<string> required, int participants = 2)
    {
        fx.Grants.Issue(new GrantScope(roomId, turnId, p.AgentId), required, [],
            FixturePolicyService.DefaultPolicyVersion, fx.Clock.UtcNow.AddMinutes(10));
        return new(fx.Operator, fx.ProjectId, roomId, turnId, 1, 1, RoomMode.Roundtable, cls,
            FixturePolicyService.DefaultPolicyVersion, participants, activeRooms, activeTurns, 1, 1,
            p, p.ComputeIdentityDigest(), p.EnrollmentRevision,
            [p.ProviderId], required, required, HealthyBudget(maxTools: required.Any(c => c.StartsWith("tools.")) ? 2 : 0));
    }

    // S7: ActiveTurnsOnSeat <= 0 rejected
    ExpectOutcome(fx.Engine.AuthorizeTurn(IsolationTurn(pin, Classification.NonSensitive, 1, activeTurns: -5, [PolicyCapabilities.TurnStructured])),
        PolicyOutcome.Denied, "policy.invalid_concurrency_count",
        "S7: negative ActiveTurnsOnSeat rejected");
    ExpectOutcome(fx.Engine.AuthorizeTurn(IsolationTurn(pin, Classification.NonSensitive, 1, activeTurns: 0, [PolicyCapabilities.TurnStructured])),
        PolicyOutcome.Denied, "policy.invalid_concurrency_count",
        "S7: zero ActiveTurnsOnSeat rejected");

    var unverifiedIsoPin = FixturePolicyService.CreateSyntheticPin(isolation: IsolationTier.Unverified);
    ExpectOutcome(fx.Engine.AuthorizeTurn(IsolationTurn(unverifiedIsoPin, Classification.NonSensitive, 1, 1, [PolicyCapabilities.TurnStructured])),
        PolicyOutcome.Denied, "policy.isolation_unverified",
        "isolation: Unverified isolation tier denied");

    var pilotSeatPin = FixturePolicyService.CreateSyntheticPin(
        isolation: IsolationTier.ReadOnlyPilotSeat,
        advertised: [PolicyCapabilities.TurnStructured, PolicyCapabilities.ToolsRead, PolicyCapabilities.SessionResume]);
    Check(fx.Engine.AuthorizeTurn(IsolationTurn(pilotSeatPin, Classification.NonSensitive, 1, 1, [PolicyCapabilities.TurnStructured])).IsPermitted,
        "seat reuse: single active non-sensitive structured turn on ReadOnlyPilotSeat permitted");
    ExpectOutcome(fx.Engine.AuthorizeTurn(IsolationTurn(pilotSeatPin, Classification.NonSensitive, activeRooms: 2, activeTurns: 1, [PolicyCapabilities.TurnStructured])),
        PolicyOutcome.Denied, "policy.seat_reuse_concurrency_denied",
        "seat reuse: concurrent rooms on reused ReadOnlyPilotSeat denied");
    ExpectOutcome(fx.Engine.AuthorizeTurn(IsolationTurn(pilotSeatPin, Classification.NonSensitive, activeRooms: 1, activeTurns: 2, [PolicyCapabilities.TurnStructured])),
        PolicyOutcome.Denied, "policy.seat_reuse_concurrency_denied",
        "seat reuse: overlapping turns on reused ReadOnlyPilotSeat denied");
    ExpectOutcome(fx.Engine.AuthorizeTurn(IsolationTurn(pilotSeatPin, Classification.Private, 1, 1, [PolicyCapabilities.TurnStructured])),
        PolicyOutcome.Denied, "policy.isolation_insufficient",
        "isolation: Private room on ReadOnlyPilotSeat denied");
    ExpectOutcome(fx.Engine.AuthorizeTurn(IsolationTurn(pilotSeatPin, Classification.NonSensitive, 1, 1, [PolicyCapabilities.TurnStructured, PolicyCapabilities.ToolsRead])),
        PolicyOutcome.Denied, "policy.isolation_per_pair_required",
        "isolation: ToolsRead on ReadOnlyPilotSeat denied (requires PerPairIsolated)");

    var noQuotaPin = FixturePolicyService.CreateSyntheticPin(
        isolation: IsolationTier.PerPairEgressFiltered, hasFilesystemQuota: false,
        advertised: [PolicyCapabilities.TurnStructured, PolicyCapabilities.ToolsWrite]);
    ExpectOutcome(fx.Engine.AuthorizeTurn(IsolationTurn(noQuotaPin, Classification.NonSensitive, 1, 1, [PolicyCapabilities.TurnStructured, PolicyCapabilities.ToolsWrite])),
        PolicyOutcome.Denied, "policy.filesystem_quota_required",
        "filesystem quota: ToolsWrite denied without OS filesystem quota");

    // S6: Codex blind-side & fail-closed allowlist (native.codex-cli and unknown profiles fail closed!)
    var codexNoRiskPin = FixturePolicyService.CreateSyntheticPin(
        executionProfile: "native.codex", isolation: IsolationTier.ReadOnlyPilotSeat, acceptedRisks: []);
    ExpectOutcome(fx.Engine.AuthorizeTurn(IsolationTurn(codexNoRiskPin, Classification.NonSensitive, 1, 1, [PolicyCapabilities.TurnStructured])),
        PolicyOutcome.Denied, "policy.accepted_risk_missing",
        "codex blind side: native.codex without codex.apply_patch_reads risk acceptance denied");

    var codexAcceptedPin = FixturePolicyService.CreateSyntheticPin(
        executionProfile: "native.codex", isolation: IsolationTier.PerPairEgressFiltered,
        advertised: [PolicyCapabilities.TurnStructured, PolicyCapabilities.ToolsWrite],
        acceptedRisks: [PolicyCapabilities.CodexApplyPatchReadsRisk]);
    Check(fx.Engine.AuthorizeTurn(IsolationTurn(codexAcceptedPin, Classification.NonSensitive, 1, 1, [PolicyCapabilities.TurnStructured])).IsPermitted,
        "codex blind side: native.codex NonSensitive structured turn with accepted risk permitted");
    ExpectOutcome(fx.Engine.AuthorizeTurn(IsolationTurn(codexAcceptedPin, Classification.Private, 1, 1, [PolicyCapabilities.TurnStructured])),
        PolicyOutcome.Denied, "policy.invisible_tool_blindside_denied",
        "codex blind side: native.codex denied on Private room due to invisible tool blind side");
    ExpectOutcome(fx.Engine.AuthorizeTurn(IsolationTurn(codexAcceptedPin, Classification.NonSensitive, 1, 1, [PolicyCapabilities.TurnStructured, PolicyCapabilities.ToolsWrite])),
        PolicyOutcome.Denied, "policy.invisible_tool_blindside_denied",
        "codex blind side: native.codex denied ToolsWrite due to invisible tool blind side");

    var codexVariantPin = FixturePolicyService.CreateSyntheticPin(
        executionProfile: "native.codex-cli", isolation: IsolationTier.PerPairEgressFiltered,
        advertised: [PolicyCapabilities.TurnStructured, PolicyCapabilities.ToolsRead, PolicyCapabilities.ToolsWrite]);
    ExpectOutcome(fx.Engine.AuthorizeTurn(IsolationTurn(codexVariantPin, Classification.NonSensitive, 1, 1, [PolicyCapabilities.TurnStructured, PolicyCapabilities.ToolsRead])),
        PolicyOutcome.Denied, "policy.profile_blindside_unattested",
        "S6 allowlist: unknown profile variant native.codex-cli denied for tools.read");
    ExpectOutcome(fx.Engine.AuthorizeTurn(IsolationTurn(codexVariantPin, Classification.Private, 1, 1, [PolicyCapabilities.TurnStructured])),
        PolicyOutcome.Denied, "policy.profile_blindside_unattested",
        "S6 allowlist: unknown profile variant native.codex-cli denied for Private room");

    var claudePin = FixturePolicyService.CreateSyntheticPin(
        executionProfile: "native.claude", isolation: IsolationTier.PerPairEgressFiltered,
        advertised: [PolicyCapabilities.TurnStructured, PolicyCapabilities.ToolsRead]);
    Check(fx.Engine.AuthorizeTurn(IsolationTurn(claudePin, Classification.Private, 1, 1, [PolicyCapabilities.TurnStructured, PolicyCapabilities.ToolsRead])).IsPermitted,
        "S6 allowlist: audited native.claude profile permitted on Private + ToolsRead under PerPairEgressFiltered");

    var threeSeatPin = FixturePolicyService.CreateSyntheticPin(
        advertised: [PolicyCapabilities.TurnStructured, PolicyCapabilities.ParticipantsN]);
    ExpectOutcome(fx.Engine.AuthorizeTurn(IsolationTurn(threeSeatPin, Classification.NonSensitive, 1, 1, [PolicyCapabilities.TurnStructured], participants: 3)),
        PolicyOutcome.UnsupportedCapability, "policy.participants_n_required",
        "participants: 3-seat room without rooms.participants.n capability refused");
    Check(fx.Engine.AuthorizeTurn(IsolationTurn(threeSeatPin, Classification.NonSensitive, 1, 1,
        [PolicyCapabilities.TurnStructured, PolicyCapabilities.ParticipantsN], participants: 3)).IsPermitted,
        "participants: 3-seat room with negotiated rooms.participants.n permitted");
}

DecisionLogChecks.Run(Check);

Console.WriteLine($"{passed} policy checks passed");
