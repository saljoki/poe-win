using System.Collections.Immutable;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Poe.Contracts;

namespace Poe.Collaboration.Engine.Modes;

/// <summary>
/// Canonical C26 v2 capability codes referenced by C18 mode strategies and policy seams.
/// Matches C26 (<c>Poe.Contracts.V2.Capabilities</c>) and C28 (<c>Poe.Policy.Capabilities</c>) verbatim.
/// </summary>
public static class ModeCapabilities
{
    public const string ParticipantsN = "rooms.participants.n";
    public const string StrategiesV2 = "rooms.strategies";
    public const string LimitsExtended = "rooms.limits.extended";
    public const string ToolsRead = "tools.read";
    public const string ToolsWrite = "tools.write";
    public const string ToolsShell = "tools.shell";
    public const string NetworkEgress = "network.egress";
    public const string ArtifactsExport = "artifacts.export";
    public const string MemoryWrite = "memory.write";
    public const string DelegationSubtask = "delegation.subtask";
    public const string SessionsInteractive = "sessions.interactive";
    public const string ConnectorsExternal = "connectors.external";
    public const string ChannelsRemote = "channels.remote";

    static readonly Regex Shape = new(@"\A[a-z][a-z0-9-]*(\.[a-z][a-z0-9-]*)+\z", RegexOptions.CultureInvariant);

    /// <summary>
    /// Structural room-mode capabilities that grant no tool, write, export, network, memory or delegation power.
    /// Used as the strict ceiling for adversarial red-team critique seats.
    /// </summary>
    public static readonly ImmutableHashSet<string> StructuralOnly =
        ImmutableHashSet.Create(StringComparer.Ordinal, ParticipantsN, StrategiesV2);

    /// <summary>
    /// All privileged execution/data/delegation capabilities that adversarial red seats must never receive.
    /// </summary>
    public static readonly ImmutableHashSet<string> Privileged =
        ImmutableHashSet.Create(
            StringComparer.Ordinal,
            LimitsExtended,
            ToolsRead,
            ToolsWrite,
            ToolsShell,
            NetworkEgress,
            ArtifactsExport,
            MemoryWrite,
            DelegationSubtask,
            SessionsInteractive,
            ConnectorsExternal,
            ChannelsRemote);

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

    public static ImmutableArray<string> Canonical(IEnumerable<string> codes) =>
        [.. codes.Distinct(StringComparer.Ordinal).OrderBy(c => c, StringComparer.Ordinal)];
}

/// <summary>
/// Collaboration strategy identifier mirroring C26 <c>StrategyRef</c>.
/// <c>roundtable@1</c>, <c>debate@1</c> and <c>lead-specialists@1</c> are v1 codes;
/// <c>research@1</c> and <c>red-team@1</c> require <c>rooms.strategies</c>.
/// </summary>
public sealed record StrategyRef(string Code, int Version)
{
    static readonly Regex CodeShape = new(@"\A[a-z][a-z0-9-]{0,63}\z", RegexOptions.CultureInvariant);

    public static readonly StrategyRef Roundtable = new("roundtable", 1);
    public static readonly StrategyRef Debate = new("debate", 1);
    public static readonly StrategyRef LeadSpecialists = new("lead-specialists", 1);
    public static readonly StrategyRef Research = new("research", 1);
    public static readonly StrategyRef RedTeam = new("red-team", 1);

    public static StrategyRef Default => Roundtable;

    [JsonIgnore]
    public bool IsV1 => this == Roundtable || this == Debate || this == LeadSpecialists;

    public void Validate()
    {
        if (Code is null || !CodeShape.IsMatch(Code) || Version is < 1 or > 1000)
            throw new ContractException(ErrorCode.InvalidInput);
    }

    public override string ToString() => $"{Code}@{Version}";
}

/// <summary>Participant seat descriptor mirroring C26 <c>Seat</c>.</summary>
public sealed record ModeSeat(Guid AgentId, string Role, long ExpectedEnrollmentRevision = 0)
{
    public void Validate()
    {
        if (AgentId == Guid.Empty || string.IsNullOrWhiteSpace(Role) || Role.Length > 128 || ExpectedEnrollmentRevision < 0)
            throw new ContractException(ErrorCode.InvalidInput);
    }

    public string NormalizedRole => Role.Trim().ToLowerInvariant();
}

/// <summary>Finite room execution bounds mirroring C26 <c>LimitsV2</c>.</summary>
public sealed record ModeLimits(int MaxRounds, int MaxTurns, int TurnTimeoutSeconds, int RoomTimeoutSeconds, int ContextBytes)
{
    public const int BaseMaxRounds = 3;
    public const int ExtendedMaxRounds = 6;
    public const int AbsoluteMaxTurns = 49;
    public const int MaxTurnTimeoutSeconds = 720;
    public const int BaseRoomTimeoutSeconds = 3600;
    public const int ExtendedRoomTimeoutSeconds = 7200;
    public const int MinContextBytes = 32768;
    public const int BaseMaxContextBytes = 65536;
    public const int ExtendedMaxContextBytes = 262144;

    public static ModeLimits PilotFor(int seats, int rounds = 3) =>
        new(rounds, Math.Min(seats * rounds + 1, AbsoluteMaxTurns), 120, 900, BaseMaxContextBytes);

    public void ValidateWithin(int seats, bool extended)
    {
        if (MaxRounds < 1 || MaxTurns < 2 || TurnTimeoutSeconds < 1 || RoomTimeoutSeconds < 1 ||
            TurnTimeoutSeconds > RoomTimeoutSeconds || ContextBytes < MinContextBytes)
            throw new ContractException(ErrorCode.InvalidInput);

        int maxRounds = extended ? ExtendedMaxRounds : BaseMaxRounds;
        int maxRoomSeconds = extended ? ExtendedRoomTimeoutSeconds : BaseRoomTimeoutSeconds;
        int maxContext = extended ? ExtendedMaxContextBytes : BaseMaxContextBytes;
        if (MaxRounds > maxRounds || MaxTurns > seats * MaxRounds + 1 || MaxTurns > AbsoluteMaxTurns ||
            TurnTimeoutSeconds > MaxTurnTimeoutSeconds || RoomTimeoutSeconds > maxRoomSeconds || ContextBytes > maxContext)
            throw new ContractException(ErrorCode.InvalidInput);
    }
}

/// <summary>
/// Mode-level room specification mirroring C26 <c>RoomSpec</c>.
/// Defaults to <see cref="StrategyRef.Roundtable"/> when <see cref="Strategy"/> is omitted via <see cref="Create"/>.
/// </summary>
public sealed record ModeRoomSpec(
    Guid RoomId,
    Guid? ProjectId,
    string Title,
    StrategyRef Strategy,
    ImmutableArray<ModeSeat> Seats,
    ModeLimits Limits,
    Classification Classification,
    string PolicyVersion,
    ImmutableArray<string> Capabilities)
{
    public const int MinSeats = 2;
    public const int MaxSeats = 8;

    public static ModeRoomSpec Create(
        Guid roomId,
        Guid? projectId,
        string title,
        StrategyRef? strategy,
        ImmutableArray<ModeSeat> seats,
        ModeLimits limits,
        Classification classification = Classification.NonSensitive,
        string policyVersion = "v2.policy.1",
        ImmutableArray<string> capabilities = default)
    {
        var effectiveStrategy = strategy ?? StrategyRef.Default;
        var caps = capabilities.IsDefault ? ImmutableArray<string>.Empty : capabilities;
        return new(roomId, projectId, title, effectiveStrategy, seats, limits, classification, policyVersion, caps);
    }

    public ImmutableArray<string> RequiredRoomCapabilities => ModeCapabilities.Canonical(
        (Capabilities.IsDefault ? [] : Capabilities)
            .Concat(Seats.IsDefault || Seats.Length <= 2 ? [] : [ModeCapabilities.ParticipantsN])
            .Concat(Strategy is { IsV1: false } ? [ModeCapabilities.StrategiesV2] : []));

    public void Validate()
    {
        if (RoomId == Guid.Empty) throw new ContractException(ErrorCode.InvalidInput);
        if (ProjectId is { } project && project == Guid.Empty) throw new ContractException(ErrorCode.InvalidInput);
        if (string.IsNullOrWhiteSpace(Title) || Title.Length > 256) throw new ContractException(ErrorCode.InvalidInput);
        if (Strategy is null) throw new ContractException(ErrorCode.InvalidInput);
        Strategy.Validate();
        if (!Enum.IsDefined(Classification)) throw new ContractException(ErrorCode.InvalidInput);
        if (Seats.IsDefault || Seats.Length is < MinSeats or > MaxSeats) throw new ContractException(ErrorCode.InvalidInput);
        foreach (var seat in Seats)
        {
            if (seat is null) throw new ContractException(ErrorCode.InvalidInput);
            seat.Validate();
        }
        if (Seats.Select(s => s.AgentId).Distinct().Count() != Seats.Length)
            throw new ContractException(ErrorCode.InvalidInput);
        if (string.IsNullOrWhiteSpace(PolicyVersion) || PolicyVersion.Length > 64)
            throw new ContractException(ErrorCode.InvalidInput);
        ModeCapabilities.ValidateSet(Capabilities);
        if (Limits is null) throw new ContractException(ErrorCode.InvalidInput);
        Limits.ValidateWithin(Seats.Length, Capabilities.Contains(ModeCapabilities.LimitsExtended));
        if (Seats.Length > 2 && !Capabilities.Contains(ModeCapabilities.ParticipantsN))
            throw new ContractException(ErrorCode.Denied);
        if (!Strategy.IsV1 && !Capabilities.Contains(ModeCapabilities.StrategiesV2))
            throw new ContractException(ErrorCode.Denied);
    }
}

/// <summary>
/// One deterministically planned turn slot, mirroring C26 <c>Slot(AgentId, Round, Purpose, Role)</c>
/// with an additional descriptive <see cref="Phase"/> label for mode transcripts and isolation rules.
/// </summary>
public sealed record ModeSlot(Guid AgentId, int Round, TurnPurpose Purpose, string Role, string Phase);

/// <summary>Settled turn slot mirroring C26 <c>SettledSlot</c>.</summary>
public sealed record SettledModeSlot(ModeSlot Slot, TurnStatus Status, string? DiagnosticCode = null);

/// <summary>Transcript message record evaluated by mode visibility and isolation rules.</summary>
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

/// <summary>Structured evidence citation for Research mode verification.</summary>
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
public sealed record ModeSourceRecord(string SourceId, string Locator, string ContentDigest, bool Verified, Visibility Visibility = Visibility.Room, ImmutableArray<Guid> RecipientIds = default)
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
            if (record is null || string.IsNullOrWhiteSpace(record.SourceId))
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

/// <summary>Policy authorization request passed to the separate C28 policy seam before every turn dispatch.</summary>
public sealed record ModePolicyRequest(
    Guid RoomId,
    Guid? ProjectId,
    StrategyRef Strategy,
    ModeSeat Seat,
    ModeSlot Slot,
    ImmutableArray<string> StrategyRequiredCapabilities,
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
/// Common deterministic mode strategy contract aligned with C26 <c>IModeStrategy</c>.
/// Scheduling (<see cref="Next"/>) is strictly pure; policy authorization lives behind <see cref="IModePolicy"/>.
/// </summary>
public interface IModeStrategy
{
    StrategyRef Strategy { get; }

    /// <summary>Capabilities the strategy requires from the room and every participant's effective set.</summary>
    ImmutableArray<string> Requires { get; }

    /// <summary>Validates mode-specific seat roles, participant counts and bounds before a room starts.</summary>
    void ValidateRoom(ModeRoomSpec room);

    /// <summary>
    /// Computes the next deterministic turn slot, or <c>null</c> when the finite turn plan is complete.
    /// Pure function: identical inputs always produce the identical output.
    /// </summary>
    ModeSlot? Next(ModeRoomSpec room, ImmutableArray<SettledModeSlot> settled);

    /// <summary>
    /// Filters visible history for a specific planned slot, enforcing independent initial proposals,
    /// role isolation, directed-recipient privacy and operator-only redaction.
    /// </summary>
    ImmutableArray<ModeMessage> FilterContext(
        ModeRoomSpec room,
        ModeSlot slot,
        IReadOnlyList<ModeMessage> history,
        long preStartCutoff);

    /// <summary>
    /// Declares the maximum capability ceiling this strategy permits for <paramref name="seat"/>.
    /// <c>null</c> means no mode-specific reduction beyond the host policy's live grants; a non-null set
    /// strictly caps the seat (for example, zero adversarial permissions for red-team seats).
    /// </summary>
    ImmutableHashSet<string>? SeatCapabilityCeiling(ModeSeat seat);

    /// <summary>
    /// Applies mode-specific output validation (such as citation verification in Research mode or
    /// preserving public dissent on Synthesis turns without forcing consensus).
    /// </summary>
    ModeOutcomeDecision EvaluateOutcome(
        ModeRoomSpec room,
        ModeSlot slot,
        ModeTurnOutcome outcome,
        IReadOnlyList<ModeMessage> visiblePriorHistory,
        ModeEvidenceCatalog evidenceCatalog);
}

/// <summary>Offline participant delegate used by deterministic fixture transcripts and C15/C27 integration.</summary>
public interface IModeParticipant
{
    Guid AgentId { get; }
    Task<ModeTurnOutcome> ExecuteAsync(
        ModeRoomSpec room,
        ModeSlot slot,
        ImmutableArray<ModeMessage> context,
        ImmutableArray<string> effectiveCapabilities,
        CancellationToken cancellation);
}
