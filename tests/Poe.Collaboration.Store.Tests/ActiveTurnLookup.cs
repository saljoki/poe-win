using System.Security.Cryptography;
using Poe.Collaboration.Store;
using Poe.Contracts;

internal static partial class Program
{
    static void VerifyActiveTurnLookup()
    {
        var dir = FixtureDirectory.Create();
        try
        {
            using var db = new SqliteRoomStore(dir.FullName);
            var room = FreshRunning(db);
            var request = Request(room);
            var digest = Convert.ToHexStringLower(SHA256.HashData(Wire.Encode(request)));
            Room? Find(long? version, Guid? turn = null, Guid? agent = null, string? sha = null, Guid? id = null) =>
                db.FindActiveTurnAsync(id ?? room.RoomId, version, turn ?? request.TurnId, agent ?? request.AgentId,
                    sha ?? digest, None).GetAwaiter().GetResult();
            bool Open() => db.HasOpenTurnAsync(None).GetAwaiter().GetResult();
            Check(Find(room.Version) == null, "read-only lookup cannot acquire an absent claim");
            Check(!Open(), "a store without a claim has no open turn");
            var claim = db.ClaimAsync(request, room.Version, None).Result;
            var version = claim.Room.Version;
            Check(claim.Disposition == ClaimDisposition.Acquired && Find(version)?.RoomId == room.RoomId,
                "an acquired uninterrupted turn matches its protected room and digest");
            Check(Find(room.Version) == null && Find(version + 1) == null, "an earlier or future room version cannot authorize a turn");
            Check(Find(null)?.Version == version && Find(null, sha: new string('0', 64)) == null && Find(null, agent: Guid.NewGuid()) == null &&
                Find(null, turn: Guid.NewGuid()) == null && Find(null, id: Guid.NewGuid()) == null, "a lookup without a version still needs the exact claim");
            Check(Find(version, sha: new string('0', 64)) == null && Find(version, agent: Guid.NewGuid()) == null &&
                Find(version, turn: Guid.NewGuid()) == null && Find(version, id: Guid.NewGuid()) == null,
                "every stored turn identity and digest must match independently");
            var paused = Append(db, claim.Room, "pause", new StateWrite(RoomState.Paused, RoomReasons.OperatorPause));
            Check(Find(paused.Version) == null && Find(null) == null, "lookup withholds a paused room even at its current version");
            Check(Open(), "a claim without an outcome is an open turn, also in a paused room");
            var resumed = Start(db, paused);
            Check(Find(resumed.Version) == null && Find(null) == null, "restarting a room cannot revive the interrupted original turn");
            // Separate the disposition predicate from room state and interruption through a fresh turn.
            _ = db.CompleteAsync(room.RoomId, request.TurnId, new(TurnStatus.Cancelled, null, null, null, []), null, None).Result;
            var running = db.GetAsync(room.RoomId, None).Result;
            var second = Request(running);
            _ = db.ClaimAsync(second, running.Version, None).Result;
            var completed = db.CompleteAsync(room.RoomId, second.TurnId, Success("done"), Answer(second, "done"), None).Result;
            var secondDigest = Convert.ToHexStringLower(SHA256.HashData(Wire.Encode(second)));
            Check(Find(completed.Version, turn: second.TurnId, sha: secondDigest) == null && Find(null, turn: second.TurnId, sha: secondDigest) == null,
                "a completed turn stays unavailable in a still-running room");
            Check(!Open(), "a completed turn is not an open one");
        }
        finally { dir.Delete(true); }
    }
}
