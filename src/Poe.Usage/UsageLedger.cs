using System.Data;
using System.Numerics;
using Poe.Contracts;
using Microsoft.Data.Sqlite;

namespace Poe.Usage;

public enum BudgetDimension { Room, Provider }
public enum Admission { Granted, AlreadyRecorded, Denied }
public enum Evidence { Reported, Estimated, Unavailable, PartiallyReported }
public sealed record UsageScope(Guid Project, Guid Room, Guid Provider);
public sealed record UsageTotals(BigInteger ReportedTokens, BigInteger EstimatedTokens, long UnavailableTurns,
    long OpenReservations, BigInteger BudgetConsumed);

// Private host accounting only. No provider credentials, paid route, or subscription balance is inferred here.
public sealed class UsageLedger
{
    public const long MaxTokens = 1_000_000_000;
    const int DatabaseId = 0x50555331; // PUS1
    readonly SqliteConnection db;
    readonly object gate = new();

    public UsageLedger(SqliteConnection privateDatabase)
    {
        if (privateDatabase?.State != ConnectionState.Open)
            throw new ArgumentException("Supply an open private usage database.");
        db = privateDatabase;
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
                CREATE TABLE budgets(project TEXT, dimension INTEGER, id TEXT, cap INTEGER NOT NULL,
                    PRIMARY KEY(project,dimension,id)) STRICT;
                CREATE TABLE turns(id TEXT PRIMARY KEY NOT NULL, project TEXT NOT NULL, room TEXT NOT NULL,
                    provider TEXT NOT NULL, ceiling INTEGER NOT NULL, evidence INTEGER, tokens INTEGER,
                    charged INTEGER NOT NULL) STRICT;
                CREATE INDEX by_room ON turns(project,room);
                CREATE INDEX by_provider ON turns(project,provider);
                PRAGMA application_id={DatabaseId}; PRAGMA user_version=1;
                """;
            cmd.ExecuteNonQuery();
        }
        else if (owner != DatabaseId || version != 1)
            throw new InvalidDataException("Unsupported usage database.");
        tx.Commit();
    }

    static void Id(Guid id)
    {
        if (id == Guid.Empty) throw new ArgumentException("Empty usage identity.");
    }

    static SqliteCommand Command(SqliteTransaction tx, string sql, params (string, object?)[] parameters)
    {
        var cmd = tx.Connection!.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters)
            cmd.Parameters.AddWithValue(name, value is Guid id ? id.ToString("D") : value ?? DBNull.Value);
        return cmd;
    }

    static string Column(BudgetDimension dimension) => dimension switch
    {
        BudgetDimension.Room => "room",
        BudgetDimension.Provider => "provider",
        _ => throw new ArgumentOutOfRangeException(nameof(dimension))
    };

    // Operator-only input supplied by the host. A missing cap or a zero cap admits no work.
    public void SetBudget(Guid project, BudgetDimension dimension, Guid id, long cap)
    {
        Id(project); Id(id);
        _ = Column(dimension);
        if (cap is < 0 or > MaxTokens) throw new ArgumentOutOfRangeException(nameof(cap));
        lock (gate)
        {
            using var tx = db.BeginTransaction();
            using var set = Command(tx, """
                INSERT INTO budgets VALUES($project,$dim,$id,$cap)
                ON CONFLICT(project,dimension,id) DO UPDATE SET cap=excluded.cap
                """, ("$project", project), ("$dim", (int)dimension), ("$id", id), ("$cap", cap));
            set.ExecuteNonQuery();
            tx.Commit();
        }
    }

    static bool HasCapacity(SqliteTransaction tx, Guid project, BudgetDimension dimension, Guid id, long ceiling)
    {
        using var cmd = Command(tx, $"""
            SELECT cap - (SELECT COALESCE(SUM(MIN(charged,$maxBudget)),0) FROM turns WHERE project=$project AND {Column(dimension)}=$id)
            FROM budgets WHERE project=$project AND dimension=$dim AND id=$id
            """, ("$project", project), ("$dim", (int)dimension), ("$id", id), ("$maxBudget", MaxTokens));
        return cmd.ExecuteScalar() is long remaining && remaining >= ceiling;
    }

    public Admission Reserve(Guid turn, UsageScope scope, long ceiling)
    {
        Id(turn); Id(scope.Project); Id(scope.Room); Id(scope.Provider);
        if (ceiling is < 1 or > MaxTokens) throw new ArgumentOutOfRangeException(nameof(ceiling));
        lock (gate)
        {
            // IMMEDIATE holds the SQLite writer lock across both checks and the insert, even across host connections.
            using var tx = db.BeginTransaction(deferred: false);
            using (var lookup = Command(tx, "SELECT project,room,provider,ceiling FROM turns WHERE id=$turn", ("$turn", turn)))
            using (var row = lookup.ExecuteReader())
            {
                if (row.Read())
                {
                    if (row.GetString(0) != scope.Project.ToString("D") || row.GetString(1) != scope.Room.ToString("D") ||
                        row.GetString(2) != scope.Provider.ToString("D") || row.GetInt64(3) != ceiling)
                        throw new InvalidOperationException("Turn already recorded with different reservation.");
                    return Admission.AlreadyRecorded;
                }
            }
            if (!HasCapacity(tx, scope.Project, BudgetDimension.Room, scope.Room, ceiling) ||
                !HasCapacity(tx, scope.Project, BudgetDimension.Provider, scope.Provider, ceiling))
                return Admission.Denied;
            using var insert = Command(tx, """
                INSERT INTO turns(id,project,room,provider,ceiling,charged) VALUES($turn,$project,$room,$provider,$n,$n)
                """, ("$turn", turn), ("$project", scope.Project), ("$room", scope.Room),
                ("$provider", scope.Provider), ("$n", ceiling));
            insert.ExecuteNonQuery();
            tx.Commit();
            return Admission.Granted;
        }
    }

    public void SettleVendorUsage(Guid turn, UsageScope scope, TokenUsage? usage)
    {
        usage?.Validate();
        if (usage is null) Settle(turn, scope, Evidence.Unavailable, null);
        else if (usage is { InputTokens: long input, OutputTokens: long output })
            Settle(turn, scope, Evidence.Reported, checked(input + output));
        else Settle(turn, scope, Evidence.PartiallyReported, usage.InputTokens ?? usage.OutputTokens);
    }

    public void Settle(Guid turn, UsageScope scope, Evidence evidence, long? tokens)
    {
        Id(turn); Id(scope.Project); Id(scope.Room); Id(scope.Provider);
        if (!Enum.IsDefined(evidence) || (evidence == Evidence.Unavailable) != (tokens is null) ||
            tokens is < 0 or > (2 * Wire.MaxExactInteger)) throw new ArgumentException("Invalid usage evidence.");
        lock (gate)
        {
            using var tx = db.BeginTransaction(deferred: false);
            using var set = Command(tx, """
                UPDATE turns SET evidence=$e,tokens=$n,
                    charged=CASE WHEN $e=$reported THEN $n ELSE MAX(ceiling,COALESCE($n,0)) END
                WHERE id=$turn AND project=$project AND room=$room AND provider=$provider
                AND (evidence IS NULL OR (evidence=$e AND tokens IS $n))
                """, ("$e", (int)evidence), ("$reported", (int)Evidence.Reported), ("$n", tokens),
                ("$turn", turn), ("$project", scope.Project), ("$room", scope.Room), ("$provider", scope.Provider));
            if (set.ExecuteNonQuery() != 1)
                throw new InvalidOperationException("Missing reservation, different scope, or conflicting final usage.");
            tx.Commit();
        }
    }

    public UsageTotals Totals(Guid project, BudgetDimension dimension, Guid id)
    {
        Id(project); Id(id);
        lock (gate)
        {
            using var tx = db.BeginTransaction(deferred: true);
            using var cmd = Command(tx, $"SELECT evidence,tokens,charged FROM turns WHERE project=$project AND {Column(dimension)}=$id",
                ("$project", project), ("$id", id));
            using var row = cmd.ExecuteReader();
            // A valid sequence of large vendor counters can exceed SQLite's signed 64-bit SUM.
            BigInteger reported = 0, estimated = 0, charged = 0;
            long unknown = 0, open = 0;
            while (row.Read())
            {
                charged += row.GetInt64(2);
                if (row.IsDBNull(0)) { open++; continue; }
                switch ((Evidence)row.GetInt32(0))
                {
                    case Evidence.Reported: reported += row.GetInt64(1); break;
                    case Evidence.Estimated: estimated += row.GetInt64(1); break;
                    case Evidence.PartiallyReported: reported += row.GetInt64(1); unknown++; break;
                    case Evidence.Unavailable: unknown++; break;
                    default: throw new InvalidDataException("Unknown stored usage evidence.");
                }
            }
            return new(reported, estimated, unknown, open, charged);
        }
    }
}
