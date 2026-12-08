using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Poe.Contracts;
using Poe.Policy;

namespace Poe.Live;

/// <summary>
/// Supported official interactive session interfaces.
/// Browser scraping, cookie replay, and unauthenticated public listeners are strictly forbidden.
/// </summary>
public enum InteractiveProtocolKind
{
    SyntheticFixture = 0,
    ClaudeRemoteControl = 1,
    CodexAppServer = 2,
    ApprovedAgentProtocol = 3
}

public enum InteractiveSessionState
{
    Launching = 1,
    Running = 2,
    Reconnecting = 3,
    Stopping = 4,
    Stopped = 5,
    Faulted = 6,
    Unknown = 7
}

public enum InteractiveEndpointKind
{
    LocalStdio = 0,
    LoopbackAuthenticated = 1,
    UnauthenticatedListener = 2,
    PublicListener = 3
}

/// <summary>
/// Feature flags for C25 unified interactive sessions. Both feature execution and real official
/// provider interfaces remain DISABLED by default until explicit host/owner opt-in.
/// </summary>
public sealed record LiveFeatureOptions(
    bool Enabled = false,
    bool AllowRealOfficialInterfaces = false,
    int MaxConcurrentSessions = 4)
{
    public static LiveFeatureOptions Default { get; } = new(Enabled: false, AllowRealOfficialInterfaces: false, MaxConcurrentSessions: 4);

    public void Validate()
    {
        if (MaxConcurrentSessions is < 1 or > 16)
            throw new ContractException(ErrorCode.InvalidInput);
        if (!Enabled && AllowRealOfficialInterfaces)
            throw new ContractException(ErrorCode.InvalidInput);
    }
}

/// <summary>
/// Immutable identity and isolation binding for a single interactive session.
/// No two active or Unknown sessions may share the same account, agent, or overlapping/aliased workspace path.
/// </summary>
public sealed record InteractiveSessionBinding(
    InteractiveProtocolKind Protocol,
    Guid ProviderId,
    string ProviderAccountRef,
    Guid AgentId,
    Guid RoomId,
    Guid ProjectId,
    string ExecutionProfile,
    string WorkspacePath) : IContract
{
    public void Validate()
    {
        if (!Enum.IsDefined(Protocol) ||
            ProviderId == Guid.Empty ||
            AgentId == Guid.Empty || AgentId == Message.SystemSenderId ||
            RoomId == Guid.Empty ||
            ProjectId == Guid.Empty ||
            ProviderAccountRef is not { Length: > 0 and <= 128 } ||
            ExecutionProfile is not { Length: > 0 and <= 64 } ||
            WorkspacePath is not { Length: > 0 and <= 512 } ||
            ProviderAccountRef.Any(char.IsControl) ||
            ExecutionProfile.Any(char.IsControl) ||
            WorkspacePath.Any(char.IsControl))
            throw new ContractException(ErrorCode.InvalidInput);

        PolicyCode.Validate(ProviderAccountRef);
        PolicyCode.Validate(ExecutionProfile);
        LiveValidation.ValidateWorkspacePath(WorkspacePath);
    }

    public string NormalizedWorkspacePath => LiveValidation.CanonicalizeWorkspacePath(WorkspacePath);

    public string ComputeDigest()
    {
        Validate();
        string canonicalPath = NormalizedWorkspacePath;
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new[]
        {
            Protocol.ToString(),
            ProviderId.ToString("D"),
            ProviderAccountRef,
            AgentId.ToString("D"),
            RoomId.ToString("D"),
            ProjectId.ToString("D"),
            ExecutionProfile,
            OperatingSystem.IsWindows() ? canonicalPath.ToLowerInvariant() : canonicalPath
        });
        return Convert.ToHexStringLower(SHA256.HashData(bytes));
    }
}

/// <summary>
/// Explicit single-use operator approval bound by SHA-256 digest to a specific interactive session launch binding.
/// </summary>
public sealed record InteractiveSessionApproval(
    Guid ApprovalId,
    Guid ApproverActorId,
    string BindingDigest,
    DateTimeOffset ApprovedUtc,
    DateTimeOffset ExpiresUtc) : IContract
{
    public static readonly TimeSpan MaxTtl = TimeSpan.FromHours(1);

    public void Validate()
    {
        if (ApprovalId == Guid.Empty ||
            ApproverActorId == Guid.Empty ||
            ApproverActorId == Message.SystemSenderId ||
            ApprovedUtc == default || ApprovedUtc.Offset != TimeSpan.Zero ||
            ExpiresUtc == default || ExpiresUtc.Offset != TimeSpan.Zero ||
            ExpiresUtc <= ApprovedUtc ||
            ExpiresUtc - ApprovedUtc > MaxTtl)
            throw new ContractException(ErrorCode.InvalidInput);

        PolicyDigest.ValidateHex(BindingDigest);
    }

    public static InteractiveSessionApproval Create(
        Caller operatorCaller,
        InteractiveSessionBinding binding,
        DateTimeOffset nowUtc,
        TimeSpan ttl)
    {
        LiveValidation.ValidateOperator(operatorCaller);
        if (binding is null || nowUtc == default || ttl <= TimeSpan.Zero || ttl > MaxTtl)
            throw new ContractException(ErrorCode.InvalidInput);
        var utc = nowUtc.Offset == TimeSpan.Zero ? nowUtc : nowUtc.ToUniversalTime();
        var approval = new InteractiveSessionApproval(
            Guid.NewGuid(),
            operatorCaller.ActorId,
            binding.ComputeDigest(),
            utc,
            utc + ttl);
        approval.Validate();
        return approval;
    }
}

public sealed record InteractiveSessionLaunchRequest(
    Caller Caller,
    InteractiveSessionApproval Approval,
    InteractiveSessionBinding Binding,
    Guid TurnId,
    Classification Classification,
    string PolicyVersion,
    AgentPolicyPin AgentPin,
    string ExpectedAgentIdentityDigest,
    long ExpectedEnrollmentRevision,
    ImmutableArray<string> ConfiguredFeatures,
    TimeSpan Ttl,
    RuntimeCapabilityAdvertisement? RuntimeAdvertisement = null);

public sealed record InteractiveSessionReconnectRequest(
    Caller Caller,
    Guid SessionId,
    long ExpectedRevision,
    InteractiveSessionBinding Binding,
    Guid TurnId,
    Classification Classification,
    string PolicyVersion,
    AgentPolicyPin AgentPin,
    string ExpectedAgentIdentityDigest,
    long ExpectedEnrollmentRevision,
    ImmutableArray<string> ConfiguredFeatures,
    RuntimeCapabilityAdvertisement? RuntimeAdvertisement = null);

public sealed record InteractiveSessionStopRequest(
    Caller Caller,
    Guid SessionId,
    long ExpectedRevision,
    string Reason);

/// <summary>
/// Safe operator-facing session inventory entry. Never contains native handles, credentials, or raw env vars.
/// </summary>
public sealed record InteractiveSessionDescriptor(
    Guid SessionId,
    Guid OwnerOperatorId,
    InteractiveProtocolKind Protocol,
    Guid ProviderId,
    string ProviderAccountRef,
    Guid AgentId,
    Guid RoomId,
    Guid ProjectId,
    string ExecutionProfile,
    InteractiveEndpointKind EndpointKind,
    InteractiveSessionState State,
    long Revision,
    int ReconnectCount,
    DateTimeOffset CreatedUtc,
    DateTimeOffset UpdatedUtc,
    DateTimeOffset ExpiresUtc,
    string StatusNote);

/// <summary>
/// Provider-independent live inventory projection suitable for C24 LiveSummary composition.
/// </summary>
public sealed record LiveInventorySnapshot(
    bool Enabled,
    bool RealOfficialInterfacesAllowed,
    bool LegacyLiveLaneIsolated,
    string DisabledReason,
    int ActiveSessions,
    int UnknownSessions,
    ImmutableArray<InteractiveSessionDescriptor> Sessions);

internal static class LiveValidation
{
    static readonly Regex CredentialRegex = new(
        @"\b(?:(?:gh[pousr]_|github_pat_|sk-ant-|sk_live_|sk_test_|sk-|xai-|ya29\.)[A-Za-z0-9._-]{12,}|(?:AKIA|ASIA)[A-Z0-9]{16}|xox[baprs]-[A-Za-z0-9-]{10,}|AIza[A-Za-z0-9_-]{35}|eyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,})|-----BEGIN (?:[A-Z0-9]+ )*PRIVATE KEY|\b(?:access_token|refresh_token|id_token|client_secret|api_key|x-api-key|aws_secret_access_key|password|cookie|set-cookie)\s*[""']?\s*[:=]|\bauthorization\s*:\s*(?:bearer|basic)\s+\S{6,}|\bbearer\s+[A-Za-z0-9._~+/=-]{16,}",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);

    public static void ValidateOperator(Caller? caller)
    {
        if (caller is null || caller.ActorId == Guid.Empty || caller.ActorId == Message.SystemSenderId)
            throw new ContractException(ErrorCode.Unauthorized);
    }

    public static bool IsValidNativeHandle(string? handle) =>
        !string.IsNullOrWhiteSpace(handle) && handle.Length <= 256 && !handle.Any(char.IsControl);

    public static bool IsAllowedEndpointKind(InteractiveEndpointKind kind) =>
        kind is InteractiveEndpointKind.LocalStdio or InteractiveEndpointKind.LoopbackAuthenticated;

    public static void ValidateWorkspacePath(string workspacePath)
    {
        if (string.IsNullOrWhiteSpace(workspacePath) ||
            workspacePath.Length > 512 ||
            workspacePath.Any(char.IsControl))
            throw new ContractException(ErrorCode.InvalidInput);

        // Reject UNC network paths and Win32 device prefixes (\\server\share, //server/share, \\?\..., \\.\...)
        // consistently on both Windows and Linux.
        if (workspacePath.StartsWith(@"\\", StringComparison.Ordinal) ||
            workspacePath.StartsWith("//", StringComparison.Ordinal))
            throw new ContractException(ErrorCode.Denied);

        if (!Path.IsPathFullyQualified(workspacePath))
            throw new ContractException(ErrorCode.InvalidInput);

        string full = Path.GetFullPath(workspacePath);
        string? root = Path.GetPathRoot(full);
        string trimmed = Path.TrimEndingDirectorySeparator(full);
        if (root is not null && string.Equals(trimmed, Path.TrimEndingDirectorySeparator(root),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new ContractException(ErrorCode.InvalidInput);

        // Reject trailing spaces/dots on segments (Windows path aliasing).
        foreach (var segment in workspacePath.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment is not ("." or "..") && (segment.EndsWith(' ') || segment.EndsWith('.')))
                throw new ContractException(ErrorCode.InvalidInput);
        }

        // Verify canonicalization resolves cleanly without dangling symlinks.
        string canonical = CanonicalizeWorkspacePath(workspacePath);
        string? canonicalRoot = Path.GetPathRoot(canonical);
        if (canonicalRoot is not null && string.Equals(canonical, Path.TrimEndingDirectorySeparator(canonicalRoot),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new ContractException(ErrorCode.InvalidInput);
    }

    public static string CanonicalizeWorkspacePath(string workspacePath)
    {
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspacePath));
        var current = new DirectoryInfo(full);
        var trailingSegments = new Stack<string>();
        while (current is not null && !current.Exists)
        {
            // Also check if the leaf itself is a dangling symlink!
            if (current.LinkTarget is not null)
                throw new ContractException(ErrorCode.Denied);
            trailingSegments.Push(current.Name);
            current = current.Parent;
        }
        if (current is null) return full;

        var resolvedParts = new Stack<string>();
        for (var walk = current; walk is not null; walk = walk.Parent)
        {
            if ((walk.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                var target = walk.ResolveLinkTarget(returnFinalTarget: true)
                    ?? throw new ContractException(ErrorCode.Denied);
                string basePath = target.FullName;
                while (resolvedParts.Count > 0) basePath = Path.Combine(basePath, resolvedParts.Pop());
                while (trailingSegments.Count > 0) basePath = Path.Combine(basePath, trailingSegments.Pop());
                return Path.TrimEndingDirectorySeparator(Path.GetFullPath(basePath));
            }
            if (walk.Parent is not null) resolvedParts.Push(walk.Name);
        }

        return full;
    }

    public static bool PathsOverlap(string canonicalA, string canonicalB)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(canonicalA, canonicalB, comparison))
            return true;

        static bool IsParentOf(string parent, string child)
        {
            string rel = Path.GetRelativePath(parent, child);
            return !Path.IsPathRooted(rel) && rel != ".." &&
                   !rel.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
        }

        return IsParentOf(canonicalA, canonicalB) || IsParentOf(canonicalB, canonicalA);
    }

    /// <summary>
    /// Screens the FULL raw diagnostic string for control chars, credentials, AND any forbidden opaque
    /// native handles BEFORE truncating safe text to 200 characters (prevents truncation-bypass leaks).
    /// </summary>
    public static string SanitizeNote(string? note, string fallback, params string?[] forbiddenHandles)
    {
        if (string.IsNullOrWhiteSpace(note)) return fallback;
        string trimmed = note.Trim();
        if (trimmed.Any(char.IsControl)) return fallback;
        if (CredentialRegex.IsMatch(trimmed)) return "redacted";
        foreach (var forbidden in forbiddenHandles)
        {
            if (!string.IsNullOrEmpty(forbidden) && trimmed.Contains(forbidden, StringComparison.OrdinalIgnoreCase))
                return "redacted";
        }
        return trimmed.Length > 200 ? trimmed[..200] : trimmed;
    }
}
