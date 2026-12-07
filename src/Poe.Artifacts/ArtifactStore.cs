using System.Data;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Poe.Contracts;

namespace Poe.Artifacts;

public enum ArtifactKind { Report, Diff, Finding }
public enum ArtifactAction { Publish, Read, Export, Retire }
public sealed record ArtifactOrigin(Guid ProjectId, Guid RoomId, Guid TurnId, ArtifactKind Kind);
public sealed record ArtifactDescription(ArtifactRef Reference, ArtifactOrigin Origin, Guid PublishedBy, DateTimeOffset ExpiresUtc);

// A trusted host supplies the authenticated caller, an already-open private database and a current
// policy decision. No filename, grant or export destination comes from a provider or a room message.
public sealed class ArtifactStore
{
    public const int MaxBytes = 1024 * 1024;
    const int DatabaseId = 0x50415231; // PAR1
    readonly SqliteConnection db;
    readonly Func<Caller, ArtifactOrigin, ArtifactAction, ArtifactRef, bool> authorize;
    readonly TimeProvider clock;
    readonly object gate = new();

    public ArtifactStore(SqliteConnection privateDatabase,
        Func<Caller, ArtifactOrigin, ArtifactAction, ArtifactRef, bool> authorize,
        TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(authorize);
        if (privateDatabase?.State != ConnectionState.Open)
            throw new ArgumentException("Supply an open private artifact database.");
        this.db = privateDatabase;
        this.authorize = authorize;
        this.clock = clock ?? TimeProvider.System;
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        long Number(string sql)
        {
            cmd.CommandText = sql;
            return (long)cmd.ExecuteScalar()!;
        }
        long owner = Number("PRAGMA application_id"), version = Number("PRAGMA user_version");
        if (owner == 0 && version == 0 && Number("SELECT count(*) FROM sqlite_schema") == 0)
        {
            cmd.CommandText = $"""
                CREATE TABLE artifacts(
                    id TEXT PRIMARY KEY NOT NULL, digest TEXT NOT NULL, project TEXT NOT NULL,
                    room TEXT NOT NULL, turn TEXT NOT NULL, kind INTEGER NOT NULL,
                    author TEXT NOT NULL, expires INTEGER NOT NULL, content BLOB,
                    CHECK(content IS NULL OR length(content) BETWEEN 1 AND {MaxBytes})
                ) STRICT;
                PRAGMA application_id={DatabaseId}; PRAGMA user_version=1;
                """;
            cmd.ExecuteNonQuery();
        }
        else if (owner != DatabaseId || version != 1)
            throw new InvalidDataException("Unsupported artifact database.");
        tx.Commit();
    }

    static void Validate(Caller caller, ArtifactOrigin origin)
    {
        if (caller?.ActorId is null || caller.ActorId == Guid.Empty || origin is null ||
            origin.ProjectId == Guid.Empty || origin.RoomId == Guid.Empty || origin.TurnId == Guid.Empty ||
            !Enum.IsDefined(origin.Kind)) throw new ArgumentException("Invalid artifact scope or identity.");
    }

    void Demand(Caller caller, ArtifactOrigin origin, ArtifactAction action, ArtifactRef reference)
    {
        if (!authorize(caller, origin, action, reference)) throw Refused();
    }

    static UnauthorizedAccessException Refused() => new("Artifact is unavailable for this operation.");
    static string Digest(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content));

    public ArtifactRef Publish(Caller caller, ArtifactOrigin origin, ReadOnlySpan<byte> content, int retentionDays)
    {
        Validate(caller, origin);
        if (content.Length is < 1 or > MaxBytes || retentionDays is < 1 or > 90)
            throw new ArgumentOutOfRangeException(nameof(content), "Artifacts require 1 byte to 1 MiB and 1 to 90 days.");
        var snapshot = content.ToArray();
        var reference = new ArtifactRef(Guid.NewGuid(), Digest(snapshot));
        lock (gate)
        {
            Demand(caller, origin, ArtifactAction.Publish, reference);
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                INSERT INTO artifacts(id,digest,project,room,turn,kind,author,expires,content)
                VALUES($id,$digest,$project,$room,$turn,$kind,$author,$expires,$content)
                """;
            Bind(cmd, origin, reference);
            cmd.Parameters.AddWithValue("$author", caller.ActorId.ToString("D"));
            cmd.Parameters.AddWithValue("$expires", clock.GetUtcNow().AddDays(retentionDays).ToUnixTimeMilliseconds());
            cmd.Parameters.AddWithValue("$content", snapshot);
            cmd.ExecuteNonQuery();
        }
        return reference;
    }

    static void Bind(SqliteCommand cmd, ArtifactOrigin origin, ArtifactRef reference)
    {
        cmd.Parameters.AddWithValue("$id", reference.ArtifactId.ToString("D"));
        cmd.Parameters.AddWithValue("$digest", reference.Sha256);
        cmd.Parameters.AddWithValue("$project", origin.ProjectId.ToString("D"));
        cmd.Parameters.AddWithValue("$room", origin.RoomId.ToString("D"));
        cmd.Parameters.AddWithValue("$turn", origin.TurnId.ToString("D"));
        cmd.Parameters.AddWithValue("$kind", (int)origin.Kind);
    }

    const string Match = "id=$id AND digest=$digest AND project=$project AND room=$room AND turn=$turn AND kind=$kind";
    public ArtifactDescription Describe(Caller caller, Guid project, Guid room, ArtifactRef reference)
    {
        if (caller?.ActorId is null || caller.ActorId == Guid.Empty || project == Guid.Empty || room == Guid.Empty)
            throw new ArgumentException("Invalid artifact scope or identity.");
        reference.Validate();
        lock (gate)
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                SELECT turn,kind,author,expires FROM artifacts WHERE project=$project AND room=$room AND
                id=$id AND digest=$digest AND content IS NOT NULL AND expires>$now
                """;
            cmd.Parameters.AddWithValue("$project", project.ToString("D"));
            cmd.Parameters.AddWithValue("$room", room.ToString("D"));
            cmd.Parameters.AddWithValue("$id", reference.ArtifactId.ToString("D"));
            cmd.Parameters.AddWithValue("$digest", reference.Sha256);
            cmd.Parameters.AddWithValue("$now", clock.GetUtcNow().ToUnixTimeMilliseconds());
            using var row = cmd.ExecuteReader();
            if (!row.Read()) throw Refused();
            var origin = new ArtifactOrigin(project, room, Guid.ParseExact(row.GetString(0), "D"), (ArtifactKind)row.GetInt32(1));
            Validate(caller, origin);
            Demand(caller, origin, ArtifactAction.Read, reference);
            return new(reference, origin, Guid.ParseExact(row.GetString(2), "D"),
                DateTimeOffset.FromUnixTimeMilliseconds(row.GetInt64(3)));
        }
    }

    public byte[] Read(Caller caller, ArtifactOrigin origin, ArtifactRef reference) =>
        Load(caller, origin, reference, ArtifactAction.Read);

    public byte[] Export(Caller caller, ArtifactOrigin origin, ArtifactRef reference) =>
        Load(caller, origin, reference, ArtifactAction.Export);

    byte[] Load(Caller caller, ArtifactOrigin origin, ArtifactRef reference, ArtifactAction action)
    {
        Validate(caller, origin);
        reference.Validate();
        lock (gate)
        {
            Demand(caller, origin, action, reference);
            using var cmd = db.CreateCommand();
            cmd.CommandText = $"SELECT content FROM artifacts WHERE {Match} AND expires>$now AND length(content) BETWEEN 1 AND {MaxBytes}";
            Bind(cmd, origin, reference);
            cmd.Parameters.AddWithValue("$now", clock.GetUtcNow().ToUnixTimeMilliseconds());
            if (cmd.ExecuteScalar() is not byte[] bytes) throw Refused();
            if (!string.Equals(Digest(bytes), reference.Sha256, StringComparison.Ordinal))
                throw new InvalidDataException("Artifact content did not match its approved SHA-256.");
            return bytes;
        }
    }

    public void Retire(Caller caller, ArtifactOrigin origin, ArtifactRef reference)
    {
        Validate(caller, origin);
        reference.Validate();
        lock (gate)
        {
            Demand(caller, origin, ArtifactAction.Retire, reference);
            using var cmd = db.CreateCommand();
            cmd.CommandText = $"UPDATE artifacts SET content=NULL WHERE {Match}";
            Bind(cmd, origin, reference);
            if (cmd.ExecuteNonQuery() != 1) throw Refused();
        }
    }

    // Host maintenance discards expired payloads while keeping their provenance and digest.
    public int SweepExpired()
    {
        lock (gate)
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = "UPDATE artifacts SET content=NULL WHERE content IS NOT NULL AND expires<=$now";
            cmd.Parameters.AddWithValue("$now", clock.GetUtcNow().ToUnixTimeMilliseconds());
            return cmd.ExecuteNonQuery();
        }
    }
}
