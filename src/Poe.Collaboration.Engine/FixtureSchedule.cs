using System.Collections.Immutable;
using Poe.Contracts;

namespace Poe.Collaboration.Engine;

public sealed partial class RoomService
{
    // Accessed under gate. Keep each task until its completion or error has an observer.
    private readonly Dictionary<Guid, Task> fixtureWork = [];
    private Guid lastFixtureRoom;

    /// <summary>Claim and dispatch available fixture turns. Returns the number dispatched by this poll.</summary>
    public async Task<int> StepFixtureBatchAsync(Caller caller, ImmutableArray<Guid> roomIds, CancellationToken cancellation)
    {
        Authorize(caller);
        if (!fixtureOnly) throw new ContractException(ErrorCode.Denied);
        if (roomIds.IsDefault || roomIds.Length > 8 || roomIds.Contains(Guid.Empty)
            || roomIds.Distinct().Count() != roomIds.Length)
            throw new ContractException(ErrorCode.InvalidInput);

        var observed = new List<Task>();
        int dispatched = 0;
        await gate.WaitAsync(cancellation);
        try
        {
            foreach (var (room, task) in fixtureWork.Where(entry => entry.Value.IsCompleted).ToArray())
            {
                fixtureWork.Remove(room);
                observed.Add(task);
            }

            // A paused room may leave the inventory after its completion commits but before the reply arrives.
            foreach (var receipt in pendingCompletions.Values.Where(p => !roomIds.Contains(p.RoomId)).ToArray())
            {
                try { await PersistCompletion(receipt); }
                catch (Exception ex) when (ex is IOException or ContractException) { observed.Add(Task.FromException(ex)); }
            }

            // Order relative to the last dispatch, including when that room has since left the inventory.
            var order = roomIds.OrderBy(id => id.CompareTo(lastFixtureRoom) <= 0).ThenBy(id => id).ToArray();
            foreach (var room in order)
            {
                if (fixtureWork.Count == maxConcurrentRooms) break;
                if (fixtureWork.ContainsKey(room)) continue;
                ActiveTurn? turn;
                try { turn = await Prepare(room, cancellation); }
                catch (Exception ex) when (ex is IOException or ContractException)
                {
                    observed.Add(Task.FromException(ex));
                    continue;
                }
                if (turn is null) continue;
                // Do not run provider code under gate, even for adapters that block before returning a Task.
                // Once a turn is claimed, cancellation must still run its normal durable settlement.
                fixtureWork.Add(room, Task.Run(() => RunClaimedTurnAsync(caller, turn, cancellation)));
                lastFixtureRoom = room;
                dispatched++;
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            observed.Add(Task.FromCanceled(cancellation));
        }
        finally { gate.Release(); }

        // A fault in one room is visible to the caller after independent rooms have had a chance to run.
        await Task.WhenAll(observed);
        return dispatched;
    }

    /// <summary>After stopping polling, await dispatched fixture turns before closing their store.</summary>
    public async Task DrainFixtureTurnsAsync(Caller caller, CancellationToken cancellation)
    {
        Authorize(caller);
        if (!fixtureOnly) throw new ContractException(ErrorCode.Denied);
        Task running;
        await gate.WaitAsync(cancellation);
        try { running = Task.WhenAll(fixtureWork.Values); }
        finally { gate.Release(); }
        await running.WaitAsync(cancellation);
    }
}
