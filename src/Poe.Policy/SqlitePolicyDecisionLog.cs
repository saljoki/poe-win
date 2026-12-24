using System.Globalization;
using Microsoft.Data.Sqlite;
using Poe.Contracts;

namespace Poe.Policy;

public enum PolicyDecisionKind { Turn = 1, Tool, Memory, Delegation, Session, Export, Egress, Approval }

public sealed record PolicyDecisionRow(long Sequence, DateTimeOffset AtUtc, PolicyDecisionKind Kind, PolicyOutcome Outcome, string Reason,
    string PolicyVersion, long GrantRevision, Guid? ActorId, Guid? RoomId, Guid? TurnId, Guid? AgentId);

// Every policy decision, kept on disk. Only RecordedPolicyEngine writes here, and nothing changes or removes a decision
// among the newest Kept: the store has no such method and the triggers refuse it. Each new row past that drops the oldest.
// A check that repeats during a turn adds a row only when its answer changes.
// The insert triggers keep the numbers in order: a REPLACE would rewrite a decision without firing the first two triggers,
// and a number far ahead would make the others old enough to delete.
// A row says who asked (actor), for which room, turn and agent, and what policy answered. Those four IDs find the rest in
// the room events and tool receipts. Besides them it holds only codes, so it cannot repeat a prompt, tool argument,
// destination or credential.
public sealed class SqlitePolicyDecisionLog : IDisposable
{
    public const int Kept = 100_000;
    // 'PoeD' and the schema version, stamped on the file as the SQLite application id and user_version.
    internal const int ApplicationId = 0x506F6544, SchemaVersion = 1;
    static readonly string Ddl = $"""
        CREATE TABLE decisions(seq INTEGER PRIMARY KEY, at_utc TEXT NOT NULL, kind TEXT NOT NULL, outcome TEXT NOT NULL,
            reason TEXT NOT NULL, policy_version TEXT NOT NULL, grant_revision INTEGER NOT NULL,
            actor_id TEXT, room_id TEXT, turn_id TEXT, agent_id TEXT) STRICT;
        CREATE TRIGGER decisions_no_update BEFORE UPDATE ON decisions BEGIN SELECT RAISE(ABORT,'decisions are append-only'); END;
        CREATE TRIGGER decisions_keep_newest BEFORE DELETE ON decisions WHEN OLD.seq > (SELECT max(seq) FROM decisions) - {Kept}
            BEGIN SELECT RAISE(ABORT,'decisions are append-only'); END;
        CREATE TRIGGER decisions_no_replace BEFORE INSERT ON decisions WHEN EXISTS(SELECT 1 FROM decisions WHERE seq = NEW.seq)
            BEGIN SELECT RAISE(ABORT,'decisions are append-only'); END;
        CREATE TRIGGER decisions_in_order AFTER INSERT ON decisions WHEN NEW.seq <> (SELECT max(seq) FROM decisions)
            OR NEW.seq <> 1 AND NOT EXISTS(SELECT 1 FROM decisions WHERE seq = NEW.seq - 1)
            BEGIN SELECT RAISE(ABORT,'decisions are append-only'); END;
        """;
    readonly SqliteConnection connection;
    readonly object gate = new();

    SqlitePolicyDecisionLog(SqliteConnection connection) => this.connection = connection;

    // The host supplies a path that is already private to it.
    public static SqlitePolicyDecisionLog Open(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) throw new ContractException(ErrorCode.InvalidInput);
        string name = Path.GetFileName(path);
        try
        {
            // Checked through a read-only connection, so a file that is refused keeps its bytes. A writable one would merge a
            // -wal left by a crash into the file as it closes, and delete it.
            bool unclaimed;
            using (var found = File.Exists(path) ? Connect(path, SqliteOpenMode.ReadOnly) : null)
                unclaimed = found is null || Unclaimed(found, name);
            var connection = Connect(path, SqliteOpenMode.ReadWriteCreate);
            try
            {
                // FULL syncs the WAL on every commit, so a decision is on disk before it is acted on.
                Execute(connection, "PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL;");
                if (unclaimed)
                {
                    using var tx = connection.BeginTransaction();
                    Execute(connection, Ddl + $"PRAGMA application_id={ApplicationId}; PRAGMA user_version={SchemaVersion};", tx);
                    tx.Commit();
                }
                return new(connection);
            }
            catch { connection.Dispose(); throw; }
        }
        // SQLite's own message does not say which file it means.
        catch (SqliteException e) { throw new InvalidDataException($"{name} cannot be used: {e.Message}", e); }
    }

    static SqliteConnection Connect(string path, SqliteOpenMode mode)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = mode, Pooling = false, DefaultTimeout = 5
        }.ToString());
        try { connection.Open(); return connection; }
        catch { connection.Dispose(); throw; }
    }

    // True for an empty file that nobody has claimed. Any other file must be exactly this store, and whole.
    static bool Unclaimed(SqliteConnection connection, string name)
    {
        long applicationId = Number(connection, "PRAGMA application_id"), version = Number(connection, "PRAGMA user_version");
        if (applicationId == 0 && version == 0 && Number(connection, "SELECT count(*) FROM sqlite_master") == 0) return true;
        if (applicationId != ApplicationId) throw new InvalidDataException(name + " is not a policy decision log.");
        if (version != SchemaVersion) throw new InvalidDataException(name + " is a policy decision log of an unsupported version.");
        using var expected = new SqliteConnection("Data Source=:memory:;Pooling=False");
        expected.Open();
        Execute(expected, Ddl);
        if (!Schema(connection).SequenceEqual(Schema(expected))) throw new InvalidDataException(name + " was altered.");
        // The checks above read only the first pages. Damage in any other would be found only when it refuses a decision.
        using var whole = Command(connection, "PRAGMA quick_check(1)");
        if (whole.ExecuteScalar() is not "ok") throw new InvalidDataException(name + " is damaged.");
        return false;
    }

    // SQLite's own tables are left out. It keeps the text with the line endings of the checkout it was built from, which are
    // not part of the schema either.
    static List<string> Schema(SqliteConnection connection)
    {
        using var command = Command(connection, "SELECT type, name, tbl_name, sql FROM sqlite_master WHERE substr(name, 1, 7) <> 'sqlite_' ORDER BY type, name");
        using var reader = command.ExecuteReader();
        var objects = new List<string>();
        while (reader.Read())
            objects.Add(string.Join('\0', reader.GetString(0), reader.GetString(1), reader.GetString(2),
                reader.IsDBNull(3) ? "" : reader.GetString(3).ReplaceLineEndings("\n")));
        return objects;
    }

    // Asks for the decision and returns it once its row is on disk. Anything that stops it throws. It asks only after it
    // has the write lock: the wait for that can be long, and a grant may end meanwhile. evaluate must not use this log.
    internal PolicyEvaluation Record(PolicyDecisionKind kind, string policyVersion, Guid? actor, Guid? room, Guid? turn, Guid? agent,
        TimeProvider clock, Func<PolicyEvaluation> evaluate)
    {
        PolicyCode.Validate(policyVersion);
        lock (gate)
        {
            using var tx = connection.BeginTransaction();
            var decision = evaluate();
            PolicyCode.Validate(decision.ReasonCode);
            using var insert = Command(connection, $"""
                INSERT INTO decisions(at_utc, kind, outcome, reason, policy_version, grant_revision, actor_id, room_id, turn_id, agent_id)
                VALUES ($at, $kind, $outcome, $reason, $version, $revision, $actor, $room, $turn, $agent);
                DELETE FROM decisions WHERE seq <= last_insert_rowid() - {Kept};
                """, tx);
            insert.Parameters.AddWithValue("$at", clock.GetUtcNow().UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
            insert.Parameters.AddWithValue("$kind", kind.ToString());
            insert.Parameters.AddWithValue("$outcome", decision.Outcome.ToString());
            insert.Parameters.AddWithValue("$reason", decision.ReasonCode);
            insert.Parameters.AddWithValue("$version", policyVersion);
            insert.Parameters.AddWithValue("$revision", decision.GrantRevision);
            foreach (var (name, id) in new[] { ("$actor", actor), ("$room", room), ("$turn", turn), ("$agent", agent) })
                insert.Parameters.AddWithValue(name, (object?)id?.ToString("D") ?? DBNull.Value);
            insert.ExecuteNonQuery();
            tx.Commit();
            return decision;
        }
    }

    public IReadOnlyList<PolicyDecisionRow> Read(long after = 0, int limit = 500)
    {
        lock (gate)
        {
            using var query = Command(connection, """
                SELECT seq, at_utc, kind, outcome, reason, policy_version, grant_revision, actor_id, room_id, turn_id, agent_id
                FROM decisions WHERE seq > $after ORDER BY seq LIMIT $limit
                """);
            query.Parameters.AddWithValue("$after", after);
            query.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 500));
            using var reader = query.ExecuteReader();
            var rows = new List<PolicyDecisionRow>();
            Guid? Id(int column) => reader.IsDBNull(column) ? null : Guid.Parse(reader.GetString(column));
            while (reader.Read())
                rows.Add(new(reader.GetInt64(0), DateTimeOffset.Parse(reader.GetString(1), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                    Enum.Parse<PolicyDecisionKind>(reader.GetString(2)), Enum.Parse<PolicyOutcome>(reader.GetString(3)), reader.GetString(4),
                    reader.GetString(5), reader.GetInt64(6), Id(7), Id(8), Id(9), Id(10)));
            return rows;
        }
    }

    static SqliteCommand Command(SqliteConnection connection, string sql, SqliteTransaction? tx = null)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = tx;
        return command;
    }

    static void Execute(SqliteConnection connection, string sql, SqliteTransaction? tx = null)
    {
        using var command = Command(connection, sql, tx);
        command.ExecuteNonQuery();
    }

    static long Number(SqliteConnection connection, string sql)
    {
        using var command = Command(connection, sql);
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    public void Dispose() { lock (gate) connection.Dispose(); }
}
