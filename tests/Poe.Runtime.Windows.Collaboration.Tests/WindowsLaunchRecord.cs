using System.Diagnostics;
using System.Runtime.Versioning;
using Poe.Providers;
using Poe.Runtime.Windows.Collaboration;

namespace Poe.Rooms.BoundaryFixture;

// #176: a seat's hold record around one launch on a real Windows machine, and the production process list. Open gives the instance
// that begins and records the launch. Every question opens the record anew, as the host does that comes after it.
[SupportedOSPlatform("windows")]
internal sealed class WindowsLaunchRecord : IDisposable
{
    readonly SeatHoldKey key;
    internal string Folder { get; } = Path.Combine(Path.GetTempPath(), "poe-launch-record-" + Guid.NewGuid().ToString("N"));

    internal WindowsLaunchRecord(NativeSeatProvider provider, string sid)
    {
        key = SeatHoldKey.Create(provider, sid);
        Directory.CreateDirectory(Folder);
        SeatUsageHoldFile.Initialize(Folder, key);
    }

    internal static void Begin(SeatUsageHoldFile hold)
    {
        if (hold.TryBegin(Guid.NewGuid(), Guid.NewGuid()) != SeatUsageAdmission.Admitted) throw new InvalidDataException("The drill's launch was not admitted");
    }

    internal SeatUsageHoldFile Open() => SeatUsageHoldFile.Open(Folder, key);
    internal SeatLaunchProcess[]? Processes => SeatLaunchChecks.Recorded(Folder, key);
    internal bool Names(uint pid, string image) => Processes?.Any(p => p.Pid == pid && p.Name.Equals(image, StringComparison.OrdinalIgnoreCase)) == true;

    // The record follows the job by a moment. False if it does not name them all within the bound.
    internal async Task<bool> NamesAsync(string image, params int[] pids)
    {
        for (var watch = Stopwatch.StartNew(); ;)
        {
            try { if (pids.All(pid => Names((uint)pid, image))) return true; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // It is being written.
            if (watch.Elapsed >= TimeSpan.FromSeconds(10)) return false;
            await Task.Delay(50);
        }
    }

    HashSet<Guid> Pending => [.. Open().Read().Pending.Select(p => p.Launch)];

    // Whether a host that opened now would take the pending launch as ended.
    internal bool Ended => Open().LaunchesEnded(Pending, SeatLaunches.Probe);

    // That host ends the launch as soon as it may. False if there was none, or if it may not within the bound.
    internal async Task<bool> EndAsync(TimeSpan bound)
    {
        var earlier = Pending;
        var watch = Stopwatch.StartNew();
        if (earlier.Count == 0) return false;
        while (!Open().EndLaunches(earlier, SeatLaunches.Probe))
        {
            if (watch.Elapsed >= bound) return false;
            await Task.Delay(100);
        }
        return Pending.Count == 0 && Processes is null;
    }

    // Nobody is left to remove the folder of a turn whose host or worker was ended. A process that has just ended can hold it a moment longer.
    internal static async Task RemoveAsync(Action remove)
    {
        for (var watch = Stopwatch.StartNew(); ;)
        {
            try { remove(); return; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && watch.Elapsed < TimeSpan.FromSeconds(10)) { }
            await Task.Delay(100);
        }
    }

    public void Dispose() => Directory.Delete(Folder, true);
}
