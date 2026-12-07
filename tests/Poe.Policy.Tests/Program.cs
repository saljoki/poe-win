using System.Collections.Immutable;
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

static BudgetSnapshot HealthyBudget(int maxTools = 0) =>
    new(RoomCap: 1000, RoomConsumed: 100, ProviderCap: 1000, ProviderConsumed: 100,
        RequestedCeiling: 100, MaxOutputTokens: 2048, MaxToolCalls: maxTools, MaxWallSeconds: 60, HasUnknownUsage: false);

static string HexDigest(char fill) => new(fill, 64);

// =========================================================================
// 1. Capability matrix separation & v1 PilotCompatibilityPolicy zero-relaxation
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

    bool rejectedPaidSeat = false;
    try { _ = new PilotCompatibilityPolicy(op, "pilot-v1", [(agentA, provA, "paidFallback.claude")]); }
    catch (ArgumentException) { rejectedPaidSeat = true; }
    Check(rejectedPaidSeat, "v1 compat: paidFallback profile rejected at construction");
}

// =========================================================================
// 2. Spoofed actor, identity pinning & distinct agents sharing one provider
// =========================================================================
{
    var fx = new FixturePolicyService(PolicyProfile.V2BoundedExtension);
    var sharedProvider = Guid.NewGuid();
    var pinA = FixturePolicyService.CreateSyntheticPin(providerId: sharedProvider, accountRef: "shared.acct");
    var pinB = FixturePolicyService.CreateSyntheticPin(providerId: sharedProvider, accountRef: "shared.acct");
    Check(pinA.AgentId != pinB.AgentId && pinA.ComputeIdentityDigest() != pinB.ComputeIdentityDigest(),
        "identity: two agents sharing provider and account have distinct identity digests");

    var roomId = Guid.NewGuid();
    var turnId = Guid.NewGuid();
    fx.Grants.Issue(new GrantScope(roomId, turnId, pinA.AgentId), [PolicyCapabilities.TurnStructured], [],
        FixturePolicyService.DefaultPolicyVersion, fx.Clock.UtcNow.AddMinutes(10));

    TurnAuthorizationRequest BuildTurn(Caller caller, AgentPolicyPin pin, string? digest = null, long? enrollRev = null,
        long? regRev = null, long? roomVer = null, string? policyVer = null) =>
        new(caller, fx.ProjectId, roomId, turnId,
            ExpectedRoomVersion: roomVer ?? 1, CurrentRoomVersion: 1,
            RoomMode.Roundtable, Classification.NonSensitive, policyVer ?? FixturePolicyService.DefaultPolicyVersion,
            ParticipantCount: 2, ActiveRoomsOnHost: 1, ActiveTurnsOnSeat: 1,
            ExpectedRegistryRevision: regRev ?? 5, CurrentRegistryRevision: 5,
            pin, digest ?? pin.ComputeIdentityDigest(), enrollRev ?? pin.EnrollmentRevision,
            [sharedProvider], [PolicyCapabilities.TurnStructured], [PolicyCapabilities.TurnStructured], HealthyBudget());

    Check(fx.Engine.AuthorizeTurn(BuildTurn(fx.Operator, pinA)).IsPermitted,
        "identity: authenticated operator turn with pinned agent A permitted");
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

    // Sibling agent B on the SAME provider cannot ride on agent A's grant!
    ExpectOutcome(fx.Engine.AuthorizeTurn(BuildTurn(fx.Operator, pinB)),
        PolicyOutcome.UnsupportedCapability, "policy.capability_not_negotiated",
        "cross-provider sibling: agent B sharing provider cannot use agent A's grant");
}

// =========================================================================
// 3. Current per-turn grants, 3-layer negotiation & immediate revocation
// =========================================================================
{
    var fx = new FixturePolicyService(PolicyProfile.V2BoundedExtension);
    var pin = FixturePolicyService.CreateSyntheticPin(advertised: [PolicyCapabilities.TurnStructured, PolicyCapabilities.ToolsRead]);
    var roomId = Guid.NewGuid();
    var turn1 = Guid.NewGuid();
    var turn2 = Guid.NewGuid();

    var grant1 = fx.Grants.Issue(
        new GrantScope(roomId, turn1, pin.AgentId),
        [PolicyCapabilities.TurnStructured, PolicyCapabilities.ToolsRead],
        [new ResourceScope(ResourceKind.Tool, "repo.read", ResourceEffect.Read, fx.ProjectId)],
        FixturePolicyService.DefaultPolicyVersion,
        fx.Clock.UtcNow.AddMinutes(5));

    TurnAuthorizationRequest TurnReq(Guid turnId, ImmutableArray<string> configured, ImmutableArray<string> required) =>
        new(fx.Operator, fx.ProjectId, roomId, turnId, 1, 1, RoomMode.Roundtable, Classification.NonSensitive,
            FixturePolicyService.DefaultPolicyVersion, 2, 1, 1, 1, 1, pin, pin.ComputeIdentityDigest(), pin.EnrollmentRevision,
            [pin.ProviderId], configured, required, HealthyBudget(maxTools: required.Contains(PolicyCapabilities.ToolsRead) ? 4 : 0));

    // Succeeds when all three layers (configured, advertised, granted) include turn.structured + tools.read
    var ok = fx.Engine.AuthorizeTurn(TurnReq(turn1,
        [PolicyCapabilities.TurnStructured, PolicyCapabilities.ToolsRead],
        [PolicyCapabilities.TurnStructured, PolicyCapabilities.ToolsRead]));
    Check(ok.IsPermitted && ok.GrantIds.Contains(grant1.GrantId), "grants: 3-layer intersection permits current per-turn grant");

    // Missing from Configured fails even when Advertised & Granted
    ExpectOutcome(fx.Engine.AuthorizeTurn(TurnReq(turn1,
        [PolicyCapabilities.TurnStructured],
        [PolicyCapabilities.TurnStructured, PolicyCapabilities.ToolsRead])),
        PolicyOutcome.UnsupportedCapability, "policy.capability_not_negotiated",
        "grants: capability absent from host configuration is denied");

    // Turn-scoped grant for turn1 does NOT authorize turn2
    ExpectOutcome(fx.Engine.AuthorizeTurn(TurnReq(turn2,
        [PolicyCapabilities.TurnStructured, PolicyCapabilities.ToolsRead],
        [PolicyCapabilities.TurnStructured])),
        PolicyOutcome.UnsupportedCapability, "policy.capability_not_negotiated",
        "grants: turn1 grant does not authorize turn2");

    // Expiry at exact boundary invalidates grant immediately
    fx.Clock.UtcNow = grant1.ExpiresUtc;
    ExpectOutcome(fx.Engine.AuthorizeTurn(TurnReq(turn1,
        [PolicyCapabilities.TurnStructured, PolicyCapabilities.ToolsRead],
        [PolicyCapabilities.TurnStructured])),
        PolicyOutcome.UnsupportedCapability, "policy.capability_not_negotiated",
        "grants: grant expired at exact boundary is denied");

    // Reissue and test immediate RevokeGrant + room-wide RevokeScope for one sibling agent
    var pinSibling = FixturePolicyService.CreateSyntheticPin(providerId: pin.ProviderId, advertised: [PolicyCapabilities.TurnStructured]);
    var roomWideGrant = fx.Grants.Issue(
        new GrantScope(roomId, null, null),
        [PolicyCapabilities.TurnStructured],
        [],
        FixturePolicyService.DefaultPolicyVersion,
        fx.Clock.UtcNow.AddMinutes(10));
    Check(fx.Engine.AuthorizeTurn(TurnReq(turn1, [PolicyCapabilities.TurnStructured], [PolicyCapabilities.TurnStructured])).IsPermitted,
        "grants: room-wide live grant covers agent");

    long revAfterAgentRevoke = fx.Grants.RevokeScope(roomId, pin.AgentId);
    Check(revAfterAgentRevoke > roomWideGrant.Revision, "revocation: RevokeScope monotonically bumps GrantRevision");
    ExpectOutcome(fx.Engine.AuthorizeTurn(TurnReq(turn1, [PolicyCapabilities.TurnStructured], [PolicyCapabilities.TurnStructured])),
        PolicyOutcome.UnsupportedCapability, "policy.capability_not_negotiated",
        "revocation: agent-specific RevokeScope immediately blocks prior room-wide grant for that agent");

    // Sibling agent in the same room retains coverage from the room-wide grant until room-wide revocation
    var siblingTurn = new TurnAuthorizationRequest(fx.Operator, fx.ProjectId, roomId, turn1, 1, 1, RoomMode.Roundtable,
        Classification.NonSensitive, FixturePolicyService.DefaultPolicyVersion, 2, 1, 1, 1, 1,
        pinSibling, pinSibling.ComputeIdentityDigest(), pinSibling.EnrollmentRevision,
        [pinSibling.ProviderId], [PolicyCapabilities.TurnStructured], [PolicyCapabilities.TurnStructured], HealthyBudget());
    Check(fx.Engine.AuthorizeTurn(siblingTurn).IsPermitted,
        "revocation: agent-specific RevokeScope does not revoke sibling agent");

    fx.Grants.RevokeGrant(roomWideGrant.GrantId);
    Check(fx.Grants.IsRevoked(roomWideGrant.GrantId), "revocation: RevokeGrant marks grant revoked");
    ExpectOutcome(fx.Engine.AuthorizeTurn(siblingTurn),
        PolicyOutcome.UnsupportedCapability, "policy.capability_not_negotiated",
        "revocation: RevokeGrant immediately revokes remaining active grant");
}

// =========================================================================
// 4. Paid-fallback denial & provider terms/entitlement gates
// =========================================================================
{
    var v2Fx = new FixturePolicyService(PolicyProfile.V2BoundedExtension);
    var pilotFx = new FixturePolicyService(PolicyProfile.ReadOnlyPilot);
    var roomId = Guid.NewGuid();
    var turnId = Guid.NewGuid();

    TurnAuthorizationRequest BuildBillingTurn(FixturePolicyService fx, AgentPolicyPin pin, bool isFallback,
        BudgetSnapshot? budget = null, Classification cls = Classification.NonSensitive)
    {
        fx.Grants.Issue(new GrantScope(roomId, turnId, pin.AgentId), [PolicyCapabilities.TurnStructured], [],
            FixturePolicyService.DefaultPolicyVersion, fx.Clock.UtcNow.AddMinutes(10));
        return new(fx.Operator, fx.ProjectId, roomId, turnId, 1, 1, RoomMode.Roundtable, cls,
            FixturePolicyService.DefaultPolicyVersion, 2, 1, 1, 1, 1, pin, pin.ComputeIdentityDigest(), pin.EnrollmentRevision,
            [pin.ProviderId], [PolicyCapabilities.TurnStructured], [PolicyCapabilities.TurnStructured], budget ?? HealthyBudget(),
            IsFallbackFromSubscription: isFallback);
    }

    var subPin = FixturePolicyService.CreateSyntheticPin(billing: BillingMode.Subscription);
    Check(v2Fx.Engine.AuthorizeTurn(BuildBillingTurn(v2Fx, subPin, isFallback: false)).IsPermitted,
        "billing: entitled subscription route permitted");

    // Paid fallback MUST ALWAYS be denied even when explicitly opted in!
    var paidOptInPin = FixturePolicyService.CreateSyntheticPin(billing: BillingMode.ExplicitPaidApi, paidApiExplicitOptIn: true);
    ExpectOutcome(v2Fx.Engine.AuthorizeTurn(BuildBillingTurn(v2Fx, paidOptInPin, isFallback: true)),
        PolicyOutcome.Denied, "policy.paid_fallback_denied",
        "paid fallback: automatic fallback from subscription denied even with paid opt-in");
    ExpectOutcome(v2Fx.Engine.AuthorizeTurn(BuildBillingTurn(v2Fx, subPin, isFallback: true)),
        PolicyOutcome.Denied, "policy.paid_fallback_denied",
        "paid fallback: subscription fallback flag denied");

    // Paid API without explicit opt-in is denied
    var paidNoOptInPin = FixturePolicyService.CreateSyntheticPin(billing: BillingMode.ExplicitPaidApi, paidApiExplicitOptIn: false);
    ExpectOutcome(v2Fx.Engine.AuthorizeTurn(BuildBillingTurn(v2Fx, paidNoOptInPin, isFallback: false)),
        PolicyOutcome.Denied, "policy.paid_route_unapproved",
        "paid route: ExplicitPaidApi without explicit operator opt-in denied");

    // Explicit opt-in Paid API is permitted in V2 NonSensitive (non-fallback), denied in ReadOnlyPilot and Restricted
    Check(v2Fx.Engine.AuthorizeTurn(BuildBillingTurn(v2Fx, paidOptInPin, isFallback: false)).IsPermitted,
        "paid route: ExplicitPaidApi with explicit opt-in permitted in V2 NonSensitive when not fallback");
    ExpectOutcome(pilotFx.Engine.AuthorizeTurn(BuildBillingTurn(pilotFx, paidOptInPin, isFallback: false)),
        PolicyOutcome.Denied, "policy.paid_route_unapproved",
        "paid route: ExplicitPaidApi denied in ReadOnlyPilot");
    ExpectOutcome(v2Fx.Engine.AuthorizeTurn(BuildBillingTurn(v2Fx, paidOptInPin, isFallback: false, cls: Classification.Restricted)),
        PolicyOutcome.Denied, "policy.paid_route_unapproved",
        "paid route: ExplicitPaidApi denied in Restricted rooms");

    // Provider terms / entitlement fail closed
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

    // Exhausted/zero budget denied fail-closed
    var zeroCapBudget = new BudgetSnapshot(0, 0, 1000, 0, 10, 512, 0, 30, false);
    ExpectOutcome(v2Fx.Engine.AuthorizeTurn(BuildBillingTurn(v2Fx, subPin, isFallback: false, budget: zeroCapBudget)),
        PolicyOutcome.Denied, "policy.budget_exhausted",
        "budget: zero room cap refuses work");
    var exhaustedProviderBudget = new BudgetSnapshot(1000, 100, 500, 450, 100, 512, 0, 30, true);
    ExpectOutcome(v2Fx.Engine.AuthorizeTurn(BuildBillingTurn(v2Fx, subPin, isFallback: false, budget: exhaustedProviderBudget)),
        PolicyOutcome.Denied, "policy.budget_exhausted",
        "budget: insufficient provider cap refuses work");
}

// =========================================================================
// 5. Cross-room, cross-project & cross-agent memory and session isolation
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

    // Project memory: same project + roomA + pinA permitted; cross-project & cross-room denied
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

    // Personal memory: requires consent + matching owner agent (sibling denied)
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

    // Session isolation: strict (RoomId, AgentId), Revision, Expiry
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
// 6. Confused deputy (tools + bounded delegation)
// =========================================================================
{
    var fx = new FixturePolicyService(PolicyProfile.V2BoundedExtension);
    var roomId = Guid.NewGuid();
    var turnId = Guid.NewGuid();
    var pinA = FixturePolicyService.CreateSyntheticPin(advertised: [
        PolicyCapabilities.TurnStructured, PolicyCapabilities.ToolsRead, PolicyCapabilities.ToolsWrite, PolicyCapabilities.DelegationBounded
    ]);
    var peerAgentId = Guid.NewGuid();
    var outsiderAgentId = Guid.NewGuid();

    fx.Grants.Issue(new GrantScope(roomId, turnId, pinA.AgentId),
        [PolicyCapabilities.TurnStructured, PolicyCapabilities.ToolsRead, PolicyCapabilities.ToolsWrite, PolicyCapabilities.DelegationBounded],
        [
            new ResourceScope(ResourceKind.Tool, "repo.read", ResourceEffect.Read, fx.ProjectId),
            new ResourceScope(ResourceKind.Tool, "repo.patch", ResourceEffect.Write, fx.ProjectId)
        ],
        FixturePolicyService.DefaultPolicyVersion, fx.Clock.UtcNow.AddMinutes(10));

    var configured = PolicyCapabilities.Canonical([PolicyCapabilities.ToolsRead, PolicyCapabilities.ToolsWrite, PolicyCapabilities.DelegationBounded]);
    var readTool = new ToolRequest("repo.read", roomId, pinA.AgentId, turnId, ImmutableDictionary<string, string>.Empty, ToolEffect.Read, Guid.NewGuid());
    var writeTool = new ToolRequest("repo.patch", roomId, pinA.AgentId, turnId, ImmutableDictionary<string, string>.Empty, ToolEffect.Write, Guid.NewGuid());

    // Read tool succeeds when host-mediated; denied when initiated by untrusted peer/model text
    Check(fx.Engine.AuthorizeTool(new ToolAuthorizationRequest(
        fx.Operator, fx.ProjectId, roomId, turnId, 1, 1, Classification.NonSensitive, FixturePolicyService.DefaultPolicyVersion,
        pinA, pinA.ComputeIdentityDigest(), pinA.EnrollmentRevision, configured, readTool, 0, 5, InitiatedByUntrustedText: false)).IsPermitted,
        "tools: granted read tool permitted");

    ExpectOutcome(fx.Engine.AuthorizeTool(new ToolAuthorizationRequest(
        fx.Operator, fx.ProjectId, roomId, turnId, 1, 1, Classification.NonSensitive, FixturePolicyService.DefaultPolicyVersion,
        pinA, pinA.ComputeIdentityDigest(), pinA.EnrollmentRevision, configured, readTool, 0, 5, InitiatedByUntrustedText: true)),
        PolicyOutcome.Denied, "policy.confused_deputy_untrusted_text",
        "confused deputy: untrusted peer/model text initiating tool call denied");

    ExpectOutcome(fx.Engine.AuthorizeTool(new ToolAuthorizationRequest(
        fx.Operator, fx.ProjectId, roomId, turnId, 1, 1, Classification.NonSensitive, FixturePolicyService.DefaultPolicyVersion,
        pinA, pinA.ComputeIdentityDigest(), pinA.EnrollmentRevision, configured, readTool with { AgentId = peerAgentId }, 0, 5, false)),
        PolicyOutcome.Unauthorized, "policy.spoofed_tool_agent",
        "confused deputy: tool request naming another agent denied");

    ExpectOutcome(fx.Engine.AuthorizeTool(new ToolAuthorizationRequest(
        fx.Operator, fx.ProjectId, roomId, turnId, 1, 1, Classification.NonSensitive, FixturePolicyService.DefaultPolicyVersion,
        pinA, pinA.ComputeIdentityDigest(), pinA.EnrollmentRevision, configured, readTool with { ToolId = "shell.exec" }, 0, 5, false)),
        PolicyOutcome.Denied, "policy.tool_grant_missing",
        "confused deputy: ungranted tool ID denied");

    ExpectOutcome(fx.Engine.AuthorizeTool(new ToolAuthorizationRequest(
        fx.Operator, fx.ProjectId, roomId, turnId, 1, 1, Classification.NonSensitive, FixturePolicyService.DefaultPolicyVersion,
        pinA, pinA.ComputeIdentityDigest(), pinA.EnrollmentRevision, configured, readTool, ToolCallsUsedInTurn: 5, MaxToolCallsInTurn: 5, false)),
        PolicyOutcome.Denied, "policy.tool_call_budget_exceeded",
        "tools: per-turn tool call ceiling enforced");

    // Write tool requires exact approval digest
    ExpectOutcome(fx.Engine.AuthorizeTool(new ToolAuthorizationRequest(
        fx.Operator, fx.ProjectId, roomId, turnId, 1, 1, Classification.NonSensitive, FixturePolicyService.DefaultPolicyVersion,
        pinA, pinA.ComputeIdentityDigest(), pinA.EnrollmentRevision, configured, writeTool, 0, 5, false, WriteApproval: null)),
        PolicyOutcome.WaitingApproval, "policy.approval_required",
        "tools: write tool without approval returns WaitingApproval");

    var writeSubject = new ApprovalSubject(roomId, turnId, pinA.ComputeIdentityDigest(), writeTool.ComputeDigest(),
        FixturePolicyService.DefaultPolicyVersion, fx.Grants.CurrentRevision(roomId, pinA.AgentId), pinA.EnrollmentRevision, 1);
    var writeApproval = fx.Approve(writeSubject, TimeSpan.FromMinutes(5));
    Check(fx.Engine.AuthorizeTool(new ToolAuthorizationRequest(
        fx.Operator, fx.ProjectId, roomId, turnId, 1, 1, Classification.NonSensitive, FixturePolicyService.DefaultPolicyVersion,
        pinA, pinA.ComputeIdentityDigest(), pinA.EnrollmentRevision, configured, writeTool, 0, 5, false, writeApproval)).IsPermitted,
        "tools: write tool with exact current approval permitted");

    // Delegation bounds & anti-escalation
    var delegatorEffective = PolicyCapabilities.Canonical([PolicyCapabilities.TurnStructured, PolicyCapabilities.ToolsRead]);
    Check(fx.Engine.AuthorizeDelegation(new DelegationAuthorizationRequest(
        fx.Operator, fx.ProjectId, roomId, turnId, Classification.NonSensitive, FixturePolicyService.DefaultPolicyVersion,
        pinA, pinA.ComputeIdentityDigest(), pinA.EnrollmentRevision, peerAgentId, [pinA.AgentId, peerAgentId],
        configured, delegatorEffective, [PolicyCapabilities.TurnStructured], 0, 2, 0, 2)).IsPermitted,
        "delegation: bounded same-room delegation within delegator capabilities permitted");

    ExpectOutcome(fx.Engine.AuthorizeDelegation(new DelegationAuthorizationRequest(
        fx.Operator, fx.ProjectId, roomId, turnId, Classification.NonSensitive, FixturePolicyService.DefaultPolicyVersion,
        pinA, pinA.ComputeIdentityDigest(), pinA.EnrollmentRevision, pinA.AgentId, [pinA.AgentId, peerAgentId],
        configured, delegatorEffective, [PolicyCapabilities.TurnStructured], 0, 2, 0, 2)),
        PolicyOutcome.Denied, "policy.delegation_self_or_system_denied",
        "delegation: self-delegation denied");

    ExpectOutcome(fx.Engine.AuthorizeDelegation(new DelegationAuthorizationRequest(
        fx.Operator, fx.ProjectId, roomId, turnId, Classification.NonSensitive, FixturePolicyService.DefaultPolicyVersion,
        pinA, pinA.ComputeIdentityDigest(), pinA.EnrollmentRevision, outsiderAgentId, [pinA.AgentId, peerAgentId],
        configured, delegatorEffective, [PolicyCapabilities.TurnStructured], 0, 2, 0, 2)),
        PolicyOutcome.Denied, "policy.delegation_cross_room_target_denied",
        "delegation: cross-room target denied");

    ExpectOutcome(fx.Engine.AuthorizeDelegation(new DelegationAuthorizationRequest(
        fx.Operator, fx.ProjectId, roomId, turnId, Classification.NonSensitive, FixturePolicyService.DefaultPolicyVersion,
        pinA, pinA.ComputeIdentityDigest(), pinA.EnrollmentRevision, peerAgentId, [pinA.AgentId, peerAgentId],
        configured, delegatorEffective, [PolicyCapabilities.MemoryProjectRead], 0, 2, 0, 2)),
        PolicyOutcome.Denied, "policy.delegation_privilege_escalation_denied",
        "confused deputy: delegation cannot escalate beyond delegator effective capabilities");

    ExpectOutcome(fx.Engine.AuthorizeDelegation(new DelegationAuthorizationRequest(
        fx.Operator, fx.ProjectId, roomId, turnId, Classification.NonSensitive, FixturePolicyService.DefaultPolicyVersion,
        pinA, pinA.ComputeIdentityDigest(), pinA.EnrollmentRevision, peerAgentId, [pinA.AgentId, peerAgentId],
        configured, PolicyCapabilities.Canonical([PolicyCapabilities.ToolsWrite]), [PolicyCapabilities.ToolsWrite], 0, 2, 0, 2)),
        PolicyOutcome.Denied, "policy.delegation_privileged_capability_forbidden",
        "confused deputy: delegation can never delegate tools.write");

    ExpectOutcome(fx.Engine.AuthorizeDelegation(new DelegationAuthorizationRequest(
        fx.Operator, fx.ProjectId, roomId, turnId, Classification.NonSensitive, FixturePolicyService.DefaultPolicyVersion,
        pinA, pinA.ComputeIdentityDigest(), pinA.EnrollmentRevision, peerAgentId, [pinA.AgentId, peerAgentId],
        configured, delegatorEffective, [PolicyCapabilities.TurnStructured], CurrentDepth: 2, MaxDepth: 2, 0, 2)),
        PolicyOutcome.Denied, "policy.delegation_depth_exceeded",
        "delegation: depth bound enforced");
}

// =========================================================================
// 7. Exact-digest export approvals, revocation invalidation & stale approvals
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

    // First issue ONLY artifacts.read -> export must be DENIED!
    fx.Grants.Issue(new GrantScope(roomId, turnId, pin.AgentId),
        [PolicyCapabilities.ArtifactsRead],
        [new ResourceScope(ResourceKind.Artifact, artifactId.ToString("D"), ResourceEffect.Read, fx.ProjectId)],
        FixturePolicyService.DefaultPolicyVersion, fx.Clock.UtcNow.AddMinutes(10));

    ExpectOutcome(fx.Engine.AuthorizeExport(new ExportAuthorizationRequest(
        fx.Operator, 1, 1, FixturePolicyService.DefaultPolicyVersion, pin, pin.ComputeIdentityDigest(), pin.EnrollmentRevision,
        configured, storedOrigin, storedOrigin, FixturePolicyService.ApprovedExternalExportDestination, null)),
        PolicyOutcome.Denied, "policy.export_grant_missing",
        "export: artifacts.read grant alone never permits export");

    // Issue explicit artifacts.export grant for this exact artifact
    var exportGrant = fx.Grants.Issue(new GrantScope(roomId, turnId, pin.AgentId),
        [PolicyCapabilities.ArtifactsExport],
        [new ResourceScope(ResourceKind.Artifact, artifactId.ToString("D"), ResourceEffect.Export, fx.ProjectId)],
        FixturePolicyService.DefaultPolicyVersion, fx.Clock.UtcNow.AddMinutes(10));

    // Missing approval -> WaitingApproval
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

    // Exact approved export succeeds
    Check(fx.Engine.AuthorizeExport(new ExportAuthorizationRequest(
        fx.Operator, 1, 1, FixturePolicyService.DefaultPolicyVersion, pin, pin.ComputeIdentityDigest(), pin.EnrollmentRevision,
        configured, storedOrigin, storedOrigin, FixturePolicyService.ApprovedExternalExportDestination, validApproval)).IsPermitted,
        "export: exact artifact, digest, destination and current approval permitted");

    // Cross-room / swapped SHA-256 / path-shaped SHA-256 refused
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

    // Unapproved or wrong-kind destination denied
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

    // Stale approval checks: moved room version, moved enrollment revision, forged digest, unauthorized approver, expired, denied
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

    // Revoking exportGrant immediately blocks export; even after reissuing a fresh grant, the OLD approval is StaleRevision!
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
// 8. Egress boundary, unsupported isolation, seat reuse & Codex invisible calls
// =========================================================================
{
    var fx = new FixturePolicyService(PolicyProfile.V2BoundedExtension);
    var roomId = Guid.NewGuid();
    var turnId = Guid.NewGuid();

    // Egress boundary checks
    ExpectOutcome(fx.Engine.AuthorizeEgress(new EgressAuthorizationRequest(
        fx.Operator, roomId, Classification.NonSensitive, IsolationTier.PerPairEgressFiltered, "https://evil.example", true)),
        PolicyOutcome.Denied, "policy.egress_destination_unknown",
        "egress: unknown external destination denied");
    ExpectOutcome(fx.Engine.AuthorizeEgress(new EgressAuthorizationRequest(
        fx.Operator, roomId, Classification.NonSensitive, IsolationTier.PerPairEgressFiltered, FixturePolicyService.LoopbackHostApiDestination, FromProviderProcess: true)),
        PolicyOutcome.Denied, "policy.egress_local_boundary_denied",
        "egress: provider process denied access to local loopback Rooms HTTP API");
    ExpectOutcome(fx.Engine.AuthorizeEgress(new EgressAuthorizationRequest(
        fx.Operator, roomId, Classification.NonSensitive, IsolationTier.PerPairEgressFiltered, FixturePolicyService.RawOllamaDestination, FromProviderProcess: true)),
        PolicyOutcome.Denied, "policy.egress_local_boundary_denied",
        "egress: provider process denied access to raw unauthenticated Ollama loopback");
    ExpectOutcome(fx.Engine.AuthorizeEgress(new EgressAuthorizationRequest(
        fx.Operator, roomId, Classification.Private, IsolationTier.PerPairEgressFiltered, FixturePolicyService.ApprovedNonSensitiveProviderDestination, true)),
        PolicyOutcome.Denied, "policy.egress_classification_exceeded",
        "egress: Private data denied on NonSensitive-only provider destination");
    ExpectOutcome(fx.Engine.AuthorizeEgress(new EgressAuthorizationRequest(
        fx.Operator, roomId, Classification.Private, IsolationTier.PerPairIsolated, FixturePolicyService.ApprovedPrivateProviderDestination, true)),
        PolicyOutcome.Denied, "policy.egress_isolation_required",
        "egress: Private external destination denied without PerPairEgressFiltered isolation");
    Check(fx.Engine.AuthorizeEgress(new EgressAuthorizationRequest(
        fx.Operator, roomId, Classification.Private, IsolationTier.PerPairEgressFiltered, FixturePolicyService.ApprovedPrivateProviderDestination, true)).IsPermitted,
        "egress: approved Private destination permitted with PerPairEgressFiltered isolation");
    Check(fx.Engine.AuthorizeEgress(new EgressAuthorizationRequest(
        fx.Operator, roomId, Classification.Restricted, IsolationTier.PerPairEgressFiltered, FixturePolicyService.ManagedOllamaGatewayDestination, true)).IsPermitted,
        "egress: coordinator-managed Ollama gateway permitted for Restricted room");

    // Unsupported isolation, seat reuse concurrency, filesystem quota & Codex invisible-call rules
    TurnAuthorizationRequest IsolationTurn(AgentPolicyPin pin, Classification cls, int activeRooms, int activeTurns,
        ImmutableArray<string> required, int participants = 2)
    {
        fx.Grants.Issue(new GrantScope(roomId, turnId, pin.AgentId), required, [],
            FixturePolicyService.DefaultPolicyVersion, fx.Clock.UtcNow.AddMinutes(10));
        return new(fx.Operator, fx.ProjectId, roomId, turnId, 1, 1, RoomMode.Roundtable, cls,
            FixturePolicyService.DefaultPolicyVersion, participants, activeRooms, activeTurns, 1, 1,
            pin, pin.ComputeIdentityDigest(), pin.EnrollmentRevision,
            [pin.ProviderId], required, required, HealthyBudget(maxTools: required.Any(c => c.StartsWith("tools.")) ? 2 : 0));
    }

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

    // Codex invisible-call blind side (native.codex)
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

    // >2 participants requires rooms.participants.n
    var threeSeatPin = FixturePolicyService.CreateSyntheticPin(
        advertised: [PolicyCapabilities.TurnStructured, PolicyCapabilities.ParticipantsN]);
    ExpectOutcome(fx.Engine.AuthorizeTurn(IsolationTurn(threeSeatPin, Classification.NonSensitive, 1, 1, [PolicyCapabilities.TurnStructured], participants: 3)),
        PolicyOutcome.UnsupportedCapability, "policy.participants_n_required",
        "participants: 3-seat room without rooms.participants.n capability refused");
    Check(fx.Engine.AuthorizeTurn(IsolationTurn(threeSeatPin, Classification.NonSensitive, 1, 1,
        [PolicyCapabilities.TurnStructured, PolicyCapabilities.ParticipantsN], participants: 3)).IsPermitted,
        "participants: 3-seat room with negotiated rooms.participants.n permitted");
}

Console.WriteLine($"{passed} policy checks passed");
