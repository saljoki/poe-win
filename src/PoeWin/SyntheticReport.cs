using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Poe.Artifacts;
using Poe.Collaboration.Web;
using Poe.Contracts;
using Poe.Policy;

namespace PoeWin;

// Where the report came from: the settled synthesis turn, the agent that wrote it and the finished room's version.
internal sealed record SyntheticReportSource(ArtifactOrigin Origin, AgentRegistration Author, long EnrollmentRevision, long RoomVersion);

// Holds only the current synthetic room's grants: reading its report, and one export of it. Client-supplied references
// never select content, and the export has one destination, a file this host names beside the report database.
internal sealed class SyntheticReport
{
    const string Database = "synthetic-reports.sqlite";
    const string Partial = "synthetic-report.partial";
    const string Version = "host.synthetic.v2";
    internal const string Destination = "export.synthetic-report";
    const int RetentionDays = 1;
    internal static readonly TimeSpan ApprovalLifetime = TimeSpan.FromMinutes(2);
    static readonly ImmutableArray<string> ExportCapabilities = [PolicyCapabilities.ArtifactsExport];
    readonly Lock gate = new();
    readonly string directory;
    readonly Caller owner;
    readonly ArtifactOrigin origin;
    readonly ArtifactRef reference;
    readonly InMemoryGrantAuthority grants = new();
    readonly TimeProvider clock;
    readonly ILogger logger;
    readonly Action? beforeExportCompletes;
    readonly AgentPolicyPin author;
    readonly long roomVersion;
    readonly RecordedPolicyEngine policy;
    readonly Guid decisionId = Guid.NewGuid();
    // An approval names this grant's revision. Revoking the grant is what spends the approval.
    readonly PolicyGrant export;
    string status = "pending";
    (WorkspaceDecisionRequest Request, WorkspaceDecisionResult Result)? settled;

    SyntheticReport(string directory, Caller owner, SyntheticReportSource source, ArtifactRef reference,
        SqlitePolicyDecisionLog decisions, TimeProvider clock, ILogger logger, DateTimeOffset expires, Action? beforeExportCompletes)
    {
        this.directory = directory;
        this.owner = owner;
        this.reference = reference;
        this.clock = clock;
        this.logger = logger;
        this.beforeExportCompletes = beforeExportCompletes;
        origin = source.Origin;
        roomVersion = source.RoomVersion;
        // This in-process fixture simulates egress filtering. Never copy this pin to a real adapter.
        var agent = source.Author;
        author = new(agent.AgentId, agent.ProviderId, null, agent.ModelId, agent.ExecutionProfile, ExportCapabilities,
            source.EnrollmentRevision, agent.Enabled, agent.PolicyStatus, TermsAttestation.Permitted, BillingMode.Fixture, false,
            IsolationTier.PerPairEgressFiltered, false, []);
        policy = HostPolicy.Engine(decisions, owner, origin.ProjectId, Version, grants, clock,
            new DestinationRule(Destination, DestinationKind.ExternalExport, Classification.NonSensitive, RequiresEgressIsolation: true, Approved: true));
        grants.Issue(new(origin.RoomId, origin.TurnId, null), [PolicyCapabilities.ArtifactsRead],
            [new(ResourceKind.Artifact, ResourceId, ResourceEffect.Read, origin.ProjectId)], Version, expires);
        export = grants.Issue(new(origin.RoomId, origin.TurnId, null), ExportCapabilities,
            [new(ResourceKind.Artifact, ResourceId, ResourceEffect.Export, origin.ProjectId)], Version, expires);
    }

    string ResourceId => reference.ArtifactId.ToString("D");
    internal string ExportFile => "synthetic-report-" + reference.ArtifactId.ToString("N") + ".txt";

    internal static SyntheticReport Publish(string directory, Caller owner, SyntheticReportSource source, string answer,
        SqlitePolicyDecisionLog decisions, TimeProvider clock, ILogger logger, Action? beforeExportCompletes = null)
    {
        if (string.IsNullOrWhiteSpace(answer) || Encoding.UTF8.GetByteCount(answer) > 4096 || SecretScan.Matches(answer) ||
            source.Author.ExecutionProfile != "fixture.synthetic")
            throw new ContractException(ErrorCode.Denied);
        using var db = Open(directory, create: true);
        // An export that a stopped host never finished holds report text past its day.
        File.Delete(Path.Combine(directory, Partial));
        var store = new ArtifactStore(db, (caller, recorded, action, _) =>
            caller == owner && recorded == source.Origin && action == ArtifactAction.Publish, clock);
        store.SweepExpired();
        var expires = clock.GetUtcNow().AddDays(RetentionDays);
        var reference = store.Publish(owner, source.Origin, Encoding.UTF8.GetBytes(answer), RetentionDays);
        return new(directory, owner, source, reference, decisions, clock, logger, expires, beforeExportCompletes);
    }

    internal (WorkspaceArtifactSummary Artifact, WorkspaceDecisionSummary Decision)? Read(Caller caller)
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
            string current;
            lock (gate) current = status;
            return (new(reference.ArtifactId.ToString("D"), new UTF8Encoding(false, true).GetString(content),
                "Room " + origin.RoomId.ToString("D"), reference.Sha256, current == "approved"),
                new(decisionId, WorkspaceSurfaces.Engineering, "Save one copy of this report in the Rooms data folder as " + ExportFile,
                    reference.Sha256, current, current == "pending"));
        }
        catch (UnauthorizedAccessException) { return null; }
    }

    // Approving the decision approves the exact digest it shows and exports it at once, so no approval is left waiting.
    internal WorkspaceDecisionResult Decide(Caller caller, Guid id, WorkspaceDecisionRequest request)
    {
        if (caller != owner) throw new ContractException(ErrorCode.Unauthorized);
        if (request.Action is not ("approve" or "reject")) throw new ContractException(ErrorCode.InvalidInput);
        lock (gate)
        {
            if (id != decisionId) throw new ContractException(ErrorCode.NotFound);
            // A client that lost the reply may ask again. Any other request for a settled decision is refused.
            if (settled is { } done) return done.Request == request ? done.Result : throw new ContractException(ErrorCode.Conflict);
            if (request.Action == "reject")
            {
                grants.RevokeGrant(export.GrantId);
                status = "rejected";
            }
            else
            {
                try { Export(caller, Approve(caller)); }
                // Policy refused, or the stored report or its folder did. Nothing is spent, so the operator can approve again.
                catch (UnauthorizedAccessException) when (status == "pending") { throw new ContractException(ErrorCode.Denied); }
                // Once the approval is spent, a failure is the final answer: asking again must not write a second copy.
                catch (Exception e) when (status != "pending" && e is not OutOfMemoryException)
                {
                    // The type alone, because a message can hold a path.
                    logger.LogWarning(new EventId(5140, "SyntheticExportIncomplete"),
                        "The synthetic report export did not finish ({Reason}).", e.GetType().Name);
                }
            }
            var result = new WorkspaceDecisionResult(id, status, status == "cancelled" ? "exportIncomplete" : "operatorDecision");
            settled = (request, result);
            return result;
        }
    }

    internal ApprovalRecord Approve(Caller caller) =>
        new(decisionId, Subject.ComputeDigest(), caller.ActorId, clock.GetUtcNow() + ApprovalLifetime, PolicyDecision.Permitted);

    internal ApprovalSubject Subject => new(origin.RoomId, origin.TurnId, author.ComputeIdentityDigest(),
        Scope(origin, reference).ComputeRequestDigest(Destination), Version, export.Revision, author.EnrollmentRevision, roomVersion);

    static ExportOrigin Scope(ArtifactOrigin origin, ArtifactRef reference) =>
        new(origin.ProjectId, origin.RoomId, origin.TurnId, reference.ArtifactId, reference.Sha256, Classification.NonSensitive);

    // The approval is checked with the stored bytes, then spent, and only then is anything written. A failure after that can
    // lose the export but never repeat it.
    internal void Export(Caller caller, ApprovalRecord? approval)
    {
        lock (gate)
        {
            bool CanExport(Caller principal, ArtifactOrigin recorded, ArtifactAction action, ArtifactRef requested) =>
                action == ArtifactAction.Export && policy.AuthorizeExport(new(principal, roomVersion, roomVersion, Version, author,
                    author.ComputeIdentityDigest(), author.EnrollmentRevision, ExportCapabilities, Scope(origin, reference),
                    Scope(recorded, requested), Destination, approval)).IsPermitted;
            byte[] content;
            using (var db = Open(directory, create: false))
                content = new ArtifactStore(db, CanExport, clock).Export(caller, origin, reference);
            string target = Path.Combine(directory, ExportFile);
            if (Path.Exists(target)) throw new ContractException(ErrorCode.Denied);
            grants.RevokeGrant(export.GrantId);
            status = "cancelled";
            Write(target, content);
            status = "approved";
        }
    }

    // The whole text is on disk before it gets the export's name, and an existing entry is never replaced.
    void Write(string target, byte[] content)
    {
        string partial = Path.Combine(directory, Partial);
        try
        {
            using (var file = new FileStream(partial, PrivateFile(FileAccess.Write)))
            {
                file.Write(content);
                file.Flush(true);
            }
            beforeExportCompletes?.Invoke();
            // Outside Windows, File.Move looks for the name and then replaces whatever has it by the time it renames.
            if (OperatingSystem.IsWindows()) File.Move(partial, target, overwrite: false);
            else if (RenameAt2(CurrentDirectory, partial, CurrentDirectory, target, NoReplace) != 0)
                throw new IOException("The export could not take its name.");
        }
        catch { File.Delete(partial); throw; }
    }

    static FileStreamOptions PrivateFile(FileAccess access)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = access, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return options;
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
            using var file = new FileStream(path, PrivateFile(FileAccess.ReadWrite));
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
        const int NoFollow = 0x100;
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

    const int CurrentDirectory = -100;
    const uint NoReplace = 1;

    [DllImport("libc", EntryPoint = "renameat2")]
    static extern int RenameAt2(int oldDirectory, [MarshalAs(UnmanagedType.LPUTF8Str)] string oldPath,
        int newDirectory, [MarshalAs(UnmanagedType.LPUTF8Str)] string newPath, uint flags);

    [DllImport("libc", EntryPoint = "statx")]
    static extern int Statx(int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, out FileStatus data);
}
