using System.Collections.Immutable;
using System.Text.RegularExpressions;
using Poe.Contracts;
using Poe.Contracts.V2;

namespace Poe.Collaboration.Engine.Modes;

/// <summary>
/// C18 mode strategy references extending C26's built-in v1 strategy codes (<c>roundtable@1</c>,
/// <c>debate@1</c>, <c>lead-specialists@1</c>) with v2 strategies (<c>research@1</c>, <c>red-team@1</c>).
/// </summary>
public static class ModeStrategies
{
    public static readonly StrategyRef Roundtable = StrategyRef.Roundtable;
    public static readonly StrategyRef Debate = StrategyRef.Debate;
    public static readonly StrategyRef LeadSpecialists = StrategyRef.LeadSpecialists;
    public static readonly StrategyRef Research = new("research", 1);
    public static readonly StrategyRef RedTeam = new("red-team", 1);

    public static StrategyRef Default => StrategyRef.Roundtable;
}

/// <summary>
/// Capability ceiling definitions anchored directly to C26 <see cref="Capabilities"/>.
/// </summary>
public static class ModeCapabilities
{
    static readonly Regex Shape = new(@"\A[a-z][a-z0-9-]*(\.[a-z][a-z0-9-]*)+\z", RegexOptions.CultureInvariant);

    /// <summary>
    /// Structural room-mode capabilities that grant zero tool, write, export, memory, session, network or delegation power.
    /// Enforced as the strict ceiling for adversarial red-team critique seats.
    /// </summary>
    public static readonly ImmutableHashSet<string> StructuralOnly =
        ImmutableHashSet.Create(StringComparer.Ordinal, Capabilities.ParticipantsN, Capabilities.StrategiesV2);

    /// <summary>
    /// All non-structural C26 capabilities (including <see cref="Capabilities.Delegation"/> = <c>rooms.delegation</c>,
    /// tools, egress, export, memory, sessions and extended limits) that red-team seats must never receive.
    /// </summary>
    public static readonly ImmutableHashSet<string> Privileged =
        ImmutableHashSet.Create(
            StringComparer.Ordinal,
            Capabilities.LimitsExtended,
            Capabilities.ToolsRead,
            Capabilities.ToolsWrite,
            Capabilities.MemoryProjectRead,
            Capabilities.MemoryPersonalRead,
            Capabilities.SessionResume,
            Capabilities.ArtifactsRead,
            Capabilities.ArtifactsExport,
            Capabilities.Delegation,
            Capabilities.NetworkEgress);

    public static void ValidateCode(string? code)
    {
        if (code is not { Length: > 2 and <= 64 } || !Shape.IsMatch(code))
            throw new ContractException(ErrorCode.InvalidInput);
    }

    public static void ValidateSet(ImmutableArray<string> codes)
    {
        if (codes.IsDefault) throw new ContractException(ErrorCode.InvalidInput);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var code in codes)
        {
            ValidateCode(code);
            if (!seen.Add(code)) throw new ContractException(ErrorCode.InvalidInput);
        }
    }
}

/// <summary>Transcript message record evaluated by mode visibility, context budget and isolation rules.</summary>
public sealed record ModeMessage(
    long Sequence,
    Guid MessageId,
    SenderKind SenderKind,
    Guid SenderId,
    ImmutableArray<Guid> RecipientIds,
    MessageKind Kind,
    Visibility Visibility,
    int? Round,
    string? Phase,
    string Content,
    ImmutableArray<string> Disagreements,
    ImmutableArray<EvidenceCitation> Citations = default,
    string Provenance = "provider");

/// <summary>Structured evidence citation verified by <see cref="ResearchStrategy"/>.</summary>
public sealed record EvidenceCitation(
    string SourceId,
    string Locator,
    string Claim,
    string? ExcerptDigest = null,
    bool ClaimedVerified = true)
{
    static readonly Regex DigestShape = new(@"\A[0-9a-f]{64}\z", RegexOptions.CultureInvariant);

    public bool IsStructurallyValid() =>
        !string.IsNullOrWhiteSpace(SourceId) && SourceId.Length <= 128 &&
        !string.IsNullOrWhiteSpace(Locator) && Locator.Length <= 256 &&
        !string.IsNullOrWhiteSpace(Claim) && Claim.Length <= 512 &&
        (ExcerptDigest is null || DigestShape.IsMatch(ExcerptDigest));
}

/// <summary>Authoritative room-known source entry used to verify Research mode citations.</summary>
public sealed record ModeSourceRecord(
    string SourceId,
    string Locator,
    string ContentDigest,
    bool Verified,
    Visibility Visibility = Visibility.Room,
    ImmutableArray<Guid> RecipientIds = default)
{
    public bool IsVisibleTo(Guid agentId) =>
        Visibility == Visibility.Room ||
        (Visibility == Visibility.Recipients && !RecipientIds.IsDefault && RecipientIds.Contains(agentId));
}

/// <summary>Immutable catalog of authoritative sources available in a room.</summary>
public sealed class ModeEvidenceCatalog
{
    public static readonly ModeEvidenceCatalog Empty = new([]);

    readonly ImmutableDictionary<string, ModeSourceRecord> sources;

    public ModeEvidenceCatalog(IEnumerable<ModeSourceRecord> records)
    {
        ArgumentNullException.ThrowIfNull(records);
        var builder = ImmutableDictionary.CreateBuilder<string, ModeSourceRecord>(StringComparer.Ordinal);
        foreach (var record in records)
        {
            if (record is null || string.IsNullOrWhiteSpace(record.SourceId) || string.IsNullOrWhiteSpace(record.Locator))
                throw new ContractException(ErrorCode.InvalidInput);
            builder[record.SourceId] = record;
        }
        sources = builder.ToImmutable();
    }

    public bool IsEmpty => sources.IsEmpty;
    public int Count => sources.Count;

    public bool TryGetVisible(string sourceId, Guid agentId, out ModeSourceRecord record)
    {
        if (sources.TryGetValue(sourceId, out var found) && found.IsVisibleTo(agentId))
        {
            record = found;
            return true;
        }
        record = default!;
        return false;
    }
}

/// <summary>Result returned by an agent participant for a single planned mode turn.</summary>
public sealed record ModeTurnOutcome(
    TurnStatus Status,
    string? Answer,
    ImmutableArray<string> Disagreements,
    Visibility Visibility = Visibility.Room,
    ImmutableArray<Guid> RecipientIds = default,
    ImmutableArray<EvidenceCitation> Citations = default,
    string? DiagnosticCode = null,
    bool ClaimsConsensus = false,
    bool ReportsEvidenceGap = false)
{
    public const int MaxAnswerLength = 16384;
    public const int MaxDisagreements = 16;
    public const int MaxCitations = 32;

    public void Validate()
    {
        if (!Enum.IsDefined(Status) || !Enum.IsDefined(Visibility) || Disagreements.IsDefault)
            throw new ContractException(ErrorCode.InvalidInput);
        if (Disagreements.Length > MaxDisagreements)
            throw new ContractException(ErrorCode.InvalidInput);
        foreach (var d in Disagreements)
        {
            if (string.IsNullOrWhiteSpace(d) || d.Length > 512)
                throw new ContractException(ErrorCode.InvalidInput);
        }
        if (!Citations.IsDefault && Citations.Length > MaxCitations)
            throw new ContractException(ErrorCode.InvalidInput);
        if (Status == TurnStatus.Success)
        {
            if (string.IsNullOrWhiteSpace(Answer) || Answer.Length > MaxAnswerLength)
                throw new ContractException(ErrorCode.InvalidInput);
            if (Visibility == Visibility.Recipients && (RecipientIds.IsDefaultOrEmpty || RecipientIds.Any(id => id == Guid.Empty)))
                throw new ContractException(ErrorCode.InvalidInput);
        }
        else
        {
            if (Answer is not null || !Disagreements.IsEmpty || (!Citations.IsDefault && !Citations.IsEmpty))
                throw new ContractException(ErrorCode.InvalidInput);
        }
    }
}

/// <summary>Validated outcome produced by mode-specific outcome screening.</summary>
public sealed record ModeOutcomeDecision(
    bool Accepted,
    ModeTurnOutcome EffectiveOutcome,
    string? DiagnosticCode = null);

/// <summary>Recorded turn receipt including the settled C26 <see cref="SettledSlot"/> and diagnostic metadata.</summary>
public sealed record ModeSettledRecord(
    SettledSlot Settled,
    string Phase,
    string? DiagnosticCode = null);

/// <summary>Explicit deterministic room lifecycle status after evaluating settled slots.</summary>
public enum ModeRoomStatus
{
    Running,
    Paused,
    Cancelled,
    Completed
}

/// <summary>Explicit termination or pause decision returned by mode lifecycle evaluation.</summary>
public sealed record ModeTermination(
    ModeRoomStatus Status,
    string Reason,
    ImmutableArray<string> PreservedDisagreements,
    bool HasUnresolvedDisagreement);

/// <summary>
/// Policy authorization request passed to the separate C28 policy seam before every turn dispatch.
/// Carries the authoritative room + strategy required capabilities as well as any strategy seat ceiling.
/// </summary>
public sealed record ModePolicyRequest(
    Guid RoomId,
    Guid? ProjectId,
    StrategyRef Strategy,
    Seat Seat,
    Slot Slot,
    string Phase,
    ImmutableArray<string> RequiredCapabilities,
    ImmutableArray<string> StrategyCapabilityCeiling);

/// <summary>Policy decision returned by the separate C28 policy seam.</summary>
public sealed record ModePolicyDecision(
    bool Permitted,
    ImmutableArray<string> EffectiveCapabilities,
    string Reason);

/// <summary>
/// Separate policy seam (C28 boundary): mode strategies never grant or widen capabilities.
/// The host/policy supplies live grants and authorizes each turn; the strategy intersects with its role ceiling.
/// </summary>
public interface IModePolicy
{
    ModePolicyDecision AuthorizeTurn(ModePolicyRequest request);
}

/// <summary>
/// C18 collaboration mode strategy contract extending C26's <see cref="IModeStrategy"/>.
/// Scheduling (<see cref="IModeStrategy.Next"/>) is strictly pure; policy authorization lives behind <see cref="IModePolicy"/>.
/// </summary>
public interface ICollaborationModeStrategy : IModeStrategy
{
    /// <summary>
    /// Validates mode-specific seat roles, counts and C26 room invariants.
    /// Pass <paramref name="requireNew"/> = <c>true</c> when admitting a new room (enforcing <see cref="RoomSpec.ValidateNew"/>
    /// and refusing <see cref="V1Origin"/>); pass <c>false</c> when interpreting stored/lifted history.
    /// </summary>
    void ValidateRoom(RoomSpec room, bool requireNew = false);

    /// <summary>Returns the deterministic mode phase label for a planned or settled C26 <see cref="Slot"/>.</summary>
    string DescribePhase(RoomSpec room, Slot slot);

    /// <summary>
    /// Filters visible history for a specific planned slot, enforcing independent initial proposals,
    /// role isolation, directed-recipient privacy and operator-only redaction.
    /// </summary>
    ImmutableArray<ModeMessage> FilterContext(
        RoomSpec room,
        Slot slot,
        IReadOnlyList<ModeMessage> history,
        long preStartCutoff);

    /// <summary>
    /// Declares the maximum capability ceiling this strategy permits for <paramref name="seat"/>.
    /// <c>null</c> means no mode-specific reduction beyond the host policy's live grants; a non-null set
    /// strictly caps the seat (for example, zero adversarial permissions for red-team seats).
    /// </summary>
    ImmutableHashSet<string>? SeatCapabilityCeiling(Seat seat);

    /// <summary>
    /// Applies mode-specific output validation (such as citation verification in Research mode or
    /// preserving public dissent on Synthesis turns without forcing consensus).
    /// </summary>
    ModeOutcomeDecision EvaluateOutcome(
        RoomSpec room,
        Slot slot,
        ModeTurnOutcome outcome,
        IReadOnlyList<ModeMessage> visiblePriorHistory,
        ModeEvidenceCatalog evidenceCatalog);
}

/// <summary>Offline participant delegate used by deterministic fixture transcripts and C15/C27 integration.</summary>
public interface IModeParticipant
{
    Guid AgentId { get; }
    Task<ModeTurnOutcome> ExecuteAsync(
        RoomSpec room,
        Slot slot,
        string phase,
        ImmutableArray<ModeMessage> context,
        ImmutableArray<string> effectiveCapabilities,
        CancellationToken cancellation);
}
