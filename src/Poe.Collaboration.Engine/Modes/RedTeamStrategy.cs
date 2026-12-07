using System.Collections.Immutable;
using Poe.Contracts;

namespace Poe.Collaboration.Engine.Modes;

/// <summary>
/// Red-team / red-blue collaboration strategy (<c>red-team@1</c>, requires <c>rooms.strategies</c>).
/// Requires at least one <c>blue</c> seat and at least one <c>red</c> seat, plus at most one optional
/// <c>arbiter</c> seat; unrecognized roles are refused.
/// Round 1 runs independent <c>blue</c> proposal(s) followed by independent <c>red</c> adversarial critique(s).
/// Subsequent rounds alternate <c>blue</c> defense/mitigation and <c>red</c> critique within finite bounds,
/// concluding with <c>arbiter</c> (or first <c>blue</c>) synthesis preserving all unresolved red-team risks.
/// Security invariant: <c>red</c> seats receive zero adversarial permissions (strictly capped to structural
/// room-mode capability flags; never tools, writes, shell, network egress, export, memory write or delegation).
/// </summary>
public sealed class RedTeamStrategy : IModeStrategy
{
    public static readonly RedTeamStrategy Instance = new();

    public StrategyRef Strategy => StrategyRef.RedTeam;
    public ImmutableArray<string> Requires => [ModeCapabilities.StrategiesV2];

    static (ImmutableArray<ModeSeat> Blues, ImmutableArray<ModeSeat> Reds, ModeSeat? Arbiter) Partition(ModeRoomSpec room)
    {
        var blues = ImmutableArray.CreateBuilder<ModeSeat>();
        var reds = ImmutableArray.CreateBuilder<ModeSeat>();
        ModeSeat? arbiter = null;
        foreach (var seat in room.Seats)
        {
            switch (seat.NormalizedRole)
            {
                case "blue":
                    blues.Add(seat);
                    break;
                case "red":
                    reds.Add(seat);
                    break;
                case "arbiter":
                    if (arbiter is not null) throw new ContractException(ErrorCode.InvalidInput);
                    arbiter = seat;
                    break;
                default:
                    throw new ContractException(ErrorCode.InvalidInput);
            }
        }
        if (blues.Count < 1 || reds.Count < 1) throw new ContractException(ErrorCode.InvalidInput);
        return (blues.ToImmutable(), reds.ToImmutable(), arbiter);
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
        var (blues, reds, arbiter) = Partition(room);
        int slot = ModeLifecycle.CountSuccesses(room, settled);
        int perRound = blues.Length + reds.Length;
        int regular = perRound * room.Limits.MaxRounds;
        int totalSlots = Math.Min(regular + 1, room.Limits.MaxTurns);
        if (slot >= totalSlots) return null;

        if (slot == regular)
        {
            var synthesizer = arbiter ?? blues[0];
            return new(synthesizer.AgentId, room.Limits.MaxRounds, TurnPurpose.Synthesis, synthesizer.Role, "red-blue-synthesis");
        }

        int round = Math.Min(slot / perRound + 1, room.Limits.MaxRounds);
        int offset = slot % perRound;
        if (offset < blues.Length)
        {
            var blue = blues[offset];
            bool initial = round == 1;
            return new(
                blue.AgentId,
                round,
                initial ? TurnPurpose.InitialAssessment : TurnPurpose.PeerReply,
                blue.Role,
                initial ? "blue-proposal" : "blue-defense");
        }

        var red = reds[offset - blues.Length];
        return new(red.AgentId, round, TurnPurpose.PeerReply, red.Role, "red-critique");
    }

    public ImmutableArray<ModeMessage> FilterContext(
        ModeRoomSpec room,
        ModeSlot slot,
        IReadOnlyList<ModeMessage> history,
        long preStartCutoff)
    {
        var result = ImmutableArray.CreateBuilder<ModeMessage>();
        foreach (var message in history)
        {
            if (!ModeLifecycle.IsBaseVisible(message, slot.AgentId)) continue;

            if (slot.Phase == "blue-proposal")
            {
                // Multiple blue seats produce independent initial proposals from the pre-start brief only.
                if (message.Sequence >= preStartCutoff) continue;
            }
            else if (slot.Phase == "red-critique" && slot.Round == 1)
            {
                // Round-1 red seats see the brief and settled round-1 blue proposals, never sibling
                // round-1 red critiques, keeping adversarial assessments independent.
                bool inBrief = message.Sequence < preStartCutoff;
                bool isRound1BlueProposal = message.Round == 1 && message.Phase == "blue-proposal";
                if (!inBrief && !isRound1BlueProposal) continue;
            }

            result.Add(message);
        }
        return result.ToImmutable();
    }

    /// <summary>
    /// Red seats never gain adversarial permissions: every tool, write, shell, egress, export, memory,
    /// delegation or extended-limit capability is stripped unconditionally.
    /// </summary>
    public ImmutableHashSet<string>? SeatCapabilityCeiling(ModeSeat seat) =>
        seat.NormalizedRole == "red" ? ModeCapabilities.StructuralOnly : null;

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

        if (slot.Purpose == TurnPurpose.Synthesis)
            outcome = ModeLifecycle.PreservePublicDisagreements(outcome, visiblePriorHistory);

        return new(true, outcome, outcome.DiagnosticCode);
    }
}
