using Microsoft.Data.Sqlite;
using Poe.Artifacts;
using Poe.Contracts;

var directory = Directory.CreateTempSubdirectory("poe-artifacts-");
try
{
    var path = Path.Combine(directory.FullName, "fixture.sqlite");
    var connection = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString();
    var owner = new Caller(Guid.NewGuid());
    var reader = new Caller(Guid.NewGuid());
    var origin = new ArtifactOrigin(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), ArtifactKind.Report);
    var clock = new Clock();
    ArtifactRef? approval = null;
    bool granted = true;
    bool Policy(Caller actor, ArtifactOrigin scope, ArtifactAction action, ArtifactRef reference) =>
        granted && scope == origin && (actor == owner || (actor == reader && action == ArtifactAction.Read)) &&
        (action != ArtifactAction.Export || reference == approval);

    byte[] payload = "synthetic report"u8.ToArray();
    ArtifactRef file;
    using (var db = new SqliteConnection(connection))
    {
        db.Open();
        var store = new ArtifactStore(db, Policy, clock);
        file = store.Publish(owner, origin, payload, 1);
        payload[0] = 0;
        Check(store.Read(reader, origin, file).AsSpan().SequenceEqual("synthetic report"u8), "immutable snapshot and authorized read");
        Refuses<UnauthorizedAccessException>(() => store.Publish(reader, origin, payload, 1), "unauthorized publication");
        Refuses<UnauthorizedAccessException>(() => store.Export(owner, origin, file), "readable artifact without export approval");
        var other = store.Publish(owner, origin, "other"u8, 1);
        approval = other;
        Refuses<UnauthorizedAccessException>(() => store.Export(owner, origin, file), "approval bound to another artifact");
        approval = file;
        Check(store.Export(owner, origin, file).AsSpan().SequenceEqual("synthetic report"u8), "export approved exact artifact and digest");
        Refuses<ArgumentOutOfRangeException>(() => store.Publish(owner, origin, new byte[ArtifactStore.MaxBytes+1], 1), "oversized artifact");
        Refuses<ArgumentOutOfRangeException>(() => store.Publish(owner, origin, payload, 91), "unbounded retention");
        Refuses<ContractException>(() => store.Read(owner, origin, file with { Sha256 = "../report" }), "path-shaped digest");
        // Even over-broad policy cannot make the database query cross the stored origin.
        var broad = new ArtifactStore(db, (_, _, _, _) => true, clock);
        foreach (var wrong in new[] { origin with { ProjectId = Guid.NewGuid() }, origin with { RoomId = Guid.NewGuid() },
                     origin with { TurnId = Guid.NewGuid() }, origin with { Kind = ArtifactKind.Diff } })
            Refuses<UnauthorizedAccessException>(() => broad.Read(owner, wrong, file), "different persisted " +
                (wrong.ProjectId != origin.ProjectId ? "project" : wrong.RoomId != origin.RoomId ? "room" : wrong.TurnId != origin.TurnId ? "turn" : "kind"));
        Refuses<UnauthorizedAccessException>(() => broad.Read(owner, origin, file with { Sha256 = other.Sha256 }), "swapped digest");
        Refuses<UnauthorizedAccessException>(() => store.Retire(reader, origin, other), "unapproved retirement");
        store.Retire(owner, origin, other);
        Refuses<UnauthorizedAccessException>(() => store.Read(owner, origin, other), "retired payload inaccessible");
        granted = false;
        Refuses<UnauthorizedAccessException>(() => store.Export(owner, origin, file), "revocation after prior approval");
        granted = true;
    }
    using (var db = new SqliteConnection(connection))
    {
        db.Open();
        var store = new ArtifactStore(db, Policy, clock);
        Check(store.Read(owner, origin, file).AsSpan().SequenceEqual("synthetic report"u8), "artifact survives restart");
        var provenance = store.Describe(owner, origin.ProjectId, origin.RoomId, file);
        Check(provenance.Origin == origin && provenance.PublishedBy == owner.ActorId && provenance.Reference == file,
            "exact reference resolves durable author and originating turn after restart");
        Refuses<UnauthorizedAccessException>(() => store.Describe(owner, origin.ProjectId, Guid.NewGuid(), file),
            "provenance hidden across rooms");
        Refuses<UnauthorizedAccessException>(() => store.Describe(new Caller(Guid.NewGuid()), origin.ProjectId, origin.RoomId, file),
            "provenance requires current read authorization");
        var corrupt = store.Publish(owner, origin, "original"u8, 2);
        using var tamper = db.CreateCommand();
        tamper.CommandText = "UPDATE artifacts SET content=$bytes WHERE id=$id";
        tamper.Parameters.AddWithValue("$bytes", "modified"u8.ToArray());
        tamper.Parameters.AddWithValue("$id", corrupt.ArtifactId.ToString("D"));
        tamper.ExecuteNonQuery();
        approval = corrupt;
        Refuses<InvalidDataException>(() => store.Export(owner, origin, corrupt), "modified content fails exact hash verification");
        clock.Now = clock.Now.AddDays(1);
        Refuses<UnauthorizedAccessException>(() => store.Read(owner, origin, file), "expiry at exact retention boundary");
        Check(store.SweepExpired() == 1 && store.SweepExpired() == 0, "expiry sweep retires bytes exactly once");
    }
    using (var foreign = new SqliteConnection("Data Source=:memory:"))
    {
        foreign.Open();
        using var cmd = foreign.CreateCommand();
        cmd.CommandText = "CREATE TABLE unrelated(value TEXT)";
        cmd.ExecuteNonQuery();
        Refuses<InvalidDataException>(() => new ArtifactStore(foreign, Policy), "foreign database refused");
    }
}
finally { directory.Delete(true); }

static void Check(bool value, string label)
{
    if (!value) throw new InvalidOperationException(label);
    Console.WriteLine("PASS " + label);
}
static void Refuses<T>(Action work, string label) where T : Exception
{
    try { work(); }
    catch (T) { Check(true, label); return; }
    throw new InvalidOperationException("Unexpectedly allowed " + label);
}
sealed class Clock : TimeProvider
{
    public DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => Now;
}
