using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Poe.Rooms.BoundaryFixture;

// A process that Windows cannot finish ending, as when a driver does not let go of it. Here a debugger does not: Windows completes the end
// of a debugged process only once its debugger has continued the last event (Microsoft Learn, "Debugging Events", EXIT_PROCESS_DEBUG_EVENT).
// Until then the process is ended, still counted in its job and still listed. Release lets it go.
[SupportedOSPlatform("windows")]
internal sealed class StuckProcess : IDisposable
{
    const uint CreateProcess = 3, ExitProcess = 5, LoadDll = 6, Continue = 0x00010002, NotHandled = 0x80010001, Exception = 1, Breakpoint = 0x80000003;
    const int EventBytes = 176, Union = 16; // DEBUG_EVENT on 64-bit Windows: code, process, thread, padding, then the event's own data.
    [DllImport("kernel32", SetLastError = true)] static extern bool DebugActiveProcess(uint pid);
    [DllImport("kernel32", SetLastError = true)] static extern bool DebugSetProcessKillOnExit(bool kill);
    [DllImport("kernel32", SetLastError = true)] static extern bool WaitForDebugEvent(byte[] data, uint milliseconds);
    [DllImport("kernel32", SetLastError = true)] static extern bool ContinueDebugEvent(uint pid, uint thread, uint status);
    [DllImport("kernel32", SetLastError = true)] static extern bool CloseHandle(nint handle);

    readonly TaskCompletionSource attached = new(TaskCreationOptions.RunContinuationsAsynchronously), ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly ManualResetEventSlim release = new();
    readonly Thread debugger;

    StuckProcess(uint pid)
    {
        debugger = new Thread(() => Debug(pid)) { IsBackground = true, Name = "drill debugger" };
        debugger.Start();
    }

    // Returns once the process runs on under the debugger.
    internal static async Task<StuckProcess> HoldAsync(int pid)
    {
        // Needed for a process of another account. It stays on: .NET itself switches it on once a process is looked at, and the drills rely on that.
        System.Diagnostics.Process.EnterDebugMode();
        var held = new StuckProcess((uint)pid);
        try { await held.attached.Task.WaitAsync(TimeSpan.FromSeconds(30)); return held; }
        catch { held.Dispose(); throw; }
    }

    // Whether the process has been ended and is now kept.
    internal bool Stuck => ended.Task.IsCompletedSuccessfully && !release.IsSet;

    // One thread attaches, waits and continues: Windows accepts no other.
    void Debug(uint pid)
    {
        try
        {
            if (!DebugActiveProcess(pid)) throw new Win32Exception(Marshal.GetLastPInvokeError(), "attach to the drill's process");
            DebugSetProcessKillOnExit(false);
            var data = new byte[EventBytes];
            while (true)
            {
                if (!WaitForDebugEvent(data, uint.MaxValue)) throw new Win32Exception(Marshal.GetLastPInvokeError(), "wait for the drill's process");
                uint code = BitConverter.ToUInt32(data, 0), status = Continue;
                if (code is CreateProcess or LoadDll && (nint)BitConverter.ToInt64(data, Union) is var file && file != 0) CloseHandle(file);
                if (code == Exception)
                {
                    // Windows has the process run into one breakpoint when the attachment is complete.
                    if (BitConverter.ToUInt32(data, Union) == Breakpoint) attached.TrySetResult();
                    else status = NotHandled;
                }
                if (code == ExitProcess) { attached.TrySetResult(); ended.TrySetResult(); release.Wait(); }
                if (!ContinueDebugEvent(BitConverter.ToUInt32(data, 4), BitConverter.ToUInt32(data, 8), status))
                    throw new Win32Exception(Marshal.GetLastPInvokeError(), "continue the drill's process");
                if (code == ExitProcess) return;
            }
        }
        catch (Exception e) { attached.TrySetException(e); ended.TrySetException(e); }
    }

    internal void Release() => release.Set();

    public void Dispose()
    {
        Release();
        debugger.Join(TimeSpan.FromSeconds(10));
    }
}
