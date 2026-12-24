using System.Collections.Immutable;
using System.Text.Json;
using Poe.Contracts;

namespace Poe.Runtime.Remote;

// The host's enrolments and attempts. Every rule that decides whether work may start, or whether an answer still counts, is
// checked in the transaction that records it, so two callers or two workers cannot both win.
internal sealed class RemoteHostStore : IDisposable
{
    const int ApplicationId = 0x504F5248; // PORH
    internal const int MaxAgents = 8, MaxEnrollments = 256;

    const string Schema = """
        CREATE TABLE workers(worker TEXT NOT NULL, revision INTEGER NOT NULL CHECK(revision>=1), pin TEXT NOT NULL CHECK(length(pin)=64),
            agents TEXT NOT NULL, capabilities TEXT NOT NULL, enabled INTEGER NOT NULL CHECK(enabled IN (0,1)),
            revoked INTEGER NOT NULL CHECK(revoked IN (0,1)), CHECK(enabled=0 OR revoked=0), PRIMARY KEY(worker,revision)) STRICT;
        CREATE TRIGGER workers_revoked BEFORE UPDATE ON workers WHEN OLD.revoked=1 BEGIN SELECT RAISE(ABORT,'a revoked enrolment is final'); END;
        CREATE TRIGGER workers_fixed BEFORE UPDATE OF worker,revision,pin,agents,capabilities ON workers BEGIN SELECT RAISE(ABORT,'an enrolment revision is fixed'); END;
        CREATE TRIGGER workers_kept BEFORE DELETE ON workers BEGIN SELECT RAISE(ABORT,'enrolments are kept'); END;
        CREATE TABLE attempts(attempt TEXT PRIMARY KEY NOT NULL, worker TEXT NOT NULL, revision INTEGER NOT NULL, room TEXT NOT NULL, turn TEXT NOT NULL,
            agent TEXT NOT NULL, claim TEXT NOT NULL UNIQUE, request TEXT NOT NULL, grant_sha TEXT NOT NULL, grant_revision INTEGER NOT NULL,
            issued INTEGER NOT NULL, expires INTEGER NOT NULL, status INTEGER, code TEXT, settled INTEGER,
            CHECK((status IS NULL)=(settled IS NULL)), FOREIGN KEY(worker,revision) REFERENCES workers(worker,revision)) STRICT;
        CREATE INDEX attempts_turn ON attempts(room,turn);
        CREATE TRIGGER attempts_final BEFORE UPDATE ON attempts WHEN OLD.status IS NOT NULL BEGIN SELECT RAISE(ABORT,'a settled attempt is final'); END;

        """;

    // Only a worker's newest revision counts; an older one is history.
    const string Current = "revision=(SELECT max(revision) FROM workers AS newest WHERE newest.worker=workers.worker)";
    const string WorkerColumns = "worker,revision,pin,agents,capabilities,enabled,revoked";
    const string AttemptColumns = "attempt,worker,revision,room,turn,agent,claim,request,grant_revision,issued,expires,status,code";

    readonly RemoteDatabase database;
    readonly TimeProvider clock;

    RemoteHostStore(RemoteDatabase database, TimeProvider clock) { this.database = database; this.clock = clock; }

    // Opening settles what the last process left open. Nobody knows whether those workers finished, so each is Unknown.
    internal static RemoteHostStore Open(string path, TimeProvider clock, out ImmutableArray<RemoteAttempt> recovered)
    {
        var store = new RemoteHostStore(RemoteDatabase.Open(path, ApplicationId, Schema), clock);
        try { recovered = store.database.Write(q => store.Abandon(q, "status IS NULL", RemoteCodes.RecoveredUnknown)); }
        catch { store.Dispose(); throw; }
        return store;
    }

    long Now => clock.GetUtcNow().ToUnixTimeMilliseconds();

    ImmutableArray<RemoteAttempt> Abandon(RemoteDatabase.Rows q, string which, string code, params object?[] args)
    {
        var open = q.All($"SELECT {AttemptColumns} FROM attempts WHERE {which} AND status IS NULL ORDER BY rowid", args).Select(Attempt).ToList();
        foreach (var attempt in open)
            q.Execute("UPDATE attempts SET status=$1,code=$2,settled=$3 WHERE attempt=$4", (int)TurnStatus.Unknown, code, Now, attempt.AttemptId);
        return [.. open.Select(attempt => attempt with { Status = TurnStatus.Unknown, Code = code })];
    }

    // A new revision starts disabled. It replaces the worker's last one, so that one's open attempts end here too.
    internal WorkerEnrollment Enroll(Guid workerId, string pin, ImmutableArray<RemoteAgent> agents, ImmutableArray<Capability> capabilities)
    {
        if (workerId == Guid.Empty || !RemoteIdentity.IsSha256(pin) || !RemoteIdentity.TextOnly(capabilities) || agents.IsDefaultOrEmpty ||
            agents.Length > MaxAgents || agents.Any(a => a is null || a.AgentId == Guid.Empty || a.ProviderId == Guid.Empty ||
                string.IsNullOrWhiteSpace(a.ModelId) || a.ModelId.Length > 128) || agents.Select(a => a.AgentId).Distinct().Count() != agents.Length)
            throw new ContractException(ErrorCode.InvalidInput);
        return database.Write(q =>
        {
            // A certificate names one worker for good, and a revoked one is never trusted again under any revision.
            if (q.Number("SELECT count(*) FROM workers WHERE pin=$1 AND (worker<>$2 OR revoked=1)", pin, workerId) != 0)
                throw new ContractException(ErrorCode.Conflict);
            if (q.Number("SELECT count(*) FROM workers") >= MaxEnrollments) throw new ContractException(ErrorCode.TooLarge);
            long revision = q.Number("SELECT coalesce(max(revision),0)+1 FROM workers WHERE worker=$1", workerId);
            q.Execute($"INSERT INTO workers({WorkerColumns}) VALUES($1,$2,$3,$4,$5,0,0)", workerId, revision, pin,
                JsonSerializer.Serialize(agents), JsonSerializer.Serialize(capabilities));
            Abandon(q, "worker=$1", RemoteCodes.WorkerChanged, workerId);
            return new WorkerEnrollment(workerId, revision, pin, agents, capabilities, false, false);
        });
    }

    internal void SetEnabled(Guid workerId, bool enabled) => database.Write(q =>
    {
        var worker = Find(q, workerId) ?? throw new ContractException(ErrorCode.NotFound);
        if (worker.Revoked) throw new ContractException(ErrorCode.InvalidState);
        q.Execute("UPDATE workers SET enabled=$1 WHERE worker=$2 AND revision=$3", enabled ? 1 : 0, workerId, worker.Revision);
        if (!enabled) Abandon(q, "worker=$1", RemoteCodes.WorkerDisabled, workerId);
        return true;
    });

    // Revoking and settling the worker's open attempts are one commit. An answer that arrives later finds its attempt closed.
    internal void Revoke(Guid workerId) => database.Write(q =>
    {
        var worker = Find(q, workerId) ?? throw new ContractException(ErrorCode.NotFound);
        if (!worker.Revoked) q.Execute("UPDATE workers SET enabled=0,revoked=1 WHERE worker=$1 AND revision=$2", workerId, worker.Revision);
        Abandon(q, "worker=$1", RemoteCodes.WorkerRevoked, workerId);
        return true;
    });

    static WorkerEnrollment? Find(RemoteDatabase.Rows q, Guid workerId) =>
        q.All($"SELECT {WorkerColumns} FROM workers WHERE worker=$1 AND {Current}", workerId).Select(Worker).SingleOrDefault();

    internal WorkerEnrollment? Find(Guid workerId) => database.Write(q => Find(q, workerId));

    // The enabled, unrevoked enrolment that pins this certificate now, or null.
    internal WorkerEnrollment? FindLive(string pin) => database.Write(q =>
        q.All($"SELECT {WorkerColumns} FROM workers WHERE pin=$1 AND enabled=1 AND revoked=0 AND {Current}", pin).Select(Worker).SingleOrDefault());

    internal ImmutableArray<WorkerEnrollment> Workers() => database.Write(q =>
        q.All($"SELECT {WorkerColumns} FROM workers ORDER BY worker,revision").Select(Worker).ToImmutableArray());

    internal ImmutableArray<RemoteAttempt> Attempts() => database.Write(q =>
        q.All($"SELECT {AttemptColumns} FROM attempts ORDER BY rowid").Select(Attempt).ToImmutableArray());

    // Records one attempt before anything is sent. Returns null, or why it was refused with nothing recorded.
    internal string? Begin(RemoteGrant grant, string grantSha, long grantRevision, RemoteLimits limits) => database.Write(q =>
    {
        var worker = Find(q, grant.WorkerId);
        if (worker is null || worker.Revision != grant.EnrollmentRevision || worker.Revoked) return RemoteCodes.WorkerRevoked;
        if (!worker.Enabled) return RemoteCodes.WorkerDisabled;
        if (clock.GetUtcNow() >= grant.ExpiresUtc) return RemoteCodes.Deadline;
        if (q.Number("SELECT count(*) FROM attempts WHERE claim=$1", grant.ClaimToken) != 0) return RemoteCodes.ClaimUsed;
        // Only a confirmed stop leaves a turn free to run again, and then only under a new claim. After any other ending the
        // operator must ask for a new turn.
        if (q.Number("SELECT count(*) FROM attempts WHERE room=$1 AND turn=$2 AND status IS NOT $3", grant.RoomId, grant.TurnId, (int)TurnStatus.Cancelled) != 0)
            return RemoteCodes.TurnUsed;
        if (q.Number("SELECT count(*) FROM attempts WHERE status IS NULL") >= limits.MaxInFlight ||
            q.Number("SELECT count(*) FROM attempts WHERE status IS NULL AND worker=$1", grant.WorkerId) >= limits.MaxInFlightPerWorker)
            return RemoteCodes.Busy;
        long excess = q.Number("SELECT count(*) FROM attempts") - limits.MaxHistory + 1;
        if (excess > 0 && q.Execute("""
            DELETE FROM attempts WHERE rowid IN
                (SELECT rowid FROM attempts WHERE status IS NOT NULL AND expires<=$1 ORDER BY rowid LIMIT $2)
            """, Now, excess) < excess) return RemoteCodes.HistoryFull;
        q.Execute("""
            INSERT INTO attempts(attempt,worker,revision,room,turn,agent,claim,request,grant_sha,grant_revision,issued,expires)
            VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12)
            """, grant.AttemptId, grant.WorkerId, grant.EnrollmentRevision, grant.RoomId, grant.TurnId, grant.AgentId, grant.ClaimToken,
            grant.RequestSha256, grantSha, grantRevision, grant.IssuedUtc.ToUnixTimeMilliseconds(), grant.ExpiresUtc.ToUnixTimeMilliseconds());
        return null;
    });

    // Settles an open attempt and returns what the record says. First is false when something else, a revocation for example, had
    // already settled it. The caller publishes only a recorded Success, so whether an answer still counts is decided here, after the
    // host's own checks and the wait for the database. Time comes first, because a caller's token usually fires at the deadline too.
    // A turn that finished despite its cancel is spent, so it must not look like a confirmed stop.
    internal (bool First, TurnStatus Status, string? Code) Settle(RemoteGrant grant, string grantSha, TurnStatus status, string? code, CancellationToken cancellation) => database.Write(q =>
    {
        if (status == TurnStatus.Success && clock.GetUtcNow() >= grant.ExpiresUtc) (status, code) = (TurnStatus.TimedOut, RemoteCodes.Deadline);
        else if (status == TurnStatus.Success && cancellation.IsCancellationRequested) (status, code) = (TurnStatus.Failed, RemoteCodes.FinishedLate);
        if (q.Execute("UPDATE attempts SET status=$1,code=$2,settled=$3 WHERE attempt=$4 AND grant_sha=$5 AND status IS NULL",
            (int)status, code, Now, grant.AttemptId, grantSha) == 1) return (true, status, code);
        var recorded = q.All($"SELECT {AttemptColumns} FROM attempts WHERE attempt=$1", grant.AttemptId).Select(Attempt).SingleOrDefault();
        return (false, recorded?.Status ?? TurnStatus.Unknown, recorded?.Code);
    });

    static WorkerEnrollment Worker(object[] row) => new(Guid.Parse((string)row[0]), (long)row[1], (string)row[2],
        JsonSerializer.Deserialize<ImmutableArray<RemoteAgent>>((string)row[3]), JsonSerializer.Deserialize<ImmutableArray<Capability>>((string)row[4]),
        (long)row[5] == 1, (long)row[6] == 1);

    static RemoteAttempt Attempt(object[] row) => new(Guid.Parse((string)row[0]), Guid.Parse((string)row[1]), (long)row[2], Guid.Parse((string)row[3]),
        Guid.Parse((string)row[4]), Guid.Parse((string)row[5]), Guid.Parse((string)row[6]), (string)row[7], (long)row[8],
        DateTimeOffset.FromUnixTimeMilliseconds((long)row[9]), DateTimeOffset.FromUnixTimeMilliseconds((long)row[10]),
        row[11] is long status ? (TurnStatus)status : null, row[12] as string);

    public void Dispose() => database.Dispose();
}
