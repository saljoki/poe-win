using System.Collections.Immutable;
using Poe.Contracts;
using Poe.Contracts.V2;

namespace Poe.Collaboration.Engine.Modes;

/// <summary>
/// Default collaboration strategy (<c>roundtable@1</c>), implementing C26 <see cref="IModeStrategy"/>.
/// Matches v1 <c>RoomService</c> / <c>Roundtable</c> slot order exactly for 2 seats (including historical
/// v1-lifted rooms with <see cref="V1Origin"/>) and scales deterministically to 2–8 seats.
/// </summary>
public sealed class RoundtableStrategy : ICollaborationModeStrategy
{
    public static readonly RoundtableStrategy Instance = new();

    public StrategyRef Strategy => ModeStrategies.Roundtable;
    public ImmutableArray<string> Requires => [];

    public void ValidateRoom(RoomSpec room, bool requireNew = false)
    {
        if (room is null) throw new ContractException(ErrorCode.InvalidInput);
        if (requireNew) room.ValidateNew(); else room.Validate();
        if (room.Strategy != Strategy) throw new ContractException(ErrorCode.InvalidInput);
    }

    public Slot? Next(RoomSpec room, ImmutableArray<SettledSlot> settled)
    {
        ValidateRoom(room, requireNew: false);
        int slot = ModeLifecycle.CountSuccesses(room, settled);
        int seats = room.Seats.Length;
        int regular = seats * room.Limits.MaxRounds;
        int totalSlots = Math.Min(regular + 1, room.Limits.MaxTurns);
        if (slot >= totalSlots) return null;

        if (slot == regular)
        {
            var synthSeat = room.Seats[0];
            return new(synthSeat.AgentId, room.Limits.MaxRounds, TurnPurpose.Synthesis, synthSeat.Role);
        }

        var seat = room.Seats[slot % seats];
        int round = Math.Min(slot / seats + 1, room.Limits.MaxRounds);
        var purpose = slot < seats ? TurnPurpose.InitialAssessment : TurnPurpose.PeerReply;
        return new(seat.AgentId, round, purpose, seat.Role);
    }

    public string DescribePhase(RoomSpec room, Slot slot) => slot.Purpose switch
    {
        TurnPurpose.InitialAssessment => "initial-assessment",
        TurnPurpose.Synthesis => "roundtable-synthesis",
        _ => "peer-reply"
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
