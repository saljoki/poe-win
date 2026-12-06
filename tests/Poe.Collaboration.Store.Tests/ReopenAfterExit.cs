using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Poe.Collaboration.Store;
using Poe.Contracts;

// Test-only. On Windows the crash fixture's reopen can still meet a sharing violation on rooms.lock
// after the killed child has been reaped (#78). The store's own refusal is unchanged; only the test
// waits, bounded by elapsed time, and reports why each refused open failed.
internal static class ReopenAfterExit
{
    public sealed record Trace(int Attempts, TimeSpan Waited, string? FirstRefusal);

    public static SqliteRoomStore Open(string directory, TimeSpan budget, TimeProvider time, out Trace trace, Func<SqliteRoomStore>? open = null)
    {
        open ??= () => new SqliteRoomStore(directory);
        var started = time.GetTimestamp();
        string? first = null, last = null; int attempts = 0;
        while (true)
        {
            attempts++;
            try
            {
                var store = open();
                trace = new(attempts, time.GetElapsedTime(started), first);
                return store;
            }
            catch (ContractException e) when (e.Code == ErrorCode.Unavailable)
            {
                last = Describe(directory);
                first ??= last;
                var waited = time.GetElapsedTime(started);
                if (waited >= budget)
                    throw new Exception($"FAIL reopen after child exit still Unavailable after {waited.TotalMilliseconds:F0} ms and {attempts} attempts " +
                        $"(budget {budget.TotalMilliseconds:F0} ms); first refusal: {first}; last refusal: {last}", e);
            }
            Thread.Sleep(10);
        }
    }

    // The constructor maps the IOException to Unavailable without its cause. Probe the lease file the same way the
    // store opens it, and on Windows list the processes that the file system reports as holding it open.
    public static string Describe(string directory)
    {
        var path = Path.Combine(directory, "rooms.lock");
        string probe;
        try { using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) probe = "probe opened rooms.lock"; }
        catch (Exception e) { probe = $"probe {e.GetType().Name} 0x{e.HResult:X8}"; }
        return OperatingSystem.IsWindows() ? probe + "; holders " + Holders(path) : probe;
    }

    static string Holders(string path)
    {
        // FILE_READ_ATTRIBUTES alone takes no part in share-mode checks, so this cannot itself block the store.
        using var handle = CreateFileW(path, 0x80, 7, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (handle.IsInvalid) return "unknown (open " + new Win32Exception(Marshal.GetLastWin32Error()).NativeErrorCode + ")";
        var buffer = new byte[8 + 64 * IntPtr.Size];
        // FileProcessIdsUsingFileInformation = 47
        int status = NtQueryInformationFile(handle, out _, buffer, buffer.Length, 47);
        if (status != 0) return $"unknown (NTSTATUS 0x{status:X8})";
        int count = BitConverter.ToInt32(buffer, 0);
        var names = new List<string>();
        for (int i = 0; i < count && i < 64; i++)
        {
            long pid = IntPtr.Size == 8 ? BitConverter.ToInt64(buffer, 8 + i * 8) : BitConverter.ToInt32(buffer, 4 + i * 4);
            string name;
            try { using var p = System.Diagnostics.Process.GetProcessById((int)pid); name = p.ProcessName; } catch (Exception) { name = "?"; }
            names.Add($"{pid}:{name}{(pid == Environment.ProcessId ? "(self)" : "")}");
        }
        return names.Count == 0 ? "none" : string.Join(",", names);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct IoStatusBlock { public IntPtr Status; public IntPtr Information; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("ntdll.dll")]
    static extern int NtQueryInformationFile(SafeFileHandle handle, out IoStatusBlock status, byte[] buffer, int length, int informationClass);
}
