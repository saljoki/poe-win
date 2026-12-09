using System.Collections.Immutable;
using System.Text;
using System.Text.RegularExpressions;
using Poe.Contracts;
using Poe.Memory;
using Poe.Policy;

namespace Poe.Memory.Personal;

public enum KnowledgeScope
{
    Project,
    Personal
}

public enum PersonalNoteKind
{
    Note,
    Decision,
    Preference
}

public enum PersonalProvenanceKind
{
    OperatorDirect,
    ApprovedRoomExcerpt,
    ApprovedDecision
}

public enum PersonalDisclosureMode
{
    LocalOnly,
    ApprovedProvidersOnly
}

public enum ConflictState
{
    None,
    Conflicting,
    Superseded
}

/// <summary>
/// Feature gate for C29 personal memory. Disabled by default; host composition must explicitly opt in.
/// </summary>
public sealed record PersonalMemoryFeatureOptions(bool Enabled = false)
{
    public static PersonalMemoryFeatureOptions Default { get; } = new(Enabled: false);
}

public sealed record PersonalProvenance(
    PersonalProvenanceKind Kind,
    Guid ApprovedByOperatorId,
    DateTimeOffset ApprovedUtc,
    bool ExplicitOperatorApproval,
    Guid? SourceRoomId = null,
    Guid? SourceMessageId = null,
    string? ExternalAccountSource = null) : IContract
{
    public void Validate()
    {
        if (!Enum.IsDefined(Kind) ||
            ApprovedByOperatorId == Guid.Empty ||
            ApprovedByOperatorId == Message.SystemSenderId ||
            ApprovedUtc == default ||
            ApprovedUtc.Offset != TimeSpan.Zero ||
            !ExplicitOperatorApproval)
            throw new ContractException(ErrorCode.InvalidInput);

        // No implicit or explicit ingestion from connected external accounts.
        if (!string.IsNullOrWhiteSpace(ExternalAccountSource))
            throw new ContractException(ErrorCode.Denied);

        if (Kind == PersonalProvenanceKind.OperatorDirect)
        {
            if (SourceRoomId is not null || SourceMessageId is not null)
                throw new ContractException(ErrorCode.InvalidInput);
        }
        else
        {
            if (SourceRoomId is null || SourceRoomId == Guid.Empty ||
                SourceMessageId is null || SourceMessageId == Guid.Empty)
                throw new ContractException(ErrorCode.InvalidInput);
        }
    }
}

public sealed record PersonalNoteProposal(
    Guid NoteId,
    PersonalNoteKind Kind,
    string Title,
    string Body,
    Classification Classification,
    DateOnly ValidUntil,
    DateOnly RetainUntil,
    PersonalProvenance Provenance,
    string? TopicKey = null,
    PersonalDisclosureMode DisclosureMode = PersonalDisclosureMode.LocalOnly,
    ImmutableArray<Guid> AllowedProviderIds = default) : IContract
{
    public void Validate()
    {
        if (NoteId == Guid.Empty ||
            !Enum.IsDefined(Kind) ||
            !Enum.IsDefined(Classification) ||
            !Enum.IsDefined(DisclosureMode) ||
            ValidUntil == default ||
            RetainUntil < ValidUntil)
            throw new ContractException(ErrorCode.InvalidInput);

        PersonalValidation.ValidateTitle(Title);
        PersonalValidation.ValidateBody(Body);
        if (TopicKey is not null) PersonalValidation.ValidateTopicKey(TopicKey);
        if (Provenance is null) throw new ContractException(ErrorCode.InvalidInput);
        Provenance.Validate();

        if (!AllowedProviderIds.IsDefault)
        {
            if (AllowedProviderIds.Length > 32) throw new ContractException(ErrorCode.InvalidInput);
            if (AllowedProviderIds.Any(id => id == Guid.Empty)) throw new ContractException(ErrorCode.InvalidInput);
            if (DisclosureMode == PersonalDisclosureMode.LocalOnly && AllowedProviderIds.Length > 0)
                throw new ContractException(ErrorCode.InvalidInput);
        }
    }
}

public sealed record PersonalNoteUpdate(
    Guid NoteId,
    long ExpectedVersion,
    string Title,
    string Body,
    Classification Classification,
    DateOnly ValidUntil,
    DateOnly RetainUntil,
    string? TopicKey = null,
    PersonalDisclosureMode DisclosureMode = PersonalDisclosureMode.LocalOnly,
    ImmutableArray<Guid> AllowedProviderIds = default) : IContract
{
    public void Validate()
    {
        if (NoteId == Guid.Empty ||
            ExpectedVersion is < 1 or >= Wire.MaxExactInteger ||
            !Enum.IsDefined(Classification) ||
            !Enum.IsDefined(DisclosureMode) ||
            ValidUntil == default ||
            RetainUntil < ValidUntil)
            throw new ContractException(ErrorCode.InvalidInput);

        PersonalValidation.ValidateTitle(Title);
        PersonalValidation.ValidateBody(Body);
        if (TopicKey is not null) PersonalValidation.ValidateTopicKey(TopicKey);

        if (!AllowedProviderIds.IsDefault)
        {
            if (AllowedProviderIds.Length > 32) throw new ContractException(ErrorCode.InvalidInput);
            if (AllowedProviderIds.Any(id => id == Guid.Empty)) throw new ContractException(ErrorCode.InvalidInput);
            if (DisclosureMode == PersonalDisclosureMode.LocalOnly && AllowedProviderIds.Length > 0)
                throw new ContractException(ErrorCode.InvalidInput);
        }
    }
}

public sealed record ConflictResolutionRequest(
    Guid WinningNoteId,
    long WinningExpectedVersion,
    ImmutableArray<SupersededNoteVersion> SupersededNotes,
    string Reason,
    string? UpdatedWinningBody = null) : IContract
{
    public void Validate()
    {
        if (WinningNoteId == Guid.Empty ||
            WinningExpectedVersion is < 1 or >= Wire.MaxExactInteger ||
            SupersededNotes.IsDefaultOrEmpty ||
            SupersededNotes.Length > 32)
            throw new ContractException(ErrorCode.InvalidInput);

        PersonalValidation.ValidateReason(Reason);
        if (UpdatedWinningBody is not null) PersonalValidation.ValidateBody(UpdatedWinningBody);

        var seen = new HashSet<Guid> { WinningNoteId };
        foreach (var item in SupersededNotes)
        {
            if (item is null || item.NoteId == Guid.Empty || item.ExpectedVersion is < 1 or >= Wire.MaxExactInteger)
                throw new ContractException(ErrorCode.InvalidInput);
            if (!seen.Add(item.NoteId))
                throw new ContractException(ErrorCode.InvalidInput);
        }
    }
}

public sealed record SupersededNoteVersion(Guid NoteId, long ExpectedVersion);

public sealed record ProviderDisclosureRule(
    Guid ProviderId,
    bool Allowed,
    Classification MaxClassification,
    ImmutableArray<PersonalNoteKind> AllowedKinds,
    DateOnly ExpiresUtcDay,
    long Revision,
    DateTimeOffset UpdatedUtc) : IContract
{
    public void Validate()
    {
        if (ProviderId == Guid.Empty ||
            !Enum.IsDefined(MaxClassification) ||
            ExpiresUtcDay == default ||
            Revision is < 0 or > Wire.MaxExactInteger ||
            UpdatedUtc == default ||
            UpdatedUtc.Offset != TimeSpan.Zero)
            throw new ContractException(ErrorCode.InvalidInput);

        if (!AllowedKinds.IsDefault)
        {
            if (AllowedKinds.Length > 8) throw new ContractException(ErrorCode.InvalidInput);
            foreach (var k in AllowedKinds)
                if (!Enum.IsDefined(k)) throw new ContractException(ErrorCode.InvalidInput);
        }
    }
}

public sealed record ProviderDisclosureSettingRequest(
    Guid ProviderId,
    bool Allowed,
    Classification MaxClassification,
    ImmutableArray<PersonalNoteKind> AllowedKinds,
    DateOnly ExpiresUtcDay) : IContract
{
    public void Validate()
    {
        if (ProviderId == Guid.Empty ||
            !Enum.IsDefined(MaxClassification) ||
            ExpiresUtcDay == default)
            throw new ContractException(ErrorCode.InvalidInput);

        if (Allowed && AllowedKinds.IsDefaultOrEmpty)
            throw new ContractException(ErrorCode.InvalidInput);

        if (!AllowedKinds.IsDefault)
        {
            if (AllowedKinds.Length > 8) throw new ContractException(ErrorCode.InvalidInput);
            foreach (var k in AllowedKinds)
                if (!Enum.IsDefined(k)) throw new ContractException(ErrorCode.InvalidInput);
        }
    }
}

public sealed record PersonalConsentState(
    Guid OperatorId,
    bool Granted,
    long Revision,
    DateTimeOffset UpdatedUtc);

public sealed record PersonalNoteRecord(
    Guid NoteId,
    Guid OwnerOperatorId,
    long Version,
    PersonalNoteKind Kind,
    string Title,
    string Body,
    string? TopicKey,
    Classification Classification,
    DateOnly ValidUntil,
    DateOnly RetainUntil,
    PersonalDisclosureMode DisclosureMode,
    ImmutableArray<Guid> AllowedProviderIds,
    PersonalProvenance Provenance,
    ConflictState ConflictState,
    ImmutableArray<Guid> ConflictingNoteIds,
    Guid? SupersededByNoteId,
    string? ResolutionReason,
    bool Stale,
    DateTimeOffset CreatedUtc,
    DateTimeOffset UpdatedUtc);

public sealed record PersonalRecallRequest(
    Caller Caller,
    Guid ProjectId,
    Guid RoomId,
    Guid TurnId,
    Classification Clearance,
    string PolicyVersion,
    AgentPolicyPin AgentPin,
    string ExpectedAgentIdentityDigest,
    long ExpectedEnrollmentRevision,
    ImmutableArray<string> ConfiguredFeatures,
    string ResourceId,
    string Keywords,
    int BudgetBytes,
    RuntimeCapabilityAdvertisement? RuntimeAdvertisement = null);

public sealed record PersonalSnippet(
    Guid NoteId,
    long Version,
    PersonalNoteKind Kind,
    string Title,
    string Text,
    string? TopicKey,
    PersonalProvenanceKind ProvenanceKind,
    Guid ApprovedByOperatorId,
    string Trust = "untrusted");

public sealed record PersonalRecallPacket(
    IReadOnlyList<PersonalSnippet> Items,
    bool Truncated,
    int WithheldConflictingCount) : IContract
{
    public void Validate()
    {
        if (Items is null || Items.Count > 32 || WithheldConflictingCount < 0 ||
            Items.Any(i => i is null || i.Trust != "untrusted"))
            throw new ContractException(ErrorCode.InvalidInput);
    }
}

public sealed record PersonalMemoryExport(
    int SchemaVersion,
    string Scope,
    Guid OwnerOperatorId,
    PersonalConsentState Consent,
    DateTimeOffset ExportedUtc,
    ImmutableArray<PersonalNoteRecord> Notes,
    ImmutableArray<ProviderDisclosureRule> ProviderDisclosures);

public sealed record ScopedSearchEntry(
    KnowledgeScope Scope,
    Guid NoteId,
    long Version,
    string Kind,
    string Title,
    string Text,
    string? TopicKey,
    string Provenance,
    ConflictState ConflictState,
    ImmutableArray<Guid> ConflictingNoteIds,
    bool Stale);

internal static class PersonalValidation
{
    static readonly UTF8Encoding StrictUtf8 = new(false, true);

    static readonly Regex TopicRegex = new(
        @"^[a-z0-9][a-z0-9._:-]{0,95}$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    static readonly Regex CredentialRegex = new(
        @"(?:^|[^A-Za-z0-9-])(?:(?:gh[pousr]_|github_pat_|glpat-|sk-ant-|sk_live_|sk_test_|sk-|xai-)[A-Za-z0-9_-]{16,}|(?:hf_|npm_)[A-Za-z0-9]{20,}|(?:AKIA|ASIA)[A-Z0-9]{16}|xox[baprs]-[A-Za-z0-9-]{10,}|AIza[A-Za-z0-9_-]{35}|eyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,})|-----BEGIN (?:[A-Z0-9]+ )*PRIVATE KEY|(?:^|[^A-Za-z0-9])(?:password|passwd|client_secret|api_key|access_token|refresh_token|id_token|aws_secret_access_key|token)\s*[""']?\s*[:=]\s*[""']?[^\s""']{6,}|(?:^|[^A-Za-z0-9])bearer\s+[A-Za-z0-9._~+/=-]{12,}",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);

    public static void ValidateTitle(string value) => ValidateBoundedUtf8(value, 200);
    public static void ValidateBody(string value) => ValidateBoundedUtf8(value, 8192);
    public static void ValidateReason(string value) => ValidateBoundedUtf8(value, 512);

    public static void ValidateTopicKey(string topicKey)
    {
        if (string.IsNullOrWhiteSpace(topicKey) || !TopicRegex.IsMatch(topicKey))
            throw new ContractException(ErrorCode.InvalidInput);
    }

    public static void ValidateOperator(Caller? caller)
    {
        if (caller is null || caller.ActorId == Guid.Empty || caller.ActorId == Message.SystemSenderId)
            throw new ContractException(ErrorCode.Unauthorized);
    }

    static string StripZeroWidth(string text)
    {
        foreach (char c in text)
        {
            if (c is '\u200B' or '\u200C' or '\u200D' or '\uFEFF' or '\u2060' or '\u00AD')
            {
                var sb = new StringBuilder(text.Length);
                foreach (char ch in text)
                {
                    if (ch is not ('\u200B' or '\u200C' or '\u200D' or '\uFEFF' or '\u2060' or '\u00AD'))
                        sb.Append(ch);
                }
                return sb.ToString();
            }
        }
        return text;
    }

    public static bool ContainsCredentialLike(string? text) =>
        !string.IsNullOrEmpty(text) && CredentialRegex.IsMatch(StripZeroWidth(text));

    public static bool ContainsCredentialInNote(PersonalNoteRecord note) =>
        ContainsCredentialLike(note.Title) ||
        ContainsCredentialLike(note.Body) ||
        ContainsCredentialLike(note.TopicKey) ||
        ContainsCredentialLike(note.ResolutionReason);

    public static void RejectCredentials(params string?[] fields)
    {
        foreach (var field in fields)
            if (ContainsCredentialLike(field))
                throw new ContractException(ErrorCode.Denied);
    }

    static void ValidateBoundedUtf8(string value, int maxBytes)
    {
        if (string.IsNullOrWhiteSpace(value))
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
    }
}
