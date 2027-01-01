using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Poe.Rooms.BoundaryFixture;

// Throwaway measurement: what Windows reports about a job whose process a debugger keeps from finishing its end.
if (args is ["sleep"]) { Thread.Sleep(120_000); return 0; }
if (args is ["client"])
{
    Console.ReadLine(); // Until it is in the job.
    using var inner = Process.Start(new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, ArgumentList = { "sleep" } })!;
    Console.WriteLine(inner.Id);
    Thread.Sleep(120_000);
    return 0;
}
foreach (string mode in new[] { "plain", "stuck", "stuck-first" })
{
    Console.WriteLine($"=== {mode}");
    string scratch = Directory.CreateTempSubdirectory("poe-probe-").FullName;
    nint job = Native.CreateJobObjectW(0, 0);
    using var client = Process.Start(new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, WorkingDirectory = scratch, RedirectStandardInput = true, RedirectStandardOutput = true, ArgumentList = { "client" } })!;
    if (!Native.AssignProcessToJobObject(job, client.Handle)) throw new InvalidOperationException("assign " + Marshal.GetLastPInvokeError());
    client.StandardInput.WriteLine();
    int inner = int.Parse(client.StandardOutput.ReadLine()!);
    using var pinned = Native.OpenProcess(0x00101000, false, (uint)inner);
    Thread.Sleep(500);
    using var held = mode == "plain" ? null : await StuckProcess.HoldAsync(inner);
    var watch = Stopwatch.StartNew();
    bool deleted = false;
    void Report(string when)
    {
        var data = new byte[48];
        Native.QueryInformationJobObject(job, 1, data, data.Length, 0);
        uint total = BitConverter.ToUInt32(data, 36), active = BitConverter.ToUInt32(data, 40), terminated = BitConverter.ToUInt32(data, 44);
        var ids = new byte[8 + 64 * 8];
        bool listed = Native.QueryInformationJobObject(job, 3, ids, ids.Length, 0);
        var list = Enumerable.Range(0, BitConverter.ToInt32(ids, 4)).Select(i => (uint)BitConverter.ToUInt64(ids, 8 + i * 8)).ToArray();
        uint signalled = Native.WaitForSingleObject(pinned, 0);
        bool tool = Native.Listed((uint)inner), toolClient = Native.Listed((uint)client.Id);
        using var again = Native.OpenProcess(0x00101000, false, (uint)inner);
        int open = again.IsInvalid ? Marshal.GetLastPInvokeError() : 0;
        string exit = Native.GetExitCodeProcess(pinned, out uint code) ? code.ToString() : "?";
        string delete = "-";
        if (when != "before" && !deleted) try { Directory.Delete(scratch); deleted = true; delete = "deleted"; } catch (Exception e) { delete = $"0x{e.HResult:x8}"; }
        Console.WriteLine($"{when,-8} {watch.ElapsedMilliseconds,6} ms  total={total} active={active} terminated={terminated} ids=[{string.Join(' ', list)}]({listed}, assigned {BitConverter.ToInt32(ids, 0)})  inner {inner}: handle={(signalled == 0 ? "ended" : "not ended")} exit={exit} toolhelp={tool} open={open} stuck={held?.Stuck}  client {client.Id}: ended={client.HasExited} toolhelp={toolClient}  folder={delete}");
    }
    Report("before");
    if (mode == "stuck-first")
    {
        using var own = Process.GetProcessById(inner);
        Console.WriteLine("kill the inner process by itself"); Native.TerminateProcess(Native.OpenProcess(1, false, (uint)inner), 1);
        Thread.Sleep(200); Report("killed");
    }
    watch.Restart();
    Console.WriteLine("TerminateJobObject " + Native.TerminateJobObject(job, 1));
    foreach (int pause in new[] { 0, 5, 20, 50, 200, 1000, 3000 }) { Thread.Sleep(pause); Report("after"); }
    held?.Release();
    foreach (int pause in new[] { 0, 20, 200, 1000 }) { Thread.Sleep(pause); Report("released"); }
}
return 0;

static class Native
{
    [DllImport("kernel32", SetLastError = true)] internal static extern nint CreateJobObjectW(nint security, nint name);
    [DllImport("kernel32", SetLastError = true)] internal static extern bool AssignProcessToJobObject(nint job, nint process);
    [DllImport("kernel32", SetLastError = true)] internal static extern bool TerminateJobObject(nint job, uint code);
    [DllImport("kernel32", SetLastError = true)] internal static extern bool TerminateProcess(SafeProcessHandle process, uint code);
    [DllImport("kernel32", SetLastError = true)] internal static extern bool QueryInformationJobObject(nint job, int kind, byte[] data, int size, nint returned);
    [DllImport("kernel32", SetLastError = true)] internal static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32", SetLastError = true)] internal static extern uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);
    [DllImport("kernel32", SetLastError = true)] internal static extern bool GetExitCodeProcess(SafeProcessHandle process, out uint code);
    [DllImport("kernel32", SetLastError = true)] static extern nint CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)] static extern bool Process32FirstW(nint snapshot, ref Entry entry);
    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)] static extern bool Process32NextW(nint snapshot, ref Entry entry);
    [DllImport("kernel32")] static extern bool CloseHandle(nint handle);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct Entry { public uint Size, Usage, Pid; public nint Heap; public uint Module, Threads, Parent; public int Priority; public uint Flags; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Name; }
    internal static bool Listed(uint pid)
    {
        nint snapshot = CreateToolhelp32Snapshot(2, 0);
        try
        {
            var entry = new Entry { Size = (uint)Marshal.SizeOf<Entry>() };
            for (bool more = Process32FirstW(snapshot, ref entry); more; more = Process32NextW(snapshot, ref entry)) if (entry.Pid == pid) return true;
            return false;
        }
        finally { CloseHandle(snapshot); }
    }
}
