using System.Collections.Immutable;
using System.Text.Json.Serialization;
using Poe.Contracts;

namespace Poe.Collaboration.Web.Features.Memory;

/// <summary>
/// Feature flag for C29 memory management routes and UI. Disabled by default.
/// </summary>
public sealed record MemoryFeatureOptions(bool Enabled = false)
{
    public static MemoryFeatureOptions Default { get; } = new(Enabled: false);
}

public sealed record MemoryConsentDto(
    Guid OperatorId,
    bool Granted,
    long Revision,
    DateTimeOffset UpdatedUtc);

public sealed record MemoryProvenanceDto(
    string Kind,
    Guid ApprovedByOperatorId,
    DateTimeOffset ApprovedUtc,
    bool ExplicitOperatorApproval,
    Guid? SourceRoomId = null,
    Guid? SourceMessageId = null);

public sealed record MemoryNoteDto(
    Guid NoteId,
    string Scope,
    long Version,
    string Kind,
    string Title,
    string Body,
    string? TopicKey,
    string Classification,
    string ValidUntil,
    string RetainUntil,
    string DisclosureMode,
    ImmutableArray<Guid> AllowedProviderIds,
    MemoryProvenanceDto Provenance,
    string ConflictState,
    ImmutableArray<Guid> ConflictingNoteIds,
    Guid? SupersededByNoteId,
    string? ResolutionReason,
    bool Stale,
    DateTimeOffset CreatedUtc,
    DateTimeOffset UpdatedUtc);

public sealed record MemoryDisclosureDto(
    Guid ProviderId,
    bool Allowed,
    string MaxClassification,
    ImmutableArray<string> AllowedKinds,
    string ExpiresUtcDay,
    long Revision,
    DateTimeOffset UpdatedUtc);

public sealed record MemoryStateDto(
    bool Enabled,
    MemoryConsentDto Consent,
    ImmutableArray<string> Scopes,
    int ConflictCount,
    ImmutableArray<MemoryDisclosureDto> Disclosures,
    // False while text of a deleted, expired or changed note may still be in the file. An expired note waits up to an hour.
    bool ForgottenTextErased = true);

public sealed record MemoryConsentUpdateRequest(
    Guid IdempotencyKey,
    bool Granted);

public sealed record MemoryCreateNoteRequest(
    Guid IdempotencyKey,
    Guid NoteId,
    string Scope,
    string Kind,
    string Title,
    string Body,
    string? TopicKey,
    string Classification,
    string ValidUntil,
    string RetainUntil,
    string DisclosureMode,
    ImmutableArray<Guid> AllowedProviderIds,
    string ProvenanceKind,
    bool ExplicitOperatorApproval,
    Guid? SourceRoomId,
    Guid? SourceMessageId,
    string? ExternalAccountSource);

public sealed record MemoryUpdateNoteRequest(
    long ExpectedVersion,
    string Title,
    string Body,
    string? TopicKey,
    string Classification,
    string ValidUntil,
    string RetainUntil,
    string DisclosureMode,
    ImmutableArray<Guid> AllowedProviderIds);

public sealed record MemorySupersededVersionDto(
    Guid NoteId,
    long ExpectedVersion);

public sealed record MemoryResolveConflictRequest(
    Guid IdempotencyKey,
    long WinningExpectedVersion,
    ImmutableArray<MemorySupersededVersionDto> SupersededNotes,
    string Reason,
    string? UpdatedWinningBody);

public sealed record MemoryDisclosureUpdateRequest(
    Guid IdempotencyKey,
    Guid ProviderId,
    bool Allowed,
    string MaxClassification,
    ImmutableArray<string> AllowedKinds,
    string ExpiresUtcDay);

public sealed record MemoryRevokeRequest(
    Guid IdempotencyKey);

public sealed record MemoryExportRequest(
    string Scope);

public sealed record MemoryExportDto(
    int SchemaVersion,
    string Scope,
    Guid OwnerOperatorId,
    MemoryConsentDto Consent,
    DateTimeOffset ExportedUtc,
    ImmutableArray<MemoryNoteDto> Notes,
    ImmutableArray<MemoryDisclosureDto> Disclosures);

public sealed record MemoryDeleteResultDto(
    Guid NoteId,
    bool Deleted);

public sealed record MemoryRevokeAllResultDto(
    int RevokedCount);

public sealed record MemoryError(string Code, string Detail);

public sealed record MemoryEnvelope<T>(
    [property: JsonPropertyName("schemaVersion")] int SchemaVersion,
    [property: JsonPropertyName("data")] T Data);

/// <summary>
/// Narrow C29 web service contract decoupled from SQLite storage so Poe.Collaboration.Web stays
/// dependency-clean and C27 can wire PersonalMemoryStore + C14 ProjectMemory at composition time.
/// </summary>
public interface IMemoryManagementService
{
    Task<MemoryStateDto> GetStateAsync(Caller caller, CancellationToken cancellation);
    Task<MemoryConsentDto> SetConsentAsync(Caller caller, MemoryConsentUpdateRequest request, CancellationToken cancellation);
    Task<ImmutableArray<MemoryNoteDto>> SearchNotesAsync(Caller caller, string scope, string? query, bool conflictsOnly, CancellationToken cancellation);
    Task<MemoryNoteDto?> InspectNoteAsync(Caller caller, string scope, Guid noteId, CancellationToken cancellation);
    Task<MemoryNoteDto> CreateNoteAsync(Caller caller, MemoryCreateNoteRequest request, CancellationToken cancellation);
    Task<MemoryNoteDto> UpdateNoteAsync(Caller caller, Guid noteId, MemoryUpdateNoteRequest request, CancellationToken cancellation);
    Task<MemoryDeleteResultDto> DeleteNoteAsync(Caller caller, Guid noteId, long expectedVersion, CancellationToken cancellation);
    Task<MemoryNoteDto> ResolveConflictAsync(Caller caller, Guid winningNoteId, MemoryResolveConflictRequest request, CancellationToken cancellation);
    Task<ImmutableArray<MemoryDisclosureDto>> ListDisclosuresAsync(Caller caller, CancellationToken cancellation);
    Task<MemoryDisclosureDto> SetDisclosureAsync(Caller caller, MemoryDisclosureUpdateRequest request, CancellationToken cancellation);
    Task<MemoryDisclosureDto> RevokeDisclosureAsync(Caller caller, Guid providerId, MemoryRevokeRequest request, CancellationToken cancellation);
    Task<MemoryRevokeAllResultDto> RevokeAllDisclosuresAsync(Caller caller, MemoryRevokeRequest request, CancellationToken cancellation);
    Task<MemoryExportDto> ExportAsync(Caller caller, MemoryExportRequest request, CancellationToken cancellation);
}
