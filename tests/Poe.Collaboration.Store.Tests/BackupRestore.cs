using Microsoft.Data.Sqlite;
using Poe.Collaboration.Store;
using Poe.Contracts;

// Issue #75: the documented backup procedure (docs/collaboration/release.md and storage.md) is to stop the host and back
// up the entire private data directory; copying only an open WAL database can omit acknowledged writes. This restores
// such a backup into a clean private directory and verifies room state, event history and deduplication receipts.
// Retention duration and export policy are the owner's decision and are not exercised here.
internal static class BackupRestore
{
    internal static void Run(Func<IRoomStore, Room> freshRunning, Func<IRoomStore, Room, string, EventWrite[], (Room Room, MutationIdentity Mutation)> append,
        Func<Room, TurnRequest> request, Func<TurnRequest, string, MessageWrite> answer, Func<string, MessageWrite> text, Action<bool, string> check)
    {
        var source = FixtureDirectory.Create();
        var restored = FixtureDirectory.Create();
        try
        {
            Guid paused, cancelled, running;
            (Room Room, MutationIdentity Mutation, MessageWrite Message) posted;
            var before = new Dictionary<Guid, (string Room, byte[] Export)>();
            string inventory;
            using (var db = new SqliteRoomStore(source.FullName))
            {
                // One room in each resting state the host leaves behind: Paused, Cancelled and Running between turns.
                var a = freshRunning(db);
                paused = append(db, a, "pause", [new StateWrite(RoomState.Paused, RoomReasons.OperatorPause)]).Room.RoomId;
                var b = freshRunning(db);
                cancelled = append(db, b, "cancel", [new StateWrite(RoomState.Cancelled, RoomReasons.OperatorCancel)]).Room.RoomId;
                var c = freshRunning(db);
                var turn = request(c);
                c = db.ClaimAsync(turn, c.Version, default).Result.Room;
                var reply = answer(turn, "restored answer");
                c = db.CompleteAsync(c.RoomId, turn.TurnId, new(TurnStatus.Success, reply.Content, new(12, 3), null, []), reply, default).Result;
                var note = text("operator note before the backup");
                var after = append(db, c, "post", [note]);
                posted = (c, after.Mutation, note);
                running = c.RoomId;
                foreach (var id in new[] { paused, cancelled, running }) before[id] = Snapshot(db, id);
                inventory = Ids(db);
                // The lease makes a .NET or ordinary Windows copy of rooms.lock fail while the store is open. It is a hint only:
                // the database files themselves are not locked between operations, so this does not make a live copy safe.
                string lockPath = Path.Combine(source.FullName, "rooms.lock");
                bool refused = false;
                check(File.Exists(lockPath), "the open store holds rooms.lock in its data directory");
                try { File.Copy(lockPath, Path.Combine(source.FullName, "lock-copy")); }
                catch (IOException e) when (e is not FileNotFoundException) { refused = true; }
                check(refused, "copying rooms.lock while the store is open fails");
            }
            // The host is stopped: the store above is disposed. Back up the entire directory, then lose the original.
            check(!restored.EnumerateFileSystemInfos().Any(), "backup restore target starts empty");
            var files = source.GetFiles();
            foreach (var file in files) file.CopyTo(Path.Combine(restored.FullName, file.Name));
            source.Delete(true);
            check(files.Any(f => f.Name == "rooms.sqlite") && files.Any(f => f.Name == "rooms.lock") && !Directory.Exists(source.FullName),
                $"backup copies the whole stopped data directory ({string.Join(", ", files.Select(f => f.Name).Order())}) and the original is gone");

            using (var db = new SqliteRoomStore(restored.FullName))
            {
                check(db.RecoverIncompleteAsync(default).Result.IsEmpty, "restored store has no abandoned claim to recover");
                foreach (var (id, snapshot) in before)
                {
                    var now = Snapshot(db, id);
                    check(now.Room == snapshot.Room && now.Export.AsSpan().SequenceEqual(snapshot.Export),
                        $"restored {Decode(now.Room).State} room keeps its state, version and full event history byte for byte");
                }
                check(Ids(db) == inventory, "restored inventory lists the same rooms");
                // A deduplication receipt survives: replaying the original post returns its acknowledgement without an event.
                var replay = db.AppendAsync(posted.Room.RoomId, posted.Room.Version, posted.Mutation, [posted.Message], default).Result;
                check(replay.Version == posted.Room.Version + 1 && db.GetAsync(running, default).Result.Version == replay.Version,
                    "restored receipt replays the earlier post without a second event");
                // The restored database is live: the operator can act, and the next turn can be claimed.
                var room = db.GetAsync(running, default).Result;
                var turn = request(room);
                room = db.ClaimAsync(turn, room.Version, default).Result.Room;
                room = append(db, room, "pause", [new StateWrite(RoomState.Paused, RoomReasons.OperatorPause)]).Room;
                check(room.State == RoomState.Paused && room.Version == replay.Version + 2, "restored room accepts a new claim and an operator pause");
                var resumed = append(db, db.GetAsync(paused, default).Result, "start", [new StateWrite(RoomState.Running, RoomReasons.OperatorStart)]).Room;
                check(resumed.State == RoomState.Running, "restored paused room can be started again");
                check(db.GetAsync(cancelled, default).Result.State == RoomState.Cancelled, "restored cancelled room stays terminal");
            }
            using (var db = new SqliteRoomStore(restored.FullName))
                check(db.GetAsync(paused, default).Result.State == RoomState.Running && db.GetAsync(running, default).Result.State == RoomState.Paused,
                    "changes made after the restore survive another reopen");
        }
        finally
        {
            if (Directory.Exists(source.FullName)) source.Delete(true);
            restored.Delete(true);
        }
        WalSidecars(freshRunning, append, text, check);
    }

    // The documented procedure copies any -wal and -shm file too. Writes can sit only in the WAL when another connection
    // kept the store's last close from checkpointing (or after an unclean stop). A backup that includes the sidecars
    // restores them; one that leaves the WAL out loses those acknowledged writes.
    static void WalSidecars(Func<IRoomStore, Room> freshRunning, Func<IRoomStore, Room, string, EventWrite[], (Room Room, MutationIdentity Mutation)> append,
        Func<string, MessageWrite> text, Action<bool, string> check)
    {
        var source = FixtureDirectory.Create();
        var full = FixtureDirectory.Create();
        var partial = FixtureDirectory.Create();
        try
        {
            Guid id; (string Room, byte[] Export) before;
            using (var db = new SqliteRoomStore(source.FullName)) { }
            using (var held = new SqliteConnection($"Data Source={Path.Combine(source.FullName, "rooms.sqlite")};Pooling=False"))
            {
                held.Open();
                using (var read = held.CreateCommand()) { read.CommandText = "SELECT count(*) FROM sqlite_master"; read.ExecuteScalar(); }
                using (var db = new SqliteRoomStore(source.FullName))
                {
                    var room = freshRunning(db);
                    room = append(db, room, "post", [text("written while another connection holds the WAL")]).Room;
                    id = room.RoomId; before = Snapshot(db, id);
                }
                var files = source.GetFiles().Select(f => f.Name).ToHashSet();
                check(files.Contains("rooms.sqlite-wal") && new FileInfo(Path.Combine(source.FullName, "rooms.sqlite-wal")).Length > 0,
                    "a stopped store can leave acknowledged writes only in rooms.sqlite-wal");
                foreach (var file in source.GetFiles())
                {
                    file.CopyTo(Path.Combine(full.FullName, file.Name));
                    if (!file.Name.EndsWith("-wal", StringComparison.Ordinal) && !file.Name.EndsWith("-shm", StringComparison.Ordinal))
                        file.CopyTo(Path.Combine(partial.FullName, file.Name));
                }
            }
            using (var db = new SqliteRoomStore(full.FullName))
            {
                var now = Snapshot(db, id);
                check(now.Room == before.Room && now.Export.AsSpan().SequenceEqual(before.Export),
                    "a backup that includes -wal and -shm restores the writes held only in the WAL");
            }
            bool lost;
            using (var db = new SqliteRoomStore(partial.FullName))
            {
                try { var now = Snapshot(db, id); lost = now.Room != before.Room || !now.Export.AsSpan().SequenceEqual(before.Export); }
                catch (Exception e) when (e.GetBaseException() is ContractException { Code: ErrorCode.NotFound }) { lost = true; }
            }
            check(lost, "a backup that leaves out -wal loses those acknowledged writes");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var dir in new[] { source, full, partial }) if (Directory.Exists(dir.FullName)) dir.Delete(true);
        }
    }

    static (string Room, byte[] Export) Snapshot(IRoomStore db, Guid id)
    {
        using var export = new MemoryStream();
        ((SqliteRoomStore)db).ExportAsync(id, export, default).Wait();
        return (System.Text.Encoding.UTF8.GetString(Wire.Encode(db.GetAsync(id, default).Result)), export.ToArray());
    }
    static Room Decode(string room) => Wire.Decode<Room>(System.Text.Encoding.UTF8.GetBytes(room));
    static string Ids(IRoomStore db) => string.Join(",", db.ListAsync(null, RoomApi.MaxPageSize, default).Result.Items.Select(r => r.RoomId).Order());
}
