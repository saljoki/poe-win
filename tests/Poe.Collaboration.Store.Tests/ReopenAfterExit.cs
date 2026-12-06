using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Data.Sqlite;
using Microsoft.Win32.SafeHandles;
using Poe.Collaboration.Store;
using Poe.Contracts;

// Test-only. On Windows a killed child can be reported as exited while the file system still records its open
// handles to rooms.lock and the SQLite files, so an immediate reopen meets a sharing violation (#78). The store's own
// refusal is unchanged; only the post-exit reopen waits, bounded by elapsed time, and reports why each attempt failed.
internal static class ReopenAfterExit
{
    // Attempts counts store constructions plus pre-wait refusals. LastOpen is how long the final successful store
    // construction took: a synchronous SQLite open is not interruptible, so it is reported apart from the retry cutoff.
    public sealed record Trace(int Attempts, TimeSpan Waited, TimeSpan LastOpen, string? FirstRefusal);

    // Seams for deterministic tests. The crash tests use Real: the real store constructor, a real exclusive open and a
    // real sleep. Tests substitute these to script refusals and drive a controlled TimeProvider.
    public sealed record Seams(Func<string, SqliteRoomStore> OpenStore, Action<string> ProbeExclusive, Action<TimeSpan> Pause);
    public static readonly Seams Real = new(directory => new SqliteRoomStore(directory), path => { using (Exclusive(path)) { } }, Thread.Sleep);
    public static readonly TimeSpan Backoff = TimeSpan.FromMilliseconds(10);

    // Nothing else in the test holds these when the reopen starts, so an exclusive open succeeds only once every
    // handle the dead child had on them has been closed.
    static readonly string[] SqliteFiles = ["rooms.sqlite", "rooms.sqlite-wal", "rooms.sqlite-shm", "rooms.sqlite-journal"];

    public static SqliteRoomStore Open(string directory, TimeSpan budget, TimeProvider time, out Trace trace, Action? refused = null, Seams? seams = null)
    {
        seams ??= Real;
        var started = time.GetTimestamp();
        string? first = null; int attempts = 0;
        while (true)
        {
            attempts++;
            Exception? refusal = null; string? why = null;
            foreach (var name in SqliteFiles)
            {
                var path = Path.Combine(directory, name);
                try { seams.ProbeExclusive(path); }
                catch (FileNotFoundException) { }
                catch (IOException e) { refusal = e; why = $"pre-wait {name} held: {Describe(path, e)}"; break; }
                // Windows reports a file with a pending delete as access denied rather than a sharing violation.
                catch (UnauthorizedAccessException e) { refusal = e; why = $"pre-wait {name} denied: {Describe(path, e)}"; break; }
            }
            if (refusal == null)
            {
                var opening = time.GetTimestamp();
                SqliteRoomStore? store = null;
                try { store = seams.OpenStore(directory); }
                catch (ContractException e) when (e.Code == ErrorCode.Unavailable) { refusal = e; why = StoreRefusal(directory, e); }
                // The dead child's shared-memory mapping can outlive its file handles, so SQLite may still report a disk
                // I/O error (10) while Initialize starts its transaction. Retried under the same budget; a persistent
                // error still surfaces as FAIL with this exception inside. Any other error propagates unchanged.
                catch (SqliteException e) when (e.SqliteErrorCode == 10) { refusal = e; why = StoreRefusal(directory, e); }
                if (store != null)
                {
                    var open = time.GetElapsedTime(opening); var total = time.GetElapsedTime(started);
                    // A success that lands after the deadline is not accepted: release it and fail.
                    if (total > budget)
                    {
                        store.Dispose();
                        throw new Exception($"FAIL reopen after child exit succeeded late at {total.TotalMilliseconds:F0} ms " +
                            $"(budget {budget.TotalMilliseconds:F0} ms; that store open took {open.TotalMilliseconds:F0} ms) after {attempts} attempts; first refusal: {first ?? "none"}");
                    }
                    trace = new(attempts, total, open, first);
                    return store;
                }
            }
            first ??= why;
            refused?.Invoke();
            // The deadline is checked before pausing and again before the next attempt starts, so no attempt begins
            // after the cutoff.
            Expired(budget, time, started, attempts, first, why, refusal!);
            seams.Pause(Backoff);
            Expired(budget, time, started, attempts, first, why, refusal!);
        }
    }

    static void Expired(TimeSpan budget, TimeProvider time, long started, int attempts, string? first, string? last, Exception refusal)
    {
        var waited = time.GetElapsedTime(started);
        if (waited >= budget)
            throw new Exception($"FAIL reopen after child exit still refused after {waited.TotalMilliseconds:F0} ms and {attempts} attempts " +
                $"(budget {budget.TotalMilliseconds:F0} ms); first refusal: {first}; last refusal: {last}", refusal);
    }

    // The store maps its lease IOException and SQLite busy/locked to the same Unavailable, so the store's own error and an
    // independent probe of rooms.lock are reported side by side rather than one standing in for the other.
    static string StoreRefusal(string directory, Exception e) =>
        $"store refused: {StoreError(e)}; independent rooms.lock probe: {Describe(Path.Combine(directory, "rooms.lock"))}";

    static string StoreError(Exception e) => e switch
    {
        ContractException c => $"ContractException {c.Code}",
        SqliteException q => $"SqliteException error {q.SqliteErrorCode} extended {q.SqliteExtendedErrorCode}",
        _ => e.GetType().Name,
    };

    static FileStream Exclusive(string path) => new(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

    // Probe the file the way the store opens its lease (or report the probe error already seen), and on Windows list the
    // processes that the file system still reports as holding it open.
    public static string Describe(string path, Exception? seen = null)
    {
        string probe;
        if (seen != null) probe = $"probe {seen.GetType().Name} 0x{seen.HResult:X8}";
        else
            try { using (Exclusive(path)) probe = "probe opened"; }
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
