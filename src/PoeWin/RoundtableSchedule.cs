using System.Collections.Immutable;
using Poe.Collaboration.Engine.Modes;
using Poe.Collaboration.Engine.Peer;
using Poe.Contracts;
using Poe.Contracts.V2;

namespace PoeWin;

internal static class RoundtableSchedule
{
    internal static readonly ICollaborationModeStrategy Strategy = ModeStrategyRegistry.Default.Resolve(StrategyRef.Roundtable);

    internal static Slot? NextSlot(RoomSpec spec, PeerState state)
    {
        var settled = ImmutableArray.CreateBuilder<SettledSlot>();
        foreach (var item in state.Items.Where(i => i.State == PeerItemState.Settled))
        {
            var slot = Strategy.Next(spec, settled.ToImmutable());
            if (slot is null || item.Status != TurnStatus.Success || slot.AgentId != item.Item.To ||
                Kind(slot.Purpose) != item.Item.Kind)
                return null;
            settled.Add(new(slot, TurnStatus.Success));
        }
        return Strategy.Next(spec, settled.ToImmutable());
    }

    internal sealed record PlannedTurn(PeerWorkKind Kind, Guid To, Guid? Reviewed);

    // Every turn of the room in order, as they follow when each one succeeds.
    internal static ImmutableArray<PlannedTurn> Plan(RoomSpec spec)
    {
        ImmutableArray<Guid> seats = [.. spec.Seats.Select(s => s.AgentId)];
        var settled = ImmutableArray.CreateBuilder<SettledSlot>();
        while (Strategy.Next(spec, settled.ToImmutable()) is { } slot) settled.Add(new(slot, TurnStatus.Success));
        return [.. settled.Select(s => new PlannedTurn(Kind(s.Slot.Purpose), s.Slot.AgentId,
            s.Slot.Purpose == TurnPurpose.PeerReply ? Reviewed(seats, s.Slot.AgentId) : null))];
    }

    // Each participant reviews the previous participant's assessment in seat order.
    static Guid Reviewed(ImmutableArray<Guid> seats, Guid reviewer) => seats[(seats.IndexOf(reviewer) + seats.Length - 1) % seats.Length];

    internal static PeerWorkKind Kind(TurnPurpose purpose) => purpose switch
    {
        TurnPurpose.InitialAssessment => PeerWorkKind.Assessment,
        TurnPurpose.PeerReply => PeerWorkKind.Question,
        TurnPurpose.Synthesis => PeerWorkKind.Synthesis,
        _ => throw new ContractException(ErrorCode.InvalidState)
    };

    internal static PeerSchedule? NextPeerWork(RoomSpec spec, PeerState state)
    {
        var slot = NextSlot(spec, state);
        if (slot?.Purpose == TurnPurpose.Synthesis)
            return new(slot.AgentId, PeerWorkKind.Synthesis, Guid.Empty, null,
                "Synthesize the room's assessments and peer discussion. Preserve unresolved disagreements.");
        if (slot?.Purpose != TurnPurpose.PeerReply) return null;

        var reviewed = Reviewed(state.Room.Seats, slot.AgentId);
        var parent = state.Items.Single(i => i.Item.Kind == PeerWorkKind.Assessment && i.Item.To == reviewed);
        return new(slot.AgentId, PeerWorkKind.Question, Guid.Empty, parent.Item.ItemId,
            "Respond to this participant's assessment and identify any remaining disagreement.");
    }
}
