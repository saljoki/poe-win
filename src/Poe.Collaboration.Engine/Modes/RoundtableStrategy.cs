using System.Collections.Immutable;
using Poe.Contracts;

namespace Poe.Collaboration.Engine.Modes;

/// <summary>
/// Default collaboration strategy (<c>roundtable@1</c>).
/// Matches v1 <c>RoomService</c> / <c>Roundtable</c> slot order exactly for 2 seats and scales deterministically
/// to 2–8 seats: independent round-1 assessments, alternating peer replies across configured rounds,
/// and one final synthesis by seat 0 when <c>MaxTurns</c> allows a slot beyond <c>Seats.Length * MaxRounds</c>.
/// </summary>
public sealed class RoundtableStrategy : IModeStrategy
{
    public static readonly RoundtableStrategy Instance = new();

    public StrategyRef Strategy => StrategyRef.Roundtable;
    public ImmutableArray<string> Requires => [];

    public void ValidateRoom(ModeRoomSpec room)
    {
        if (room is null) throw new ContractException(ErrorCode.InvalidInput);
        room.Validate();
        if (room.Strategy != Strategy) throw new ContractException(ErrorCode.InvalidInput);
    }

    public ModeSlot? Next(ModeRoomSpec room, ImmutableArray<SettledModeSlot> settled)
    {
        ValidateRoom(room);
        int slot = ModeLifecycle.CountSuccesses(room, settled);
        int seats = room.Seats.Length;
        int regular = seats * room.Limits.MaxRounds;
        int totalSlots = Math.Min(regular + 1, room.Limits.MaxTurns);
        if (slot >= totalSlots) return null;

        if (slot == regular)
        {
            var synthSeat = room.Seats[0];
            return new(synthSeat.AgentId, room.Limits.MaxRounds, TurnPurpose.Synthesis, synthSeat.Role, "roundtable-synthesis");
        }

        var seat = room.Seats[slot % seats];
        int round = Math.Min(slot / seats + 1, room.Limits.MaxRounds);
        var purpose = slot < seats ? TurnPurpose.InitialAssessment : TurnPurpose.PeerReply;
        string phase = purpose == TurnPurpose.InitialAssessment ? "initial-assessment" : "peer-reply";
        return new(seat.AgentId, round, purpose, seat.Role, phase);
    }

    public ImmutableArray<ModeMessage> FilterContext(
        ModeRoomSpec room,
        ModeSlot slot,
        IReadOnlyList<ModeMessage> history,
        long preStartCutoff) =>
        ModeLifecycle.FilterStandardContext(slot, history, preStartCutoff);

    public ImmutableHashSet<string>? SeatCapabilityCeiling(ModeSeat seat) => null;

    public ModeOutcomeDecision EvaluateOutcome(
        ModeRoomSpec room,
        ModeSlot slot,
        ModeTurnOutcome outcome,
        IReadOnlyList<ModeMessage> visiblePriorHistory,
        ModeEvidenceCatalog evidenceCatalog)
    {
        outcome.Validate();
        if (outcome.Status != TurnStatus.Success)
            return new(true, outcome, outcome.DiagnosticCode);

        if (!ModeLifecycle.HasValidAudience(room, outcome))
        {
            // A rejected private address never widens to a broadcast.
            var restricted = outcome with { Visibility = Visibility.Operator, RecipientIds = [], DiagnosticCode = "routing.invalid" };
            return new(true, restricted, "routing.invalid");
        }

        if (slot.Purpose == TurnPurpose.Synthesis)
            outcome = ModeLifecycle.PreservePublicDisagreements(outcome, visiblePriorHistory);

        return new(true, outcome, outcome.DiagnosticCode);
    }
}
