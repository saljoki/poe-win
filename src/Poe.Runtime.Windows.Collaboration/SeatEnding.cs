using System.ComponentModel;
using Poe.Contracts;

namespace Poe.Runtime.Windows.Collaboration;

// The step that left a turn's cleanup unproven and its Win32 code, for a drill's own log. A fixed name and never a path. Nothing sends it on.
internal sealed record SeatCleanup(string Step, int Code)
{
    internal static SeatCleanup Of(Exception e) => e is Win32Exception refused ? new(refused.Message, refused.NativeErrorCode) : new(e.GetType().Name, 0);
}

// A client's job as Windows shows it. A refusal is a Win32Exception that names the step.
internal interface ISeatJobTree
{
    void Seal(); // It takes no further process.
    IReadOnlyCollection<uint> Processes(); // Those that run or are ending. None at all once it has been terminated.
    ISeatJobProcess? Open(uint pid); // Null if the number is no longer that of a process in the job.
    void Terminate();
    uint Active();
}

// Ended: Windows has finished ending the process. Until it is disposed of, no other process gets its number.
internal interface ISeatJobProcess : IDisposable { bool Ended { get; } }

// How a seat's job ends, on any platform: SeatJob supplies the process and its job. Replacement is for Claude, Codex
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

    internal static readonly TimeSpan TreeGrace = TimeSpan.FromSeconds(5);
    static readonly TimeSpan TreePoll = TimeSpan.FromMilliseconds(25);

    // Ends a job and says whether every process in it is proven to have ended. Once a job has been terminated Windows counts and lists none
    // of its processes any more, however long it still takes to end them (Windows Server 2025, #176). So each one is opened first, while the
    // job takes no new one, and its own end is waited for. A step that Windows refuses leaves the end unproven, and the job is terminated all
    // the same. watch then has the last word: what is left is on record.
    internal static async Task<bool> StopTreeAsync(ISeatJobTree job, SeatJobWatch? watch, Action<SeatCleanup>? unproven, TimeProvider? clock = null)
    {
        clock ??= TimeProvider.System;
        var left = new Dictionary<uint, ISeatJobProcess?>(); // Null for one that could not be opened.
        SeatCleanup? missed = null;
        bool Done(Action step)
        {
            try { step(); return true; }
            catch (Win32Exception e) { missed ??= SeatCleanup.Of(e); return false; }
        }
        try
        {
            Done(job.Seal);
            Done(() => { foreach (uint pid in job.Processes()) left[pid] = null; });
            foreach (uint pid in left.Keys.ToArray())
                Done(() => { if (job.Open(pid) is { } process) left[pid] = process; else left.Remove(pid); });
            uint active = 0;
            bool stopping = Done(job.Terminate);
            long since = clock.GetTimestamp();
            while (stopping && Done(() => active = job.Active()))
            {
                foreach (var (pid, process) in left.ToArray())
                    if (process is { Ended: true }) { process.Dispose(); left.Remove(pid); }
                if (active == 0 && left.Values.All(p => p is null)) break;
                if (clock.GetElapsedTime(since) >= TreeGrace) { missed ??= new("wait for the job's last process", 0); break; }
                await Task.Delay(TreePoll, clock);
            }
            if (missed is null) return true;
            watch?.Look(left.Keys);
            unproven?.Invoke(missed);
            return false;
        }
        finally { foreach (var process in left.Values) process?.Dispose(); }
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
