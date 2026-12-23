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
            DataSource = path, Mode = write ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadOnly, Pooling = false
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
        check(Refused(path, "DELETE FROM decisions WHERE seq=3") && Refused(path, "DELETE FROM decisions") && Count() == SqlitePolicyDecisionLog.Kept,
            "decision log: the oldest kept decision still cannot be deleted");
        long megabytes = new FileInfo(path).Length / (1024 * 1024);
        check(megabytes is > 0 and < 40, $"decision log: a full log stays small ({megabytes} MB)");
    }

    static void Files(Action<bool, string> check, Func<string, string> at)
    {
        static string Bytes(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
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
            check(Throws<InvalidDataException>(() => SqlitePolicyDecisionLog.Open(at(name)).Dispose()) && Bytes(at(name)) == original,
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
            Sql(at(name), tamper + " PRAGMA journal_mode=DELETE;", write: true);
            string altered = Bytes(at(name));
            check(Throws<InvalidDataException>(() => SqlitePolicyDecisionLog.Open(at(name)).Dispose()) && Bytes(at(name)) == altered,
                $"decision log: an altered log is refused and left as it was ({name})");
        }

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
