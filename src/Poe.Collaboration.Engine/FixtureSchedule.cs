using System.Collections.Immutable;
using Poe.Contracts;

namespace Poe.Collaboration.Engine;

public sealed partial class RoomService
{
    private readonly SemaphoreSlim fixtureRound = new(1, 1);
    private Guid lastFixtureRoom;

    /// <summary>Run one bounded round over this fixture host's current admitted room inventory.</summary>
    public async Task<int> StepFixtureBatchAsync(Caller caller, ImmutableArray<Guid> roomIds, CancellationToken cancellation)
    {
        Authorize(caller);
        if (!fixtureOnly) throw new ContractException(ErrorCode.Denied);
        if (roomIds.IsDefault || roomIds.Length > 8 || roomIds.Contains(Guid.Empty)
            || roomIds.Distinct().Count() != roomIds.Length)
            throw new ContractException(ErrorCode.InvalidInput);
        if (!await fixtureRound.WaitAsync(0, cancellation)) throw new ContractException(ErrorCode.HostBusy);
        try
        {
            // Continue after the previous batch's last ID even if that room left the inventory.
            var batch = roomIds.OrderBy(id => id.CompareTo(lastFixtureRoom) <= 0).ThenBy(id => id)
                .Take(maxConcurrentRooms).ToArray();
            if (batch.Length != 0) lastFixtureRoom = batch[^1];
            var receipts = RetryOmittedFixtureReceipts(roomIds, cancellation);
            var work = Task.WhenAll(batch.Select(id => StepAsync(caller, id, cancellation)));
            await Task.WhenAll(receipts, work);
            return (await work).Count(didWork => didWork);
        }
        finally { fixtureRound.Release(); }
    }

    private async Task RetryOmittedFixtureReceipts(ImmutableArray<Guid> inventory, CancellationToken cancellation)
    {
        // A paused room can leave SQLite's inventory after a committed completion whose reply was lost.
        // Only replay our original receipt for such a room. Never initiate another turn for it here.
        await gate.WaitAsync(cancellation);
        try
        {
            foreach (var receipt in pendingCompletions.Values.Where(p => !inventory.Contains(p.RoomId)).ToArray())
                await PersistCompletion(receipt);
        }
        finally { gate.Release(); }
    }
}
