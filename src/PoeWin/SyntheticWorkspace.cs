using System.Collections.Immutable;
using Microsoft.Data.Sqlite;
using Poe.AgentRegistry;
using Poe.Collaboration.Engine.Modes;
using Poe.Collaboration.Engine.Peer;
using Poe.Collaboration.Web;
using Poe.Contracts;
using Poe.Contracts.V2;
using Poe.Policy;
using Poe.Providers;
using Poe.Usage;

namespace PoeWin;

// A single explicitly requested synthetic exercise per host lifetime. All identities, budgets,
// adapters and grants are constructed here; no external enrollment or client supplies any of them.
internal sealed class SyntheticWorkspace(Caller owner) : IWorkspaceProvider
{
    string? synthesisText;
    WorkspaceOverview? overview;
    SyntheticReport? report;
    const string PolicyVersion = "host.synthetic.v2";
    const string Brief = "Independently assess this synthetic room and summarize the three assessments.";
    static readonly ImmutableArray<string> Capabilities =
        PolicyCapabilities.Canonical([PolicyCapabilities.ParticipantsN, PolicyCapabilities.TurnStructured]);

    internal async Task StartAsync(Uri origin, string? artifactDirectory, CancellationToken cancellation)
    {
        using var registryDb = OpenDatabase();
        using var usageDb = OpenDatabase();
        var enrollments = new Dictionary<Guid, HostEnrollment>();
        var inventory = new AgentInventory(registryDb, owner.ActorId, enrollments.GetValueOrDefault, SecretScan.Matches, 3);
        var selections = ImmutableArray.CreateBuilder<AgentSelection>();
        var agents = new List<SyntheticAgent>();
        foreach (var role in new[] { "Planner", "Reviewer", "Observer" })
        {
            var id = Guid.NewGuid();
            var adapter = new ExerciseAdapter(id, Guid.NewGuid());
            var pin = await adapter.DiscoverAsync(cancellation);
            enrollments.Add(id, new(pin, adapter));
            var entry = await inventory.EnrollAsync(owner, id, cancellation);
            entry = await inventory.SetEnabledAsync(owner, id, entry.Revision, true, cancellation);
            selections.Add(new(new(id, role), entry.Revision, [Capability.StructuredResponse]));
            agents.Add(new SyntheticAgent(entry, pin, adapter, role));
        }
        var roster = await inventory.PrepareRosterAsync(owner, Guid.NewGuid(), selections.ToImmutable(), cancellation);
        var project = Guid.NewGuid();
        var spec = new RoomSpec(roster.RoomId, project, "Three-agent synthetic room", StrategyRef.Roundtable,
            [.. roster.Seats.Select(s => new Seat(s.Participant.AgentId, s.Participant.Role, s.ExpectedRevision))],
            new(1, 4, 10, 60, 32768), Classification.NonSensitive, PolicyVersion,
            inventory.ReadAudit(owner, 0, 10)[^1].Sequence, Capabilities);
        var mode = ModeStrategyRegistry.Default.Resolve(spec.Strategy);
        mode.ValidateRoom(spec, requireNew: true);
        var deadline = DateTimeOffset.UtcNow.AddSeconds(spec.Limits.RoomTimeoutSeconds);
        var usage = new UsageLedger(usageDb);
        var turns = new SyntheticTurns(owner, spec, inventory, mode, usage, agents, deadline);
        var peer = new PeerCoordinator(new ExerciseLog(), turns, agents.Select(a => new PeerSeat(a.AgentId, turns)), SecretScan.Matches);
        await peer.OpenAsync(new(roster.RoomId, [.. agents.Select(a => a.AgentId)], Brief, new(3, 0, 1, 0, deadline)), cancellation);
        while (await peer.StepAsync(spec.RoomId, cancellation)) { }
        var state = await peer.ReadAsync(spec.RoomId, cancellation);
        if (state.State != PeerRoomState.Completed || state.Items.Count != agents.Count ||
            state.Items.Any(i => i.Status != TurnStatus.Success || i.Item.Visibility != PeerVisibility.Room))
            throw new InvalidOperationException("The synthetic peer assessments did not complete.");
        // Only public settled answers enter synthesis. Retain their real sender and original turn.
        var context = ImmutableArray.CreateBuilder<Message>();
        context.Add(turns.BriefMessage);
        foreach (var item in state.Items)
            context.Add(new(Guid.NewGuid(), spec.RoomId, context.Count + 1, SenderKind.Agent, item.Item.To, [],
                MessageKind.Proposal, null, item.Item.ItemId, DateTimeOffset.UtcNow, item.Answer!, [], "fixture.synthetic", Visibility.Room));
        var synthesisTurn = Guid.NewGuid();
        var synthesis = await turns.InvokeAsync(agents[0].AgentId, synthesisTurn, TurnPurpose.Synthesis, context.ToImmutable(), cancellation);
        if (synthesis.Status != TurnStatus.Success || synthesis.Answer is null || SecretScan.Matches(synthesis.Answer) ||
            turns.NextSlot is not null)
            throw new InvalidOperationException("The synthetic synthesis did not complete.");
        var totals = usage.Totals(project, BudgetDimension.Room, spec.RoomId);
        if (totals.OpenReservations != 0) throw new InvalidOperationException("A synthetic reservation was left open.");
        var usageSummary = new UsageStatusSummary(UsageStates.Unknown, null, null, 0, 1,
            $"{totals.UnavailableTurns} synthetic turns without provider token measurements.");
        const string disabled = "Disabled in the synthetic room.";
        if (artifactDirectory is not null)
            report = SyntheticReport.Publish(artifactDirectory, owner, project, spec.RoomId, synthesisTurn, synthesis.Answer);
        overview = new WorkspaceOverview(1, [.. WorkspaceSurfaces.All.Select(s =>
            new SurfaceDescriptor(s, char.ToUpperInvariant(s[0]) + s[1..], s == WorkspaceSurfaces.Collaborate,
                s == WorkspaceSurfaces.Collaborate ? "Synthetic room completed." : disabled))],
            Capabilities, [spec.Strategy.Code], [.. agents.Select(a => new WorkspaceAgentSummary(
                a.AgentId, a.Role, a.Pin.ExecutionProfile, "ready", Capabilities, a.Entry.Enabled, "permitted"))],
            [new(spec.RoomId, spec.Title, spec.Strategy.Code, "completed", 1, spec.Limits.MaxRounds,
                turns.Settled.Length, spec.Limits.MaxTurns, 0, state.Unresolved(agents[0].AgentId).Length)],
            usageSummary, new(false, disabled, [], []), new(false, disabled, 0, usageSummary),
            new(false, disabled, "project-memory", false, "C29"), new(false, disabled, true, false, false,
                origin.GetLeftPart(UriPartial.Authority), [], []));
        synthesisText = synthesis.Answer;
    }

    internal string ReadSynthesis(Caller caller) => caller == owner ? synthesisText ?? throw new ContractException(ErrorCode.Unavailable) : throw new ContractException(ErrorCode.Unauthorized);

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
            return result with { Answer = result.Answer + " " + string.Join(" | ", assessments.Select(m => m.Content)) };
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
        var current = overview ?? throw new ContractException(ErrorCode.Unavailable);
        if (report is null) return Task.FromResult(current);
        WorkspaceArtifactSummary? artifact = null;
        try { artifact = report.Read(caller); }
        catch (Exception error) when (error is IOException or InvalidDataException or SqliteException or
            UnauthorizedAccessException or System.Security.SecurityException or System.Text.DecoderFallbackException)
        {
            // The client keeps its previous overview on HTTP failure. Respond with a fresh,
            // explicitly withheld snapshot so a previously verified card is removed.
        }
        bool available = artifact is not null;
        string reason = available ? "Local synthetic report." : "The local report is unavailable or could not be verified.";
        current = current with
        {
            Surfaces = [.. current.Surfaces.Select(s => s.Id == WorkspaceSurfaces.Engineering
                ? s with { Enabled = available, Reason = reason } : s)],
            Engineering = new(available, available ? "" : reason, artifact is null ? [] : [artifact], []),
            Rooms = [current.Rooms.Single() with { ArtifactCount = available ? 1 : 0 }]
        };
        return Task.FromResult(current);
    }

    public Task<WorkspaceDecisionResult> DecideAsync(Caller caller, Guid decisionId, WorkspaceDecisionRequest request,
        CancellationToken cancellation) => throw new ContractException(caller == owner ? ErrorCode.Denied : ErrorCode.Unauthorized);

    sealed record SyntheticAgent(InventoryEntry Entry, AgentRegistration Pin, IProviderAdapter Adapter, string Role)
    {
        public Guid AgentId => Entry.AgentId;
    }

    sealed class PeerSeat(Guid id, SyntheticTurns turns) : IPeerAgent
    {
        public Guid AgentId => id;
        public async Task<PeerOutcome> RunAsync(PeerWork work, CancellationToken cancellation)
        {
            if (work.Item.To != id || work.Item.Kind != PeerWorkKind.Assessment || !work.Context.IsEmpty)
                throw new ContractException(ErrorCode.Denied);
            var result = await turns.InvokeAsync(id, work.Item.ItemId, TurnPurpose.InitialAssessment, [turns.BriefMessage], cancellation);
            return new(result.Status, result.Answer, result.Disagreements, [], result.DiagnosticCode);
        }
    }

    // The log has one coordinator, one room, a fixed three-item budget and no external writer.
    sealed class ExerciseLog : IPeerLog
    {
        ImmutableArray<PeerEvent> events = [];
        Guid? room;

        public Task<ImmutableArray<PeerEvent>> ReadAsync(Guid id, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            if (room.HasValue && room != id) throw new ContractException(ErrorCode.NotFound);
            return Task.FromResult(events);
        }

        public Task<long> AppendAsync(Guid id, long expectedVersion, ImmutableArray<PeerEvent> batch, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            if ((room.HasValue && room != id) || events.Length != expectedVersion) throw new ContractException(ErrorCode.StaleVersion);
            events = events.AddRange(batch.Select((e, i) => e with { Sequence = expectedVersion + i + 1 }));
            room = id;
            return Task.FromResult((long)events.Length);
        }
    }

    sealed class SyntheticTurns : IPeerPolicy
    {
        const long Ceiling = 256;
        readonly Caller owner;
        readonly RoomSpec spec;
        readonly AgentInventory registry;
        readonly ICollaborationModeStrategy mode;
        readonly UsageLedger usage;
        readonly IReadOnlyDictionary<Guid, SyntheticAgent> agents;
        readonly DateTimeOffset deadline;
        readonly InMemoryGrantAuthority grants = new();
        readonly CapabilityPolicyEngine policy;
        internal ImmutableArray<SettledSlot> Settled { get; private set; } = [];
        internal Slot? NextSlot => mode.Next(spec, Settled);
        internal Message BriefMessage { get; }

        internal SyntheticTurns(Caller owner, RoomSpec spec, AgentInventory registry, ICollaborationModeStrategy mode,
            UsageLedger usage, IEnumerable<SyntheticAgent> enrolled, DateTimeOffset deadline)
        {
            this.owner = owner;
            this.spec = spec;
            this.registry = registry;
            this.mode = mode;
            this.usage = usage;
            this.deadline = deadline;
            agents = enrolled.ToDictionary(a => a.AgentId);
            var project = spec.ProjectId!.Value;
            policy = new(new(PolicyProfile.V2BoundedExtension, PolicyVersion, owner.ActorId,
                [new(owner, PrincipalRole.Operator, [project], CanApproveActions: true)], []), grants);
            usage.SetBudget(project, BudgetDimension.Room, spec.RoomId, Ceiling * spec.Limits.MaxTurns);
            foreach (var agent in agents.Values)
            {
                usage.SetBudget(project, BudgetDimension.Provider, agent.Pin.ProviderId, Ceiling * 2);
                grants.Issue(new(spec.RoomId, null, agent.AgentId), Capabilities, [], PolicyVersion, deadline);
            }
            BriefMessage = new(Guid.NewGuid(), spec.RoomId, 1, SenderKind.Operator, owner.ActorId, [], MessageKind.Question,
                null, null, DateTimeOffset.UtcNow, Brief, [], "host.synthetic", Visibility.Room);
        }

        public ImmutableArray<string> Effective(Guid roomId, Guid agentId) =>
            roomId == spec.RoomId && agents.ContainsKey(agentId) ? Capabilities : [];
        public bool AuthorizeDispatch(Guid roomId, Guid agentId, WorkItem item, ImmutableArray<string> effective) =>
            roomId == spec.RoomId && item.To == agentId && item.Kind == PeerWorkKind.Assessment &&
            NextSlot is { Purpose: TurnPurpose.InitialAssessment } slot && slot.AgentId == agentId && effective.SequenceEqual(Capabilities);
        public bool AuthorizeDelegation(Guid roomId, Guid delegator, Guid delegatee, ImmutableArray<string> delegated) => false;

        internal async Task<TurnResult> InvokeAsync(Guid id, Guid turn, TurnPurpose purpose, ImmutableArray<Message> context, CancellationToken ct)
        {
            if (NextSlot is not { } slot || slot.AgentId != id || slot.Purpose != purpose)
                throw new ContractException(ErrorCode.Denied);
            await registry.PrepareRosterAsync(owner, spec.RoomId, [.. spec.Seats.Select(s => new AgentSelection(
                new(s.AgentId, s.Role), s.ExpectedEnrollmentRevision, [Capability.StructuredResponse]))], ct);
            var agent = agents[id];
            var registered = await registry.InspectAsync(owner, id, ct);
            var pin = new AgentPolicyPin(id, agent.Pin.ProviderId, null, agent.Pin.ModelId, agent.Pin.ExecutionProfile,
                Capabilities, registered.Entry.Revision, registered.Registration.Enabled, registered.Registration.PolicyStatus,
                TermsAttestation.Permitted, BillingMode.Fixture, false, IsolationTier.ReadOnlyPilotSeat, false, []);
            var scope = new UsageScope(spec.ProjectId!.Value, spec.RoomId, pin.ProviderId);
            var roomUse = usage.Totals(scope.Project, BudgetDimension.Room, scope.Room);
            var providerUse = usage.Totals(scope.Project, BudgetDimension.Provider, scope.Provider);
            var decision = policy.AuthorizeTurn(new(owner, scope.Project, spec.RoomId, turn, Settled.Length + 1, Settled.Length + 1,
                RoomMode.Roundtable, spec.Classification, spec.PolicyVersion, agents.Count, 1, 1,
                spec.RegistryRevision, registry.ReadAudit(owner, 0, 10)[^1].Sequence, pin, pin.ComputeIdentityDigest(),
                agent.Entry.Revision, [.. agents.Values.Select(a => a.Pin.ProviderId)], Capabilities, Capabilities,
                new(Ceiling * spec.Limits.MaxTurns, (long)roomUse.BudgetConsumed, Ceiling * 2, (long)providerUse.BudgetConsumed,
                    Ceiling, (int)Ceiling, 0, spec.Limits.TurnTimeoutSeconds, roomUse.UnavailableTurns != 0)));
            if (!decision.IsPermitted || grants.CurrentRevision(scope.Room, id) != decision.GrantRevision ||
                usage.Reserve(turn, scope, Ceiling) != Admission.Granted)
                throw new ContractException(ErrorCode.Denied);
            var turnDeadline = DateTimeOffset.UtcNow.AddSeconds(spec.Limits.TurnTimeoutSeconds);
            var request = new TurnRequest(spec.RoomId, turn, id, slot.Round, purpose, RoomMode.Roundtable, slot.Role,
                new(context, false, null), turnDeadline < deadline ? turnDeadline : deadline, [Capability.StructuredResponse]);
            var result = await agent.Adapter.InvokeAsync(request, ct);
            result.Validate();
            usage.SettleVendorUsage(turn, scope, result.Usage);
            Settled = Settled.Add(new(slot, result.Status));
            return result;
        }
    }
}
