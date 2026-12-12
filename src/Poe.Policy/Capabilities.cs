using System.Collections.Immutable;
using System.Text.RegularExpressions;
using Poe.Contracts;

namespace Poe.Policy;

// Namespaced v2 capability codes aligned 1-to-1 with C26 (Poe.Contracts.V2.Capabilities at f48ba3b).
public static class PolicyCapabilities
{
    public const string TurnText = "turn.text";
    public const string TurnStructured = "turn.structured";
    public const string TurnStream = "turn.stream";
    public const string ToolsRead = "tools.read";
    public const string ToolsWrite = "tools.write";
    public const string MemoryProjectRead = "memory.project.read";
    public const string MemoryPersonalRead = "memory.personal.read";
    public const string SessionResume = "session.resume";
    public const string ArtifactsRead = "artifacts.read";
    public const string ArtifactsExport = "artifacts.export";
    public const string ParticipantsN = "rooms.participants.n";
    public const string LimitsExtended = "rooms.limits.extended";
    public const string StrategiesV2 = "rooms.strategies";
    public const string Delegation = "rooms.delegation";
    public const string NetworkEgress = "network.egress";

    // Aliases retained for caller convenience.
    public const string DelegationBounded = Delegation;
    public const string EgressApproved = NetworkEgress;

    public const int MaxCapabilitySet = 16;
    public const string CodexApplyPatchReadsRisk = "codex.apply_patch_reads";

    static readonly Regex Shape = new(@"\A[a-z][a-z0-9-]*(\.[a-z][a-z0-9-]*)+\z", RegexOptions.CultureInvariant);

    public static readonly ImmutableArray<string> AllDefined = Canonical([
        ArtifactsExport, ArtifactsRead,
        MemoryPersonalRead, MemoryProjectRead,
        NetworkEgress,
        Delegation, LimitsExtended, ParticipantsN, StrategiesV2,
        SessionResume,
        ToolsRead, ToolsWrite,
        TurnStream, TurnStructured, TurnText
    ]);

    public static readonly ImmutableArray<string> ReadOnlyPilotAllowed = Canonical([
        TurnText, TurnStructured
    ]);

    public static bool IsValidCode(string? code) =>
        code is { Length: > 2 and <= 64 } && Shape.IsMatch(code);

    public static void ValidateCode(string? code)
    {
        if (!IsValidCode(code)) throw new ContractException(ErrorCode.InvalidInput);
    }

    public static void ValidateSet(ImmutableArray<string> codes, int max = MaxCapabilitySet)
    {
        if (codes.IsDefault) throw new ContractException(ErrorCode.InvalidInput);
        if (codes.Length > max) throw new ContractException(ErrorCode.TooLarge);
        for (int i = 0; i < codes.Length; i++)
        {
            ValidateCode(codes[i]);
            if (i > 0 && string.CompareOrdinal(codes[i - 1], codes[i]) >= 0)
                throw new ContractException(ErrorCode.InvalidInput);
        }
    }

    public static ImmutableArray<string> Canonical(IEnumerable<string> codes)
    {
        ArgumentNullException.ThrowIfNull(codes);
        var sorted = codes.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToImmutableArray();
        foreach (var code in sorted) ValidateCode(code);
        return sorted;
    }

    public static ImmutableArray<string> Intersect(
        ImmutableArray<string> configured,
        ImmutableArray<string> advertised,
        IEnumerable<string> granted)
    {
        var advertisedSet = advertised.ToHashSet(StringComparer.Ordinal);
        var grantedSet = granted.ToHashSet(StringComparer.Ordinal);
        return Canonical(configured.Where(c => advertisedSet.Contains(c) && grantedSet.Contains(c)));
    }
}

public enum PolicyProfile
{
    ReadOnlyPilot = 0,
    V2BoundedExtension = 1
}

// Ordered containment strength. Higher isolation never relaxes explicit capability grants.
public enum IsolationTier
{
    Unverified = 0,
    ReadOnlyPilotSeat = 1,
    PerPairIsolated = 2,
    PerPairEgressFiltered = 3
}

public enum BillingMode
{
    Fixture = 0,
    Subscription = 1,
    ExplicitPaidApi = 2,
    // Operator-owned, exclusively local inference with no vendor charge (e.g. brokered Ollama).
    // Still subject to per-turn/room/provider resource limits (BudgetSnapshot), model/license
    // terms attestation, zero cloud/paid fallback, and LocalManagedOllamaGateway-only egress.
    LocalOperatorOwned = 3
}

public enum TermsAttestation
{
    Unverified = 0,
    Permitted = 1,
    Denied = 2
}

public enum ClientBlindSideClassification
{
    // Profile has been explicitly audited to have no invisible tool-call blind side.
    VerifiedNoBlindSide = 0,
    // Profile has a known, documented blind side (e.g. Codex 0.173.0 apply_patch read-before-refusal)
    // acceptable only in NonSensitive non-write turns with explicit owner risk acceptance.
    KnownBlindSideRequiresRiskAcceptance = 1,
    // Unknown or unattested execution profile: fails closed for tools and Private/Restricted rooms.
    UnattestedUnknown = 2
}

public sealed record CapabilityMatrixCell(
    PolicyProfile Profile,
    Classification Classification,
    IsolationTier RequiredMinimumIsolation,
    int MaxActiveRoomsOnHost,
    int MaxParticipants,
    bool AllowsPaidApiOptIn,
    bool RequiresFilesystemQuotaForWrite,
    ImmutableArray<string> CeilingCapabilities,
    bool AllowsLocalOperatorOwned = false);

// Declarative, fail-closed capability matrix separating the read-only pilot from bounded v2 extensions.
public static class CapabilityMatrix
{
    static readonly ImmutableHashSet<string> AuditedNoBlindSideProfiles = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "fixture.synthetic",
        "native.claude");

    static readonly ImmutableHashSet<string> KnownCodexBlindSideProfiles = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "native.codex");

    static readonly ImmutableArray<string> NonSensitiveV2Capabilities = PolicyCapabilities.AllDefined;
    static readonly ImmutableArray<string> PrivateV2Capabilities = PolicyCapabilities.AllDefined;

    // Restricted rooms exclude export, personal memory cross-read, write tools and persistent sessions.
    // Coordinator-managed local gateways still require explicit network.egress grants.
    static readonly ImmutableArray<string> RestrictedV2Capabilities = PolicyCapabilities.Canonical([
        PolicyCapabilities.TurnText,
        PolicyCapabilities.TurnStructured,
        PolicyCapabilities.ToolsRead,
        PolicyCapabilities.MemoryProjectRead,
        PolicyCapabilities.ArtifactsRead,
        PolicyCapabilities.NetworkEgress,
        PolicyCapabilities.ParticipantsN,
        PolicyCapabilities.StrategiesV2
    ]);

    public static CapabilityMatrixCell? Resolve(PolicyProfile profile, Classification classification)
    {
        if (!Enum.IsDefined(profile) || !Enum.IsDefined(classification)) return null;

        return (profile, classification) switch
        {
            // Read-only pilot strictly allows only NonSensitive rooms with 1 active room, 2 participants,
            // ReadOnlyPilotSeat (or stronger) isolation, zero tools/memory/sessions/export/egress-grants/paid API.
            (PolicyProfile.ReadOnlyPilot, Classification.NonSensitive) => new(
                PolicyProfile.ReadOnlyPilot,
                Classification.NonSensitive,
                IsolationTier.ReadOnlyPilotSeat,
                MaxActiveRoomsOnHost: 1,
                MaxParticipants: 2,
                AllowsPaidApiOptIn: false,
                RequiresFilesystemQuotaForWrite: true,
                CeilingCapabilities: PolicyCapabilities.ReadOnlyPilotAllowed,
                AllowsLocalOperatorOwned: false),

            // Read-only pilot never permits Private or Restricted rooms.
            (PolicyProfile.ReadOnlyPilot, Classification.Private) => null,
            (PolicyProfile.ReadOnlyPilot, Classification.Restricted) => null,

            // V2 bounded extensions: NonSensitive requires at least ReadOnlyPilotSeat for single-room
            // structured turns, and PerPairIsolated+ for tools, memory, sessions, delegation or concurrency.
            (PolicyProfile.V2BoundedExtension, Classification.NonSensitive) => new(
                PolicyProfile.V2BoundedExtension,
                Classification.NonSensitive,
                IsolationTier.ReadOnlyPilotSeat,
                MaxActiveRoomsOnHost: 4,
                MaxParticipants: 8,
                AllowsPaidApiOptIn: true,
                RequiresFilesystemQuotaForWrite: true,
                CeilingCapabilities: NonSensitiveV2Capabilities,
                AllowsLocalOperatorOwned: true),

            // Private rooms require per-(room, agent) isolation with OS egress filtering.
            (PolicyProfile.V2BoundedExtension, Classification.Private) => new(
                PolicyProfile.V2BoundedExtension,
                Classification.Private,
                IsolationTier.PerPairEgressFiltered,
                MaxActiveRoomsOnHost: 4,
                MaxParticipants: 8,
                AllowsPaidApiOptIn: true,
                RequiresFilesystemQuotaForWrite: true,
                CeilingCapabilities: PrivateV2Capabilities,
                AllowsLocalOperatorOwned: true),

            // Restricted rooms require per-pair egress-filtered isolation and narrow capability ceiling.
            (PolicyProfile.V2BoundedExtension, Classification.Restricted) => new(
                PolicyProfile.V2BoundedExtension,
                Classification.Restricted,
                IsolationTier.PerPairEgressFiltered,
                MaxActiveRoomsOnHost: 2,
                MaxParticipants: 4,
                AllowsPaidApiOptIn: false,
                RequiresFilesystemQuotaForWrite: true,
                CeilingCapabilities: RestrictedV2Capabilities,
                AllowsLocalOperatorOwned: true),

            _ => null
        };
    }

    // Capabilities that cannot run on a shared/reused ReadOnlyPilotSeat account because of
    // cross-room seat reuse, unrestricted pilot egress, or unisolated profile caches.
    public static bool RequiresPerPairIsolation(string capability) => capability is
        PolicyCapabilities.ToolsRead or
        PolicyCapabilities.ToolsWrite or
        PolicyCapabilities.MemoryProjectRead or
        PolicyCapabilities.MemoryPersonalRead or
        PolicyCapabilities.SessionResume or
        PolicyCapabilities.ArtifactsExport or
        PolicyCapabilities.Delegation;

    // Capabilities that require an OS-enforced filesystem quota on writable scratch/profile paths.
    public static bool RequiresFilesystemQuota(string capability) => capability is
        PolicyCapabilities.ToolsWrite or
        PolicyCapabilities.SessionResume;

    // Fail-closed allowlist for client blind-side classification (S6):
    // Only explicitly audited profiles ("fixture.synthetic", "native.claude") are treated as
    // free of invisible tool-call blind sides; "native.codex" requires explicit risk acceptance
    // and stays NonSensitive/non-write; any unknown profile (e.g. "native.codex-cli") fails closed.
    public static ClientBlindSideClassification ClassifyExecutionProfile(string executionProfile)
    {
        if (AuditedNoBlindSideProfiles.Contains(executionProfile))
            return ClientBlindSideClassification.VerifiedNoBlindSide;
        if (KnownCodexBlindSideProfiles.Contains(executionProfile))
            return ClientBlindSideClassification.KnownBlindSideRequiresRiskAcceptance;
        return ClientBlindSideClassification.UnattestedUnknown;
    }
}
