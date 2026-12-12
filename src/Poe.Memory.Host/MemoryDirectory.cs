using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Poe.Memory.Host;

// C27 provisions this directory. Reject an unsafe installation instead of repairing existing permissions.
internal static class MemoryDirectory
{
    internal const string Database = "project-memory.sqlite";
    internal const string ControlDatabase = "project-memory-control.sqlite";
    const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    internal static void RequireSeparateDirectories(string content, string controls)
    {
        static bool Contains(string parent, string child)
        {
            var relative = Path.GetRelativePath(parent, child);
            return !Path.IsPathRooted(relative) && relative != ".." &&
                !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
        }
        if (Contains(content, controls) || Contains(controls, content))
            throw new ArgumentException("Choose separate content and control directories that cannot include each other in a backup");
    }

    internal static FileStream Claim(string privateDirectory, string database)
    {
        if (!Path.IsPathFullyQualified(privateDirectory)) throw new ArgumentException("Absolute memory directory required");
        // A UNC/device name or mapped network drive must never trigger an SMB lookup for this local store.
        if (OperatingSystem.IsWindows() && (!char.IsAsciiLetter(privateDirectory[0]) || privateDirectory[1] != ':' ||
            privateDirectory.AsSpan(2).Contains(':') || new DriveInfo(privateDirectory[..2]).DriveType != DriveType.Fixed))
            throw Refused();
        var dir = new DirectoryInfo(privateDirectory);
        for (var part = dir; part != null; part = part.Parent)
            if ((part.Attributes & FileAttributes.ReparsePoint) != 0) throw Refused();
        if (OperatingSystem.IsWindows())
        {
            var acl = dir.GetAccessControl();
            if (!acl.AreAccessRulesProtected) throw Refused();
            CheckAcl(acl);
        }
        else RequirePrivate(dir.FullName);

        var lockName = Path.ChangeExtension(database, ".lock");
        foreach (var name in new[] { lockName, database, database + "-journal", database + "-wal", database + "-shm" })
        {
            var path = Path.Combine(dir.FullName, name);
            try
            {
                if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.Device)) != 0)
                    throw Refused();
                if (OperatingSystem.IsWindows()) CheckAcl(new FileInfo(path).GetAccessControl());
                else RequirePrivate(path);
            }
            catch (FileNotFoundException) { }
        }

        var lease = OpenPrivate(Path.Combine(dir.FullName, lockName));
        try
        {
            if (OperatingSystem.IsWindows()) CheckAcl(lease.GetAccessControl());
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    // Checked with both local leases held, before either database is opened or created.
    internal static void VerifyOpenMode(string path, MemoryOpenMode mode)
    {
        if (mode == MemoryOpenMode.ProvisionNew)
        {
            // This also refuses SQLite super-journals, whose names have random suffixes.
            var lease = Path.ChangeExtension(path, ".lock");
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(path)!).Any(entry => !string.Equals(entry, lease, comparison)))
                throw new InvalidOperationException("New project memory enrollment requires two unused directories");
        }
        else
        {
            var existing = new FileInfo(path);
            if (!existing.Exists || existing.Length == 0)
                throw new InvalidOperationException("Reopening project memory requires both enrolled databases");
        }
    }

    internal static void PrepareDatabase(string path, MemoryOpenMode? mode)
    {
        // SQLite derives journal permissions from its database. Create it under the private ACL/mode first.
        var fileMode = mode switch
        {
            MemoryOpenMode.ProvisionNew => FileMode.CreateNew,
            MemoryOpenMode.Reopen => FileMode.Open,
            _ => FileMode.OpenOrCreate
        };
        using var file = OpenPrivate(path, fileMode);
        if (OperatingSystem.IsWindows()) CheckAcl(file.GetAccessControl());
    }

    static FileStream OpenPrivate(string path, FileMode mode = FileMode.OpenOrCreate)
    {
        var options = new FileStreamOptions { Access = FileAccess.ReadWrite, Mode = mode, Share = FileShare.None };
        if (!OperatingSystem.IsWindows() && mode != FileMode.Open) options.UnixCreateMode = PrivateFile;
        return new FileStream(path, options);
    }

    [UnsupportedOSPlatform("windows")]
    static void RequirePrivate(string path)
    {
        const UnixFileMode shared = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
            UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
        if ((File.GetUnixFileMode(path) & shared) != 0) throw Refused();
    }

    [SupportedOSPlatform("windows")]
    static void CheckAcl(FileSystemSecurity acl)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var current = identity.User ?? throw Refused();
        bool Trusted(SecurityIdentifier sid) => sid.Equals(current) || sid.IsWellKnown(WellKnownSidType.LocalSystemSid) ||
            sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid);
        var raw = new RawSecurityDescriptor(acl.GetSecurityDescriptorBinaryForm(), 0);
        if (raw.DiscretionaryAcl is null || raw.Owner is null || !Trusted(raw.Owner)) throw Refused();
        foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            if (rule.AccessControlType == AccessControlType.Allow && !Trusted((SecurityIdentifier)rule.IdentityReference)) throw Refused();
    }

    static UnauthorizedAccessException Refused() => new("Project memory requires protected local storage");
}
