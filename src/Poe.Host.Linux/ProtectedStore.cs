using System.Runtime.InteropServices;

namespace Poe.Host.Linux;

internal enum EntryKind { Missing, Directory, Regular, Link, Other }

internal readonly record struct Entry(EntryKind Kind, uint Uid, uint Mode, ulong Links)
{
    internal uint Permissions => Mode & 0xfff; // includes setuid, setgid and sticky
}

// The host keeps its configuration, server key and Rooms store under one private directory. Every check
// uses lstat, so a symbolic link is seen as a link and refused rather than followed. Nothing is repaired:
// an unsafe entry stops the host before it opens the store or a listener.
internal sealed class ProtectedStore
{
    internal const string ConfigFile = "host.json";
    internal const string ServerKeyFile = "server.pem";
    internal const string DataDirectory = "rooms";
    static readonly string[] StoreFiles = ["rooms.sqlite", "rooms.sqlite-wal", "rooms.sqlite-shm", "rooms.sqlite-journal", "rooms.lock"];

    readonly Func<string, Entry> stat;
    readonly uint owner;
    internal string Root { get; }

    internal ProtectedStore(string root, uint owner, Func<string, Entry>? stat = null)
    {
        if (!Path.IsPathFullyQualified(root) || Path.GetFullPath(root) != root || root.Length < 2 || root.EndsWith('/'))
            throw new UnauthorizedAccessException("The host state directory must be a canonical absolute path.");
        Root = root;
        this.owner = owner;
        this.stat = stat ?? Posix.Lstat;
    }

    internal string Config => Path.Combine(Root, ConfigFile);
    internal string ServerKey => Path.Combine(Root, ServerKeyFile);
    internal string Data => Path.Combine(Root, DataDirectory);

    // Ancestors may belong only to root or the host. A group- or world-writable ancestor is accepted only
    // when it is sticky and the next component belongs to root or the host, so nobody else can rename it.
    internal void CheckAncestors()
    {
        string? child = Root;
        for (string? dir = Path.GetDirectoryName(Root); dir != null; child = dir, dir = Path.GetDirectoryName(dir))
        {
            var entry = stat(dir);
            if (entry.Kind != EntryKind.Directory) throw new UnauthorizedAccessException("A state directory ancestor is not a directory.");
            if (entry.Uid != 0 && entry.Uid != owner) throw new UnauthorizedAccessException("A state directory ancestor has a foreign owner.");
            if ((entry.Permissions & 0x12) != 0)
            {
                var next = stat(child);
                if ((entry.Permissions & 0x200) == 0 || (next.Uid != 0 && next.Uid != owner))
                    throw new UnauthorizedAccessException("A state directory ancestor is writable by other accounts.");
            }
        }
    }

    internal void RequirePrivateDirectory(string path)
    {
        var entry = stat(path);
        if (entry.Kind != EntryKind.Directory) throw new UnauthorizedAccessException("Host state requires a real directory: " + Path.GetFileName(path));
        if (entry.Uid != owner) throw new UnauthorizedAccessException("Host state has a foreign owner: " + Path.GetFileName(path));
        if (entry.Permissions != 0x1c0) throw new UnauthorizedAccessException("Host state directory must be mode 0700: " + Path.GetFileName(path));
    }

    internal void RequirePrivateFile(string path, bool optional = false)
    {
        var entry = stat(path);
        if (optional && entry.Kind == EntryKind.Missing) return;
        if (entry.Kind != EntryKind.Regular) throw new UnauthorizedAccessException("Host state requires a regular file: " + Path.GetFileName(path));
        if (entry.Uid != owner) throw new UnauthorizedAccessException("Host state has a foreign owner: " + Path.GetFileName(path));
        if (entry.Permissions != 0x180) throw new UnauthorizedAccessException("Host state file must be mode 0600: " + Path.GetFileName(path));
        if (entry.Links != 1) throw new UnauthorizedAccessException("Host state file has another hard link: " + Path.GetFileName(path));
    }

    // Checks the root, configuration and server key. Returns false only when the host is not configured.
    internal bool CheckConfigured()
    {
        CheckAncestors();
        RequirePrivateDirectory(Root);
        if (stat(Config).Kind == EntryKind.Missing) return false;
        RequirePrivateFile(Config);
        RequirePrivateFile(ServerKey);
        return true;
    }

    // Creates only the final child of the checked root, then checks it and any store files already present.
    internal string PrepareData(Action<string>? create = null)
    {
        // SQLite creates its database, journal, WAL and lock files with the process mask. Do not rely on the unit's
        // UMask alone: every file this process creates from here on is private to the host account.
        if (create == null) Posix.RestrictFileCreation();
        if (stat(Data).Kind == EntryKind.Missing)
            (create ?? CreatePrivate)(Data);
        RequirePrivateDirectory(Data);
        foreach (string name in StoreFiles) RequirePrivateFile(Path.Combine(Data, name), optional: true);
        return Data;
    }

    static void CreatePrivate(string path)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("The Linux host supports Linux only.");
        Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    internal byte[] ReadPrivate(string path, int maxBytes)
    {
        RequirePrivateFile(path);
        using var input = Posix.OpenNoFollow(path);
        if (input.Length > maxBytes) throw new InvalidDataException(Path.GetFileName(path) + " exceeds " + maxBytes + " bytes.");
        var bytes = new byte[input.Length];
        input.ReadExactly(bytes);
        return bytes;
    }
}

internal static class Posix
{
    [StructLayout(LayoutKind.Sequential)]
    struct StatX64
    {
        public ulong Dev, Ino, Nlink;
        public uint Mode, Uid, Gid;
        public int Pad0;
        public ulong Rdev;
        public long Size, Blksize, Blocks, Atime, AtimeNsec, Mtime, MtimeNsec, Ctime, CtimeNsec, R0, R1, R2;
    }

    [DllImport("libc", EntryPoint = "lstat", SetLastError = true)] static extern int LstatX64(string path, out StatX64 buffer);
    [DllImport("libc", EntryPoint = "open", SetLastError = true)] static extern int Open(string path, int flags);
    [DllImport("libc", SetLastError = true)] internal static extern uint geteuid();
    [DllImport("libc", EntryPoint = "umask")] static extern uint Umask(uint mask);

    internal static void RestrictFileCreation()
    {
        RequireLayout();
        Umask(0x3f); // 077
    }

    static void RequireLayout()
    {
        // The stat layout above is the Linux x86-64 ABI. Any other platform refuses rather than misreads.
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException("The Linux host supports x86-64 only.");
    }

    internal static Entry Lstat(string path)
    {
        RequireLayout();
        if (LstatX64(path, out var s) != 0)
        {
            int error = Marshal.GetLastPInvokeError();
            if (error == 2) return new(EntryKind.Missing, 0, 0, 0); // ENOENT
            throw new UnauthorizedAccessException("Cannot inspect host state (errno " + error + ").");
        }
        var kind = (s.Mode & 0xf000) switch { 0x4000 => EntryKind.Directory, 0x8000 => EntryKind.Regular, 0xa000 => EntryKind.Link, _ => EntryKind.Other };
        return new(kind, s.Uid, s.Mode, s.Nlink);
    }

    internal static FileStream OpenNoFollow(string path)
    {
        RequireLayout();
        const int ReadOnly = 0, NoFollow = 0x20000, CloseOnExec = 0x80000;
        int fd = Open(path, ReadOnly | NoFollow | CloseOnExec);
        if (fd < 0) throw new UnauthorizedAccessException("Cannot open host state (errno " + Marshal.GetLastPInvokeError() + ").");
        return new FileStream(new Microsoft.Win32.SafeHandles.SafeFileHandle(fd, ownsHandle: true), FileAccess.Read);
    }
}
