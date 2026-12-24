using System.Collections.Immutable;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Poe.AgentRegistry;
using Poe.Artifacts;
using Poe.Collaboration.Engine.Modes;
using Poe.Collaboration.Engine.Peer;
using Poe.Collaboration.Web;
using Poe.Connectors;
using Poe.Contracts;
using Poe.Contracts.V2;
using Poe.Policy;
using Poe.Providers;
using Poe.Usage;

namespace PoeWin;

// A single explicitly requested synthetic exercise per host lifetime. All identities, budgets,
// adapters and grants are constructed here; no external enrollment or client supplies any of them.
internal sealed class SyntheticWorkspace(Caller owner, WorkspaceOverview overview, string synthesisText,
    SyntheticReportSource reportSource, SqlitePolicyDecisionLog decisions, TimeProvider clock, SyntheticWorkspaceHooks? hooks,
    SyntheticLiveSessions? live, SyntheticEngineering? engineering) : IWorkspaceProvider, IAsyncDisposable
{
    SyntheticReport? report;
    internal SyntheticLiveSessions? Live { get; } = live;
    internal SyntheticEngineering? Engineering { get; } = engineering;
    internal const string PolicyVersion = "host.synthetic.v2";
    internal const string Brief = "Independently assess this synthetic room and summarize the three assessments.";
    internal const string SynthesisRequest = "Synthesize the three public assessments in seat order.";

    internal static async Task<SyntheticWorkspace> StartAsync(Caller owner, Uri origin, SqlitePolicyDecisionLog decisions,
        CancellationToken cancellation, SyntheticWorkspaceHooks? hooks = null, Func<string>? openToolDirectory = null, string? liveDirectory = null,
        Func<string>? openSessionDirectory = null, bool connectors = false, bool engineering = false, bool personalMemory = false)
    {
        var clock = hooks?.Clock ?? TimeProvider.System;
        var capabilities = SyntheticTurnAuthority.Capabilities;
        using var registryDb = OpenDatabase();
        using var usageDb = OpenDatabase();
        var enrollments = new Dictionary<Guid, HostEnrollment>();
        var inventory = new AgentInventory(registryDb, owner.ActorId, enrollments.GetValueOrDefault, SecretScan.Matches, 3);
        var selections = ImmutableArray.CreateBuilder<AgentSelection>();
        var agents = new List<SyntheticAgent>();
        foreach (var role in new[] { "Planner", "Reviewer", "Observer" })
        {
            var id = Guid.NewGuid();
            IProviderAdapter builtin = new ExerciseAdapter(id, Guid.NewGuid());
            var pin = await builtin.DiscoverAsync(cancellation);
            var adapter = hooks?.Decorate?.Invoke(builtin) ?? builtin;
            enrollments.Add(id, new(pin, adapter));
            var entry = await inventory.EnrollAsync(owner, id, cancellation);
            entry = await inventory.SetEnabledAsync(owner, id, entry.Revision, true, cancellation);
            selections.Add(new(new(id, role), entry.Revision, [Capability.StructuredResponse]));
            agents.Add(new(entry, pin, adapter, role));
        }
        var roster = await inventory.PrepareRosterAsync(owner, Guid.NewGuid(), selections.ToImmutable(), cancellation);
        var project = Guid.NewGuid();
        var spec = new RoomSpec(roster.RoomId, project, "Three-agent synthetic room", StrategyRef.Roundtable,
            [.. roster.Seats.Select(s => new Seat(s.Participant.AgentId, s.Participant.Role, s.ExpectedRevision))],
            new(1, 4, 10, 60, 32768), Classification.NonSensitive, PolicyVersion,
            SyntheticTurnAuthority.RegistryWatermark(inventory, owner), capabilities);
        var mode = ModeStrategyRegistry.Default.Resolve(spec.Strategy);
        mode.ValidateRoom(spec, requireNew: true);
        var deadline = clock.GetUtcNow().AddSeconds(spec.Limits.RoomTimeoutSeconds);
        var usage = new UsageLedger(usageDb);
        var grants = new InMemoryGrantAuthority();
        var authority = new SyntheticTurnAuthority(owner, spec, inventory, usage, agents.Select(a => (a.Entry, a.Pin)), grants, decisions, deadline, clock);
        var planner = agents[0];
        var turns = new SyntheticTurns(spec, mode, authority, clock, openToolDirectory is null ? null :
            () => new SyntheticToolTurn(openToolDirectory(), owner, spec, planner.Pin, planner.Entry.Revision, decisions, clock),
            connectors ? new SyntheticConnector(owner, spec, planner.Pin, planner.Entry.Revision, decisions, clock, hooks?.BeforeConnectorQuery) : null);
        string? refusal = null;
        var log = new SyntheticPeerLog((settlement, _) =>
            {
                turns.Settle(settlement);
                if (settlement.Status == TurnStatus.Denied) refusal = settlement.Reason;
            },
            (settlement, state) => hooks?.AfterSettlement?.Invoke(state, usage.Totals(project, BudgetDimension.Room, spec.RoomId), settlement));
        var brief = new Message(Guid.NewGuid(), spec.RoomId, 1, SenderKind.Operator, owner.ActorId, [], MessageKind.Question,
            null, null, clock.GetUtcNow(), Brief, [], "host.synthetic", Visibility.Room);
        void BeforeDispatch(PeerWork work, Slot slot) => hooks?.BeforeDispatch?.Invoke(
            new(work, slot.Purpose, spec, owner, inventory, enrollments, grants, usage, log.ClaimVersion, log.State));
        using var saved = openSessionDirectory is null ? null
            : new SyntheticSavedSessions(openSessionDirectory(), owner, spec, planner.Pin, planner.Entry.Revision, decisions, deadline, clock);
        if (saved is not null) agents[0] = planner with { Adapter = saved.Seat(planner.Adapter) };
        var seats = agents.Select(agent => new SyntheticPeerSeat(agent.Pin, agent.Adapter, turns, log, brief, BeforeDispatch));
        var peer = new PeerCoordinator(log, turns, seats, SecretScan.Matches, clock);
        await peer.OpenAsync(new(spec.RoomId, [.. agents.Select(a => a.AgentId)], Brief, new(4, 1, 1, 0, deadline)), cancellation);
        while (await peer.StepAsync(spec.RoomId, cancellation))
        {
            cancellation.ThrowIfCancellationRequested();
            if (log.State.Items.Any(i => i.State == PeerItemState.Settled && i.Status != TurnStatus.Success))
                throw new InvalidOperationException("The synthetic room did not complete." + (refusal is null ? "" : $" A turn was refused: {refusal}."));
        }
        cancellation.ThrowIfCancellationRequested();
        var state = log.State;
        var completed = state.Items;
        if (state.State != PeerRoomState.Completed || state.StateReason != PeerReasons.Quiescent ||
            completed.Count != spec.Limits.MaxTurns || completed.Any(i => i.Status != TurnStatus.Success) ||
            turns.NextSlot(state) != null || completed[^1].Item.Kind != PeerWorkKind.ReviewRequest ||
            completed[^1].Answer is not { } synthesis)
            throw new InvalidOperationException("The synthetic room did not complete.");
        saved?.End();
        var totals = usage.Totals(project, BudgetDimension.Room, spec.RoomId);
        if (totals.OpenReservations != 0) throw new InvalidOperationException("A synthetic reservation was left open.");
        var usageSummary = new UsageStatusSummary(UsageStates.Unknown, null, null, 0, 1,
            $"{totals.UnavailableTurns} synthetic turns without provider token measurements.");
        const string disabled = "Disabled in the synthetic room.";
        string connect = connectors ? "One synthetic connector page, read for the Planner. No network, account or remote access." : disabled;
        var summary = new WorkspaceOverview(1, [.. WorkspaceSurfaces.All.Select(s =>
            new SurfaceDescriptor(s, char.ToUpperInvariant(s[0]) + s[1..],
                s == WorkspaceSurfaces.Collaborate || connectors && s == WorkspaceSurfaces.Connect, s switch {
                    WorkspaceSurfaces.Collaborate => "Synthetic room completed.", WorkspaceSurfaces.Connect => connect, _ => disabled }))],
            capabilities, [spec.Strategy.Code], [.. agents.Select(a => new WorkspaceAgentSummary(
                a.AgentId, a.Role, a.Pin.ExecutionProfile, "ready", capabilities, a.Entry.Enabled, "permitted"))],
            [new(spec.RoomId, spec.Title, spec.Strategy.Code, "completed", 1, spec.Limits.MaxRounds,
                completed.Count, spec.Limits.MaxTurns, 0, state.Unresolved(agents[0].AgentId).Length)],
            usageSummary, new(false, disabled, [], []), new(false, disabled, 0, usageSummary),
            new(false, disabled, "project-memory", false, "C29"), new(connectors, connect, true, false, false,
                origin.GetLeftPart(UriPartial.Authority), [], connectors ? [SyntheticConnector.Descriptor.DisplayName + " (synthetic)"] : []));
        if (personalMemory) summary = summary with
        {
            Surfaces = [.. summary.Surfaces.Select(s => s.Id == WorkspaceSurfaces.Memory
                ? s with { Enabled = true, Reason = "Personal notes on this host." } : s)],
            Memory = new(true, "", "surface-memory-mount", true, "C29")
        };
        var reportSource = new SyntheticReportSource(new(project, spec.RoomId, completed[^1].Item.ItemId, ArtifactKind.Report),
            planner.Pin, planner.Entry.Revision, state.Version);
        var live = liveDirectory is null ? null : new SyntheticLiveSessions(liveDirectory, owner, spec,
            planner.Pin, planner.Entry.Revision, decisions, clock);
        var plan = engineering ? new SyntheticEngineering(owner, spec, state.Version, completed[^1].Item.ItemId, synthesis, clock) : null;
        return new(owner, summary, synthesis, reportSource, decisions, clock, hooks, live, plan);
    }

    internal void PublishReport(string directory, ILogger logger) =>
        report = SyntheticReport.Publish(directory, owner, reportSource, synthesisText, decisions, clock, logger, hooks?.BeforeExportCompletes);

    internal string ReadSynthesis(Caller caller) => caller == owner ? synthesisText : throw new ContractException(ErrorCode.Unauthorized);

    // The offline adapter makes the synthesis a function of what actually crossed the adapter
    // boundary. Distinct role labels let the operator identify each independent assessment.
    sealed class ExerciseAdapter(Guid agent, Guid provider) : IProviderAdapter
    {
        readonly IProviderAdapter inner = NativeAdapter.CreateSynthetic(agent, provider);
        public Task<AgentRegistration> DiscoverAsync(CancellationToken ct) => inner.DiscoverAsync(ct);
        public Task<ProviderHealth> HealthAsync(CancellationToken ct) => inner.HealthAsync(ct);

        public async Task<TurnResult> InvokeAsync(TurnRequest request, CancellationToken ct)
        {
            var result = await inner.InvokeAsync(request, ct);
            if (result.Status != TurnStatus.Success) return result;
            if (request.Purpose == TurnPurpose.InitialAssessment)
                return result with { Answer = request.Role + " — " + result.Answer };
            var assessments = request.Context.Messages.Where(m => m.SenderKind == SenderKind.Agent).ToArray();
            if (request.Purpose != TurnPurpose.Synthesis || assessments.Length != 3 ||
                assessments.Select(m => m.SenderId).Distinct().Count() != 3 ||
                assessments.Any(m => m.Kind != MessageKind.Proposal || m.Visibility != Visibility.Room || m.TurnId is null))
                return new(TurnStatus.Denied, null, null, "host.assessments_incomplete", []);
            string answer = result.Answer + " " + string.Join(" | ", assessments.Select(m => m.Content));
            return result with { Answer = request.Context.Messages.Any(m => m.SenderKind == SenderKind.System) ? answer + SyntheticConnector.Read : answer };
        }
    }

    static SqliteConnection OpenDatabase()
    {
        var db = new SqliteConnection("Data Source=:memory:;Pooling=False");
        db.Open();
        return db;
    }

    public Task<WorkspaceOverview> GetOverviewAsync(Caller caller, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (caller != owner) throw new ContractException(ErrorCode.Unauthorized);
        var current = overview;
        if (Live is { } sessions)
        {
            var inventory = sessions.Inventory(caller);
            current = current with
            {
                Surfaces = [.. current.Surfaces.Select(surface => surface.Id == WorkspaceSurfaces.Live
                    ? surface with { Enabled = true, Reason = "Synthetic interactive sessions." } : surface)],
                Live = new(inventory.Enabled, inventory.DisabledReason, inventory.ActiveSessions, current.Usage)
            };
        }
        if (Engineering is { } plan)
            current = WithEngineering(current, true, "Synthetic engineering plan.") with { Engineering = new(true, "", [], [plan.Summary]) };
        if (report is null) return Task.FromResult(current);
        (WorkspaceArtifactSummary Artifact, WorkspaceDecisionSummary Decision)? shown;
        try
        {
            hooks?.BeforeReportRead?.Invoke();
            shown = report.Read(caller);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            // Return a fresh overview so the client clears a previously verified artifact.
            shown = null;
        }
        cancellation.ThrowIfCancellationRequested();
        bool available = shown is not null;
        string reason = available ? "Local synthetic report." : "The local report is unavailable or could not be verified.";
        // A mounted plan keeps the surface open when the report cannot be read. The page shows the reason with the empty list.
        bool open = available || Engineering is not null;
        return Task.FromResult(WithEngineering(current, open, reason) with
        {
            Engineering = shown is { } item
             ? new(true, "", [item.Artifact], [.. current.Engineering.Decisions, item.Decision])
             : new(open, reason, [], current.Engineering.Decisions),
            Rooms = [current.Rooms.Single() with { ArtifactCount = available ? 1 : 0 }]
        });
    }

    static WorkspaceOverview WithEngineering(WorkspaceOverview overview, bool enabled, string reason) => overview with
    {
        Surfaces = [.. overview.Surfaces.Select(s => s.Id == WorkspaceSurfaces.Engineering ? s with { Enabled = enabled, Reason = reason } : s)]
    };

    public Task<WorkspaceDecisionResult> DecideAsync(Caller caller, Guid decisionId, WorkspaceDecisionRequest request,
        CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (caller != owner) throw new ContractException(ErrorCode.Unauthorized);
        if (Engineering is { } plan && (report is null || decisionId == plan.Summary.DecisionId))
         return plan.DecideAsync(caller, decisionId, request, cancellation);
     if (report is null) throw new ContractException(ErrorCode.Denied);
        return Task.FromResult(report.Decide(caller, decisionId, request));
    }

    public ValueTask DisposeAsync() => Live?.DisposeAsync() ?? ValueTask.CompletedTask;

    sealed record SyntheticAgent(InventoryEntry Entry, AgentRegistration Pin, IProviderAdapter Adapter, string Role)
    {
        public Guid AgentId => Entry.AgentId;
    }
}

internal sealed record SyntheticWorkspaceHooks(Func<IProviderAdapter, IProviderAdapter>? Decorate = null,
    Action<SyntheticDispatchContext>? BeforeDispatch = null, Action<PeerState, UsageTotals, PeerEvent>? AfterSettlement = null,
    TimeProvider? Clock = null, Action? BeforeReportRead = null, Action<ConnectorQueryRequest>? BeforeConnectorQuery = null,
    Action? BeforeExportCompletes = null);

internal sealed record SyntheticDispatchContext(PeerWork Work, TurnPurpose Purpose, RoomSpec Spec, Caller Owner,
    AgentInventory Registry, IDictionary<Guid, HostEnrollment> Enrollments, InMemoryGrantAuthority Grants, UsageLedger Usage,
    long ClaimVersion, PeerState State);
