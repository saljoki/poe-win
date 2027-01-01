using System.ComponentModel;

namespace Poe.Runtime.Windows.Collaboration;

// A client's job as Windows shows it. A refusal is a Win32Exception that names the step.
internal interface ISeatJob
{
    IReadOnlyCollection<uint> Processes();
    ISeatJobProcess? Open(uint pid); // Null if the number is no longer that of a process in the job.
    uint Active();
    void Terminate(); // The whole job. It counts and lists none of its processes any more, although they may still be ending.
}

// Until it is disposed of, no other process gets its number. Ended: Windows has finished ending it.
internal interface ISeatJobProcess : IDisposable
{
    bool Ended { get; }
    void Terminate();
}

// The processes of a client's job, from the first look during the turn to the proof that all of them have ended. Each is opened as soon as a
// look finds it, because a job can forget a process before it has ended: when the job is terminated, and perhaps when a client ends one through a job
// of its own (#176). joined is told about them each time there is a new one.
internal sealed class SeatJobWatch(ISeatJob job, Action<IReadOnlyCollection<uint>>? joined) : IDisposable
{
    internal static readonly TimeSpan Grace = TimeSpan.FromSeconds(5);
    static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(25);
    readonly Dictionary<uint, ISeatJobProcess?> left = []; // Those that have not ended. Null for one that could not be opened.
    HashSet<uint> told = [];

    // A look during the turn disturbs nothing. What fails is tried again with the next one.
    internal void Look()
    {
        Take(null);
        Tell();
    }

    // Ends every process of the job and says whether that is proven. Each is ended and waited for through its own handle, which is the
    // documented way to be sure (TerminateProcess). Only when all have ended, and so nobody is left to start another, does a list and then a
    // count of 0 settle it. Without the proof the job is terminated as a whole, and joined is told what is left.
    internal async Task<bool> StopAsync(Action<SeatCleanup>? unproven, TimeProvider? clock = null)
    {
        clock ??= TimeProvider.System;
        SeatCleanup? missed = null;
        void Refused(Win32Exception e) => missed ??= SeatCleanup.Of(e);
        long since = clock.GetTimestamp();
        while (true)
        {
            Take(Refused);
            try { if (missed is null && left.Count == 0 && job.Active() == 0) return true; }
            catch (Win32Exception e) { Refused(e); }
            if (missed is not null) break;
            if (clock.GetElapsedTime(since) >= Grace) { missed = new("wait for the job's last process", 0); break; }
            foreach (var process in left.Values) process!.Terminate();
            await Task.Delay(Poll, clock);
        }
        try { job.Terminate(); } catch (Win32Exception e) { Refused(e); }
        Tell(); // Before the turn has its result.
        unproven?.Invoke(missed);
        return false;
    }

    // Forgets what has ended, and only then lists the job: whatever those processes started is in that list.
    void Take(Action<Win32Exception>? refused)
    {
        foreach (var (pid, process) in left.ToArray())
            if (process is { Ended: true }) { process.Dispose(); left.Remove(pid); }
        try { foreach (uint pid in job.Processes()) left.TryAdd(pid, null); }
        catch (Win32Exception e) { refused?.Invoke(e); }
        foreach (uint pid in left.Where(p => p.Value is null).Select(p => p.Key).ToArray())
            try { if (job.Open(pid) is { } process) left[pid] = process; else left.Remove(pid); }
            catch (Win32Exception e) { refused?.Invoke(e); }
    }

    void Tell()
    {
        if (joined is null) return;
        uint[] now = [.. left.Keys];
        try
        {
            if (!told.IsSupersetOf(now)) joined(now);
            told = [.. now]; // A number that has gone can come back as another process.
        }
        catch (Exception e) when (e is not OutOfMemoryException) { }
    }

    public void Dispose() { foreach (var process in left.Values) process?.Dispose(); }
}
