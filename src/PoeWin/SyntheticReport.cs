using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Data.Sqlite;
using Poe.Artifacts;
using Poe.Collaboration.Web;
using Poe.Contracts;
using Poe.Policy;

namespace PoeWin;

// Holds only the current synthetic room's read grant. The store has no external destination,
// file-name parameter or export path. Client-supplied references never select content.
internal sealed class SyntheticReport
{
    const string Database = "synthetic-reports.sqlite";
    const string Version = "host.synthetic.v2";
    const int RetentionDays = 1;
    readonly string directory;
    readonly Caller owner;
    readonly ArtifactOrigin origin;
    readonly ArtifactRef reference;
    readonly InMemoryGrantAuthority grants = new();
    readonly TimeProvider clock;

    SyntheticReport(string directory, Caller owner, ArtifactOrigin origin, ArtifactRef reference,
        TimeProvider clock, DateTimeOffset expires)
    {
        this.directory = directory;
        this.owner = owner;
        this.origin = origin;
        this.reference = reference;
        this.clock = clock;
        grants.Issue(new(origin.RoomId, origin.TurnId, null), [PolicyCapabilities.ArtifactsRead],
            [new(ResourceKind.Artifact, ResourceId, ResourceEffect.Read, origin.ProjectId)], Version, expires);
    }

    string ResourceId => "artifact." + reference.ArtifactId.ToString("N");

    internal static SyntheticReport Publish(string directory, Caller owner, ArtifactOrigin origin, string answer, TimeProvider clock)
    {
        if (string.IsNullOrWhiteSpace(answer) || Encoding.UTF8.GetByteCount(answer) > 4096 || SecretScan.Matches(answer))
            throw new ContractException(ErrorCode.Denied);
        using var db = Open(directory, create: true);
        var store = new ArtifactStore(db, (caller, recorded, action, _) =>
            caller == owner && recorded == origin && action == ArtifactAction.Publish, clock);
        store.SweepExpired();
        var expires = clock.GetUtcNow().AddDays(RetentionDays);
        var reference = store.Publish(owner, origin, Encoding.UTF8.GetBytes(answer), RetentionDays);
        return new(directory, owner, origin, reference, clock, expires);
    }

    internal WorkspaceArtifactSummary? Read(Caller caller)
    {
        if (caller != owner) throw new ContractException(ErrorCode.Unauthorized);
        using var db = Open(directory, create: false);
        bool CanRead(Caller principal, ArtifactOrigin recorded, ArtifactAction action, ArtifactRef requested)
        {
            if (principal != owner || recorded != origin || requested != reference || action != ArtifactAction.Read) return false;
            return grants.GetActiveGrants(new(origin.RoomId, origin.TurnId, null), clock.GetUtcNow())
                .Any(g => g.PolicyVersion == Version && g.Resources.Any(r =>
                    r.Matches(ResourceKind.Artifact, ResourceId, ResourceEffect.Read, origin.ProjectId)));
        }
        var store = new ArtifactStore(db, CanRead, clock);
        try
        {
            // Re-read and re-hash on every overview. A retired report or expired grant disappears.
            var content = store.Read(caller, origin, reference);
            return new(reference.ArtifactId.ToString("D"), new UTF8Encoding(false, true).GetString(content),
                "Room " + origin.RoomId.ToString("D"), reference.Sha256, false);
        }
        catch (UnauthorizedAccessException) { return null; }
    }

    static SqliteConnection Open(string directory, bool create)
    {
        var root = new DirectoryInfo(directory);
        RoomsPilot.CheckPrivate(root);
        var path = Path.Combine(root.FullName, Database);
        foreach (var file in new[] { path, path + "-journal", path + "-wal", path + "-shm" })
        {
            try
            {
                var item = new FileInfo(file);
                if ((File.GetAttributes(file) & FileAttributes.Directory) != 0) throw new IOException("Unexpected artifact store directory.");
                RoomsPilot.CheckPrivate(item);
                RequireSingleLink(file);
            }
            catch (FileNotFoundException) { }
        }
        if (create && !File.Exists(path))
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using var file = new FileStream(path, options);
        }
        // ReadWrite (never Create) avoids silently re-seeding a missing report store.
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = create ? SqliteOpenMode.ReadWrite : SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString());
        try { db.Open(); return db; }
        catch { db.Dispose(); throw; }
    }

    internal static void RequireSingleLink(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            using var file = OperatorFile.OpenRead(path, FileShare.ReadWrite | FileShare.Delete);
            return;
        }
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("Synthetic reports require Windows or Linux.");
        const int CurrentDirectory = -100, NoFollow = 0x100;
        const uint TypeAndLinks = 0x5;
        const int TypeMask = 0xf000, Regular = 0x8000;
        if (Statx(CurrentDirectory, path, NoFollow, TypeAndLinks, out var data) != 0 ||
            (data.Mask & TypeAndLinks) != TypeAndLinks || (data.Mode & TypeMask) != Regular || data.Links != 1)
            throw new UnauthorizedAccessException("Unsafe artifact store file.");
    }

    // Linux statx has a fixed 256-byte layout across architectures.
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    struct FileStatus
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(16)] public uint Links;
        [FieldOffset(28)] public ushort Mode;
    }

    [DllImport("libc", EntryPoint = "statx")]
    static extern int Statx(int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, out FileStatus data);
}
