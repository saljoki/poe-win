using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Poe.Contracts;

namespace PoeWin;

// How both Rooms schedulers stop (Amendment 4, docs/specs/rooms-contract-v1-amendments.md, section 11).
internal abstract class RoomsPump(ILogger logger) : BackgroundService, IHostedLifecycleService
{
    protected ILogger Logger => logger;

    // Write what the store has refused of a finished turn so far: its outcome, whatever its room's state, and its pause.
    protected abstract Task SettlePendingAsync(CancellationToken ct);

    // One attempt to write those outcomes and then pause every room still Running. It throws unless all of it is durable.
    // Each attempt reads the rooms again, so a write that landed before an error is not repeated. The budget is what the
    // host allows for its stop.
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

    // Whether StopAsync has been called. The .NET host does not call it if the stop came before it resolved its services.
    internal bool StopRan { get; private set; }

    // Stop dispatching (a turn in flight settles as hostStopped), then pause every room still Running. Report the stop as
    // unsuccessful, by throwing, unless the scheduler finished and every pause is durable within the shutdown budget, which
    // is ct. Anything less is an unclean exit, and the host must say so.
    public override async Task StopAsync(CancellationToken ct)
    {
        StopRan = true;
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
            Volatile.Write(ref paused, await WriteAsync(PauseRunningRoomsAsync, ct));
        }
        // Read once the callback can no longer run. A pause that landed after the deadline does not make the stop clean.
        if (Finished && paused && !ct.IsCancellationRequested) return;
        Report();
        throw new InvalidOperationException("The Rooms host stop was not clean.");
    }

    // For the host, after a failed stop and before it closes the store. A turn still settling ends first. Then what the store
    // refused of it is written. Returns false if it is still refused when ct ends the wait.
    internal async Task<bool> FinishSettlingAsync(CancellationToken ct)
    {
        try { if (ExecuteTask is { } settling) await Task.WhenAny(settling).WaitAsync(ct); }
        catch (OperationCanceledException) { return false; }
        return await WriteAsync(SettlePendingAsync, ct);
    }

    // Repeats a write until the store takes it, the limit passes or the refusal is final. No attempt starts after the
    // limit. One already in progress is left to end.
    async Task<bool> WriteAsync(Func<CancellationToken, Task> write, CancellationToken limit)
    {
        for (int attempt = 1; !limit.IsCancellationRequested; attempt++)
        {
            try
            {
                await write(limit);
                return true;
            }
            catch (OperationCanceledException) when (limit.IsCancellationRequested) { }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                logger.LogWarning(new EventId(5103, "RoomsHostStopRetry"),
                    "Rooms host stop could not write to the store ({Reason}, attempt {Attempt}).",
                    e is ContractException contract ? contract.Code.ToString() : e is IOException ? "IO" : "Unexpected", attempt);
                if (Final(e)) return false;
                try { await Task.Delay(TimeSpan.FromSeconds(1), limit); }
                catch (OperationCanceledException) { }
            }
        }
        return false;
    }

    // The contract refuses this every time. A busy store, or a room that moved on, can answer differently at the next attempt.
    protected static bool Final(Exception e) => e is ContractException { Code: not (ErrorCode.Unavailable or ErrorCode.StaleVersion) };

    // base.StopAsync also returns when the budget runs out. A turn still settling then has no durable outcome yet; the
    // scheduler keeps running and settles it when the provider returns.
    bool Finished => ExecuteTask is null or { IsCompleted: true, IsFaulted: false };
}
