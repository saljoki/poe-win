using Microsoft.Extensions.Logging;
using Poe.Collaboration.Engine.Peer;
using Poe.Contracts;

namespace PoeWin;

internal sealed class AlphaRoomsPump(AlphaRooms host, Caller owner, ILogger<AlphaRoomsPump> logger) : RoomsPump(logger)
{
    public override async Task StartAsync(CancellationToken ct)
    {
        await host.Rooms.RecoverAsync(ct);
        await base.StartAsync(ct);
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        int failures = 0;
        while (!ct.IsCancellationRequested)
        {
            TimeSpan delay = TimeSpan.FromMilliseconds(200);
            try
            {
                var rooms = await host.Rooms.ListAsync(owner, ct);
                foreach (var room in rooms)
                {
                    if (room.State.State == PeerRoomState.Running || room.State.OpenClaim.HasValue)
                    {
                        while (await host.Rooms.StepAsync(owner, room.Room.RoomId, ct))
                            ct.ThrowIfCancellationRequested();
                    }
                    else if (room.State.State is PeerRoomState.Cancelled or PeerRoomState.Completed)
                        host.ForgetAdmission(room.Room.RoomId);
                }
                failures = 0;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                failures = Math.Min(failures + 1, 5);
                delay = TimeSpan.FromSeconds(1 << (failures - 1));
                Logger.LogWarning("Alpha Rooms scheduler pass failed ({Reason}). Retrying in {DelaySeconds}s.",
                    error is ContractException contract ? contract.Code.ToString() : "Unexpected", delay.TotalSeconds);
            }
            await Task.Delay(delay, ct);
        }
    }

    protected override Task SettlePendingAsync(CancellationToken ct) => host.SettlePendingAsync(ct);

    // This writes a refused outcome too. One transaction then pauses or completes the only room that can be active, so the
    // budget's token cannot tear it: a late write is rolled back, and the next start makes up for it. The token also bounds
    // the wait for an operator command that holds the service. A claim without an outcome is a final refusal, left to
    // startup recovery.
    protected override Task PauseRunningRoomsAsync(CancellationToken budget) => host.PauseForHostStopAsync(budget);
}
