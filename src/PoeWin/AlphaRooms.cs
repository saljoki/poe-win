using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Text;
using Microsoft.Data.Sqlite;
using Poe.AgentRegistry;
using Poe.Collaboration.Engine.Modes;
using Poe.Collaboration.Engine.Peer;
using Poe.Collaboration.Store;
using Poe.Collaboration.Web;
using Poe.Contracts;
using Poe.Contracts.V2;
using Poe.Policy;
using Poe.Providers;
using Poe.Runtime.Windows.Collaboration;
using Poe.Usage;

namespace PoeWin;

// The release profile currently mounts only local fixture adapters. The existing v1 native pilot
// remains mounted by its own composition and never participates in an alpha room.
internal sealed class AlphaRooms : IWorkspaceProvider, IDisposable
{
    const string PolicyVersion = "host.alpha.fixture";
    const string Disabled = "Unavailable in this Alpha Rooms profile.";
    const int MaxTurnsSeconds = 45;
    internal const int MaxOperatorTextBytes = 4096;
    static readonly ICollaborationModeStrategy Strategy = ModeStrategyRegistry.Default.Resolve(StrategyRef.Roundtable);
    static readonly ImmutableArray<Capability> TurnCapabilities = [Capability.StructuredResponse];
    static readonly (Guid Agent, Guid Provider)[] FixtureIds =
    [
        (new("5f187d9b-7efd-48b5-a2de-d9f6e96f71a1"), new("483ca610-4a7b-4a9a-8e6c-469b48038e31")),
        (new("68a1af69-4e14-4420-833d-c63f0c3112d1"), new("477f2721-637f-4045-844d-5e48612327d9")),
        (new("de651a99-648c-4e4f-ab71-a1a142dc80a9"), new("8d591814-4b0e-454a-86ef-cc4ed66489a0"))
    ];

    internal static Guid FixtureAgent(int index) => FixtureIds[index].Agent;

    readonly Caller owner;
    readonly Uri origin;
    readonly string data;
    readonly TimeProvider clock;
    readonly AlphaHostHooks? hooks;
    readonly Dictionary<Guid, FixtureSeat> seats = [];
    readonly ConcurrentDictionary<Guid, SyntheticTurnAuthority> admissions = [];
    readonly InMemoryGrantAuthority grants = new();
    SqliteConnection? registryDb, usageDb;
    AgentInventory registry = null!;
    UsageLedger usage = null!;
    readonly AlphaRoomService service;
    readonly AlphaHoldRecovery holds;

    internal IAlphaRoomService Rooms => service;
    internal AlphaHoldRecovery Holds => holds;

    internal AlphaRooms(Caller owner, Uri origin, string data, SqliteRoomStore store, AlphaHostHooks? hooks)
    {
        this.owner = owner;
        this.origin = origin;
        this.data = data;
        this.hooks = hooks;
        clock = hooks?.Clock ?? TimeProvider.System;
        service = new(store, new FixturePolicy(), Bind, SecretScan.Matches, clock, Schedule, AuthorizeStartAsync,
            cancelOnly: HasUnsuccessfulSettlement);
        // Alpha composes no native seats yet (A01, #174), so production binds none; tests bind fixture seats to A02 records.
        holds = new(owner, service, clock, hooks?.SeatAccounts ?? [], ProviderOf);
    }

    internal async Task InitializeAsync(CancellationToken ct)
    {
        registryDb = OpenPrivateDatabase(data, "alpha-registry.sqlite");
        usageDb = OpenPrivateDatabase(data, "alpha-usage.sqlite");
        registry = new AgentInventory(registryDb, owner.ActorId,
            id => seats.TryGetValue(id, out var seat) ? seat.Enrollment : null, SecretScan.Matches, 3);
        usage = new UsageLedger(usageDb);
        var known = registry.List(owner, null, RoomApi.MaxPageSize).ToDictionary(a => a.AgentId);
        for (int i = 0; i < FixtureIds.Length; i++)
        {
            var (agentId, providerId) = FixtureIds[i];
            IProviderAdapter builtin = new FixtureAdapter(agentId, providerId);
            var pin = await builtin.DiscoverAsync(ct);
            seats.Add(agentId, new($"Synthetic agent {i + 1}", new(pin, hooks?.Decorate?.Invoke(builtin) ?? builtin)));
            if (!known.TryGetValue(agentId, out var enrolled))
                enrolled = await registry.EnrollAsync(owner, agentId, ct);
            if (enrolled.Revision == 1 && !enrolled.Enabled)
                await registry.SetEnabledAsync(owner, agentId, enrolled.Revision, true, ct);
        }
    }

    static SqliteConnection OpenPrivateDatabase(string directory, string name)
    {
        foreach (string suffix in new[] { "", "-wal", "-shm", "-journal" })
        {
            var file = new FileInfo(Path.Combine(directory, name + suffix));
            try
            {
                if ((File.GetAttributes(file.FullName) & FileAttributes.Directory) != 0)
                    throw new UnauthorizedAccessException("Unexpected Alpha Rooms data entry.");
                RoomsPilot.CheckPrivate(file);
                SyntheticReport.RequireSingleLink(file.FullName);
            }
            catch (FileNotFoundException) { }
        }
        string path = Path.Combine(directory, name);
        if (!OperatingSystem.IsWindows() && !File.Exists(path))
        {
            using var privateFile = new FileStream(path, new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
            });
        }
        var database = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Pooling = false, DefaultTimeout = 5
        }.ToString());
        try { database.Open(); return database; }
        catch { database.Dispose(); throw; }
    }

    internal async Task<AlphaRoomSnapshot> CreateAsync(Caller caller, Guid key, string title, string brief,
        ImmutableArray<Participant> participants, int deadlineMinutes, CancellationToken ct)
    {
        RequireOwner(caller);
        if (title is null || brief is null ||
            participants.IsDefault || participants.Length is < 2 or > 3 ||
            participants.Any(p => p is null) || participants.Select(p => p.AgentId).Distinct().Count() != participants.Length ||
            deadlineMinutes is < 1 or > 60)
            throw new ContractException(ErrorCode.InvalidInput);
        if (brief.Length != 0) ValidateOperatorText(key, 1, brief);
        foreach (var participant in participants) participant.Validate();

        // Use the original pins for an exact response retry, including after a seat has been disabled.
        AlphaRoomSnapshot? existing = null;
        try { existing = await service.GetAsync(caller, key, ct); }
        catch (ContractException error) when (error.Code == ErrorCode.NotFound) { }
        ImmutableArray<long> revisions;
        ImmutableArray<Guid> accounts;
        if (existing is not null)
        {
            if (!existing.Room.Participants.SequenceEqual(participants)) throw new ContractException(ErrorCode.Conflict);
            revisions = existing.Room.Revisions;
            accounts = existing.Room.AccountIds;
        }
        else
        {
            var inventory = registry.List(owner, null, RoomApi.MaxPageSize).ToDictionary(s => s.AgentId);
            var selected = participants.Select(p =>
                seats.ContainsKey(p.AgentId) && inventory.TryGetValue(p.AgentId, out var entry) && entry.Enabled
                    ? entry : throw new ContractException(ErrorCode.Denied)).ToArray();
            revisions = [.. selected.Select(s => s.Revision)];
            accounts = [.. selected.Select(s => holds.AccountFor(s.AgentId, s.ProviderId))];
            foreach (var account in selected.SelectMany(s => holds.AccountsFor(s.AgentId, s.ProviderId)))
                if (await service.IsQuarantinedAsync(account, ct)) throw new ContractException(ErrorCode.Denied);
            await RequireReadyAsync(participants, ct);
        }

        var room = new AlphaRoomCreate(key, title, participants, brief,
            new(Turns(participants.Length) + 3, 1, 1, 0, DateTimeOffset.UnixEpoch),
            Revisions: revisions, DeadlineMinutes: deadlineMinutes, AccountIds: accounts);
        Strategy.ValidateRoom(Spec(room), requireNew: true);
        return await service.CreateAsync(caller, room, key, ct);
    }

    internal static void ValidateOperatorText(Guid key, long version, string text)
    {
        if (Encoding.UTF8.GetByteCount(text) > MaxOperatorTextBytes) throw new ContractException(ErrorCode.TooLarge);
        new PostMessage(version, key, [], MessageKind.Question, null, text).Validate();
    }

    internal async Task<ImmutableArray<AgentView>> AgentsAsync(Caller caller, CancellationToken ct)
    {
        RequireOwner(caller);
        var entries = registry.List(owner, null, RoomApi.MaxPageSize);
        var result = ImmutableArray.CreateBuilder<AgentView>(entries.Count);
        foreach (var entry in entries)
        {
            if (!seats.TryGetValue(entry.AgentId, out var seat)) continue;
            var hold = await HoldAsync(entry, ct);
            AgentStatus? observed = null;
            NativeSeatAvailability? native = null;
            if (entry.Enabled && hold is null)
            {
                try { observed = await registry.InspectAsync(owner, entry.AgentId, ct); }
                catch (ContractException) { }
                native = await holds.AvailabilityAsync(entry.AgentId, ct);
            }
            var health = hold switch
            {
                TurnStatus.UsageLimited => ProviderHealth.UsageLimited,
                TurnStatus.AuthRequired => ProviderHealth.AuthRequired,
                TurnStatus.Unknown => ProviderHealth.Unknown,
                _ => native switch
                {
                    NativeSeatAvailability.AuthRequired => ProviderHealth.AuthRequired,
                    NativeSeatAvailability.UsageHeld => ProviderHealth.UsageLimited,
                    NativeSeatAvailability.Unknown => ProviderHealth.Unknown,
                    NativeSeatAvailability.Denied => ProviderHealth.Denied,
                    NativeSeatAvailability.Unavailable => ProviderHealth.Unavailable,
                    _ => observed?.Health
                }
            };
            bool eligible = native is null or NativeSeatAvailability.Ready &&
                observed is { Health: ProviderHealth.Ready, Registration.Enabled: true, Registration.PolicyStatus: Entitlement.Permitted };
            var authorization = eligible ? "permitted" : !entry.Enabled || health is ProviderHealth.Denied or ProviderHealth.AuthRequired
                ? "denied" : "unverified";
            bool quotaHeld = hold == TurnStatus.Unknown || health == ProviderHealth.UsageLimited;
            var quota = quotaHeld ? "held" : eligible ? "available" : "unverified";
            var reason = !entry.Enabled ? "disabled" : hold == TurnStatus.Unknown ? PeerReasons.TurnUnknown : quotaHeld ? "usageHeld" :
                eligible ? null : health == ProviderHealth.AuthRequired ? "authRequired" : "unavailable";
            result.Add(new(entry.AgentId, entry.ProviderId, seat.Name, seat.Enrollment.Approved.ModelId, "synthetic",
                entry.Enabled ? "enrolled" : "disabled", eligible ? "eligible" : "blocked", authorization, quota, reason, eligible));
        }
        return result.ToImmutable();
    }

    void RequireOwner(Caller caller)
    {
        if (caller != owner) throw new ContractException(ErrorCode.Unauthorized);
    }

    internal async Task<string[]> AllowedActionsAsync(AlphaRoomSnapshot room, CancellationToken ct, bool? active)
    {
        var state = room.State;
        if (state.State is PeerRoomState.Running or PeerRoomState.Paused && HasUnsuccessfulSettlement(state)) return ["cancel"];
        if (state.State == PeerRoomState.Running) return ["steer", "pause", "cancel"];
        if (state.State is not (PeerRoomState.Draft or PeerRoomState.Paused)) return [];
        string[] controls = state.State == PeerRoomState.Draft ? ["editBrief", "cancel"] : ["steer", "cancel"];
        if (string.IsNullOrWhiteSpace(room.Room.Brief) || state.OpenClaim.HasValue ||
            state.State == PeerRoomState.Paused && state.Room.Budget.DeadlineUtc <= clock.GetUtcNow())
            return controls;

        // Read trusted roster state without launching or probing a provider to render controls.
        var inventory = registry.List(owner, null, RoomApi.MaxPageSize).ToDictionary(s => s.AgentId);
        foreach (var selection in Selections(room.Room))
        {
            if (!inventory.TryGetValue(selection.Participant.AgentId, out var entry) || !entry.Enabled ||
                entry.Revision != selection.ExpectedRevision ||
                await HoldAsync(entry, ct) is not null ||
                await holds.AvailabilityAsync(entry.AgentId, ct) is not (null or NativeSeatAvailability.Ready))
                return controls;
        }
        if (state.State == PeerRoomState.Draft && (active ?? (await service.ListAsync(owner, ct)).Any(other =>
            other.State.State is PeerRoomState.Running or PeerRoomState.Paused || other.State.OpenClaim.HasValue))) return controls;
        return [.. controls, state.State == PeerRoomState.Draft ? "start" : "resume"];
    }

    static int Turns(int seats) => 2 * seats + 1;

    static RoomSpec Spec(AlphaRoomCreate room, long watermark = 0) =>
        new(room.RoomId, room.RoomId, room.Title, StrategyRef.Roundtable,
            [.. room.Participants.Select((p, i) => new Seat(p.AgentId, p.Role, room.Revisions[i]))],
            new(2, Turns(room.Participants.Length), MaxTurnsSeconds, room.DeadlineMinutes * 60, 65536),
            Classification.NonSensitive, PolicyVersion, watermark, SyntheticTurnAuthority.Capabilities);

    IEnumerable<IPeerAgent> Bind(Caller caller, AlphaRoomCreate room)
    {
        RequireOwner(caller);
        return room.Participants.Select(p => new FixturePeerSeat(this, p.AgentId));
    }

    async Task AuthorizeStartAsync(Caller caller, AlphaRoomCreate room, CancellationToken ct)
    {
        RequireOwner(caller);
        Strategy.ValidateRoom(Spec(room), requireNew: true);
        if (room.Budget.DeadlineUtc != DateTimeOffset.UnixEpoch && room.Budget.DeadlineUtc <= clock.GetUtcNow())
            throw new ContractException(ErrorCode.InvalidState);
        foreach (var account in room.AccountIds)
            if (await service.IsQuarantinedAsync(account, ct)) throw new ContractException(ErrorCode.Denied);
        // The seat may have been bound to a hold key, or re-enrolled, since the room was created (#176): check its accounts now.
        var inventory = registry.List(owner, null, RoomApi.MaxPageSize).ToDictionary(s => s.AgentId);
        foreach (var participant in room.Participants)
            if (inventory.TryGetValue(participant.AgentId, out var entry) && await HoldAsync(entry, ct) is not null)
                throw new ContractException(ErrorCode.Denied);
        // Re-admission after a released sign-in hold needs a fresh Ready from every bound native seat (#176).
        await RequireReadyAsync(room.Participants, ct);
        try
        {
            await registry.PrepareRosterAsync(owner, room.RoomId, Selections(room), ct);
        }
        catch (ContractException error) when (error.Code is ErrorCode.NotFound or ErrorCode.StaleVersion)
        { throw new ContractException(ErrorCode.Denied); }
    }

    // The strongest current hold on any account the seat is or was held under (#176).
    async Task<TurnStatus?> HoldAsync(InventoryEntry entry, CancellationToken ct)
    {
        TurnStatus? strongest = null;
        foreach (var account in holds.AccountsFor(entry.AgentId, entry.ProviderId))
            if (await service.GetHoldAsync(account, ct) is { } hold && Rank(hold) > Rank(strongest)) strongest = hold;
        return strongest;
        static int Rank(TurnStatus? hold) => hold switch
        {
            TurnStatus.Unknown => 3, TurnStatus.AuthRequired => 2, TurnStatus.UsageLimited => 1, _ => 0
        };
    }

    Guid? ProviderOf(Guid agentId) =>
        registry?.List(owner, null, RoomApi.MaxPageSize).FirstOrDefault(s => s.AgentId == agentId)?.ProviderId;

    async Task RequireReadyAsync(IEnumerable<Participant> participants, CancellationToken ct)
    {
        foreach (var participant in participants)
            if (await holds.AvailabilityAsync(participant.AgentId, ct) is not (null or NativeSeatAvailability.Ready))
                throw new ContractException(ErrorCode.Denied);
    }

    static ImmutableArray<AgentSelection> Selections(AlphaRoomCreate room) =>
        [.. room.Participants.Select((p, i) => new AgentSelection(p, room.Revisions[i], TurnCapabilities))];

    internal void ForgetAdmission(Guid roomId) => admissions.TryRemove(roomId, out _);

    internal Task PauseForHostStopAsync(CancellationToken ct) => service.PauseForHostStopAsync(ct);

    static bool HasUnsuccessfulSettlement(PeerState state) =>
        state.Items.Any(i => i.State == PeerItemState.Settled && i.Status != TurnStatus.Success);

    static Slot? NextSlot(RoomSpec spec, PeerState state)
    {
        var settled = ImmutableArray.CreateBuilder<SettledSlot>();
        foreach (var item in state.Items.Where(i => i.State == PeerItemState.Settled))
        {
            var slot = Strategy.Next(spec, settled.ToImmutable());
            if (slot is null || item.Status != TurnStatus.Success || slot.AgentId != item.Item.To ||
                Kind(slot.Purpose) != item.Item.Kind)
                return null;
            settled.Add(new(slot, TurnStatus.Success));
        }
        return Strategy.Next(spec, settled.ToImmutable());
    }

    static PeerWorkKind Kind(TurnPurpose purpose) => purpose switch
    {
        TurnPurpose.InitialAssessment => PeerWorkKind.Assessment,
        TurnPurpose.PeerReply => PeerWorkKind.Question,
        TurnPurpose.Synthesis => PeerWorkKind.Synthesis,
        _ => throw new ContractException(ErrorCode.InvalidState)
    };

    static PeerSchedule? Schedule(AlphaRoomCreate room, PeerState state)
    {
        var slot = NextSlot(Spec(room), state);
        if (slot?.Purpose == TurnPurpose.Synthesis)
            return new(slot.AgentId, PeerWorkKind.Synthesis, Guid.Empty, null,
                "Synthesize the room's assessments and peer discussion. Preserve unresolved disagreements.");
        if (slot?.Purpose != TurnPurpose.PeerReply) return null;

        // Each participant reviews the previous participant's assessment in seat order.
        int index = state.Room.Seats.IndexOf(slot.AgentId);
        var previous = state.Room.Seats[(index + state.Room.Seats.Length - 1) % state.Room.Seats.Length];
        var parent = state.Items.Single(i => i.Item.Kind == PeerWorkKind.Assessment && i.Item.To == previous);
        return new(slot.AgentId, PeerWorkKind.Question, Guid.Empty, parent.Item.ItemId,
            "Respond to this participant's assessment and identify any remaining disagreement.");
    }

    async Task<PeerOutcome> RunAsync(Guid agentId, PeerWork work, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var snapshot = await service.GetAsync(owner, work.RoomId, ct);
        if (snapshot.State is not { State: PeerRoomState.Running } state || state.Version != work.ClaimVersion ||
            state.OpenClaim != work.Item.ItemId || state.OpenToken != work.ClaimToken || !seats.TryGetValue(agentId, out var seat))
            return Stop(TurnStatus.Denied, "host.claim_refused");

        var room = snapshot.Room;
        var spec = Spec(room, SyntheticTurnAuthority.RegistryWatermark(registry, owner));
        var slot = NextSlot(spec, state);
        if (slot?.AgentId != agentId || Kind(slot.Purpose) != work.Item.Kind || work.Item.To != agentId)
            return Stop(TurnStatus.Denied, "host.slot_refused");
        var now = clock.GetUtcNow();
        var deadline = now.AddSeconds(spec.Limits.TurnTimeoutSeconds);
        if (deadline > work.DeadlineUtc) deadline = work.DeadlineUtc;
        if (deadline <= now) return Stop(TurnStatus.TimedOut, "turn.timed_out");
        TurnRequest request;
        try
        {
            request = new(spec.RoomId, work.Item.ItemId, agentId, slot.Round, slot.Purpose, RoomMode.Roundtable, slot.Role,
                Context(snapshot, work, slot, now), deadline, TurnCapabilities);
            request.Validate();
        }
        catch (ContractException) { return Stop(TurnStatus.Denied, "host.context_refused"); }

        if (!admissions.TryGetValue(room.RoomId, out var active))
        {
            try
            {
                await registry.PrepareRosterAsync(owner, room.RoomId, Selections(room), ct);
                var enrolled = registry.List(owner, null, RoomApi.MaxPageSize)
                    .Where(entry => room.Participants.Any(p => p.AgentId == entry.AgentId))
                    .Select(entry => (entry, seats[entry.AgentId].Enrollment.Approved));
                active = new(owner, spec, registry, usage, enrolled, grants, work.DeadlineUtc, clock,
                    maxAttempts: room.Budget.MaxWorkItems, maxProviderAttempts: 6);
                admissions.TryAdd(room.RoomId, active);
            }
            catch (ContractException) { return Stop(TurnStatus.Denied, "host.roster_refused"); }
        }
        if (hooks?.BeforeDispatch is { } before)
            await before(new(work, request, registry, grants, usage, owner), ct);
        try
        {
            await active.ReserveAsync(agentId, work.Item.ItemId, work.ClaimToken, work.ClaimVersion,
                async token => (await service.GetAsync(owner, work.RoomId, token)).State.Version, ct);
        }
        catch (ContractException) { return Stop(TurnStatus.Denied, "host.admission_refused"); }

        TokenUsage? evidence = null;
        try
        {
            var result = await SyntheticTurns.InvokeProviderAsync(seat.Enrollment.Adapter, request, clock, ct);
            if (result is null) return Stop(TurnStatus.Unknown, PeerReasons.ProviderDiagnostic);
            try { result.Validate(); }
            catch (ContractException) { return Stop(TurnStatus.Unknown, PeerReasons.ProviderDiagnostic); }
            evidence = result.Usage;
            if (result.Reply != null) return Stop(TurnStatus.Unknown, PeerReasons.ProviderDiagnostic);
            if (result.Status == TurnStatus.Cancelled) ct.ThrowIfCancellationRequested();
            if (result.Status != TurnStatus.Unknown && clock.GetUtcNow() >= deadline)
                return Stop(TurnStatus.TimedOut, "turn.timed_out");
            return result.Status == TurnStatus.Success
                ? new(result.Status, result.Answer, result.Disagreements, [], result.DiagnosticCode)
                : Stop(result.Status, result.DiagnosticCode);
        }
        finally { active.Settle(work.ClaimToken, evidence); }
    }

    ContextSnapshot Context(AlphaRoomSnapshot snapshot, PeerWork work, Slot slot, DateTimeOffset now)
    {
        var roomId = work.RoomId;
        var messages = new List<Message>
        {
            new(roomId, roomId, 1, SenderKind.Operator, owner.ActorId, [], MessageKind.Question, null, null,
                snapshot.Events[0].AtUtc, work.Brief, [], "host.alpha", Visibility.Room)
        };
        var visible = work.Context.Where(n => n.Visibility == PeerVisibility.Room).ToDictionary(n => n.ItemId);
        foreach (var e in snapshot.Events)
        {
            if (e.Kind == PeerEventKind.Steered && e.Sequence < work.ClaimVersion && e.Text is { } steer)
                messages.Add(new(Guid.NewGuid(), roomId, e.Sequence, SenderKind.Operator, owner.ActorId, [], MessageKind.Question,
                    null, null, e.AtUtc, steer, [], "host.alpha", Visibility.Room));
            else if (slot.Purpose != TurnPurpose.InitialAssessment && e is { Kind: PeerEventKind.Settled, Status: TurnStatus.Success, ItemId: { } id } &&
                visible.TryGetValue(id, out var note))
                messages.Add(new(id, roomId, e.Sequence, SenderKind.Agent, note.To, [],
                    note.Kind == PeerWorkKind.Assessment ? MessageKind.Proposal : MessageKind.Review,
                    null, id, e.AtUtc, note.Answer, [], "fixture.synthetic", Visibility.Room));
        }
        if (slot.Purpose != TurnPurpose.InitialAssessment)
        {
            var item = work.Item;
            messages.Add(new(item.ItemId, roomId, work.ClaimVersion, SenderKind.System, Message.SystemSenderId,
                [], MessageKind.System, item.ParentId, null, now, item.Content, [],
                "host.alpha", Visibility.Room));
        }

        const string notice = "Older context was omitted to meet the room limit.";
        bool truncated = false;
        for (;;)
        {
            var context = new ContextSnapshot([.. messages], truncated, truncated ? notice : null);
            try { context.Validate(); return context; }
            catch (ContractException error) when (error.Code == ErrorCode.TooLarge && messages.Count > 2)
            { messages.RemoveAt(1); truncated = true; }
        }
    }

    static PeerOutcome Stop(TurnStatus status, string? code) => new(status, null, [], [], code);

    public async Task<WorkspaceOverview> GetOverviewAsync(Caller caller, CancellationToken cancellation)
    {
        RequireOwner(caller);
        var agents = await AgentsAsync(caller, cancellation);
        var rooms = await service.ListAsync(caller, cancellation);
        var usageSummary = new UsageStatusSummary(UsageStates.Unknown, null, null,
            rooms.Count(room => room.State.State is PeerRoomState.Running or PeerRoomState.Paused),
            1, "Local fixture budgets are enforced. Subscription quota is unavailable.");
        return new(1, [.. WorkspaceSurfaces.All.Select(s => new SurfaceDescriptor(s,
                char.ToUpperInvariant(s[0]) + s[1..], s == WorkspaceSurfaces.Collaborate,
                s == WorkspaceSurfaces.Collaborate ? "Synthetic Alpha Rooms." : Disabled))],
            SyntheticTurnAuthority.Capabilities, ["roundtable"],
            [.. agents.Select(a => new WorkspaceAgentSummary(a.Id, a.DisplayName, a.Mode,
                a.Eligibility, SyntheticTurnAuthority.Capabilities, a.Eligibility == "eligible", a.Authorization))],
            [.. rooms.Select(r => new WorkspaceRoomSummary(r.Room.RoomId, r.Room.Title, r.Room.Mode,
                AlphaRoomsEndpoints.Code(r.State.State), r.State.Items.Count(i => i.Status == TurnStatus.Success) / r.Room.Participants.Length,
                2, r.State.Items.Count(i => i.Status == TurnStatus.Success), Turns(r.Room.Participants.Length), 0,
                r.State.Items.Where(i => i.Item.Visibility == PeerVisibility.Room).Sum(i => i.Disagreements.Length)))],
            usageSummary, new(false, Disabled, [], []), new(false, Disabled, 0, usageSummary),
            new(false, Disabled, "project-memory", false, "C29"),
            new(false, Disabled, true, false, false, origin.GetLeftPart(UriPartial.Authority), [], []));
    }

    public Task<WorkspaceDecisionResult> DecideAsync(Caller caller, Guid decisionId, WorkspaceDecisionRequest request,
        CancellationToken cancellation)
    {
        RequireOwner(caller);
        throw new ContractException(ErrorCode.Denied);
    }

    public void Dispose()
    {
        registryDb?.Dispose();
        usageDb?.Dispose();
    }

    sealed record FixtureSeat(string Name, HostEnrollment Enrollment);
    internal sealed record AgentView(Guid Id, Guid ProviderId, string DisplayName, string ModelId, string Mode,
        string Enrollment, string Eligibility, string Authorization, string Quota, string? Reason, bool Selectable);

    sealed class FixturePeerSeat(AlphaRooms host, Guid agentId) : IPeerAgent
    {
        public Guid AgentId => agentId;
        public Task<PeerOutcome> RunAsync(PeerWork work, CancellationToken cancellation) => host.RunAsync(agentId, work, cancellation);
    }

    sealed class FixturePolicy : IPeerPolicy
    {
        public ImmutableArray<string> Effective(Guid roomId, Guid agentId) => SyntheticTurnAuthority.Capabilities;
        public bool AuthorizeDispatch(Guid roomId, Guid agentId, WorkItem item, ImmutableArray<string> effective) =>
            item.To == agentId && item.Kind is PeerWorkKind.Assessment or PeerWorkKind.Question or PeerWorkKind.Synthesis &&
            item.Visibility == PeerVisibility.Room && item.Capabilities.IsEmpty &&
            effective.SequenceEqual(SyntheticTurnAuthority.Capabilities);
        public bool AuthorizeDelegation(Guid roomId, Guid delegator, Guid delegatee, ImmutableArray<string> delegated) => false;
    }

    sealed class FixtureAdapter(Guid agentId, Guid providerId) : IProviderAdapter
    {
        readonly IProviderAdapter inner = NativeAdapter.CreateSynthetic(agentId, providerId);
        public Task<AgentRegistration> DiscoverAsync(CancellationToken ct) => inner.DiscoverAsync(ct);
        public Task<ProviderHealth> HealthAsync(CancellationToken ct) => inner.HealthAsync(ct);

        public async Task<TurnResult> InvokeAsync(TurnRequest request, CancellationToken ct)
        {
            var result = await inner.InvokeAsync(request, ct);
            if (result.Status != TurnStatus.Success) return result;
            if (request.Purpose == TurnPurpose.InitialAssessment)
                return result with { Answer = $"{request.Role}: assess the brief before comparing options.", Disagreements = [$"{request.Role}: confirm which constraints matter most."] };
            if (request.Purpose == TurnPurpose.PeerReply)
            {
                var question = request.Context.Messages.LastOrDefault();
                var assessment = request.Context.Messages.FirstOrDefault(m => m.MessageId == question?.ReplyTo);
                return assessment is not null && assessment.SenderId != request.AgentId
                    ? result with { Answer = $"{request.Role}: I reviewed the assessment. {assessment.Content}" }
                    : new(TurnStatus.Denied, null, null, "host.assessments_incomplete", []);
            }
            var assessments = request.Context.Messages.Where(m => m.SenderKind == SenderKind.Agent && m.Kind == MessageKind.Proposal)
                .Select(m => m.Content).ToArray();
            return assessments.Length >= 2
                ? result with { Answer = "Synthetic synthesis: " + string.Join(" | ", assessments) }
                : new(TurnStatus.Denied, null, null, "host.assessments_incomplete", []);
        }
    }
}

internal sealed record AlphaHostHooks(Func<IProviderAdapter, IProviderAdapter>? Decorate = null,
    Func<AlphaDispatch, CancellationToken, Task>? BeforeDispatch = null, TimeProvider? Clock = null,
    IReadOnlyList<IAlphaSeatAccount>? SeatAccounts = null);

internal sealed record AlphaDispatch(PeerWork Work, TurnRequest Request, AgentInventory Registry, InMemoryGrantAuthority Grants,
    UsageLedger Usage, Caller Owner);
