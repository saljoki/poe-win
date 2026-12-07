using System.Data;
using Microsoft.Data.Sqlite;
using Poe.Contracts;

namespace Poe.AgentRegistry;

internal sealed class RegistryStore
{
    const int ApplicationId = 0x504F4541; // POEA
    const int Format = 1;
    const string Columns = "enrollment, agent, provider, revision, enabled, fingerprint";
    readonly SqliteConnection db;
    readonly Guid operatorId;
    readonly object gate = new();
    internal sealed record Stored(InventoryEntry Entry, string Fingerprint);

    public RegistryStore(SqliteConnection db, Guid operatorId)
    {
        this.db = db ?? throw new ArgumentNullException(nameof(db));
        this.operatorId = operatorId;
        if (db.State != ConnectionState.Open) throw new ArgumentException("Supply a dedicated open private database.");
        lock (gate)
        {
            using var tx = db.BeginTransaction();
            using var app = Command(tx, "PRAGMA application_id");
            using var format = Command(tx, "PRAGMA user_version");
            var id = Convert.ToInt64(app.ExecuteScalar());
            var version = Convert.ToInt64(format.ExecuteScalar());
            if (id == 0 && version == 0)
            {
                using var objects = Command(tx, "SELECT count(*) FROM sqlite_schema");
                if (Convert.ToInt64(objects.ExecuteScalar()) != 0) throw new ContractException(ErrorCode.UnsupportedVersion);
                using var create = Command(tx, $"""
                    CREATE TABLE registry_owner (singleton INTEGER PRIMARY KEY CHECK(singleton=1), actor TEXT NOT NULL) STRICT;
                    INSERT INTO registry_owner VALUES (1, $owner);
                    CREATE TABLE agent (
                        agent TEXT PRIMARY KEY, enrollment TEXT NOT NULL UNIQUE, provider TEXT NOT NULL,
                        revision INTEGER NOT NULL CHECK(revision BETWEEN 1 AND {Wire.MaxExactInteger}),
                        enabled INTEGER NOT NULL CHECK(enabled IN (0,1)), fingerprint TEXT NOT NULL) STRICT;
                    CREATE TABLE audit (
                        sequence INTEGER PRIMARY KEY, agent TEXT NOT NULL, revision INTEGER NOT NULL,
                        actor TEXT NOT NULL, change INTEGER NOT NULL CHECK(change IN (0,1,2)),
                        UNIQUE(agent, revision)) STRICT;
                    PRAGMA application_id = {ApplicationId};
                    PRAGMA user_version = {Format};
                    """, ("$owner", Key(operatorId)));
                create.ExecuteNonQuery();
            }
            else if (id != ApplicationId || version != Format) throw new ContractException(ErrorCode.UnsupportedVersion);
            using var owner = Command(tx, "SELECT actor FROM registry_owner WHERE singleton=1");
            if (!Equals(owner.ExecuteScalar(), Key(operatorId))) throw new ContractException(ErrorCode.Unauthorized);
            tx.Commit();
        }
    }

    public InventoryEntry Enroll(Guid enrollmentId, Guid agentId, Guid providerId, string fingerprint)
    {
        lock (gate)
        {
            using var tx = db.BeginTransaction();
            using var insert = Command(tx, """
                INSERT INTO agent (enrollment,agent,provider,revision,enabled,fingerprint) VALUES ($ref,$agent,$provider,1,0,$pin)
                ON CONFLICT DO NOTHING
                """, ("$ref", Key(enrollmentId)), ("$agent", Key(agentId)), ("$provider", Key(providerId)), ("$pin", fingerprint));
            if (insert.ExecuteNonQuery() != 1) throw new ContractException(ErrorCode.Conflict);
            var entry = new InventoryEntry(enrollmentId, agentId, providerId, 1, false);
            Record(tx, entry, RegistryChange.Enrolled);
            tx.Commit();
            return entry;
        }
    }

    public Stored Get(Guid agentId)
    {
        lock (gate) return Get(null, agentId);
    }

    Stored Get(SqliteTransaction? tx, Guid agentId)
    {
        using var select = Command(tx, $"SELECT {Columns} FROM agent WHERE agent=$id", ("$id", Key(agentId)));
        using var row = select.ExecuteReader();
        if (!row.Read()) throw new ContractException(ErrorCode.NotFound);
        return new(ReadEntry(row), row.GetString(5));
    }

    public InventoryEntry SetEnabled(InventoryEntry entry, bool enabled)
    {
        lock (gate)
        {
            using var tx = db.BeginTransaction();
            var current = Get(tx, entry.AgentId).Entry;
            if (current.Revision != entry.Revision) throw new ContractException(ErrorCode.StaleVersion);
            if (current.Enabled == enabled) { tx.Commit(); return current; }
            if (current.Revision == Wire.MaxExactInteger) throw new ContractException(ErrorCode.Conflict);
            using var update = Command(tx, "UPDATE agent SET enabled=$enabled, revision=revision+1 WHERE agent=$id",
                ("$enabled", enabled ? 1 : 0), ("$id", Key(entry.AgentId)));
            update.ExecuteNonQuery();
            var next = current with { Revision = current.Revision + 1, Enabled = enabled };
            Record(tx, next, enabled ? RegistryChange.Enabled : RegistryChange.Disabled);
            tx.Commit();
            return next;
        }
    }

    void Record(SqliteTransaction tx, InventoryEntry entry, RegistryChange change)
    {
        using var insert = Command(tx, "INSERT INTO audit (agent,revision,actor,change) VALUES ($id,$version,$actor,$change)",
            ("$id", Key(entry.AgentId)), ("$version", entry.Revision), ("$actor", Key(operatorId)), ("$change", (int)change));
        insert.ExecuteNonQuery();
    }

    public void RequireCurrent(IEnumerable<InventoryEntry> entries)
    {
        lock (gate)
        {
            using var tx = db.BeginTransaction(deferred: true);
            foreach (var entry in entries)
                if (Get(tx, entry.AgentId).Entry.Revision != entry.Revision)
                    throw new ContractException(ErrorCode.StaleVersion);
            tx.Commit();
        }
    }

    public IReadOnlyList<InventoryEntry> List(Guid? after, int limit)
    {
        lock (gate)
        {
            using var query = Command(null, $"SELECT {Columns} FROM agent WHERE agent > $after ORDER BY agent LIMIT $limit",
                ("$after", after?.ToString("N") ?? ""), ("$limit", limit));
            using var rows = query.ExecuteReader();
            var list = new List<InventoryEntry>();
            while (rows.Read()) list.Add(ReadEntry(rows));
            return list;
        }
    }

    public IReadOnlyList<AuditEntry> Audit(long after, int limit)
    {
        lock (gate)
        {
            using var query = Command(null, "SELECT sequence,actor,agent,revision,change FROM audit WHERE sequence>$after ORDER BY sequence LIMIT $limit",
                ("$after", after), ("$limit", limit));
            using var rows = query.ExecuteReader();
            var list = new List<AuditEntry>();
            while (rows.Read()) list.Add(new(rows.GetInt64(0), rows.GetGuid(1), rows.GetGuid(2),
                rows.GetInt64(3), (RegistryChange)rows.GetInt32(4)));
            return list;
        }
    }

    static InventoryEntry ReadEntry(SqliteDataReader row) =>
        new(row.GetGuid(0), row.GetGuid(1), row.GetGuid(2), row.GetInt64(3), row.GetBoolean(4));

    SqliteCommand Command(SqliteTransaction? tx, string sql, params (string Name, object Value)[] parameters)
    {
        var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        foreach (var parameter in parameters) command.Parameters.AddWithValue(parameter.Name, parameter.Value);
        return command;
    }

    static string Key(Guid id) => id.ToString("N");
}
