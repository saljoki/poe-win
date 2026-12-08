using System.Collections.Immutable;
using Poe.Contracts;

namespace Poe.Policy;

public interface IPolicyEngine
{
    PolicyProfile Profile { get; }
    string ActivePolicyVersion { get; }
    PolicyEvaluation AuthorizeTurn(TurnAuthorizationRequest request);
    PolicyEvaluation AuthorizeTool(ToolAuthorizationRequest request);
    PolicyEvaluation AuthorizeMemory(MemoryAuthorizationRequest request);
    PolicyEvaluation AuthorizeDelegation(DelegationAuthorizationRequest request);
    PolicyEvaluation AuthorizeSession(SessionAuthorizationRequest request);
    PolicyEvaluation AuthorizeExport(ExportAuthorizationRequest request);
    PolicyEvaluation AuthorizeEgress(EgressAuthorizationRequest request);
}

public sealed record PolicyEngineOptions(
    PolicyProfile Profile,
    string ActivePolicyVersion,
    Guid ApproverActorId,
    ImmutableArray<PrincipalBinding> Principals,
    ImmutableArray<DestinationRule> Destinations);

// Fail-closed v2 capability policy engine (C28).
// Trust boundary (S2): C27/host coordinator MUST populate AgentPolicyPin (including policy-only
// attestations outside C26's wire IdentityDigest: Terms, Billing, PaidApiExplicitOptIn, Isolation,
// HasFilesystemQuota, AcceptedRisks), room/registry versions, classification, allowed providers,
// concurrency counts, budget snapshots and InitiatedByUntrustedText strictly from protected stores
// and kernel/runtime attestations, never from HTTP DTOs or provider output.
// Every grant-bearing evaluation reads active grants and GrantRevision atomically in a single
// snapshot and returns that GrantRevision in PolicyEvaluation for compare-and-set at use time (S5).
public sealed class CapabilityPolicyEngine : IPolicyEngine
{
    readonly PolicyEngineOptions options;
    readonly IGrantAuthority grantAuthority;
    readonly TimeProvider clock;
    readonly Dictionary<Guid, PrincipalBinding> principals;
    readonly Dictionary<string, DestinationRule> destinations;

    public PolicyProfile Profile => options.Profile;
    public string ActivePolicyVersion => options.ActivePolicyVersion;

    public CapabilityPolicyEngine(
        PolicyEngineOptions options,
        IGrantAuthority grantAuthority,
        TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(grantAuthority);
        if (!Enum.IsDefined(options.Profile))
            throw new ArgumentOutOfRangeException(nameof(options), "Invalid policy profile.");
        if (!PolicyCode.IsValid(options.ActivePolicyVersion))
            throw new ArgumentException("Active policy version must be a valid code.", nameof(options));
        if (options.ApproverActorId == Guid.Empty || options.ApproverActorId == Message.SystemSenderId)
            throw new ArgumentException("A valid approver identity is required.", nameof(options));
        if (options.Principals.IsDefault || options.Destinations.IsDefault)
            throw new ArgumentException("Principals and destinations must be initialized.", nameof(options));

        var principalMap = new Dictionary<Guid, PrincipalBinding>();
        foreach (var principal in options.Principals)
        {
            if (principal is null || !principal.IsValid)
                throw new ArgumentException("Every principal binding must be valid.", nameof(options));
            if (!principalMap.TryAdd(principal.Caller.ActorId, principal))
                throw new ArgumentException("Duplicate principal binding.", nameof(options));
        }
        if (!principalMap.TryGetValue(options.ApproverActorId, out var approver) || !approver.CanApproveActions)
            throw new ArgumentException("ApproverActorId must reference a registered principal with approval authority.", nameof(options));

        var destinationMap = new Dictionary<string, DestinationRule>(StringComparer.Ordinal);
        foreach (var destination in options.Destinations)
        {
            if (destination is null || !PolicyCode.IsValid(destination.DestinationId) ||
                !Enum.IsDefined(destination.Kind) || !Enum.IsDefined(destination.MaxClassification))
                throw new ArgumentException("Invalid destination rule.", nameof(options));
            if (!destinationMap.TryAdd(destination.DestinationId, destination))
                throw new ArgumentException("Duplicate destination rule.", nameof(options));
        }

        this.options = options;
        this.grantAuthority = grantAuthority;
        this.clock = clock ?? TimeProvider.System;
        this.principals = principalMap;
        this.destinations = destinationMap;
    }

    public PolicyEvaluation AuthorizeTurn(TurnAuthorizationRequest request)
    {
        if (request is null) return Deny("policy.invalid_request");
        if (request.RoomId == Guid.Empty || request.TurnId == Guid.Empty || request.ProjectId == Guid.Empty)
            return Deny("policy.invalid_scope");

        var auth = CheckPrincipal(request.Caller, request.ProjectId, request.RoomId, PrincipalRole.Operator, PrincipalRole.HostCoordinator);
        if (!auth.IsPermitted) return auth;

        if (!string.Equals(request.PolicyVersion, options.ActivePolicyVersion, StringComparison.Ordinal))
            return PolicyEvaluation.Deny(PolicyOutcome.StaleRevision, "policy.version_mismatch");
        if (request.ExpectedRoomVersion < 1 || request.CurrentRoomVersion < 1 || request.ExpectedRoomVersion != request.CurrentRoomVersion)
            return PolicyEvaluation.Deny(PolicyOutcome.StaleRevision, "policy.room_version_stale");
        if (request.ExpectedRegistryRevision < 0 || request.CurrentRegistryRevision < 0 || request.ExpectedRegistryRevision != request.CurrentRegistryRevision)
            return PolicyEvaluation.Deny(PolicyOutcome.StaleRevision, "policy.registry_revision_stale");
        if (!Enum.IsDefined(request.Mode) || !Enum.IsDefined(request.Classification))
            return Deny("policy.invalid_classification_or_mode");

        var cell = CapabilityMatrix.Resolve(options.Profile, request.Classification);
        if (cell is null)
            return Deny("policy.classification_denied_for_profile");
        if (options.Profile == PolicyProfile.ReadOnlyPilot && request.Mode != RoomMode.Roundtable)
            return Deny("policy.pilot_mode_restricted");
        if (request.ParticipantCount < 2 || request.ParticipantCount > cell.MaxParticipants)
            return Deny("policy.participant_limit_exceeded");
        if (request.ActiveRoomsOnHost < 1 || request.ActiveRoomsOnHost > cell.MaxActiveRoomsOnHost)
            return Deny("policy.host_concurrency_exceeded");
        if (request.ActiveTurnsOnSeat < 1)
            return Deny("policy.invalid_concurrency_count");

        var pinCheck = CheckAgentPin(request.AgentPin, request.ExpectedAgentIdentityDigest, request.ExpectedEnrollmentRevision, request.RuntimeAdvertisement, out var advertised);
        if (!pinCheck.IsPermitted) return pinCheck;

        if (request.AllowedProviderIds.IsDefault || !request.AllowedProviderIds.Contains(request.AgentPin.ProviderId))
            return Deny("policy.provider_not_allowed_in_room");

        // Never allow automatic paid fallback under any profile or budget state.
        if (request.IsFallbackFromSubscription)
            return Deny("policy.paid_fallback_denied");

        var billingCheck = CheckBillingForCell(cell, request.AgentPin);
        if (!billingCheck.IsPermitted) return billingCheck;

        if (!TryCanonical(request.ConfiguredFeatures, out var configured) ||
            !TryCanonical(request.RequiredCapabilities, out var required) ||
            required.IsEmpty)
            return Deny("policy.invalid_capabilities");

        if (request.ParticipantCount > 2 &&
            !required.Contains(PolicyCapabilities.ParticipantsN, StringComparer.Ordinal))
            return PolicyEvaluation.Deny(PolicyOutcome.UnsupportedCapability, "policy.participants_n_required", [PolicyCapabilities.ParticipantsN]);

        var isolationCheck = CheckIsolationAndRisks(
            cell,
            request.Classification,
            request.AgentPin,
            request.ActiveRoomsOnHost,
            request.ActiveTurnsOnSeat,
            required);
        if (!isolationCheck.IsPermitted) return isolationCheck;

        // Fail-closed budget gate: missing/zero/exhausted caps deny work without paid fallback;
        // unknown usage blocks write/extended-limit escalation (S3).
        var budgetCheck = CheckBudget(request.Budget, required);
        if (!budgetCheck.IsPermitted) return budgetCheck;

        var disallowedByMatrix = PolicyCapabilities.Canonical(required.Where(c => !cell.CeilingCapabilities.Contains(c, StringComparer.Ordinal)));
        if (!disallowedByMatrix.IsEmpty)
            return PolicyEvaluation.Deny(PolicyOutcome.Denied, "policy.capability_exceeds_profile_ceiling", disallowedByMatrix);

        var scope = new GrantScope(request.RoomId, request.TurnId, request.AgentPin.AgentId);
        // S3: Strip from EffectiveCapabilities any capability whose own prerequisite
        // (isolation tier, filesystem quota, blind-side allowlist, tool budget, or unknown usage) is unmet.
        var eligibleCeiling = FilterEligibleCapabilities(cell, request.Classification, request.AgentPin, request.Budget);
        return NegotiateThreeLayers(configured, advertised, eligibleCeiling, scope, required);
    }

    public PolicyEvaluation AuthorizeTool(ToolAuthorizationRequest request)
    {
        if (request is null || request.ToolRequest is null) return Deny("policy.invalid_request");
        if (request.RoomId == Guid.Empty || request.TurnId == Guid.Empty || request.ProjectId == Guid.Empty)
            return Deny("policy.invalid_scope");

        // Confused-deputy guard: untrusted peer/model text never authorizes or approves tool execution.
        if (request.InitiatedByUntrustedText)
            return Deny("policy.confused_deputy_untrusted_text");

        var auth = CheckPrincipal(request.Caller, request.ProjectId, request.RoomId, PrincipalRole.Operator, PrincipalRole.HostCoordinator);
        if (!auth.IsPermitted) return auth;

        if (options.Profile == PolicyProfile.ReadOnlyPilot)
            return Deny("policy.pilot_tools_disabled");

        if (!string.Equals(request.PolicyVersion, options.ActivePolicyVersion, StringComparison.Ordinal))
            return PolicyEvaluation.Deny(PolicyOutcome.StaleRevision, "policy.version_mismatch");
        if (request.ExpectedRoomVersion < 1 || request.CurrentRoomVersion < 1 || request.ExpectedRoomVersion != request.CurrentRoomVersion)
            return PolicyEvaluation.Deny(PolicyOutcome.StaleRevision, "policy.room_version_stale");

        try { request.ToolRequest.Validate(); }
        catch (ContractException) { return Deny("policy.tool_request_invalid"); }

        if (request.ToolRequest.RoomId != request.RoomId || request.ToolRequest.TurnId != request.TurnId)
            return Deny("policy.tool_scope_mismatch");

        var pinCheck = CheckAgentPin(request.AgentPin, request.ExpectedAgentIdentityDigest, request.ExpectedEnrollmentRevision, request.RuntimeAdvertisement, out var advertised);
        if (!pinCheck.IsPermitted) return pinCheck;

        if (request.ToolRequest.AgentId != request.AgentPin.AgentId)
            return PolicyEvaluation.Deny(PolicyOutcome.Unauthorized, "policy.spoofed_tool_agent");

        // S7: MaxToolCallsInTurn must stay within the turn's BudgetMaxToolCalls (<= 64).
        if (request.BudgetMaxToolCalls is < 1 or > 64 ||
            request.MaxToolCallsInTurn < 1 ||
            request.MaxToolCallsInTurn > request.BudgetMaxToolCalls ||
            request.ToolCallsUsedInTurn < 0 ||
            request.ToolCallsUsedInTurn >= request.MaxToolCallsInTurn)
            return Deny("policy.tool_call_budget_exceeded");

        // S3: unresolved unknown usage blocks write-tool escalation.
        if (request.HasUnknownUsage && request.ToolRequest.RequestedEffect == ToolEffect.Write)
            return Deny("policy.unknown_usage_blocks_escalation");

        var cell = CapabilityMatrix.Resolve(options.Profile, request.Classification);
        if (cell is null) return Deny("policy.classification_denied_for_profile");

        var billingCheck = CheckBillingForCell(cell, request.AgentPin);
        if (!billingCheck.IsPermitted) return billingCheck;

        string requiredCap = request.ToolRequest.RequestedEffect == ToolEffect.Write
            ? PolicyCapabilities.ToolsWrite
            : PolicyCapabilities.ToolsRead;
        ResourceEffect requiredEffect = request.ToolRequest.RequestedEffect == ToolEffect.Write
            ? ResourceEffect.Write
            : ResourceEffect.Read;
        ImmutableArray<string> required = [requiredCap];

        if (!cell.CeilingCapabilities.Contains(requiredCap, StringComparer.Ordinal))
            return PolicyEvaluation.Deny(PolicyOutcome.Denied, "policy.capability_exceeds_profile_ceiling", required);

        var isolationCheck = CheckIsolationAndRisks(cell, request.Classification, request.AgentPin, 1, 1, required);
        if (!isolationCheck.IsPermitted) return isolationCheck;

        if (!TryCanonical(request.ConfiguredFeatures, out var configured))
            return Deny("policy.invalid_capabilities");

        var targetScope = new GrantScope(request.RoomId, request.TurnId, request.AgentPin.AgentId);
        // S5: atomic snapshot of live grants and GrantRevision.
        var snapshot = ActivePolicySnapshot(targetScope);

        var matchingGrants = snapshot.Grants
            .Where(g => g.Capabilities.Contains(requiredCap, StringComparer.Ordinal) &&
                        g.Resources.Any(r => r.Matches(ResourceKind.Tool, request.ToolRequest.ToolId, requiredEffect, request.ProjectId)))
            .ToImmutableArray();
        if (matchingGrants.IsEmpty)
            return PolicyEvaluation.Deny(PolicyOutcome.Denied, "policy.tool_grant_missing", grantRevision: snapshot.GrantRevision);

        var negotiated = NegotiateWithGrants(configured, advertised, cell.CeilingCapabilities, matchingGrants, required, snapshot.GrantRevision);
        if (!negotiated.IsPermitted) return negotiated;

        if (request.ToolRequest.RequestedEffect == ToolEffect.Write)
        {
            if (snapshot.GrantRevision < 1)
                return PolicyEvaluation.Deny(PolicyOutcome.Denied, "policy.grant_revision_missing", grantRevision: snapshot.GrantRevision);

            var subject = new ApprovalSubject(
                request.RoomId,
                request.TurnId,
                request.AgentPin.ComputeIdentityDigest(),
                request.ToolRequest.ComputeDigest(),
                options.ActivePolicyVersion,
                snapshot.GrantRevision,
                request.AgentPin.EnrollmentRevision,
                request.CurrentRoomVersion);

            var approvalCheck = PolicyApprovals.Verify(request.WriteApproval, subject, clock.GetUtcNow(), options.ApproverActorId, snapshot.GrantRevision);
            if (!approvalCheck.IsPermitted) return approvalCheck;
        }

        return negotiated;
    }

    public PolicyEvaluation AuthorizeMemory(MemoryAuthorizationRequest request)
    {
        if (request is null) return Deny("policy.invalid_request");
        if (request.ProjectId == Guid.Empty || request.RoomId == Guid.Empty || request.TurnId == Guid.Empty ||
            !PolicyCode.IsValid(request.ResourceId))
            return Deny("policy.invalid_scope");

        var auth = CheckPrincipal(request.Caller, request.ProjectId, request.RoomId, PrincipalRole.Operator, PrincipalRole.HostCoordinator);
        if (!auth.IsPermitted) return auth;

        if (options.Profile == PolicyProfile.ReadOnlyPilot)
            return Deny("policy.pilot_memory_disabled");

        if (!string.Equals(request.PolicyVersion, options.ActivePolicyVersion, StringComparison.Ordinal))
            return PolicyEvaluation.Deny(PolicyOutcome.StaleRevision, "policy.version_mismatch");

        // v2.0 grants memory read only.
        if (request.Effect != ResourceEffect.Read)
            return Deny("policy.memory_write_denied");

        if (request.MemoryKind is not (ResourceKind.MemoryProject or ResourceKind.MemoryPersonal))
            return Deny("policy.invalid_memory_kind");

        var pinCheck = CheckAgentPin(request.AgentPin, request.ExpectedAgentIdentityDigest, request.ExpectedEnrollmentRevision, request.RuntimeAdvertisement, out var advertised);
        if (!pinCheck.IsPermitted) return pinCheck;

        if (request.MemoryKind == ResourceKind.MemoryProject)
        {
            if (request.ResourceProjectId is null || request.ResourceProjectId != request.ProjectId)
                return Deny("policy.cross_project_memory_denied");
        }
        else
        {
            if (!request.PersonalScopeConsentGranted)
                return Deny("policy.personal_memory_consent_required");
            if (request.ResourceOwnerAgentId is null || request.ResourceOwnerAgentId != request.AgentPin.AgentId)
                return Deny("policy.cross_agent_personal_memory_denied");
        }

        var cell = CapabilityMatrix.Resolve(options.Profile, request.Classification);
        if (cell is null) return Deny("policy.classification_denied_for_profile");

        var billingCheck = CheckBillingForCell(cell, request.AgentPin);
        if (!billingCheck.IsPermitted) return billingCheck;

        string requiredCap = request.MemoryKind == ResourceKind.MemoryProject
            ? PolicyCapabilities.MemoryProjectRead
            : PolicyCapabilities.MemoryPersonalRead;
        ImmutableArray<string> required = [requiredCap];

        if (!cell.CeilingCapabilities.Contains(requiredCap, StringComparer.Ordinal))
            return PolicyEvaluation.Deny(PolicyOutcome.Denied, "policy.capability_exceeds_profile_ceiling", required);

        var isolationCheck = CheckIsolationAndRisks(cell, request.Classification, request.AgentPin, 1, 1, required);
        if (!isolationCheck.IsPermitted) return isolationCheck;

        if (!TryCanonical(request.ConfiguredFeatures, out var configured))
            return Deny("policy.invalid_capabilities");

        var targetScope = new GrantScope(request.RoomId, request.TurnId, request.AgentPin.AgentId);
        var snapshot = ActivePolicySnapshot(targetScope);

        var matchingGrants = snapshot.Grants
            .Where(g => g.Capabilities.Contains(requiredCap, StringComparer.Ordinal) &&
                        g.Resources.Any(r => r.Matches(
                            request.MemoryKind,
                            request.ResourceId,
                            ResourceEffect.Read,
                            request.MemoryKind == ResourceKind.MemoryProject ? request.ProjectId : null,
                            request.MemoryKind == ResourceKind.MemoryPersonal ? request.AgentPin.AgentId : null)))
            .ToImmutableArray();
        if (matchingGrants.IsEmpty)
            return PolicyEvaluation.Deny(PolicyOutcome.Denied, "policy.memory_grant_missing", grantRevision: snapshot.GrantRevision);

        return NegotiateWithGrants(configured, advertised, cell.CeilingCapabilities, matchingGrants, required, snapshot.GrantRevision);
    }

    // B2: Computes delegator effective capabilities strictly from live grants (never caller-supplied),
    // validates TargetPin (enablement, entitlement, terms, isolation, blind-side allowlist, advertised),
    // enforces matrix ceiling, and returns ONLY the delegated capability set.
    public PolicyEvaluation AuthorizeDelegation(DelegationAuthorizationRequest request)
    {
        if (request is null) return Deny("policy.invalid_request");
        if (request.RoomId == Guid.Empty || request.TurnId == Guid.Empty || request.ProjectId == Guid.Empty)
            return Deny("policy.invalid_scope");

        var auth = CheckPrincipal(request.Caller, request.ProjectId, request.RoomId, PrincipalRole.Operator, PrincipalRole.HostCoordinator);
        if (!auth.IsPermitted) return auth;

        if (options.Profile == PolicyProfile.ReadOnlyPilot)
            return Deny("policy.pilot_delegation_disabled");

        if (!string.Equals(request.PolicyVersion, options.ActivePolicyVersion, StringComparison.Ordinal))
            return PolicyEvaluation.Deny(PolicyOutcome.StaleRevision, "policy.version_mismatch");

        if (request.ActiveRoomsOnHost < 1 || request.ActiveTurnsOnSeat < 1)
            return Deny("policy.invalid_concurrency_count");

        var delegatorCheck = CheckAgentPin(
            request.DelegatorPin,
            request.ExpectedDelegatorIdentityDigest,
            request.ExpectedDelegatorEnrollmentRevision,
            request.DelegatorAdvertisement,
            out var delegatorAdvertised);
        if (!delegatorCheck.IsPermitted) return delegatorCheck;

        var targetCheck = CheckAgentPin(
            request.TargetPin,
            request.ExpectedTargetIdentityDigest,
            request.ExpectedTargetEnrollmentRevision,
            request.TargetAdvertisement,
            out var targetAdvertised);
        if (!targetCheck.IsPermitted) return targetCheck;

        if (request.TargetPin.AgentId == request.DelegatorPin.AgentId || request.TargetPin.AgentId == Message.SystemSenderId)
            return Deny("policy.delegation_self_or_system_denied");

        if (request.RoomParticipantIds.IsDefault ||
            !request.RoomParticipantIds.Contains(request.DelegatorPin.AgentId) ||
            !request.RoomParticipantIds.Contains(request.TargetPin.AgentId))
            return Deny("policy.delegation_cross_room_target_denied");

        if (request.MaxDepth < 1 || request.CurrentDepth < 0 || request.CurrentDepth >= request.MaxDepth)
            return Deny("policy.delegation_depth_exceeded");
        if (request.MaxFanOut < 1 || request.CurrentFanOut < 0 || request.CurrentFanOut >= request.MaxFanOut)
            return Deny("policy.delegation_fanout_exceeded");

        if (!TryCanonical(request.ConfiguredFeatures, out var configured) ||
            !TryCanonical(request.RequestedCapabilities, out var requestedCaps) ||
            requestedCaps.IsEmpty)
            return Deny("policy.invalid_capabilities");

        // Privileged capabilities can never be delegated to peers.
        foreach (var cap in requestedCaps)
        {
            if (cap is PolicyCapabilities.ToolsWrite or
                PolicyCapabilities.ArtifactsExport or
                PolicyCapabilities.MemoryPersonalRead or
                PolicyCapabilities.NetworkEgress or
                PolicyCapabilities.Delegation)
                return Deny("policy.delegation_privileged_capability_forbidden");
        }

        var cell = CapabilityMatrix.Resolve(options.Profile, request.Classification);
        if (cell is null) return Deny("policy.classification_denied_for_profile");

        var delegatorBilling = CheckBillingForCell(cell, request.DelegatorPin);
        if (!delegatorBilling.IsPermitted) return delegatorBilling;
        var targetBilling = CheckBillingForCell(cell, request.TargetPin);
        if (!targetBilling.IsPermitted) return targetBilling;
        if (request.DelegatorPin.Billing == BillingMode.LocalOperatorOwned &&
            request.TargetPin.Billing is BillingMode.Subscription or BillingMode.ExplicitPaidApi)
            return Deny("policy.local_billing_cloud_delegation_denied");

        var disallowedByMatrix = PolicyCapabilities.Canonical(
            requestedCaps.Append(PolicyCapabilities.Delegation)
                .Where(c => !cell.CeilingCapabilities.Contains(c, StringComparer.Ordinal)));
        if (!disallowedByMatrix.IsEmpty)
            return PolicyEvaluation.Deny(PolicyOutcome.Denied, "policy.capability_exceeds_profile_ceiling", disallowedByMatrix);

        var delegatorNeeded = PolicyCapabilities.Canonical(requestedCaps.Append(PolicyCapabilities.Delegation));
        var delegatorIso = CheckIsolationAndRisks(
            cell,
            request.Classification,
            request.DelegatorPin,
            request.ActiveRoomsOnHost,
            request.ActiveTurnsOnSeat,
            delegatorNeeded);
        if (!delegatorIso.IsPermitted) return delegatorIso;

        // Validate target pin isolation, filesystem quota and blind-side allowlist for the delegated capabilities.
        var targetIso = CheckIsolationAndRisks(
            cell,
            request.Classification,
            request.TargetPin,
            request.ActiveRoomsOnHost,
            request.ActiveTurnsOnSeat,
            requestedCaps);
        if (!targetIso.IsPermitted) return targetIso;

        // Compute delegator's effective set strictly from live non-revoked grants (never caller-asserted).
        var delegatorScope = new GrantScope(request.RoomId, request.TurnId, request.DelegatorPin.AgentId);
        var delegatorNegotiation = NegotiateThreeLayers(
            configured,
            delegatorAdvertised,
            cell.CeilingCapabilities,
            delegatorScope,
            delegatorNeeded);
        if (!delegatorNegotiation.IsPermitted)
        {
            // Distinguish missing delegation authority from privilege escalation over requested caps.
            bool lacksDelegation = delegatorNegotiation.MissingCapabilities.Contains(PolicyCapabilities.Delegation, StringComparer.Ordinal);
            return lacksDelegation
                ? delegatorNegotiation
                : PolicyEvaluation.Deny(PolicyOutcome.Denied, "policy.delegation_privilege_escalation_denied",
                    delegatorNegotiation.MissingCapabilities, delegatorNegotiation.GrantRevision);
        }

        // Intersect requested capabilities with the target's advertised capabilities and matrix ceiling.
        var delegatedEffective = PolicyCapabilities.Canonical(
            requestedCaps.Where(c =>
                targetAdvertised.Contains(c, StringComparer.Ordinal) &&
                cell.CeilingCapabilities.Contains(c, StringComparer.Ordinal)));
        var missingOnTarget = PolicyCapabilities.Canonical(
            requestedCaps.Where(c => !delegatedEffective.Contains(c, StringComparer.Ordinal)));
        if (!missingOnTarget.IsEmpty)
            return PolicyEvaluation.Deny(PolicyOutcome.UnsupportedCapability, "policy.delegation_target_capability_missing",
                missingOnTarget, delegatorNegotiation.GrantRevision);

        return PolicyEvaluation.Allow(
            "policy.delegation_permitted",
            delegatedEffective,
            delegatorNegotiation.GrantIds,
            delegatorNegotiation.GrantRevision);
    }

    public PolicyEvaluation AuthorizeSession(SessionAuthorizationRequest request)
    {
        if (request is null || request.Handle is null) return Deny("policy.invalid_request");
        if (request.RoomId == Guid.Empty || request.TurnId == Guid.Empty || request.ProjectId == Guid.Empty ||
            request.Handle.SessionId == Guid.Empty)
            return Deny("policy.invalid_scope");

        var auth = CheckPrincipal(request.Caller, request.ProjectId, request.RoomId, PrincipalRole.Operator, PrincipalRole.HostCoordinator);
        if (!auth.IsPermitted) return auth;

        if (options.Profile == PolicyProfile.ReadOnlyPilot)
            return Deny("policy.pilot_session_resume_disabled");

        if (!string.Equals(request.PolicyVersion, options.ActivePolicyVersion, StringComparison.Ordinal))
            return PolicyEvaluation.Deny(PolicyOutcome.StaleRevision, "policy.version_mismatch");

        var pinCheck = CheckAgentPin(request.AgentPin, request.ExpectedAgentIdentityDigest, request.ExpectedEnrollmentRevision, request.RuntimeAdvertisement, out var advertised);
        if (!pinCheck.IsPermitted) return pinCheck;

        if (request.Handle.RoomId != request.RoomId)
            return Deny("policy.cross_room_session_denied");
        if (request.Handle.AgentId != request.AgentPin.AgentId)
            return Deny("policy.cross_agent_session_denied");
        if (request.Handle.Revision < 1 || request.ExpectedSessionRevision < 1 || request.Handle.Revision != request.ExpectedSessionRevision)
            return PolicyEvaluation.Deny(PolicyOutcome.StaleRevision, "policy.session_revision_stale");
        if (request.Handle.ExpiresUtc == default || request.Handle.ExpiresUtc.Offset != TimeSpan.Zero || request.Handle.ExpiresUtc <= clock.GetUtcNow())
            return Deny("policy.session_expired");

        var cell = CapabilityMatrix.Resolve(options.Profile, request.Classification);
        if (cell is null) return Deny("policy.classification_denied_for_profile");

        var billingCheck = CheckBillingForCell(cell, request.AgentPin);
        if (!billingCheck.IsPermitted) return billingCheck;

        ImmutableArray<string> required = [PolicyCapabilities.SessionResume];
        if (!cell.CeilingCapabilities.Contains(PolicyCapabilities.SessionResume, StringComparer.Ordinal))
            return PolicyEvaluation.Deny(PolicyOutcome.Denied, "policy.capability_exceeds_profile_ceiling", required);

        var isolationCheck = CheckIsolationAndRisks(cell, request.Classification, request.AgentPin, 1, 1, required);
        if (!isolationCheck.IsPermitted) return isolationCheck;

        if (!TryCanonical(request.ConfiguredFeatures, out var configured))
            return Deny("policy.invalid_capabilities");

        var scope = new GrantScope(request.RoomId, request.TurnId, request.AgentPin.AgentId);
        return NegotiateThreeLayers(configured, advertised, cell.CeilingCapabilities, scope, required);
    }

    public PolicyEvaluation AuthorizeExport(ExportAuthorizationRequest request)
    {
        if (request is null || request.StoredOrigin is null || request.RequestedOrigin is null)
            return Deny("policy.invalid_request");

        var auth = CheckPrincipal(request.Caller, request.StoredOrigin.ProjectId, request.StoredOrigin.RoomId, PrincipalRole.Operator, PrincipalRole.HostCoordinator);
        if (!auth.IsPermitted) return auth;

        if (options.Profile == PolicyProfile.ReadOnlyPilot)
            return Deny("policy.pilot_export_disabled");

        if (!string.Equals(request.PolicyVersion, options.ActivePolicyVersion, StringComparison.Ordinal))
            return PolicyEvaluation.Deny(PolicyOutcome.StaleRevision, "policy.version_mismatch");
        if (request.ExpectedRoomVersion < 1 || request.CurrentRoomVersion < 1 || request.ExpectedRoomVersion != request.CurrentRoomVersion)
            return PolicyEvaluation.Deny(PolicyOutcome.StaleRevision, "policy.room_version_stale");

        if (request.StoredOrigin != request.RequestedOrigin)
            return Deny("policy.artifact_origin_mismatch");

        string exportDigest;
        try { exportDigest = request.StoredOrigin.ComputeRequestDigest(request.DestinationId); }
        catch (ContractException) { return Deny("policy.artifact_reference_invalid"); }

        var pinCheck = CheckAgentPin(request.AgentPin, request.ExpectedAgentIdentityDigest, request.ExpectedEnrollmentRevision, request.RuntimeAdvertisement, out var advertised);
        if (!pinCheck.IsPermitted) return pinCheck;

        var cell = CapabilityMatrix.Resolve(options.Profile, request.StoredOrigin.Classification);
        if (cell is null) return Deny("policy.classification_denied_for_profile");

        var billingCheck = CheckBillingForCell(cell, request.AgentPin);
        if (!billingCheck.IsPermitted) return billingCheck;

        ImmutableArray<string> required = [PolicyCapabilities.ArtifactsExport];
        if (!cell.CeilingCapabilities.Contains(PolicyCapabilities.ArtifactsExport, StringComparer.Ordinal))
            return PolicyEvaluation.Deny(PolicyOutcome.Denied, "policy.capability_exceeds_profile_ceiling", required);

        var isolationCheck = CheckIsolationAndRisks(cell, request.StoredOrigin.Classification, request.AgentPin, 1, 1, required);
        if (!isolationCheck.IsPermitted) return isolationCheck;

        // Validate destination is an explicit ExternalExport sink passing classification & isolation rules.
        if (!destinations.TryGetValue(request.DestinationId, out var destinationRule) ||
            destinationRule.Kind != DestinationKind.ExternalExport)
            return Deny("policy.export_destination_invalid");

        var destCheck = CheckDestinationRule(destinationRule, request.StoredOrigin.Classification, request.AgentPin.Isolation,
            fromProviderProcess: false, allowExportSink: true);
        if (!destCheck.IsPermitted) return destCheck;

        if (!TryCanonical(request.ConfiguredFeatures, out var configured))
            return Deny("policy.invalid_capabilities");

        // Export requires an active, non-revoked grant with ArtifactsExport and exact ArtifactId ResourceScope.
        // Having only ArtifactsRead never authorizes export.
        var targetScope = new GrantScope(request.StoredOrigin.RoomId, request.StoredOrigin.TurnId, request.AgentPin.AgentId);
        // S5: atomic snapshot of active grants and GrantRevision.
        var snapshot = ActivePolicySnapshot(targetScope);
        string artifactResourceId = request.StoredOrigin.ArtifactId.ToString("D");

        var matchingGrants = snapshot.Grants
            .Where(g => g.Capabilities.Contains(PolicyCapabilities.ArtifactsExport, StringComparer.Ordinal) &&
                        g.Resources.Any(r => r.Matches(ResourceKind.Artifact, artifactResourceId, ResourceEffect.Export, request.StoredOrigin.ProjectId)))
            .ToImmutableArray();
        if (matchingGrants.IsEmpty)
            return PolicyEvaluation.Deny(PolicyOutcome.Denied, "policy.export_grant_missing", grantRevision: snapshot.GrantRevision);

        var negotiated = NegotiateWithGrants(configured, advertised, cell.CeilingCapabilities, matchingGrants, required, snapshot.GrantRevision);
        if (!negotiated.IsPermitted) return negotiated;

        if (snapshot.GrantRevision < 1)
            return PolicyEvaluation.Deny(PolicyOutcome.Denied, "policy.grant_revision_missing", grantRevision: snapshot.GrantRevision);

        var subject = new ApprovalSubject(
            request.StoredOrigin.RoomId,
            request.StoredOrigin.TurnId,
            request.AgentPin.ComputeIdentityDigest(),
            exportDigest,
            options.ActivePolicyVersion,
            snapshot.GrantRevision,
            request.AgentPin.EnrollmentRevision,
            request.CurrentRoomVersion);

        var approvalCheck = PolicyApprovals.Verify(request.ExportApproval, subject, clock.GetUtcNow(), options.ApproverActorId, snapshot.GrantRevision);
        if (!approvalCheck.IsPermitted) return approvalCheck;

        return negotiated;
    }

    // B1 + owner decision (#108#issuecomment-7508029740): Egress bound to (ProjectId, RoomId, TurnId, AgentPin),
    // enforces CapabilityMatrix, derives provider-process status from PrincipalRole.RoomAgent, denies
    // ExternalExport and both raw loopback kinds (LocalLoopbackHostApi, LocalRawOllama) for EVERY caller
    // regardless of principal, FromProviderProcess, or DestinationRule.Approved, restricts LocalOperatorOwned
    // to LocalManagedOllamaGateway, and requires a live network.egress grant naming DestinationId.
    public PolicyEvaluation AuthorizeEgress(EgressAuthorizationRequest request)
    {
        if (request is null || request.RoomId == Guid.Empty || request.ProjectId == Guid.Empty ||
            request.TurnId == Guid.Empty || !PolicyCode.IsValid(request.DestinationId) ||
            !Enum.IsDefined(request.Classification))
            return Deny("policy.invalid_egress_request");

        var auth = CheckPrincipal(request.Caller, request.ProjectId, request.RoomId, out var binding,
            PrincipalRole.Operator, PrincipalRole.HostCoordinator, PrincipalRole.RoomAgent);
        if (!auth.IsPermitted || binding is null) return auth;

        if (!string.Equals(request.PolicyVersion, options.ActivePolicyVersion, StringComparison.Ordinal))
            return PolicyEvaluation.Deny(PolicyOutcome.StaleRevision, "policy.version_mismatch");

        if (request.ActiveRoomsOnHost < 1 || request.ActiveTurnsOnSeat < 1)
            return Deny("policy.invalid_concurrency_count");

        var pinCheck = CheckAgentPin(request.AgentPin, request.ExpectedAgentIdentityDigest, request.ExpectedEnrollmentRevision, request.RuntimeAdvertisement, out var advertised);
        if (!pinCheck.IsPermitted) return pinCheck;

        // B1 residual: RoomAgent principals are bound to a single AgentId and cannot present another agent's pin.
        if (!binding.CoversAgent(request.AgentPin.AgentId))
            return PolicyEvaluation.Deny(PolicyOutcome.Unauthorized, "policy.caller_agent_mismatch");

        var cell = CapabilityMatrix.Resolve(options.Profile, request.Classification);
        if (cell is null)
            return Deny("policy.classification_denied_for_profile");

        var billingCheck = CheckBillingForCell(cell, request.AgentPin);
        if (!billingCheck.IsPermitted) return billingCheck;

        ImmutableArray<string> required = [PolicyCapabilities.NetworkEgress];
        if (!cell.CeilingCapabilities.Contains(PolicyCapabilities.NetworkEgress, StringComparer.Ordinal))
            return PolicyEvaluation.Deny(PolicyOutcome.Denied, "policy.capability_exceeds_profile_ceiling", required);

        var isolationCheck = CheckIsolationAndRisks(
            cell,
            request.Classification,
            request.AgentPin,
            request.ActiveRoomsOnHost,
            request.ActiveTurnsOnSeat,
            required);
        if (!isolationCheck.IsPermitted) return isolationCheck;

        if (!destinations.TryGetValue(request.DestinationId, out var rule))
            return Deny("policy.egress_destination_unknown");

        // B1 residual: derive FromProviderProcess from the principal — a RoomAgent is ALWAYS a provider process.
        bool effectiveFromProviderProcess = request.FromProviderProcess || binding.Role == PrincipalRole.RoomAgent;
        var destCheck = CheckDestinationRule(rule, request.Classification, request.AgentPin.Isolation,
            effectiveFromProviderProcess, allowExportSink: false);
        if (!destCheck.IsPermitted) return destCheck;

        // LocalOperatorOwned inference is exclusively local with zero cloud/vendor fallback:
        // permit only DestinationKind.LocalManagedOllamaGateway and deny any external destination.
        if (request.AgentPin.Billing == BillingMode.LocalOperatorOwned &&
            rule.Kind != DestinationKind.LocalManagedOllamaGateway)
            return Deny("policy.local_billing_external_egress_denied");

        if (!TryCanonical(request.ConfiguredFeatures, out var configured))
            return Deny("policy.invalid_capabilities");

        var targetScope = new GrantScope(request.RoomId, request.TurnId, request.AgentPin.AgentId);
        var snapshot = ActivePolicySnapshot(targetScope);

        var matchingGrants = snapshot.Grants
            .Where(g => g.Capabilities.Contains(PolicyCapabilities.NetworkEgress, StringComparer.Ordinal) &&
                        g.Resources.Any(r => r.Matches(ResourceKind.Destination, request.DestinationId, ResourceEffect.Export)))
            .ToImmutableArray();
        if (matchingGrants.IsEmpty)
            return PolicyEvaluation.Deny(PolicyOutcome.Denied, "policy.egress_grant_missing", grantRevision: snapshot.GrantRevision);

        return NegotiateWithGrants(configured, advertised, cell.CeilingCapabilities, matchingGrants, required, snapshot.GrantRevision);
    }

    static PolicyEvaluation CheckDestinationRule(
        DestinationRule rule,
        Classification classification,
        IsolationTier isolation,
        bool fromProviderProcess,
        bool allowExportSink)
    {
        // Owner decision (#108#issuecomment-7508029740): unconditionally refuse both raw loopback kinds
        // for EVERY caller regardless of principal, FromProviderProcess, or rule.Approved.
        if (rule.Kind is DestinationKind.LocalLoopbackHostApi or DestinationKind.LocalRawOllama)
            return Deny("policy.egress_local_boundary_denied");

        // B1: Provider processes may never reach an ExternalExport sink directly, and AuthorizeEgress
        // never opens an ExternalExport sink for any caller — AuthorizeExport is the sole gate.
        if (rule.Kind == DestinationKind.ExternalExport)
        {
            if (fromProviderProcess) return Deny("policy.egress_provider_export_denied");
            if (!allowExportSink) return Deny("policy.egress_export_requires_authorize_export");
        }

        if (!rule.Approved)
            return Deny("policy.egress_destination_unapproved");

        if (classification > rule.MaxClassification)
            return Deny("policy.egress_classification_exceeded");

        if (isolation == IsolationTier.Unverified)
            return Deny("policy.isolation_unverified");

        if (rule.RequiresEgressIsolation && isolation < IsolationTier.PerPairEgressFiltered)
            return Deny("policy.egress_isolation_required");

        if (classification != Classification.NonSensitive &&
            rule.Kind is DestinationKind.ExternalProvider or DestinationKind.ExternalExport &&
            isolation < IsolationTier.PerPairEgressFiltered)
            return Deny("policy.sensitive_egress_isolation_required");

        return PolicyEvaluation.Allow("policy.destination_ok", [], []);
    }

    static ImmutableArray<string> FilterEligibleCapabilities(
        CapabilityMatrixCell cell,
        Classification classification,
        AgentPolicyPin pin,
        BudgetSnapshot budget)
    {
        var blindSide = CapabilityMatrix.ClassifyExecutionProfile(pin.ExecutionProfile);
        return PolicyCapabilities.Canonical(cell.CeilingCapabilities.Where(cap =>
        {
            if (CapabilityMatrix.RequiresPerPairIsolation(cap) && pin.Isolation < IsolationTier.PerPairIsolated)
                return false;
            if (cell.RequiresFilesystemQuotaForWrite && CapabilityMatrix.RequiresFilesystemQuota(cap) && !pin.HasFilesystemQuota)
                return false;
            if (budget.HasUnknownUsage && (cap is PolicyCapabilities.ToolsWrite or PolicyCapabilities.LimitsExtended))
                return false;
            if (budget.MaxToolCalls == 0 && (cap is PolicyCapabilities.ToolsRead or PolicyCapabilities.ToolsWrite))
                return false;
            if (blindSide == ClientBlindSideClassification.KnownBlindSideRequiresRiskAcceptance &&
                cap == PolicyCapabilities.ToolsWrite)
                return false;
            if (blindSide == ClientBlindSideClassification.UnattestedUnknown &&
                (cap is PolicyCapabilities.ToolsRead or PolicyCapabilities.ToolsWrite))
                return false;
            return true;
        }));
    }

    PolicyEvaluation CheckPrincipal(Caller? caller, Guid? projectId, Guid roomId, params PrincipalRole[] allowedRoles) =>
        CheckPrincipal(caller, projectId, roomId, out _, allowedRoles);

    PolicyEvaluation CheckPrincipal(Caller? caller, Guid? projectId, Guid roomId, out PrincipalBinding? binding, params PrincipalRole[] allowedRoles)
    {
        binding = null;
        if (caller is null || caller.ActorId == Guid.Empty || caller.ActorId == Message.SystemSenderId)
            return PolicyEvaluation.Deny(PolicyOutcome.Unauthorized, "policy.caller_unauthenticated");

        if (!principals.TryGetValue(caller.ActorId, out var found))
            return PolicyEvaluation.Deny(PolicyOutcome.Unauthorized, "policy.caller_unknown");

        if (!allowedRoles.Contains(found.Role))
            return PolicyEvaluation.Deny(PolicyOutcome.Unauthorized, "policy.caller_role_denied");

        // B1: RoomAgent callers must supply a project and match their bound room & project.
        if (found.Role == PrincipalRole.RoomAgent)
        {
            if (!projectId.HasValue || !found.CoversRoom(roomId) || !found.CoversProject(projectId))
                return PolicyEvaluation.Deny(PolicyOutcome.Unauthorized, "policy.caller_room_or_project_denied");
        }
        else if (!found.CoversProject(projectId))
        {
            return PolicyEvaluation.Deny(PolicyOutcome.Unauthorized, "policy.caller_project_denied");
        }

        binding = found;
        return PolicyEvaluation.Allow("policy.caller_authenticated", [], []);
    }

    static PolicyEvaluation CheckAgentPin(
        AgentPolicyPin? pin,
        string? expectedIdentityDigest,
        long expectedEnrollmentRevision,
        RuntimeCapabilityAdvertisement? runtimeAdvertisement,
        out ImmutableArray<string> effectiveAdvertised)
    {
        effectiveAdvertised = [];
        if (pin is null) return Deny("policy.agent_pin_missing");
        try { pin.Validate(); }
        catch (ContractException) { return Deny("policy.agent_pin_invalid"); }

        if (expectedEnrollmentRevision < 1 || pin.EnrollmentRevision != expectedEnrollmentRevision)
            return PolicyEvaluation.Deny(PolicyOutcome.StaleRevision, "policy.enrollment_revision_stale");

        string computedDigest = pin.ComputeIdentityDigest();
        if (!string.Equals(computedDigest, expectedIdentityDigest, StringComparison.Ordinal))
            return PolicyEvaluation.Deny(PolicyOutcome.StaleRevision, "policy.agent_identity_digest_mismatch");

        if (!pin.Enabled)
            return Deny("policy.agent_disabled");

        if (pin.Entitlement != Entitlement.Permitted)
            return Deny("policy.entitlement_not_permitted");

        if (pin.Terms != TermsAttestation.Permitted)
            return Deny("policy.provider_terms_unverified");

        if (pin.Billing == BillingMode.LocalOperatorOwned && pin.PaidApiExplicitOptIn)
            return Deny("policy.local_billing_paid_optin_conflict");

        if (runtimeAdvertisement is not null)
        {
            try { runtimeAdvertisement.Validate(); }
            catch (ContractException) { return Deny("policy.advertisement_invalid"); }

            // Runtime advertisement may narrow, never widen, the enrolled capability ceiling.
            if (!runtimeAdvertisement.Capabilities.All(c => pin.AdvertisedCapabilities.Contains(c, StringComparer.Ordinal)))
                return Deny("policy.advertisement_exceeds_enrollment_ceiling");
            effectiveAdvertised = runtimeAdvertisement.Capabilities;
        }
        else
        {
            effectiveAdvertised = pin.AdvertisedCapabilities;
        }

        return PolicyEvaluation.Allow("policy.agent_pin_valid", [], []);
    }

    static PolicyEvaluation CheckBillingForCell(CapabilityMatrixCell cell, AgentPolicyPin pin)
    {
        if (pin.Billing == BillingMode.ExplicitPaidApi &&
            (!cell.AllowsPaidApiOptIn || !pin.PaidApiExplicitOptIn))
            return Deny("policy.paid_route_unapproved");

        if (pin.Billing == BillingMode.LocalOperatorOwned)
        {
            if (pin.PaidApiExplicitOptIn)
                return Deny("policy.local_billing_paid_optin_conflict");
            if (!cell.AllowsLocalOperatorOwned)
                return Deny("policy.pilot_local_billing_disabled");
        }

        return PolicyEvaluation.Allow("policy.billing_ok", [], []);
    }

    static PolicyEvaluation CheckIsolationAndRisks(
        CapabilityMatrixCell cell,
        Classification classification,
        AgentPolicyPin pin,
        int activeRoomsOnHost,
        int activeTurnsOnSeat,
        ImmutableArray<string> requiredCapabilities)
    {
        if (activeRoomsOnHost < 1 || activeTurnsOnSeat < 1)
            return Deny("policy.invalid_concurrency_count");

        if (pin.Isolation == IsolationTier.Unverified)
            return Deny("policy.isolation_unverified");

        if (pin.Isolation < cell.RequiredMinimumIsolation)
            return Deny("policy.isolation_insufficient");

        // Reused ReadOnlyPilotSeat accounts cannot run concurrent rooms or overlapping seat turns.
        if (pin.Isolation == IsolationTier.ReadOnlyPilotSeat && (activeRoomsOnHost > 1 || activeTurnsOnSeat > 1))
            return Deny("policy.seat_reuse_concurrency_denied");

        if (requiredCapabilities.Any(CapabilityMatrix.RequiresPerPairIsolation) &&
            pin.Isolation < IsolationTier.PerPairIsolated)
            return Deny("policy.isolation_per_pair_required");

        if (cell.RequiresFilesystemQuotaForWrite &&
            requiredCapabilities.Any(CapabilityMatrix.RequiresFilesystemQuota) &&
            !pin.HasFilesystemQuota)
            return Deny("policy.filesystem_quota_required");

        // S6: Fail-closed allowlist for invisible tool-call blind sides.
        var blindSide = CapabilityMatrix.ClassifyExecutionProfile(pin.ExecutionProfile);
        if (blindSide == ClientBlindSideClassification.KnownBlindSideRequiresRiskAcceptance)
        {
            if (!pin.AcceptedRisks.Contains(PolicyCapabilities.CodexApplyPatchReadsRisk, StringComparer.Ordinal))
                return Deny("policy.accepted_risk_missing");
            if (classification != Classification.NonSensitive ||
                requiredCapabilities.Contains(PolicyCapabilities.ToolsWrite, StringComparer.Ordinal))
                return Deny("policy.invisible_tool_blindside_denied");
        }
        else if (blindSide == ClientBlindSideClassification.UnattestedUnknown)
        {
            bool requestsTools = requiredCapabilities.Contains(PolicyCapabilities.ToolsRead, StringComparer.Ordinal) ||
                                 requiredCapabilities.Contains(PolicyCapabilities.ToolsWrite, StringComparer.Ordinal);
            if (classification != Classification.NonSensitive || requestsTools)
                return Deny("policy.profile_blindside_unattested");
        }

        return PolicyEvaluation.Allow("policy.isolation_verified", [], []);
    }

    static PolicyEvaluation CheckBudget(BudgetSnapshot? budget, ImmutableArray<string> requiredCapabilities)
    {
        if (budget is null) return Deny("policy.budget_missing");
        if (budget.MaxOutputTokens is < 1 or > 32768 ||
            budget.MaxToolCalls is < 0 or > 64 ||
            budget.MaxWallSeconds is < 1 or > 720)
            return Deny("policy.budget_bounds_invalid");

        bool hasToolCap = requiredCapabilities.Contains(PolicyCapabilities.ToolsRead, StringComparer.Ordinal) ||
                          requiredCapabilities.Contains(PolicyCapabilities.ToolsWrite, StringComparer.Ordinal);
        if (budget.MaxToolCalls > 0 && !hasToolCap)
            return Deny("policy.tool_budget_without_tool_capability");

        // S3: Unresolved unknown usage must never loosen limits or allow write/extended-limit escalation.
        if (budget.HasUnknownUsage &&
            (requiredCapabilities.Contains(PolicyCapabilities.ToolsWrite, StringComparer.Ordinal) ||
             requiredCapabilities.Contains(PolicyCapabilities.LimitsExtended, StringComparer.Ordinal)))
            return Deny("policy.unknown_usage_blocks_escalation");

        if (!budget.HasRoomCapacity || !budget.HasProviderCapacity)
            return Deny("policy.budget_exhausted");

        return PolicyEvaluation.Allow("policy.budget_ok", [], []);
    }

    ActiveGrantSnapshot ActivePolicySnapshot(GrantScope target)
    {
        var raw = grantAuthority.GetActiveSnapshot(target, clock.GetUtcNow());
        ImmutableArray<PolicyGrant> versionMatched = [.. raw.Grants
            .Where(g => string.Equals(g.PolicyVersion, options.ActivePolicyVersion, StringComparison.Ordinal))];
        return new ActiveGrantSnapshot(versionMatched, raw.GrantRevision);
    }

    PolicyEvaluation NegotiateThreeLayers(
        ImmutableArray<string> configured,
        ImmutableArray<string> advertised,
        ImmutableArray<string> matrixCeiling,
        GrantScope scope,
        ImmutableArray<string> required)
    {
        var snapshot = ActivePolicySnapshot(scope);
        return NegotiateWithGrants(configured, advertised, matrixCeiling, snapshot.Grants, required, snapshot.GrantRevision);
    }

    static PolicyEvaluation NegotiateWithGrants(
        ImmutableArray<string> configured,
        ImmutableArray<string> advertised,
        ImmutableArray<string> matrixCeiling,
        ImmutableArray<PolicyGrant> activeGrants,
        ImmutableArray<string> required,
        long grantRevision)
    {
        // Three-layer intersection: Configured ∩ Advertised ∩ LiveNonRevokedGrants, clamped to matrix ceiling.
        var grantedUnion = activeGrants.SelectMany(g => g.Capabilities).ToHashSet(StringComparer.Ordinal);
        var intersected = PolicyCapabilities.Intersect(configured, advertised, grantedUnion);
        var effective = PolicyCapabilities.Canonical(intersected.Where(c => matrixCeiling.Contains(c, StringComparer.Ordinal)));

        var missing = PolicyCapabilities.Canonical(required.Where(c => !effective.Contains(c, StringComparer.Ordinal)));
        if (!missing.IsEmpty)
            return PolicyEvaluation.Deny(PolicyOutcome.UnsupportedCapability, "policy.capability_not_negotiated", missing, grantRevision);

        var usedGrantIds = activeGrants
            .Where(g => g.Capabilities.Any(c => effective.Contains(c, StringComparer.Ordinal)))
            .Select(g => g.GrantId)
            .Distinct()
            .ToImmutableArray();

        return PolicyEvaluation.Allow("policy.permitted", effective, usedGrantIds, grantRevision);
    }

    static bool TryCanonical(ImmutableArray<string> input, out ImmutableArray<string> canonical)
    {
        canonical = [];
        if (input.IsDefault) return false;
        try
        {
            canonical = PolicyCapabilities.Canonical(input);
            return true;
        }
        catch (ContractException)
        {
            return false;
        }
    }

    static PolicyEvaluation Deny(string reasonCode) => PolicyEvaluation.Deny(PolicyOutcome.Denied, reasonCode);
}
