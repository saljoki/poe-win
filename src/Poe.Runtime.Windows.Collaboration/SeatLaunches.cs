using System.Text.Json.Serialization;

namespace Poe.Runtime.Windows.Collaboration;

// The owner may release an account held by an Unknown turn once Poe itself has confirmed that the client is no longer running
// (#176, 1 January 2027). The confirmation is about processes that the launch path wrote into the seat's hold record: before the
// client could run, the seat worker, which alone holds the client's kill-on-close job, or for an attended seat the client itself;
// and while it runs, every process that Windows counts in that job. Each is kept as Windows' own process list showed it then, and
// has ended when that list no longer shows it. Every account may read that list, and a later process under the same number has
// another name. If it has the same one, the answer is no: what cannot be told apart stays held.

/// <summary>A process that a pending launch depends on, as the process list showed it when it was recorded. Before has the
/// programs that were there before the launch and name this number as the one that started them: an earlier holder of it did.</summary>
public sealed record SeatLaunchProcess(uint Pid, string Name,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] uint[]? Before = null);

// What a launch path tells the seat's hold record. Started: a process that the path has started itself, before that process can run a
// client. It throws unless the record has the process, and the caller then ends the launch instead. Joined: the processes of the
// client's job, each time there is a new one. A process that Windows no longer lists by then has ended.
internal sealed record SeatLaunchRecorder(Action<uint> Started, Action<IReadOnlyCollection<uint>> Joined);

// Tells joined about a job's processes as they appear, the client included. A look that fails, or that joined does not take, disturbs
// nothing: the next one has the same processes again.
internal sealed class SeatJobWatch(Func<IReadOnlyCollection<uint>> list, Action<IReadOnlyCollection<uint>>? joined)
{
    HashSet<uint> told = [];

    // left: processes that the job no longer lists although they have not ended.
    internal void Look(IReadOnlyCollection<uint>? left = null)
    {
        if (joined is null) return;
        try
        {
            uint[] now = [.. list().Union(left ?? [])];
            if (!told.IsSupersetOf(now)) joined(now);
            told = [.. now]; // A number that has left the job can come back as another process.
        }
        catch (Exception error) when (error is not OutOfMemoryException) { }
    }
}

internal static class SeatLaunches
{
    internal const int MaxProcesses = 128, MaxNameLength = 260;

    internal static bool Valid(SeatLaunchProcess? process) => process is { Pid: > 0, Name: { Length: > 0 and <= MaxNameLength } name } &&
        !name.Any(c => char.IsControl(c) || c is '\\' or '/') && process.Before is not { Length: 0 or > MaxProcesses };

    // What the list shows now for these numbers. A name that the record cannot hold is refused. earlier is the list from before the
    // client could run: what it does not show may be a child of the client, even if the job's list did not have it yet.
    internal static SeatLaunchProcess[] Observe(IReadOnlyList<SeatProcess> running, IReadOnlyCollection<uint> pids, IReadOnlyList<SeatProcess> earlier)
    {
        uint[]? Before(uint parent) => running.Where(p => p.ParentPid == parent && earlier.Contains(p)).Select(p => p.Pid).Take(MaxProcesses).ToArray() is { Length: > 0 } older ? older : null;
        SeatLaunchProcess[] seen = [.. running.Where(p => pids.Contains(p.Pid)).Select(p => new SeatLaunchProcess(p.Pid, p.Name, Before(p.Pid)))];
        return seen.All(Valid) ? seen : throw new InvalidDataException("A process of the launch has no usable name.");
    }

    internal static bool Shows(IReadOnlyList<SeatProcess> running, SeatLaunchProcess process) =>
        running.Any(p => p.Pid == process.Pid && string.Equals(p.Name, process.Name, StringComparison.OrdinalIgnoreCase));

    // True only if the list was read and shows none of them, and no child of one that has gone. Windows ends the client's whole job with
    // the worker that held it, but a process that a driver keeps from ending is still listed: under its own number if the record has it,
    // and under its parent's if it appeared too late for that. A program from before the launch is no child of it. This process is never one
    // of them either: it opened the record after they began.
    internal static bool Ended(ISeatProcessProbe probe, IReadOnlyCollection<SeatLaunchProcess> processes)
    {
        IReadOnlyList<SeatProcess> running;
        try { running = probe.List(); }
        catch (Exception error) when (error is not OutOfMemoryException) { return false; }
        return running.Count != 0 && !running.Any(p => p.Pid != Environment.ProcessId && processes.Any(q =>
            q.Pid == p.Pid && string.Equals(q.Name, p.Name, StringComparison.OrdinalIgnoreCase) ||
            q.Pid == p.ParentPid && q.Before?.Contains(p.Pid) != true && !running.Any(r => r.Pid == q.Pid)));
    }

    // No list outside Windows: nothing is confirmed there.
    internal static ISeatProcessProbe Probe => OperatingSystem.IsWindows() ? WindowsSeatProcessProbe.Names : Unlisted.Instance;

    sealed class Unlisted : ISeatProcessProbe
    {
        internal static readonly Unlisted Instance = new();
        public IReadOnlyList<SeatProcess> List() => throw new PlatformNotSupportedException();
    }
}
