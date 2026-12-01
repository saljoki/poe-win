using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;

namespace PoeWin;

public sealed record LiveRepoStatus(string State, int Restarts, int? LastExit);
internal sealed record LiveStatus(DateTimeOffset Updated, Dictionary<string, LiveRepoStatus> Repos)
{
    internal static readonly JsonSerializerOptions Json = new() {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, AllowDuplicateProperties = false,
        RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, MaxDepth = 5
    };
    internal static string FilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "PoeWin", "live-status.json");
    internal static Dictionary<string, LiveRepoStatus> Read(string path, IEnumerable<string> names, DateTimeOffset now)
    {
        var stopped = names.ToDictionary(n => n, _ => new LiveRepoStatus("stopped", 0, null), StringComparer.Ordinal);
        if (stopped.Count == 0) return stopped;
        try
        {
            using var handle = StatusHandle(path, false);
            using var stream = new FileStream(handle, FileAccess.Read);
            long length = stream.Length;
            if (length is 0 or > 4096) return stopped;
            var bytes = new byte[length];
            stream.ReadExactly(bytes);
            var doc = JsonSerializer.Deserialize<LiveStatus>(bytes, Json);
            if (doc == null || doc.Updated - now > TimeSpan.FromSeconds(5) || now - doc.Updated > TimeSpan.FromMinutes(5) ||
                doc.Repos.Count != stopped.Count || doc.Repos.Any(r => !stopped.ContainsKey(r.Key) ||
                r.Value is not { Restarts: >= 0 } || r.Value.State is not ("running" or "stopped" or "needs_setup" or "backoff"))) return stopped;
            return doc.Repos;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return stopped; }
    }

    internal void Write()
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(this, Json);
        using var handle = StatusHandle(FilePath, true);
        using var file = new FileStream(handle, FileAccess.Write);
        file.Write(bytes);
        file.SetLength(bytes.Length);
        file.Flush();
    }

    static SafeFileHandle StatusHandle(string path, bool write)
    {
        if (!OperatingSystem.IsWindows())
            return File.OpenHandle(path, FileMode.Open, write ? FileAccess.Write : FileAccess.Read, FileShare.Read);
        // The supervisor can modify this one file. SYSTEM never follows a reparse
        // point, reads a device, or traverses an extra hard link supplied by that SID.
        SafeFileHandle handle;
        for (int attempt = 0; ; attempt++)
        {
            handle = CreateFileW(path, write ? 0x40000000u : 0x80000000u, 1, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero);
            if (!handle.IsInvalid || Marshal.GetLastWin32Error() != 32 || attempt == 3) break;
            handle.Dispose();
            Thread.Sleep(15);
        }
        if (handle.IsInvalid || GetFileType(handle) != 1 || !GetFileInformationByHandle(handle, out var info) ||
            (info.Attributes & (0x400u | 0x10u)) != 0 || info.Links != 1)
        {
            handle.Dispose(); throw new IOException("Live status unavailable");
        }
        return handle;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct HandleInfo
    {
        public uint Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Created, Accessed, Written;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    [DllImport("kernel32", CharSet=CharSet.Unicode, ExactSpelling=true, SetLastError=true)]
    static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32", SetLastError=true)] static extern uint GetFileType(SafeFileHandle file);
    [DllImport("kernel32", SetLastError=true)] static extern bool GetFileInformationByHandle(SafeFileHandle file, out HandleInfo info);
}

internal sealed class LiveRetry
{
    readonly Queue<TimeSpan> recent = new();
    internal LiveRepoStatus Status { get; private set; } = new("stopped", 0, null);
    internal TimeSpan? Next { get; private set; } = TimeSpan.Zero;
    bool attempted;

    internal void Starting(TimeSpan now)
    {
        if (attempted) recent.Enqueue(now);
        Status = Status with { State = "running", Restarts = attempted ? Status.Restarts + 1 : 0 };
        attempted = true;
        Next = null;
    }

    internal void Exited(TimeSpan now, int code)
    {
        while (recent.TryPeek(out var old) && now - old >= TimeSpan.FromMinutes(10)) recent.Dequeue();
        string state = code == LiveLane.NeedsSetup ? "needs_setup" : "backoff";
        Next = code == LiveLane.NeedsSetup ? null : recent.Count >= 5 ? recent.Peek() + TimeSpan.FromMinutes(10)
            : now + TimeSpan.FromSeconds(2 << recent.Count);
        Status = Status with { State = state, LastExit = code };
    }
}
