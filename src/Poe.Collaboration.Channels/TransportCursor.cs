using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace Poe.Collaboration.Channels;

/// <summary>
/// The durable polling position of one Rooms transport (Telegram getUpdates offset, WhatsApp next_offset). The file sits
/// in the host's protected state directory, is created owner-only on Unix and is held open exclusively while the
/// transport runs, so a second poller on the same account cannot start. It is bound to its channel and account: a
/// cursor copied from another enrollment is refused. Two checksummed 64-byte slots are written alternately and flushed,
/// so a torn write keeps the previous position. A damaged cursor is refused, never guessed. It holds no credential,
/// creator address or message data.
/// </summary>
public sealed class TransportCursor : IDisposable
{
    const int Slot = 64, Size = 2 * Slot;
    static readonly byte[] Magic = "PoeCur01"u8.ToArray();
    readonly FileStream file;
    readonly byte[] binding;
    long sequence;
    readonly object gate = new();

    TransportCursor(FileStream file, byte[] binding, long sequence, long? offset)
    {
        this.file = file; this.binding = binding; this.sequence = sequence; Offset = offset;
    }

    // Null until the first committed position.
    public long? Offset { get; private set; }

    internal static byte[] Binding(ChatChannel channel, string account) =>
        SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[] { "poe.rooms.cursor", channel.ToString(), account }));

    public static TransportCursor Open(string path, ChatChannel channel, string account)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) throw new ArgumentException("A protected absolute cursor path is required");
        if (!new ChannelSecretName(channel, account).Valid()) throw new ArgumentException("Invalid cursor enrollment");
        var info = new FileInfo(path);
        for (var part = info.Directory; part != null; part = part.Parent)
            if (part.Exists && (part.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Linked cursor directory");
        if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException("Linked cursor file");
        var file = OpenStream(Path.GetFullPath(path));
        try
        {
            byte[] bound = Binding(channel, account);
            if (file.Length == 0)
            {
                file.Write(new byte[Size]);
                file.Flush(true);
                return new(file, bound, 0, null);
            }
            if (file.Length != Size) throw new InvalidDataException("Not a transport cursor");
            byte[] all = new byte[Size];
            file.Position = 0;
            file.ReadExactly(all);
            (long Sequence, long Offset)? best = null;
            bool empty = true;
            for (int i = 0; i < 2; i++)
            {
                var slot = all.AsSpan(i * Slot, Slot);
                if (!slot.ContainsAnyExcept((byte)0)) continue;
                empty = false;
                if (Read(slot) is not { } parsed) continue;
                if (!CryptographicOperations.FixedTimeEquals(parsed.Binding, bound)) throw new InvalidDataException("The cursor belongs to another enrollment");
                if (best is null || parsed.Sequence > best.Value.Sequence) best = (parsed.Sequence, parsed.Offset);
            }
            if (best is { } found) return new(file, bound, found.Sequence, found.Offset);
            if (empty) return new(file, bound, 0, null);
            throw new InvalidDataException("Damaged transport cursor");
        }
        catch { file.Dispose(); throw; }
    }

    static FileStream OpenStream(string path)
    {
        if (OperatingSystem.IsWindows()) return OpenHeld(path);
        var options = new FileStreamOptions { Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None, Options = FileOptions.WriteThrough };
        if (!File.Exists(path)) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new FileStream(path, options);
    }

    static (long Sequence, long Offset, byte[] Binding)? Read(ReadOnlySpan<byte> slot)
    {
        if (!slot[..8].SequenceEqual(Magic)) return null;
        if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(slot[..56])[..8], slot[56..64])) return null;
        long sequence = BinaryPrimitives.ReadInt64LittleEndian(slot[8..16]), offset = BinaryPrimitives.ReadInt64LittleEndian(slot[16..24]);
        if (sequence < 1 || offset < 0) return null;
        return (sequence, offset, slot[24..56].ToArray());
    }

    // Records a new position. A position never moves backwards; an equal one writes nothing.
    internal void Advance(long offset)
    {
        lock (gate)
        {
            if (offset < 0 || offset < (Offset ?? 0)) throw new InvalidOperationException("A transport cursor never moves backwards");
            Write(offset);
        }
    }

    // Moves the position anywhere, including backwards: only after the provider has restarted its own sequence (Telegram
    // update IDs restart at a random value after a week without updates). Replay safety then rests on the worker's
    // durable per-message claims and the freshness window, not on the position.
    internal void Reseat(long offset)
    {
        lock (gate)
        {
            if (offset < 0) throw new InvalidOperationException("A transport cursor is never negative");
            Write(offset);
        }
    }

    void Write(long offset)
    {
        {
            if (offset == Offset) return;
            long next = sequence + 1;
            byte[] slot = new byte[Slot];
            Magic.CopyTo(slot, 0);
            BinaryPrimitives.WriteInt64LittleEndian(slot.AsSpan(8), next);
            BinaryPrimitives.WriteInt64LittleEndian(slot.AsSpan(16), offset);
            binding.CopyTo(slot, 24);
            SHA256.HashData(slot.AsSpan(0, 56))[..8].CopyTo(slot, 56);
            file.Position = (next % 2) * Slot;
            file.Write(slot);
            file.Flush(true);
            sequence = next;
            Offset = offset;
        }
    }

    public void Dispose() { lock (gate) file.Dispose(); }

    // Removes a cursor during revocation. The caller has stopped the transport. False only when there is nothing there;
    // anything in the way is an error, and nothing is removed. An administrator runs this in a folder that the host
    // account can change, so neither a linked folder nor a linked file may lead it to a file somewhere else.
    public static bool Delete(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) throw new ArgumentException("A protected absolute cursor path is required");
        path = Path.GetFullPath(path);
        bool folders = true;
        for (var part = Path.GetDirectoryName(path); part != null; part = Path.GetDirectoryName(part))
        {
            if (Entry(part) is not { } folder) { folders = false; continue; }
            if ((folder & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != FileAttributes.Directory) throw new IOException("Linked cursor directory");
        }
        if (!folders || Entry(path) is not { } file) return false;
        if (NotAFile(file)) throw new IOException("Linked cursor file");
        // Elsewhere the commands run as the host's own account, so there is no other account's folder to distrust.
        if (OperatingSystem.IsWindows()) DeleteOpened(path); else File.Delete(path);
        return true;
    }

    static bool NotAFile(FileAttributes entry) => (entry & (FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.Device)) != 0;

    // What is at the path itself, never what a link leads to. Null only when nothing is.
    static FileAttributes? Entry(string path)
    {
        try { return File.GetAttributes(path); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    // The host account could change the folder between the checks above and the removal. So the folder is held, the file is
    // opened without following a link, and that same handle removes it.
    [SupportedOSPlatform("windows")]
    static void DeleteOpened(string path)
    {
        using var folder = OpenFolder(Path.GetDirectoryName(path)!);
        using var file = OpenFile(path);
        Remove(folder, file, Path.GetFileName(path));
    }

    // An administrator enrols a channel in a folder that the host account can change, and that account could change it after
    // the checks in Open. So the cursor is opened, or created, without following a link, and nothing is read or written until
    // the handle is known to be the file in the held folder.
    [SupportedOSPlatform("windows")]
    internal static FileStream OpenHeld(string path)
    {
        using var folder = OpenFolder(Path.GetDirectoryName(path)!);
        var file = OpenEntry(path, GenericRead | GenericWrite, FileShare.None, WriteThrough, OpenAlways);
        try { RequireInside(folder, file, Path.GetFileName(path)); return new FileStream(file, FileAccess.ReadWrite); }
        catch { file.Dispose(); throw; }
    }

    // Held open for listing and not shared for deletion, so the folder can be neither renamed nor replaced meanwhile.
    [SupportedOSPlatform("windows")]
    internal static SafeFileHandle OpenFolder(string path) => OpenEntry(path, ListDirectory | ReadAttributes, FileShare.ReadWrite, BackupSemantics);

    // Shared with nobody: a transport that still runs holds its cursor, and the removal fails. A read-only file can only be
    // removed through a handle that may also write attributes.
    [SupportedOSPlatform("windows")]
    internal static SafeFileHandle OpenFile(string path) => OpenEntry(path, DeleteAccess | ReadAttributes | WriteAttributes, FileShare.None, 0);

    const uint ListDirectory = 0x1, ReadAttributes = 0x80, WriteAttributes = 0x100, DeleteAccess = 0x10000, GenericWrite = 0x40000000, GenericRead = 0x80000000,
        BackupSemantics = 0x02000000, WriteThrough = 0x80000000, OpenExisting = 3, OpenAlways = 4;

    [SupportedOSPlatform("windows")]
    static SafeFileHandle OpenEntry(string path, uint access, FileShare share, uint flags, uint disposition = OpenExisting)
    {
        const uint OpenReparsePoint = 0x00200000;
        var handle = CreateFileW(path, access, (uint)share, 0, disposition, OpenReparsePoint | flags, 0);
        if (!handle.IsInvalid) return handle;
        int error = Marshal.GetLastPInvokeError();
        handle.Dispose();
        throw new IOException("The cursor could not be opened (" + error + ")");
    }

    // An empty folder can be turned into a junction while it is held. Where the opened file really is settles it.
    [SupportedOSPlatform("windows")]
    internal static void RequireInside(SafeFileHandle folder, SafeFileHandle file, string name)
    {
        if ((Attributes(folder) & FileAttributes.ReparsePoint) != 0 || NotAFile(Attributes(file)) ||
            !string.Equals(FinalPath(file), FinalPath(folder) + @"\" + name, StringComparison.OrdinalIgnoreCase)) throw new IOException("Linked cursor file");
    }

    [SupportedOSPlatform("windows")]
    internal static void Remove(SafeFileHandle folder, SafeFileHandle file, string name)
    {
        RequireInside(folder, file, name);
        const int DispositionEx = 21;
        uint disposition = 0x13; // DELETE | POSIX_SEMANTICS | IGNORE_READONLY_ATTRIBUTE
        if (!SetFileInformationByHandle(file, DispositionEx, ref disposition, sizeof(uint))) throw new IOException("The cursor could not be removed (" + Marshal.GetLastPInvokeError() + ")");
    }

    [SupportedOSPlatform("windows")]
    static FileAttributes Attributes(SafeFileHandle handle)
    {
        const int AttributeTag = 9;
        return GetFileInformationByHandleEx(handle, AttributeTag, out var tag, Marshal.SizeOf<FileTag>()) ? tag.Attributes : throw new IOException("The cursor could not be checked");
    }

    [SupportedOSPlatform("windows")]
    static string FinalPath(SafeFileHandle handle)
    {
        var path = new char[1024];
        uint length = GetFinalPathNameByHandleW(handle, path, (uint)path.Length, 0);
        return length is > 0 and < 1024 ? new string(path, 0, (int)length).TrimEnd('\\') : throw new IOException("The cursor could not be located");
    }

    [StructLayout(LayoutKind.Sequential)] struct FileTag { public FileAttributes Attributes; public uint Tag; }
    [DllImport("kernel32", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint security, uint disposition, uint flags, nint template);
    [DllImport("kernel32", SetLastError = true)]
    static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int kind, out FileTag info, int length);
    [DllImport("kernel32", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, [Out] char[] path, uint length, uint flags);
    [DllImport("kernel32", SetLastError = true)]
    static extern bool SetFileInformationByHandle(SafeFileHandle handle, int kind, ref uint info, int length);
}
