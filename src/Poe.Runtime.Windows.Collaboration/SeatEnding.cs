using Poe.Contracts;

namespace Poe.Runtime.Windows.Collaboration;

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

    // What the turn ends as in place of the job's own ending, or null when that ending stands. An unproven cleanup outranks everything.
    // said is what the client's output amounts to, if it could be read. A usage limit in it counts however the client ended, also when
    // the turn was stopped before it exited or it never read its whole prompt. A stop then replaces any ending except those that
    // whoever admitted the launch has to see.
    internal static TurnResult? Replacement(bool clean, bool stopped, TurnResult? ending, TurnResult? said) =>
        !clean ? WindowsTurnLauncher.Stop(TurnStatus.Unknown, "runtime.cleanup_unverified") :
        said is { Status: TurnStatus.UsageLimited } ? said :
        stopped && !(ending is { Status: var status } && WindowsTurnLauncher.Kept(status)) ? WindowsTurnLauncher.Stop(TurnStatus.Cancelled, "runtime.cancelled") : null;
}
