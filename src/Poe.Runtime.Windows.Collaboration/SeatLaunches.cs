namespace Poe.Runtime.Windows.Collaboration;

// The owner may release an account held by an Unknown turn once Poe itself has confirmed that the client is no longer running
// (#176, 1 January 2027). The confirmation is about processes that the launch path wrote into the seat's hold record before the
// client could run: the seat worker, which alone holds the client's kill-on-close job, or for an attended seat the client itself.
// Each is kept as Windows' own process list showed it when it was started, and has ended when that list no longer shows it.
// Every account may read that list, and a later process under the same number has another name. If it has the same one, the
// answer is no: what cannot be told apart stays held.

/// <summary>A process that a pending launch depends on, as the process list showed it when it was recorded.</summary>
public sealed record SeatLaunchProcess(uint Pid, string Name);

internal static class SeatLaunches
{
    internal const int MaxProcesses = 128, MaxNameLength = 260;

    internal static bool Valid(SeatLaunchProcess? process) => process is { Pid: > 0, Name: { Length: > 0 and <= MaxNameLength } name } &&
        !name.Any(c => char.IsControl(c) || c is '\\' or '/');

    // What the list shows now for a process that was just started. A process it does not show could never be confirmed as ended.
    internal static SeatLaunchProcess Observe(ISeatProcessProbe probe, uint pid)
    {
        var seen = probe.List().FirstOrDefault(p => p.Pid == pid) ?? throw new InvalidDataException("A started process is not in the process list.");
        var process = new SeatLaunchProcess(pid, seen.Name);
        return Valid(process) ? process : throw new InvalidDataException("A started process has no usable name.");
    }

    // True only if the list was read and shows none of them, and no child of one that has gone. Windows ends the client with the
    // worker that held its job, but a process that a driver keeps from ending is still listed, under that worker's number. This
    // process is never one of them: it opened the record after they began.
    internal static bool Ended(ISeatProcessProbe probe, IReadOnlyCollection<SeatLaunchProcess> processes)
    {
        IReadOnlyList<SeatProcess> running;
        try { running = probe.List(); }
        catch (Exception error) when (error is not OutOfMemoryException) { return false; }
        return running.Count != 0 && !running.Any(p => p.Pid != Environment.ProcessId && processes.Any(q =>
            q.Pid == p.Pid && string.Equals(q.Name, p.Name, StringComparison.OrdinalIgnoreCase) ||
            q.Pid == p.ParentPid && !running.Any(r => r.Pid == q.Pid)));
    }

    // No list outside Windows: nothing is confirmed there.
    internal static ISeatProcessProbe Probe => OperatingSystem.IsWindows() ? WindowsSeatProcessProbe.Names : Unlisted.Instance;

    sealed class Unlisted : ISeatProcessProbe
    {
        internal static readonly Unlisted Instance = new();
        public IReadOnlyList<SeatProcess> List() => throw new PlatformNotSupportedException();
    }
}
