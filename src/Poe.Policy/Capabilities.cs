using System.Collections.Immutable;
using System.Text.RegularExpressions;
using Poe.Contracts;

namespace Poe.Policy;

// Namespaced v2 capability codes aligned with C26 (Poe.Contracts.V2.Capabilities),
// plus C28 policy-gated export, delegation and egress capabilities.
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
    public const string DelegationBounded = "rooms.delegation";
    public const string EgressApproved = "network.egress";

    public const int MaxCapabilitySet = 16;
    public const string CodexApplyPatchReadsRisk = "codex.apply_patch_reads";

    static readonly Regex Shape = new(@"\A[a-z][a-z0-9-]*(\.[a-z][a-z0-9-]*)+\z", RegexOptions.CultureInvariant);

    public static readonly ImmutableArray<string> AllDefined = Canonical([
        TurnText, TurnStructured, TurnStream,
        ToolsRead, ToolsWrite,
        MemoryProjectRead, MemoryPersonalRead,
        SessionResume,
        ArtifactsRead, ArtifactsExport,
        ParticipantsN, LimitsExtended, StrategiesV2,
        DelegationBounded, EgressApproved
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
    ExplicitPaidApi = 2
}

public enum TermsAttestation
{
    Unverified = 0,
    Permitted = 1,
    Denied = 2
}

public sealed record CapabilityMatrixCell(
    PolicyProfile Profile,
    Classification Classification,
    IsolationTier RequiredMinimumIsolation,
    int MaxActiveRoomsOnHost,
    int MaxParticipants,
    bool AllowsPaidApiOptIn,
    bool RequiresFilesystemQuotaForWrite,
    ImmutableArray<string> CeilingCapabilities);

// Declarative, fail-closed capability matrix separating the read-only pilot from bounded v2 extensions.
public static class CapabilityMatrix
{
    static readonly ImmutableArray<string> NonSensitiveV2Capabilities = PolicyCapabilities.Canonical([
        PolicyCapabilities.TurnText,
        PolicyCapabilities.TurnStructured,
        PolicyCapabilities.TurnStream,
        PolicyCapabilities.ToolsRead,
        PolicyCapabilities.ToolsWrite,
        PolicyCapabilities.MemoryProjectRead,
        PolicyCapabilities.MemoryPersonalRead,
        PolicyCapabilities.SessionResume,
        PolicyCapabilities.ArtifactsRead,
        PolicyCapabilities.ArtifactsExport,
        PolicyCapabilities.ParticipantsN,
        PolicyCapabilities.LimitsExtended,
        PolicyCapabilities.StrategiesV2,
        PolicyCapabilities.DelegationBounded,
        PolicyCapabilities.EgressApproved
    ]);

    static readonly ImmutableArray<string> PrivateV2Capabilities = PolicyCapabilities.Canonical([
        PolicyCapabilities.TurnText,
        PolicyCapabilities.TurnStructured,
        PolicyCapabilities.TurnStream,
        PolicyCapabilities.ToolsRead,
        PolicyCapabilities.ToolsWrite,
        PolicyCapabilities.MemoryProjectRead,
        PolicyCapabilities.MemoryPersonalRead,
        PolicyCapabilities.SessionResume,
        PolicyCapabilities.ArtifactsRead,
        PolicyCapabilities.ArtifactsExport,
        PolicyCapabilities.ParticipantsN,
        PolicyCapabilities.LimitsExtended,
        PolicyCapabilities.StrategiesV2,
        PolicyCapabilities.DelegationBounded,
        PolicyCapabilities.EgressApproved
    ]);

    // Restricted rooms exclude automated external egress and personal-memory cross-read by default.
    static readonly ImmutableArray<string> RestrictedV2Capabilities = PolicyCapabilities.Canonical([
        PolicyCapabilities.TurnText,
        PolicyCapabilities.TurnStructured,
        PolicyCapabilities.ToolsRead,
        PolicyCapabilities.MemoryProjectRead,
        PolicyCapabilities.ArtifactsRead,
        PolicyCapabilities.ParticipantsN,
        PolicyCapabilities.StrategiesV2
    ]);

    public static CapabilityMatrixCell? Resolve(PolicyProfile profile, Classification classification)
    {
        if (!Enum.IsDefined(profile) || !Enum.IsDefined(classification)) return null;

        return (profile, classification) switch
        {
            // Read-only pilot strictly allows only NonSensitive rooms with 1 active room, 2 participants,
            // ReadOnlyPilotSeat (or stronger) isolation, zero tools/memory/sessions/export/paid API.
            (PolicyProfile.ReadOnlyPilot, Classification.NonSensitive) => new(
                PolicyProfile.ReadOnlyPilot,
                Classification.NonSensitive,
                IsolationTier.ReadOnlyPilotSeat,
                MaxActiveRoomsOnHost: 1,
                MaxParticipants: 2,
                AllowsPaidApiOptIn: false,
                RequiresFilesystemQuotaForWrite: true,
                CeilingCapabilities: PolicyCapabilities.ReadOnlyPilotAllowed),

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
                CeilingCapabilities: NonSensitiveV2Capabilities),

            // Private rooms require per-(room, agent) isolation with OS egress filtering.
            (PolicyProfile.V2BoundedExtension, Classification.Private) => new(
                PolicyProfile.V2BoundedExtension,
                Classification.Private,
                IsolationTier.PerPairEgressFiltered,
                MaxActiveRoomsOnHost: 4,
                MaxParticipants: 8,
                AllowsPaidApiOptIn: true,
                RequiresFilesystemQuotaForWrite: true,
                CeilingCapabilities: PrivateV2Capabilities),

            // Restricted rooms require per-pair egress-filtered isolation and narrow capability ceiling.
            (PolicyProfile.V2BoundedExtension, Classification.Restricted) => new(
                PolicyProfile.V2BoundedExtension,
                Classification.Restricted,
                IsolationTier.PerPairEgressFiltered,
                MaxActiveRoomsOnHost: 2,
                MaxParticipants: 4,
                AllowsPaidApiOptIn: false,
                RequiresFilesystemQuotaForWrite: true,
                CeilingCapabilities: RestrictedV2Capabilities),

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
        PolicyCapabilities.DelegationBounded;

    // Capabilities that require an OS-enforced filesystem quota on writable scratch/profile paths.
    public static bool RequiresFilesystemQuota(string capability) => capability is
        PolicyCapabilities.ToolsWrite or
        PolicyCapabilities.SessionResume;

    // Clients with known invisible tool calls (such as Codex 0.173.0 apply_patch read-before-refusal)
    // require explicit owner risk acceptance for NonSensitive read-only pilot turns and are refused
    // for Private/Restricted rooms or write-tool capabilities until upstream fixes are attested.
    public static bool HasKnownInvisibleToolBlindSide(string executionProfile) =>
        executionProfile.Equals("native.codex", StringComparison.Ordinal);
}
