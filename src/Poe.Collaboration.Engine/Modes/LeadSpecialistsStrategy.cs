using System.Collections.Immutable;
using Poe.Contracts;

namespace Poe.Collaboration.Engine.Modes;

/// <summary>
/// Lead-specialists collaboration strategy (<c>lead-specialists@1</c>).
/// Requires exactly one <c>lead</c> seat and one to seven specialist seats.
/// Round 1 runs lead framing first, followed by independent bounded specialist work (each specialist sees
/// only the pre-start brief plus lead framing/directed guidance, never sibling specialists' round-1 outputs).
/// Subsequent rounds alternate lead review and specialist revisions within <c>MaxRounds</c> and <c>MaxTurns</c>,
/// finishing with lead synthesis that preserves unresolved specialist disagreements.
/// </summary>
public sealed class LeadSpecialistsStrategy : IModeStrategy
{
    public static readonly LeadSpecialistsStrategy Instance = new();

    public StrategyRef Strategy => StrategyRef.LeadSpecialists;
    public ImmutableArray<string> Requires => [];

    static (ModeSeat Lead, ImmutableArray<ModeSeat> Specialists) Partition(ModeRoomSpec room)
    {
        ModeSeat? lead = null;
        var specialists = ImmutableArray.CreateBuilder<ModeSeat>();
        foreach (var seat in room.Seats)
        {
            if (seat.NormalizedRole == "lead")
            {
                if (lead is not null) throw new ContractException(ErrorCode.InvalidInput);
                lead = seat;
            }
            else specialists.Add(seat);
        }
        if (lead is null || specialists.Count < 1) throw new ContractException(ErrorCode.InvalidInput);
        return (lead, specialists.ToImmutable());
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
        var (lead, specialists) = Partition(room);
        int slot = ModeLifecycle.CountSuccesses(room, settled);
        int seatsPerRound = 1 + specialists.Length;
        int regular = seatsPerRound * room.Limits.MaxRounds;
        int totalSlots = Math.Min(regular + 1, room.Limits.MaxTurns);
        if (slot >= totalSlots) return null;

        if (slot == regular)
            return new(lead.AgentId, room.Limits.MaxRounds, TurnPurpose.Synthesis, lead.Role, "lead-synthesis");

        int round = Math.Min(slot / seatsPerRound + 1, room.Limits.MaxRounds);
        int offset = slot % seatsPerRound;
        if (offset == 0)
        {
            bool framing = round == 1;
            return new(
                lead.AgentId,
                round,
                framing ? TurnPurpose.InitialAssessment : TurnPurpose.PeerReply,
                lead.Role,
                framing ? "lead-framing" : "lead-review");
        }

        var specialist = specialists[offset - 1];
        bool initialWork = round == 1;
        return new(
            specialist.AgentId,
            round,
            initialWork ? TurnPurpose.InitialAssessment : TurnPurpose.PeerReply,
            specialist.Role,
            initialWork ? "specialist-work" : "specialist-revision");
    }

    public ImmutableArray<ModeMessage> FilterContext(
        ModeRoomSpec room,
        ModeSlot slot,
        IReadOnlyList<ModeMessage> history,
        long preStartCutoff)
    {
        var (lead, _) = Partition(room);
        var result = ImmutableArray.CreateBuilder<ModeMessage>();

        foreach (var message in history)
        {
            if (!ModeLifecycle.IsBaseVisible(message, slot.AgentId)) continue;

            if (slot.Phase == "lead-framing")
            {
                if (message.Sequence >= preStartCutoff) continue;
            }
            else if (slot.Phase == "specialist-work")
            {
                // Specialists in round 1 see the frozen brief plus the lead's framing (broadcast or
                // directed to them), never sibling specialists' round-1 outputs.
                bool inBrief = message.Sequence < preStartCutoff;
                bool isLeadFraming = message.SenderKind == SenderKind.Agent &&
                                     message.SenderId == lead.AgentId &&
                                     message.Phase == "lead-framing";
                if (!inBrief && !isLeadFraming) continue;
            }

            result.Add(message);
        }

        return result.ToImmutable();
    }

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

        if (slot.Purpose == TurnPurpose.Synthesis)
            outcome = ModeLifecycle.PreservePublicDisagreements(outcome, visiblePriorHistory);

        return new(true, outcome, outcome.DiagnosticCode);
    }
}
