using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Poe.Collaboration.Web;
using Poe.Connectors;
using Poe.Contracts;
using PoeWin;

// The host's one connector read (#126, #128), with a built-in transport: no real connector, account or network.
internal static class ConnectorHostChecks
{
    static void Check(bool value, string name)
    {
        if (!value) throw new InvalidOperationException("FAIL connectors: " + name);
        Console.WriteLine("PASS connectors: " + name);
    }

    sealed class Late : TimeProvider
    {
        internal TimeSpan Offset;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + Offset;
    }

    sealed class Watched(IProviderAdapter inner, List<TurnRequest> seen) : IProviderAdapter
    {
        public Task<AgentRegistration> DiscoverAsync(CancellationToken ct) => inner.DiscoverAsync(ct);
        public Task<ProviderHealth> HealthAsync(CancellationToken ct) => inner.HealthAsync(ct);
        public Task<TurnResult> InvokeAsync(TurnRequest request, CancellationToken ct)
        {
            lock (seen) seen.Add(request);
            return inner.InvokeAsync(request, ct);
        }
    }

    internal static async Task Run(X509Certificate2 server, X509Certificate2 peer)
    {
        string root = Integration.PrivateDirectory();
        var pin = peer.GetCertHashString(HashAlgorithmName.SHA256);
        var owner = new Caller(new Guid(Convert.FromHexString(pin).AsSpan(0, 16)));
        SyntheticDispatchContext? synthesis = null;
        var asked = new List<ConnectorQueryRequest>();
        async Task<(WorkspaceOverview Overview, string Text, List<TurnRequest> Turns, string[] Files)> Exercise(string folder, RoomsPilot.FeatureOptions features)
        {
            string data = Path.Combine(root, folder);
            var turns = new List<TurnRequest>();
            await using var host = await RoomsPilot.BuildAsync(new(true, 18741, server.GetCertHashString(HashAlgorithmName.SHA256), pin,
                ConfigVersion: 2, Features: features), server, data, syntheticHooks: new(Decorate: inner => new Watched(inner, turns),
                BeforeDispatch: context => { if (context.Purpose == TurnPurpose.Synthesis) synthesis = context; }, BeforeConnectorQuery: asked.Add));
            var workspace = (SyntheticWorkspace)host.Services.GetRequiredService<IWorkspaceProvider>();
            return (await workspace.GetOverviewAsync(owner, default), workspace.ReadSynthesis(owner), turns,
                [.. Directory.EnumerateFiles(data).Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal)]);
        }
        static SurfaceDescriptor Surface(WorkspaceOverview overview) => overview.Surfaces.Single(s => s.Id == WorkspaceSurfaces.Connect);
        try
        {
            var off = await Exercise("off", new(SyntheticRoom: true));
            Check(off.Turns.Count == 4 && off.Turns.All(t => t.Context.Messages.All(m => m.SenderKind != SenderKind.System)) &&
                !off.Text.Contains(SyntheticConnector.Read, StringComparison.Ordinal), "without the flag no turn is given a connector page");
            Check(off.Overview.Connect is { Enabled: false, ConfiguredConnectors.Length: 0 } && !Surface(off.Overview).Enabled,
                "without the flag the workspace names no connector");

            var on = await Exercise("on", new(SyntheticRoom: true, Connectors: true));
            var planner = on.Turns.Single(t => t.Purpose == TurnPurpose.Synthesis);
            var page = planner.Context.Messages[^1];
            Check(on.Turns.Count == 4 && on.Turns.Where(t => t != planner).All(t => t.Context.Messages.Length == 1) &&
                planner.Context.Messages.Count(m => m.SenderKind == SenderKind.System) == 1, "only the Planner's synthesis is given the page, once");
            page.Validate();
            Check(page.SenderId == Message.SystemSenderId && page.Visibility == Visibility.Recipients && page.RecipientIds.SequenceEqual([planner.AgentId]) &&
                page.TurnId == planner.TurnId && page.Sequence == planner.Context.Messages.Length &&
                page.Provenance == "connector.github.metadata.readonly", "the page names its connector, turn and only reader");
            using (var envelope = JsonDocument.Parse(page.Content))
                Check(envelope.RootElement.GetProperty("trust").GetString() == "untrusted" &&
                    envelope.RootElement.GetRawText().Contains("Built-in synthetic record.", StringComparison.Ordinal),
                    "the page arrives in the gateway's untrusted envelope");
            Check(on.Text.EndsWith(SyntheticConnector.Read, StringComparison.Ordinal) && !on.Text.Contains("Built-in synthetic record.", StringComparison.Ordinal),
                "the synthesis says that a page was read and repeats none of it");
            Check(on.Overview.Connect is { Enabled: true, RemoteAccessEnabled: false, PublicListenerAllowed: false, LoopbackOnly: true } connect &&
                connect.ConfiguredConnectors.SequenceEqual(["GitHub Read-Only Metadata (synthetic)"]) && Surface(on.Overview).Enabled &&
                on.Overview.Surfaces.Count(s => s.Enabled) == 2, "the workspace names the synthetic connector and opens no remote access");
            Check(on.Files.SequenceEqual(off.Files), "the connector writes no file");

            var all = await Exercise("all", new(SyntheticRoom: true, Artifacts: true, Tools: true, LiveSessions: true, SavedSessions: true, Connectors: true));
            Check(all.Overview.Rooms.Single().State == "completed" && all.Text.Contains(SyntheticConnector.Read, StringComparison.Ordinal) &&
                all.Text.EndsWith(SyntheticSavedSessions.Continued, StringComparison.Ordinal), "the connector works beside every other synthetic extension");

            Check(asked.Select(q => (q.ToolCallsUsedInTurn, q.MaxToolCallsInTurn, q.BudgetMaxToolCalls)).SequenceEqual([(0, 2, 2), (1, 2, 2)]), "policy is told of the brief that the same turn read through room_message, and of nothing without it");

            await Refusals(owner, synthesis!, planner);
        }
        finally { Directory.Delete(root, true); }
    }

    static async Task Refusals(Caller owner, SyntheticDispatchContext dispatch, TurnRequest sample)
    {
        var room = dispatch.Spec;
        var seat = room.Seats[0];
        var registration = dispatch.Enrollments[seat.AgentId].Approved;
        long version = dispatch.ClaimVersion;
        using var decisions = new PolicyDecisionChecks.Fixture();
        SyntheticConnector Open(AgentRegistration agent, long revision) => new(owner, room, agent, revision, decisions.Log, TimeProvider.System);
        var connector = Open(registration, seat.ExpectedEnrollmentRevision);
        var turn = sample with { RoomId = room.RoomId, AgentId = seat.AgentId, TurnId = Guid.NewGuid(), DeadlineUtc = DateTimeOffset.UtcNow.AddMinutes(1) };
        async Task<bool> Refused(TurnRequest asked, Func<long> current, int toolCalls = 0)
        {
            try { await connector.ReadAsync(asked, toolCalls, version, current, default); return false; }
            catch (ContractException error) { return error.Code == ErrorCode.Denied; }
        }
        Check(!await Refused(turn, () => version), "the Planner's own turn may read again under a new grant");
        Check(!await Refused(turn, () => version, toolCalls: 1) && await Refused(turn, () => version, toolCalls: 2), "a turn may read once after its brief, and no further");
        Check(await Refused(turn, () => version + 1), "a room that has moved on is refused");
        int asked = 0;
        Check(await Refused(turn, () => asked++ == 0 ? version : version + 1) && asked == 2, "a room that moves during the read gets nothing");
        Check(await Refused(turn with { RoomId = Guid.NewGuid() }, () => version), "another room's turn is refused");
        Check(await Refused(turn with { AgentId = room.Seats[1].AgentId }, () => version), "another agent's turn is refused");
        Check(await Refused(turn with { Purpose = TurnPurpose.InitialAssessment }, () => version), "an assessment turn is refused");
        Check(await Refused(turn with { DeadlineUtc = DateTimeOffset.UtcNow.AddSeconds(-1) }, () => version), "a turn past its deadline is refused");
        // The room version is asked for just before the query, so the confirmation and grants end between their issue and the read.
        var late = new Late();
        connector = new(owner, room, registration, seat.ExpectedEnrollmentRevision, decisions.Log, late);
        long before = decisions.Last;
        Check(await Refused(turn, () => { late.Offset = TimeSpan.FromMinutes(2); return version; }) && decisions.Last == before,
            "a read that the gateway refuses gives the turn nothing, and policy is not asked");
        connector = Open(registration, seat.ExpectedEnrollmentRevision);
        using var stopped = new CancellationTokenSource();
        stopped.Cancel();
        try { await connector.ReadAsync(turn, 0, version, () => version, stopped.Token); Check(false, "a stopped host reads nothing"); }
        catch (OperationCanceledException) { Check(true, "a stopped host reads nothing"); }
        foreach (var (name, open) in new (string, Action)[]
        {
            ("a real client's profile", () => Open(registration with { ExecutionProfile = "native.claude" }, seat.ExpectedEnrollmentRevision)),
            ("another seat", () => Open(registration with { AgentId = room.Seats[1].AgentId }, seat.ExpectedEnrollmentRevision)),
            ("an old enrolment", () => Open(registration, seat.ExpectedEnrollmentRevision + 1))
        })
        {
            bool refused = false;
            try { open(); }
            catch (ContractException error) { refused = error.Code == ErrorCode.Denied; }
            Check(refused, "the connector is never mounted for " + name);
        }
    }
}
