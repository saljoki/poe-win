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

internal sealed class AlphaRooms : IWorkspaceProvider, IDisposable
{
    const string FixturePolicyVersion = "host.alpha.fixture";
    const string NativePolicyVersion = "host.alpha.native";
    const string Disabled = "Unavailable in this Alpha Rooms profile.";
    const int FixtureTurnSeconds = 45;
    const int NativeTurnTokenReservation = 32_768;
    internal const int MaxOperatorTextBytes = 4096;
    static readonly ICollaborationModeStrategy Strategy = RoundtableSchedule.Strategy;
    static readonly ImmutableArray<Capability> TurnCapabilities = [Capability.StructuredResponse];
    static readonly (Guid Agent, Guid Provider)[] FixtureIds =
    [
        (new("5f187d9b-7efd-48b5-a2de-d9f6e96f71a1"), new("483ca610-4a7b-4a9a-8e6c-469b48038e31")),
        (new("68a1af69-4e14-4420-833d-c63f0c3112d1"), new("477f2721-637f-4045-844d-5e48612327d9")),
        (new("de651a99-648c-4e4f-ab71-a1a142dc80a9"), new("8d591814-4b0e-454a-86ef-cc4ed66489a0"))
    ];

    internal static Guid FixtureAgent(int index) => FixtureIds[index].Agent;
    internal static bool IsFixtureId(Guid id) => FixtureIds.Any(pair => pair.Agent == id || pair.Provider == id);

    readonly Caller owner;
    readonly Uri origin;
    readonly string data;
    readonly TimeProvider clock;
    readonly AlphaHostHooks? hooks;
    readonly Dictionary<Guid, RoomSeat> seats = [];
    readonly ImmutableArray<AlphaNativeSeat> nativeSeats;
    readonly ConcurrentDictionary<Guid, RoomTurnAuthority> admissions = [];
    readonly InMemoryGrantAuthority grants = new();
    readonly SqlitePolicyDecisionLog decisions;
    SqliteConnection? registryDb, usageDb;
    AgentInventory registry = null!;
    UsageLedger usage = null!;
    readonly AlphaRoomService service;
    readonly AlphaHoldRecovery holds;

    internal IAlphaRoomService Rooms => service;
    internal AlphaHoldRecovery Holds => holds;

    internal AlphaRooms(Caller owner, Uri origin, string data, SqliteRoomStore store, SqlitePolicyDecisionLog decisions,
        AlphaHostHooks? hooks, ImmutableArray<AlphaNativeSeat> nativeSeats)
    {
        this.owner = owner;
        this.origin = origin;
        this.data = data;
        this.decisions = decisions;
        this.hooks = hooks;
        this.nativeSeats = nativeSeats;
        clock = hooks?.Clock ?? TimeProvider.System;
        service = new(store, new RoomPolicy(), Bind, SecretScan.Matches, clock, Schedule, AuthorizeStartAsync,
            cancelOnly: HasUnsuccessfulSettlement);
        holds = new(owner, service, clock, nativeSeats.IsEmpty ? hooks?.SeatAccounts ?? [] : nativeSeats.Cast<IAlphaSeatAccount>(), ProviderOf);
    }

    internal bool NativeComposed => !nativeSeats.IsEmpty;
    internal bool NativeEnabled => NativeComposed && nativeSeats.All(seat => seat.Qualified);
    internal string Mode => NativeComposed ? "native" : "synthetic";
    internal static string Execution(AlphaRoomCreate room) => NativeRoom(room) ? "native" : "synthetic";
    static bool NativeRoom(AlphaRoomCreate room) => room.Participants.Any(p => !FixtureIds.Any(pair => pair.Agent == p.AgentId));

    internal async Task InitializeAsync(CancellationToken ct)
    {
        registryDb = RoomHostFiles.OpenPrivateDatabase(data, "alpha-registry.sqlite");
        usageDb = RoomHostFiles.OpenPrivateDatabase(data, "alpha-usage.sqlite");
        registry = new AgentInventory(registryDb, owner.ActorId,
            id => seats.TryGetValue(id, out var seat) ? seat.Enrollment : null, SecretScan.Matches, 3);
        usage = new UsageLedger(usageDb);
        if (NativeComposed)
        {
            foreach (var native in nativeSeats)
                seats.Add(native.AgentId, new(native.DisplayName, new(await native.DiscoverAsync(ct), native), native));
        }
        else
        {
            for (int i = 0; i < FixtureIds.Length; i++)
            {
                var (agentId, providerId) = FixtureIds[i];
                IProviderAdapter builtin = new FixtureAdapter(agentId, providerId);
                var pin = await builtin.DiscoverAsync(ct);
                seats.Add(agentId, new($"Agent {i + 1}", new(pin, hooks?.Decorate?.Invoke(builtin) ?? builtin)));
            }
        }
        var known = Inventory().ToDictionary(a => a.AgentId);
        foreach (var agentId in seats.Keys)
        {
            if (!known.TryGetValue(agentId, out var enrolled))
                enrolled = await registry.EnrollAsync(owner, agentId, ct);
            if (enrolled.Revision == 1 && !enrolled.Enabled && (seats[agentId].Native is null ||
                await holds.AvailabilityAsync(agentId, ct) == NativeSeatAvailability.Ready))
                await registry.SetEnabledAsync(owner, agentId, enrolled.Revision, true, ct);
        }
    }

    IEnumerable<InventoryEntry> Inventory()
    {
        Guid? after = null;
        while (true)
        {
            var entries = registry.List(owner, after, RoomApi.MaxPageSize);
            foreach (var entry in entries)
                if (seats.ContainsKey(entry.AgentId)) yield return entry;
            if (entries.Count < RoomApi.MaxPageSize) yield break;
            after = entries[^1].AgentId;
        }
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
            var inventory = Inventory().ToDictionary(s => s.AgentId);
            var selected = participants.Select(p =>
                inventory.TryGetValue(p.AgentId, out var entry) && entry.Enabled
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
        if (existing is null && NativeComposed) await PrepareRosterAsync(caller, room, ct);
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
        var result = ImmutableArray.CreateBuilder<AgentView>(seats.Count);
        foreach (var entry in Inventory())
        {
            var seat = seats[entry.AgentId];
            var hold = await HoldAsync(entry, ct);
            AgentStatus? observed = null;
            NativeSeatAvailability? native = null;
            if (hold is null && (entry.Enabled || seat.Native is not null && entry.Revision == 1))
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
            bool unknown = hold == TurnStatus.Unknown || seat.Native is not null && native == NativeSeatAvailability.Unknown;
            bool quotaHeld = unknown || health == ProviderHealth.UsageLimited;
            var quota = quotaHeld ? "held" : eligible ? "available" : "unverified";
            var reason = !entry.Enabled && (seat.Native is null || entry.Revision != 1) ? "disabled" :
                unknown ? PeerReasons.TurnUnknown : quotaHeld ? "usageHeld" : health == ProviderHealth.AuthRequired ? "authRequired" :
                seat.Native is { Qualified: false } ? "qualificationRequired" : eligible ? null : "unavailable";
            result.Add(new(entry.AgentId, entry.ProviderId, seat.Name, seat.Enrollment.Approved.ModelId, Mode,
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
        var inventory = Inventory().ToDictionary(s => s.AgentId);
        if (!MatchesNativeAccounts(room.Room)) return controls;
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

    static RoomSpec Spec(AlphaRoomCreate room, long watermark = 0)
    {
        bool native = NativeRoom(room);
        int roomSeconds = room.DeadlineMinutes * 60;
        int turnSeconds = native ? Math.Min(RoomLimits.Pilot.TurnTimeoutSeconds, roomSeconds) : FixtureTurnSeconds;
        return new(room.RoomId, room.RoomId, room.Title, StrategyRef.Roundtable,
            [.. room.Participants.Select((p, i) => new Seat(p.AgentId, p.Role, room.Revisions[i]))],
            new(2, Turns(room.Participants.Length), turnSeconds, roomSeconds, 65536),
            Classification.NonSensitive, native ? NativePolicyVersion : FixturePolicyVersion, watermark, RoomTurnAuthority.Capabilities);
    }

    IEnumerable<IPeerAgent> Bind(Caller caller, AlphaRoomCreate room)
    {
        RequireOwner(caller);
        return room.Participants.Select(p => new PeerSeat(this, p.AgentId));
    }

    async Task AuthorizeStartAsync(Caller caller, AlphaRoomCreate room, CancellationToken ct)
    {
        RequireOwner(caller);
        Strategy.ValidateRoom(Spec(room), requireNew: true);
        if (room.Budget.DeadlineUtc != DateTimeOffset.UnixEpoch && room.Budget.DeadlineUtc <= clock.GetUtcNow())
            throw new ContractException(ErrorCode.InvalidState);
        if (!MatchesNativeAccounts(room)) throw new ContractException(ErrorCode.Denied);
        foreach (var account in room.AccountIds)
            if (await service.IsQuarantinedAsync(account, ct)) throw new ContractException(ErrorCode.Denied);
        // The seat may have been bound to a hold key, or re-enrolled, since the room was created (#176): check its accounts now.
        var inventory = Inventory().ToDictionary(s => s.AgentId);
        foreach (var participant in room.Participants)
            if (inventory.TryGetValue(participant.AgentId, out var entry) && await HoldAsync(entry, ct) is not null)
                throw new ContractException(ErrorCode.Denied);
        // Re-admission after a released sign-in hold needs a fresh Ready from every bound native seat (#176).
        await RequireReadyAsync(room.Participants, ct);
        await PrepareRosterAsync(caller, room, ct);
    }

    async Task PrepareRosterAsync(Caller caller, AlphaRoomCreate room, CancellationToken ct)
    {
        try
        {
            await registry.PrepareRosterAsync(caller, room.RoomId, Selections(room), ct);
        }
        catch (ContractException error) when (error.Code is ErrorCode.NotFound or ErrorCode.StaleVersion)
        { throw new ContractException(ErrorCode.Denied); }
    }

    bool MatchesNativeAccounts(AlphaRoomCreate room) => !NativeRoom(room) || NativeComposed && !room.AccountIds.IsDefault &&
        room.AccountIds.Length == room.Participants.Length && room.Participants.Zip(room.AccountIds).All(pair =>
            seats.TryGetValue(pair.First.AgentId, out var seat) && seat.Native is not null &&
            pair.Second == holds.AccountFor(pair.First.AgentId, seat.Enrollment.Approved.ProviderId));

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
        Inventory().FirstOrDefault(s => s.AgentId == agentId)?.ProviderId;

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
    internal Task SettlePendingAsync(CancellationToken ct) => service.SettlePendingAsync(ct);

    static bool HasUnsuccessfulSettlement(PeerState state) =>
        state.Items.Any(i => i.State == PeerItemState.Settled && i.Status != TurnStatus.Success);

    static PeerSchedule? Schedule(AlphaRoomCreate room, PeerState state) =>
        RoundtableSchedule.NextPeerWork(Spec(room), state);

    // A stored room that the schedule cannot read has no plan. It must not keep the operator from seeing the rooms.
    internal static ImmutableArray<RoundtableSchedule.PlannedTurn> Plan(AlphaRoomCreate room)
    {
        try { return RoundtableSchedule.Plan(Spec(room)); }
        catch (Exception e) when (e is not OutOfMemoryException) { return []; }
    }

    async Task<PeerOutcome> RunAsync(Guid agentId, PeerWork work, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var snapshot = await service.GetAsync(owner, work.RoomId, ct);
        if (snapshot.State is not { State: PeerRoomState.Running } state || state.Version != work.ClaimVersion ||
            state.OpenClaim != work.Item.ItemId || state.OpenToken != work.ClaimToken || !seats.TryGetValue(agentId, out var seat))
            return Stop(TurnStatus.Denied, "host.claim_refused");

        var room = snapshot.Room;
        if (!MatchesNativeAccounts(room)) return Stop(TurnStatus.Denied, "host.roster_refused");
        var spec = Spec(room, RoomTurnAuthority.RegistryWatermark(registry, owner));
        var slot = RoundtableSchedule.NextSlot(spec, state);
        if (slot?.AgentId != agentId || RoundtableSchedule.Kind(slot.Purpose) != work.Item.Kind || work.Item.To != agentId)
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
                var enrolled = Inventory()
                    .Where(entry => room.Participants.Any(p => p.AgentId == entry.AgentId))
                    .Select(entry => (entry, seats[entry.AgentId].Enrollment.Approved));
                int reservation = seat.Native is null ? SyntheticTurnAuthority.TokenReservation : NativeTurnTokenReservation;
                active = new(owner, spec, registry, usage, enrolled, grants, decisions, work.DeadlineUtc, clock,
                    PolicyPin, reservation, maxAttempts: room.Budget.MaxWorkItems, maxProviderAttempts: 6);
                admissions.TryAdd(room.RoomId, active);
            }
            catch (ContractException) { return Stop(TurnStatus.Denied, "host.roster_refused"); }
        }
        if (hooks?.BeforeDispatch is { } before)
            await before(new(work, request, registry, grants, usage, owner), ct);
        try
        {
            await active.ReserveAsync(agentId, work.Item.ItemId, work.ClaimToken, work.ClaimVersion,
                async token => (await service.GetAsync(owner, work.RoomId, token)).State.Version, ct,
                seat.Native is null ? null : token => RequireNativeDispatchAsync(room, token));
        }
        catch (ContractException error) { return Stop(TurnStatus.Denied, RoomTurnAuthority.Refusal(error)); }

        TokenUsage? evidence = null;
        try
        {
            var result = seat.Native is { } native
                ? await InvokeNativeAsync(native, request, ct)
                : await SyntheticTurns.InvokeProviderAsync(seat.Enrollment.Adapter, request, clock, ct);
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

    async Task<TurnResult?> InvokeNativeAsync(AlphaNativeSeat seat, TurnRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var remaining = request.DeadlineUtc - clock.GetUtcNow();
        if (remaining <= TimeSpan.Zero) return new(TurnStatus.TimedOut, null, null, "turn.timed_out", []);
        using var deadline = new CancellationTokenSource(remaining, clock);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        // A02's launcher bounds cleanup and confirms whether the seat stopped. Its result can arrive after cancellation.
        try
        {
            var result = await seat.InvokeAsync(request, stop.Token);
            // The seat reports a stop as Cancelled. If only this timer asked for it, the turn ran out of time, even if the clock is not
            // quite there. The seat has a timer of its own for the same time, and which of the two fires first must not show.
            return result is { Status: TurnStatus.TimedOut, DiagnosticCode: null } ||
                result is { Status: TurnStatus.Cancelled } && deadline.IsCancellationRequested && !ct.IsCancellationRequested
                ? result with { Status = TurnStatus.TimedOut, DiagnosticCode = "turn.timed_out" } : result;
        }
        catch (Exception error) when (error is not OutOfMemoryException) { return null; }
    }

    async Task RequireNativeDispatchAsync(AlphaRoomCreate room, CancellationToken ct)
    {
        foreach (var account in room.AccountIds)
            if (await service.IsQuarantinedAsync(account, ct)) throw new ContractException(ErrorCode.Denied);
        await RequireReadyAsync(room.Participants, ct);
    }

    AgentPolicyPin PolicyPin(AgentRegistration registration, long revision) => seats[registration.AgentId].Native is { } native
        ? native.PolicyPin(registration, revision)
        : SyntheticTurnAuthority.FixturePin(registration, revision);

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
                    null, id, e.AtUtc, note.Answer, [], seats[note.To].Enrollment.Approved.ExecutionProfile, Visibility.Room));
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
                s == WorkspaceSurfaces.Collaborate ? NativeComposed ? "Native Alpha Rooms." : "Synthetic Alpha Rooms." : Disabled))],
            RoomTurnAuthority.Capabilities, ["roundtable"],
            [.. agents.Select(a => new WorkspaceAgentSummary(a.Id, a.DisplayName, a.Mode,
                a.Eligibility, RoomTurnAuthority.Capabilities, a.Eligibility == "eligible", a.Authorization))],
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

    sealed record RoomSeat(string Name, HostEnrollment Enrollment, AlphaNativeSeat? Native = null);
    internal sealed record AgentView(Guid Id, Guid ProviderId, string DisplayName, string ModelId, string Mode,
        string Enrollment, string Eligibility, string Authorization, string Quota, string? Reason, bool Selectable);

    sealed class PeerSeat(AlphaRooms host, Guid agentId) : IPeerAgent
    {
        public Guid AgentId => agentId;
        public Task<PeerOutcome> RunAsync(PeerWork work, CancellationToken cancellation) => host.RunAsync(agentId, work, cancellation);
    }

    sealed class RoomPolicy : IPeerPolicy
    {
        public ImmutableArray<string> Effective(Guid roomId, Guid agentId) => RoomTurnAuthority.Capabilities;
        public bool AuthorizeDispatch(Guid roomId, Guid agentId, WorkItem item, ImmutableArray<string> effective) =>
            item.To == agentId && item.Kind is PeerWorkKind.Assessment or PeerWorkKind.Question or PeerWorkKind.Synthesis &&
            item.Visibility == PeerVisibility.Room && item.Capabilities.IsEmpty &&
            effective.SequenceEqual(RoomTurnAuthority.Capabilities);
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
    IReadOnlyList<IAlphaSeatAccount>? SeatAccounts = null, AlphaNativeFixture? NativeFixture = null);

internal sealed record AlphaDispatch(PeerWork Work, TurnRequest Request, AgentInventory Registry, InMemoryGrantAuthority Grants,
    UsageLedger Usage, Caller Owner);
