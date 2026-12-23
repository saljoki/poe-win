using System.Collections.Immutable;
using Poe.Contracts;

namespace Poe.Runtime.Remote;

// The worker's own record of what it has run. The host's fencing is not enough on its own: a host restored from a backup
// would offer old work again, and only this record stops it running twice.
internal sealed class RemoteWorkerStore : IDisposable
{
    const int ApplicationId = 0x504F5257; // PORW

    // floor is the latest expiry of any run removed from history. A grant that ends at or before it is refused whatever the
    // clock says, so removing a record never makes its grant usable again.
    const string Schema = """
        CREATE TABLE meta(singleton INTEGER PRIMARY KEY CHECK(singleton=1), floor INTEGER NOT NULL) STRICT;
        INSERT INTO meta VALUES(1,0);
        CREATE TABLE runs(attempt TEXT PRIMARY KEY NOT NULL, claim TEXT NOT NULL UNIQUE, room TEXT NOT NULL, turn TEXT NOT NULL, grant_sha TEXT NOT NULL,
            expires INTEGER NOT NULL, status INTEGER, code TEXT) STRICT;
        CREATE INDEX runs_turn ON runs(room,turn);
        CREATE TRIGGER runs_final BEFORE UPDATE ON runs WHEN OLD.status IS NOT NULL BEGIN SELECT RAISE(ABORT,'an ended run is final'); END;
        CREATE TRIGGER runs_open_kept BEFORE DELETE ON runs WHEN OLD.status IS NULL BEGIN SELECT RAISE(ABORT,'an open run is kept'); END;

        """;

    const string Columns = "attempt,room,turn,expires,status,code";
    readonly RemoteDatabase database;
    readonly TimeProvider clock;

    RemoteWorkerStore(RemoteDatabase database, TimeProvider clock) { this.database = database; this.clock = clock; }

    internal static RemoteWorkerStore Open(string path, TimeProvider clock, out ImmutableArray<RemoteRun> recovered)
    {
        var store = new RemoteWorkerStore(RemoteDatabase.Open(path, ApplicationId, Schema), clock);
        try
        {
            recovered = store.database.Write(q =>
            {
                var open = q.All($"SELECT {Columns} FROM runs WHERE status IS NULL ORDER BY rowid").Select(Run).ToList();
                foreach (var run in open)
                    q.Execute("UPDATE runs SET status=$1,code=$2 WHERE attempt=$3", (int)TurnStatus.Unknown, RemoteCodes.RecoveredUnknown, run.AttemptId);
                return open.Select(run => run with { Status = TurnStatus.Unknown, Code = RemoteCodes.RecoveredUnknown }).ToImmutableArray();
            });
        }
        catch { store.Dispose(); throw; }
        return store;
    }

    internal ImmutableArray<RemoteRun> Runs() => database.Write(q => q.All($"SELECT {Columns} FROM runs ORDER BY rowid").Select(Run).ToImmutableArray());

    // refusal is what the other checks found, or null. A replay outranks it: every other code tells the host that nothing
    // started, which would be untrue of a grant that has already run. Returns null once the run is recorded.
    internal string? Begin(RemoteGrant grant, string grantSha, string? refusal, RemoteLimits limits) => database.Write(q =>
    {
        if (q.Number("SELECT count(*) FROM runs WHERE attempt=$1 OR claim=$2 OR (room=$3 AND turn=$4 AND status IS NOT $5)",
            grant.AttemptId, grant.ClaimToken, grant.RoomId, grant.TurnId, (int)TurnStatus.Cancelled) != 0) return RemoteCodes.GrantReplayed;
        if (refusal is not null) return refusal;
        long expires = grant.ExpiresUtc.ToUnixTimeMilliseconds();
        if (expires <= q.Number("SELECT floor FROM meta")) return RemoteCodes.GrantExpired;
        long excess = q.Number("SELECT count(*) FROM runs") - limits.MaxHistory + 1;
        if (excess > 0)
        {
            var old = q.All("SELECT rowid,expires FROM runs WHERE status IS NOT NULL AND expires<=$1 ORDER BY expires LIMIT $2",
                clock.GetUtcNow().ToUnixTimeMilliseconds(), excess);
            if (old.Count < excess) return RemoteCodes.HistoryFull;
            q.Execute("UPDATE meta SET floor=max(floor,$1)", old.Max(row => (long)row[1]));
            foreach (var row in old) q.Execute("DELETE FROM runs WHERE rowid=$1", row[0]);
        }
        q.Execute("INSERT INTO runs(attempt,claim,room,turn,grant_sha,expires) VALUES($1,$2,$3,$4,$5,$6)",
            grant.AttemptId, grant.ClaimToken, grant.RoomId, grant.TurnId, grantSha, expires);
        return null;
    });

    internal void Finish(Guid attemptId, TurnStatus status, string? code) => database.Write(q =>
        q.Execute("UPDATE runs SET status=$1,code=$2 WHERE attempt=$3 AND status IS NULL", (int)status, code, attemptId) == 1
            ? true : throw new ContractException(ErrorCode.InvalidState));

    static RemoteRun Run(object[] row) => new(Guid.Parse((string)row[0]), Guid.Parse((string)row[1]), Guid.Parse((string)row[2]),
        DateTimeOffset.FromUnixTimeMilliseconds((long)row[3]), row[4] is long status ? (TurnStatus)status : null, row[5] as string);

    public void Dispose() => database.Dispose();
}
