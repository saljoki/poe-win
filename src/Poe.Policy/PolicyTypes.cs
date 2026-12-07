using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Poe.Contracts;

namespace Poe.Policy;

public enum PolicyOutcome
{
    Permitted,
    WaitingApproval,
    Denied,
    StaleRevision,
    Unauthorized,
    UnsupportedCapability
}

public sealed record PolicyEvaluation(
    PolicyOutcome Outcome,
    string ReasonCode,
    ImmutableArray<string> EffectiveCapabilities,
    ImmutableArray<Guid> GrantIds,
    ImmutableArray<string> MissingCapabilities)
{
    public bool IsPermitted => Outcome == PolicyOutcome.Permitted;

    public static PolicyEvaluation Allow(string reasonCode, ImmutableArray<string> effective, ImmutableArray<Guid> grantIds) =>
        new(PolicyOutcome.Permitted, reasonCode, effective, grantIds, []);

    public static PolicyEvaluation Deny(PolicyOutcome outcome, string reasonCode, ImmutableArray<string> missing = default) =>
        new(outcome, reasonCode, [], [], missing.IsDefault ? [] : missing);
}

public enum PrincipalRole
{
    Operator = 0,
    HostCoordinator = 1,
    RoomAgent = 2
}

// Trusted host-authenticated principal. Never constructed from untrusted HTTP DTOs or model text.
public sealed record PrincipalBinding(
    Caller Caller,
    PrincipalRole Role,
    ImmutableArray<Guid> AllowedProjectIds,
    bool CanApproveActions = false)
{
    public bool IsValid =>
        Caller is not null &&
        Caller.ActorId != Guid.Empty &&
        Caller.ActorId != Message.SystemSenderId &&
        Enum.IsDefined(Role) &&
        !AllowedProjectIds.IsDefault &&
        AllowedProjectIds.All(id => id != Guid.Empty);

    public bool CoversProject(Guid? projectId) =>
        !projectId.HasValue || AllowedProjectIds.Contains(projectId.Value);
}

// Host-resolved enrollment pin for one registered agent. Distinct agents may share ProviderId
// and ProviderAccountRef; identity is always AgentId + EnrollmentRevision.
public sealed record AgentPolicyPin(
    Guid AgentId,
    Guid ProviderId,
    string? ProviderAccountRef,
    string ModelId,
    string ExecutionProfile,
    ImmutableArray<string> AdvertisedCapabilities,
    long EnrollmentRevision,
    bool Enabled,
    Entitlement Entitlement,
    TermsAttestation Terms,
    BillingMode Billing,
    bool PaidApiExplicitOptIn,
    IsolationTier Isolation,
    bool HasFilesystemQuota,
    ImmutableArray<string> AcceptedRisks)
{
    public void Validate()
    {
        if (AgentId == Guid.Empty || AgentId == Message.SystemSenderId || ProviderId == Guid.Empty)
            throw new ContractException(ErrorCode.InvalidInput);
        if (string.IsNullOrWhiteSpace(ModelId) || ModelId.Length > 128)
            throw new ContractException(ErrorCode.InvalidInput);
        if (string.IsNullOrWhiteSpace(ExecutionProfile) || ExecutionProfile.Length > 128)
            throw new ContractException(ErrorCode.InvalidInput);
        if (ProviderAccountRef is not null && (string.IsNullOrWhiteSpace(ProviderAccountRef) || ProviderAccountRef.Length > 128))
            throw new ContractException(ErrorCode.InvalidInput);
        PolicyCapabilities.ValidateSet(AdvertisedCapabilities, 32);
        if (EnrollmentRevision is < 1 or > Wire.MaxExactInteger)
            throw new ContractException(ErrorCode.InvalidInput);
        if (!Enum.IsDefined(Entitlement) || !Enum.IsDefined(Terms) || !Enum.IsDefined(Billing) || !Enum.IsDefined(Isolation))
            throw new ContractException(ErrorCode.InvalidInput);
        if (AcceptedRisks.IsDefault || AcceptedRisks.Any(string.IsNullOrWhiteSpace))
            throw new ContractException(ErrorCode.InvalidInput);
    }

    // Aligned with C26 AgentDescriptor.IdentityDigest(): excludes Enabled and Entitlement status,
    // pins AgentId, ProviderId, ProviderAccountRef, ModelId, ExecutionProfile, canonical capabilities,
    // and EnrollmentRevision.
    public string ComputeIdentityDigest()
    {
        Validate();
        return PolicyDigest.Of("agent-identity", new
        {
            AgentId,
            ProviderId,
            ProviderAccountRef,
            ModelId,
            ExecutionProfile,
            Capabilities = PolicyCapabilities.Canonical(AdvertisedCapabilities),
            EnrollmentRevision
        });
    }
}

public enum ResourceKind
{
    MemoryProject,
    MemoryPersonal,
    Tool,
    Artifact
}

public enum ResourceEffect
{
    Read,
    Write,
    Export
}

public sealed record ResourceScope(
    ResourceKind Kind,
    string ResourceId,
    ResourceEffect Effect,
    Guid? ProjectId = null,
    Guid? OwnerAgentId = null)
{
    public void Validate()
    {
        if (!Enum.IsDefined(Kind) || !Enum.IsDefined(Effect))
            throw new ContractException(ErrorCode.InvalidInput);
        if (string.IsNullOrWhiteSpace(ResourceId) || ResourceId.Length > 128)
            throw new ContractException(ErrorCode.InvalidInput);
        if (ProjectId == Guid.Empty || OwnerAgentId == Guid.Empty)
            throw new ContractException(ErrorCode.InvalidInput);
    }

    public bool Matches(ResourceKind kind, string resourceId, ResourceEffect effect, Guid? projectId = null, Guid? ownerAgentId = null) =>
        Kind == kind &&
        string.Equals(ResourceId, resourceId, StringComparison.Ordinal) &&
        Effect == effect &&
        (ProjectId is null || ProjectId == projectId) &&
        (OwnerAgentId is null || OwnerAgentId == ownerAgentId);
}

// Room-bound grant scope aligned with C26 GrantScope. A grant never spans rooms.
public sealed record GrantScope(Guid RoomId, Guid? TurnId, Guid? AgentId)
{
    public void Validate()
    {
        if (RoomId == Guid.Empty) throw new ContractException(ErrorCode.InvalidInput);
        if (TurnId == Guid.Empty || AgentId == Guid.Empty) throw new ContractException(ErrorCode.InvalidInput);
    }

    public bool Covers(GrantScope target) =>
        RoomId == target.RoomId &&
        (TurnId is null || TurnId == target.TurnId) &&
        (AgentId is null || AgentId == target.AgentId);
}

public sealed record PolicyGrant(
    Guid GrantId,
    GrantScope Scope,
    ImmutableArray<string> Capabilities,
    ImmutableArray<ResourceScope> Resources,
    string PolicyVersion,
    long Revision,
    DateTimeOffset ExpiresUtc)
{
    public void Validate()
    {
        if (GrantId == Guid.Empty) throw new ContractException(ErrorCode.InvalidInput);
        if (Scope is null) throw new ContractException(ErrorCode.InvalidInput);
        Scope.Validate();
        PolicyCapabilities.ValidateSet(Capabilities);
        if (Resources.IsDefault || Resources.Length > 32) throw new ContractException(ErrorCode.InvalidInput);
        if (Resources.Distinct().Count() != Resources.Length) throw new ContractException(ErrorCode.InvalidInput);
        foreach (var resource in Resources)
        {
            if (resource is null) throw new ContractException(ErrorCode.InvalidInput);
            resource.Validate();
            // Resource must be backed by its corresponding capability in the same grant.
            string needed = resource switch
            {
                { Kind: ResourceKind.Tool, Effect: ResourceEffect.Write } => PolicyCapabilities.ToolsWrite,
                { Kind: ResourceKind.Tool, Effect: ResourceEffect.Read } => PolicyCapabilities.ToolsRead,
                { Kind: ResourceKind.MemoryProject, Effect: ResourceEffect.Read } => PolicyCapabilities.MemoryProjectRead,
                { Kind: ResourceKind.MemoryPersonal, Effect: ResourceEffect.Read } => PolicyCapabilities.MemoryPersonalRead,
                { Kind: ResourceKind.Artifact, Effect: ResourceEffect.Read } => PolicyCapabilities.ArtifactsRead,
                { Kind: ResourceKind.Artifact, Effect: ResourceEffect.Export } => PolicyCapabilities.ArtifactsExport,
                _ => throw new ContractException(ErrorCode.Denied)
            };
            if (!Capabilities.Contains(needed, StringComparer.Ordinal))
                throw new ContractException(ErrorCode.InvalidInput);
        }
        if (string.IsNullOrWhiteSpace(PolicyVersion) || PolicyVersion.Length > 128)
            throw new ContractException(ErrorCode.InvalidInput);
        if (Revision is < 1 or > Wire.MaxExactInteger)
            throw new ContractException(ErrorCode.InvalidInput);
        if (ExpiresUtc == default || ExpiresUtc.Offset != TimeSpan.Zero)
            throw new ContractException(ErrorCode.InvalidInput);
    }

    public bool IsLive(DateTimeOffset now) => ExpiresUtc > now;
}

// Aligned with C26 ApprovalSubject: binds room, turn, agent identity digest, request digest,
// policy version, grant revision, enrollment revision and expected room version.
public sealed record ApprovalSubject(
    Guid RoomId,
    Guid TurnId,
    string AgentIdentityDigest,
    string RequestDigest,
    string PolicyVersion,
    long GrantRevision,
    long EnrollmentRevision,
    long ExpectedRoomVersion)
{
    public void Validate()
    {
        if (RoomId == Guid.Empty || TurnId == Guid.Empty) throw new ContractException(ErrorCode.InvalidInput);
        PolicyDigest.ValidateHex(AgentIdentityDigest);
        PolicyDigest.ValidateHex(RequestDigest);
        if (string.IsNullOrWhiteSpace(PolicyVersion) || PolicyVersion.Length > 128)
            throw new ContractException(ErrorCode.InvalidInput);
        if (GrantRevision is < 1 or > Wire.MaxExactInteger ||
            EnrollmentRevision is < 1 or > Wire.MaxExactInteger ||
            ExpectedRoomVersion is < 1 or > Wire.MaxExactInteger)
            throw new ContractException(ErrorCode.InvalidInput);
    }

    public string ComputeDigest()
    {
        Validate();
        return PolicyDigest.Of("approval-subject", this);
    }
}

public sealed record ApprovalRecord(
    Guid DecisionId,
    string SubjectDigest,
    Guid DecidedBy,
    DateTimeOffset ExpiresUtc,
    PolicyDecision Decision)
{
    public void Validate()
    {
        if (DecisionId == Guid.Empty || DecidedBy == Guid.Empty || DecidedBy == Message.SystemSenderId)
            throw new ContractException(ErrorCode.InvalidInput);
        PolicyDigest.ValidateHex(SubjectDigest);
        if (ExpiresUtc == default || ExpiresUtc.Offset != TimeSpan.Zero)
            throw new ContractException(ErrorCode.InvalidInput);
        if (!Enum.IsDefined(Decision))
            throw new ContractException(ErrorCode.InvalidInput);
    }
}

public static class PolicyApprovals
{
    // Recomputes the expected digest from trusted state; never trusts a requester-supplied digest.
    public static PolicyEvaluation Verify(
        ApprovalRecord? approval,
        ApprovalSubject trustedCurrentSubject,
        DateTimeOffset now,
        Guid expectedApproverId)
    {
        if (expectedApproverId == Guid.Empty || expectedApproverId == Message.SystemSenderId)
            return PolicyEvaluation.Deny(PolicyOutcome.Unauthorized, "policy.approver_invalid");
        if (approval is null)
            return PolicyEvaluation.Deny(PolicyOutcome.WaitingApproval, "policy.approval_required");

        try
        {
            approval.Validate();
            trustedCurrentSubject.Validate();
        }
        catch (ContractException)
        {
            return PolicyEvaluation.Deny(PolicyOutcome.Denied, "policy.approval_malformed");
        }

        if (approval.DecidedBy != expectedApproverId)
            return PolicyEvaluation.Deny(PolicyOutcome.Unauthorized, "policy.approver_unauthorized");

        string expectedDigest = trustedCurrentSubject.ComputeDigest();
        if (!string.Equals(approval.SubjectDigest, expectedDigest, StringComparison.Ordinal))
            return PolicyEvaluation.Deny(PolicyOutcome.StaleRevision, "policy.approval_stale_revision");

        if (approval.Decision != PolicyDecision.Permitted)
            return PolicyEvaluation.Deny(PolicyOutcome.Denied, "policy.approval_not_permitted");

        if (approval.ExpiresUtc <= now)
            return PolicyEvaluation.Deny(PolicyOutcome.Denied, "policy.approval_expired");

        return PolicyEvaluation.Allow("policy.approval_valid", [], []);
    }
}

public enum DestinationKind
{
    ExternalProvider,
    ExternalExport,
    LocalLoopbackHostApi,
    LocalRawOllama,
    LocalManagedOllamaGateway
}

public sealed record DestinationRule(
    string DestinationId,
    DestinationKind Kind,
    Classification MaxClassification,
    bool RequiresEgressIsolation,
    bool Approved);

public sealed record BudgetSnapshot(
    long RoomCap,
    long RoomConsumed,
    long ProviderCap,
    long ProviderConsumed,
    long RequestedCeiling,
    int MaxOutputTokens,
    int MaxToolCalls,
    int MaxWallSeconds,
    bool HasUnknownUsage)
{
    public bool HasRoomCapacity =>
        RoomCap > 0 && RequestedCeiling > 0 && RoomConsumed >= 0 && (RoomCap - RoomConsumed) >= RequestedCeiling;

    public bool HasProviderCapacity =>
        ProviderCap > 0 && RequestedCeiling > 0 && ProviderConsumed >= 0 && (ProviderCap - ProviderConsumed) >= RequestedCeiling;
}

public sealed record SessionBinding(
    Guid SessionId,
    Guid RoomId,
    Guid AgentId,
    long Revision,
    DateTimeOffset ExpiresUtc);

public sealed record ExportOrigin(
    Guid ProjectId,
    Guid RoomId,
    Guid TurnId,
    Guid ArtifactId,
    string Sha256,
    Classification Classification)
{
    public string ComputeRequestDigest(string destinationId)
    {
        if (ProjectId == Guid.Empty || RoomId == Guid.Empty || TurnId == Guid.Empty || ArtifactId == Guid.Empty)
            throw new ContractException(ErrorCode.InvalidInput);
        PolicyDigest.ValidateHex(Sha256);
        if (string.IsNullOrWhiteSpace(destinationId) || destinationId.Length > 128)
            throw new ContractException(ErrorCode.InvalidInput);
        if (!Enum.IsDefined(Classification))
            throw new ContractException(ErrorCode.InvalidInput);

        return PolicyDigest.Of("artifact-export", new
        {
            ProjectId,
            RoomId,
            TurnId,
            ArtifactId,
            Sha256,
            DestinationId = destinationId,
            Classification
        });
    }
}

public sealed record TurnAuthorizationRequest(
    Caller Caller,
    Guid? ProjectId,
    Guid RoomId,
    Guid TurnId,
    long ExpectedRoomVersion,
    long CurrentRoomVersion,
    RoomMode Mode,
    Classification Classification,
    string PolicyVersion,
    int ParticipantCount,
    int ActiveRoomsOnHost,
    int ActiveTurnsOnSeat,
    long ExpectedRegistryRevision,
    long CurrentRegistryRevision,
    AgentPolicyPin AgentPin,
    string ExpectedAgentIdentityDigest,
    long ExpectedEnrollmentRevision,
    ImmutableArray<Guid> AllowedProviderIds,
    ImmutableArray<string> ConfiguredFeatures,
    ImmutableArray<string> RequiredCapabilities,
    BudgetSnapshot Budget,
    bool IsFallbackFromSubscription = false);

public sealed record ToolAuthorizationRequest(
    Caller Caller,
    Guid? ProjectId,
    Guid RoomId,
    Guid TurnId,
    long ExpectedRoomVersion,
    long CurrentRoomVersion,
    Classification Classification,
    string PolicyVersion,
    AgentPolicyPin AgentPin,
    string ExpectedAgentIdentityDigest,
    long ExpectedEnrollmentRevision,
    ImmutableArray<string> ConfiguredFeatures,
    ToolRequest ToolRequest,
    int ToolCallsUsedInTurn,
    int MaxToolCallsInTurn,
    bool InitiatedByUntrustedText,
    ApprovalRecord? WriteApproval = null);

public sealed record MemoryAuthorizationRequest(
    Caller Caller,
    Guid ProjectId,
    Guid RoomId,
    Guid TurnId,
    Classification Classification,
    string PolicyVersion,
    AgentPolicyPin AgentPin,
    string ExpectedAgentIdentityDigest,
    long ExpectedEnrollmentRevision,
    ImmutableArray<string> ConfiguredFeatures,
    ResourceKind MemoryKind,
    string ResourceId,
    ResourceEffect Effect,
    Guid? ResourceProjectId,
    Guid? ResourceOwnerAgentId,
    bool PersonalScopeConsentGranted = false);

public sealed record DelegationAuthorizationRequest(
    Caller Caller,
    Guid? ProjectId,
    Guid RoomId,
    Guid TurnId,
    Classification Classification,
    string PolicyVersion,
    AgentPolicyPin DelegatorPin,
    string ExpectedDelegatorIdentityDigest,
    long ExpectedDelegatorEnrollmentRevision,
    Guid TargetAgentId,
    ImmutableArray<Guid> RoomParticipantIds,
    ImmutableArray<string> ConfiguredFeatures,
    ImmutableArray<string> DelegatorEffectiveCapabilities,
    ImmutableArray<string> RequestedCapabilities,
    int CurrentDepth,
    int MaxDepth,
    int CurrentFanOut,
    int MaxFanOut);

public sealed record SessionAuthorizationRequest(
    Caller Caller,
    Guid? ProjectId,
    Guid RoomId,
    Guid TurnId,
    Classification Classification,
    string PolicyVersion,
    AgentPolicyPin AgentPin,
    string ExpectedAgentIdentityDigest,
    long ExpectedEnrollmentRevision,
    ImmutableArray<string> ConfiguredFeatures,
    SessionBinding Handle,
    long ExpectedSessionRevision);

public sealed record ExportAuthorizationRequest(
    Caller Caller,
    long ExpectedRoomVersion,
    long CurrentRoomVersion,
    string PolicyVersion,
    AgentPolicyPin AgentPin,
    string ExpectedAgentIdentityDigest,
    long ExpectedEnrollmentRevision,
    ImmutableArray<string> ConfiguredFeatures,
    ExportOrigin StoredOrigin,
    ExportOrigin RequestedOrigin,
    string DestinationId,
    ApprovalRecord? ExportApproval);

public sealed record EgressAuthorizationRequest(
    Caller Caller,
    Guid RoomId,
    Classification Classification,
    IsolationTier Isolation,
    string DestinationId,
    bool FromProviderProcess);

public static class PolicyDigest
{
    static readonly JsonSerializerOptions CanonicalJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    public static void ValidateHex(string? hex)
    {
        if (hex is null || hex.Length != 64 || !hex.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f'))
            throw new ContractException(ErrorCode.InvalidInput);
    }

    public static string Of(string domain, object payload)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new { Domain = domain, Payload = payload }, CanonicalJson);
        return Convert.ToHexStringLower(SHA256.HashData(bytes));
    }
}
