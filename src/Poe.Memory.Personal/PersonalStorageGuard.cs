using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Poe.Memory.Personal;

/// <summary>
/// Enforces private local storage boundaries for C29 personal memory, aligned with C14 MemoryDirectory:
/// refuses relative paths, UNC/network drives, symlinks/reparse points on the directory chain or SQLite sidecars,
/// group/other-accessible permissions, and overlapping personal/project directories.
/// </summary>
public static class PersonalStorageGuard
{
    public const string DatabaseFileName = "personal-memory.sqlite";
    const UnixFileMode PrivateFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    public static void RequireSeparateDirectories(string personalDirectory, string projectDirectory)
    {
        if (string.IsNullOrWhiteSpace(personalDirectory) || string.IsNullOrWhiteSpace(projectDirectory))
            throw new ArgumentException("Both personal and project memory directories are required.");
        if (!Path.IsPathFullyQualified(personalDirectory) || !Path.IsPathFullyQualified(projectDirectory))
            throw new ArgumentException("Absolute personal and project memory directories are required.");

        string personalLexical = Path.GetFullPath(personalDirectory);
        string projectLexical = Path.GetFullPath(projectDirectory);
        string personalResolved = ResolveCanonicalDirectoryPath(personalLexical);
        string projectResolved = ResolveCanonicalDirectoryPath(projectLexical);

        static bool Contains(string parent, string child)
        {
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            string p = Path.TrimEndingDirectorySeparator(parent);
            string c = Path.TrimEndingDirectorySeparator(child);
            if (string.Equals(p, c, comparison)) return true;
            var relative = Path.GetRelativePath(p, c);
            return !Path.IsPathRooted(relative) && relative != ".." &&
                   !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
        }

        if (Contains(personalLexical, projectLexical) || Contains(projectLexical, personalLexical) ||
            Contains(personalResolved, projectResolved) || Contains(projectResolved, personalResolved) ||
            Contains(personalLexical, projectResolved) || Contains(projectResolved, personalLexical) ||
            Contains(personalResolved, projectLexical) || Contains(projectLexical, personalResolved))
            throw new ArgumentException("Personal memory and project memory must use separate non-overlapping directories.");
    }

    static string ResolveCanonicalDirectoryPath(string fullPath)
    {
        var current = new DirectoryInfo(fullPath);
        var trailingSegments = new Stack<string>();
        while (current is not null && !current.Exists)
        {
            trailingSegments.Push(current.Name);
            current = current.Parent;
        }
        if (current is null) return fullPath;

        // Walk existing ancestors resolving any symlink targets to detect aliasing.
        var resolvedParts = new Stack<string>();
        for (var walk = current; walk is not null; walk = walk.Parent)
        {
            if ((walk.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                var target = walk.ResolveLinkTarget(returnFinalTarget: true);
                if (target is null) throw Refused();
                string basePath = target.FullName;
                while (resolvedParts.Count > 0) basePath = Path.Combine(basePath, resolvedParts.Pop());
                while (trailingSegments.Count > 0) basePath = Path.Combine(basePath, trailingSegments.Pop());
                return Path.GetFullPath(basePath);
            }
            if (walk.Parent is not null) resolvedParts.Push(walk.Name);
        }
        return fullPath;
    }

    public static FileStream ClaimPrivateDirectory(string privateDirectory, string databaseFileName = DatabaseFileName)
    {
        if (string.IsNullOrWhiteSpace(privateDirectory) || !Path.IsPathFullyQualified(privateDirectory))
            throw new ArgumentException("Absolute personal memory directory required.", nameof(privateDirectory));

        if (string.IsNullOrWhiteSpace(databaseFileName) ||
            databaseFileName.Contains(Path.DirectorySeparatorChar) ||
            databaseFileName.Contains(Path.AltDirectorySeparatorChar) ||
            databaseFileName is "." or "..")
            throw new ArgumentException("Invalid database filename.", nameof(databaseFileName));

        if (OperatingSystem.IsWindows() &&
            (!char.IsAsciiLetter(privateDirectory[0]) || privateDirectory[1] != ':' ||
             privateDirectory.AsSpan(2).Contains(':') ||
             new DriveInfo(privateDirectory[..2]).DriveType != DriveType.Fixed))
            throw Refused();

        var dir = new DirectoryInfo(privateDirectory);
        if (!dir.Exists) throw Refused();

        for (var part = dir; part != null; part = part.Parent)
        {
            if ((part.Attributes & FileAttributes.ReparsePoint) != 0)
                throw Refused();
        }

        if (OperatingSystem.IsWindows())
        {
            var acl = dir.GetAccessControl();
            if (!acl.AreAccessRulesProtected) throw Refused();
            CheckWindowsAcl(acl);
        }
        else
        {
            RequirePrivateUnixMode(dir.FullName);
        }

        string lockName = Path.ChangeExtension(databaseFileName, ".lock");
        foreach (var name in new[] { lockName, databaseFileName, databaseFileName + "-journal", databaseFileName + "-wal", databaseFileName + "-shm" })
        {
            var candidate = Path.Combine(dir.FullName, name);
            var linkInfo = new FileInfo(candidate);
            if (linkInfo.LinkTarget is not null)
                throw Refused();
            try
            {
                var attrs = File.GetAttributes(candidate);
                if ((attrs & (FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.Device)) != 0)
                    throw Refused();
                if (OperatingSystem.IsWindows())
                    CheckWindowsAcl(new FileInfo(candidate).GetAccessControl());
                else
                    RequirePrivateUnixMode(candidate);
            }
            catch (FileNotFoundException) { }
        }

        var lease = OpenPrivate(Path.Combine(dir.FullName, lockName));
        try
        {
            if (OperatingSystem.IsWindows()) CheckWindowsAcl(lease.GetAccessControl());
            using var dbFile = OpenPrivate(Path.Combine(dir.FullName, databaseFileName));
            if (OperatingSystem.IsWindows()) CheckWindowsAcl(dbFile.GetAccessControl());
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    static FileStream OpenPrivate(string path)
    {
        var options = new FileStreamOptions
        {
            Access = FileAccess.ReadWrite,
            Mode = FileMode.OpenOrCreate,
            Share = FileShare.None
        };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = PrivateFileMode;
        return new FileStream(path, options);
    }

    [UnsupportedOSPlatform("windows")]
    static void RequirePrivateUnixMode(string path)
    {
        const UnixFileMode shared = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
                                    UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
        if ((File.GetUnixFileMode(path) & shared) != 0)
            throw Refused();
    }

    [SupportedOSPlatform("windows")]
    static void CheckWindowsAcl(FileSystemSecurity acl)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var current = identity.User ?? throw Refused();
        bool Trusted(SecurityIdentifier sid) =>
            sid.Equals(current) ||
            sid.IsWellKnown(WellKnownSidType.LocalSystemSid) ||
            sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid);

        var raw = new RawSecurityDescriptor(acl.GetSecurityDescriptorBinaryForm(), 0);
        if (raw.DiscretionaryAcl is null || raw.Owner is null || !Trusted(raw.Owner))
            throw Refused();
        foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType == AccessControlType.Allow && !Trusted((SecurityIdentifier)rule.IdentityReference))
                throw Refused();
        }
    }

    static UnauthorizedAccessException Refused() =>
        new("Personal memory requires protected local storage.");
}
