using System.Collections.Immutable;
using Poe.Contracts;

namespace Poe.Collaboration.Engine.Modes;

/// <summary>
/// Debate collaboration strategy (<c>debate@1</c>).
/// Enforces independent round-1 proposals (frozen pre-start brief only), bounded cross-critique rounds,
/// and a final synthesis that retains explicit unresolved disagreements without forcing consensus.
/// Supports an optional single <c>moderator</c> / <c>synthesizer</c> seat (with at least 2 debaters);
/// otherwise seat 0 performs synthesis.
/// </summary>
public sealed class DebateStrategy : IModeStrategy
{
    public static readonly DebateStrategy Instance = new();

    public StrategyRef Strategy => StrategyRef.Debate;
    public ImmutableArray<string> Requires => [];

    static bool IsModerator(ModeSeat seat) => seat.NormalizedRole is "moderator" or "synthesizer";

    static (ImmutableArray<ModeSeat> Debaters, ModeSeat? Moderator) Partition(ModeRoomSpec room)
    {
        var debaters = ImmutableArray.CreateBuilder<ModeSeat>();
        ModeSeat? moderator = null;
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

    public void ValidateRoom(ModeRoomSpec room)
    {
        if (room is null) throw new ContractException(ErrorCode.InvalidInput);
        room.Validate();
        if (room.Strategy != Strategy) throw new ContractException(ErrorCode.InvalidInput);
        Partition(room);
    }

    public ModeSlot? Next(ModeRoomSpec room, ImmutableArray<SettledModeSlot> settled)
    {
        ValidateRoom(room);
        var (debaters, moderator) = Partition(room);
        int slot = ModeLifecycle.CountSuccesses(room, settled);
        int count = debaters.Length;
        int regular = count * room.Limits.MaxRounds;
        int totalSlots = Math.Min(regular + 1, room.Limits.MaxTurns);
        if (slot >= totalSlots) return null;

        if (slot == regular)
        {
            var synthesizer = moderator ?? debaters[0];
            return new(synthesizer.AgentId, room.Limits.MaxRounds, TurnPurpose.Synthesis, synthesizer.Role, "debate-synthesis");
        }

        var seat = debaters[slot % count];
        int round = Math.Min(slot / count + 1, room.Limits.MaxRounds);
        bool initial = slot < count;
        return new(
            seat.AgentId,
            round,
            initial ? TurnPurpose.InitialAssessment : TurnPurpose.PeerReply,
            seat.Role,
            initial ? "independent-proposal" : "cross-critique");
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
            var restricted = outcome with { Visibility = Visibility.Operator, RecipientIds = [], DiagnosticCode = "routing.invalid" };
            return new(true, restricted, "routing.invalid");
        }

        // Preserve explicit unresolved disagreement: debate never forces consensus.
        if (slot.Purpose == TurnPurpose.Synthesis)
            outcome = ModeLifecycle.PreservePublicDisagreements(outcome, visiblePriorHistory);

        return new(true, outcome, outcome.DiagnosticCode);
    }
}
