using System.Collections.Immutable;
using Poe.Contracts;
using Poe.Contracts.V2;

namespace Poe.Collaboration.Engine.Modes;

/// <summary>
/// Lead-specialists collaboration strategy (<c>lead-specialists@1</c>), implementing C26 <see cref="IModeStrategy"/>.
/// Requires exactly one <c>lead</c> seat and one to seven specialist seats.
/// </summary>
public sealed class LeadSpecialistsStrategy : ICollaborationModeStrategy
{
    public static readonly LeadSpecialistsStrategy Instance = new();

    public StrategyRef Strategy => ModeStrategies.LeadSpecialists;
    public ImmutableArray<string> Requires => [];

    static (Seat Lead, ImmutableArray<Seat> Specialists) Partition(RoomSpec room)
    {
        Seat? lead = null;
        var specialists = ImmutableArray.CreateBuilder<Seat>();
        foreach (var seat in room.Seats)
        {
            if (ModeLifecycle.NormalizeRole(seat) == "lead")
            {
                if (lead is not null) throw new ContractException(ErrorCode.InvalidInput);
                lead = seat;
            }
            else specialists.Add(seat);
        }
        if (lead is null || specialists.Count < 1) throw new ContractException(ErrorCode.InvalidInput);
        return (lead, specialists.ToImmutable());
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
        var (lead, specialists) = Partition(room);
        int slot = ModeLifecycle.CountSuccesses(room, settled);
        int seatsPerRound = 1 + specialists.Length;
        int regular = seatsPerRound * room.Limits.MaxRounds;
        int totalSlots = Math.Min(regular + 1, room.Limits.MaxTurns);
        if (slot >= totalSlots) return null;

        if (slot == regular)
            return new(lead.AgentId, room.Limits.MaxRounds, TurnPurpose.Synthesis, lead.Role);

        int round = Math.Min(slot / seatsPerRound + 1, room.Limits.MaxRounds);
        int offset = slot % seatsPerRound;
        if (offset == 0)
        {
            bool framing = round == 1;
            return new(lead.AgentId, round, framing ? TurnPurpose.InitialAssessment : TurnPurpose.PeerReply, lead.Role);
        }

        var specialist = specialists[offset - 1];
        bool initialWork = round == 1;
        return new(specialist.AgentId, round, initialWork ? TurnPurpose.InitialAssessment : TurnPurpose.PeerReply, specialist.Role);
    }

    public string DescribePhase(RoomSpec room, Slot slot)
    {
        var (lead, _) = Partition(room);
        bool isLead = slot.AgentId == lead.AgentId;
        return slot.Purpose switch
        {
            TurnPurpose.Synthesis => "lead-synthesis",
            TurnPurpose.InitialAssessment => isLead ? "lead-framing" : "specialist-work",
            _ => isLead ? "lead-review" : "specialist-revision"
        };
    }

    public ImmutableArray<ModeMessage> FilterContext(
        RoomSpec room,
        Slot slot,
        IReadOnlyList<ModeMessage> history,
        long preStartCutoff)
    {
        var (lead, _) = Partition(room);
        string phase = DescribePhase(room, slot);
        var result = ImmutableArray.CreateBuilder<ModeMessage>();

        foreach (var message in history)
        {
            if (!ModeLifecycle.IsBaseVisible(message, slot.AgentId)) continue;

            if (phase == "lead-framing")
            {
                if (message.Sequence >= preStartCutoff) continue;
            }
            else if (phase == "specialist-work")
            {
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
