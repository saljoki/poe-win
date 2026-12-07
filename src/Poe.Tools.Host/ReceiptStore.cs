using Microsoft.Data.Sqlite;
using Poe.Contracts;
using Poe.Tools.Mcp;

namespace Poe.Tools.Host;

public enum ReceiptState { Claimed = 1, Completed = 2 }

// How a completed read ended, so a replay reproduces it exactly without running the reader again.
public enum ReadEnding { Content = 1, Unavailable = 2, Failed = 3, TimedOut = 4 }

public sealed record StoredReceipt(Guid TurnId, Guid Key, string Digest, ReceiptState State, ReadEnding? Ending, string? Content);
public sealed record AuditRecord(long Sequence, DateTimeOffset AtUtc, Guid? ActorId, Guid? RoomId, Guid? TurnId, string Tool, string Code);

// Durable read receipts and an append-only audit log. A read is claimed here before it runs and completed after, each
// in its own committed transaction, so a crash leaves either no receipt (nothing ran), a claim (outcome unknown) or a
// completion (replayable). Nothing in it is a credential; content is the untrusted reader output, capped for replay.
public sealed class SqliteReceiptStore : IDisposable
{
    const string Schema = "1";
    // The gateway bounds output to 4 KiB of UTF-8; keeping at most 8192 UTF-16 units reproduces that bounding exactly
    // (a longer text stays longer than 4 KiB, a shorter one is kept whole).
    internal const int MaxStoredChars = 8192;
    readonly SqliteConnection connection;
    readonly object gate = new();

    SqliteReceiptStore(SqliteConnection connection) => this.connection = connection;

    public static SqliteReceiptStore Open(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) throw new ContractException(ErrorCode.InvalidInput);
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString());
        connection.Open();
        try
        {
            Execute(connection, "PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL; PRAGMA foreign_keys=ON;");
            using (var tx = connection.BeginTransaction())
            {
                Execute(connection, """
                    CREATE TABLE IF NOT EXISTS meta(key TEXT PRIMARY KEY, value TEXT NOT NULL) WITHOUT ROWID;
                    CREATE TABLE IF NOT EXISTS receipts(turn_id TEXT NOT NULL, idem_key TEXT NOT NULL, digest TEXT NOT NULL,
                        room_id TEXT NOT NULL, agent_id TEXT NOT NULL, tool TEXT NOT NULL, state INTEGER NOT NULL CHECK(state IN (1,2)),
                        ending INTEGER CHECK(ending IS NULL OR ending IN (1,2,3,4)), content TEXT,
                        claimed_utc TEXT NOT NULL, completed_utc TEXT, PRIMARY KEY(turn_id, idem_key)) WITHOUT ROWID;
                    CREATE TABLE IF NOT EXISTS audit(seq INTEGER PRIMARY KEY AUTOINCREMENT, at_utc TEXT NOT NULL, actor_id TEXT,
                        room_id TEXT, turn_id TEXT, tool TEXT NOT NULL, code TEXT NOT NULL);
                    CREATE TRIGGER IF NOT EXISTS audit_append_only_u BEFORE UPDATE ON audit BEGIN SELECT RAISE(ABORT,'audit is append-only'); END;
                    CREATE TRIGGER IF NOT EXISTS audit_append_only_d BEFORE DELETE ON audit BEGIN SELECT RAISE(ABORT,'audit is append-only'); END;
                    CREATE TRIGGER IF NOT EXISTS receipt_completed_final BEFORE UPDATE ON receipts WHEN OLD.state = 2
                        BEGIN SELECT RAISE(ABORT,'a completed receipt is final'); END;
                    INSERT OR IGNORE INTO meta(key, value) VALUES ('schema', '1');
                    """, tx);
                using var check = Command(connection, "SELECT value FROM meta WHERE key='schema'", tx);
                if (check.ExecuteScalar() as string != Schema) throw new InvalidDataException("Unsupported tool receipt store schema.");
                tx.Commit();
            }
            return new(connection);
        }
        catch { connection.Dispose(); throw; }
    }

    static SqliteCommand Command(SqliteConnection connection, string sql, SqliteTransaction? tx = null)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql; command.Transaction = tx;
        return command;
    }

    static void Execute(SqliteConnection connection, string sql, SqliteTransaction? tx = null)
    {
        using var command = Command(connection, sql, tx);
        command.ExecuteNonQuery();
    }

    // Records the claim if there is none and returns null; otherwise returns the existing receipt untouched.
    internal StoredReceipt? Claim(TurnBinding binding, ToolRequest request, string digest, DateTimeOffset now)
    {
        lock (gate)
        {
            using var tx = connection.BeginTransaction();
            if (Find(binding.TurnId, request.IdempotencyKey, tx) is { } existing) { tx.Commit(); return existing; }
            using var insert = Command(connection, """
                INSERT INTO receipts(turn_id, idem_key, digest, room_id, agent_id, tool, state, claimed_utc)
                VALUES ($turn, $key, $digest, $room, $agent, $tool, 1, $now)
                """, tx);
            insert.Parameters.AddWithValue("$turn", binding.TurnId.ToString("D"));
            insert.Parameters.AddWithValue("$key", request.IdempotencyKey.ToString("D"));
            insert.Parameters.AddWithValue("$digest", digest);
            insert.Parameters.AddWithValue("$room", binding.RoomId.ToString("D"));
            insert.Parameters.AddWithValue("$agent", binding.AgentId.ToString("D"));
            insert.Parameters.AddWithValue("$tool", request.ToolId);
            insert.Parameters.AddWithValue("$now", now.UtcDateTime.ToString("O"));
            insert.ExecuteNonQuery();
            tx.Commit();
            return null;
        }
    }

    internal void Complete(Guid turnId, Guid key, ReadEnding ending, string? content, DateTimeOffset now)
    {
        if (content is not null && content.Length > MaxStoredChars)
            content = content[..(char.IsHighSurrogate(content[MaxStoredChars - 1]) ? MaxStoredChars - 1 : MaxStoredChars)];
        lock (gate)
        {
            using var update = Command(connection, """
                UPDATE receipts SET state = 2, ending = $ending, content = $content, completed_utc = $now
                WHERE turn_id = $turn AND idem_key = $key AND state = 1
                """);
            update.Parameters.AddWithValue("$ending", (int)ending);
            update.Parameters.AddWithValue("$content", (object?)content ?? DBNull.Value);
            update.Parameters.AddWithValue("$now", now.UtcDateTime.ToString("O"));
            update.Parameters.AddWithValue("$turn", turnId.ToString("D"));
            update.Parameters.AddWithValue("$key", key.ToString("D"));
            if (update.ExecuteNonQuery() != 1) throw new ContractException(ErrorCode.Conflict);
        }
    }

    public StoredReceipt? Find(Guid turnId, Guid key)
    {
        lock (gate) return Find(turnId, key, null);
    }

    StoredReceipt? Find(Guid turnId, Guid key, SqliteTransaction? tx)
    {
        using var query = Command(connection, "SELECT digest, state, ending, content FROM receipts WHERE turn_id = $turn AND idem_key = $key", tx);
        query.Parameters.AddWithValue("$turn", turnId.ToString("D"));
        query.Parameters.AddWithValue("$key", key.ToString("D"));
        using var reader = query.ExecuteReader();
        if (!reader.Read()) return null;
        return new(turnId, key, reader.GetString(0), (ReceiptState)reader.GetInt32(1),
            reader.IsDBNull(2) ? null : (ReadEnding)reader.GetInt32(2), reader.IsDBNull(3) ? null : reader.GetString(3));
    }

    internal void Audit(Guid? actor, Guid? room, Guid? turn, string tool, string code, DateTimeOffset now)
    {
        lock (gate)
        {
            using var insert = Command(connection, "INSERT INTO audit(at_utc, actor_id, room_id, turn_id, tool, code) VALUES ($at, $actor, $room, $turn, $tool, $code)");
            insert.Parameters.AddWithValue("$at", now.UtcDateTime.ToString("O"));
            insert.Parameters.AddWithValue("$actor", (object?)actor?.ToString("D") ?? DBNull.Value);
            insert.Parameters.AddWithValue("$room", (object?)room?.ToString("D") ?? DBNull.Value);
            insert.Parameters.AddWithValue("$turn", (object?)turn?.ToString("D") ?? DBNull.Value);
            insert.Parameters.AddWithValue("$tool", tool);
            insert.Parameters.AddWithValue("$code", code);
            insert.ExecuteNonQuery();
        }
    }

    public IReadOnlyList<AuditRecord> ReadAudit(long after = 0, int limit = 500)
    {
        lock (gate)
        {
            using var query = Command(connection, "SELECT seq, at_utc, actor_id, room_id, turn_id, tool, code FROM audit WHERE seq > $after ORDER BY seq LIMIT $limit");
            query.Parameters.AddWithValue("$after", after);
            query.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 500));
            using var reader = query.ExecuteReader();
            var rows = new List<AuditRecord>();
            static Guid? G(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : Guid.Parse(r.GetString(i));
            while (reader.Read())
                rows.Add(new(reader.GetInt64(0), DateTimeOffset.Parse(reader.GetString(1), null, System.Globalization.DateTimeStyles.RoundtripKind),
                    G(reader, 2), G(reader, 3), G(reader, 4), reader.GetString(5), reader.GetString(6)));
            return rows;
        }
    }

    public void Dispose() { lock (gate) connection.Dispose(); }
}
