using System.Collections.Immutable;
using Poe.Collaboration.Engine.Peer;
using Poe.Contracts;

namespace PoeWin;

// One explicitly enabled synthetic exercise owns this log. Only its C15 coordinator appends work.
internal sealed class SyntheticPeerLog(Action<PeerEvent, PeerState>? onSettlement = null,
    Action<PeerEvent, PeerState>? afterSettlement = null) : IPeerLog
{
    readonly object gate = new();
    ImmutableArray<PeerEvent> events = [];
    PeerState? state;
    long claimVersion;

    internal PeerState State
    {
        get { lock (gate) return state ?? throw new ContractException(ErrorCode.NotFound); }
    }

    // A pause or other event can advance State.Version without replacing the current claim.
    internal long ClaimVersion
    {
        get { lock (gate) return claimVersion; }
    }

    public Task<ImmutableArray<PeerEvent>> ReadAsync(Guid roomId, CancellationToken cancellation)
    {
        lock (gate)
        {
            cancellation.ThrowIfCancellationRequested();
            if (state != null && state.Room.RoomId != roomId) throw new ContractException(ErrorCode.NotFound);
            return Task.FromResult(events);
        }
    }

    public Task<long> AppendAsync(Guid roomId, long expectedVersion, ImmutableArray<PeerEvent> batch, CancellationToken cancellation)
    {
        lock (gate)
        {
            cancellation.ThrowIfCancellationRequested();
            if (events.Length != expectedVersion || (state != null && state.Room.RoomId != roomId))
                throw new ContractException(ErrorCode.StaleVersion);

            var next = events.AddRange(batch.Select((entry, index) => entry with { Sequence = expectedVersion + index + 1 }));
            var nextState = PeerState.Fold(next);
            if (nextState.Room.RoomId != roomId) throw new ContractException(ErrorCode.InvalidInput);

            // A confirmed stop also emits Settled, with its original claim token. A failed C30 commit
            // leaves the existing claim visible and never publishes a candidate answer or its child.
            PeerEvent? settlement = null;
            long nextClaimVersion = claimVersion;
            for (int index = events.Length; index < next.Length; index++)
            {
                var entry = next[index];
                if (entry.Kind == PeerEventKind.Claimed) nextClaimVersion = entry.Sequence;
                if (entry.Kind == PeerEventKind.Settled)
                {
                    onSettlement?.Invoke(entry, nextState);
                    settlement = entry;
                }
            }

            events = next;
            state = nextState;
            claimVersion = nextClaimVersion;
            if (settlement != null) afterSettlement?.Invoke(settlement, nextState);
            return Task.FromResult(nextState.Version);
        }
    }
}
