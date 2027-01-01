using System.Collections.Immutable;
using Poe.Collaboration.Engine.Peer;
using Poe.Contracts;

namespace Poe.Collaboration.Store;

/// <summary>Durable operator rooms for the single-host alpha. The host supplies authenticated callers,
/// current roster bindings, a bounded turn adapter and its live dispatch policy.</summary>
public sealed class AlphaRoomService : IAlphaRoomService
{
    readonly SqliteRoomStore store;
    readonly IPeerPolicy policy;
    readonly Func<Caller, AlphaRoomCreate, IEnumerable<IPeerAgent>> bindAgents;
    readonly Func<string, bool> containsCredential;
    readonly TimeProvider clock;
    readonly Func<AlphaRoomCreate, PeerState, PeerSchedule?> schedule;
    readonly Func<Caller, AlphaRoomCreate, CancellationToken, Task>? authorizeStart;
    readonly Func<PeerState, bool>? cancelOnly;
    readonly Func<string, Guid> accountOf;
    readonly SemaphoreSlim operations = new(1, 1);
    bool attached;
    bool recovered;
    (Guid RoomId, PeerCoordinator Coordinator)? bound;

    public AlphaRoomService(SqliteRoomStore store, IPeerPolicy policy, Func<Caller, AlphaRoomCreate, IEnumerable<IPeerAgent>> bindAgents,
        Func<string, bool> containsCredential, TimeProvider? clock = null, Func<AlphaRoomCreate, PeerState, PeerSchedule?>? schedule = null,
        Func<Caller, AlphaRoomCreate, CancellationToken, Task>? authorizeStart = null, Func<PeerState, bool>? cancelOnly = null,
        Func<string, Guid>? accountOf = null)
    {
        this.store = store ?? throw new ArgumentNullException(nameof(store));
        this.policy = policy ?? throw new ArgumentNullException(nameof(policy));
        this.bindAgents = bindAgents ?? throw new ArgumentNullException(nameof(bindAgents));
        this.containsCredential = containsCredential ?? throw new ArgumentNullException(nameof(containsCredential));
        this.clock = clock ?? TimeProvider.System;
        this.schedule = schedule ?? Roundtable;
        this.authorizeStart = authorizeStart;
        this.cancelOnly = cancelOnly;
        // How this host turns a SeatHoldKey.Id into the account its rooms record.
        this.accountOf = accountOf ?? AlphaAccounts.FromHoldKey;
    }

    public async Task RecoverAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref recovered)) return;
        await operations.WaitAsync(ct);
        try
        {
            if (recovered) return;
            if (!attached)
            {
                await store.AttachAlphaAsync(ct);
                attached = true;
            }
            await store.AlphaRecoverAsync(schedule, clock.GetUtcNow(), ct);
            Volatile.Write(ref recovered, true);
        }
        finally { operations.Release(); }
    }

    public async Task<AlphaRoomSnapshot> CreateAsync(Caller owner, AlphaRoomCreate room, Guid idempotencyKey, CancellationToken ct)
    {
        var actor = Owner(owner);
        Validate(room, idempotencyKey);
        await RecoverAsync(ct);
        return await store.AlphaCreateAsync(actor, room with
        {
            Revisions = room.Revisions.IsDefault ? [] : room.Revisions,
            AccountIds = room.AccountIds.IsDefault ? [] : room.AccountIds
        }, idempotencyKey, clock.GetUtcNow(), ct);
    }

    public async Task<ImmutableArray<AlphaRoomSnapshot>> ListAsync(Caller owner, CancellationToken ct)
    {
        var actor = Owner(owner);
        await RecoverAsync(ct);
        return await store.AlphaListAsync(actor, ct);
    }

    public async Task<AlphaRoomSnapshot> GetAsync(Caller owner, Guid roomId, CancellationToken ct)
    {
        var actor = Owner(owner);
        Require(roomId != Guid.Empty);
        await RecoverAsync(ct);
        return await store.AlphaGetAsync(actor, roomId, ct);
    }

    public async Task<bool> IsQuarantinedAsync(Guid accountId, CancellationToken ct) =>
        await GetHoldAsync(accountId, ct) is not null;

    public async Task<TurnStatus?> GetHoldAsync(Guid accountId, CancellationToken ct)
    {
        Require(accountId != Guid.Empty);
        await RecoverAsync(ct);
        return await store.AlphaAccountHoldAsync(accountId, ct);
    }

    /// <summary>Unreleased holds on an account from the caller's rooms, including Unknown (#176).</summary>
    public async Task<ImmutableArray<AlphaAccountHold>> GetAccountHoldsAsync(Caller owner, Guid accountId, CancellationToken ct)
    {
        var actor = Owner(owner);
        Require(accountId != Guid.Empty);
        await RecoverAsync(ct);
        return await store.AlphaAccountHoldsAsync(actor, accountId, ct);
    }

    /// <summary>The caller's appended release records for an account, oldest first.</summary>
    public async Task<ImmutableArray<AlphaHoldRelease>> GetHoldReleasesAsync(Caller owner, Guid accountId, CancellationToken ct)
    {
        var actor = Owner(owner);
        Require(accountId != Guid.Empty);
        await RecoverAsync(ct);
        return await store.AlphaHoldReleasesAsync(actor, accountId, ct);
    }

    /// <summary>The original record for a retried release, or null. A changed request with the same key conflicts.</summary>
    public async Task<AlphaHoldRelease?> FindHoldReleaseAsync(Caller owner, Guid idempotencyKey, AlphaHoldReleaseRequest request,
        CancellationToken ct)
    {
        var actor = Owner(owner);
        Require(idempotencyKey != Guid.Empty && request is not null);
        await RecoverAsync(ct);
        return await store.AlphaFindReleaseAsync(actor, idempotencyKey, request!, ct);
    }

    /// <summary>Every store guard for a release, without writing. The host calls it before touching the seat.</summary>
    public async Task<AlphaAccountHold> CheckHoldReleaseAsync(Caller owner, AlphaHoldReleaseRequest request, CancellationToken ct)
    {
        var actor = Owner(owner);
        Require(request is not null);
        await RecoverAsync(ct);
        return await store.AlphaCheckReleaseAsync(actor, request!, accountOf, clock.GetUtcNow(), ct);
    }

    /// <summary>Appends the owner's release of exactly one hold (#176). The host must already have cleared the A02 seat hold
    /// (UsageLimited), read a fresh Ready status (AuthRequired) or confirmed that no client of the seat is still running
    /// (Unknown); the store re-checks every guard and the evidence in one transaction.</summary>
    public async Task<AlphaHoldRelease> ReleaseHoldAsync(Caller owner, Guid idempotencyKey, AlphaHoldReleaseRequest request,
        AlphaHoldEvidence evidence, CancellationToken ct)
    {
        var actor = Owner(owner);
        Require(idempotencyKey != Guid.Empty && request is not null && evidence is not null);
        await RecoverAsync(ct);
        return await store.AlphaReleaseAsync(actor, idempotencyKey, request!, evidence!, accountOf, clock.GetUtcNow(), ct);
    }

    public async Task<AlphaRoomSnapshot> CommandAsync(Caller owner, Guid roomId, long expectedVersion, Guid idempotencyKey,
        AlphaRoomCommand command, string? note, CancellationToken ct)
    {
        var actor = Owner(owner);
        Require(roomId != Guid.Empty && idempotencyKey != Guid.Empty && expectedVersion > 0 && Enum.IsDefined(command));
        Require(command is AlphaRoomCommand.EditBrief or AlphaRoomCommand.Steer ? note is { Length: <= 4096 } : note is null);
        if (command == AlphaRoomCommand.Steer) Require(!string.IsNullOrWhiteSpace(note));
        if (note is not null)
        {
            AlphaRoomText.Validate(note, 4096);
            Screen(note);
        }
        await RecoverAsync(ct);
        await operations.WaitAsync(ct);
        try
        {
            bool starting = command is AlphaRoomCommand.Start or AlphaRoomCommand.Resume;
            if (starting || (cancelOnly is not null && command is AlphaRoomCommand.Steer or AlphaRoomCommand.Pause))
            {
                var check = await store.AlphaCheckCommandAsync(actor, roomId, expectedVersion, idempotencyKey, command, note, ct);
                if (check.Replay) return check.Snapshot;
                if (command != AlphaRoomCommand.Start && cancelOnly?.Invoke(check.Snapshot.State) == true)
                    throw new ContractException(ErrorCode.Denied);
                if (starting && authorizeStart is not null) await authorizeStart(owner, check.Snapshot.Room, ct);
            }

            Task<(AlphaRoomSnapshot Snapshot, bool Changed)> Commit(CancellationToken token) =>
                store.AlphaCommandAsync(actor, roomId, expectedVersion, idempotencyKey, command, note, clock.GetUtcNow(), token);

            if (bound is { } running && running.RoomId == roomId)
                return await running.Coordinator.CommitOperatorAsync(roomId,
                    command is AlphaRoomCommand.Pause or AlphaRoomCommand.Cancel, Commit, ct);
            return (await Commit(ct)).Snapshot;
        }
        finally { operations.Release(); }
    }

    // The host calls this after waiting for its pump to settle the in-flight turn. A settlement that the store refused is
    // written first. A claim that is still open after that is refused with InvalidState and left to the next recovery.
    // A running room is paused, or completed if the next step would have done that.
    public async Task PauseForHostStopAsync(CancellationToken ct)
    {
        await RecoverAsync(ct);
        await operations.WaitAsync(ct);
        try
        {
            if (bound is { } room) await room.Coordinator.SettlePendingAsync(ct);
            await store.AlphaPauseForHostStopAsync(schedule, clock.GetUtcNow(), ct);
        }
        finally { operations.Release(); }
    }

    /// <summary>Write a finished turn's outcome that the store has refused so far, and nothing else.</summary>
    public async Task SettlePendingAsync(CancellationToken ct)
    {
        await operations.WaitAsync(ct);
        try { if (bound is { } room) await room.Coordinator.SettlePendingAsync(ct); }
        finally { operations.Release(); }
    }

    public async Task<bool> StepAsync(Caller owner, Guid roomId, CancellationToken ct)
    {
        var actor = Owner(owner);
        Require(roomId != Guid.Empty);
        await RecoverAsync(ct);

        Task<bool> step;
        await operations.WaitAsync(ct);
        try
        {
            var room = await store.AlphaGetAsync(actor, roomId, ct);
            if (room.State.State != PeerRoomState.Running && !room.State.OpenClaim.HasValue) return false;
            if (bound is not { } active || active.RoomId != roomId)
            {
                // Recovery never calls the binder. Resolve live host bindings only for a running room.
                if (room.State.OpenClaim.HasValue)
                {
                    await store.AlphaRecoverAsync(schedule, clock.GetUtcNow(), ct);
                    return false;
                }
                var agents = bindAgents(owner, room.Room).ToArray();
                Require(agents.Select(a => a.AgentId).Order().SequenceEqual(room.State.Room.Seats.Order()), ErrorCode.Denied);
                var coordinator = new PeerCoordinator(store.BindAlphaLog(actor, roomId), new RoomPolicy(store, actor, policy),
                    agents, containsCredential, clock, state => schedule(room.Room, state));
                bound = active = (roomId, coordinator);
            }
            step = active.Coordinator.StepAsync(roomId, ct);
        }
        finally { operations.Release(); }
        return await step;
    }

    // A deterministic fallback for standalone tests and trusted hosts without a mode scheduler.
    static PeerSchedule? Roundtable(AlphaRoomCreate room, PeerState state)
    {
        var items = state.Items;
        if (items.Any(i => i.Status != TurnStatus.Success) || items.Any(i => i.Item.Kind == PeerWorkKind.Synthesis)) return null;
        var first = items[0].Item;
        if (room.Participants.Length > 1 && items.Count == room.Participants.Length)
            return new(room.Participants[1].AgentId, PeerWorkKind.ReviewRequest, first.To, first.ItemId,
                "Review the first assessment. Identify agreements and unresolved disagreements.");
        return new(first.To, PeerWorkKind.Synthesis, Guid.Empty, null,
            "Synthesize the assessments and peer review. Preserve unresolved disagreements.");
    }

    void Validate(AlphaRoomCreate room, Guid key)
    {
        Require(room is not null && room.RoomId != Guid.Empty && key != Guid.Empty);
        Require(room!.Title is { Length: <= 256 } && !string.IsNullOrWhiteSpace(room.Title) && room.Brief is { Length: <= 4096 });
        if (room.HostBinding is { } binding)
        {
            AlphaRoomText.Validate(binding, Wire.MaxFrameBytes);
            Screen(binding);
        }
        Require(room.DeadlineMinutes is >= 0 and <= 60 && !room.Participants.IsDefault);
        Require(room.Mode switch
        {
            AlphaRoomCreate.RoundtableMode => room.Participants.Length is 2 or 3,
            AlphaRoomCreate.SingleMode => room.Participants.Length == 1,
            _ => false
        });
        foreach (var participant in room.Participants)
        {
            if (participant is null) throw new ContractException(ErrorCode.InvalidInput);
            participant.Validate();
            Screen(participant.Role);
        }
        Require(room.Participants.Select(p => p.AgentId).Distinct().Count() == room.Participants.Length);
        Require(room.Revisions.IsDefaultOrEmpty || room.Revisions.Length == room.Participants.Length && room.Revisions.All(revision => revision > 0));
        Require(room.AccountIds.IsDefaultOrEmpty || room.AccountIds.Length == room.Participants.Length &&
            room.AccountIds.All(id => id != Guid.Empty) && room.AccountIds.Distinct().Count() == room.AccountIds.Length);
        Require(room.Budget is not null && room.Budget.MaxWorkItems >= room.Participants.Length + 2 && room.Budget.MaxWorkItems <= 16 &&
            room.Budget.MaxDelegations == 0);
        room.Budget!.Validate();
        AlphaRoomText.Validate(room.Title, 256);
        AlphaRoomText.Validate(room.Brief, 4096);
        Screen(room.Title);
        Screen(room.Brief);
    }

    static Guid Owner(Caller owner) => owner is { ActorId: var id } && id != Guid.Empty && id != Message.SystemSenderId
        ? id : throw new ContractException(ErrorCode.Unauthorized);

    static void Require(bool condition, ErrorCode error = ErrorCode.InvalidInput)
    {
        if (!condition) throw new ContractException(error);
    }

    void Screen(string text)
    {
        bool sensitive;
        try { sensitive = containsCredential(text); }
        catch (Exception e) when (e is not OutOfMemoryException) { throw new ContractException(ErrorCode.Unavailable); }
        Require(!sensitive, ErrorCode.Denied);
    }

    sealed class RoomPolicy(SqliteRoomStore store, Guid owner, IPeerPolicy live) : IPeerPolicy
    {
        public ImmutableArray<string> Effective(Guid roomId, Guid agentId) => live.Effective(roomId, agentId);

        public bool AuthorizeDispatch(Guid roomId, Guid agentId, WorkItem item, ImmutableArray<string> effective) =>
            store.AlphaCanDispatch(owner, roomId, agentId) && live.AuthorizeDispatch(roomId, agentId, item, effective);

        public bool AuthorizeDelegation(Guid roomId, Guid delegator, Guid delegatee, ImmutableArray<string> delegated) => false;
    }
}
