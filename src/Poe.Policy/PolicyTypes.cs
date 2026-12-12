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

// Includes the atomic GrantRevision observed when evaluating grants/approvals (S5),
// allowing C27/brokers to compare-and-set at the moment of dispatch or export.
public sealed record PolicyEvaluation(
    PolicyOutcome Outcome,
    string ReasonCode,
    ImmutableArray<string> EffectiveCapabilities,
    ImmutableArray<Guid> GrantIds,
    ImmutableArray<string> MissingCapabilities,
    long GrantRevision = 0)
{
    public bool IsPermitted => Outcome == PolicyOutcome.Permitted;

    public static PolicyEvaluation Allow(
        string reasonCode,
        ImmutableArray<string> effective,
        ImmutableArray<Guid> grantIds,
        long grantRevision = 0) =>
        new(PolicyOutcome.Permitted, reasonCode, effective, grantIds, [], grantRevision);

    public static PolicyEvaluation Deny(
        PolicyOutcome outcome,
        string reasonCode,
        ImmutableArray<string> missing = default,
        long grantRevision = 0) =>
        new(outcome, reasonCode, [], [], missing.IsDefault ? [] : missing, grantRevision);
}

public enum PrincipalRole
{
    Operator = 0,
    HostCoordinator = 1,
    RoomAgent = 2
}

// Trusted host-authenticated principal. Never constructed from untrusted HTTP DTOs or model text.
// RoomAgent principals MUST be bound to a concrete room, agent and at least one project (B1).
public sealed record PrincipalBinding(
    Caller Caller,
    PrincipalRole Role,
    ImmutableArray<Guid> AllowedProjectIds,
    bool CanApproveActions = false,
    Guid? BoundRoomId = null,
    Guid? BoundAgentId = null)
{
    public bool IsValid =>
        Caller is not null &&
        Caller.ActorId != Guid.Empty &&
        Caller.ActorId != Message.SystemSenderId &&
        Enum.IsDefined(Role) &&
        !AllowedProjectIds.IsDefault &&
        AllowedProjectIds.All(id => id != Guid.Empty) &&
        BoundRoomId != Guid.Empty &&
        BoundAgentId != Guid.Empty &&
        BoundAgentId != Message.SystemSenderId &&
        (Role != PrincipalRole.RoomAgent || (BoundRoomId.HasValue && BoundAgentId.HasValue && AllowedProjectIds.Length > 0));

    public bool CoversProject(Guid? projectId) =>
        !projectId.HasValue || AllowedProjectIds.Contains(projectId.Value);

    public bool CoversRoom(Guid roomId) =>
        Role != PrincipalRole.RoomAgent || (BoundRoomId.HasValue && BoundRoomId.Value == roomId);

    public bool CoversAgent(Guid agentId) =>
        Role != PrincipalRole.RoomAgent || (BoundAgentId.HasValue && BoundAgentId.Value == agentId);
}

// Host-resolved enrollment pin for one registered agent. C27 populates this exclusively from
// protected registry and host-attestation stores, never from caller DTOs or provider output (S2).
// Per C26 f48ba3b, IdentityDigest() covers AgentId, ProviderId, ProviderAccountRef, ModelId,
// ExecutionProfile, Capabilities (enrollment ceiling), and EnrollmentRevision; policy-only
// attestations (Terms, Billing, PaidApiExplicitOptIn, Isolation, HasFilesystemQuota, AcceptedRisks)
// stay outside the wire identity digest and come from trusted host state.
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
        PolicyCode.Validate(ExecutionProfile);
        if (ProviderAccountRef is not null) PolicyCode.Validate(ProviderAccountRef);
        PolicyCapabilities.ValidateSet(AdvertisedCapabilities, 32);
        if (EnrollmentRevision is < 1 or > Wire.MaxExactInteger)
            throw new ContractException(ErrorCode.InvalidInput);
        if (!Enum.IsDefined(Entitlement) || !Enum.IsDefined(Terms) || !Enum.IsDefined(Billing) || !Enum.IsDefined(Isolation))
            throw new ContractException(ErrorCode.InvalidInput);
        if (AcceptedRisks.IsDefault || AcceptedRisks.Any(r => !PolicyCode.IsValid(r)))
            throw new ContractException(ErrorCode.InvalidInput);
    }

    // Byte-for-byte identical to C26 AgentDescriptor.IdentityDigest() at f48ba3b.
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

// Runtime component advertisement aligned with C26 CapabilityAdvertisement (f48ba3b).
// Kept distinct from the enrollment capability ceiling so a runtime adapter can narrow,
// never widen, its host-enrolled ceiling.
public sealed record RuntimeCapabilityAdvertisement(
    string ComponentId,
    long Revision,
    ImmutableArray<string> Capabilities)
{
    public void Validate()
    {
        PolicyCode.Validate(ComponentId);
        if (Revision is < 1 or > Wire.MaxExactInteger)
            throw new ContractException(ErrorCode.InvalidInput);
        PolicyCapabilities.ValidateSet(Capabilities, 32);
    }
}

// Aligned 1-to-1 with C26 f48ba3b ResourceKind / ResourceEffect / ResourceScope.
public enum ResourceKind
{
    MemoryProject,
    MemoryPersonal,
    Tool,
    Artifact,
    Destination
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
        PolicyCode.Validate(ResourceId);
        if (ProjectId == Guid.Empty || OwnerAgentId == Guid.Empty)
            throw new ContractException(ErrorCode.InvalidInput);

        bool validCombination = Kind switch
        {
            ResourceKind.MemoryProject => Effect == ResourceEffect.Read && ProjectId != null && OwnerAgentId == null,
            ResourceKind.MemoryPersonal => Effect == ResourceEffect.Read && OwnerAgentId != null,
            ResourceKind.Tool => Effect is ResourceEffect.Read or ResourceEffect.Write && OwnerAgentId == null,
            ResourceKind.Artifact => Effect is ResourceEffect.Read or ResourceEffect.Export && OwnerAgentId == null,
            ResourceKind.Destination => Effect == ResourceEffect.Export && ProjectId == null && OwnerAgentId == null,
            _ => false
        };
        if (!validCombination)
            throw new ContractException(ErrorCode.InvalidInput);
    }

    public string RequiredCapability => Kind switch
    {
        ResourceKind.MemoryProject => PolicyCapabilities.MemoryProjectRead,
        ResourceKind.MemoryPersonal => PolicyCapabilities.MemoryPersonalRead,
        ResourceKind.Tool => Effect == ResourceEffect.Write ? PolicyCapabilities.ToolsWrite : PolicyCapabilities.ToolsRead,
        ResourceKind.Artifact => Effect == ResourceEffect.Export ? PolicyCapabilities.ArtifactsExport : PolicyCapabilities.ArtifactsRead,
        ResourceKind.Destination => PolicyCapabilities.NetworkEgress,
        _ => throw new ContractException(ErrorCode.InvalidInput)
    };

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
            if (!Capabilities.Contains(resource.RequiredCapability, StringComparer.Ordinal))
                throw new ContractException(ErrorCode.InvalidInput);
            // Aligned with C26 f48ba3b: personal memory may only be granted to its owner, never room-wide.
            if (resource.Kind == ResourceKind.MemoryPersonal && Scope.AgentId != resource.OwnerAgentId)
                throw new ContractException(ErrorCode.InvalidInput);
        }
        PolicyCode.Validate(PolicyVersion);
        if (Revision is < 1 or > Wire.MaxExactInteger)
            throw new ContractException(ErrorCode.InvalidInput);
        if (ExpiresUtc == default || ExpiresUtc.Offset != TimeSpan.Zero)
            throw new ContractException(ErrorCode.InvalidInput);
    }

    public bool IsLive(DateTimeOffset now) => ExpiresUtc > now;
}

// Byte-for-byte identical to C26 ApprovalSubject (f48ba3b).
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
        PolicyCode.Validate(PolicyVersion);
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
    public static readonly TimeSpan MaxApprovalTtl = TimeSpan.FromHours(24);

    // Recomputes the expected digest from trusted state; never trusts a requester-supplied digest.
    public static PolicyEvaluation Verify(
        ApprovalRecord? approval,
        ApprovalSubject trustedCurrentSubject,
        DateTimeOffset now,
        Guid expectedApproverId,
        long grantRevision = 0)
    {
        if (expectedApproverId == Guid.Empty || expectedApproverId == Message.SystemSenderId)
            return PolicyEvaluation.Deny(PolicyOutcome.Unauthorized, "policy.approver_invalid", grantRevision: grantRevision);
        if (approval is null)
            return PolicyEvaluation.Deny(PolicyOutcome.WaitingApproval, "policy.approval_required", grantRevision: grantRevision);

        try
        {
            approval.Validate();
            trustedCurrentSubject.Validate();
        }
        catch (ContractException)
        {
            return PolicyEvaluation.Deny(PolicyOutcome.Denied, "policy.approval_malformed", grantRevision: grantRevision);
        }

        if (approval.DecidedBy != expectedApproverId)
            return PolicyEvaluation.Deny(PolicyOutcome.Unauthorized, "policy.approver_unauthorized", grantRevision: grantRevision);

        string expectedDigest = trustedCurrentSubject.ComputeDigest();
        if (!string.Equals(approval.SubjectDigest, expectedDigest, StringComparison.Ordinal))
            return PolicyEvaluation.Deny(PolicyOutcome.StaleRevision, "policy.approval_stale_revision", grantRevision: grantRevision);

        if (approval.Decision != PolicyDecision.Permitted)
            return PolicyEvaluation.Deny(PolicyOutcome.Denied, "policy.approval_not_permitted", grantRevision: grantRevision);

        if (approval.ExpiresUtc <= now)
            return PolicyEvaluation.Deny(PolicyOutcome.Denied, "policy.approval_expired", grantRevision: grantRevision);

        if (approval.ExpiresUtc - now > MaxApprovalTtl)
            return PolicyEvaluation.Deny(PolicyOutcome.Denied, "policy.approval_ttl_exceeded", grantRevision: grantRevision);

        return PolicyEvaluation.Allow("policy.approval_valid", [], [], grantRevision);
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
        PolicyCode.Validate(destinationId);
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

// Host-populated requests (C27 fills pins, revisions, classifications, concurrency counts,
// budgets and untrusted-text provenance strictly from protected stores/runtime attestations).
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
    bool IsFallbackFromSubscription = false,
    RuntimeCapabilityAdvertisement? RuntimeAdvertisement = null);

// InitiatedByUntrustedText may be false ONLY when the host verified the tool request came
// from a structured protocol turn bound to an active turn grant with validated typed arguments
// (never from free-form peer text, links, or embedded "approval" text in room context).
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
    int BudgetMaxToolCalls,
    bool InitiatedByUntrustedText,
    bool HasUnknownUsage = false,
    ApprovalRecord? WriteApproval = null,
    RuntimeCapabilityAdvertisement? RuntimeAdvertisement = null);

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
    bool PersonalScopeConsentGranted = false,
    RuntimeCapabilityAdvertisement? RuntimeAdvertisement = null);

// B2: Delegator effective capabilities are computed exclusively from live grants (never caller-supplied);
// TargetPin is validated for enablement, entitlement, terms, isolation, blind-side allowlist and advertised capabilities.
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
    AgentPolicyPin TargetPin,
    string ExpectedTargetIdentityDigest,
    long ExpectedTargetEnrollmentRevision,
    ImmutableArray<Guid> RoomParticipantIds,
    ImmutableArray<string> ConfiguredFeatures,
    ImmutableArray<string> RequestedCapabilities,
    int CurrentDepth,
    int MaxDepth,
    int CurrentFanOut,
    int MaxFanOut,
    int ActiveRoomsOnHost = 1,
    int ActiveTurnsOnSeat = 1,
    RuntimeCapabilityAdvertisement? DelegatorAdvertisement = null,
    RuntimeCapabilityAdvertisement? TargetAdvertisement = null);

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
    long ExpectedSessionRevision,
    RuntimeCapabilityAdvertisement? RuntimeAdvertisement = null);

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
    ApprovalRecord? ExportApproval,
    RuntimeCapabilityAdvertisement? RuntimeAdvertisement = null);

// B1 + #108: Egress is bound to (ProjectId, RoomId, TurnId, AgentPin, PolicyVersion), resolved against
// CapabilityMatrix, requires a live network.egress grant naming DestinationId, and denies
// ExternalExport, LocalLoopbackHostApi, and LocalRawOllama for every caller regardless of principal or flag.
public sealed record EgressAuthorizationRequest(
    Caller Caller,
    Guid? ProjectId,
    Guid RoomId,
    Guid? TurnId,
    string PolicyVersion,
    Classification Classification,
    AgentPolicyPin AgentPin,
    string ExpectedAgentIdentityDigest,
    long ExpectedEnrollmentRevision,
    ImmutableArray<string> ConfiguredFeatures,
    string DestinationId,
    bool FromProviderProcess,
    int ActiveRoomsOnHost = 1,
    int ActiveTurnsOnSeat = 1,
    RuntimeCapabilityAdvertisement? RuntimeAdvertisement = null);

public static class PolicyCode
{
    public static bool IsValid(string? value) =>
        value is { Length: >= 1 and <= 128 } &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_');

    public static void Validate(string? value)
    {
        if (!IsValid(value)) throw new ContractException(ErrorCode.InvalidInput);
    }
}

// Byte-for-byte compatible with C26 Poe.Contracts.V2.Digest (f48ba3b):
// SHA-256 lowercase hex over canonical compact JSON of { schemaVersion: 2, kind, data }
// using the exact same serialization rules as Wire.Options.
public static class PolicyDigest
{
    public const int SchemaVersion = 2;

    static readonly JsonSerializerOptions WireCompatibleOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        MaxDepth = 32,
        Converters = { new PolicyUtcTimestampConverter(), new PolicyEnumConverterFactory() }
    };

    public static void ValidateHex(string? hex)
    {
        if (hex is null || hex.Length != 64 || !hex.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f'))
            throw new ContractException(ErrorCode.InvalidInput);
    }

    public static string Of(string kind, object data)
    {
        PolicyCode.Validate(kind);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(
            new { SchemaVersion, Kind = kind, Data = data },
            WireCompatibleOptions);
        return Convert.ToHexStringLower(SHA256.HashData(bytes));
    }

    sealed class PolicyUtcTimestampConverter : JsonConverter<DateTimeOffset>
    {
        public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            throw new NotSupportedException();

        public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options)
        {
            if (value == default || value.Offset != TimeSpan.Zero)
                throw new ContractException(ErrorCode.InvalidInput);
            writer.WriteStringValue(value.UtcDateTime);
        }
    }

    sealed class PolicyEnumConverterFactory : JsonConverterFactory
    {
        public override bool CanConvert(Type typeToConvert) => typeToConvert.IsEnum;
        public override JsonConverter CreateConverter(Type typeToConvert, JsonSerializerOptions options) =>
            (JsonConverter)Activator.CreateInstance(typeof(PolicyEnumConverter<>).MakeGenericType(typeToConvert))!;
    }

    sealed class PolicyEnumConverter<T> : JsonConverter<T> where T : struct, Enum
    {
        public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            throw new NotSupportedException();

        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options)
        {
            if (!Enum.IsDefined(value)) throw new ContractException(ErrorCode.InvalidInput);
            writer.WriteStringValue(JsonNamingPolicy.CamelCase.ConvertName(value.ToString()));
        }
    }
}
