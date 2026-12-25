using Microsoft.Data.Sqlite;
using Poe.Contracts;
using Poe.Tools.Mcp;

namespace Poe.Tools.Host;

public enum ReceiptState { Claimed = 1, Completed = 2 }

// How a completed read ended, so a replay reproduces it exactly without running the reader again.
public enum ReadEnding { Content = 1, Unavailable = 2, Failed = 3, TimedOut = 4 }

public sealed record StoredReceipt(Guid TurnId, Guid Key, string Digest, string Fingerprint, ReceiptState State, ReadEnding? Ending, string? Content);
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
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false, DefaultTimeout = 5 }.ToString());
        connection.Open();
        try
        {
            // Ownership and the exact schema first, before any write or journal change: a genuinely unclaimed file, or one
            // holding exactly this store.
            bool unclaimed = Owned(connection);
            Execute(connection, "PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL; PRAGMA foreign_keys=ON;");
            if (unclaimed)
            {
                // The schema, owner marker and header ids are created in one transaction, so a crash leaves the file unclaimed.
                using var tx = connection.BeginTransaction();
                Execute(connection, Ddl + $"""
                    INSERT INTO meta(key, value) VALUES ('schema', '{Schema}');
                    INSERT INTO meta(key, value) VALUES ('owner', '{Owner}');
                    PRAGMA application_id={ApplicationId};
                    PRAGMA user_version={Schema};
                    """, tx);
                tx.Commit();
            }
            KeepRows(connection);
            return new(connection);
        }
        catch { connection.Dispose(); throw; }
    }

    // A REPLACE deletes the row it replaces, and SQLite runs the DELETE triggers for that only when recursive_triggers is on.
    // The stored schema has no such trigger for receipts, and adding one would stop an earlier build from opening the file.
    // So both belong to the connection, and every open sets them.
    static void KeepRows(SqliteConnection connection)
    {
        Execute(connection, """
            PRAGMA recursive_triggers=ON;
            CREATE TEMP TRIGGER receipt_kept BEFORE DELETE ON main.receipts BEGIN SELECT RAISE(ABORT,'a receipt is never deleted'); END;
            """);
        if (Pragma(connection, "recursive_triggers") != 1) throw new InvalidOperationException("Tool receipts require SQLite recursive_triggers.");
    }

    const string Owner = "poe-tools-host";
    // The header ids this store stamps on its file: 'PoeT' as the SQLite application id, and the schema as user_version.
    internal const int ApplicationId = 0x506F6554;
    const string Ddl = """
        CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL) WITHOUT ROWID;
        CREATE TABLE turns(turn_id TEXT PRIMARY KEY, fingerprint TEXT NOT NULL,
            deliveries INTEGER NOT NULL DEFAULT 0 CHECK(deliveries >= 0)) WITHOUT ROWID;
        CREATE TABLE receipts(turn_id TEXT NOT NULL, idem_key TEXT NOT NULL, digest TEXT NOT NULL, fingerprint TEXT NOT NULL,
            room_id TEXT NOT NULL, agent_id TEXT NOT NULL, tool TEXT NOT NULL, state INTEGER NOT NULL CHECK(state IN (1,2)),
            ending INTEGER CHECK(ending IS NULL OR ending IN (1,2,3,4)), content TEXT,
            claimed_utc TEXT NOT NULL, completed_utc TEXT, PRIMARY KEY(turn_id, idem_key)) WITHOUT ROWID;
        CREATE TABLE audit(seq INTEGER PRIMARY KEY AUTOINCREMENT, at_utc TEXT NOT NULL, actor_id TEXT,
            room_id TEXT, turn_id TEXT, tool TEXT NOT NULL, code TEXT NOT NULL);
        CREATE TRIGGER audit_append_only_u BEFORE UPDATE ON audit BEGIN SELECT RAISE(ABORT,'audit is append-only'); END;
        CREATE TRIGGER audit_append_only_d BEFORE DELETE ON audit BEGIN SELECT RAISE(ABORT,'audit is append-only'); END;
        CREATE TRIGGER receipt_completed_final BEFORE UPDATE ON receipts WHEN OLD.state = 2
            BEGIN SELECT RAISE(ABORT,'a completed receipt is final'); END;

        """;

    // Every schema object this store creates, as SQLite records it (type, name, table and normalised SQL), taken from a
    // private in-memory database built with the same statements. An existing file must hold exactly these, plus SQLite's own.
    static readonly Lazy<string[]> Expected = new(() =>
    {
        using var memory = new SqliteConnection("Data Source=:memory:");
        memory.Open();
        Execute(memory, Ddl);
        return SchemaObjects(memory);
    });

    // SQLite keeps the text with the line endings of the checkout it was built from. They are not part of the schema.
    static string[] SchemaObjects(SqliteConnection connection)
    {
        using var list = Command(connection, "SELECT type, name, tbl_name, sql FROM sqlite_master ORDER BY type, name");
        using var reader = list.ExecuteReader();
        var objects = new List<string>();
        while (reader.Read())
        {
            string name = reader.GetString(1);
            if (name.StartsWith("sqlite_", StringComparison.Ordinal)) continue;   // sqlite_sequence and automatic indexes
            objects.Add(string.Join('\0', reader.GetString(0), name, reader.GetString(2), reader.IsDBNull(3) ? "" : reader.GetString(3).ReplaceLineEndings("\n")));
        }
        return [.. objects];
    }

    static long Pragma(SqliteConnection connection, string name)
    {
        using var command = Command(connection, "PRAGMA " + name);
        return Convert.ToInt64(command.ExecuteScalar());
    }

    // True for a genuinely unclaimed file: no schema objects at all (not even SQLite's own, such as the sqlite_sequence or
    // sqlite_stat1 another application's dropped tables leave behind) and no application id or user version set by anyone.
    // Otherwise the file must already be this store: its application id and user version, exactly its schema objects (here
    // SQLite's own are ignored, since the store's AUTOINCREMENT creates sqlite_sequence), its owner marker and a supported
    // schema. Checked before any write or journal change, so a foreign or altered database is left exactly as it was.
    static bool Owned(SqliteConnection connection)
    {
        long applicationId = Pragma(connection, "application_id"), userVersion = Pragma(connection, "user_version");
        using (var raw = Command(connection, "SELECT count(*) FROM sqlite_master"))
            if (Convert.ToInt64(raw.ExecuteScalar()) == 0)
            {
                if (applicationId != 0 || userVersion != 0) throw new InvalidDataException("Not a tool receipt store.");
                return true;
            }
        var objects = SchemaObjects(connection);
        if (applicationId != ApplicationId) throw new InvalidDataException("Not a tool receipt store.");
        if (userVersion != long.Parse(Schema, System.Globalization.CultureInfo.InvariantCulture)) throw new InvalidDataException("Unsupported tool receipt store schema.");
        if (!objects.SequenceEqual(Expected.Value)) throw new InvalidDataException("Not a tool receipt store.");
        using var marker = Command(connection, "SELECT (SELECT value FROM meta WHERE key='owner'), (SELECT value FROM meta WHERE key='schema')");
        using var row = marker.ExecuteReader();
        if (!row.Read() || row.IsDBNull(0) || row.GetString(0) != Owner) throw new InvalidDataException("Not a tool receipt store.");
        if (row.IsDBNull(1) || row.GetString(1) != Schema) throw new InvalidDataException("Unsupported tool receipt store schema.");
        return false;
    }

    // The canonical fingerprint of a turn's authoritative binding: every field, so a receipt can only be replayed to the
    // exact binding that created it.
    public static string Fingerprint(TurnBinding b) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
        System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new[] { b.Caller.ActorId.ToString("D"), b.RoomId.ToString("D"), b.ProjectId.ToString("D"),
            b.AgentId.ToString("D"), b.ProviderId.ToString("D"), b.TurnId.ToString("D"), b.PolicyVersion })));

    // Records the turn's binding on first open; afterwards only the identical binding may resume the turn.
    internal bool BindTurn(TurnBinding binding)
    {
        string fingerprint = Fingerprint(binding);
        lock (gate)
        {
            using var tx = connection.BeginTransaction();
            using var find = Command(connection, "SELECT fingerprint FROM turns WHERE turn_id = $turn", tx);
            find.Parameters.AddWithValue("$turn", binding.TurnId.ToString("D"));
            if (find.ExecuteScalar() is string stored) { tx.Commit(); return stored == fingerprint; }
            using var insert = Command(connection, "INSERT INTO turns(turn_id, fingerprint) VALUES ($turn, $fp)", tx);
            insert.Parameters.AddWithValue("$turn", binding.TurnId.ToString("D"));
            insert.Parameters.AddWithValue("$fp", fingerprint);
            insert.ExecuteNonQuery();
            tx.Commit();
            return true;
        }
    }

    // One delivery attempt for the turn, counted durably; false once the turn's limit is reached.
    internal bool Deliver(Guid turnId, int limit)
    {
        lock (gate)
        {
            using var update = Command(connection, "UPDATE turns SET deliveries = deliveries + 1 WHERE turn_id = $turn AND deliveries < $limit");
            update.Parameters.AddWithValue("$turn", turnId.ToString("D"));
            update.Parameters.AddWithValue("$limit", limit);
            return update.ExecuteNonQuery() == 1;
        }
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

    // Records the claim if there is none and returns (null, false); returns the existing receipt untouched; or reports
    // (null, true) when the turn already holds its limit of distinct reads (counted durably, so across restarts).
    internal (StoredReceipt? Existing, bool BudgetSpent) Claim(TurnBinding binding, ToolRequest request, string digest, DateTimeOffset now,
        int limit = ReadGateway.MaxCallsPerTurn)
    {
        string fingerprint = Fingerprint(binding);
        lock (gate)
        {
            using var tx = connection.BeginTransaction();
            if (Find(binding.TurnId, request.IdempotencyKey, tx) is { } existing)
            {
                tx.Commit();
                return (existing with { Digest = existing.Fingerprint == fingerprint ? existing.Digest : "" }, false);
            }
            using var count = Command(connection, "SELECT count(*) FROM receipts WHERE turn_id = $turn", tx);
            count.Parameters.AddWithValue("$turn", binding.TurnId.ToString("D"));
            if (Convert.ToInt64(count.ExecuteScalar()) >= limit) { tx.Commit(); return (null, true); }
            using var insert = Command(connection, """
                INSERT INTO receipts(turn_id, idem_key, digest, fingerprint, room_id, agent_id, tool, state, claimed_utc)
                VALUES ($turn, $key, $digest, $fp, $room, $agent, $tool, 1, $now)
                """, tx);
            insert.Parameters.AddWithValue("$turn", binding.TurnId.ToString("D"));
            insert.Parameters.AddWithValue("$key", request.IdempotencyKey.ToString("D"));
            insert.Parameters.AddWithValue("$digest", digest);
            insert.Parameters.AddWithValue("$fp", fingerprint);
            insert.Parameters.AddWithValue("$room", binding.RoomId.ToString("D"));
            insert.Parameters.AddWithValue("$agent", binding.AgentId.ToString("D"));
            insert.Parameters.AddWithValue("$tool", request.ToolId);
            insert.Parameters.AddWithValue("$now", now.UtcDateTime.ToString("O"));
            insert.ExecuteNonQuery();
            tx.Commit();
            return (null, false);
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
        using var query = Command(connection, "SELECT digest, fingerprint, state, ending, content FROM receipts WHERE turn_id = $turn AND idem_key = $key", tx);
        query.Parameters.AddWithValue("$turn", turnId.ToString("D"));
        query.Parameters.AddWithValue("$key", key.ToString("D"));
        using var reader = query.ExecuteReader();
        if (!reader.Read()) return null;
        return new(turnId, key, reader.GetString(0), reader.GetString(1), (ReceiptState)reader.GetInt32(2),
            reader.IsDBNull(3) ? null : (ReadEnding)reader.GetInt32(3), reader.IsDBNull(4) ? null : reader.GetString(4));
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
