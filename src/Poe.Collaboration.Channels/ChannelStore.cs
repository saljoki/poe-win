using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Poe.Collaboration.Channels;

public enum DeliveryState { Claimed = 1, Sent = 2, Failed = 3 }
public sealed record ChannelAuditRecord(long Sequence, DateTimeOffset AtUtc, ChatChannel Channel, Guid? RoomId, string Code);
public sealed record IngressRecord(IngressAudit Ingress, long? ConfirmedVersion);

// The protected state of one transport worker (C22). One store per enrolled account, held exclusively while the worker
// runs. Inbound claims make replay refusal permanent across restart; delivery claims make every outbound attempt at most
// once; ingress rows are the write-ahead attribution C12 asks the host to keep; audit is append-only. Nothing here is a
// credential, a creator address, a raw provider ID or message text: keys are SHA-256 digests and audit rows are fixed codes.
public sealed class ChannelStore : IDisposable
{
    const string Schema = "1";
    const string Owner = "poe-collaboration-channels";
    // 'PoeC' as the SQLite application id, and the schema as user_version (the C16 ReceiptStore pattern).
    internal const int ApplicationId = 0x506F6543;
    readonly SqliteConnection connection;
    readonly object gate = new();

    ChannelStore(SqliteConnection connection) => this.connection = connection;

    const string Ddl = """
        CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL) WITHOUT ROWID;
        CREATE TABLE inbound(event_key TEXT PRIMARY KEY CHECK(length(event_key) = 64), channel INTEGER NOT NULL,
            claimed_utc TEXT NOT NULL, outcome INTEGER, completed_utc TEXT) WITHOUT ROWID;
        CREATE TABLE ingress(post_key TEXT PRIMARY KEY, channel INTEGER NOT NULL, actor_id TEXT NOT NULL, room_id TEXT NOT NULL,
            recorded_utc TEXT NOT NULL, version INTEGER CHECK(version IS NULL OR version >= 1), confirmed_utc TEXT) WITHOUT ROWID;
        CREATE TABLE deliveries(delivery_key TEXT PRIMARY KEY CHECK(length(delivery_key) = 64), channel INTEGER NOT NULL,
            digest TEXT NOT NULL, state INTEGER NOT NULL CHECK(state IN (1,2,3)), claimed_utc TEXT NOT NULL, completed_utc TEXT) WITHOUT ROWID;
        CREATE TABLE audit(seq INTEGER PRIMARY KEY AUTOINCREMENT, at_utc TEXT NOT NULL, channel INTEGER NOT NULL,
            room_id TEXT, code TEXT NOT NULL);
        CREATE TRIGGER audit_append_only_u BEFORE UPDATE ON audit BEGIN SELECT RAISE(ABORT,'audit is append-only'); END;
        CREATE TRIGGER audit_append_only_d BEFORE DELETE ON audit BEGIN SELECT RAISE(ABORT,'audit is append-only'); END;
        CREATE TRIGGER inbound_kept BEFORE DELETE ON inbound BEGIN SELECT RAISE(ABORT,'inbound claims are kept'); END;
        CREATE TRIGGER inbound_final BEFORE UPDATE ON inbound WHEN OLD.outcome IS NOT NULL
            BEGIN SELECT RAISE(ABORT,'a completed inbound claim is final'); END;
        CREATE TRIGGER ingress_kept BEFORE DELETE ON ingress BEGIN SELECT RAISE(ABORT,'ingress intent is kept'); END;
        CREATE TRIGGER ingress_final BEFORE UPDATE ON ingress WHEN OLD.version IS NOT NULL
            BEGIN SELECT RAISE(ABORT,'a confirmed ingress is final'); END;
        CREATE TRIGGER deliveries_kept BEFORE DELETE ON deliveries BEGIN SELECT RAISE(ABORT,'delivery claims are kept'); END;
        CREATE TRIGGER deliveries_final BEFORE UPDATE ON deliveries WHEN OLD.state <> 1
            BEGIN SELECT RAISE(ABORT,'a completed delivery is final'); END;

        """;

    // Opens a store the host provisioned in a protected directory. Refuses a relative path, a linked path or ancestor, a
    // foreign or altered database, and a store another worker holds open.
    public static ChannelStore Open(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) throw new ArgumentException("A protected absolute store path is required");
        var file = new FileInfo(path);
        for (var part = file.Directory; part != null; part = part.Parent)
            if (part.Exists && (part.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Linked channel store directory");
        foreach (string name in new[] { path, path + "-wal", path + "-shm", path + "-journal" })
            if (File.Exists(name) && (File.GetAttributes(name) & FileAttributes.ReparsePoint) != 0) throw new IOException("Linked channel store file");
        if (!File.Exists(path))
        {
            // Owner-only from the first byte on Unix; SQLite gives its WAL the same mode. Windows inherits the protected
            // directory ACL, which the host provisions (C27).
            var create = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) create.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (new FileStream(path, create)) { }
        }
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWrite,
            Pooling = false, DefaultTimeout = 1 }.ToString());
        try
        {
            connection.Open();
            // Ownership and the exact schema first, before any write or journal change.
            bool unclaimed = Owned(connection);
            // Exclusive locking holds every lock this connection takes until it closes. The immediate transaction below takes
            // the write lock now, so a second worker on the same account cannot open the store and claim inbound events.
            Execute(connection, "PRAGMA locking_mode=EXCLUSIVE; PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL; PRAGMA foreign_keys=ON;");
            using (var tx = connection.BeginTransaction(deferred: false))
            {
                if (unclaimed)
                    Execute(connection, Ddl + $"""
                        INSERT INTO meta(key, value) VALUES ('schema', '{Schema}');
                        INSERT INTO meta(key, value) VALUES ('owner', '{Owner}');
                        PRAGMA application_id={ApplicationId};
                        PRAGMA user_version={Schema};
                        """, tx);
                tx.Commit();
            }
            return new(connection);
        }
        catch { connection.Dispose(); throw; }
    }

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
            if (name.StartsWith("sqlite_", StringComparison.Ordinal)) continue;
            objects.Add(string.Join('\0', reader.GetString(0), name, reader.GetString(2), reader.IsDBNull(3) ? "" : reader.GetString(3).ReplaceLineEndings("\n")));
        }
        return [.. objects];
    }

    static long Pragma(SqliteConnection connection, string name)
    {
        using var command = Command(connection, "PRAGMA " + name);
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    // True only for a genuinely unclaimed file: no schema objects and no header ids. Otherwise it must be exactly this store.
    static bool Owned(SqliteConnection connection)
    {
        long applicationId = Pragma(connection, "application_id"), userVersion = Pragma(connection, "user_version");
        using (var raw = Command(connection, "SELECT count(*) FROM sqlite_master"))
            if (Convert.ToInt64(raw.ExecuteScalar(), CultureInfo.InvariantCulture) == 0)
            {
                if (applicationId != 0 || userVersion != 0) throw new InvalidDataException("Not a channel store.");
                return true;
            }
        if (applicationId != ApplicationId) throw new InvalidDataException("Not a channel store.");
        if (userVersion != long.Parse(Schema, CultureInfo.InvariantCulture)) throw new InvalidDataException("Unsupported channel store schema.");
        if (!SchemaObjects(connection).SequenceEqual(Expected.Value)) throw new InvalidDataException("Not a channel store.");
        using var marker = Command(connection, "SELECT (SELECT value FROM meta WHERE key='owner'), (SELECT value FROM meta WHERE key='schema')");
        using var row = marker.ExecuteReader();
        if (!row.Read() || row.IsDBNull(0) || row.GetString(0) != Owner) throw new InvalidDataException("Not a channel store.");
        if (row.IsDBNull(1) || row.GetString(1) != Schema) throw new InvalidDataException("Unsupported channel store schema.");
        return false;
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

    int Run(string sql, params (string Name, object? Value)[] values)
    {
        lock (gate)
        {
            using var command = Command(connection, sql);
            foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
            return command.ExecuteNonQuery();
        }
    }

    static string Utc(DateTimeOffset now) => now.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    // True when this call recorded the claim; false when the event was already claimed (a replay), at any time before.
    internal bool ClaimInbound(string eventKey, ChatChannel channel, DateTimeOffset now) =>
        Run("INSERT OR IGNORE INTO inbound(event_key, channel, claimed_utc) VALUES ($key, $channel, $now)",
            ("$key", eventKey), ("$channel", (int)channel), ("$now", Utc(now))) == 1;

    internal void CompleteInbound(string eventKey, ChannelResult outcome, DateTimeOffset now) =>
        Run("UPDATE inbound SET outcome = $outcome, completed_utc = $now WHERE event_key = $key AND outcome IS NULL",
            ("$outcome", (int)outcome), ("$now", Utc(now)), ("$key", eventKey));

    // Idempotent on the post key. The same key with a different source is a conflict, never an overwrite.
    internal void RecordIngress(IngressAudit ingress, DateTimeOffset now)
    {
        if (Run("INSERT OR IGNORE INTO ingress(post_key, channel, actor_id, room_id, recorded_utc) VALUES ($key, $channel, $actor, $room, $now)",
                ("$key", ingress.PostKey.ToString("D")), ("$channel", (int)ingress.Channel), ("$actor", ingress.ActorId.ToString("D")),
                ("$room", ingress.RoomId.ToString("D")), ("$now", Utc(now))) == 1) return;
        if (FindIngress(ingress.PostKey)?.Ingress != ingress) throw new InvalidOperationException("Ingress key conflict");
    }

    internal void ConfirmIngress(IngressAudit ingress, long version, DateTimeOffset now)
    {
        if (version < 1 || FindIngress(ingress.PostKey)?.Ingress != ingress) throw new InvalidOperationException("Unknown ingress intent");
        Run("UPDATE ingress SET version = $version, confirmed_utc = $now WHERE post_key = $key AND version IS NULL",
            ("$version", version), ("$now", Utc(now)), ("$key", ingress.PostKey.ToString("D")));
    }

    // Records the single attempt for this key; throws if any attempt already exists, so nothing is ever resent.
    internal void ClaimDelivery(string deliveryKey, ChatChannel channel, string digest, DateTimeOffset now) =>
        Run("INSERT INTO deliveries(delivery_key, channel, digest, state, claimed_utc) VALUES ($key, $channel, $digest, 1, $now)",
            ("$key", deliveryKey), ("$channel", (int)channel), ("$digest", digest), ("$now", Utc(now)));

    internal void CompleteDelivery(string deliveryKey, bool sent, DateTimeOffset now) =>
        Run("UPDATE deliveries SET state = $state, completed_utc = $now WHERE delivery_key = $key AND state = 1",
            ("$state", sent ? 2 : 3), ("$now", Utc(now)), ("$key", deliveryKey));

    internal void Audit(ChatChannel channel, Guid? room, string code, DateTimeOffset now) =>
        Run("INSERT INTO audit(at_utc, channel, room_id, code) VALUES ($at, $channel, $room, $code)",
            ("$at", Utc(now)), ("$channel", (int)channel), ("$room", room?.ToString("D")), ("$code", code));

    // Reconciliation for an authorized local reader: whether an intent was confirmed against the canonical post receipt.
    public IngressRecord? FindIngress(Guid postKey)
    {
        lock (gate)
        {
            using var query = Command(connection, "SELECT channel, actor_id, room_id, version FROM ingress WHERE post_key = $key");
            query.Parameters.AddWithValue("$key", postKey.ToString("D"));
            using var reader = query.ExecuteReader();
            if (!reader.Read()) return null;
            return new(new((ChatChannel)reader.GetInt32(0), Guid.Parse(reader.GetString(1)), Guid.Parse(reader.GetString(2)), postKey),
                reader.IsDBNull(3) ? null : reader.GetInt64(3));
        }
    }

    public DeliveryState? FindDelivery(string deliveryKey)
    {
        lock (gate)
        {
            using var query = Command(connection, "SELECT state FROM deliveries WHERE delivery_key = $key");
            query.Parameters.AddWithValue("$key", deliveryKey);
            return query.ExecuteScalar() is long state ? (DeliveryState)state : null;
        }
    }

    public IReadOnlyList<ChannelAuditRecord> ReadAudit(long after = 0, int limit = 500)
    {
        lock (gate)
        {
            using var query = Command(connection, "SELECT seq, at_utc, channel, room_id, code FROM audit WHERE seq > $after ORDER BY seq LIMIT $limit");
            query.Parameters.AddWithValue("$after", after);
            query.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 500));
            using var reader = query.ExecuteReader();
            var rows = new List<ChannelAuditRecord>();
            while (reader.Read())
                rows.Add(new(reader.GetInt64(0), DateTimeOffset.Parse(reader.GetString(1), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                    (ChatChannel)reader.GetInt32(2), reader.IsDBNull(3) ? null : Guid.Parse(reader.GetString(3)), reader.GetString(4)));
            return rows;
        }
    }

    // The connection's journal mode and commit durability, for the host's startup evidence.
    public (string JournalMode, long Synchronous) Durability()
    {
        lock (gate)
        {
            using var mode = Command(connection, "PRAGMA journal_mode");
            return (Convert.ToString(mode.ExecuteScalar(), CultureInfo.InvariantCulture) ?? "", Pragma(connection, "synchronous"));
        }
    }

    public void Dispose() { lock (gate) connection.Dispose(); }
}
