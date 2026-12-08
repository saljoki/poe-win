using System.Numerics;
using Microsoft.Data.Sqlite;
using Poe.Contracts;
using Poe.Usage;

internal static class Program
{
    static void Check(bool condition, string description)
    {
        if (!condition) throw new Exception("FAIL " + description);
        Console.WriteLine("PASS " + description);
    }

    static void Refuses<T>(Action operation, string description) where T : Exception
    {
        try { operation(); }
        catch (T) { Check(true, description); return; }
        throw new Exception("FAIL " + description);
    }

    static SqliteConnection Open(string path)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Pooling = false, Cache = SqliteCacheMode.Private, DefaultTimeout = 5
        }.ToString());
        db.Open();
        return db;
    }

    static UsageScope Scope() => new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());

    static void SetBoth(UsageLedger ledger, UsageScope scope, long cap)
    {
        ledger.SetBudget(scope.Project, BudgetDimension.Room, scope.Room, cap);
        ledger.SetBudget(scope.Project, BudgetDimension.Provider, scope.Provider, cap);
    }

    static bool BothEqual(UsageLedger ledger, UsageScope scope, UsageTotals expected) =>
        ledger.Totals(scope.Project, BudgetDimension.Room, scope.Room) == expected &&
        ledger.Totals(scope.Project, BudgetDimension.Provider, scope.Provider) == expected;

    static void MissingBudgets(string path)
    {
        using var db = Open(path);
        var ledger = new UsageLedger(db);
        foreach (var dimension in new[] { BudgetDimension.Room, BudgetDimension.Provider })
        {
            var scope = Scope();
            var turn = Guid.NewGuid();
            Check(ledger.Reserve(turn, scope, 1) == Admission.Denied, $"absent budgets refuse work ({dimension})");
            var id = dimension == BudgetDimension.Room ? scope.Room : scope.Provider;
            ledger.SetBudget(scope.Project, dimension, id, 10);
            Check(ledger.Reserve(turn, scope, 1) == Admission.Denied, $"a {dimension} budget alone refuses work");
            var other = dimension == BudgetDimension.Room ? BudgetDimension.Provider : BudgetDimension.Room;
            ledger.SetBudget(scope.Project, other, other == BudgetDimension.Provider ? scope.Provider : scope.Room, 0);
            Check(ledger.Reserve(turn, scope, 1) == Admission.Denied && BothEqual(ledger, scope, new(0, 0, 0, 0, 0)),
                $"an explicit zero {other} cap refuses work without recording a charge");
            SetBoth(ledger, scope, 1);
            Check(ledger.Reserve(turn, scope, 1) == Admission.Granted, "a previously denied turn can retry after a cap is granted");
        }
    }

    static void Accounting(string path)
    {
        var scope = Scope();
        var pending = Guid.NewGuid();
        var estimated = Guid.NewGuid();
        using (var db = Open(path))
        {
            var ledger = new UsageLedger(db);
            SetBoth(ledger, scope, 100);
            Check(ledger.Reserve(pending, scope, 20) == Admission.Granted &&
                ledger.Reserve(pending, scope, 20) == Admission.AlreadyRecorded && BothEqual(ledger, scope, new(0, 0, 0, 1, 20)),
                "an open reservation consumes its ceiling exactly once");
            var unknown = Guid.NewGuid();
            Check(ledger.Reserve(unknown, scope, 30) == Admission.Granted &&
                ledger.Reserve(estimated, scope, 40) == Admission.Granted, "separate turns can reserve against remaining capacity");
            ledger.Settle(unknown, scope, Evidence.Unavailable, null);
            ledger.Settle(unknown, scope, Evidence.Unavailable, null);
            ledger.Settle(estimated, scope, Evidence.Estimated, 4);
            ledger.Settle(estimated, scope, Evidence.Estimated, 4);
            Check(BothEqual(ledger, scope, new(0, 4, 1, 1, 90)) &&
                ledger.Reserve(Guid.NewGuid(), scope, 11) == Admission.Denied,
                "unknown usage retains its ceiling and a smaller estimate releases no headroom");
        }
        using var reopened = Open(path);
        var restarted = new UsageLedger(reopened);
        Check(BothEqual(restarted, scope, new(0, 4, 1, 1, 90)) && restarted.Reserve(pending, scope, 20) == Admission.AlreadyRecorded &&
            restarted.Reserve(estimated, scope, 40) == Admission.AlreadyRecorded,
            "reopening the file preserves caps, in-flight turns, settled totals and replay identity");
        restarted.Settle(pending, scope, Evidence.Reported, 3);
        restarted.Settle(pending, scope, Evidence.Reported, 3);
        Check(BothEqual(restarted, scope, new(3, 4, 1, 0, 73)), "duplicate reported settlement charges once and releases confirmed unused tokens");
        Refuses<InvalidOperationException>(() => restarted.Settle(pending, scope, Evidence.Reported, 4), "a different confirmed total cannot overwrite settlement");
        Refuses<InvalidOperationException>(() => restarted.Settle(estimated, scope, Evidence.Reported, 4), "conflicting evidence kinds cannot overwrite settlement");
        Refuses<InvalidOperationException>(() => restarted.Reserve(pending, scope, 19), "a replay cannot change its ceiling");
        foreach (var other in new[] { scope with { Project = Guid.NewGuid() }, scope with { Room = Guid.NewGuid() }, scope with { Provider = Guid.NewGuid() } })
        {
            Refuses<InvalidOperationException>(() => restarted.Reserve(pending, other, 20), "a replay cannot change project, room or provider");
            Refuses<InvalidOperationException>(() => restarted.Settle(pending, other, Evidence.Reported, 3), "settlement refuses a different scope");
        }
        Refuses<InvalidOperationException>(() => restarted.Settle(Guid.NewGuid(), scope, Evidence.Reported, 0), "settlement cannot mint a reservation");
        Check(BothEqual(restarted, scope, new(3, 4, 1, 0, 73)), "all rejected replays preserve the original totals");
        var exact = Guid.NewGuid();
        Check(restarted.Reserve(exact, scope, 28) == Admission.Denied && restarted.Reserve(exact, scope, 27) == Admission.Granted,
            "the reopened budget admits the exact remainder and refuses one token more");
        restarted.Settle(exact, scope, Evidence.Reported, 0);
        Check(BothEqual(restarted, scope, new(3, 4, 1, 0, 73)), "a reported zero releases the ceiling without creating unknown evidence");

        foreach (var evidence in new[] { Evidence.Estimated, Evidence.Reported })
        {
            var other = scope with { Project = Guid.NewGuid() };
            SetBoth(restarted, other, 10);
            var turn = Guid.NewGuid();
            Check(restarted.Reserve(turn, other, 10) == Admission.Granted, "identical room and provider IDs have independent budgets across projects");
            restarted.Settle(turn, other, evidence, 14);
            var expected = evidence == Evidence.Estimated ? new UsageTotals(0, 14, 0, 0, 14) : new(14, 0, 0, 0, 14);
            Check(BothEqual(restarted, other, expected) && restarted.Reserve(Guid.NewGuid(), other, 1) == Admission.Denied,
                $"excess {evidence} evidence charges the overage and blocks subsequent work");
        }
    }

    static void Race(string path, BudgetDimension contested)
    {
        var one = Scope();
        var two = contested == BudgetDimension.Room ? one with { Provider = Guid.NewGuid() } : one with { Room = Guid.NewGuid() };
        using var first = Open(path);
        using var second = Open(path);
        var a = new UsageLedger(first);
        var b = new UsageLedger(second);
        SetBoth(a, one, 1);
        SetBoth(b, two, 1);
        using var ready = new Barrier(2);
        (Admission, Guid) Reserve(UsageLedger ledger, UsageScope scope)
        {
            if (!ready.SignalAndWait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Reservation race did not rendezvous");
            var turn = Guid.NewGuid();
            return (ledger.Reserve(turn, scope, 1), turn);
        }
        var taskA = Task.Factory.StartNew(() => Reserve(a, one), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        var taskB = Task.Factory.StartNew(() => Reserve(b, two), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Task.WaitAll(taskA, taskB);
        var (resultA, turnA) = taskA.Result;
        var (resultB, turnB) = taskB.Result;
        Check((resultA, resultB) is (Admission.Granted, Admission.Denied) or (Admission.Denied, Admission.Granted),
            $"separate SQLite connections racing for the last {contested} slot admit exactly one");
        var winner = resultA == Admission.Granted ? one : two;
        var loser = resultA == Admission.Denied ? one : two;
        var free = contested == BudgetDimension.Room ? BudgetDimension.Provider : BudgetDimension.Room;
        Check(a.Totals(one.Project, contested, contested == BudgetDimension.Room ? one.Room : one.Provider) == new UsageTotals(0, 0, 0, 1, 1) &&
            b.Totals(loser.Project, free, free == BudgetDimension.Room ? loser.Room : loser.Provider) == new UsageTotals(0, 0, 0, 0, 0),
            $"the winning {contested} reservation is durable and the loser has no partial charge");
        a.Settle(resultA == Admission.Granted ? turnA : turnB, winner, Evidence.Reported, 0);
        Check(b.Reserve(resultA == Admission.Denied ? turnA : turnB, loser, 1) == Admission.Granted,
            $"the losing turn can retry once the {contested} slot is actually free");
    }

    static void VendorEvidence(string path)
    {
        var scope = Scope();
        var partial = Guid.NewGuid();
        using (var db = Open(path))
        {
            var ledger = new UsageLedger(db);
            SetBoth(ledger, scope, 100);
            var outputOnly = Guid.NewGuid();
            var complete = Guid.NewGuid();
            var unknown = Guid.NewGuid();
            foreach (var turn in new[] { partial, outputOnly, complete, unknown })
                Check(ledger.Reserve(turn, scope, 20) == Admission.Granted, "reserve a turn before applying vendor evidence");
            ledger.SettleVendorUsage(partial, scope, new TokenUsage(3, null));
            ledger.SettleVendorUsage(partial, scope, new TokenUsage(3, null));
            Check(BothEqual(ledger, scope, new(3, 0, 1, 3, 80)),
                "a partial input report records known tokens once and keeps the ceiling for missing output");
            ledger.SettleVendorUsage(outputOnly, scope, new TokenUsage(null, 24));
            Check(BothEqual(ledger, scope, new(27, 0, 2, 2, 84)),
                "a partial output report above the ceiling charges at least the reported tokens");
            ledger.SettleVendorUsage(unknown, scope, null);
            Check(BothEqual(ledger, scope, new(27, 0, 3, 1, 84)), "an absent vendor report does not invent a zero or an estimate");
            ledger.SettleVendorUsage(complete, scope, new TokenUsage(2, 5));
            Check(BothEqual(ledger, scope, new(34, 0, 3, 0, 71)),
                "a complete vendor report charges both counters and releases the unused reservation");
        }
        using var resumed = Open(path);
        var after = new UsageLedger(resumed);
        after.SettleVendorUsage(partial, scope, new TokenUsage(3, null));
        Check(BothEqual(after, scope, new(34, 0, 3, 0, 71)), "exact partial vendor replay after restart has no extra charge");
        Refuses<InvalidOperationException>(() => after.SettleVendorUsage(partial, scope, new TokenUsage(4, null)),
            "conflicting partial totals are refused after restart");
        var huge = Guid.NewGuid();
        Check(after.Reserve(huge, scope, 1) == Admission.Granted, "a one-token reservation can record a real vendor overrun");
        var maxBoth = 2 * Wire.MaxExactInteger;
        after.SettleVendorUsage(huge, scope, new TokenUsage(Wire.MaxExactInteger, Wire.MaxExactInteger));
        Check(BothEqual(after, scope, new(maxBoth + 34, 0, 3, 0, maxBoth + 71)) &&
            after.Reserve(Guid.NewGuid(), scope, 1) == Admission.Denied,
            "an exact maximum vendor pair above the cap is recorded and stops later work");

        var bulkScope = Scope();
        SetBoth(after, bulkScope, 513);
        var turns = Enumerable.Range(0, 513).Select(_ => Guid.NewGuid()).ToArray();
        foreach (var turn in turns)
            if (after.Reserve(turn, bulkScope, 1) != Admission.Granted) throw new Exception("in-flight reservation refused");
        foreach (var turn in turns) after.SettleVendorUsage(turn, bulkScope, new TokenUsage(Wire.MaxExactInteger, Wire.MaxExactInteger));
        BigInteger expected = (BigInteger)maxBoth * turns.Length;
        Check(expected > long.MaxValue && BothEqual(after, bulkScope, new(expected, 0, 0, 0, expected)) &&
            after.Reserve(Guid.NewGuid(), bulkScope, 1) == Admission.Denied,
            "many already-running overruns can exceed Int64 in the same room and provider without losing totals or reopening the cap");
    }

    static void Malformed(string path)
    {
        using var db = Open(path);
        var ledger = new UsageLedger(db);
        var scope = Scope();
        var turn = Guid.NewGuid();
        using var closed = new SqliteConnection();
        Refuses<ArgumentException>(() => new UsageLedger(closed), "a closed connection is rejected");
        Refuses<ArgumentException>(() => ledger.Totals(Guid.Empty, BudgetDimension.Room, scope.Room), "empty totals project is refused");
        Refuses<ArgumentException>(() => ledger.SetBudget(scope.Project, BudgetDimension.Provider, Guid.Empty, 1), "empty budget target is refused");
        Refuses<ArgumentOutOfRangeException>(() => ledger.SetBudget(scope.Project, (BudgetDimension)10, scope.Provider, 1), "invalid budget dimension is refused");
        Refuses<ArgumentOutOfRangeException>(() => ledger.Totals(scope.Project, (BudgetDimension)(-1), scope.Room), "invalid totals dimension is refused");
        foreach (var cap in new[] { -1L, UsageLedger.MaxTokens + 1 })
            Refuses<ArgumentOutOfRangeException>(() => ledger.SetBudget(scope.Project, BudgetDimension.Room, scope.Room, cap), "out-of-range cap is refused");
        SetBoth(ledger, scope, UsageLedger.MaxTokens);
        foreach (var invalid in new[] { scope with { Project = Guid.Empty }, scope with { Room = Guid.Empty }, scope with { Provider = Guid.Empty } })
        {
            Refuses<ArgumentException>(() => ledger.Reserve(turn, invalid, 1), "empty reservation scope is refused");
            Refuses<ArgumentException>(() => ledger.Settle(turn, invalid, Evidence.Reported, 0), "empty settlement scope is refused");
        }
        Refuses<ArgumentException>(() => ledger.Reserve(Guid.Empty, scope, 1), "empty turn identity is refused");
        foreach (var ceiling in new[] { 0L, -1L, UsageLedger.MaxTokens + 1 })
            Refuses<ArgumentOutOfRangeException>(() => ledger.Reserve(turn, scope, ceiling), "out-of-range reservation ceiling is refused");
        Check(ledger.Reserve(turn, scope, UsageLedger.MaxTokens) == Admission.Granted, "the maximum legal ceiling and cap are inclusive");
        foreach (var (evidence, amount) in new (Evidence, long?)[] { (Evidence.Reported, null), (Evidence.Estimated, null), (Evidence.Unavailable, 0),
            ((Evidence)88, 1), (Evidence.Reported, -1), (Evidence.Estimated, 2 * Wire.MaxExactInteger + 1) })
            Refuses<ArgumentException>(() => ledger.Settle(turn, scope, evidence, amount), "malformed evidence is refused");
        Check(BothEqual(ledger, scope, new(0, 0, 0, 1, UsageLedger.MaxTokens)),
            "malformed settlements leave the full reservation open");
        ledger.Settle(turn, scope, Evidence.Reported, UsageLedger.MaxTokens);
        Check(BothEqual(ledger, scope, new(UsageLedger.MaxTokens, 0, 0, 0, UsageLedger.MaxTokens)),
            "the maximum legal reported usage is inclusive");
    }

    static void Schema(string path)
    {
        using var db = Open(path);
        using var foreign = db.CreateCommand();
        foreign.CommandText = "CREATE TABLE previous(value TEXT); INSERT INTO previous VALUES('keep')";
        foreign.ExecuteNonQuery();
        Refuses<InvalidDataException>(() => new UsageLedger(db), "an unclaimed nonempty database cannot be adopted");
        foreign.CommandText = "SELECT value FROM previous";
        Check(Equals(foreign.ExecuteScalar(), "keep"), "foreign content is preserved on refusal");
        foreign.CommandText = "DROP TABLE previous; PRAGMA application_id=1234; PRAGMA user_version=1";
        foreign.ExecuteNonQuery();
        Refuses<InvalidDataException>(() => new UsageLedger(db), "a foreign owner with matching version is refused");
        foreign.CommandText = "PRAGMA application_id=0; PRAGMA user_version=0";
        foreign.ExecuteNonQuery();
        _ = new UsageLedger(db);
        foreign.CommandText = "PRAGMA user_version=2";
        foreign.ExecuteNonQuery();
        Refuses<InvalidDataException>(() => new UsageLedger(db), "a newer owned database version is refused");
        foreign.CommandText = "PRAGMA user_version";
        Check((long)foreign.ExecuteScalar()! == 2, "schema refusal does not rewrite the version");
    }

    static void Main()
    {
        var dir = Directory.CreateTempSubdirectory("poe-usage-");
        try
        {
            string PathFor(string name) => Path.Combine(dir.FullName, name + ".sqlite");
            MissingBudgets(PathFor("missing"));
            Accounting(PathFor("accounting"));
            Race(PathFor("room-race"), BudgetDimension.Room);
            Race(PathFor("provider-race"), BudgetDimension.Provider);
            Malformed(PathFor("malformed"));
            VendorEvidence(PathFor("vendor"));
            Schema(PathFor("schema"));
        }
        finally { dir.Delete(true); }
    }
}
