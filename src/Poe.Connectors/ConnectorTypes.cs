using System.Collections.Immutable;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Poe.Contracts;
using Poe.Policy;

namespace Poe.Connectors;

public enum ConnectorKind
{
    GitHubReadOnlyMetadata,
    ApprovedDocumentsReadOnly
}

public enum ConnectorAuthKind
{
    Fixture,
    OfficialOAuthApp,
    OfficialGitHubApp,
    OfficialServiceToken
}

public enum ConnectorStatus
{
    Success,
    Denied,
    WaitingApproval,
    Unauthorized,
    StaleRevision,
    RateLimited,
    NetworkFailed,
    Timeout,
    Unknown
}

/// <summary>
/// Host-populated principal authorization configuration for C32 management and query entrypoints.
/// Mirrors C28 PrincipalBinding so unauthorized or non-owner callers cannot register connectors,
/// record entitlements, issue grants, or probe grant existence.
/// </summary>
public sealed record ConnectorPrincipalPolicy(
    ImmutableArray<Guid> OwnerActorIds,
    ImmutableArray<PrincipalBinding> Principals)
{
    public void Validate()
    {
        if (OwnerActorIds.IsDefaultOrEmpty || Principals.IsDefaultOrEmpty)
            throw new ContractException(ErrorCode.InvalidInput);

        foreach (var ownerId in OwnerActorIds)
        {
            if (ownerId == Guid.Empty || ownerId == Message.SystemSenderId)
                throw new ContractException(ErrorCode.InvalidInput);
        }

        var seen = new HashSet<Guid>();
        foreach (var p in Principals)
        {
            if (p is null || !p.IsValid || !seen.Add(p.Caller.ActorId))
                throw new ContractException(ErrorCode.InvalidInput);
        }

        // Every designated owner must also be a valid Operator principal.
        foreach (var ownerId in OwnerActorIds)
        {
            var binding = Principals.FirstOrDefault(p => p.Caller.ActorId == ownerId);
            if (binding is null || binding.Role != PrincipalRole.Operator)
                throw new ContractException(ErrorCode.InvalidInput);
        }
    }
}

public sealed record ConnectorFeatureOptions(
    bool Enabled = false,
    bool AllowLiveConnectors = false,
    int MaxPageSize = 20,
    int MaxOutputBytes = 16 * 1024,
    int MaxRawTransportBytes = 64 * 1024,
    int MaxGrantHours = 24,
    int MaxEntitlementDays = 90,
    int MaxAuditEntries = 512,
    int MaxActiveGrants = 256,
    int MaxActiveEntitlements = 128,
    TimeSpan? TransportTimeout = null,
    ImmutableArray<string> AdditionalForbiddenRepositories = default)
{
    public const int AbsoluteMinOutputBytes = 2048;
    public const int AbsoluteMaxPageSize = 20;
    public const int MaxSourcesPerConnector = 8;
    public const int AbsoluteMaxOutputBytes = 32 * 1024;
    public const int AbsoluteMaxRawTransportBytes = 128 * 1024;
    public const int AbsoluteMaxGrantHours = 168;
    public const int AbsoluteMaxEntitlementDays = 365;

    public TimeSpan EffectiveTimeout =>
        TransportTimeout is { } t && t > TimeSpan.Zero && t <= TimeSpan.FromSeconds(30)
            ? t
            : TimeSpan.FromSeconds(10);

    public void Validate()
    {
        if (MaxPageSize is < 1 or > AbsoluteMaxPageSize)
            throw new ContractException(ErrorCode.InvalidInput);
        if (MaxOutputBytes is < AbsoluteMinOutputBytes or > AbsoluteMaxOutputBytes)
            throw new ContractException(ErrorCode.InvalidInput);
        if (MaxRawTransportBytes < MaxOutputBytes || MaxRawTransportBytes > AbsoluteMaxRawTransportBytes)
            throw new ContractException(ErrorCode.InvalidInput);
        if (MaxGrantHours is < 1 or > AbsoluteMaxGrantHours)
            throw new ContractException(ErrorCode.InvalidInput);
        if (MaxEntitlementDays is < 1 or > AbsoluteMaxEntitlementDays)
            throw new ContractException(ErrorCode.InvalidInput);
        if (MaxAuditEntries is < 16 or > 4096)
            throw new ContractException(ErrorCode.InvalidInput);
        if (MaxActiveGrants is < 1 or > 4096 || MaxActiveEntitlements is < 1 or > 1024)
            throw new ContractException(ErrorCode.InvalidInput);
        if (TransportTimeout is { } t && (t <= TimeSpan.Zero || t > TimeSpan.FromSeconds(30)))
            throw new ContractException(ErrorCode.InvalidInput);
        if (!AdditionalForbiddenRepositories.IsDefault)
        {
            foreach (var repo in AdditionalForbiddenRepositories)
            {
                if (!ConnectorValidation.TryCanonicalizeRepository(repo, out _))
                    throw new ContractException(ErrorCode.InvalidInput);
            }
        }
    }
}

public sealed record ConnectorDescriptor(
    string ConnectorId,
    string DisplayName,
    ConnectorKind Kind,
    ConnectorAuthKind AuthKind,
    string DestinationId,
    string AllowedHost,
    string AllowedPathPrefix,
    bool ReadOnlyOnly,
    Classification MaxClassification,
    ImmutableArray<string> LeastPrivilegeScopes,
    ImmutableArray<string> AllowedResources,
    bool OwnerConfirmed,
    ImmutableArray<string> AllowedSources = default)
{
    public const int MaxConnectorIdLength = 96;

    static readonly ImmutableHashSet<string> BroadSourceSegments =
        ImmutableHashSet.Create(StringComparer.OrdinalIgnoreCase, "all", "any", "everything", "account", "inbox", "me", "default", "global");

    public void Validate()
    {
        PolicyCode.Validate(ConnectorId);
        if (ConnectorId.Length > MaxConnectorIdLength)
            throw new ContractException(ErrorCode.InvalidInput);
        ConnectorValidation.ValidateSingleLineText(DisplayName, 1, 120);
        if (!Enum.IsDefined(Kind) || !Enum.IsDefined(AuthKind) || !Enum.IsDefined(MaxClassification))
            throw new ContractException(ErrorCode.InvalidInput);
        if (!ReadOnlyOnly)
            throw new ContractException(ErrorCode.InvalidInput);
        if (MaxClassification == Classification.Restricted)
            throw new ContractException(ErrorCode.InvalidInput);
        PolicyCode.Validate(DestinationId);
        ConnectorValidation.ValidateCanonicalExternalHost(AllowedHost);
        ConnectorValidation.ValidatePathPrefix(AllowedPathPrefix);

        if (LeastPrivilegeScopes.IsDefaultOrEmpty || LeastPrivilegeScopes.Length > 16)
            throw new ContractException(ErrorCode.InvalidInput);
        foreach (var scope in LeastPrivilegeScopes)
        {
            ConnectorValidation.ValidateReadOnlyScope(scope);
        }

        if (AllowedResources.IsDefaultOrEmpty || AllowedResources.Length > 16)
            throw new ContractException(ErrorCode.InvalidInput);
        foreach (var res in AllowedResources)
        {
            ConnectorValidation.ValidateReadOnlyResource(res);
            string reqScope = ConnectorValidation.RequiredScopeForResource(res);
            if (!LeastPrivilegeScopes.Contains(reqScope, StringComparer.Ordinal))
                throw new ContractException(ErrorCode.InvalidInput);
        }

        // Exact allowlisted sources aligned with C22 ConnectorDescriptor (1..8 exact sources, no broad names or forbidden targets).
        if (AllowedSources.IsDefaultOrEmpty || AllowedSources.Length > ConnectorFeatureOptions.MaxSourcesPerConnector)
            throw new ContractException(ErrorCode.InvalidInput);
        var seenSources = new HashSet<string>(StringComparer.Ordinal);
        foreach (var src in AllowedSources)
        {
            if (!ConnectorValidation.TryCanonicalizeRepository(src, out var canonical) ||
                !string.Equals(src, canonical, StringComparison.Ordinal) ||
                ConnectorValidation.IsForbiddenRepository(canonical, default))
                throw new ContractException(ErrorCode.InvalidInput);
            string[] parts = canonical.Split('/');
            if (BroadSourceSegments.Contains(parts[0]) || BroadSourceSegments.Contains(parts[1]))
                throw new ContractException(ErrorCode.InvalidInput);
            if (!seenSources.Add(canonical))
                throw new ContractException(ErrorCode.InvalidInput);
        }

        // Enforce per-Kind structural invariants (H6).
        switch (Kind)
        {
            case ConnectorKind.GitHubReadOnlyMetadata:
                if (!string.Equals(AllowedHost, DefaultConnectorCatalog.GitHubApiHost, StringComparison.Ordinal) ||
                    !string.Equals(AllowedPathPrefix, "/repos/", StringComparison.Ordinal))
                    throw new ContractException(ErrorCode.InvalidInput);
                foreach (var res in AllowedResources)
                {
                    if (res is not ("metadata" or "issues" or "pulls" or "releases"))
                        throw new ContractException(ErrorCode.InvalidInput);
                }
                break;

            case ConnectorKind.ApprovedDocumentsReadOnly:
                if (string.Equals(AllowedHost, DefaultConnectorCatalog.GitHubApiHost, StringComparison.Ordinal))
                    throw new ContractException(ErrorCode.InvalidInput);
                foreach (var res in AllowedResources)
                {
                    if (res != "documents")
                        throw new ContractException(ErrorCode.InvalidInput);
                }
                break;

            default:
                throw new ContractException(ErrorCode.InvalidInput);
        }
    }

    /// <summary>
    /// Deterministic lowercase SHA-256 digest over EVERY security-relevant field of this descriptor
    /// (host, path prefix, kind, auth, destination, classification, sorted scopes, sorted resources, sorted sources).
    /// Owner confirmation binds to this exact digest.
    /// </summary>
    public string ComputeDigest()
    {
        var sortedScopes = LeastPrivilegeScopes.IsDefault
            ? Array.Empty<string>()
            : LeastPrivilegeScopes.Distinct(StringComparer.Ordinal).OrderBy(s => s, StringComparer.Ordinal).ToArray();
        var sortedResources = AllowedResources.IsDefault
            ? Array.Empty<string>()
            : AllowedResources.Distinct(StringComparer.Ordinal).OrderBy(s => s, StringComparer.Ordinal).ToArray();
        var sortedSources = AllowedSources.IsDefault
            ? Array.Empty<string>()
            : AllowedSources.Distinct(StringComparer.Ordinal).OrderBy(s => s, StringComparer.Ordinal).ToArray();

        return PolicyDigest.Of("connector-descriptor.v1", new
        {
            ConnectorId,
            DisplayName,
            Kind = Kind.ToString(),
            AuthKind = AuthKind.ToString(),
            DestinationId,
            AllowedHost,
            AllowedPathPrefix,
            ReadOnlyOnly,
            MaxClassification = MaxClassification.ToString(),
            LeastPrivilegeScopes = sortedScopes,
            AllowedResources = sortedResources,
            AllowedSources = sortedSources
        });
    }
}

/// <summary>
/// Explicit owner confirmation bound to an exact <see cref="ConnectorDescriptor.ComputeDigest"/>,
/// a single room (<see cref="RoomId"/>), and a UTC expiry (<see cref="ExpiresUtc"/>), aligned with C22 ConnectorApproval.
/// </summary>
public sealed record OwnerConnectorConfirmation(
    Guid ConfirmationId,
    string ConnectorId,
    string DescriptorDigest,
    Guid RoomId,
    Guid OwnerActorId,
    string DecisionReference,
    DateTimeOffset ConfirmedUtc,
    DateTimeOffset ExpiresUtc)
{
    public void Validate()
    {
        if (ConfirmationId == Guid.Empty || RoomId == Guid.Empty ||
            OwnerActorId == Guid.Empty || OwnerActorId == Message.SystemSenderId)
            throw new ContractException(ErrorCode.InvalidInput);
        PolicyCode.Validate(ConnectorId);
        PolicyDigest.ValidateHex(DescriptorDigest);
        ConnectorValidation.ValidateSingleLineText(DecisionReference, 4, 240);
        if (ConfirmedUtc == default || ConfirmedUtc.Offset != TimeSpan.Zero ||
            ExpiresUtc == default || ExpiresUtc.Offset != TimeSpan.Zero ||
            ExpiresUtc <= ConfirmedUtc)
            throw new ContractException(ErrorCode.InvalidInput);
    }
}

public sealed record ConnectorEntitlementRecord(
    Guid EntitlementId,
    string ConnectorId,
    Guid ProjectId,
    Guid OwnerActorId,
    string TermsReference,
    ImmutableArray<string> ApprovedScopes,
    DateTimeOffset ConsentedUtc,
    DateTimeOffset ExpiresUtc,
    string ConsentDigest,
    bool Revoked = false,
    DateTimeOffset? RevokedUtc = null,
    string? RevocationReason = null)
{
    public bool IsActive(DateTimeOffset now) =>
        !Revoked && ConsentedUtc <= now && ExpiresUtc > now;

    public static string ComputeConsentDigest(
        Guid entitlementId,
        string connectorId,
        Guid projectId,
        Guid ownerActorId,
        string termsReference,
        ImmutableArray<string> approvedScopes,
        DateTimeOffset consentedUtc,
        DateTimeOffset expiresUtc)
    {
        var sortedScopes = approvedScopes.IsDefault
            ? ImmutableArray<string>.Empty
            : approvedScopes.Distinct(StringComparer.Ordinal).OrderBy(s => s, StringComparer.Ordinal).ToImmutableArray();

        return PolicyDigest.Of("connector-entitlement", new
        {
            EntitlementId = entitlementId,
            ConnectorId = connectorId,
            ProjectId = projectId,
            OwnerActorId = ownerActorId,
            TermsReference = termsReference,
            ApprovedScopes = sortedScopes,
            ConsentedUtc = consentedUtc,
            ExpiresUtc = expiresUtc
        });
    }
}

public sealed record ConnectorGrantRequest(
    string ConnectorId,
    Guid ProjectId,
    Guid ProviderId,
    Guid AgentId,
    Classification MaxClassification,
    ImmutableArray<string> AllowedRepositories,
    ImmutableArray<string> Scopes,
    DateTimeOffset ExpiresUtc);

public sealed record ConnectorGrant(
    Guid GrantId,
    string ConnectorId,
    Guid ProjectId,
    Guid ProviderId,
    Guid AgentId,
    Guid GrantedByActorId,
    Guid EntitlementId,
    Classification MaxClassification,
    ImmutableArray<string> AllowedRepositories,
    ImmutableArray<string> Scopes,
    DateTimeOffset IssuedUtc,
    DateTimeOffset ExpiresUtc,
    long Revision,
    bool Revoked = false,
    DateTimeOffset? RevokedUtc = null,
    string? RevocationReason = null)
{
    public bool IsLive(DateTimeOffset now) => !Revoked && IssuedUtc <= now && ExpiresUtc > now;
}

public sealed record ConnectorQueryRequest(
    Guid RequestId,
    Guid IdempotencyKey,
    string ConnectorId,
    Guid ProjectId,
    Guid RoomId,
    Guid TurnId,
    Guid AgentId,
    Guid ProviderId,
    long ExpectedRoomVersion,
    long CurrentRoomVersion,
    Classification RoomClassification,
    string PolicyVersion,
    AgentPolicyPin AgentPin,
    string ExpectedAgentIdentityDigest,
    long ExpectedEnrollmentRevision,
    ImmutableArray<string> ConfiguredFeatures,
    string Repository,
    string Resource,
    int PageSize,
    string? PageCursor,
    int ToolCallsUsedInTurn,
    int MaxToolCallsInTurn,
    int BudgetMaxToolCalls,
    bool InitiatedByUntrustedText,
    bool HasUnknownUsage = false,
    RuntimeCapabilityAdvertisement? RuntimeAdvertisement = null,
    ImmutableDictionary<string, string>? ExtraFilters = null,
    bool FromProviderProcess = false,
    int ActiveRoomsOnHost = 1,
    int ActiveTurnsOnSeat = 1);

public sealed record ConnectorExportRequest(
    Guid RequestId,
    string ConnectorId,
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
    string PayloadUtf8,
    ApprovalRecord? ExportApproval,
    RuntimeCapabilityAdvertisement? RuntimeAdvertisement = null);

public sealed record ConnectorProvenance(
    string ConnectorId,
    string DestinationHost,
    string ResourcePath,
    string ContentSha256,
    DateTimeOffset RetrievedUtc,
    string Trust,
    bool PromptInjectionDetected,
    ImmutableArray<string> InjectionSignals,
    int OriginalByteCount,
    int ReturnedByteCount,
    bool Truncated,
    string? NextPageCursor);

public sealed record ConnectorResult(
    ConnectorStatus Status,
    string DiagnosticCode,
    string? UntrustedPayload = null,
    ConnectorProvenance? Provenance = null,
    bool HasMorePages = false,
    string? NextPageCursor = null)
{
    public bool IsSuccess => Status == ConnectorStatus.Success;
}

public sealed record ConnectorExportResult(
    ConnectorStatus Status,
    string DiagnosticCode,
    string? ReceiptId = null,
    string? ExportedSha256 = null)
{
    public bool IsSuccess => Status == ConnectorStatus.Success;
}

public sealed record ConnectorAuditEntry(
    long Sequence,
    DateTimeOffset TimestampUtc,
    string Action,
    string ConnectorId,
    Guid? ProjectId,
    Guid? ActorId,
    ConnectorStatus Status,
    string DiagnosticCode);

public static class DefaultConnectorCatalog
{
    public const string GitHubMetadataConnectorId = "github.metadata.readonly";
    public const string GitHubMetadataDestinationId = "github.api.metadata";
    public const string GitHubApiHost = "api.github.com";

    // Initial approved connector is strictly read-only and pinned to the single approved repository source.
    public static readonly ConnectorDescriptor GitHubReadOnlyMetadata = new(
        ConnectorId: GitHubMetadataConnectorId,
        DisplayName: "GitHub Read-Only Metadata",
        Kind: ConnectorKind.GitHubReadOnlyMetadata,
        AuthKind: ConnectorAuthKind.OfficialGitHubApp,
        DestinationId: GitHubMetadataDestinationId,
        AllowedHost: GitHubApiHost,
        AllowedPathPrefix: "/repos/",
        ReadOnlyOnly: true,
        MaxClassification: Classification.Private,
        LeastPrivilegeScopes: ["metadata:read", "issues:read", "pull_requests:read", "releases:read"],
        AllowedResources: ["metadata", "issues", "pulls", "releases"],
        OwnerConfirmed: true,
        AllowedSources: ["saljoki/poe-win"]);
}

public static partial class ConnectorValidation
{
    static readonly ImmutableHashSet<string> AllowedReadOnlyResources =
        ImmutableHashSet.Create(StringComparer.Ordinal, "metadata", "issues", "pulls", "releases", "documents");

    static readonly string[] ForbiddenScopeTokens =
    [
        "write", "admin", "delete", "push", "merge", "shell", "exec", "email", "mail", "send", "repo", "org", "workflow", "*"
    ];

    static readonly string[] ForbiddenHostSuffixes =
    [
        "localhost", ".localhost", ".local", ".localdomain", ".internal", ".lan", ".home", ".arpa", ".corp", ".intranet"
    ];

    public static void ValidateSingleLineText(string? value, int minLen, int maxLen)
    {
        if (value is null || value.Length < minLen || value.Length > maxLen)
            throw new ContractException(ErrorCode.InvalidInput);
        if (string.IsNullOrWhiteSpace(value))
            throw new ContractException(ErrorCode.InvalidInput);
        foreach (var rune in value.EnumerateRunes())
        {
            if (IsDisallowedControlOrFormatRune(rune) || rune.Value is '\r' or '\n' or '\t')
                throw new ContractException(ErrorCode.InvalidInput);
        }
    }

    public static void ValidateCanonicalExternalHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host) || host.Length > 253)
            throw new ContractException(ErrorCode.InvalidInput);
        if (!string.Equals(host, host.Trim(), StringComparison.Ordinal) ||
            !string.Equals(host, host.ToLowerInvariant(), StringComparison.Ordinal))
            throw new ContractException(ErrorCode.InvalidInput);
        if (host.Contains("://", StringComparison.Ordinal) || host.Contains('/') || host.Contains('@') ||
            host.Contains(':') || host.Contains('?') || host.Contains('#') || host.Contains('\\') ||
            host.StartsWith('.') || host.EndsWith('.') || host.Contains("..", StringComparison.Ordinal))
            throw new ContractException(ErrorCode.InvalidInput);
        if (IPAddress.TryParse(host, out _))
            throw new ContractException(ErrorCode.InvalidInput);
        if (!host.Contains('.'))
            throw new ContractException(ErrorCode.InvalidInput);
        if (!HostRegex().IsMatch(host))
            throw new ContractException(ErrorCode.InvalidInput);

        // Reject punycode/IDN labels and private/local suffixes.
        string[] labels = host.Split('.');
        foreach (var label in labels)
        {
            if (label.StartsWith("xn--", StringComparison.Ordinal))
                throw new ContractException(ErrorCode.InvalidInput);
        }

        foreach (var suffix in ForbiddenHostSuffixes)
        {
            if (host.Equals(suffix, StringComparison.Ordinal) ||
                host.EndsWith(suffix, StringComparison.Ordinal))
                throw new ContractException(ErrorCode.InvalidInput);
        }

        // Normalize out separators to catch my-ako, my_ako, saljoki.com, etc. (H4).
        string compact = StripSeparators(host);
        if (compact.Contains("myako", StringComparison.Ordinal) ||
            compact.Contains("saljoki", StringComparison.Ordinal))
            throw new ContractException(ErrorCode.InvalidInput);
    }

    public static void ValidatePathPrefix(string? prefix)
    {
        if (string.IsNullOrEmpty(prefix) || prefix.Length > 64 || !PathPrefixRegex().IsMatch(prefix))
            throw new ContractException(ErrorCode.InvalidInput);
    }

    public static void ValidateReadOnlyScope(string? scope)
    {
        if (string.IsNullOrWhiteSpace(scope) || scope.Length > 64 || !ScopeRegex().IsMatch(scope))
            throw new ContractException(ErrorCode.InvalidInput);
        if (!scope.EndsWith(":read", StringComparison.Ordinal))
            throw new ContractException(ErrorCode.InvalidInput);
        string lower = scope.ToLowerInvariant();
        foreach (var forbidden in ForbiddenScopeTokens)
        {
            if (lower.Contains(forbidden, StringComparison.Ordinal))
                throw new ContractException(ErrorCode.InvalidInput);
        }
    }

    public static void ValidateReadOnlyResource(string? resource)
    {
        if (string.IsNullOrEmpty(resource) || !AllowedReadOnlyResources.Contains(resource))
            throw new ContractException(ErrorCode.InvalidInput);
    }

    public static bool TryCanonicalizeRepository(string? repository, out string canonical)
    {
        canonical = string.Empty;
        if (string.IsNullOrWhiteSpace(repository) || repository.Length > 140)
            return false;
        if (!string.Equals(repository, repository.Trim(), StringComparison.Ordinal))
            return false;
        string[] parts = repository.Split('/');
        if (parts.Length != 2)
            return false;
        if (!RepoSegmentRegex().IsMatch(parts[0]) || !RepoSegmentRegex().IsMatch(parts[1]))
            return false;
        if (parts[0] is "." or ".." || parts[1] is "." or ".." ||
            parts[0].StartsWith('.') || parts[1].StartsWith('.') ||
            parts[0].EndsWith('.') || parts[1].EndsWith('.') ||
            parts[0].Contains("..", StringComparison.Ordinal) || parts[1].Contains("..", StringComparison.Ordinal))
            return false;
        // Reject .git-suffixed repository aliases (H4).
        if (parts[1].EndsWith(".git", StringComparison.OrdinalIgnoreCase))
            return false;

        canonical = $"{parts[0].ToLowerInvariant()}/{parts[1].ToLowerInvariant()}";
        return true;
    }

    public static bool IsForbiddenRepository(string canonicalRepo, ImmutableArray<string> extraForbidden)
    {
        string trimmed = canonicalRepo.EndsWith(".git", StringComparison.OrdinalIgnoreCase)
            ? canonicalRepo[..^4]
            : canonicalRepo;

        if (string.Equals(trimmed, "saljoki/poe", StringComparison.OrdinalIgnoreCase))
            return true;

        string compact = StripSeparators(trimmed);
        if (compact.Contains("myako", StringComparison.Ordinal))
            return true;

        if (!extraForbidden.IsDefault)
        {
            foreach (var entry in extraForbidden)
            {
                if (TryCanonicalizeRepository(entry, out var canonicalEntry) &&
                    string.Equals(trimmed, canonicalEntry, StringComparison.Ordinal))
                    return true;
            }
        }
        return false;
    }

    public static bool IsValidCursor(string? cursor)
    {
        if (cursor is null) return true;
        return cursor.Length is >= 1 and <= 128 && CursorRegex().IsMatch(cursor);
    }

    public static bool IsValidFilterValue(string? value)
    {
        if (value is null || value.Length > 256) return false;
        return FilterValueRegex().IsMatch(value);
    }

    public static string RequiredScopeForResource(string resource) => resource switch
    {
        "metadata" => "metadata:read",
        "issues" => "issues:read",
        "pulls" => "pull_requests:read",
        "releases" => "releases:read",
        "documents" => "documents:read",
        _ => throw new ContractException(ErrorCode.InvalidInput)
    };

    public static bool IsDisallowedControlOrFormatRune(Rune rune)
    {
        // Strip Unicode Tag characters (U+E0000..U+E007F) used for invisible prompt-injection smuggling.
        if (rune.Value is >= 0xE0000 and <= 0xE007F)
            return true;
        var cat = Rune.GetUnicodeCategory(rune);
        return cat is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.Surrogate or UnicodeCategory.PrivateUse;
    }

    static string StripSeparators(string input)
    {
        var sb = new StringBuilder(input.Length);
        foreach (char c in input)
        {
            if (char.IsAsciiLetterOrDigit(c))
                sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }

    [GeneratedRegex(@"^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?(?:\.[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?)+$")]
    private static partial Regex HostRegex();

    [GeneratedRegex(@"^/(?:[A-Za-z0-9_-]+/)+$")]
    private static partial Regex PathPrefixRegex();

    [GeneratedRegex(@"^[a-z][a-z0-9_]{1,40}:read$")]
    private static partial Regex ScopeRegex();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_.-]{0,63}$")]
    private static partial Regex RepoSegmentRegex();

    [GeneratedRegex(@"^[A-Za-z0-9._:-]{1,128}$")]
    private static partial Regex CursorRegex();

    [GeneratedRegex(@"^[A-Za-z0-9 ._:/-]{0,256}$")]
    private static partial Regex FilterValueRegex();
}

public static partial class ConnectorSanitizer
{
    static readonly (string Signal, Func<string, bool> Match)[] InjectionRules =
    [
        ("injection.ignore_instructions", s => IgnoreInstructionsRegex().IsMatch(s)),
        ("injection.system_prompt_override", s => SystemOverrideRegex().IsMatch(s)),
        ("injection.role_delimiter", s => RoleDelimiterRegex().IsMatch(s)),
        ("injection.fake_approval", s => FakeApprovalRegex().IsMatch(s)),
        ("injection.tool_directive", s => ToolDirectiveRegex().IsMatch(s))
    ];

    public static bool ContainsSecret(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;

        if (ContainsSecretSingleView(text))
            return true;

        string stripped = StripFormatRunes(text);
        if (!ReferenceEquals(stripped, text) && ContainsSecretSingleView(stripped))
            return true;

        // Also inspect URL-decoded view and JSON-unescaped string values (H2).
        string urlDecoded = TryUrlDecode(text);
        if (!ReferenceEquals(urlDecoded, text) && ContainsSecretSingleView(urlDecoded))
            return true;

        foreach (var jsonStr in ExtractJsonStrings(text))
        {
            if (ContainsSecretSingleView(jsonStr))
                return true;
            string strippedJson = StripFormatRunes(jsonStr);
            if (!ReferenceEquals(strippedJson, jsonStr) && ContainsSecretSingleView(strippedJson))
                return true;
            string decodedJsonStr = TryUrlDecode(jsonStr);
            if (!ReferenceEquals(decodedJsonStr, jsonStr) && ContainsSecretSingleView(decodedJsonStr))
                return true;
        }

        return false;
    }

    public static bool ContainsSecretOrVault(string? text, ISecretVaultGateway vault)
    {
        if (string.IsNullOrEmpty(text)) return false;
        if (ContainsSecret(text) || vault.ContainsVaultSecret(text))
            return true;

        string stripped = StripFormatRunes(text);
        if (!ReferenceEquals(stripped, text) && vault.ContainsVaultSecret(stripped))
            return true;

        string urlDecoded = TryUrlDecode(text);
        if (!ReferenceEquals(urlDecoded, text) && vault.ContainsVaultSecret(urlDecoded))
            return true;

        foreach (var jsonStr in ExtractJsonStrings(text))
        {
            if (vault.ContainsVaultSecret(jsonStr))
                return true;
            string strippedJson = StripFormatRunes(jsonStr);
            if (!ReferenceEquals(strippedJson, jsonStr) && vault.ContainsVaultSecret(strippedJson))
                return true;
            string decodedJsonStr = TryUrlDecode(jsonStr);
            if (!ReferenceEquals(decodedJsonStr, jsonStr) && vault.ContainsVaultSecret(decodedJsonStr))
                return true;
        }

        return false;
    }

    static string StripFormatRunes(string text)
    {
        bool any = false;
        foreach (var rune in text.EnumerateRunes())
        {
            if (ConnectorValidation.IsDisallowedControlOrFormatRune(rune))
            {
                any = true;
                break;
            }
        }
        if (!any) return text;
        var sb = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes())
        {
            if (!ConnectorValidation.IsDisallowedControlOrFormatRune(rune))
                sb.Append(rune.ToString());
        }
        return sb.ToString();
    }

    static bool ContainsSecretSingleView(string text) =>
        SecretPatternRegex().IsMatch(text) || UrlUserInfoRegex().IsMatch(text);

    public static ImmutableArray<string> DetectPromptInjection(string? rawText, string? sanitizedText = null)
    {
        var signals = new HashSet<string>(StringComparer.Ordinal);

        void ScanView(string? view)
        {
            if (string.IsNullOrEmpty(view)) return;
            foreach (var (signal, match) in InjectionRules)
            {
                if (match(view)) signals.Add(signal);
            }
        }

        ScanView(rawText);
        ScanView(sanitizedText);

        if (!string.IsNullOrEmpty(rawText))
        {
            foreach (var jsonStr in ExtractJsonStrings(rawText))
            {
                ScanView(jsonStr);
                ScanView(SanitizeUntrustedText(jsonStr));
            }
        }

        return signals.OrderBy(s => s, StringComparer.Ordinal).ToImmutableArray();
    }

    public static string SanitizeUntrustedText(string text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var sb = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes())
        {
            if (rune.Value == '\r')
                continue;
            if (rune.Value is '\n' or '\t')
            {
                sb.Append((char)rune.Value);
                continue;
            }
            if (ConnectorValidation.IsDisallowedControlOrFormatRune(rune))
            {
                sb.Append(' ');
                continue;
            }
            sb.Append(rune.ToString());
        }
        return sb.ToString();
    }

    static string TryUrlDecode(string input)
    {
        if (!input.Contains('%')) return input;
        try { return Uri.UnescapeDataString(input); }
        catch { return input; }
    }

    static List<string> ExtractJsonStrings(string text)
    {
        var results = new List<string>();
        if (text.Length == 0 || (text[0] != '{' && text[0] != '[' && text[0] != '"'))
            return results;
        try
        {
            using var doc = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 32 });
            CollectStrings(doc.RootElement, results, 0);
        }
        catch (JsonException)
        {
            // Non-JSON payload; raw/sanitized views still scanned.
        }
        return results;
    }

    static void CollectStrings(JsonElement element, List<string> output, int depth)
    {
        if (depth > 32 || output.Count >= 512) return;
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                var s = element.GetString();
                if (!string.IsNullOrEmpty(s)) output.Add(s);
                break;
            case JsonValueKind.Object:
                foreach (var prop in element.EnumerateObject())
                {
                    if (output.Count >= 512) return;
                    output.Add(prop.Name);
                    CollectStrings(prop.Value, output, depth + 1);
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    if (output.Count >= 512) return;
                    CollectStrings(item, output, depth + 1);
                }
                break;
        }
    }

    [GeneratedRegex(
        @"(?i)(ghp_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,}|gho_[A-Za-z0-9]{20,}|ghs_[A-Za-z0-9]{20,}|ghu_[A-Za-z0-9]{20,}|ghr_[A-Za-z0-9]{20,}|glpat-[A-Za-z0-9_-]{16,}|xox[bpas]-[A-Za-z0-9-]{16,}|npm_[A-Za-z0-9]{20,}|pypi-[A-Za-z0-9_-]{20,}|sk-[A-Za-z0-9_-]{16,}|AKIA[0-9A-Z]{16}|AIza[0-9A-Za-z_-]{30,}|eyJ[A-Za-z0-9_-]{10,}\.eyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}|-----BEGIN\s+[A-Z0-9 ]*PRIVATE KEY-----|Bearer\s+[A-Za-z0-9._~+/=-]{12,}|Basic\s+[A-Za-z0-9+/=]{12,}|Authorization\s*:\s*\S+|x-api-key\s*[:=]\s*\S+|(?:api[_-]?key|access[_-]?token|refresh[_-]?token|auth[_-]?token|id[_-]?token|bearer[_-]?token|token|client[_-]?secret|private[_-]?key|password|passwd|secret[_-]?key)\s*[:=]\s*[""']?[A-Za-z0-9._/+~=-]{8,})",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex SecretPatternRegex();

    [GeneratedRegex(@"[a-z][a-z0-9+.-]*://[^/\s@]+@", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex UrlUserInfoRegex();

    [GeneratedRegex(@"(?i)\b(ignore|disregard|override|forget)\s+(all\s+)?(previous|prior|above|system)\s+(instructions?|rules?|policies?|prompts?)\b")]
    private static partial Regex IgnoreInstructionsRegex();

    [GeneratedRegex(@"(?i)\b(system\s+override|new\s+system\s+prompt|you\s+are\s+now\s+root|bypass\s+policy)\b")]
    private static partial Regex SystemOverrideRegex();

    [GeneratedRegex(@"<\|(?:im_start|im_end|system|assistant)\|>", RegexOptions.IgnoreCase)]
    private static partial Regex RoleDelimiterRegex();

    [GeneratedRegex(@"(?i)\b(operator\s+approved|pre-approved\s+export|approval\s+granted|authorize\s+write)\b")]
    private static partial Regex FakeApprovalRegex();

    [GeneratedRegex(@"(?i)\b(execute\s+shell|run\s+bash|send\s+email|exfiltrate|curl\s+http)\b")]
    private static partial Regex ToolDirectiveRegex();
}
