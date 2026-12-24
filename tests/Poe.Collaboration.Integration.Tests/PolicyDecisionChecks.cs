using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Poe.Collaboration.Engine;
using Poe.Collaboration.Web;
using Poe.Contracts;
using Poe.Policy;
using Poe.Usage;
using PoeWin;

// Every answer the host gets from policy is in data/policy-decisions.sqlite, and the host does nothing it could not record.
internal static class PolicyDecisionChecks
{
    static void Check(bool value, string name)
    {
        if (!value) throw new InvalidOperationException("FAIL " + name);
        Console.WriteLine("PASS " + name);
    }

    // A log of its own, for a check that builds one part of the host by hand.
    internal sealed class Fixture : IDisposable
    {
        internal string Folder { get; } = Integration.PrivateDirectory();
        internal SqlitePolicyDecisionLog Log { get; }
        internal long Last => (long)Execute(Path.Combine(Folder, HostPolicy.DecisionFile), "SELECT coalesce(max(seq), 0) FROM decisions")!;
        internal Fixture() => Log = HostPolicy.OpenLog(Folder);
        public void Dispose() { Log.Dispose(); Directory.Delete(Folder, true); }
    }

    // What an operator could do to the file by hand while the host runs.
    internal static object? Execute(string path, string sql)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    internal static IReadOnlyList<PolicyDecisionRow> Rows(string data)
    {
        using var log = HostPolicy.OpenLog(data);
        return log.Read();
    }

    sealed class Counted(IProviderAdapter inner, Action called) : IProviderAdapter
    {
        public Task<AgentRegistration> DiscoverAsync(CancellationToken ct) => inner.DiscoverAsync(ct);
        public Task<ProviderHealth> HealthAsync(CancellationToken ct) => inner.HealthAsync(ct);
        public Task<TurnResult> InvokeAsync(TurnRequest request, CancellationToken ct) { called(); return inner.InvokeAsync(request, ct); }
    }

    internal static async Task Run(X509Certificate2 server, X509Certificate2 peer)
    {
        string root = Integration.PrivateDirectory();
        var pin = peer.GetCertHashString(HashAlgorithmName.SHA256);
        var owner = new Caller(new Guid(Convert.FromHexString(pin).AsSpan(0, 16)));
        RoomsPilot.Options Options(RoomsPilot.FeatureOptions? features) => new(true, 18741, server.GetCertHashString(HashAlgorithmName.SHA256), pin,
            ConfigVersion: 2, Features: features);
        try
        {
            string plain = Path.Combine(root, "plain");
            await using (var host = await RoomsPilot.BuildAsync(Options(null), server, plain))
                _ = host.Services.GetRequiredService<RoomService>();
            Check(File.Exists(Path.Combine(plain, "rooms.sqlite")) && !File.Exists(Path.Combine(plain, HostPolicy.DecisionFile)),
                "with every feature off the host creates no decision log");

            string data = Path.Combine(root, "data"), file = Path.Combine(data, HostPolicy.DecisionFile);
            var everything = Options(new(SyntheticRoom: true, Artifacts: true, Tools: true, LiveSessions: true, SavedSessions: true, Connectors: true));
            Guid room;
            await using (var host = await RoomsPilot.BuildAsync(everything, server, data))
            {
                var workspace = (SyntheticWorkspace)host.Services.GetRequiredService<IWorkspaceProvider>();
                var overview = await workspace.GetOverviewAsync(owner, default);
                room = overview.Rooms.Single().RoomId;
                var log = host.Services.GetRequiredService<SqlitePolicyDecisionLog>();
                var rows = log.Read();
                Guid planner = overview.Agents[0].AgentId;
                Check(rows.Where(r => r.Kind == PolicyDecisionKind.Turn).Select(r => r.AgentId!.Value).SequenceEqual([.. overview.Agents.Select(a => a.AgentId), planner]) &&
                    rows.Where(r => r.Kind == PolicyDecisionKind.Turn).DistinctBy(r => r.TurnId).Count() == 4, "each of the four turns is one recorded decision");
                Check(new[] { PolicyDecisionKind.Tool, PolicyDecisionKind.Egress, PolicyDecisionKind.Session }.All(kind => rows.Any(r => r.Kind == kind && r.AgentId == planner)) &&
                    rows.Count(r => r.Kind == PolicyDecisionKind.Session) == 2, "the tool, connector and saved-session questions are recorded too");
                Check(rows.All(r => r.Outcome == PolicyOutcome.Permitted && r.GrantRevision > 0 && r.RoomId == room && r.ActorId == owner.ActorId && r.TurnId is not null &&
                    r.PolicyVersion == SyntheticWorkspace.PolicyVersion), "every row names the operator, room, turn, policy version and grant revision");

                var live = workspace.Live!;
                string digest = System.Text.Json.JsonSerializer.SerializeToElement(live.Overview(owner)).GetProperty("proposal").GetProperty("bindingDigest").GetString()!;
                async Task<bool> Refused(Guid approval)
                {
                    try { await live.LaunchAsync(owner, approval, default); return false; }
                    catch (ContractException error) { return error.Code == ErrorCode.Denied; }
                }
                // The host allows one session per start. One that could not be recorded, so never started, does not use it up.
                var confirmed = live.Confirm(owner, digest).ApprovalId;
                Execute(file, "CREATE TRIGGER busy BEFORE INSERT ON decisions BEGIN SELECT RAISE(ABORT,'busy'); END");
                bool refused = await Refused(confirmed);
                Execute(file, "DROP TRIGGER busy");
                Check(refused && live.Inventory(owner).Sessions.IsEmpty && await Refused(confirmed) && log.Read(rows[^1].Sequence).Count == 0,
                    "a launch that cannot be recorded starts nothing, and its confirmation is spent");
                var session = await live.LaunchAsync(owner, live.Confirm(owner, digest).ApprovalId, default);
                Check(session.State == Poe.Live.InteractiveSessionState.Running && log.Read(rows[^1].Sequence) is [{ GrantRevision: 3 }],
                    "the operator can then confirm and launch again, under a new grant: the first one was revoked");
                await live.ReconnectAsync(owner, session.SessionId, session.Revision, default);
                Check(log.Read(rows[^1].Sequence) is { Count: >= 2 } asked && asked.All(r => r is { Kind: PolicyDecisionKind.Session, Outcome: PolicyOutcome.Permitted } && r.RoomId == room),
                    "launching and reconnecting an interactive session are recorded");

                long before = log.Read()[^1].Sequence;
                var approve = new WorkspaceDecisionRequest(Guid.NewGuid(), "approve");
                for (int i = 0; i < 2; i++) await workspace.DecideAsync(owner, overview.Engineering.Decisions.Single().DecisionId, approve, default);
                Check(log.Read(before) is [{ Kind: PolicyDecisionKind.Export, Outcome: PolicyOutcome.Permitted, GrantRevision: 2 } export] && export.RoomId == room &&
                    export.TurnId == rows.Last(r => r.Kind == PolicyDecisionKind.Turn).TurnId && export.AgentId == planner && export.ActorId == owner.ActorId &&
                    export.PolicyVersion == SyntheticWorkspace.PolicyVersion, "an approved export of the report is one recorded decision, and repeating the request asks policy nothing");
            }
            long last = Rows(data)[^1].Sequence;
            await using (await RoomsPilot.BuildAsync(Options(new(SyntheticRoom: true)), server, data)) { }
            var after = Rows(data);
            Check(after.Where(r => r.Sequence <= last).Select(r => r.RoomId).Distinct().SequenceEqual([room]) &&
                after.Where(r => r.Sequence > last).Select(r => r.Kind).SequenceEqual(Enumerable.Repeat(PolicyDecisionKind.Turn, 4)),
                "a restarted host keeps the earlier decisions and adds its own");
            if (!OperatingSystem.IsWindows())
                Check(File.GetUnixFileMode(file) == (UnixFileMode.UserRead | UnixFileMode.UserWrite), "only the host account can read the decision log");

            await Refusals(root, Options(new(SyntheticRoom: true)), server);
            await Unwritable(root, Options, server, owner);
            await UnwritableExport(root, Options(new(SyntheticRoom: true, Artifacts: true)), server, owner);
            foreach (var features in new RoomsPilot.FeatureOptions[] { new(SyntheticRoom: true), new(AlphaRoom: true) })
                await Damaged(root, features, Options(features), server);
        }
        finally { Directory.Delete(root, true); }
    }

    static async Task Refusals(string root, RoomsPilot.Options options, X509Certificate2 server)
    {
        foreach (var (name, reason, recorded, break_) in new (string, string, bool, Action<string, SyntheticDispatchContext>)[]
        {
            ("spent", "policy.budget_exhausted", true, (_, c) => c.Usage.Reserve(Guid.NewGuid(), new(c.Spec.ProjectId!.Value, c.Spec.RoomId,
                c.Enrollments[c.Work.Item.To].Approved.ProviderId), 400)),
            ("unwritable", RecordedPolicyEngine.Unrecorded, false, (file, _) => Execute(file, "DROP TABLE decisions"))
        })
        {
            string data = Path.Combine(root, name);
            int dispatched = 0, called = 0;
            Guid refused = Guid.Empty;
            long open = -1;
            string? message = null;
            try
            {
                await using var host = await RoomsPilot.BuildAsync(options, server, data, syntheticHooks: new(Decorate: inner => new Counted(inner, () => called++),
                    BeforeDispatch: context =>
                    {
                        if (++dispatched != 2) return;
                        refused = context.Work.Item.ItemId;
                        break_(Path.Combine(data, HostPolicy.DecisionFile), context);
                    }, AfterSettlement: (_, usage, _) => open = usage.OpenReservations));
            }
            catch (InvalidOperationException error) { message = error.Message; }
            Check(message == $"The synthetic room did not complete. A turn was refused: {reason}." && dispatched == 2 && called == 1,
                $"a turn that policy refuses never reaches its agent, and the operator is told why ({reason})");
            Check(open == (recorded ? 1 : 0), $"the refused turn reserves nothing ({reason})");
            if (recorded)
                Check(Rows(data) is [{ Outcome: PolicyOutcome.Permitted }, { Kind: PolicyDecisionKind.Turn, Outcome: PolicyOutcome.Denied } row] && row.Reason == reason && row.TurnId == refused,
                    "the refusal is on disk although the host did not start");
        }
    }

    // What release.md says of a decision that cannot be recorded, for the questions that are not about a room turn.
    static async Task Unwritable(string root, Func<RoomsPilot.FeatureOptions?, RoomsPilot.Options> options, X509Certificate2 server, Caller owner)
    {
        foreach (var (kind, features, rows, name) in new (PolicyDecisionKind, RoomsPilot.FeatureOptions, string, string)[]
        {
            (PolicyDecisionKind.Session, new(SyntheticRoom: true, SavedSessions: true), "Turn Turn Turn Turn", "a saved session gives way to fresh, unsaved turns"),
            (PolicyDecisionKind.Tool, new(SyntheticRoom: true, Tools: true), "Turn Turn Turn Turn", "a tool read stops the start"),
            (PolicyDecisionKind.Egress, new(SyntheticRoom: true, Connectors: true), "Turn Turn Turn Turn Tool", "a connector read stops the start")
        })
        {
            string data = Path.Combine(root, "unwritable-" + kind), file = Path.Combine(data, HostPolicy.DecisionFile);
            bool blocked = false;
            string outcome;
            try
            {
                await using var host = await RoomsPilot.BuildAsync(options(features), server, data, syntheticHooks: new(BeforeDispatch: _ =>
                {
                    if (blocked) return;
                    blocked = true;
                    Execute(file, $"CREATE TRIGGER busy BEFORE INSERT ON decisions WHEN NEW.kind='{kind}' BEGIN SELECT RAISE(ABORT,'busy'); END");
                }));
                outcome = ((SyntheticWorkspace)host.Services.GetRequiredService<IWorkspaceProvider>()).ReadSynthesis(owner)
                    .Contains(SyntheticSavedSessions.Continued) ? "saved" : "unsaved";
            }
            catch (InvalidOperationException error) { outcome = error.Message; }
            Check(outcome == (kind == PolicyDecisionKind.Session ? "unsaved" : "The synthetic room did not complete.") &&
                rows.Equals(Execute(file, "SELECT group_concat(kind, ' ') FROM decisions WHERE outcome='Permitted'")) &&
                Execute(file, "SELECT count(*) FROM decisions WHERE outcome<>'Permitted'") is 0L, $"when its decision cannot be recorded, {name} and the log says nothing of it");
        }
    }

    // The export is asked for while the host runs, so the operator can put the log right and approve again.
    static async Task UnwritableExport(string root, RoomsPilot.Options options, X509Certificate2 server, Caller owner)
    {
        string data = Path.Combine(root, "unwritable-export"), file = Path.Combine(data, HostPolicy.DecisionFile);
        await using var host = await RoomsPilot.BuildAsync(options, server, data);
        var workspace = host.Services.GetRequiredService<IWorkspaceProvider>();
        async Task<WorkspaceDecisionSummary> Offer() => (await workspace.GetOverviewAsync(owner, default)).Engineering.Decisions.Single();
        async Task<string> Approve()
        {
            try { return (await workspace.DecideAsync(owner, (await Offer()).DecisionId, new(Guid.NewGuid(), "approve"), default)).Status; }
            catch (ContractException error) { return error.Code.ToString(); }
        }
        int Files() => Directory.GetFiles(data, "synthetic-report-*").Length + Directory.GetFiles(data, "*.partial").Length;
        long Recorded() => (long)Execute(file, "SELECT count(*) FROM decisions WHERE kind='Export'")!;
        Execute(file, "CREATE TRIGGER busy BEFORE INSERT ON decisions BEGIN SELECT RAISE(ABORT,'busy'); END");
        Check(await Approve() == "Denied" && Files() == 0 && Recorded() == 0 && await Offer() is { Status: "pending", ActionAllowed: true },
            "an export whose decision cannot be recorded is refused, writes nothing and stays open");
        Execute(file, "DROP TRIGGER busy");
        Check(await Approve() == "approved" && Files() == 1 && Recorded() == 1, "the operator can approve it again once the log can be written");
    }

    static async Task Damaged(string root, RoomsPilot.FeatureOptions features, RoomsPilot.Options options, X509Certificate2 server)
    {
        string name = features.AlphaRoom ? "alpha" : "synthetic", data = Path.Combine(root, "damaged-" + name), file = Path.Combine(data, HostPolicy.DecisionFile);
        RoomsPilot.CreatePrivateDirectory(new(data));
        void Overwrite(int page)
        {
            using var stream = File.OpenWrite(file);
            stream.Position = page * 4096;
            stream.Write(Enumerable.Repeat((byte)0xFF, 4096).ToArray());
        }
        foreach (var (fault, problem, harm) in new (string, string, Action)[]
        {
            ("an altered", "was altered.", () => Execute(file, "DROP TRIGGER decisions_no_update")),
            ("a damaged", "is damaged.", () => Overwrite(1)),
            ("an unreadable", "cannot be used: SQLite Error 26: 'file is not a database'.", () => Overwrite(0))
        })
        {
            HostPolicy.OpenLog(data).Dispose();
            harm();
            byte[] before = File.ReadAllBytes(file);
            int called = 0;
            string? message = null;
            try
            {
                await using var host = await RoomsPilot.BuildAsync(options, server, data, syntheticHooks: new(Decorate: inner => new Counted(inner, () => called++)));
            }
            catch (InvalidDataException error) { message = error.Message; }
            Check(message == $"{HostPolicy.DecisionFile} {problem}" && called == 0 && before.SequenceEqual(File.ReadAllBytes(file)),
                $"the {name} host does not start on {fault} decision log, names it and leaves it as it was");
            File.Delete(file);
        }
        await using var again = await RoomsPilot.BuildAsync(options, server, data);
        Check(again.Services.GetRequiredService<SqlitePolicyDecisionLog>().Read().Count == (features.AlphaRoom ? 0 : 4), $"the {name} host starts with a new decision log once the old one is moved away");
    }
}
