using System.Collections.Immutable;
using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Poe.GitHub.Identity;

// Actor is the caller, Agent the agent concerned; Target is a checked reference such as "pr:12". No free text, no secret.
public sealed record AuditRecord(long Sequence, DateTimeOffset AtUtc, Guid? ActorId, Guid? AgentId, string Action, string? OperationId, string? Target, string Code);

internal sealed record StoredOperation(string Id, Guid AssignmentId, Guid AgentId, OperationKind Kind, int? Number, string? Branch, string? BaseBranch,
    string? HeadSha, ReviewVerdict? Verdict, OperationState State, string Code, long? GitHubId, int? ResultNumber, HeadCheck Head,
    DateTimeOffset FirstUtc, DateTimeOffset SentUtc);

internal sealed record BotAccount(Guid Agent, string Login, long Repository);
internal sealed record PullEvidence(int Number, long? AuthorId, DateTimeOffset CreatedUtc, DateTimeOffset? MergedUtc);
internal sealed record ReviewEvidence(long Id, int Number, long? AuthorId, string Verdict, string? Commit, DateTimeOffset SubmittedUtc);

// Durable enrolments, assignments, operations, evidence and audit. An operation is written here before its request leaves
// and settled after, each in its own committed transaction, so a crash leaves either nothing (nothing was sent), an intent
// (the result is unknown) or a result. Nothing in it is a credential: public keys, ids, digests and codes only.
internal sealed class IdentityStore : IDisposable
{
    const string Schema = "1", Owner = "poe-github-identity";
    internal const int ApplicationId = 0x506F6547;      // 'PoeG'
    // Line endings are fixed because SQLite keeps the text as written: a store made by a build from a Windows checkout has to
    // match one made by a build from a Linux checkout.
    static readonly string Ddl = """
        CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL) WITHOUT ROWID;
        CREATE TABLE claims(kind TEXT NOT NULL, value TEXT NOT NULL, agent_id TEXT NOT NULL, PRIMARY KEY(kind, value)) WITHOUT ROWID;
        CREATE TABLE enrolments(
            agent_id TEXT NOT NULL, revision INTEGER NOT NULL CHECK(revision >= 1), app_id INTEGER NOT NULL, client_id TEXT NOT NULL,
            installation_id INTEGER NOT NULL, bot_user_id INTEGER NOT NULL, bot_login TEXT NOT NULL, repository_id INTEGER NOT NULL,
            repository TEXT NOT NULL, ceiling TEXT NOT NULL, roles INTEGER NOT NULL CHECK(roles IN (1,2,3)), public_key TEXT NOT NULL,
            enrolled_by TEXT NOT NULL, enrolled_utc TEXT NOT NULL, revoked_utc TEXT, PRIMARY KEY(agent_id, revision)) WITHOUT ROWID;
        CREATE TABLE assignments(
            assignment_id TEXT PRIMARY KEY, agent_id TEXT NOT NULL, revision INTEGER NOT NULL, role INTEGER NOT NULL CHECK(role IN (1,2)),
            repository_id INTEGER NOT NULL, repository TEXT NOT NULL, issue INTEGER, branch TEXT, base_branch TEXT, pull INTEGER,
            plan_digest TEXT NOT NULL, max_writes INTEGER NOT NULL, expires_utc TEXT NOT NULL, digest TEXT NOT NULL,
            approval_id TEXT NOT NULL UNIQUE, approved_by TEXT NOT NULL, approved_utc TEXT NOT NULL, withdrawn_utc TEXT) WITHOUT ROWID;
        CREATE TABLE operations(
            operation_id TEXT PRIMARY KEY, assignment_id TEXT NOT NULL REFERENCES assignments(assignment_id), agent_id TEXT NOT NULL,
            kind INTEGER NOT NULL CHECK(kind IN (1,2,3,4,5)), slot TEXT NOT NULL, number INTEGER, branch TEXT, base_branch TEXT, head_sha TEXT,
            verdict INTEGER, state INTEGER NOT NULL CHECK(state IN (1,2,3,4,5,6)), code TEXT NOT NULL, github_id INTEGER, result_number INTEGER,
            head_check INTEGER NOT NULL DEFAULT 0, attempts INTEGER NOT NULL DEFAULT 1, first_utc TEXT NOT NULL, sent_utc TEXT NOT NULL,
            settled_utc TEXT, cleared_utc TEXT) WITHOUT ROWID;
        CREATE UNIQUE INDEX operation_slot ON operations(assignment_id, slot) WHERE state <> 3 AND state <> 5;
        CREATE UNIQUE INDEX review_once ON operations(agent_id, number, head_sha) WHERE kind = 5 AND state <> 3 AND state <> 5;
        CREATE TABLE pull_evidence(
            repository_id INTEGER NOT NULL, number INTEGER NOT NULL, author_id INTEGER, created_utc TEXT NOT NULL, merged_utc TEXT,
            observed_utc TEXT NOT NULL, PRIMARY KEY(repository_id, number)) WITHOUT ROWID;
        CREATE TABLE review_evidence(
            repository_id INTEGER NOT NULL, review_id INTEGER NOT NULL, number INTEGER NOT NULL, author_id INTEGER, verdict TEXT NOT NULL,
            commit_sha TEXT, submitted_utc TEXT NOT NULL, observed_utc TEXT NOT NULL, PRIMARY KEY(repository_id, review_id)) WITHOUT ROWID;
        CREATE TABLE audit(
            seq INTEGER PRIMARY KEY AUTOINCREMENT, at_utc TEXT NOT NULL, actor_id TEXT, agent_id TEXT, action TEXT NOT NULL,
            operation_id TEXT, target TEXT, code TEXT NOT NULL);
        CREATE TRIGGER audit_append_only_u BEFORE UPDATE ON audit BEGIN SELECT RAISE(ABORT,'audit is append-only'); END;
        CREATE TRIGGER audit_append_only_d BEFORE DELETE ON audit BEGIN SELECT RAISE(ABORT,'audit is append-only'); END;
        CREATE TRIGGER claim_final_u BEFORE UPDATE ON claims BEGIN SELECT RAISE(ABORT,'a claim is final'); END;
        CREATE TRIGGER claim_final_d BEFORE DELETE ON claims BEGIN SELECT RAISE(ABORT,'a claim is final'); END;
        CREATE TRIGGER enrolment_fixed BEFORE UPDATE OF agent_id, revision, app_id, client_id, installation_id, bot_user_id, bot_login,
            repository_id, repository, ceiling, roles, public_key, enrolled_by, enrolled_utc ON enrolments
            BEGIN SELECT RAISE(ABORT,'an enrolment revision is fixed'); END;
        CREATE TRIGGER enrolment_kept BEFORE DELETE ON enrolments BEGIN SELECT RAISE(ABORT,'an enrolment is kept'); END;
        CREATE TRIGGER revocation_final BEFORE UPDATE OF revoked_utc ON enrolments WHEN OLD.revoked_utc IS NOT NULL
            BEGIN SELECT RAISE(ABORT,'a revocation is final'); END;
        CREATE TRIGGER withdrawal_final BEFORE UPDATE OF withdrawn_utc ON assignments WHEN OLD.withdrawn_utc IS NOT NULL
            BEGIN SELECT RAISE(ABORT,'a withdrawal is final'); END;
        CREATE TRIGGER assignment_kept BEFORE DELETE ON assignments BEGIN SELECT RAISE(ABORT,'an assignment is kept'); END;
        CREATE TRIGGER operation_final BEFORE UPDATE OF state, github_id, result_number ON operations WHEN OLD.state IN (2,3,6)
            BEGIN SELECT RAISE(ABORT,'a settled operation is final'); END;
        CREATE TRIGGER operation_kept BEFORE DELETE ON operations BEGIN SELECT RAISE(ABORT,'an operation is kept'); END;

        """.ReplaceLineEndings("\n");

    readonly SqliteConnection connection;
    readonly FileStream ownerLock;
    readonly object gate = new();

    IdentityStore(SqliteConnection connection, FileStream ownerLock) { this.connection = connection; this.ownerLock = ownerLock; }

    // One broker per store. The lock file goes with the process, so an intent found on opening belongs to a broker that is
    // gone and nothing is still sending it.
    public static IdentityStore Open(string path, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) throw new ArgumentException("Supply a full path for the identity store.");
        FileStream ownerLock;
        try { ownerLock = new(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) when (File.Exists(path + ".lock")) { throw new InvalidOperationException(Codes.StoreInUse); }
        try
        {
            var address = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false };
            var connection = new SqliteConnection(address.ToString());
            try
            {
                connection.Open();
                // Whose file it is first, before any write or journal change.
                bool unclaimed = Unclaimed(connection);
                Run(connection, null, "PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL; PRAGMA foreign_keys=ON;");
                if (unclaimed)
                {
                    using var tx = connection.BeginTransaction(deferred: false);
                    Run(connection, tx, Ddl + $"""
                        INSERT INTO meta(key, value) VALUES ('schema', '{Schema}'), ('owner', '{Owner}');
                        PRAGMA application_id={ApplicationId};
                        PRAGMA user_version={Schema};
                        """);
                    tx.Commit();
                }
                var store = new IdentityStore(connection, ownerLock);
                store.Interrupted(now);
                return store;
            }
            catch { connection.Dispose(); throw; }
        }
        catch { ownerLock.Dispose(); throw; }
    }

    // As in the tool receipt store: a file with nothing in it at all, or exactly this store. Anything else is left alone.
    static bool Unclaimed(SqliteConnection connection)
    {
        long Number(string sql) => Convert.ToInt64(Scalar(connection, null, sql));
        string? Meta(string key) => Scalar(connection, null, "SELECT value FROM meta WHERE key = $key", ("$key", key)) as string;
        long applicationId = Number("PRAGMA application_id"), version = Number("PRAGMA user_version");
        bool empty = Number("SELECT count(*) FROM sqlite_master") == 0;
        bool ours = empty ? applicationId == 0 && version == 0
            : applicationId == ApplicationId && Digest.Text(version) == Schema && Objects(connection).SequenceEqual(Expected.Value) &&
              Meta("owner") == Owner && Meta("schema") == Schema;
        return ours ? empty : throw new InvalidDataException("Not a GitHub identity store.");
    }

    static readonly Lazy<string[]> Expected = new(() =>
    {
        using var memory = new SqliteConnection("Data Source=:memory:");
        memory.Open();
        Run(memory, null, Ddl);
        return Objects(memory);
    });

    static string[] Objects(SqliteConnection connection)
    {
        using var list = Command(connection, null, """
            SELECT type || ':' || name || ':' || tbl_name || ':' || coalesce(sql, '') FROM sqlite_master
            WHERE name NOT LIKE 'sqlite\_%' ESCAPE '\' ORDER BY type, name
            """);
        using var reader = list.ExecuteReader();
        var objects = new List<string>();
        while (reader.Read()) objects.Add(reader.GetString(0));
        return [.. objects];
    }

    void Interrupted(DateTimeOffset now) => Write(tx =>
    {
        Run(connection, tx, """
            INSERT INTO audit(at_utc, agent_id, action, operation_id, code)
            SELECT $now, agent_id, 'recover', operation_id, $code FROM operations WHERE state = 1
            """, ("$now", Stamp(now)), ("$code", Codes.OperationInterrupted));
        Run(connection, tx, "UPDATE operations SET state = 4, code = $code WHERE state = 1", ("$code", Codes.OperationInterrupted));
    });

    // ---- Enrolment ----

    public void Enrol(Enrolment e, Guid owner, DateTimeOffset now) => Write(tx =>
    {
        var current = Current(e.AgentId, tx);
        if (e.Revision != (current?.Enrolment.Revision ?? 0) + 1) throw new Refusal(Codes.RevisionStale);
        // An agent is one app for good, so what GitHub shows under that app always means this agent.
        if (current?.Enrolment is { } old && (old.AppId, old.ClientId, old.BotUserId, old.RepositoryId) != (e.AppId, e.ClientId, e.BotUserId, e.RepositoryId))
            throw new Refusal(Codes.EnrolmentImmutable);
        // Claims outlive revocation and later revisions: nothing one agent has ever used passes to another.
        Claim(tx, "app", Digest.Text(e.AppId), e.AgentId, Codes.AppTaken);
        Claim(tx, "client", e.ClientId, e.AgentId, Codes.AppTaken);
        Claim(tx, "installation", Digest.Text(e.InstallationId), e.AgentId, Codes.InstallationTaken);
        Claim(tx, "bot", Digest.Text(e.BotUserId), e.AgentId, Codes.BotTaken);
        Claim(tx, "login", e.BotLogin, e.AgentId, Codes.BotTaken);
        Claim(tx, "key", e.KeyFingerprint, e.AgentId, Codes.KeyTaken);
        Run(connection, tx, """
            INSERT INTO enrolments(agent_id, revision, app_id, client_id, installation_id, bot_user_id, bot_login, repository_id, repository,
                ceiling, roles, public_key, enrolled_by, enrolled_utc)
            VALUES ($agent, $revision, $app, $client, $installation, $bot, $login, $repo, $name, $ceiling, $roles, $key, $by, $now)
            """, ("$agent", Id(e.AgentId)), ("$revision", e.Revision), ("$app", e.AppId), ("$client", e.ClientId),
            ("$installation", e.InstallationId), ("$bot", e.BotUserId), ("$login", e.BotLogin), ("$repo", e.RepositoryId), ("$name", e.Repository),
            ("$ceiling", e.Ceiling.ToString()), ("$roles", (int)e.Roles), ("$key", e.PublicKey), ("$by", Id(owner)), ("$now", Stamp(now)));
        Audit(tx, owner, e.AgentId, "enrol", null, "revision:" + Digest.Text(e.Revision), Codes.Ok, now);
    });

    void Claim(SqliteTransaction tx, string kind, string value, Guid agent, string code)
    {
        Run(connection, tx, "INSERT OR IGNORE INTO claims(kind, value, agent_id) VALUES ($kind, $value, $agent)",
            ("$kind", kind), ("$value", value), ("$agent", Id(agent)));
        var holder = Scalar(connection, tx, "SELECT agent_id FROM claims WHERE kind = $kind AND value = $value", ("$kind", kind), ("$value", value));
        if (holder as string != Id(agent)) throw new Refusal(code);
    }

    public void Revoke(Guid agent, Guid owner, DateTimeOffset now) => Write(tx =>
    {
        if (Current(agent, tx) is not { } current) throw new Refusal(Codes.UnknownAgent);
        if (current.Revoked) throw new Refusal(Codes.Revoked);
        Run(connection, tx, "UPDATE enrolments SET revoked_utc = $now WHERE agent_id = $agent AND revision = $revision",
            ("$now", Stamp(now)), ("$agent", Id(agent)), ("$revision", current.Enrolment.Revision));
        Audit(tx, owner, agent, "revoke", null, "revision:" + Digest.Text(current.Enrolment.Revision), Codes.Ok, now);
    });

    public (Enrolment Enrolment, bool Revoked)? Current(Guid agent) { lock (gate) return Current(agent, null); }
    public bool IsCurrent(Enrolment e) { lock (gate) return IsCurrent(e.AgentId, e.Revision, null); }
    bool IsCurrent(Guid agent, long revision, SqliteTransaction? tx) => Current(agent, tx) is { Revoked: false } current && current.Enrolment.Revision == revision;

    (Enrolment Enrolment, bool Revoked)? Current(Guid agent, SqliteTransaction? tx)
    {
        using var query = Command(connection, tx, """
            SELECT revision, app_id, client_id, installation_id, bot_user_id, bot_login, repository_id, repository, ceiling, roles, public_key,
                revoked_utc
            FROM enrolments WHERE agent_id = $agent ORDER BY revision DESC LIMIT 1
            """, ("$agent", Id(agent)));
        using var r = query.ExecuteReader();
        if (!r.Read()) return null;
        if (!PermissionSet.TryParse(r.GetString(8), out var ceiling)) throw new InvalidDataException("Damaged identity store.");
        var enrolment = new Enrolment(agent, r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.GetInt64(3), r.GetInt64(4), r.GetString(5), r.GetInt64(6),
            r.GetString(7), ceiling!, (AgentRoles)r.GetInt32(9), r.GetString(10));
        return (enrolment, Revoked: !r.IsDBNull(11));
    }

    // Every agent that has ever held each bot account, revoked ones included: what they did stays theirs.
    public Dictionary<long, BotAccount> Bots()
    {
        lock (gate)
        {
            using var query = Command(connection, null, "SELECT bot_user_id, agent_id, bot_login, repository_id FROM enrolments ORDER BY revision");
            using var r = query.ExecuteReader();
            var bots = new Dictionary<long, BotAccount>();
            while (r.Read()) bots[r.GetInt64(0)] = new(Guid.Parse(r.GetString(1)), r.GetString(2), r.GetInt64(3));
            return bots;
        }
    }

    // ---- Assignments ----

    // Kept with it is when the owner decided, which can be up to an hour before it arrives here. The audit has the arrival.
    public void Assign(Assignment a, AssignmentApproval approval, Guid owner, DateTimeOffset now) => Write(tx =>
    {
        if (Current(a.AgentId, tx) is not { } agent) throw new Refusal(Codes.UnknownAgent);
        if (agent.Revoked) throw new Refusal(Codes.Revoked);
        if (agent.Enrolment.Revision != a.EnrolmentRevision) throw new Refusal(Codes.AssignmentSuperseded);
        if (agent.Enrolment.RepositoryId != a.RepositoryId || agent.Enrolment.Repository != a.Repository) throw new Refusal(Codes.WrongRepository);
        if (!agent.Enrolment.Roles.HasFlag(a.Role)) throw new Refusal(Codes.WrongRole);
        if (Exists(tx, "SELECT 1 FROM assignments WHERE approval_id = $id", ("$id", Id(approval.ApprovalId)))) throw new Refusal(Codes.ApprovalReplayed);
        if (Exists(tx, "SELECT 1 FROM assignments WHERE assignment_id = $id", ("$id", Id(a.AssignmentId)))) throw new Refusal(Codes.AssignmentDuplicate);
        // Two agents building the same branch would each publish the other's work as their own.
        if (a.Branch is not null && Exists(tx, """
                SELECT 1 FROM assignments
                WHERE repository_id = $repo AND branch = $branch AND agent_id <> $agent AND withdrawn_utc IS NULL AND expires_utc > $now
                """, ("$repo", a.RepositoryId), ("$branch", a.Branch), ("$agent", Id(a.AgentId)), ("$now", Stamp(now)))) throw new Refusal(Codes.BranchTaken);
        Run(connection, tx, """
            INSERT INTO assignments(assignment_id, agent_id, revision, role, repository_id, repository, issue, branch, base_branch, pull,
                plan_digest, max_writes, expires_utc, digest, approval_id, approved_by, approved_utc)
            VALUES ($id, $agent, $revision, $role, $repo, $name, $issue, $branch, $base, $pull,
                $plan, $writes, $expires, $digest, $approval, $by, $approved)
            """, ("$id", Id(a.AssignmentId)), ("$agent", Id(a.AgentId)), ("$revision", a.EnrolmentRevision), ("$role", (int)a.Role),
            ("$repo", a.RepositoryId), ("$name", a.Repository), ("$issue", a.Issue), ("$branch", a.Branch), ("$base", a.BaseBranch),
            ("$pull", a.PullRequest), ("$plan", a.PlanDigest), ("$writes", a.MaxWrites), ("$expires", Stamp(a.ExpiresUtc)),
            ("$digest", a.Digest), ("$approval", Id(approval.ApprovalId)), ("$by", Id(owner)), ("$approved", Stamp(approval.ApprovedUtc)));
        Audit(tx, owner, a.AgentId, "assign", null, "assignment:" + Id(a.AssignmentId), Codes.Ok, now);
    });

    public void Withdraw(Guid assignment, Guid owner, DateTimeOffset now) => Write(tx =>
    {
        if (Find(assignment, tx) is not { } found) throw new Refusal(Codes.AssignmentUnknown);
        if (found.Withdrawn) throw new Refusal(Codes.AssignmentWithdrawn);
        Run(connection, tx, "UPDATE assignments SET withdrawn_utc = $now WHERE assignment_id = $id",
            ("$now", Stamp(now)), ("$id", Id(assignment)));
        Audit(tx, owner, found.Assignment.AgentId, "withdraw", null, "assignment:" + Id(assignment), Codes.Ok, now);
    });

    public (Assignment Assignment, bool Withdrawn)? Find(Guid assignment) { lock (gate) return Find(assignment, null); }

    (Assignment Assignment, bool Withdrawn)? Find(Guid assignment, SqliteTransaction? tx)
    {
        using var query = Command(connection, tx, """
            SELECT agent_id, revision, role, repository_id, repository, issue, branch, base_branch, pull, plan_digest, max_writes, expires_utc,
                digest, withdrawn_utc
            FROM assignments WHERE assignment_id = $id
            """, ("$id", Id(assignment)));
        using var r = query.ExecuteReader();
        if (!r.Read()) return null;
        var found = new Assignment(assignment, Guid.Parse(r.GetString(0)), r.GetInt64(1), (AgentRoles)r.GetInt32(2), r.GetInt64(3), r.GetString(4),
            Int(r, 5), String(r, 6), String(r, 7), Int(r, 8), r.GetString(9), r.GetInt32(10), Time(r.GetString(11)));
        // The row has to be what the owner approved, field for field.
        if (found.Digest != r.GetString(12)) throw new InvalidDataException("Damaged identity store.");
        return (found, Withdrawn: !r.IsDBNull(13));
    }

    // Everything the owner ever gave this agent to build, by branch or by number. An assignment counts however it ended, and
    // none is ever removed or changed, so the same count means the same history.
    public List<(int? Issue, int? Pull, string? Branch)> Builds(Guid agent) { lock (gate) return Builds(agent, null); }
    List<(int? Issue, int? Pull, string? Branch)> Builds(Guid agent, SqliteTransaction? tx)
    {
        using var query = Command(connection, tx, "SELECT issue, pull, branch FROM assignments WHERE agent_id = $agent AND role = $builder",
            ("$agent", Id(agent)), ("$builder", (int)AgentRoles.Builder));
        using var r = query.ExecuteReader();
        var builds = new List<(int?, int?, string?)>();
        while (r.Read()) builds.Add((Int(r, 0), Int(r, 1), String(r, 2)));
        return builds;
    }

    // ---- Operations ----

    // The last check and the intent are one transaction. After it commits the request may leave; before it, nothing has.
    public void Begin(string id, Assignment a, Operation op, int? builds, DateTimeOffset now) => Write(tx =>
    {
        Live(a.AssignmentId, a.AgentId, now, tx);
        Free(a, op, tx);
        // The owner may have given the agent more to build while GitHub was asked. Asking again takes that into account.
        if (op.Kind == OperationKind.Review && Builds(a.AgentId, tx).Count != builds) throw new Refusal(Codes.BuiltChanged);
        if (Exists(tx, "SELECT 1 WHERE (SELECT count(*) FROM operations WHERE assignment_id = $a AND state NOT IN (3,5)) >= $limit",
                ("$a", Id(a.AssignmentId)), ("$limit", a.MaxWrites))) throw new Refusal(Codes.AssignmentSpent);
        Run(connection, tx, """
            INSERT INTO operations(operation_id, assignment_id, agent_id, kind, slot, number, branch, base_branch, head_sha, verdict, state,
                code, first_utc, sent_utc)
            VALUES ($id, $a, $agent, $kind, $slot, $number, $branch, $base, $head, $verdict, 1, $code, $now, $now)
            ON CONFLICT(operation_id) DO UPDATE SET state = 1, code = $code, sent_utc = $now, settled_utc = NULL, attempts = attempts + 1
            """, ("$id", id), ("$a", Id(a.AssignmentId)), ("$agent", Id(a.AgentId)), ("$kind", (int)op.Kind), ("$slot", op.Slot),
            ("$number", op.Number), ("$branch", op.Branch), ("$base", op.BaseBranch), ("$head", op.HeadSha), ("$verdict", (int?)op.Verdict),
            ("$code", Codes.OperationIntent), ("$now", Stamp(now)));
        Audit(tx, a.AgentId, a.AgentId, Operation.Action(op.Kind), id, Target(op.Number, op.Branch, op.Kind), Codes.OperationIntent, now);
    });

    // Whether something already has the place this write would take. Within an assignment that is any earlier attempt that may
    // have worked. Across an agent's assignments it is one whose result is not known, or is not what was asked and the owner
    // has not cleared it, since another assignment does not make it safe to send again. One that is known to have worked may
    // be repeated, but only under an assignment the owner approved after that. A review of the same head may not: an agent
    // gives one verdict on a commit.
    public void Free(Assignment a, Operation op) { lock (gate) Free(a, op, null); }
    void Free(Assignment a, Operation op, SqliteTransaction? tx)
    {
        if (Exists(tx, $"""
                SELECT 1 FROM operations WHERE state NOT IN (3,5) AND (assignment_id = $a AND slot = $slot OR
                    {Same} AND (state IN (1,4) OR state = 6 AND cleared_utc IS NULL OR kind = 5 OR
                        state = 2 AND settled_utc >= (SELECT approved_utc FROM assignments WHERE assignment_id = $a)))
                """, [("$a", Id(a.AssignmentId)), .. SameAs(a.AgentId, op)])) throw new Refusal(Codes.OperationConflict);
    }

    // The same thing done by the same agent, under any assignment. An agent has one repository for good.
    const string Same = "agent_id = $agent AND slot = $slot AND number IS $number AND branch IS $branch";
    static (string, object?)[] SameAs(Guid agent, Operation op) =>
        [("$agent", Id(agent)), ("$slot", op.Slot), ("$number", op.Number), ("$branch", op.Branch)];

    // Everything that must hold for a write, from the store alone: the enrolment, then the assignment.
    public void Live(Guid assignment, Guid agent, DateTimeOffset now) { lock (gate) Live(assignment, agent, now, null); }
    void Live(Guid assignment, Guid agent, DateTimeOffset now, SqliteTransaction? tx)
    {
        if (Find(assignment, tx) is not { } found) throw new Refusal(Codes.AssignmentUnknown);
        if (found.Assignment.AgentId != agent) throw new Refusal(Codes.WrongAgent);
        if (Current(agent, tx) is not { Revoked: false } current) throw new Refusal(Codes.Revoked);
        if (current.Enrolment.Revision != found.Assignment.EnrolmentRevision) throw new Refusal(Codes.AssignmentSuperseded);
        if (found.Withdrawn) throw new Refusal(Codes.AssignmentWithdrawn);
        if (found.Assignment.ExpiresUtc <= now) throw new Refusal(Codes.AssignmentExpired);
    }

    public StoredOperation Settle(string id, OperationState state, string code, DateTimeOffset now, long? gitHubId = null, int? number = null,
        HeadCheck head = HeadCheck.None) => Write(tx =>
    {
        Run(connection, tx, """
            UPDATE operations SET state = $state, code = $code, github_id = $github, result_number = $number, head_check = $head, settled_utc = $now
            WHERE operation_id = $id
            """, ("$state", (int)state), ("$code", code), ("$github", gitHubId), ("$number", number), ("$head", (int)head), ("$now", Stamp(now)), ("$id", id));
        var settled = Get(id, tx) ?? throw new InvalidDataException("Damaged identity store.");
        Audit(tx, settled.AgentId, settled.AgentId, Operation.Action(settled.Kind), id, Target(settled), code, now);
        return settled;
    });

    public StoredOperation Clear(string id, Guid owner, DateTimeOffset now) => Write(tx =>
    {
        if (Get(id, tx) is not { } op) throw new Refusal(Codes.OperationUnknownId);
        if (op.State != OperationState.Mismatched || op.Kind == OperationKind.Review ||
            Exists(tx, "SELECT 1 FROM operations WHERE operation_id = $id AND cleared_utc IS NOT NULL", ("$id", id))) throw new Refusal(Codes.RequestInvalid);
        Run(connection, tx, "UPDATE operations SET cleared_utc = $now WHERE operation_id = $id", ("$now", Stamp(now)), ("$id", id));
        Audit(tx, owner, op.AgentId, "clear_mismatch", id, Target(op), Codes.Ok, now);
        return op;
    });

    public StoredOperation HeadChecked(StoredOperation op, HeadCheck head, string code, DateTimeOffset now) => Write(tx =>
    {
        Run(connection, tx, "UPDATE operations SET head_check = $head, code = $code WHERE operation_id = $id",
            ("$head", (int)head), ("$code", code), ("$id", op.Id));
        Audit(tx, op.AgentId, op.AgentId, "head_check", op.Id, Target(op), code, now);
        return op with { Head = head, Code = code };
    });

    public StoredOperation? Get(string id) { lock (gate) return Get(id, null); }

    // This agent's attempts at the same thing whose result was lost and which were given up after GitHub did not show them.
    public List<StoredOperation> GivenUp(Guid agent, Operation op)
    {
        lock (gate)
        {
            var ids = new List<string>();
            using (var query = Command(connection, null, $"SELECT operation_id FROM operations WHERE {Same} AND state = 5 AND code = $code",
                [.. SameAs(agent, op), ("$code", Codes.OperationNotPerformed)]))
            using (var r = query.ExecuteReader())
                while (r.Read()) ids.Add(r.GetString(0));
            return [.. ids.Select(id => Get(id, null)!)];
        }
    }

    // The pull request an assignment's own draft operation created.
    public int? PullOf(Guid assignment)
    {
        const string Sql = "SELECT result_number FROM operations WHERE assignment_id = $a AND kind = 4 AND state = 2";
        lock (gate) return Scalar(connection, null, Sql, ("$a", Id(assignment))) is long number ? (int)number : null;
    }

    StoredOperation? Get(string id, SqliteTransaction? tx)
    {
        using var query = Command(connection, tx, """
            SELECT assignment_id, agent_id, kind, number, branch, base_branch, head_sha, verdict, state, code, github_id, result_number, head_check,
                first_utc, sent_utc
            FROM operations WHERE operation_id = $id
            """, ("$id", id));
        using var r = query.ExecuteReader();
        if (!r.Read()) return null;
        return new(id, Guid.Parse(r.GetString(0)), Guid.Parse(r.GetString(1)), (OperationKind)r.GetInt32(2), Int(r, 3), String(r, 4), String(r, 5),
            String(r, 6), (ReviewVerdict?)Int(r, 7), (OperationState)r.GetInt32(8), r.GetString(9), Long(r, 10), Int(r, 11), (HeadCheck)r.GetInt32(12),
            Time(r.GetString(13)), Time(r.GetString(14)));
    }

    static string Target(StoredOperation op) => Target(op.ResultNumber ?? op.Number, op.Branch, op.Kind);
    static string Target(int? number, string? branch, OperationKind kind) =>
        number is null ? "branch:" + branch : (kind is OperationKind.Claim or OperationKind.IssueComment ? "issue:" : "pr:") + Digest.Text(number);

    // ---- Evidence read from GitHub ----

    public void Record(long repository, Pull pull, IEnumerable<Review> reviews, DateTimeOffset now) => Write(tx =>
    {
        Run(connection, tx, """
            INSERT INTO pull_evidence(repository_id, number, author_id, created_utc, merged_utc, observed_utc)
            VALUES ($repo, $number, $author, $created, $merged, $now)
            ON CONFLICT(repository_id, number) DO UPDATE SET merged_utc = $merged, observed_utc = $now
            """, ("$repo", repository), ("$number", pull.Number), ("$author", pull.Author?.Id), ("$created", Stamp(pull.CreatedUtc)),
            ("$merged", pull.MergedUtc is { } merged ? Stamp(merged) : null), ("$now", Stamp(now)));
        // Once a review is dismissed GitHub no longer says what its verdict was, so a verdict seen earlier is kept.
        foreach (var review in reviews.Where(r => r.SubmittedUtc is not null))
            Run(connection, tx, """
                INSERT INTO review_evidence(repository_id, review_id, number, author_id, verdict, commit_sha, submitted_utc, observed_utc)
                VALUES ($repo, $id, $number, $author, $verdict, $commit, $submitted, $now)
                ON CONFLICT(repository_id, review_id) DO UPDATE SET observed_utc = $now, verdict = CASE $verdict WHEN 'DISMISSED' THEN verdict ELSE $verdict END
                """, ("$repo", repository), ("$id", review.Id), ("$number", pull.Number), ("$author", review.Author?.Id),
                ("$verdict", review.State is "APPROVED" or "CHANGES_REQUESTED" or "COMMENTED" or "DISMISSED" ? review.State : "OTHER"),
                ("$commit", review.Commit), ("$submitted", Stamp(review.SubmittedUtc!.Value)), ("$now", Stamp(now)));
    });

    public (List<PullEvidence> Pulls, List<ReviewEvidence> Reviews) Evidence(long repository)
    {
        lock (gate)
        {
            var pulls = new List<PullEvidence>();
            using (var query = Command(connection, null,
                "SELECT number, author_id, created_utc, merged_utc FROM pull_evidence WHERE repository_id = $repo ORDER BY number", ("$repo", repository)))
            using (var r = query.ExecuteReader())
                while (r.Read()) pulls.Add(new(r.GetInt32(0), Long(r, 1), Time(r.GetString(2)), String(r, 3) is { } merged ? Time(merged) : null));
            var reviews = new List<ReviewEvidence>();
            using (var query = Command(connection, null, """
                SELECT review_id, number, author_id, verdict, commit_sha, submitted_utc FROM review_evidence
                WHERE repository_id = $repo ORDER BY submitted_utc, review_id
                """, ("$repo", repository)))
            using (var r = query.ExecuteReader())
                while (r.Read()) reviews.Add(new(r.GetInt64(0), r.GetInt32(1), Long(r, 2), r.GetString(3), String(r, 4), Time(r.GetString(5))));
            return (pulls, reviews);
        }
    }

    // ---- Audit ----

    public void Audit(Guid? actor, Guid? agent, string action, string? operation, string? target, string code, DateTimeOffset now) =>
        Write(tx => Audit(tx, actor, agent, action, operation, target, code, now));

    void Audit(SqliteTransaction tx, Guid? actor, Guid? agent, string action, string? operation, string? target, string code, DateTimeOffset now) =>
        Run(connection, tx, """
            INSERT INTO audit(at_utc, actor_id, agent_id, action, operation_id, target, code) VALUES ($at, $actor, $agent, $action, $op, $target, $code)
            """, ("$at", Stamp(now)), ("$actor", actor?.ToString("D")), ("$agent", agent?.ToString("D")), ("$action", action), ("$op", operation),
            ("$target", target), ("$code", code));

    public ImmutableArray<AuditRecord> ReadAudit(long after, int limit)
    {
        lock (gate)
        {
            using var query = Command(connection, null, """
                SELECT seq, at_utc, actor_id, agent_id, action, operation_id, target, code FROM audit WHERE seq > $after ORDER BY seq LIMIT $limit
                """, ("$after", after), ("$limit", Math.Clamp(limit, 1, 500)));
            using var r = query.ExecuteReader();
            var rows = ImmutableArray.CreateBuilder<AuditRecord>();
            while (r.Read())
                rows.Add(new(r.GetInt64(0), Time(r.GetString(1)), String(r, 2) is { } actor ? Guid.Parse(actor) : null,
                    String(r, 3) is { } agent ? Guid.Parse(agent) : null, r.GetString(4), String(r, 5), String(r, 6), r.GetString(7)));
            return rows.ToImmutable();
        }
    }

    // ---- SQLite ----

    void Write(Action<SqliteTransaction> work) => Write<object?>(tx => { work(tx); return null; });
    T Write<T>(Func<SqliteTransaction, T> work)
    {
        lock (gate)
        {
            using var tx = connection.BeginTransaction(deferred: false);
            var result = work(tx);
            tx.Commit();
            return result;
        }
    }

    static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? tx, string sql, params (string Name, object? Value)[] values)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = tx;
        foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    static void Run(SqliteConnection connection, SqliteTransaction? tx, string sql, params (string Name, object? Value)[] values)
    {
        using var command = Command(connection, tx, sql, values);
        command.ExecuteNonQuery();
    }

    static object? Scalar(SqliteConnection connection, SqliteTransaction? tx, string sql, params (string Name, object? Value)[] values)
    {
        using var command = Command(connection, tx, sql, values);
        return command.ExecuteScalar() is { } value and not DBNull ? value : null;
    }

    bool Exists(SqliteTransaction? tx, string sql, params (string Name, object? Value)[] values) => Scalar(connection, tx, sql, values) is not null;
    static string Id(Guid value) => value.ToString("D");
    static string Stamp(DateTimeOffset value) => value.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);     // fixed width, so text order is time order
    static DateTimeOffset Time(string value) => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
    static int? Int(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetInt32(i);
    static long? Long(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetInt64(i);
    static string? String(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);

    public void Dispose()
    {
        lock (gate) { connection.Dispose(); ownerLock.Dispose(); }
    }
}
