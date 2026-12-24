using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using Poe.Collaboration.Web.Features.Memory;
using Poe.Contracts;
using Poe.Memory.Personal;

namespace PoeWin;

// The memory page's view of the operator's personal notes. The host that mounts it has no project memory, so the project
// scope is refused: an empty list would say that there is one with nothing in it.
internal sealed class PersonalMemoryService(PersonalMemoryStore store, TimeProvider clock) : IMemoryManagementService
{
    const string Personal = "personal";

    public Task<MemoryStateDto> GetStateAsync(Caller caller, CancellationToken cancellation)
    {
        // An export is one consistent view. A search would stop counting conflicts at 128 notes.
        var all = store.Export(caller);
        return Task.FromResult(new MemoryStateDto(store.IsEnabled, Map(all.Consent), [Personal],
            all.Notes.Count(n => n.ConflictState == ConflictState.Conflicting), Map(all.ProviderDisclosures), store.ForgottenTextErased));
    }

    public Task<MemoryConsentDto> SetConsentAsync(Caller caller, MemoryConsentUpdateRequest request, CancellationToken cancellation) =>
        Task.FromResult(Map(request.Granted ? store.GrantConsent(caller) : store.RevokeConsent(caller)));

    public Task<ImmutableArray<MemoryNoteDto>> SearchNotesAsync(Caller caller, string scope, string? query, bool conflictsOnly,
        CancellationToken cancellation)
    {
        RequirePersonal(scope);
        // A note that lost a conflict is listed too, or the operator could not find it to delete it.
        return Task.FromResult(Map(store.SearchNotes(caller, query, conflictsOnly, includeSuperseded: true)));
    }

    public Task<MemoryNoteDto?> InspectNoteAsync(Caller caller, string scope, Guid noteId, CancellationToken cancellation)
    {
        RequirePersonal(scope);
        return Task.FromResult(store.InspectNote(caller, noteId) is { } note ? Map(note) : null);
    }

    public Task<MemoryNoteDto> CreateNoteAsync(Caller caller, MemoryCreateNoteRequest request, CancellationToken cancellation)
    {
        RequirePersonal(request.Scope);
        // The store takes the host's word for where a note came from. Nothing here checks a room or message, and the page offers
        // neither, so a note that names one is refused rather than recorded with a source that may be false.
        var kind = Parse<PersonalProvenanceKind>(request.ProvenanceKind);
        if (kind != PersonalProvenanceKind.OperatorDirect) throw new ContractException(ErrorCode.Denied);
        // The store checks the rest: the caller must be the approver, and a connected account is refused.
        var provenance = new PersonalProvenance(kind, caller.ActorId, clock.GetUtcNow(),
            request.ExplicitOperatorApproval, request.SourceRoomId, request.SourceMessageId, request.ExternalAccountSource);
        return Task.FromResult(Map(store.CreateNote(caller, new(request.NoteId, Parse<PersonalNoteKind>(request.Kind), request.Title,
            request.Body, Parse<Classification>(request.Classification), Day(request.ValidUntil), Day(request.RetainUntil), provenance,
            request.TopicKey, Parse<PersonalDisclosureMode>(request.DisclosureMode), request.AllowedProviderIds), request.IdempotencyKey)));
    }

    public Task<MemoryNoteDto> UpdateNoteAsync(Caller caller, Guid noteId, MemoryUpdateNoteRequest request, CancellationToken cancellation) =>
        Task.FromResult(Map(store.UpdateNote(caller, new(noteId, request.ExpectedVersion, request.Title, request.Body,
            Parse<Classification>(request.Classification), Day(request.ValidUntil), Day(request.RetainUntil), request.TopicKey,
            Parse<PersonalDisclosureMode>(request.DisclosureMode), request.AllowedProviderIds))));

    public Task<MemoryDeleteResultDto> DeleteNoteAsync(Caller caller, Guid noteId, long expectedVersion, CancellationToken cancellation)
    {
        store.DeleteNote(caller, noteId, expectedVersion);
        return Task.FromResult(new MemoryDeleteResultDto(noteId, true));
    }

    public Task<MemoryNoteDto> ResolveConflictAsync(Caller caller, Guid winningNoteId, MemoryResolveConflictRequest request,
        CancellationToken cancellation) =>
        Task.FromResult(Map(store.ResolveConflict(caller, new(winningNoteId, request.WinningExpectedVersion,
            [.. request.SupersededNotes.Select(n => new SupersededNoteVersion(n.NoteId, n.ExpectedVersion))], request.Reason,
            request.UpdatedWinningBody), request.IdempotencyKey)));

    public Task<ImmutableArray<MemoryDisclosureDto>> ListDisclosuresAsync(Caller caller, CancellationToken cancellation) =>
        Task.FromResult(Map(store.ListProviderDisclosures(caller)));

    public Task<MemoryDisclosureDto> SetDisclosureAsync(Caller caller, MemoryDisclosureUpdateRequest request, CancellationToken cancellation) =>
        Task.FromResult(Map(store.SetProviderDisclosure(caller, new(request.ProviderId, request.Allowed,
            Parse<Classification>(request.MaxClassification), [.. request.AllowedKinds.Select(Parse<PersonalNoteKind>)], Day(request.ExpiresUtcDay)))));

    public Task<MemoryDisclosureDto> RevokeDisclosureAsync(Caller caller, Guid providerId, MemoryRevokeRequest request, CancellationToken cancellation) =>
        Task.FromResult(Map(store.RevokeProviderDisclosure(caller, providerId)));

    public Task<MemoryRevokeAllResultDto> RevokeAllDisclosuresAsync(Caller caller, MemoryRevokeRequest request, CancellationToken cancellation) =>
        Task.FromResult(new MemoryRevokeAllResultDto(store.RevokeAllProviderDisclosures(caller)));

    public Task<MemoryExportDto> ExportAsync(Caller caller, MemoryExportRequest request, CancellationToken cancellation)
    {
        RequirePersonal(request.Scope);
        var all = store.Export(caller);
        return Task.FromResult(new MemoryExportDto(all.SchemaVersion, all.Scope, all.OwnerOperatorId, Map(all.Consent), all.ExportedUtc,
            Map(all.Notes), Map(all.ProviderDisclosures)));
    }

    static void RequirePersonal(string scope)
    {
        if (scope != Personal) throw new ContractException(scope == "project" ? ErrorCode.Denied : ErrorCode.InvalidInput);
    }

    static MemoryConsentDto Map(PersonalConsentState consent) => new(consent.OperatorId, consent.Granted, consent.Revision, consent.UpdatedUtc);

    static ImmutableArray<MemoryNoteDto> Map(ImmutableArray<PersonalNoteRecord> notes) => [.. notes.Select(Map)];

    static MemoryNoteDto Map(PersonalNoteRecord note) => new(note.NoteId, Personal, note.Version, Name(note.Kind), note.Title, note.Body,
        note.TopicKey, Name(note.Classification), Day(note.ValidUntil), Day(note.RetainUntil), Name(note.DisclosureMode), note.AllowedProviderIds,
        new(Name(note.Provenance.Kind), note.Provenance.ApprovedByOperatorId, note.Provenance.ApprovedUtc, note.Provenance.ExplicitOperatorApproval,
            note.Provenance.SourceRoomId, note.Provenance.SourceMessageId),
        Name(note.ConflictState), note.ConflictingNoteIds, note.SupersededByNoteId, note.ResolutionReason, note.Stale, note.CreatedUtc, note.UpdatedUtc);

    static ImmutableArray<MemoryDisclosureDto> Map(ImmutableArray<ProviderDisclosureRule> rules) => [.. rules.Select(Map)];

    static MemoryDisclosureDto Map(ProviderDisclosureRule rule) => new(rule.ProviderId, rule.Allowed, Name(rule.MaxClassification),
        [.. rule.AllowedKinds.Select(Name)], Day(rule.ExpiresUtcDay), rule.Revision, rule.UpdatedUtc);

    static string Name<T>(T value) where T : struct, Enum => JsonNamingPolicy.CamelCase.ConvertName(value.ToString());

    // Only the exact wire name. Enum.Parse would also take a number, other casing and a list.
    static T Parse<T>(string name) where T : struct, Enum
    {
        foreach (var value in Enum.GetValues<T>())
            if (Name(value) == name) return value;
        throw new ContractException(ErrorCode.InvalidInput);
    }

    const string DayFormat = "yyyy-MM-dd";
    static string Day(DateOnly day) => day.ToString(DayFormat, CultureInfo.InvariantCulture);
    static DateOnly Day(string day) => DateOnly.TryParseExact(day, DayFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var value)
        ? value : throw new ContractException(ErrorCode.InvalidInput);
}
