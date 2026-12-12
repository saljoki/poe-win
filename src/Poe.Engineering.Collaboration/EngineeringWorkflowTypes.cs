using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Poe.Contracts;
using Poe.Policy;

namespace Poe.Engineering.Collaboration;

/// <summary>
/// Feature flags for C23 collaborative engineering workflow and protected overnight handoff.
/// Both workflow execution and draft PR publication are DISABLED by default so the existing
/// overnight pipeline remains completely unchanged until C27 opt-in integration.
/// </summary>
public sealed record EngineeringFeatureOptions(
    bool Enabled = false,
    bool AllowDraftPrPublication = false,
    int MaxTasksPerPlan = 8,
    int MaxConcurrentPlans = 4,
    ImmutableArray<Guid> OwnerActorIds = default)
{
    public const int MaxTasksPerPlanCeiling = 16;
    public const int MaxConcurrentPlansCeiling = 16;

    public static EngineeringFeatureOptions Default { get; } = new(Enabled: false, AllowDraftPrPublication: false);

    public void Validate()
    {
        if (MaxTasksPerPlan is < 1 or > MaxTasksPerPlanCeiling ||
            MaxConcurrentPlans is < 1 or > MaxConcurrentPlansCeiling)
            throw new ContractException(ErrorCode.InvalidInput);
        if (!Enabled && AllowDraftPrPublication)
            throw new ContractException(ErrorCode.InvalidInput);
    }
}

public enum EngineeringPlanState
{
    Draft = 1,
    Approved = 2,
    Queued = 3,
    ReadyForDraftPr = 4,
    PublishedDraftPr = 5,
    Rejected = 6,
    RolledBack = 7
}

public sealed record RepositoryTarget(string Owner, string Repo) : IContract
{
    static readonly Regex NameRegex = new(@"\A[A-Za-z0-9][A-Za-z0-9_-]{0,99}\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public string FullName => $"{Owner.ToLowerInvariant()}/{Repo.ToLowerInvariant()}";

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Owner) || string.IsNullOrWhiteSpace(Repo) ||
            !NameRegex.IsMatch(Owner) || !NameRegex.IsMatch(Repo))
            throw new ContractException(ErrorCode.InvalidInput);

        string full = FullName;
        // Hard boundary: never target saljoki/poe or myAko without separate explicit governance.
        if (string.Equals(full, "saljoki/poe", StringComparison.OrdinalIgnoreCase) ||
            full.Contains("myako", StringComparison.OrdinalIgnoreCase))
            throw new ContractException(ErrorCode.Denied);
    }
}

public sealed record BranchScope(
    string BranchName,
    ImmutableArray<string> AllowedPathPrefixes) : IContract
{
    static readonly Regex BranchRegex = new(
        @"\A(?:poe|feature)/[A-Za-z0-9][A-Za-z0-9._/-]{0,100}\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(BranchName) ||
            !BranchRegex.IsMatch(BranchName) ||
            BranchName.Contains("..", StringComparison.Ordinal) ||
            BranchName.Contains("//", StringComparison.Ordinal) ||
            BranchName.EndsWith('/'))
            throw new ContractException(ErrorCode.InvalidInput);

        // Enforce strict git check-ref-format segment rules (no leading/trailing '.' or '.lock' in any component).
        foreach (var seg in BranchName.Split('/'))
        {
            if (seg.Length == 0 || seg.StartsWith('.') || seg.EndsWith('.') ||
                seg.EndsWith(".lock", StringComparison.OrdinalIgnoreCase))
                throw new ContractException(ErrorCode.InvalidInput);
        }

        if (AllowedPathPrefixes.IsDefaultOrEmpty || AllowedPathPrefixes.Length > 16)
            throw new ContractException(ErrorCode.InvalidInput);

        foreach (var prefix in AllowedPathPrefixes)
            EngineeringValidation.ValidateRelativePathPrefix(prefix);
    }
}

public sealed record EngineeringTaskSpec(
    Guid TaskId,
    string Title,
    string Objective,
    ImmutableArray<string> AllowedPathPrefixes,
    ImmutableArray<string> VerificationCommands,
    int MaxDurationMinutes = 30) : IContract
{
    public const int MaxVerificationCommands = 8;

    public void Validate()
    {
        if (TaskId == Guid.Empty ||
            MaxDurationMinutes is < 1 or > 120 ||
            AllowedPathPrefixes.IsDefaultOrEmpty || AllowedPathPrefixes.Length > 8 ||
            VerificationCommands.IsDefaultOrEmpty || VerificationCommands.Length > MaxVerificationCommands)
            throw new ContractException(ErrorCode.InvalidInput);

        EngineeringValidation.ValidateSingleLineText(Title, 200);
        EngineeringValidation.ValidateSafeText(Objective, 2048);

        foreach (var p in AllowedPathPrefixes)
            EngineeringValidation.ValidateRelativePathPrefix(p);

        foreach (var cmd in VerificationCommands)
            EngineeringValidation.ValidateSingleLineText(cmd, 256);
    }
}

public sealed record RoomDecisionInput(
    Guid ProjectId,
    Guid RoomId,
    long RoomVersion,
    Guid TurnId,
    Guid DecisionMessageId,
    string Title,
    string Summary,
    RepositoryTarget Target,
    BranchScope BranchScope,
    string SpecRelativePath,
    Classification Classification,
    Guid BuilderActorId,
    Guid IndependentReviewerId,
    ImmutableArray<ArtifactRef> ArtifactRefs) : IContract
{
    static readonly Regex SpecPathRegex = new(
        @"\Aspecs/(?:[A-Za-z0-9_-]+/)*[A-Za-z0-9_-]+\.md\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public void Validate()
    {
        if (ProjectId == Guid.Empty ||
            RoomId == Guid.Empty ||
            RoomVersion is < 1 or > Wire.MaxExactInteger ||
            TurnId == Guid.Empty ||
            DecisionMessageId == Guid.Empty ||
            !Enum.IsDefined(Classification) ||
            BuilderActorId == Guid.Empty || BuilderActorId == Message.SystemSenderId ||
            IndependentReviewerId == Guid.Empty || IndependentReviewerId == Message.SystemSenderId ||
            Target is null || BranchScope is null ||
            string.IsNullOrWhiteSpace(SpecRelativePath) || !SpecPathRegex.IsMatch(SpecRelativePath))
            throw new ContractException(ErrorCode.InvalidInput);

        // Strict independent reviewer requirement: builder cannot review their own work.
        if (BuilderActorId == IndependentReviewerId)
            throw new ContractException(ErrorCode.Denied);

        EngineeringValidation.ValidateSingleLineText(Title, 200);
        EngineeringValidation.ValidateSafeText(Summary, 4096);
        Target.Validate();
        BranchScope.Validate();

        if (!ArtifactRefs.IsDefault)
        {
            if (ArtifactRefs.Length > 16) throw new ContractException(ErrorCode.InvalidInput);
            var seenArtifacts = new HashSet<Guid>();
            foreach (var a in ArtifactRefs)
            {
                if (a is null) throw new ContractException(ErrorCode.InvalidInput);
                a.Validate();
                if (!seenArtifacts.Add(a.ArtifactId))
                    throw new ContractException(ErrorCode.InvalidInput);
            }
        }
    }
}

public sealed record PlanApprovalRecord(
    Guid ApprovalId,
    Guid PlanId,
    long PlanRevision,
    string ExactPlanDigest,
    string ExactSpecSha256,
    ImmutableArray<string> ExactArtifactDigests,
    Guid ApproverActorId,
    DateTimeOffset ApprovedUtc,
    DateTimeOffset ExpiresUtc) : IContract
{
    public static readonly TimeSpan MaxTtl = TimeSpan.FromHours(1);

    public void Validate()
    {
        if (ApprovalId == Guid.Empty ||
            PlanId == Guid.Empty ||
            PlanRevision is < 1 or > Wire.MaxExactInteger ||
            ApproverActorId == Guid.Empty || ApproverActorId == Message.SystemSenderId ||
            ApprovedUtc == default || ApprovedUtc.Offset != TimeSpan.Zero ||
            ExpiresUtc == default || ExpiresUtc.Offset != TimeSpan.Zero ||
            ExpiresUtc <= ApprovedUtc ||
            ExpiresUtc - ApprovedUtc > MaxTtl)
            throw new ContractException(ErrorCode.InvalidInput);

        PolicyDigest.ValidateHex(ExactPlanDigest);
        PolicyDigest.ValidateHex(ExactSpecSha256);
        if (ExactArtifactDigests.IsDefault || ExactArtifactDigests.Length > 16)
            throw new ContractException(ErrorCode.InvalidInput);
        foreach (var d in ExactArtifactDigests)
            PolicyDigest.ValidateHex(d);
    }

    public static PlanApprovalRecord Create(Caller operatorCaller, EngineeringPlanSnapshot plan, DateTimeOffset nowUtc, TimeSpan ttl)
    {
        EngineeringValidation.ValidateOperator(operatorCaller);
        if (plan is null || nowUtc == default || ttl <= TimeSpan.Zero || ttl > MaxTtl)
            throw new ContractException(ErrorCode.InvalidInput);
        var utc = nowUtc.Offset == TimeSpan.Zero ? nowUtc : nowUtc.ToUniversalTime();
        var rec = new PlanApprovalRecord(
            Guid.NewGuid(),
            plan.PlanId,
            plan.Revision,
            plan.PlanDigest,
            plan.SpecSha256,
            plan.ArtifactDigests,
            operatorCaller.ActorId,
            utc,
            utc + ttl);
        rec.Validate();
        return rec;
    }
}

public sealed record TestEvidenceRecord(
    Guid PlanId,
    string PlanDigest,
    string HeadSha,
    string Command,
    bool Passed,
    int ExitCode,
    string OutputDigest,
    DateTimeOffset RecordedUtc) : IContract
{
    public void Validate()
    {
        if (PlanId == Guid.Empty)
            throw new ContractException(ErrorCode.InvalidInput);
        PolicyDigest.ValidateHex(PlanDigest);
        EngineeringValidation.ValidateGitSha(HeadSha);
        EngineeringValidation.ValidateSingleLineText(Command, 256);
        PolicyDigest.ValidateHex(OutputDigest);
        if (RecordedUtc == default || RecordedUtc.Offset != TimeSpan.Zero)
            throw new ContractException(ErrorCode.InvalidInput);
        if (Passed && ExitCode != 0)
            throw new ContractException(ErrorCode.InvalidInput);
    }
}

public sealed record ReviewHandoffRecord(
    Guid PlanId,
    string PlanDigest,
    Guid ReviewerActorId,
    string ReviewedHeadSha,
    bool Approved,
    string Summary,
    DateTimeOffset RecordedUtc) : IContract
{
    public void Validate()
    {
        if (PlanId == Guid.Empty ||
            ReviewerActorId == Guid.Empty || ReviewerActorId == Message.SystemSenderId ||
            RecordedUtc == default || RecordedUtc.Offset != TimeSpan.Zero)
            throw new ContractException(ErrorCode.InvalidInput);
        PolicyDigest.ValidateHex(PlanDigest);
        EngineeringValidation.ValidateGitSha(ReviewedHeadSha);
        EngineeringValidation.ValidateSafeText(Summary, 1024);
    }
}

public sealed record EngineeringPlanSnapshot(
    Guid PlanId,
    long Revision,
    Guid OwnerOperatorId,
    Guid ProjectId,
    Guid RoomId,
    long RoomVersion,
    RepositoryTarget Target,
    BranchScope BranchScope,
    string SpecRelativePath,
    string SpecMarkdown,
    string SpecSha256,
    ImmutableArray<string> ArtifactDigests,
    ImmutableArray<EngineeringTaskSpec> Tasks,
    Guid BuilderActorId,
    Guid IndependentReviewerId,
    string PlanDigest,
    EngineeringPlanState State,
    string? QueueEntryId,
    Guid? WorktreeLeaseId,
    string? ReviewedHeadSha,
    int? DraftPrNumber,
    string? DraftPrUrl,
    bool RollbackUnverified,
    string StatusNote,
    DateTimeOffset CreatedUtc,
    DateTimeOffset UpdatedUtc);

internal static class EngineeringValidation
{
    public const int MaxSpecMarkdownBytes = 32768;
    static readonly UTF8Encoding StrictUtf8 = new(false, true);

    static readonly Regex GitShaRegex = new(@"\A[0-9a-f]{40}\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    static readonly Regex SafeSegmentRegex = new(@"\A[A-Za-z0-9._-]+\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    static readonly Regex CredentialRegex = new(
        @"\b(?:(?:gh[pousr]_|github_pat_|sk-ant-|sk_live_|sk_test_|sk-|xai-|ya29\.)[A-Za-z0-9._-]{12,}|(?:AKIA|ASIA)[A-Z0-9]{16}|xox[baprs]-[A-Za-z0-9-]{10,}|AIza[A-Za-z0-9_-]{35}|eyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,})|-----BEGIN (?:[A-Z0-9]+ )*PRIVATE KEY|(?:^|[^A-Za-z0-9])[A-Za-z0-9_-]{0,32}(?:access_token|refresh_token|id_token|client_secret|api_key|x-api-key|aws_secret_access_key|secret_key|private_key|auth_token|github_token|gh_token|password|cookie|set-cookie)\s*[""']?\s*[:=]|\bauthorization\s*[:=]\s*(?:bearer|basic)\s+\S{6,}|\bbearer\s+[A-Za-z0-9._~+/=-]{12,}|https?://[^/\s:@]+:[^/\s@]+@",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);

    static readonly string[] ForbiddenLegacyFiles =
    [
        ".github", ".gitattributes", "agents.md", "install", "src/poe.contracts",
        "src/poewin/livelane.cs", "src/poewin/pipeline.cs",
        "src/poewin/queuestore.cs"
    ];

    public static void ValidateOperator(Caller? caller)
    {
        if (caller is null || caller.ActorId == Guid.Empty || caller.ActorId == Message.SystemSenderId)
            throw new ContractException(ErrorCode.Unauthorized);
    }

    public static void ValidateGitSha(string? sha)
    {
        if (string.IsNullOrWhiteSpace(sha) || !GitShaRegex.IsMatch(sha))
            throw new ContractException(ErrorCode.InvalidInput);
    }

    public static void ValidateSingleLineText(string? value, int maxBytes)
    {
        ValidateSafeText(value, maxBytes);
        if (value!.Contains('\n') || value.Contains('\r') || value.Contains('`'))
            throw new ContractException(ErrorCode.InvalidInput);
    }

    public static void ValidateSafeText(string? value, int maxBytes)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new ContractException(ErrorCode.InvalidInput);
        if (value.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t')))
            throw new ContractException(ErrorCode.InvalidInput);
        try
        {
            if (StrictUtf8.GetByteCount(value) > maxBytes)
                throw new ContractException(ErrorCode.TooLarge);
        }
        catch (EncoderFallbackException)
        {
            throw new ContractException(ErrorCode.InvalidInput);
        }
        if (CredentialRegex.IsMatch(value))
            throw new ContractException(ErrorCode.Denied);
    }

    public static int GetUtf8ByteCount(string value) => StrictUtf8.GetByteCount(value);

    public static string NormalizePrefix(string prefix) =>
        prefix.Replace('\\', '/').TrimEnd('/');

    public static void ValidateRelativePathPrefix(string? prefix)
    {
        if (string.IsNullOrWhiteSpace(prefix) || prefix.Length > 200 || prefix.Any(char.IsControl))
            throw new ContractException(ErrorCode.InvalidInput);

        // Reject leading/trailing whitespace before any prefix inspection (prevents " /etc/passwd" bypass!).
        if (!string.Equals(prefix, prefix.Trim(), StringComparison.Ordinal))
            throw new ContractException(ErrorCode.InvalidInput);

        string normalized = prefix.Replace('\\', '/');
        if (normalized.StartsWith('/') || normalized.Contains(':') || normalized.Contains("//", StringComparison.Ordinal))
            throw new ContractException(ErrorCode.InvalidInput);

        string trimmed = normalized.TrimEnd('/');
        if (trimmed.Length == 0)
            throw new ContractException(ErrorCode.InvalidInput);

        // Validate EVERY path segment strictly: no ".", "..", ".git", wildcards, or NTFS trailing dots/spaces.
        var segments = trimmed.Split('/');
        foreach (var seg in segments)
        {
            if (seg.Length == 0 || seg is "." or ".." ||
                string.Equals(seg, ".git", StringComparison.OrdinalIgnoreCase) ||
                seg.EndsWith('.') || seg.EndsWith(' ') || seg.StartsWith(' ') ||
                !SafeSegmentRegex.IsMatch(seg) ||
                Regex.IsMatch(seg, @"\A(?:CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(?:\.|\z)",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking))
                throw new ContractException(ErrorCode.InvalidInput);
        }

        string lower = trimmed.ToLowerInvariant();
        if (lower.Contains("myako", StringComparison.Ordinal))
            throw new ContractException(ErrorCode.Denied);

        // Never allow direct writes to legacy Pipeline.cs or QueueStore.cs (or enclosing src/PoeWin).
        foreach (var forbidden in ForbiddenLegacyFiles)
        {
            if (PathsOverlap(lower, forbidden))
                throw new ContractException(ErrorCode.Denied);
        }
    }

    public static bool PathsOverlap(string normA, string normB)
    {
        string a = NormalizePrefix(normA).ToLowerInvariant();
        string b = NormalizePrefix(normB).ToLowerInvariant();
        return a == b ||
               a.StartsWith(b + "/", StringComparison.Ordinal) ||
               b.StartsWith(a + "/", StringComparison.Ordinal);
    }

    public static bool BranchesConflict(string branchA, string branchB)
    {
        string a = branchA.Trim().ToLowerInvariant();
        string b = branchB.Trim().ToLowerInvariant();
        return a == b ||
               a.StartsWith(b + "/", StringComparison.Ordinal) ||
               b.StartsWith(a + "/", StringComparison.Ordinal);
    }

    public static bool IsSubsetOfAny(string taskPrefix, ImmutableArray<string> planPrefixes)
    {
        string normTask = NormalizePrefix(taskPrefix).ToLowerInvariant();
        foreach (var p in planPrefixes)
        {
            string normPlan = NormalizePrefix(p).ToLowerInvariant();
            if (normTask == normPlan || normTask.StartsWith(normPlan + "/", StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    public static bool IsValidGitHubPullUrl(RepositoryTarget target, int prNumber, string? url) =>
        !string.IsNullOrWhiteSpace(url) &&
        string.Equals(url, $"https://github.com/{target.FullName}/pull/{prNumber}", StringComparison.OrdinalIgnoreCase);

    public static string ComputeSha256Hex(string utf8Text) =>
        Convert.ToHexStringLower(SHA256.HashData(StrictUtf8.GetBytes(utf8Text)));

    public static string ComputePlanDigest(
        Guid projectId,
        Guid roomId,
        long roomVersion,
        Guid turnId,
        Guid decisionMessageId,
        Classification classification,
        RepositoryTarget target,
        BranchScope branchScope,
        string specRelativePath,
        string specSha256,
        ImmutableArray<string> artifactDigests,
        ImmutableArray<EngineeringTaskSpec> tasks,
        Guid builderActorId,
        Guid independentReviewerId)
    {
        var payload = new
        {
            ProjectId = projectId.ToString("D"),
            RoomId = roomId.ToString("D"),
            RoomVersion = roomVersion,
            TurnId = turnId.ToString("D"),
            DecisionMessageId = decisionMessageId.ToString("D"),
            Classification = classification.ToString(),
            Target = target.FullName,
            Branch = branchScope.BranchName,
            PlanPaths = branchScope.AllowedPathPrefixes.Select(NormalizePrefix).Order(StringComparer.Ordinal).ToArray(),
            SpecRelativePath = specRelativePath,
            SpecSha256 = specSha256,
            ArtifactDigests = artifactDigests.Order(StringComparer.Ordinal).ToArray(),
            Builder = builderActorId.ToString("D"),
            Reviewer = independentReviewerId.ToString("D"),
            Tasks = tasks.OrderBy(t => t.TaskId).Select(t => new
            {
                Id = t.TaskId.ToString("D"),
                t.Title,
                t.Objective,
                Paths = t.AllowedPathPrefixes.Select(NormalizePrefix).Order(StringComparer.Ordinal).ToArray(),
                Commands = t.VerificationCommands.ToArray(),
                t.MaxDurationMinutes
            }).ToArray()
        };
        return Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(payload)));
    }
}
