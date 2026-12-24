using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Poe.Contracts;
using Poe.Memory;
using Poe.Memory.Host;

static void Check(bool passed, string name)
{
    if (!passed) throw new Exception("FAIL " + name);
    Console.WriteLine("PASS " + name);
}
static void Refuses<T>(Action action, string name) where T : Exception
{
    try { action(); }
    catch (T) { Check(true, name); return; }
    throw new Exception("FAIL " + name);
}

if (args is ["--interrupted-note-change"]) { InterruptedNoteChange.Child(); return; }
if (args is ["--crash-stress"]) { InterruptedNoteChange.Stress(Check); return; }
EnrolledStartup.Run(Check);
ControlGuardChecks.Run(Check);
LiveReaderChecks.Run(Check);
RetentionLifecycle.Run(Check);
ClearedFiles.Run(Check);
FullStore.Run(Check);
PendingRecovery.Run(Check);
AuthorityChecks.Run(Check);
FreshnessChecks.Run(Check);
RestoreControls.Run(Check);
RestoreControls.ExpireAbsent(Check);
InterruptedNoteChange.Run(Check);
using var f = new Fixture();
var disabled = ProjectMemoryHost.Start(false, f.DirectoryPath, f.ControlDirectory, () => throw new Exception("opened replay"), f, null!);
Check(disabled == null && !Directory.EnumerateFileSystemEntries(f.DirectoryPath).Any(), "feature off opens no file or projection");
var saved = f.Current;
Guid receiptAtShutdown;
MemoryRevision secondHead;
using (var host = f.Start(f.Source))
{
    Refuses<IOException>(() => f.Start(f.Source).Dispose(), "a second writer cannot serve from another source snapshot");
    Check(!f.Recall(host).Items.Any(), "cross-room recall starts empty after replay without approval");
    var receipt = host.Approve(f.Session, f.Candidate);
    Refuses<UnauthorizedAccessException>(() => host.Promote(f.Session, receipt, f.Candidate with { ProjectWide = false }),
        "a changed audience cannot consume approval");
    host.Promote(f.Session, receipt, f.Candidate);
    var found = f.Recall(host).Items.Single();
    Check(found.Text == f.Candidate.Excerpt && found.Trust == "untrusted" && found.Source == f.Candidate.Source &&
        found.SourceRoom == f.Origin.RoomId && found.SourceProvenance == "provider" && found.SourceVersion == 1 &&
        found.SourceAuthor == f.Source.Message.SenderId && found.PromotedBy == f.Owner.Operator.ActorId &&
        f.Current.Turn.Context.Messages.IsEmpty, "another room receives only approved evidence in a separate attributed packet");

    f.Current = saved with { Room = saved.Room with { ProjectId = Guid.NewGuid() } };
    Check(f.Recall(host).Items.Count == 0, "an entitled seat in another project receives no evidence");
    f.Current = saved with { Clearance = Classification.NonSensitive };
    Check(f.Recall(host).Items.Count == 0, "a current clearance downgrade hides sensitive evidence");
    f.Current = saved with { Registration = saved.Registration with { Enabled = false } };
    Refuses<UnauthorizedAccessException>(() => f.Recall(host), "a disabled registration loses recall");
    f.Current = saved with { Turn = saved.Turn with { DeadlineUtc = f.Clock.Now } };
    Refuses<UnauthorizedAccessException>(() => f.Recall(host), "a turn at its deadline loses recall");
    f.Current = saved;
    Refuses<UnauthorizedAccessException>(() => host.Recall(Guid.NewGuid(), "cedar"), "an unclaimed turn has no grant");

    var proposal = f.Candidate with { Note = Guid.NewGuid() };
    var beforeLogout = host.Approve(f.Session, proposal);
    host.RevokeOperator(f.Session);
    Refuses<UnauthorizedAccessException>(() => host.Promote(f.Session, beforeLogout, proposal), "logout invalidates pending receipts");
    var beforeReenrollment = host.Approve(f.Session, proposal);
    f.Owner = f.Owner with { Generation = Guid.NewGuid() };
    Refuses<UnauthorizedAccessException>(() => host.Promote(f.Session, beforeReenrollment, proposal), "a new session generation cannot replay approval");
    f.Forbidden = OperatorAction.Export;
    Refuses<UnauthorizedAccessException>(() => host.Export(f.Session), "a fresh operation-specific grant is required for export");
    f.Forbidden = null;
    Check(host.Export(f.Session).Length == 1, "an authorized operator can export retained approved notes");

    var privateRow = f.Source with { Message = f.Source.Message with { MessageId = Guid.NewGuid() }, Channel = SourceChannel.Credential };
    host.Observe(privateRow);
    Refuses<UnauthorizedAccessException>(() => host.Approve(f.Session, proposal with { Source = privateRow.Message.MessageId }),
        "a credential-channel revision cannot be promoted");
    // This second head exercises complete replay even if the one recalled note was supplied.
    secondHead = new MemoryRevision.Withdrawn(f.Origin.ProjectId!.Value, f.Origin.RoomId, privateRow.Message.MessageId, 2);
    host.Observe(secondHead);

    var expectedBytes = host.Recall(saved.Turn.TurnId, "cedar")!.Length;
    var limitedRoom = saved.Room with { Limits = saved.Room.Limits with { ContextBytes = 32768 } };
    var row = f.Source.Message with { RoomId = limitedRoom.RoomId, Content = new string('م', 8120) + "\"" };
    var padding = row with { MessageId = Guid.NewGuid(), Sequence = 2, Content = "a" };
    TurnRequest Filled(int more) => saved.Turn with { Context = new([row, padding with { Content = "a" + new string('a', more) }], false, null) };
    using var json = JsonDocument.Parse(Wire.Encode(Filled(0).Context));
    int baseline = Encoding.UTF8.GetByteCount(json.RootElement.GetProperty("data").GetRawText());
    byte[]? At(int bytes)
    {
        f.Current = saved with { Room = limitedRoom, Turn = Filled(limitedRoom.Limits.ContextBytes - baseline - bytes) };
        return host.Recall(saved.Turn.TurnId, "cedar");
    }
    Check(At(expectedBytes)!.Length == expectedBytes && Wire.Decode<Packet>(At(expectedBytes - 1)!).Items.Count == 0 && At(0) == null,
        "an exact byte budget fits, one byte less clips, and a full transcript omits the packet");
    f.Current = saved;
    receiptAtShutdown = host.Approve(f.Session, f.Candidate);
}

Refuses<InvalidOperationException>(() => f.Start(f.Source).Dispose(), "startup refuses when any durable source head is absent");
IEnumerable<MemoryRevision> Interrupted()
{
    yield return f.Source;
    throw new IOException("interrupted");
}
Refuses<IOException>(() => ProjectMemoryHost.Start(true, f.DirectoryPath, f.ControlDirectory, Interrupted, f, f.Freshness, f.Clock)?.Dispose(),
    "interrupted replay cannot publish a service");

using var backup = new Fixture();
foreach (var entry in Directory.GetFiles(f.DirectoryPath))
    File.Copy(entry, Path.Combine(backup.DirectoryPath, Path.GetFileName(entry)));
using (var restored = ProjectMemoryHost.Start(true, backup.DirectoryPath, f.ControlDirectory, () => [f.Source, secondHead], f, f.Freshness, f.Clock)!)
{
    Check(f.Recall(restored).Items.Single().Note == f.Candidate.Note && restored.Export(f.Session).Length == 1,
        "a stopped private directory backup restores with current replay and provenance");
    Refuses<UnauthorizedAccessException>(() => restored.Promote(f.Session, receiptAtShutdown, f.Candidate),
        "approval cannot cross restart or restore");
    Refuses<InvalidOperationException>(() => restored.Delete(f.Session, f.Candidate.Note, 2), "deletion requires its exact version");
}
using (var restarted = f.Start(f.Source, secondHead))
{
    var revoked = new MemoryRevision.Withdrawn(f.Origin.ProjectId!.Value, f.Origin.RoomId, f.Source.Message.MessageId, 2);
    restarted.Observe(revoked);
    Check(f.Recall(restarted).Items.Count == 0 && restarted.Export(f.Session).Single().Contains("\"stale\":1"),
        "withdrawing evidence immediately removes room recall but preserves retained operator history");
    Refuses<InvalidOperationException>(() => restarted.Observe(f.Source), "an old revision cannot replace a withdrawal");
    Refuses<ObjectDisposedException>(() => f.Recall(restarted), "a rejected source update stops recall until a complete replay");
}
using (var restarted = f.Start(new MemoryRevision.Withdrawn(f.Origin.ProjectId!.Value, f.Origin.RoomId, f.Source.Message.MessageId, 2), secondHead))
{
    f.Clock.Now = f.Clock.Now.AddDays(7);
    Check(restarted.Export(f.Session).Length == 0, "retention limits export before cleanup");
    restarted.ExpireRetainedNotes();
    using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(f.DirectoryPath, "project-memory.sqlite"),
        Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
    db.Open();
    using var statement = db.CreateCommand();
    statement.CommandText = "SELECT (SELECT count(*) FROM notes) = 0 AND (SELECT count(*) FROM retired) = 1";
    Check((long)statement.ExecuteScalar()! == 1, "explicit retention cleanup removes the record and retires its ID");
}

using var unsafeDirectory = new Fixture();
var unsafeDb = new FileInfo(Path.Combine(unsafeDirectory.DirectoryPath, "project-memory.sqlite"));
using (unsafeDb.Create()) { }
if (OperatingSystem.IsWindows())
{
    var acl = unsafeDb.GetAccessControl();
    acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
        FileSystemRights.Read, AccessControlType.Allow));
    unsafeDb.SetAccessControl(acl);
}
else File.SetUnixFileMode(unsafeDb.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherRead);
Refuses<UnauthorizedAccessException>(() => unsafeDirectory.Start().Dispose(), "a readable-by-others database is refused before opening");
Check(unsafeDb.Length == 0, "ACL refusal leaves the foreign file untouched");
