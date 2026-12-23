using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Poe.Contracts;

namespace PoeWin;

// How both Rooms schedulers stop (Amendment 4, docs/specs/rooms-contract-v1-amendments.md, section 11).
internal abstract class RoomsPump(ILogger logger) : BackgroundService, IHostedLifecycleService
{
    protected ILogger Logger => logger;

    // One attempt to pause every room still Running. It throws if the store refused any part of it. Each attempt reads the
    // rooms again, so a pause that landed before an error is not repeated. The budget is what the host allows for its stop.
    protected abstract Task PauseRunningRoomsAsync(CancellationToken budget);

    // The host calls this before it stops any service. Dispatch ends and the turn in flight is cancelled now, not after
    // Kestrel's connections have closed. It runs on another thread, because a seat's cancellation callback can block.
    // StopAsync comes after the connections, so its pause also covers a Start they sent.
    public Task StoppingAsync(CancellationToken ct)
    {
        _ = Task.Run(() => base.StopAsync(ct), CancellationToken.None);
        return Task.CompletedTask;
    }

    public Task StartingAsync(CancellationToken ct) => Task.CompletedTask;
    public Task StartedAsync(CancellationToken ct) => Task.CompletedTask;
    public Task StoppedAsync(CancellationToken ct) => Task.CompletedTask;

    // Stop dispatching (a turn in flight settles as hostStopped), then pause every room still Running. Report the stop as
    // unsuccessful, by throwing, unless the scheduler finished and every pause is durable within the shutdown budget, which
    // is ct. Anything less is an unclean exit, and the host must say so.
    public override async Task StopAsync(CancellationToken ct)
    {
        bool paused = false;
        int reported = 0;
        void Report()
        {
            if (Interlocked.Exchange(ref reported, 1) != 0) return;
            logger.LogError(new EventId(5102, "RoomsHostStopUnclean"),
                "Rooms host stop was not clean: shutdown budget spent {Spent}, scheduler finished {Finished}, pauses written {Paused}. Treat it as an unclean exit.",
                ct.IsCancellationRequested, Finished, Volatile.Read(ref paused));
        }

        // A store call can block this thread past the deadline, so the deadline reports the failure itself.
        using (ct.Register(Report))
        {
            await base.StopAsync(ct);
            // No attempt starts after the deadline. One already in progress is left to end.
            for (int attempt = 1; !paused && !ct.IsCancellationRequested; attempt++)
            {
                try
                {
                    await PauseRunningRoomsAsync(ct);
                    Volatile.Write(ref paused, true);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    logger.LogWarning(new EventId(5103, "RoomsHostStopRetry"),
                        "Rooms host-stop pause could not be written ({Reason}, attempt {Attempt}).",
                        e is ContractException contract ? contract.Code.ToString() : e is IOException ? "IO" : "Unexpected", attempt);
                    try { await Task.Delay(TimeSpan.FromSeconds(1), ct); }
                    catch (OperationCanceledException) { }
                }
            }
        }
        // Read once the callback can no longer run. A pause that landed after the deadline does not make the stop clean, and
        // without the deadline the loop ends only when every pause is written.
        if (Finished && !ct.IsCancellationRequested) return;
        Report();
        throw new InvalidOperationException("The Rooms host stop was not clean.");
    }

    // base.StopAsync also returns when the budget runs out. A turn still settling then has no durable outcome yet; the
    // scheduler keeps running and settles it when the provider returns.
    bool Finished => ExecuteTask is null or { IsCompleted: true, IsFaulted: false };
}
