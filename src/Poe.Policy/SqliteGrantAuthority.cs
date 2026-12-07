using System.Collections.Immutable;
using System.Data;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Poe.Contracts;

namespace Poe.Policy;

// Durable SQLite-backed grant and revocation authority (S4).
// Persists the monotonic high-water revision mark, every grant, every revocation, and
// per-(room, agent) revocation watermarks in a write transaction (BEGIN IMMEDIATE) before
// acknowledging any change. Survives host restart without resetting GrantRevision to 1,
// preventing pre-restart approvals or revoked grants from being resurrected.
public sealed class SqliteGrantAuthority : IGrantAuthority
{
    const int ApplicationId = 0x504F4C31; // POL1
    const int FormatVersion = 1;

    readonly SqliteConnection db;
    readonly object gate = new();

    public SqliteGrantAuthority(SqliteConnection privateDatabase)
    {
        if (privateDatabase?.State != ConnectionState.Open)
            throw new ArgumentException("Supply an open private policy database.", nameof(privateDatabase));
        db = privateDatabase;

        lock (gate)
        {
            using var tx = db.BeginTransaction(deferred: false);
            long appId = ScalarInt64(tx, "PRAGMA application_id");
            long version = ScalarInt64(tx, "PRAGMA user_version");
            if (appId == 0 && version == 0)
            {
                if (ScalarInt64(tx, "SELECT count(*) FROM sqlite_schema") != 0)
                    throw new ContractException(ErrorCode.UnsupportedVersion);

                using var create = Command(tx, $"""
                    CREATE TABLE policy_meta (
                        singleton INTEGER PRIMARY KEY CHECK(singleton = 1),
                        high_water_revision INTEGER NOT NULL CHECK(high_water_revision BETWEEN 0 AND {Wire.MaxExactInteger})
                    ) STRICT;
                    INSERT INTO policy_meta VALUES (1, 0);

                    CREATE TABLE grants (
                        grant_id TEXT PRIMARY KEY NOT NULL,
                        room_id TEXT NOT NULL,
                        turn_id TEXT,
                        agent_id TEXT,
                        policy_version TEXT NOT NULL,
                        revision INTEGER NOT NULL CHECK(revision BETWEEN 1 AND {Wire.MaxExactInteger}),
                        expires_ms INTEGER NOT NULL,
                        revoked INTEGER NOT NULL CHECK(revoked IN (0, 1)),
                        capabilities_json TEXT NOT NULL,
                        resources_json TEXT NOT NULL
                    ) STRICT;
                    CREATE INDEX idx_grants_room ON grants(room_id, revoked);

                    CREATE TABLE scope_revisions (
                        room_id TEXT NOT NULL,
                        agent_key TEXT NOT NULL,
                        revision INTEGER NOT NULL CHECK(revision BETWEEN 1 AND {Wire.MaxExactInteger}),
                        PRIMARY KEY(room_id, agent_key)
                    ) STRICT;

                    CREATE TABLE agent_revocations (
                        room_id TEXT NOT NULL,
                        agent_id TEXT NOT NULL,
                        revoked_before INTEGER NOT NULL CHECK(revoked_before BETWEEN 1 AND {Wire.MaxExactInteger}),
                        PRIMARY KEY(room_id, agent_id)
                    ) STRICT;

                    PRAGMA application_id = {ApplicationId};
                    PRAGMA user_version = {FormatVersion};
                    """);
                create.ExecuteNonQuery();
            }
            else if (appId != ApplicationId || version != FormatVersion)
            {
                throw new ContractException(ErrorCode.UnsupportedVersion);
            }
            else
            {
                long highWater = ScalarInt64(tx, "SELECT high_water_revision FROM policy_meta WHERE singleton = 1");
                long maxStored = ScalarInt64(tx, """
                    SELECT MAX(v) FROM (
                        SELECT COALESCE(MAX(revision), 0) AS v FROM grants
                        UNION ALL
                        SELECT COALESCE(MAX(revision), 0) AS v FROM scope_revisions
                        UNION ALL
                        SELECT COALESCE(MAX(revoked_before), 0) AS v FROM agent_revocations
                    )
                    """);
                if (highWater < maxStored)
                    throw new ContractException(ErrorCode.InvalidState);
            }
            tx.Commit();
        }
    }

    public PolicyGrant Issue(
        GrantScope scope,
        ImmutableArray<string> capabilities,
        ImmutableArray<ResourceScope> resources,
        string policyVersion,
        DateTimeOffset expiresUtc)
    {
        if (scope is null) throw new ContractException(ErrorCode.InvalidInput);
        scope.Validate();
        var canonicalCaps = PolicyCapabilities.Canonical(capabilities);
        var resourceList = resources.IsDefault ? ImmutableArray<ResourceScope>.Empty : resources;

        // Pre-validate shape before opening a write transaction so invalid inputs touch nothing.
        var candidateId = Guid.NewGuid();
        var preview = new PolicyGrant(candidateId, scope, canonicalCaps, resourceList, policyVersion, 1, expiresUtc);
        preview.Validate();

        lock (gate)
        {
            using var tx = db.BeginTransaction(deferred: false);
            long rev = BumpRevisionLocked(tx, scope.RoomId, scope.AgentId);
            var grant = preview with { Revision = rev };
            grant.Validate();

            using var insert = Command(tx, """
                INSERT INTO grants(grant_id, room_id, turn_id, agent_id, policy_version, revision, expires_ms, revoked, capabilities_json, resources_json)
                VALUES($id, $room, $turn, $agent, $pv, $rev, $exp, 0, $caps, $res)
                """,
                ("$id", Key(grant.GrantId)),
                ("$room", Key(scope.RoomId)),
                ("$turn", scope.TurnId is { } t ? Key(t) : DBNull.Value),
                ("$agent", scope.AgentId is { } a ? Key(a) : DBNull.Value),
                ("$pv", grant.PolicyVersion),
                ("$rev", grant.Revision),
                ("$exp", grant.ExpiresUtc.ToUnixTimeMilliseconds()),
                ("$caps", JsonSerializer.Serialize(grant.Capabilities)),
                ("$res", JsonSerializer.Serialize(grant.Resources)));
            insert.ExecuteNonQuery();
            tx.Commit();
            return grant;
        }
    }

    public long RevokeGrant(Guid grantId)
    {
        if (grantId == Guid.Empty) throw new ContractException(ErrorCode.InvalidInput);
        lock (gate)
        {
            using var tx = db.BeginTransaction(deferred: false);
            Guid roomId;
            Guid? agentId;
            using (var lookup = Command(tx, "SELECT room_id, agent_id FROM grants WHERE grant_id = $id", ("$id", Key(grantId))))
            using (var row = lookup.ExecuteReader())
            {
                if (!row.Read()) throw new ContractException(ErrorCode.NotFound);
                roomId = Guid.ParseExact(row.GetString(0), "D");
                agentId = row.IsDBNull(1) ? null : Guid.ParseExact(row.GetString(1), "D");
            }

            using var update = Command(tx, "UPDATE grants SET revoked = 1 WHERE grant_id = $id", ("$id", Key(grantId)));
            update.ExecuteNonQuery();
            long rev = BumpRevisionLocked(tx, roomId, agentId);
            tx.Commit();
            return rev;
        }
    }

    public long RevokeScope(Guid roomId, Guid? agentId = null)
    {
        if (roomId == Guid.Empty || agentId == Guid.Empty) throw new ContractException(ErrorCode.InvalidInput);
        lock (gate)
        {
            using var tx = db.BeginTransaction(deferred: false);
            long rev = BumpRevisionLocked(tx, roomId, agentId);
            if (agentId is null)
            {
                using var update = Command(tx, "UPDATE grants SET revoked = 1 WHERE room_id = $room", ("$room", Key(roomId)));
                update.ExecuteNonQuery();
            }
            else
            {
                using var update = Command(tx, "UPDATE grants SET revoked = 1 WHERE room_id = $room AND agent_id = $agent",
                    ("$room", Key(roomId)), ("$agent", Key(agentId.Value)));
                update.ExecuteNonQuery();

                using var watermark = Command(tx, """
                    INSERT INTO agent_revocations(room_id, agent_id, revoked_before) VALUES($room, $agent, $rev)
                    ON CONFLICT(room_id, agent_id) DO UPDATE SET revoked_before = excluded.revoked_before
                    """, ("$room", Key(roomId)), ("$agent", Key(agentId.Value)), ("$rev", rev));
                watermark.ExecuteNonQuery();
            }
            tx.Commit();
            return rev;
        }
    }

    public bool IsRevoked(Guid grantId)
    {
        if (grantId == Guid.Empty) return false;
        lock (gate)
        {
            using var tx = db.BeginTransaction(deferred: true);
            using var cmd = Command(tx, "SELECT revoked FROM grants WHERE grant_id = $id", ("$id", Key(grantId)));
            return cmd.ExecuteScalar() is long flag && flag == 1;
        }
    }

    public long HighWaterRevision()
    {
        lock (gate)
        {
            using var tx = db.BeginTransaction(deferred: true);
            return ScalarInt64(tx, "SELECT high_water_revision FROM policy_meta WHERE singleton = 1");
        }
    }

    public long CurrentRevision(Guid roomId, Guid? agentId = null)
    {
        if (roomId == Guid.Empty || agentId == Guid.Empty) throw new ContractException(ErrorCode.InvalidInput);
        lock (gate)
        {
            using var tx = db.BeginTransaction(deferred: true);
            return CurrentRevisionLocked(tx, roomId, agentId);
        }
    }

    public ActiveGrantSnapshot GetActiveSnapshot(GrantScope target, DateTimeOffset now)
    {
        if (target is null) throw new ContractException(ErrorCode.InvalidInput);
        target.Validate();

        lock (gate)
        {
            // Single consistent DEFERRED read transaction returns grants + exact revision atomically.
            using var tx = db.BeginTransaction(deferred: true);
            long rev = CurrentRevisionLocked(tx, target.RoomId, target.AgentId);
            long revokedCutoff = 0;
            if (target.AgentId.HasValue)
            {
                using var wm = Command(tx, "SELECT revoked_before FROM agent_revocations WHERE room_id = $room AND agent_id = $agent",
                    ("$room", Key(target.RoomId)), ("$agent", Key(target.AgentId.Value)));
                if (wm.ExecuteScalar() is long cutoff) revokedCutoff = cutoff;
            }

            long nowMs = now.ToUnixTimeMilliseconds();
            using var select = Command(tx, """
                SELECT grant_id, room_id, turn_id, agent_id, policy_version, revision, expires_ms, capabilities_json, resources_json
                FROM grants
                WHERE room_id = $room AND revoked = 0 AND revision > $cutoff AND expires_ms > $now
                ORDER BY grant_id
                """,
                ("$room", Key(target.RoomId)),
                ("$cutoff", revokedCutoff),
                ("$now", nowMs));

            var builder = ImmutableArray.CreateBuilder<PolicyGrant>();
            using var row = select.ExecuteReader();
            while (row.Read())
            {
                Guid grantId = Guid.ParseExact(row.GetString(0), "D");
                Guid roomId = Guid.ParseExact(row.GetString(1), "D");
                Guid? turnId = row.IsDBNull(2) ? null : Guid.ParseExact(row.GetString(2), "D");
                Guid? agentId = row.IsDBNull(3) ? null : Guid.ParseExact(row.GetString(3), "D");
                var scope = new GrantScope(roomId, turnId, agentId);
                if (!scope.Covers(target)) continue;

                string pv = row.GetString(4);
                long grantRev = row.GetInt64(5);
                DateTimeOffset exp = DateTimeOffset.FromUnixTimeMilliseconds(row.GetInt64(6));
                var caps = JsonSerializer.Deserialize<ImmutableArray<string>>(row.GetString(7));
                var resources = JsonSerializer.Deserialize<ImmutableArray<ResourceScope>>(row.GetString(8));

                var grant = new PolicyGrant(grantId, scope, caps, resources, pv, grantRev, exp);
                grant.Validate();
                if (grant.IsLive(now)) builder.Add(grant);
            }

            return new ActiveGrantSnapshot(builder.ToImmutable(), rev);
        }
    }

    public ImmutableArray<PolicyGrant> GetActiveGrants(GrantScope target, DateTimeOffset now) =>
        GetActiveSnapshot(target, now).Grants;

    long CurrentRevisionLocked(SqliteTransaction tx, Guid roomId, Guid? agentId)
    {
        long roomRev = 0;
        using (var roomCmd = Command(tx, "SELECT revision FROM scope_revisions WHERE room_id = $room AND agent_key = ''", ("$room", Key(roomId))))
        {
            if (roomCmd.ExecuteScalar() is long r) roomRev = r;
        }
        long agentRev = 0;
        if (agentId.HasValue)
        {
            using var agentCmd = Command(tx, "SELECT revision FROM scope_revisions WHERE room_id = $room AND agent_key = $agent",
                ("$room", Key(roomId)), ("$agent", Key(agentId.Value)));
            if (agentCmd.ExecuteScalar() is long a) agentRev = a;
        }
        return Math.Max(roomRev, agentRev);
    }

    long BumpRevisionLocked(SqliteTransaction tx, Guid roomId, Guid? agentId)
    {
        long current = ScalarInt64(tx, "SELECT high_water_revision FROM policy_meta WHERE singleton = 1");
        if (current >= Wire.MaxExactInteger) throw new ContractException(ErrorCode.Conflict);
        long next = current + 1;

        using (var bumpMeta = Command(tx, "UPDATE policy_meta SET high_water_revision = $next WHERE singleton = 1", ("$next", next)))
            bumpMeta.ExecuteNonQuery();

        string agentKey = agentId is { } id ? Key(id) : "";
        using (var upsert = Command(tx, """
            INSERT INTO scope_revisions(room_id, agent_key, revision) VALUES($room, $agent, $rev)
            ON CONFLICT(room_id, agent_key) DO UPDATE SET revision = excluded.revision
            """, ("$room", Key(roomId)), ("$agent", agentKey), ("$rev", next)))
            upsert.ExecuteNonQuery();

        if (agentId is null)
        {
            // A room-wide revision bump also invalidates every agent-specific revision in that room.
            using var bumpAll = Command(tx, "UPDATE scope_revisions SET revision = $rev WHERE room_id = $room",
                ("$rev", next), ("$room", Key(roomId)));
            bumpAll.ExecuteNonQuery();
        }

        return next;
    }

    long ScalarInt64(SqliteTransaction tx, string sql)
    {
        using var cmd = Command(tx, sql);
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    SqliteCommand Command(SqliteTransaction tx, string sql, params (string Name, object Value)[] parameters)
    {
        var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        return cmd;
    }

    static string Key(Guid id) => id.ToString("D");
}
