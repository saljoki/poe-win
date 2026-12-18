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

        // Each participant reviews the previous participant's assessment in seat order.
        int index = state.Room.Seats.IndexOf(slot.AgentId);
        var previous = state.Room.Seats[(index + state.Room.Seats.Length - 1) % state.Room.Seats.Length];
        var parent = state.Items.Single(i => i.Item.Kind == PeerWorkKind.Assessment && i.Item.To == previous);
        return new(slot.AgentId, PeerWorkKind.Question, Guid.Empty, parent.Item.ItemId,
            "Respond to this participant's assessment and identify any remaining disagreement.");
    }
}
