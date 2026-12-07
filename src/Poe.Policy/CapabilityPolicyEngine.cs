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
// Never relaxes the v1 read-only pilot contract; never derives grants from host config or
// component advertisements; never authorizes paid fallback automatically.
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
        if (string.IsNullOrWhiteSpace(options.ActivePolicyVersion) || options.ActivePolicyVersion.Length > 128)
            throw new ArgumentException("Active policy version is required.", nameof(options));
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
            if (destination is null || string.IsNullOrWhiteSpace(destination.DestinationId) ||
                destination.DestinationId.Length > 128 || !Enum.IsDefined(destination.Kind) ||
                !Enum.IsDefined(destination.MaxClassification))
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

        var auth = CheckPrincipal(request.Caller, request.ProjectId, PrincipalRole.Operator, PrincipalRole.HostCoordinator);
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

        var pinCheck = CheckAgentPin(request.AgentPin, request.ExpectedAgentIdentityDigest, request.ExpectedEnrollmentRevision);
        if (!pinCheck.IsPermitted) return pinCheck;

        if (request.AllowedProviderIds.IsDefault || !request.AllowedProviderIds.Contains(request.AgentPin.ProviderId))
            return Deny("policy.provider_not_allowed_in_room");

        // Never allow automatic paid fallback under any profile or budget state.
        if (request.IsFallbackFromSubscription)
            return Deny("policy.paid_fallback_denied");

        if (request.AgentPin.Billing == BillingMode.ExplicitPaidApi &&
            (!cell.AllowsPaidApiOptIn || !request.AgentPin.PaidApiExplicitOptIn))
            return Deny("policy.paid_route_unapproved");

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

        // Fail-closed budget gate: missing/zero/exhausted caps deny work without paid fallback.
        var budgetCheck = CheckBudget(request.Budget, required);
        if (!budgetCheck.IsPermitted) return budgetCheck;

        // Check required capabilities against matrix ceiling first.
        var disallowedByMatrix = PolicyCapabilities.Canonical(required.Where(c => !cell.CeilingCapabilities.Contains(c, StringComparer.Ordinal)));
        if (!disallowedByMatrix.IsEmpty)
            return PolicyEvaluation.Deny(PolicyOutcome.Denied, "policy.capability_exceeds_profile_ceiling", disallowedByMatrix);

        var scope = new GrantScope(request.RoomId, request.TurnId, request.AgentPin.AgentId);
        return NegotiateThreeLayers(configured, request.AgentPin.AdvertisedCapabilities, cell.CeilingCapabilities, scope, required);
    }

    public PolicyEvaluation AuthorizeTool(ToolAuthorizationRequest request)
    {
        if (request is null || request.ToolRequest is null) return Deny("policy.invalid_request");
        if (request.RoomId == Guid.Empty || request.TurnId == Guid.Empty || request.ProjectId == Guid.Empty)
            return Deny("policy.invalid_scope");

        // Confused-deputy guard: untrusted peer/model text never authorizes or approves tool execution.
        if (request.InitiatedByUntrustedText)
            return Deny("policy.confused_deputy_untrusted_text");

        var auth = CheckPrincipal(request.Caller, request.ProjectId, PrincipalRole.Operator, PrincipalRole.HostCoordinator);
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

        var pinCheck = CheckAgentPin(request.AgentPin, request.ExpectedAgentIdentityDigest, request.ExpectedEnrollmentRevision);
        if (!pinCheck.IsPermitted) return pinCheck;

        if (request.ToolRequest.AgentId != request.AgentPin.AgentId)
            return PolicyEvaluation.Deny(PolicyOutcome.Unauthorized, "policy.spoofed_tool_agent");

        if (request.MaxToolCallsInTurn < 1 || request.ToolCallsUsedInTurn < 0 || request.ToolCallsUsedInTurn >= request.MaxToolCallsInTurn)
            return Deny("policy.tool_call_budget_exceeded");

        var cell = CapabilityMatrix.Resolve(options.Profile, request.Classification);
        if (cell is null) return Deny("policy.classification_denied_for_profile");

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
        var activeGrants = ActivePolicyGrants(targetScope);

        // Must have an active, non-revoked grant that specifically names this tool and effect.
        var matchingGrants = activeGrants
            .Where(g => g.Capabilities.Contains(requiredCap, StringComparer.Ordinal) &&
                        g.Resources.Any(r => r.Matches(ResourceKind.Tool, request.ToolRequest.ToolId, requiredEffect, request.ProjectId)))
            .ToImmutableArray();
        if (matchingGrants.IsEmpty)
            return Deny("policy.tool_grant_missing");

        var negotiated = NegotiateWithGrants(configured, request.AgentPin.AdvertisedCapabilities, cell.CeilingCapabilities, matchingGrants, required);
        if (!negotiated.IsPermitted) return negotiated;

        if (request.ToolRequest.RequestedEffect == ToolEffect.Write)
        {
            long currentGrantRev = grantAuthority.CurrentRevision(request.RoomId, request.AgentPin.AgentId);
            if (currentGrantRev < 1) return Deny("policy.grant_revision_missing");

            var subject = new ApprovalSubject(
                request.RoomId,
                request.TurnId,
                request.AgentPin.ComputeIdentityDigest(),
                request.ToolRequest.ComputeDigest(),
                options.ActivePolicyVersion,
                currentGrantRev,
                request.AgentPin.EnrollmentRevision,
                request.CurrentRoomVersion);

            var approvalCheck = PolicyApprovals.Verify(request.WriteApproval, subject, clock.GetUtcNow(), options.ApproverActorId);
            if (!approvalCheck.IsPermitted) return approvalCheck;
        }

        return negotiated;
    }

    public PolicyEvaluation AuthorizeMemory(MemoryAuthorizationRequest request)
    {
        if (request is null) return Deny("policy.invalid_request");
        if (request.ProjectId == Guid.Empty || request.RoomId == Guid.Empty || request.TurnId == Guid.Empty ||
            string.IsNullOrWhiteSpace(request.ResourceId))
            return Deny("policy.invalid_scope");

        var auth = CheckPrincipal(request.Caller, request.ProjectId, PrincipalRole.Operator, PrincipalRole.HostCoordinator);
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

        var pinCheck = CheckAgentPin(request.AgentPin, request.ExpectedAgentIdentityDigest, request.ExpectedEnrollmentRevision);
        if (!pinCheck.IsPermitted) return pinCheck;

        // Enforce strict project and personal memory boundaries.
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
        var activeGrants = ActivePolicyGrants(targetScope);

        var matchingGrants = activeGrants
            .Where(g => g.Capabilities.Contains(requiredCap, StringComparer.Ordinal) &&
                        g.Resources.Any(r => r.Matches(
                            request.MemoryKind,
                            request.ResourceId,
                            ResourceEffect.Read,
                            request.MemoryKind == ResourceKind.MemoryProject ? request.ProjectId : null,
                            request.MemoryKind == ResourceKind.MemoryPersonal ? request.AgentPin.AgentId : null)))
            .ToImmutableArray();
        if (matchingGrants.IsEmpty)
            return Deny("policy.memory_grant_missing");

        return NegotiateWithGrants(configured, request.AgentPin.AdvertisedCapabilities, cell.CeilingCapabilities, matchingGrants, required);
    }

    public PolicyEvaluation AuthorizeDelegation(DelegationAuthorizationRequest request)
    {
        if (request is null) return Deny("policy.invalid_request");
        if (request.RoomId == Guid.Empty || request.TurnId == Guid.Empty || request.TargetAgentId == Guid.Empty ||
            request.ProjectId == Guid.Empty)
            return Deny("policy.invalid_scope");

        var auth = CheckPrincipal(request.Caller, request.ProjectId, PrincipalRole.Operator, PrincipalRole.HostCoordinator);
        if (!auth.IsPermitted) return auth;

        if (options.Profile == PolicyProfile.ReadOnlyPilot)
            return Deny("policy.pilot_delegation_disabled");

        if (!string.Equals(request.PolicyVersion, options.ActivePolicyVersion, StringComparison.Ordinal))
            return PolicyEvaluation.Deny(PolicyOutcome.StaleRevision, "policy.version_mismatch");

        var pinCheck = CheckAgentPin(request.DelegatorPin, request.ExpectedDelegatorIdentityDigest, request.ExpectedDelegatorEnrollmentRevision);
        if (!pinCheck.IsPermitted) return pinCheck;

        if (request.TargetAgentId == request.DelegatorPin.AgentId || request.TargetAgentId == Message.SystemSenderId)
            return Deny("policy.delegation_self_or_system_denied");

        if (request.RoomParticipantIds.IsDefault ||
            !request.RoomParticipantIds.Contains(request.DelegatorPin.AgentId) ||
            !request.RoomParticipantIds.Contains(request.TargetAgentId))
            return Deny("policy.delegation_cross_room_target_denied");

        if (request.MaxDepth < 1 || request.CurrentDepth < 0 || request.CurrentDepth >= request.MaxDepth)
            return Deny("policy.delegation_depth_exceeded");
        if (request.MaxFanOut < 1 || request.CurrentFanOut < 0 || request.CurrentFanOut >= request.MaxFanOut)
            return Deny("policy.delegation_fanout_exceeded");

        if (!TryCanonical(request.ConfiguredFeatures, out var configured) ||
            !TryCanonical(request.DelegatorEffectiveCapabilities, out var delegatorCaps) ||
            !TryCanonical(request.RequestedCapabilities, out var requestedCaps))
            return Deny("policy.invalid_capabilities");

        // Confused-deputy guard: delegation can never escalate privileges beyond the delegator's
        // effective turn capabilities and can never delegate write tools, export, or personal memory.
        foreach (var cap in requestedCaps)
        {
            if (cap is PolicyCapabilities.ToolsWrite or PolicyCapabilities.ArtifactsExport or PolicyCapabilities.MemoryPersonalRead)
                return Deny("policy.delegation_privileged_capability_forbidden");
            if (!delegatorCaps.Contains(cap, StringComparer.Ordinal))
                return Deny("policy.delegation_privilege_escalation_denied");
        }

        var cell = CapabilityMatrix.Resolve(options.Profile, request.Classification);
        if (cell is null) return Deny("policy.classification_denied_for_profile");

        ImmutableArray<string> required = [PolicyCapabilities.DelegationBounded];
        var isolationCheck = CheckIsolationAndRisks(cell, request.Classification, request.DelegatorPin, 1, 1, required);
        if (!isolationCheck.IsPermitted) return isolationCheck;

        var scope = new GrantScope(request.RoomId, request.TurnId, request.DelegatorPin.AgentId);
        return NegotiateThreeLayers(configured, request.DelegatorPin.AdvertisedCapabilities, cell.CeilingCapabilities, scope, required);
    }

    public PolicyEvaluation AuthorizeSession(SessionAuthorizationRequest request)
    {
        if (request is null || request.Handle is null) return Deny("policy.invalid_request");
        if (request.RoomId == Guid.Empty || request.TurnId == Guid.Empty || request.ProjectId == Guid.Empty ||
            request.Handle.SessionId == Guid.Empty)
            return Deny("policy.invalid_scope");

        var auth = CheckPrincipal(request.Caller, request.ProjectId, PrincipalRole.Operator, PrincipalRole.HostCoordinator);
        if (!auth.IsPermitted) return auth;

        if (options.Profile == PolicyProfile.ReadOnlyPilot)
            return Deny("policy.pilot_session_resume_disabled");

        if (!string.Equals(request.PolicyVersion, options.ActivePolicyVersion, StringComparison.Ordinal))
            return PolicyEvaluation.Deny(PolicyOutcome.StaleRevision, "policy.version_mismatch");

        var pinCheck = CheckAgentPin(request.AgentPin, request.ExpectedAgentIdentityDigest, request.ExpectedEnrollmentRevision);
        if (!pinCheck.IsPermitted) return pinCheck;

        // Strict (RoomId, AgentId) session isolation.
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

        ImmutableArray<string> required = [PolicyCapabilities.SessionResume];
        if (!cell.CeilingCapabilities.Contains(PolicyCapabilities.SessionResume, StringComparer.Ordinal))
            return PolicyEvaluation.Deny(PolicyOutcome.Denied, "policy.capability_exceeds_profile_ceiling", required);

        var isolationCheck = CheckIsolationAndRisks(cell, request.Classification, request.AgentPin, 1, 1, required);
        if (!isolationCheck.IsPermitted) return isolationCheck;

        if (!TryCanonical(request.ConfiguredFeatures, out var configured))
            return Deny("policy.invalid_capabilities");

        var scope = new GrantScope(request.RoomId, request.TurnId, request.AgentPin.AgentId);
        return NegotiateThreeLayers(configured, request.AgentPin.AdvertisedCapabilities, cell.CeilingCapabilities, scope, required);
    }

    public PolicyEvaluation AuthorizeExport(ExportAuthorizationRequest request)
    {
        if (request is null || request.StoredOrigin is null || request.RequestedOrigin is null)
            return Deny("policy.invalid_request");

        var auth = CheckPrincipal(request.Caller, request.StoredOrigin.ProjectId, PrincipalRole.Operator, PrincipalRole.HostCoordinator);
        if (!auth.IsPermitted) return auth;

        if (options.Profile == PolicyProfile.ReadOnlyPilot)
            return Deny("policy.pilot_export_disabled");

        if (!string.Equals(request.PolicyVersion, options.ActivePolicyVersion, StringComparison.Ordinal))
            return PolicyEvaluation.Deny(PolicyOutcome.StaleRevision, "policy.version_mismatch");
        if (request.ExpectedRoomVersion < 1 || request.CurrentRoomVersion < 1 || request.ExpectedRoomVersion != request.CurrentRoomVersion)
            return PolicyEvaluation.Deny(PolicyOutcome.StaleRevision, "policy.room_version_stale");

        // Exact persisted origin and SHA-256 must match requested export target.
        if (request.StoredOrigin != request.RequestedOrigin)
            return Deny("policy.artifact_origin_mismatch");

        string exportDigest;
        try { exportDigest = request.StoredOrigin.ComputeRequestDigest(request.DestinationId); }
        catch (ContractException) { return Deny("policy.artifact_reference_invalid"); }

        var pinCheck = CheckAgentPin(request.AgentPin, request.ExpectedAgentIdentityDigest, request.ExpectedEnrollmentRevision);
        if (!pinCheck.IsPermitted) return pinCheck;

        var cell = CapabilityMatrix.Resolve(options.Profile, request.StoredOrigin.Classification);
        if (cell is null) return Deny("policy.classification_denied_for_profile");

        ImmutableArray<string> required = [PolicyCapabilities.ArtifactsExport];
        if (!cell.CeilingCapabilities.Contains(PolicyCapabilities.ArtifactsExport, StringComparer.Ordinal))
            return PolicyEvaluation.Deny(PolicyOutcome.Denied, "policy.capability_exceeds_profile_ceiling", required);

        var isolationCheck = CheckIsolationAndRisks(cell, request.StoredOrigin.Classification, request.AgentPin, 1, 1, required);
        if (!isolationCheck.IsPermitted) return isolationCheck;

        // Validate destination is an explicit export destination and passes egress policy before approval.
        if (!destinations.TryGetValue(request.DestinationId, out var destinationRule) ||
            destinationRule.Kind != DestinationKind.ExternalExport)
            return Deny("policy.export_destination_invalid");

        var egressCheck = AuthorizeEgress(new EgressAuthorizationRequest(
            request.Caller,
            request.StoredOrigin.RoomId,
            request.StoredOrigin.Classification,
            request.AgentPin.Isolation,
            request.DestinationId,
            FromProviderProcess: false));
        if (!egressCheck.IsPermitted) return egressCheck;

        if (!TryCanonical(request.ConfiguredFeatures, out var configured))
            return Deny("policy.invalid_capabilities");

        // Export requires an active, non-revoked grant with ArtifactsExport and exact ArtifactId ResourceScope.
        // Having only ArtifactsRead never authorizes export.
        var targetScope = new GrantScope(request.StoredOrigin.RoomId, request.StoredOrigin.TurnId, request.AgentPin.AgentId);
        var activeGrants = ActivePolicyGrants(targetScope);
        string artifactResourceId = request.StoredOrigin.ArtifactId.ToString("D");

        var matchingGrants = activeGrants
            .Where(g => g.Capabilities.Contains(PolicyCapabilities.ArtifactsExport, StringComparer.Ordinal) &&
                        g.Resources.Any(r => r.Matches(ResourceKind.Artifact, artifactResourceId, ResourceEffect.Export, request.StoredOrigin.ProjectId)))
            .ToImmutableArray();
        if (matchingGrants.IsEmpty)
            return Deny("policy.export_grant_missing");

        var negotiated = NegotiateWithGrants(configured, request.AgentPin.AdvertisedCapabilities, cell.CeilingCapabilities, matchingGrants, required);
        if (!negotiated.IsPermitted) return negotiated;

        // Recompute approval subject strictly from trusted stored origin, current GrantRevision,
        // pinned EnrollmentRevision, PolicyVersion and CurrentRoomVersion.
        long currentGrantRev = grantAuthority.CurrentRevision(request.StoredOrigin.RoomId, request.AgentPin.AgentId);
        if (currentGrantRev < 1) return Deny("policy.grant_revision_missing");

        var subject = new ApprovalSubject(
            request.StoredOrigin.RoomId,
            request.StoredOrigin.TurnId,
            request.AgentPin.ComputeIdentityDigest(),
            exportDigest,
            options.ActivePolicyVersion,
            currentGrantRev,
            request.AgentPin.EnrollmentRevision,
            request.CurrentRoomVersion);

        var approvalCheck = PolicyApprovals.Verify(request.ExportApproval, subject, clock.GetUtcNow(), options.ApproverActorId);
        if (!approvalCheck.IsPermitted) return approvalCheck;

        return negotiated;
    }

    public PolicyEvaluation AuthorizeEgress(EgressAuthorizationRequest request)
    {
        if (request is null || request.RoomId == Guid.Empty || string.IsNullOrWhiteSpace(request.DestinationId) ||
            !Enum.IsDefined(request.Classification) || !Enum.IsDefined(request.Isolation))
            return Deny("policy.invalid_egress_request");

        var auth = CheckPrincipal(request.Caller, null, PrincipalRole.Operator, PrincipalRole.HostCoordinator, PrincipalRole.RoomAgent);
        if (!auth.IsPermitted) return auth;

        if (!destinations.TryGetValue(request.DestinationId, out var rule))
            return Deny("policy.egress_destination_unknown");

        // Provider processes are unconditionally barred from local host loopback APIs and raw Ollama.
        if (request.FromProviderProcess &&
            rule.Kind is DestinationKind.LocalLoopbackHostApi or DestinationKind.LocalRawOllama)
            return Deny("policy.egress_local_boundary_denied");

        if (!rule.Approved)
            return Deny("policy.egress_destination_unapproved");

        if (request.Classification > rule.MaxClassification)
            return Deny("policy.egress_classification_exceeded");

        if (request.Isolation == IsolationTier.Unverified)
            return Deny("policy.isolation_unverified");

        if (rule.RequiresEgressIsolation && request.Isolation < IsolationTier.PerPairEgressFiltered)
            return Deny("policy.egress_isolation_required");

        if (request.Classification != Classification.NonSensitive &&
            rule.Kind is DestinationKind.ExternalProvider or DestinationKind.ExternalExport &&
            request.Isolation < IsolationTier.PerPairEgressFiltered)
            return Deny("policy.sensitive_egress_isolation_required");

        return PolicyEvaluation.Allow("policy.egress_permitted", [PolicyCapabilities.EgressApproved], []);
    }

    PolicyEvaluation CheckPrincipal(Caller? caller, Guid? projectId, params PrincipalRole[] allowedRoles)
    {
        if (caller is null || caller.ActorId == Guid.Empty || caller.ActorId == Message.SystemSenderId)
            return PolicyEvaluation.Deny(PolicyOutcome.Unauthorized, "policy.caller_unauthenticated");

        if (!principals.TryGetValue(caller.ActorId, out var binding))
            return PolicyEvaluation.Deny(PolicyOutcome.Unauthorized, "policy.caller_unknown");

        if (!allowedRoles.Contains(binding.Role))
            return PolicyEvaluation.Deny(PolicyOutcome.Unauthorized, "policy.caller_role_denied");

        if (!binding.CoversProject(projectId))
            return PolicyEvaluation.Deny(PolicyOutcome.Unauthorized, "policy.caller_project_denied");

        return PolicyEvaluation.Allow("policy.caller_authenticated", [], []);
    }

    static PolicyEvaluation CheckAgentPin(AgentPolicyPin? pin, string? expectedIdentityDigest, long expectedEnrollmentRevision)
    {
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

        return PolicyEvaluation.Allow("policy.agent_pin_valid", [], []);
    }

    static PolicyEvaluation CheckIsolationAndRisks(
        CapabilityMatrixCell cell,
        Classification classification,
        AgentPolicyPin pin,
        int activeRoomsOnHost,
        int activeTurnsOnSeat,
        ImmutableArray<string> requiredCapabilities)
    {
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

        // Codex invisible-call blind side (e.g. refused apply_patch reads before sandbox rejection).
        if (CapabilityMatrix.HasKnownInvisibleToolBlindSide(pin.ExecutionProfile))
        {
            if (!pin.AcceptedRisks.Contains(PolicyCapabilities.CodexApplyPatchReadsRisk, StringComparer.Ordinal))
                return Deny("policy.accepted_risk_missing");
            if (classification != Classification.NonSensitive ||
                requiredCapabilities.Contains(PolicyCapabilities.ToolsWrite, StringComparer.Ordinal))
                return Deny("policy.invisible_tool_blindside_denied");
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

        if (!budget.HasRoomCapacity || !budget.HasProviderCapacity)
            return Deny("policy.budget_exhausted");

        return PolicyEvaluation.Allow("policy.budget_ok", [], []);
    }

    ImmutableArray<PolicyGrant> ActivePolicyGrants(GrantScope target) =>
        [.. grantAuthority.GetActiveGrants(target, clock.GetUtcNow())
            .Where(g => string.Equals(g.PolicyVersion, options.ActivePolicyVersion, StringComparison.Ordinal))];

    PolicyEvaluation NegotiateThreeLayers(
        ImmutableArray<string> configured,
        ImmutableArray<string> advertised,
        ImmutableArray<string> matrixCeiling,
        GrantScope scope,
        ImmutableArray<string> required)
    {
        var activeGrants = ActivePolicyGrants(scope);
        return NegotiateWithGrants(configured, advertised, matrixCeiling, activeGrants, required);
    }

    static PolicyEvaluation NegotiateWithGrants(
        ImmutableArray<string> configured,
        ImmutableArray<string> advertised,
        ImmutableArray<string> matrixCeiling,
        ImmutableArray<PolicyGrant> activeGrants,
        ImmutableArray<string> required)
    {
        // Three-layer intersection: Configured ∩ Advertised ∩ LiveNonRevokedGrants, clamped to matrix ceiling.
        var grantedUnion = activeGrants.SelectMany(g => g.Capabilities).ToHashSet(StringComparer.Ordinal);
        var intersected = PolicyCapabilities.Intersect(configured, advertised, grantedUnion);
        var effective = PolicyCapabilities.Canonical(intersected.Where(c => matrixCeiling.Contains(c, StringComparer.Ordinal)));

        var missing = PolicyCapabilities.Canonical(required.Where(c => !effective.Contains(c, StringComparer.Ordinal)));
        if (!missing.IsEmpty)
            return PolicyEvaluation.Deny(PolicyOutcome.UnsupportedCapability, "policy.capability_not_negotiated", missing);

        var usedGrantIds = activeGrants
            .Where(g => g.Capabilities.Any(c => effective.Contains(c, StringComparer.Ordinal)))
            .Select(g => g.GrantId)
            .Distinct()
            .ToImmutableArray();

        return PolicyEvaluation.Allow("policy.permitted", effective, usedGrantIds);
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
