using System.Collections.Immutable;
using System.Text.Json;
using Poe.Contracts;
using Poe.Memory;
using Poe.Policy;

namespace Poe.Memory.Personal;

/// <summary>
/// Explicit scope coordinator composing C14 <see cref="ProjectMemory"/> (project scope) and
/// C29 <see cref="PersonalMemoryStore"/> (personal scope) without duplicating project storage.
/// Guarantees zero personal-to-project bleed: personal notes never appear in project queries,
/// project exports, or project turn context packets, and automatic sharing from personal to project
/// is unconditionally refused.
/// </summary>
public sealed class ScopedMemoryCoordinator
{
    readonly ProjectMemory projectMemory;
    readonly PersonalMemoryStore personalMemory;

    public ScopedMemoryCoordinator(ProjectMemory projectMemory, PersonalMemoryStore personalMemory)
    {
        this.projectMemory = projectMemory ?? throw new ArgumentNullException(nameof(projectMemory));
        this.personalMemory = personalMemory ?? throw new ArgumentNullException(nameof(personalMemory));
    }

    public bool IsPersonalMemoryEnabled => personalMemory.IsEnabled;

    /// <summary>
    /// Searches strictly within a single declared <see cref="KnowledgeScope"/>.
    /// Project scope queries ONLY C14 ProjectMemory; Personal scope queries ONLY PersonalMemoryStore.
    /// </summary>
    public ImmutableArray<ScopedSearchEntry> SearchScope(
        KnowledgeScope scope,
        Caller caller,
        Guid? projectOperatorHandle = null,
        string? query = null,
        bool onlyConflicting = false)
    {
        PersonalValidation.ValidateOperator(caller);
        if (!Enum.IsDefined(scope))
            throw new ContractException(ErrorCode.InvalidInput);
        if (query is not null && query.Length > 128)
            throw new ContractException(ErrorCode.InvalidInput);

        if (scope == KnowledgeScope.Personal)
        {
            var personal = personalMemory.SearchNotes(caller, query, onlyConflicting, includeSuperseded: false);
            return personal.Select(n => new ScopedSearchEntry(
                Scope: KnowledgeScope.Personal,
                NoteId: n.NoteId,
                Version: n.Version,
                Kind: n.Kind.ToString().ToLowerInvariant(),
                Title: n.Title,
                Text: n.Body,
                TopicKey: n.TopicKey,
                Provenance: n.Provenance.Kind.ToString(),
                ConflictState: n.ConflictState,
                ConflictingNoteIds: n.ConflictingNoteIds,
                Stale: n.Stale)).ToImmutableArray();
        }

        // Project scope: strictly C14 ProjectMemory. Never touches PersonalMemoryStore!
        if (projectOperatorHandle is null || projectOperatorHandle == Guid.Empty)
            throw new ContractException(ErrorCode.Unauthorized);

        string[] exportedRows;
        try
        {
            exportedRows = projectMemory.Export(projectOperatorHandle.Value);
        }
        catch (UnauthorizedAccessException)
        {
            throw new ContractException(ErrorCode.Unauthorized);
        }
        var tokens = string.IsNullOrWhiteSpace(query)
            ? []
            : query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var results = ImmutableArray.CreateBuilder<ScopedSearchEntry>();
        foreach (string rowJson in exportedRows)
        {
            using var doc = JsonDocument.Parse(rowJson);
            var root = doc.RootElement;
            string text = root.GetProperty("text").GetString() ?? string.Empty;
            string kind = root.GetProperty("kind").GetString() ?? "note";

            if (tokens.Length > 0 && !tokens.All(t => text.Contains(t, StringComparison.OrdinalIgnoreCase)))
                continue;

            if (onlyConflicting) continue;

            string provenance = root.TryGetProperty("sourceProvenance", out var prov) && prov.ValueKind == JsonValueKind.String
                ? prov.GetString()!
                : "project";

            bool stale = root.TryGetProperty("stale", out var staleEl) && staleEl.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.Number => staleEl.GetInt64() != 0,
                _ => false
            };

            results.Add(new ScopedSearchEntry(
                Scope: KnowledgeScope.Project,
                NoteId: Guid.ParseExact(root.GetProperty("id").GetString()!, "D"),
                Version: root.GetProperty("version").GetInt64(),
                Kind: kind,
                Title: $"Project {kind}",
                Text: text,
                TopicKey: null,
                Provenance: provenance,
                ConflictState: ConflictState.None,
                ConflictingNoteIds: ImmutableArray<Guid>.Empty,
                Stale: stale));
        }
        return results.ToImmutable();
    }

    /// <summary>
    /// Project recall delegates exclusively to C14 <see cref="ProjectMemory.ContextForTurn"/>.
    /// Personal memory can never bleed into project context packets.
    /// </summary>
    public byte[]? RecallProjectContext(
        Guid projectAgentHandle,
        TurnRequest turn,
        Room currentRoom,
        AgentRegistration registration,
        Classification clearance,
        string keywords) =>
        projectMemory.ContextForTurn(projectAgentHandle, turn, currentRoom, registration, clearance, keywords);

    /// <summary>
    /// Personal recall delegates exclusively to <see cref="PersonalMemoryStore.RecallForAgent"/>
    /// with full C28 policy + consent + provider disclosure verification.
    /// </summary>
    public byte[] RecallPersonalContext(PersonalRecallRequest request, IPolicyEngine policyEngine) =>
        personalMemory.RecallForAgent(request, policyEngine);

    /// <summary>
    /// Automatic or implicit promotion from personal memory to work project memory is forbidden by C29.
    /// Always fails closed.
    /// </summary>
    public void SharePersonalNoteToProject(Caller caller, Guid personalNoteId, Guid targetProjectId)
    {
        PersonalValidation.ValidateOperator(caller);
        throw new ContractException(ErrorCode.Denied);
    }

    /// <summary>
    /// Implicit ingestion from connected external accounts into personal memory is forbidden by C29.
    /// Always fails closed.
    /// </summary>
    public void IngestFromConnectedAccount(Caller caller, string accountSource, string rawContent)
    {
        PersonalValidation.ValidateOperator(caller);
        throw new ContractException(ErrorCode.Denied);
    }
}
