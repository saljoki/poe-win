using System.ComponentModel;
using Poe.Contracts;

namespace Poe.Runtime.Windows.Collaboration;

// The step that left a turn's cleanup unproven and its Win32 code, for a drill's own log. A fixed name and never a path. Nothing sends it on.
internal sealed record SeatCleanup(string Step, int Code)
{
    internal static SeatCleanup Of(Exception e) => e is Win32Exception refused ? new(refused.Message, refused.NativeErrorCode) : new(e.GetType().Name, 0);
}

// How a seat's job ends, on any platform: SeatJob supplies the process and the proof that its tree is gone. Replacement is for Claude, Codex
// and attended seats. A Grok or Antigravity conversation decides its own ending.
internal static class SeatEnding
{
    static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(30);

    // The code of a client that exits by itself, or null when the turn was stopped first. exited looks at the process once and
    // returns null while it runs. A stop is followed by one more look, so that what a client said before it exited is still read.
    internal static async Task<int?> ExitAsync(Func<int?> exited, CancellationToken cancel)
    {
        while (true)
        {
            bool stopped = cancel.IsCancellationRequested;
            if (exited() is { } code) return code;
            if (stopped) return null;
            await Task.Delay(Poll, cancel).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    // Looks on once the client has exited, until ending: what it left behind can still start others, and each look opens them (SeatJobWatch).
    internal static async Task LookOnAsync(Task<int?> exit, Func<int?> exited, CancellationToken ending)
    {
        await exit;
        while (!ending.IsCancellationRequested)
        {
            _ = exited();
            await Task.Delay(Poll, ending).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    // How long the turn's folder may stay in use after its process tree has ended. Grok's stop takes up to six seconds, and both together
    // stay within the broker's ten (SeatBroker.StopVerification).
    internal static readonly TimeSpan ReleaseGrace = TimeSpan.FromSeconds(2);
    const int SharingViolation = 32;

    // Runs remove until nothing else holds the folder any more, for at most ReleaseGrace. A process that has ended can hold its current
    // directory a moment longer, and a scanner a new file. Both let go by themselves. Every attempt starts afresh, with all its checks, and any
    // other failure ends it at once.
    internal static async Task RemoveAsync(Action remove, TimeProvider? clock = null)
    {
        clock ??= TimeProvider.System;
        long since = clock.GetTimestamp();
        while (true)
        {
            try { remove(); return; }
            catch (Win32Exception e) when (e.NativeErrorCode == SharingViolation && clock.GetElapsedTime(since) < ReleaseGrace) { }
            await Task.Delay(Poll, clock);
        }
    }

    // What the turn ends as in place of the job's own ending, or null when that ending stands. An unproven cleanup outranks everything.
    // said is what the client's output amounts to, if it could be read. A usage limit in it counts however the client ended, also when
    // the turn was stopped before it exited or it never read its whole prompt. A stop then replaces any ending except those that
    // whoever admitted the launch has to see.
    internal static TurnResult? Replacement(bool clean, bool stopped, TurnResult? ending, TurnResult? said) =>
        !clean ? WindowsTurnLauncher.Stop(TurnStatus.Unknown, "runtime.cleanup_unverified") :
        said is { Status: TurnStatus.UsageLimited } ? said :
        stopped && !(ending is { Status: var status } && WindowsTurnLauncher.Kept(status)) ? WindowsTurnLauncher.Stop(TurnStatus.Cancelled, "runtime.cancelled") : null;
}
