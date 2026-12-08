using System.Collections.Immutable;
using Poe.Contracts;
using Poe.Contracts.V2;

namespace Poe.Collaboration.Engine.Modes;

/// <summary>
/// Debate collaboration strategy (<c>debate@1</c>), implementing C26 <see cref="IModeStrategy"/>.
/// Enforces independent round-1 proposals (frozen pre-start brief only), bounded cross-critique rounds,
/// and a final synthesis that retains explicit unresolved disagreements without forcing consensus.
/// </summary>
public sealed class DebateStrategy : ICollaborationModeStrategy
{
    public static readonly DebateStrategy Instance = new();

    public StrategyRef Strategy => ModeStrategies.Debate;
    public ImmutableArray<string> Requires => [];

    static bool IsModerator(Seat seat) => ModeLifecycle.NormalizeRole(seat) is "moderator" or "synthesizer";

    static (ImmutableArray<Seat> Debaters, Seat? Moderator) Partition(RoomSpec room)
    {
        var debaters = ImmutableArray.CreateBuilder<Seat>();
        Seat? moderator = null;
        foreach (var seat in room.Seats)
        {
            if (IsModerator(seat))
            {
                if (moderator is not null) throw new ContractException(ErrorCode.InvalidInput);
                moderator = seat;
            }
            else debaters.Add(seat);
        }
        if (debaters.Count < 2) throw new ContractException(ErrorCode.InvalidInput);
        return (debaters.ToImmutable(), moderator);
    }

    public void ValidateRoom(RoomSpec room, bool requireNew = false)
    {
        if (room is null) throw new ContractException(ErrorCode.InvalidInput);
        if (requireNew) room.ValidateNew(); else room.Validate();
        if (room.Strategy != Strategy) throw new ContractException(ErrorCode.InvalidInput);
        Partition(room);
    }

    public Slot? Next(RoomSpec room, ImmutableArray<SettledSlot> settled)
    {
        ValidateRoom(room, requireNew: false);
        var (debaters, moderator) = Partition(room);
        int slot = ModeLifecycle.CountSuccesses(room, settled);
        int count = debaters.Length;
        int regular = count * room.Limits.MaxRounds;
        int totalSlots = Math.Min(regular + 1, room.Limits.MaxTurns);
        if (slot >= totalSlots) return null;

        if (slot == regular)
        {
            var synthesizer = moderator ?? debaters[0];
            return new(synthesizer.AgentId, room.Limits.MaxRounds, TurnPurpose.Synthesis, synthesizer.Role);
        }

        var seat = debaters[slot % count];
        int round = Math.Min(slot / count + 1, room.Limits.MaxRounds);
        bool initial = slot < count;
        return new(seat.AgentId, round, initial ? TurnPurpose.InitialAssessment : TurnPurpose.PeerReply, seat.Role);
    }

    public string DescribePhase(RoomSpec room, Slot slot) => slot.Purpose switch
    {
        TurnPurpose.InitialAssessment => "independent-proposal",
        TurnPurpose.Synthesis => "debate-synthesis",
        _ => "cross-critique"
    };

    public ImmutableArray<ModeMessage> FilterContext(
        RoomSpec room,
        Slot slot,
        IReadOnlyList<ModeMessage> history,
        long preStartCutoff) =>
        ModeLifecycle.FilterStandardContext(slot, history, preStartCutoff);

    public ImmutableHashSet<string>? SeatCapabilityCeiling(Seat seat) => null;

    public ModeOutcomeDecision EvaluateOutcome(
        RoomSpec room,
        Slot slot,
        ModeTurnOutcome outcome,
        IReadOnlyList<ModeMessage> visiblePriorHistory,
        ModeEvidenceCatalog evidenceCatalog)
    {
        if (outcome.Status == TurnStatus.Unknown)
        {
            var sanitized = ModeLifecycle.SanitizeUnknownOutcome(outcome);
            return new(true, sanitized, sanitized.DiagnosticCode);
        }
        outcome.Validate();
        if (outcome.Status != TurnStatus.Success)
        {
            var safeCode = ModeLifecycle.SanitizeProviderDiagnostic(outcome.DiagnosticCode, allowNull: true);
            return new(true, outcome with { DiagnosticCode = safeCode }, safeCode);
        }

        string? diag = ModeLifecycle.SanitizeProviderDiagnostic(outcome.DiagnosticCode, allowNull: true);
        outcome = outcome with { DiagnosticCode = diag };

        if (!ModeLifecycle.HasValidAudience(room, outcome))
        {
            var restricted = outcome with { Visibility = Visibility.Operator, RecipientIds = [], DiagnosticCode = "routing.invalid" };
            return new(true, restricted, "routing.invalid");
        }

        if (slot.Purpose == TurnPurpose.Synthesis)
            outcome = ModeLifecycle.PreservePublicDisagreements(outcome, visiblePriorHistory);

        return new(true, outcome, outcome.DiagnosticCode);
    }
}
