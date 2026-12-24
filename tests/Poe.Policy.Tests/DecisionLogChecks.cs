using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Poe.Contracts;
using Poe.Policy;
using ResourceEffect = Poe.Policy.ResourceEffect;
using ResourceKind = Poe.Policy.ResourceKind;

static class DecisionLogChecks
{
    const string Marker = "marker-user-text";

    // Answers every question the same way, or fails, and remembers what it answered.
    sealed class Scripted(Func<PolicyEvaluation> answer) : IPolicyEngine
    {
        public PolicyProfile Profile => PolicyProfile.V2BoundedExtension;
        public string ActivePolicyVersion => "scripted.v1";
        public PolicyEvaluation AuthorizeTurn(TurnAuthorizationRequest request) => answer();
        public PolicyEvaluation AuthorizeTool(ToolAuthorizationRequest request) => answer();
        public PolicyEvaluation AuthorizeMemory(MemoryAuthorizationRequest request) => answer();
        public PolicyEvaluation AuthorizeDelegation(DelegationAuthorizationRequest request) => answer();
        public PolicyEvaluation AuthorizeSession(SessionAuthorizationRequest request) => answer();
        public PolicyEvaluation AuthorizeExport(ExportAuthorizationRequest request) => answer();
        public PolicyEvaluation AuthorizeEgress(EgressAuthorizationRequest request) => answer();
    }

    static SqliteConnection Raw(string path, bool write = false)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = write ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 1
        }.ToString());
        db.Open();
        return db;
    }

    static object? Sql(string path, string sql, bool write = false)
    {
        using var db = Raw(path, write);
        using var command = db.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    static bool Refused(string path, string sql)
    {
        try { Sql(path, sql, write: true); return false; }
        catch (SqliteException e) { return e.Message.Contains("append-only", StringComparison.Ordinal); }
    }

    static bool Throws<T>(Action action) where T : Exception
    {
        try { action(); return false; }
        catch (T) { return true; }
    }

    internal static void Run(Action<bool, string> check)
    {
        var folder = Directory.CreateTempSubdirectory("poe-policy-log-");
        try
        {
            string At(string name) => Path.Combine(folder.FullName, name);
            Decisions(check, At("decisions.sqlite"));
            Unrecordable(check, At);
            Waiting(check, At);
            Repeated(check, At);
            Growth(check, At("growth.sqlite"));
            Files(check, At);
        }
        finally { folder.Delete(true); }
    }

    static void Decisions(Action<bool, string> check, string path)
    {
        var fx = new FixturePolicyService();
        Guid room = Guid.NewGuid(), turn = Guid.NewGuid();
        var pin = FixturePolicyService.CreateSyntheticPin(accountRef: Marker + ".account", modelId: Marker + " model",
            advertised: [PolicyCapabilities.TurnStructured, PolicyCapabilities.ToolsRead, PolicyCapabilities.NetworkEgress]);
        string digest = pin.ComputeIdentityDigest(), version = FixturePolicyService.DefaultPolicyVersion;
        var budget = new BudgetSnapshot(1000, 0, 1000, 0, 100, 2048, 0, 60, false);
        var turnAsked = new TurnAuthorizationRequest(fx.Operator, fx.ProjectId, room, turn, 1, 1, RoomMode.Roundtable, Classification.NonSensitive,
            version, 2, 1, 1, 1, 1, pin, digest, 1, [pin.ProviderId], [PolicyCapabilities.TurnStructured], [PolicyCapabilities.TurnStructured], budget);
        var call = new ToolRequest(Marker + ".tool", room, pin.AgentId, turn,
            ImmutableDictionary<string, string>.Empty.Add("query", Marker + " argument"), ToolEffect.Read, Guid.NewGuid());
        var toolAsked = new ToolAuthorizationRequest(fx.Operator, fx.ProjectId, room, turn, 1, 1, Classification.NonSensitive, version, pin, digest, 1,
            [PolicyCapabilities.ToolsRead], call, 0, 1, 1, InitiatedByUntrustedText: false);
        var memoryAsked = new MemoryAuthorizationRequest(fx.Operator, fx.ProjectId, room, turn, Classification.NonSensitive, version, pin, digest, 1,
            [], ResourceKind.MemoryPersonal, Marker + " note", ResourceEffect.Read, null, pin.AgentId);
        var target = FixturePolicyService.CreateSyntheticPin();
        var delegationAsked = new DelegationAuthorizationRequest(fx.Operator, fx.ProjectId, room, turn, Classification.NonSensitive, version, pin, digest, 1,
            target, target.ComputeIdentityDigest(), 1, [pin.AgentId, target.AgentId], [], [], 0, 1, 0, 1);
        var sessionAsked = new SessionAuthorizationRequest(fx.Operator, fx.ProjectId, room, turn, Classification.NonSensitive, version, pin, digest, 1, [],
            new(Guid.NewGuid(), room, pin.AgentId, 1, fx.Clock.UtcNow.AddMinutes(5)), 1);
        var origin = new ExportOrigin(fx.ProjectId, room, turn, Guid.NewGuid(), new string('a', 64), Classification.NonSensitive);
        var exportAsked = new ExportAuthorizationRequest(fx.Operator, 1, 1, version, pin, digest, 1, [], origin, origin, Marker + ".destination", null);
        var egressAsked = new EgressAuthorizationRequest(fx.Operator, fx.ProjectId, room, turn, version, Classification.NonSensitive, pin, digest, 1,
            [PolicyCapabilities.NetworkEgress], Marker + ".destination", FromProviderProcess: false);

        long last;
        using (var log = SqlitePolicyDecisionLog.Open(path))
        {
            var policy = new RecordedPolicyEngine(fx.Engine, log, fx.Clock);
            check(policy.Profile == fx.Engine.Profile && policy.ActivePolicyVersion == fx.Engine.ActivePolicyVersion, "decision log: the wrapper names the policy it records");

            // The same question twice, before and after its grant.
            var refused = policy.AuthorizeTurn(turnAsked);
            var grant = fx.Grants.Issue(new(room, turn, pin.AgentId), [PolicyCapabilities.TurnStructured], [], version, fx.Clock.UtcNow.AddMinutes(5));
            var allowed = policy.AuthorizeTurn(turnAsked);
            // Read through another connection while the log is still open, as after a crash.
            check(Sql(path, "SELECT group_concat(outcome || ':' || reason || ':' || grant_revision, ' ') FROM decisions") as string ==
                    $"UnsupportedCapability:policy.capability_not_negotiated:0 Permitted:policy.permitted:{grant.Revision}",
                "decision log: a refusal and an allowance are both on disk when the caller hears of them");
            check(!refused.IsPermitted && allowed.IsPermitted && allowed.GrantIds.SequenceEqual([grant.GrantId]) && allowed.GrantRevision == grant.Revision,
                "decision log: the answer is passed on whole");
            check(log.Read() is [_, var row] && row == new PolicyDecisionRow(2, fx.Clock.UtcNow, PolicyDecisionKind.Turn, PolicyOutcome.Permitted, "policy.permitted",
                version, grant.Revision, fx.Operator.ActorId, room, turn, pin.AgentId), "decision log: a row names who asked, the room, turn and agent, and the answer");

            var approval = fx.Approve(new(room, turn, digest, new string('b', 64), version, grant.Revision, 1, 1), TimeSpan.FromMinutes(5));
            foreach (var (kind, ask, plain) in new (PolicyDecisionKind, Func<RecordedPolicyEngine, PolicyEvaluation>, Func<PolicyEvaluation>)[]
            {
                (PolicyDecisionKind.Tool, p => p.AuthorizeTool(toolAsked), () => fx.Engine.AuthorizeTool(toolAsked)),
                (PolicyDecisionKind.Memory, p => p.AuthorizeMemory(memoryAsked), () => fx.Engine.AuthorizeMemory(memoryAsked)),
                (PolicyDecisionKind.Delegation, p => p.AuthorizeDelegation(delegationAsked), () => fx.Engine.AuthorizeDelegation(delegationAsked)),
                (PolicyDecisionKind.Session, p => p.AuthorizeSession(sessionAsked), () => fx.Engine.AuthorizeSession(sessionAsked)),
                (PolicyDecisionKind.Export, p => p.AuthorizeExport(exportAsked), () => fx.Engine.AuthorizeExport(exportAsked)),
                (PolicyDecisionKind.Egress, p => p.AuthorizeEgress(egressAsked), () => fx.Engine.AuthorizeEgress(egressAsked)),
                (PolicyDecisionKind.Approval, p => p.VerifyApproval(fx.Operator, pin.AgentId, approval,
                    new(room, turn, digest, new string('c', 64), version, grant.Revision, 1, 1), fx.Operator.ActorId, grant.Revision),
                    () => PolicyEvaluation.Deny(PolicyOutcome.StaleRevision, "policy.approval_stale_revision", grantRevision: grant.Revision))
            })
            {
                long before = log.Read()[^1].Sequence;
                var (answer, expected) = (ask(policy), plain());
                check((answer.Outcome, answer.ReasonCode, answer.GrantRevision) == (expected.Outcome, expected.ReasonCode, expected.GrantRevision) &&
                    log.Read(before) is [var one] && one == new PolicyDecisionRow(before + 1, fx.Clock.UtcNow, kind, expected.Outcome, expected.ReasonCode,
                        version, expected.GrantRevision, fx.Operator.ActorId, room, turn, pin.AgentId), $"decision log: {kind} is asked and recorded once ({expected.ReasonCode})");
            }
            check(policy.VerifyApproval(fx.Operator, pin.AgentId, approval, new(room, turn, digest, new string('b', 64), version, grant.Revision, 1, 1),
                fx.Operator.ActorId, grant.Revision).IsPermitted && log.Read()[^1] is { Kind: PolicyDecisionKind.Approval, Outcome: PolicyOutcome.Permitted },
                "decision log: a valid approval is recorded as one");

            last = log.Read()[^1].Sequence;
            foreach (var ask in new Func<PolicyEvaluation>[] { () => policy.AuthorizeTurn(null!), () => policy.AuthorizeTool(null!), () => policy.AuthorizeMemory(null!),
                () => policy.AuthorizeDelegation(null!), () => policy.AuthorizeSession(null!), () => policy.AuthorizeExport(null!), () => policy.AuthorizeEgress(null!) })
                if (ask().IsPermitted) throw new InvalidOperationException("FAIL: a missing request was allowed");
            check(log.Read(last).Count == 7 && log.Read(last).All(r => r is { Outcome: PolicyOutcome.Denied, ActorId: null, RoomId: null, TurnId: null, AgentId: null }),
                "decision log: a question that names nothing is still recorded");

            byte[] bytes = [.. Directory.GetFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + "*").SelectMany(ReadShared)];
            check(bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(room.ToString("D"))) >= 0 && bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(Marker)) < 0,
                "decision log: no account, model, tool, argument, note or destination reaches the file");
            last = log.Read()[^1].Sequence;
        }

        using (var log = SqlitePolicyDecisionLog.Open(path))
        {
            check(log.Read().Count == last && log.Read()[0].Reason == "policy.capability_not_negotiated", "decision log: every decision survives a restart");
            new RecordedPolicyEngine(fx.Engine, log, fx.Clock).AuthorizeTurn(turnAsked);
            check(log.Read(last) is [{ Sequence: var next }] && next == last + 1, "decision log: a restarted host continues the sequence");
        }
        check(Refused(path, "UPDATE decisions SET outcome='Permitted' WHERE seq=1") && Refused(path, "DELETE FROM decisions WHERE seq=1") &&
            Refused(path, "DELETE FROM decisions") && (long)Sql(path, "SELECT count(*) FROM decisions WHERE outcome <> 'Permitted' AND seq = 1")! == 1,
            "decision log: a stored decision cannot be changed or deleted");

        // SQLite fires neither trigger above for the row that a REPLACE overwrites.
        const string columns = "at_utc, kind, outcome, reason, policy_version, grant_revision, actor_id, room_id, turn_id, agent_id";
        string Copy(string verb, string seq) => $"{verb} INTO decisions(seq, {columns}) SELECT {seq}, {columns} FROM decisions WHERE seq=2";
        string rows = "SELECT group_concat(seq || outcome) FROM decisions";
        object? stored = Sql(path, rows);
        long newest = (long)Sql(path, "SELECT max(seq) FROM decisions")!;
        check(new[] { "1", "2", "'1'", $"{newest}" }.All(seq => Refused(path, Copy("REPLACE", seq))) &&
            Refused(path, Copy("INSERT", "1") + " ON CONFLICT(seq) DO UPDATE SET outcome=excluded.outcome") && stored!.Equals(Sql(path, rows)),
            "decision log: an insert cannot replace a stored decision, the newest included");
        check(new[] { $"{newest + 2}", "1000000", "0", "-1", $"{long.MaxValue}" }.All(seq => Refused(path, Copy("INSERT", seq))) && stored!.Equals(Sql(path, rows)),
            "decision log: an insert cannot skip ahead or go back, so it cannot make other decisions old enough to delete");
    }

    // Once evaluate has run, the log makes nobody wait: its write lock is already held.
    static void Waiting(Action<bool, string> check, Func<string, string> at)
    {
        string path = at("waiting.sqlite");
        var fx = new FixturePolicyService();
        using var log = SqlitePolicyDecisionLog.Open(path);
        bool locked = false;
        new RecordedPolicyEngine(new Scripted(() =>
        {
            try { Sql(path, "BEGIN IMMEDIATE", write: true); }
            catch (SqliteException e) when (e.SqliteErrorCode == 5) { locked = true; }
            return PolicyEvaluation.Allow("policy.permitted", [], []);
        }), log, fx.Clock).AuthorizeTurn(null!);
        check(locked, "decision log: policy is asked only once the log is ready to take the answer");

        int asked = 0;
        var closed = SqlitePolicyDecisionLog.Open(at("closed-unasked.sqlite"));
        closed.Dispose();
        check(new RecordedPolicyEngine(new Scripted(() => { asked++; return PolicyEvaluation.Allow("policy.permitted", [], []); }), closed, fx.Clock)
            .AuthorizeTurn(null!).ReasonCode == RecordedPolicyEngine.Unrecorded && asked == 0, "decision log: policy is not asked when the log cannot take an answer");

        var policy = new RecordedPolicyEngine(fx.Engine, log, fx.Clock);
        check(new RecordedPolicyEngine(policy, log, fx.Clock).AuthorizeTurn(null!) is { Outcome: PolicyOutcome.Denied, ReasonCode: RecordedPolicyEngine.Unrecorded },
            "decision log: a question asked while another is being recorded is refused, not stuck");

        foreach (var (name, end) in new (string, Action<Guid>)[]
        {
            ("revoked", grant => fx.Grants.RevokeGrant(grant)),
            ("expired", _ => fx.Clock.UtcNow += TimeSpan.FromMinutes(5))
        })
        {
            Guid room = Guid.NewGuid(), turn = Guid.NewGuid();
            var pin = FixturePolicyService.CreateSyntheticPin(advertised: [PolicyCapabilities.TurnStructured]);
            var question = new TurnAuthorizationRequest(fx.Operator, fx.ProjectId, room, turn, 1, 1, RoomMode.Roundtable, Classification.NonSensitive,
                FixturePolicyService.DefaultPolicyVersion, 2, 1, 1, 1, 1, pin, pin.ComputeIdentityDigest(), 1, [pin.ProviderId],
                [PolicyCapabilities.TurnStructured], [PolicyCapabilities.TurnStructured], new BudgetSnapshot(1000, 0, 1000, 0, 100, 2048, 0, 60, false));
            var grant = fx.Grants.Issue(new(room, turn, pin.AgentId), [PolicyCapabilities.TurnStructured], [], FixturePolicyService.DefaultPolicyVersion,
                fx.Clock.UtcNow.AddMinutes(5));
            check(policy.AuthorizeTurn(question).IsPermitted, $"decision log: the grant allows the turn before it is {name}");
            PolicyEvaluation? answer = null;
            var worker = new Thread(() => answer = policy.AuthorizeTurn(question));
            using (var other = Raw(path, write: true))
            {
                using var transaction = other.BeginTransaction();
                worker.Start();
                // It sleeps while it retries the lock. The grant ends only then, but the answer must be right whenever it ends.
                SpinWait.SpinUntil(() => (worker.ThreadState & ThreadState.WaitSleepJoin) != 0, TimeSpan.FromSeconds(4));
                end(grant.GrantId);
            }
            worker.Join();
            check(answer is { IsPermitted: false, ReasonCode: "policy.capability_not_negotiated" } && log.Read()[^1] is { Outcome: not PolicyOutcome.Permitted } row &&
                row.TurnId == turn && row.AtUtc == fx.Clock.UtcNow, $"decision log: a grant {name} while the log was busy allows nothing");
        }
    }

    // A check that repeats passes the answer it already has. It must learn of every change and can leave out only a copy of the row.
    static void Repeated(Action<bool, string> check, Func<string, string> at)
    {
        var fx = new FixturePolicyService();
        Guid room = Guid.NewGuid(), turn = Guid.NewGuid();
        var pin = FixturePolicyService.CreateSyntheticPin(advertised: [PolicyCapabilities.NetworkEgress]);
        string digest = pin.ComputeIdentityDigest(), version = FixturePolicyService.DefaultPolicyVersion;
        const string destination = FixturePolicyService.ApprovedNonSensitiveProviderDestination;
        var egress = new EgressAuthorizationRequest(fx.Operator, fx.ProjectId, room, turn, version, Classification.NonSensitive, pin, digest, 1,
            [PolicyCapabilities.NetworkEgress], destination, FromProviderProcess: false);
        PolicyGrant Issue() => fx.Grants.Issue(new(room, turn, pin.AgentId), [PolicyCapabilities.NetworkEgress],
            [new(ResourceKind.Destination, destination, ResourceEffect.Export)], version, fx.Clock.UtcNow.AddMinutes(5));
        using (var log = SqlitePolicyDecisionLog.Open(at("repeated.sqlite")))
        {
            var policy = new RecordedPolicyEngine(fx.Engine, log, fx.Clock);
            var grant = Issue();
            var subject = new ApprovalSubject(room, turn, digest, new string('b', 64), version, grant.Revision, 1, 1);
            var approval = fx.Approve(subject, TimeSpan.FromMinutes(1));
            PolicyEvaluation Verify(PolicyEvaluation? recorded) => policy.VerifyApproval(fx.Operator, pin.AgentId, approval, subject, fx.Operator.ActorId, grant.Revision, recorded);
            var (allowed, approved) = (policy.AuthorizeEgress(egress), Verify(null));
            check(allowed.IsPermitted && approved.IsPermitted && Enumerable.Range(0, 60).All(_ => policy.AuthorizeEgress(egress, allowed).IsPermitted && Verify(approved).IsPermitted) &&
                log.Read().Count == 2, "decision log: a repeated check adds no row while its answer stays the same");
            fx.Clock.UtcNow += TimeSpan.FromMinutes(1);
            check(!Verify(approved).IsPermitted && log.Read(2) is [{ Kind: PolicyDecisionKind.Approval, Outcome: not PolicyOutcome.Permitted }],
                "decision log: a repeated check learns that the approval expired, and records it");
            var newer = Issue();
            check(policy.AuthorizeEgress(egress, allowed) is { IsPermitted: true } again && again.GrantRevision == newer.Revision &&
                log.Read(3) is [{ Kind: PolicyDecisionKind.Egress, Outcome: PolicyOutcome.Permitted } row] && row.GrantRevision == newer.Revision && row.TurnId == turn,
                "decision log: a repeated check records the same permission from another grant revision");
            fx.Grants.RevokeScope(room);
            check(policy.AuthorizeEgress(egress, allowed) is { IsPermitted: false, ReasonCode: "policy.egress_grant_missing" } && log.Read(4) is [{ Outcome: PolicyOutcome.Denied, Reason: "policy.egress_grant_missing" }],
                "decision log: a repeated check records a revoked grant");
        }

        PolicyEvaluation allow = PolicyEvaluation.Allow("policy.permitted", [], [], 3), other = allow with { GrantRevision = 4 },
            deny = PolicyEvaluation.Deny(PolicyOutcome.Denied, "policy.egress_grant_missing", grantRevision: 3);
        static bool Answers(PolicyEvaluation answer, PolicyEvaluation expected) =>
            (answer.Outcome, answer.ReasonCode, answer.GrantRevision) == (expected.Outcome, expected.ReasonCode, expected.GrantRevision);
        foreach (var (name, recorded, answers, expected, rows) in new (string, PolicyEvaluation, PolicyEvaluation?[], PolicyEvaluation, int)[]
        {
            ("an unchanged refusal", deny, [deny], deny, 0),
            ("another outcome", deny with { Outcome = PolicyOutcome.StaleRevision }, [deny], deny, 1),
            ("another reason", deny with { ReasonCode = "policy.isolation_unverified" }, [deny], deny, 1),
            ("a refusal that would not be repeated", allow, [deny, allow], deny, 1),
            ("a new permission that ends while the log is busy", allow, [other, deny], deny, 1),
            ("an answer that was never recorded", PolicyEvaluation.Deny(PolicyOutcome.Denied, RecordedPolicyEngine.Unrecorded), [allow, allow], allow, 1),
            ("a failed evaluation", allow, [], PolicyEvaluation.Deny(PolicyOutcome.Denied, RecordedPolicyEngine.Failed), 1),
            ("no answer", allow, [null, null], PolicyEvaluation.Deny(PolicyOutcome.Denied, RecordedPolicyEngine.Unrecorded), 0)
        })
        {
            using var log = SqlitePolicyDecisionLog.Open(at("repeated-" + name.Replace(' ', '-') + ".sqlite"));
            var next = new Queue<PolicyEvaluation?>(answers);
            var answer = new RecordedPolicyEngine(new Scripted(() => next.Dequeue()!), log, fx.Clock).AuthorizeEgress(egress, recorded);
            check(Answers(answer, expected) && log.Read() is var kept && kept.Count == rows &&
                kept.All(r => (r.Outcome, r.Reason, r.GrantRevision) == (expected.Outcome, expected.ReasonCode, expected.GrantRevision)),
                $"decision log: a repeated check gets {name}");
        }

        var closed = SqlitePolicyDecisionLog.Open(at("repeated-closed.sqlite"));
        closed.Dispose();
        PolicyEvaluation Ask(PolicyEvaluation answer) => new RecordedPolicyEngine(new Scripted(() => answer), closed, fx.Clock).AuthorizeEgress(egress, allow);
        check(Answers(Ask(allow), allow), "decision log: an unchanged answer to a repeated check does not need the log");
        check(new[] { other, deny }.All(a => Ask(a) is { IsPermitted: false, ReasonCode: RecordedPolicyEngine.Unrecorded }),
            "decision log: a changed answer to a repeated check is a denial if it cannot be recorded");
    }

    static byte[] ReadShared(string file)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    static void Unrecordable(Action<bool, string> check, Func<string, string> at)
    {
        PolicyEvaluation allow = PolicyEvaluation.Allow("policy.permitted", [PolicyCapabilities.TurnText], [Guid.NewGuid()], 3),
            deny = PolicyEvaluation.Deny(PolicyOutcome.StaleRevision, "policy.version_mismatch");
        foreach (var (name, answer, damage) in new (string, PolicyEvaluation, Action<string, SqlitePolicyDecisionLog>)[]
        {
            ("no-table.sqlite", allow, (path, _) => Sql(path, "DROP TABLE decisions", write: true)),
            ("no-table-denied.sqlite", deny, (path, _) => Sql(path, "DROP TABLE decisions", write: true)),
            ("refused-row.sqlite", allow, (path, _) => Sql(path, "CREATE TRIGGER full BEFORE INSERT ON decisions BEGIN SELECT RAISE(ABORT,'full'); END", write: true)),
            ("closed.sqlite", allow, (_, log) => log.Dispose()),
            ("free-text.sqlite", allow with { ReasonCode = "the note says yes" }, (_, _) => { }),
            ("no-answer.sqlite", null!, (_, _) => { })
        })
        {
            string path = at(name);
            using var log = SqlitePolicyDecisionLog.Open(path);
            damage(path, log);
            var policy = new RecordedPolicyEngine(new Scripted(() => answer), log, TimeProvider.System);
            var result = policy.AuthorizeTurn(null!);
            check(result is { IsPermitted: false, Outcome: PolicyOutcome.Denied, ReasonCode: RecordedPolicyEngine.Unrecorded } && result.EffectiveCapabilities.IsEmpty && result.GrantIds.IsEmpty,
                $"decision log: an answer that cannot be recorded is a denial ({name})");
            if (name is "free-text.sqlite" or "refused-row.sqlite") check((long)Sql(path, "SELECT count(*) FROM decisions")! == 0, $"decision log: nothing is half written ({name})");
        }

        string failed = at("failed.sqlite");
        using var kept = SqlitePolicyDecisionLog.Open(failed);
        var broken = new RecordedPolicyEngine(new Scripted(() => throw new InvalidOperationException(Marker)), kept, TimeProvider.System);
        check(broken.AuthorizeTurn(null!) is { Outcome: PolicyOutcome.Denied, ReasonCode: RecordedPolicyEngine.Failed } &&
            kept.Read() is [{ Outcome: PolicyOutcome.Denied, Reason: RecordedPolicyEngine.Failed }], "decision log: an evaluation that fails is a recorded denial");
    }

    static void Growth(Action<bool, string> check, string path)
    {
        using var log = SqlitePolicyDecisionLog.Open(path);
        // As many rows as the log keeps, written in one go.
        Sql(path, $"""
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < {SqlitePolicyDecisionLog.Kept})
            INSERT INTO decisions(at_utc, kind, outcome, reason, policy_version, grant_revision, actor_id, room_id, turn_id, agent_id)
            SELECT '2026-12-07T12:00:00.0000000Z', 'Turn', 'Denied', 'policy.capability_not_negotiated', 'host.alpha.fixture', 1, id, id, id, id
            FROM n, (SELECT '5f187d9b-7efd-48b5-a2de-d9f6e96f71a1' AS id)
            """, write: true);
        var policy = new RecordedPolicyEngine(new Scripted(() => PolicyEvaluation.Allow("policy.permitted", [], [])), log, TimeProvider.System);
        long Count() => (long)Sql(path, "SELECT count(*) FROM decisions")!;
        check(Count() == SqlitePolicyDecisionLog.Kept && log.Read()[0].Sequence == 1, "decision log: nothing is dropped until the log is full");
        policy.AuthorizeTurn(null!);
        policy.AuthorizeTurn(null!);
        check(Count() == SqlitePolicyDecisionLog.Kept && log.Read()[0].Sequence == 3 &&
            log.Read(SqlitePolicyDecisionLog.Kept) is [{ Outcome: PolicyOutcome.Permitted }, { Outcome: PolicyOutcome.Permitted }],
            "decision log: each decision past the limit drops only the oldest");
        check(Refused(path, "INSERT INTO decisions SELECT 1, at_utc, kind, outcome, reason, policy_version, grant_revision, actor_id, room_id, turn_id, agent_id FROM decisions WHERE seq=3"),
            "decision log: a dropped decision cannot be put back");
        check(Refused(path, "DELETE FROM decisions WHERE seq=3") && Refused(path, "DELETE FROM decisions") && Count() == SqlitePolicyDecisionLog.Kept,
            "decision log: the oldest kept decision still cannot be deleted");
        long megabytes = new FileInfo(path).Length / (1024 * 1024);
        check(megabytes is > 0 and < 40, $"decision log: a full log stays small ({megabytes} MB)");
    }

    static void Files(Action<bool, string> check, Func<string, string> at)
    {
        // The file and its write-ahead log. An empty one holds nothing, so it counts as none.
        static string Bytes(string path) => string.Join(' ', new[] { path, path + "-wal" }
            .Select(f => File.Exists(f) && new FileInfo(f).Length > 0 ? Convert.ToHexString(SHA256.HashData(ReadShared(f))) : "none"));
        // The operator has several databases, so the message must say which.
        static bool Names(string path)
        {
            try { SqlitePolicyDecisionLog.Open(path).Dispose(); return false; }
            catch (InvalidDataException e) { return e.Message.StartsWith(Path.GetFileName(path) + " ", StringComparison.Ordinal); }
        }
        foreach (var (name, sql) in new[]
        {
            ("other.sqlite", "CREATE TABLE notes(text TEXT); INSERT INTO notes VALUES ('keep');"),
            ("claimed.sqlite", "PRAGMA application_id=1431655765;"),
            ("versioned.sqlite", "PRAGMA user_version=1;"),
            ("dropped.sqlite", "CREATE TABLE t(id INTEGER PRIMARY KEY AUTOINCREMENT); INSERT INTO t DEFAULT VALUES; DROP TABLE t;")
        })
        {
            Sql(at(name), sql, write: true);
            string original = Bytes(at(name));
            check(Names(at(name)) && Bytes(at(name)) == original,
                $"decision log: another application's database is refused untouched ({name})");
        }

        foreach (var (name, tamper) in new[]
        {
            ("loose-update.sqlite", "DROP TRIGGER decisions_no_update; CREATE TRIGGER decisions_no_update BEFORE UPDATE ON decisions WHEN 0 BEGIN SELECT RAISE(ABORT,'decisions are append-only'); END;"),
            ("no-delete-trigger.sqlite", "DROP TRIGGER decisions_keep_newest;"),
            ("extra-trigger.sqlite", "CREATE TRIGGER quiet AFTER INSERT ON decisions WHEN NEW.outcome='Denied' BEGIN SELECT 1; END;"),
            ("renamed-column.sqlite", "ALTER TABLE decisions RENAME COLUMN reason TO note;"),
            ("other-application.sqlite", "PRAGMA application_id=1431655765;"),
            ("later-version.sqlite", "PRAGMA user_version=2;")
        })
        {
            SqlitePolicyDecisionLog.Open(at(name)).Dispose();
            Sql(at(name), tamper, write: true);
            string altered = Bytes(at(name));
            check(Names(at(name)) && Bytes(at(name)) == altered,
                $"decision log: an altered log is refused and left as it was ({name})");
        }

        // What a killed host leaves behind: the newest rows are only in the -wal, which the next writer would merge and delete.
        string live = at("live.sqlite");
        var crashes = new List<string>();
        using (var log = SqlitePolicyDecisionLog.Open(live))
        {
            void Crash(string name)
            {
                File.WriteAllBytes(at(name), ReadShared(live));
                File.WriteAllBytes(at(name) + "-wal", ReadShared(live + "-wal"));
            }
            new RecordedPolicyEngine(new Scripted(() => PolicyEvaluation.Allow("policy.permitted", [], [])), log, TimeProvider.System).AuthorizeTurn(null!);
            Crash("crash.sqlite");
            foreach (var (name, tamper) in new[]
            {
                ("crash-altered.sqlite", "DROP TRIGGER decisions_no_update"),
                ("crash-other.sqlite", "PRAGMA application_id=1431655765")
            })
            {
                Sql(live, tamper, write: true);
                Crash(name);
                crashes.Add(name);
            }
        }
        foreach (var name in crashes)
        {
            string left = Bytes(at(name));
            check(!left.Contains("none") && Names(at(name)) && Bytes(at(name)) == left, $"decision log: a refused log keeps its file and its -wal as a crash left them ({name})");
        }
        using (var log = SqlitePolicyDecisionLog.Open(at("crash.sqlite"))) check(log.Read().Count == 1, "decision log: a decision that a crash left in the -wal is still there");

        string damaged = at("damaged.sqlite");
        using (var log = SqlitePolicyDecisionLog.Open(damaged))
        {
            var policy = new RecordedPolicyEngine(new Scripted(() => PolicyEvaluation.Allow("policy.permitted", [], [])), log, TimeProvider.System);
            for (int i = 0; i < 200; i++) policy.AuthorizeTurn(null!);
        }
        byte[] whole = File.ReadAllBytes(damaged);
        const int page = 4096;
        var missed = new List<int>();
        for (int i = 0; i < whole.Length / page; i++)
        {
            byte[] broken = [.. whole];
            broken.AsSpan(i * page, page).Fill(0xFF);
            File.WriteAllBytes(damaged, broken);
            string left = Bytes(damaged);
            if (!Names(damaged) || Bytes(damaged) != left) missed.Add(i + 1);
        }
        check(whole.Length / page > 4 && missed.Count == 0, $"decision log: a log with any page destroyed is refused by name and left as it was (missed: {string.Join(' ', missed)})");
        File.WriteAllBytes(damaged, whole);
        using (var log = SqlitePolicyDecisionLog.Open(damaged)) check(log.Read().Count == 200, "decision log: the same log opens once its page is put back");

        string elsewhere = at("other-endings.sqlite");
        SqlitePolicyDecisionLog.Open(elsewhere).Dispose();
        using (var db = Raw(elsewhere, write: true))
        {
            using var command = db.CreateCommand();
            // The other ending, whichever this build was made with.
            command.CommandText = "PRAGMA writable_schema=ON; UPDATE sqlite_schema SET sql=iif(instr(sql,char(13)), replace(sql,char(13),''), replace(sql,char(10),char(13,10))) WHERE instr(sql,char(10))";
            check(command.ExecuteNonQuery() > 0, "decision log: the fixture gives the log another build's line endings");
        }
        SqlitePolicyDecisionLog.Open(elsewhere).Dispose();
        check(true, "decision log: a log made by a build with other line endings opens");

        string interrupted = at("interrupted.sqlite");
        Sql(interrupted, "PRAGMA journal_mode=WAL;", write: true);
        using (var log = SqlitePolicyDecisionLog.Open(interrupted)) check(log.Read().Count == 0, "decision log: a crash before the log was created leaves a file that opens");
        check(Throws<ContractException>(() => SqlitePolicyDecisionLog.Open("decisions.sqlite").Dispose()) && !File.Exists("decisions.sqlite"),
            "decision log: a relative path is refused");
    }
}
