using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using Poe.Contracts;

namespace Poe.Collaboration.Engine.Peer;

/// <summary>
/// C15: one serial coordinator per leased host for peer rooms of two to eight agents. Agents never call each other or a
/// provider: an agent only answers its claimed work, and asks for more through intents the coordinator verifies, bounds
/// and queues. Every decision is appended to the room's log first; state is always folded back from the log.
/// Not routed: no host endpoint reaches this class until C26/C28 merge and C27 enables the feature.
/// </summary>
public sealed class PeerCoordinator
{
    readonly IPeerLog log;
    readonly IPeerPolicy policy;
    readonly ImmutableDictionary<Guid, IPeerAgent> agents;
    readonly Func<string, bool> sensitive;
    readonly TimeProvider clock;
    readonly SemaphoreSlim gate = new(1, 1);
    (Guid Room, Guid Item, CancellationTokenSource Stop)? active;

    public PeerCoordinator(IPeerLog log, IPeerPolicy policy, IEnumerable<IPeerAgent> agents, Func<string, bool> containsCredential, TimeProvider? clock = null)
    {
        this.log = log ?? throw new ArgumentNullException(nameof(log));
        this.policy = policy ?? throw new ArgumentNullException(nameof(policy));
        sensitive = containsCredential ?? throw new ArgumentNullException(nameof(containsCredential));
        this.agents = agents.ToImmutableDictionary(a => a.AgentId);
        this.clock = clock ?? TimeProvider.System;
    }

    static Guid Derive(params object[] parts) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('|', parts)))[..16]);

    PeerEvent New(PeerEventKind kind) => new(0, kind, clock.GetUtcNow());

    async Task<PeerState> Load(Guid roomId, CancellationToken ct) => PeerState.Fold(await log.ReadAsync(roomId, ct));

    bool Sensitive(string value)
    {
        try { return sensitive(value); }
        catch (Exception e) when (e is not OutOfMemoryException) { throw new ContractException(ErrorCode.Unavailable); }
    }

    /// <summary>Open a room: every seat gets an independent first assessment. Idempotent for the same room.</summary>
    public async Task<PeerState> OpenAsync(PeerRoom room, CancellationToken cancellation)
    {
        PeerCheck.Required(room).Validate();
        if (room.Seats.Any(s => !agents.ContainsKey(s)) || Sensitive(room.Brief)) throw new ContractException(ErrorCode.Denied);
        await gate.WaitAsync(cancellation);
        try
        {
            var existing = await log.ReadAsync(room.RoomId, cancellation);
            if (!existing.IsDefaultOrEmpty)
            {
                var state = PeerState.Fold(existing);
                if (!Same(state.Room, room)) throw new ContractException(ErrorCode.Conflict);
                return state;
            }
            var events = ImmutableArray.CreateBuilder<PeerEvent>();
            events.Add(New(PeerEventKind.Opened) with { Room = room });
            foreach (var seat in room.Seats)
                events.Add(New(PeerEventKind.Enqueued) with { Item = new(Derive(room.RoomId, "assessment", seat), PeerWorkKind.Assessment, Guid.Empty, seat,
                    null, 0, PeerVisibility.Room, [], room.Brief, [], []) });
            await log.AppendAsync(room.RoomId, 0, events.ToImmutable(), cancellation);
            return await Load(room.RoomId, cancellation);
        }
        finally { gate.Release(); }
    }

    static bool Same(PeerRoom a, PeerRoom b) => a.RoomId == b.RoomId && a.Seats.SequenceEqual(b.Seats) && a.Brief == b.Brief && a.Budget == b.Budget;

    public Task<PeerState> ReadAsync(Guid roomId, CancellationToken cancellation) => Load(roomId, cancellation);

    public Task<PeerState> PauseAsync(Guid roomId, CancellationToken cancellation) => Operator(roomId, PeerEventKind.Paused, cancellation);
    public Task<PeerState> ResumeAsync(Guid roomId, CancellationToken cancellation) => Operator(roomId, PeerEventKind.Resumed, cancellation);
    public Task<PeerState> CancelAsync(Guid roomId, CancellationToken cancellation) => Operator(roomId, PeerEventKind.Cancelled, cancellation);

    async Task<PeerState> Operator(Guid roomId, PeerEventKind kind, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            var state = await Load(roomId, ct);
            bool allowed = kind switch {
                PeerEventKind.Paused => state.State == PeerRoomState.Running,
                PeerEventKind.Resumed => state.State == PeerRoomState.Paused,
                _ => state.State is PeerRoomState.Running or PeerRoomState.Paused };
            if (!allowed) throw new ContractException(ErrorCode.InvalidState);
            await log.AppendAsync(roomId, state.Version, [New(kind) with { Reason = PeerReasons.Operator }], ct);
            // The in-flight turn settles through its own path; it sees the new state when it does.
            if (active is { } turn && turn.Room == roomId) await turn.Stop.CancelAsync();
            return await Load(roomId, ct);
        }
        finally { gate.Release(); }
    }

    /// <summary>Dispatch at most one work item. Returns false when nothing was dispatched.</summary>
    public async Task<bool> StepAsync(Guid roomId, CancellationToken cancellation)
    {
        WorkItem item; Guid token; PeerWork work; CancellationTokenSource stop;
        await gate.WaitAsync(cancellation);
        try
        {
            if (active is not null) return false;
            var state = await Load(roomId, cancellation);
            if (state.State != PeerRoomState.Running) return false;
            // A claim that survived a crash is never replayed: its outcome is Unknown and the room waits for the operator.
            if (state.OpenClaim is { } orphan)
            {
                await log.AppendAsync(roomId, state.Version, [
                    New(PeerEventKind.Settled) with { ItemId = orphan, ClaimToken = state.OpenToken, Status = TurnStatus.Unknown, Reason = PeerReasons.RecoveredUnknown },
                    New(PeerEventKind.Paused) with { Reason = PeerReasons.TurnUnknown }], cancellation);
                return false;
            }
            var now = clock.GetUtcNow();
            var budget = state.Room.Budget;
            string? stopReason = now >= budget.DeadlineUtc ? PeerReasons.Deadline : null;
            // Strict FIFO by enqueue order. Opening enqueues every first assessment before any peer work can exist, so all
            // assessments are dispatched first; their context stays empty until the last one settles.
            var next = state.Items.Where(v => v.State == PeerItemState.Queued).OrderBy(v => v.EnqueuedAt).FirstOrDefault();
            stopReason ??= next is null ? PeerReasons.Quiescent : state.Dispatched >= budget.MaxWorkItems ? PeerReasons.Budget : null;
            if (stopReason is not null)
            {
                await log.AppendAsync(roomId, state.Version, [New(PeerEventKind.Stopped) with { Reason = stopReason }], cancellation);
                return false;
            }
            item = next!.Item;
            token = Derive(item.ItemId, "claim", next.Claims + 1);
            var effective = Effective(roomId, item);
            await log.AppendAsync(roomId, state.Version, [New(PeerEventKind.Claimed) with { ItemId = item.ItemId, ClaimToken = token }], cancellation);
            work = new(roomId, item, state.Room.Brief, state.AssessmentPhase ? [] : state.Notes(item.To), budget.DeadlineUtc, effective);
            stop = new CancellationTokenSource();
            active = (roomId, item.ItemId, stop);
        }
        finally { gate.Release(); }

        try
        {
            var outcome = await Invoke(work, cancellation, stop.Token);
            await gate.WaitAsync(CancellationToken.None);
            try { await Settle(roomId, item, token, outcome); }
            finally { gate.Release(); }
            return true;
        }
        finally
        {
            await gate.WaitAsync(CancellationToken.None);
            try { active = null; } finally { gate.Release(); }
            stop.Dispose();
        }
    }

    // A delegate runs with its own grants narrowed to what was delegated; nothing else ever widens or crosses agents.
    ImmutableArray<string> Effective(Guid roomId, WorkItem item)
    {
        var own = policy.Effective(roomId, item.To);
        if (own.IsDefault) own = [];
        return item.Kind == PeerWorkKind.Delegation ? [.. own.Intersect(item.Capabilities, StringComparer.Ordinal).Order(StringComparer.Ordinal)] : [.. own.Order(StringComparer.Ordinal)];
    }

    async Task<PeerOutcome> Invoke(PeerWork work, CancellationToken host, CancellationToken stop)
    {
        var item = work.Item;
        var remaining = work.DeadlineUtc - clock.GetUtcNow();
        using var timeout = new CancellationTokenSource(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero, clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(host, stop, timeout.Token);
        try
        {
            if (!agents.TryGetValue(item.To, out var agent) || !policy.AuthorizeDispatch(work.RoomId, item.To, item, work.EffectiveCapabilities))
                return Stopped(TurnStatus.Denied, PeerReasons.PolicyDenied);
            var outcome = await agent.RunAsync(work, linked.Token);
            if (outcome is null) return Stopped(TurnStatus.Failed, PeerReasons.InvalidOutcome);
            // Unknown stays Unknown whatever else the agent reported; nothing it carries is trusted.
            if (outcome.Status == TurnStatus.Unknown) return Stopped(TurnStatus.Unknown, "provider.diagnostic");
            try { outcome.Validate(); } catch (ContractException) { return Stopped(TurnStatus.Failed, PeerReasons.InvalidOutcome); }
            if (outcome.Status == TurnStatus.Success && (Sensitive(outcome.Answer!) || outcome.Disagreements.Any(Sensitive)))
                return Stopped(TurnStatus.Failed, PeerReasons.Sensitive);
            return outcome;
        }
        // An operator pause/cancel or a host stop interrupts the turn; the adapter confirmed the stop, so the work goes
        // back to the queue (or is cancelled with the room). Running out of time is the agent's outcome.
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            return stop.IsCancellationRequested || host.IsCancellationRequested
                ? Stopped(TurnStatus.Cancelled, PeerReasons.Interrupted) : Stopped(TurnStatus.TimedOut, null);
        }
        catch (ContractException) { throw; }
        catch (Exception e) when (e is not OutOfMemoryException) { return Stopped(TurnStatus.Failed, PeerReasons.ProviderFailure); }
    }

    static PeerOutcome Stopped(TurnStatus status, string? diagnostic) => new(status, null, [], [], diagnostic);

    async Task Settle(Guid roomId, WorkItem item, Guid token, PeerOutcome outcome)
    {
        var state = await Load(roomId, CancellationToken.None);
        if (state.OpenClaim != item.ItemId || state.OpenToken != token) throw new ContractException(ErrorCode.Unavailable);
        var events = ImmutableArray.CreateBuilder<PeerEvent>();
        PeerEvent Settled(TurnStatus status, string? reason) =>
            New(PeerEventKind.Settled) with { ItemId = item.ItemId, ClaimToken = token, Status = status, Reason = reason };
        if (outcome.Status == TurnStatus.Unknown)
        {
            // Unknown is never rewritten, not even by a cancel or pause that arrived meanwhile.
            events.Add(Settled(TurnStatus.Unknown, outcome.Diagnostic));
            if (state.State == PeerRoomState.Running) events.Add(New(PeerEventKind.Paused) with { Reason = PeerReasons.TurnUnknown });
        }
        else if (state.State == PeerRoomState.Cancelled) events.Add(Settled(TurnStatus.Cancelled, PeerReasons.Operator));
        // Paused, or stopped by the host: the item returns to the queue untouched and none of its intents survive.
        else if (state.State == PeerRoomState.Paused || outcome.Diagnostic == PeerReasons.Interrupted)
            events.Add(Settled(TurnStatus.Cancelled, PeerReasons.Interrupted));
        else
        {
            events.Add(Settled(outcome.Status, outcome.Diagnostic) with {
                Answer = outcome.Status == TurnStatus.Success ? outcome.Answer : null,
                Disagreements = outcome.Status == TurnStatus.Success ? outcome.Disagreements : [] });
            if (outcome.Status == TurnStatus.Success) Plan(state, item, outcome.Intents, events);
        }
        await log.AppendAsync(roomId, state.Version, events.ToImmutable(), CancellationToken.None);
    }

    // Turn verified intents into queued work, or record exactly why each was refused. Deterministic: the same settlement
    // always produces the same item IDs in the same order, so a retried append cannot duplicate work.
    void Plan(PeerState state, WorkItem parent, ImmutableArray<PeerIntent> intents, ImmutableArray<PeerEvent>.Builder events)
    {
        var room = state.Room;
        var actor = parent.To;   // The sender is the claimed agent, never a field the agent supplied.
        var budget = room.Budget;
        int queued = state.Enqueued, delegations = state.Delegations, children = 0, ordinal = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Refuse(string reason, WorkItem? would = null) =>
            events.Add(New(PeerEventKind.Suppressed) with { ItemId = parent.ItemId, Item = would, Reason = reason });

        foreach (var intent in intents)
        {
            // Every recipient must be a distinct seat other than the actor. One bad recipient refuses the whole intent, so
            // a private message is never widened or partly delivered.
            if (intent.To.Any(r => r == actor || !room.Seats.Contains(r)) || intent.To.Distinct().Count() != intent.To.Length)
            { Refuse(PeerReasons.RecipientInvalid); ordinal += intent.To.Length; continue; }
            if (Sensitive(intent.Content)) { Refuse(PeerReasons.ContentSensitive); ordinal += intent.To.Length; continue; }
            var kind = intent.Kind switch { IntentKind.Ask => PeerWorkKind.Question, IntentKind.RequestReview => PeerWorkKind.ReviewRequest, _ => PeerWorkKind.Delegation };
            bool isPrivate = intent.Private || kind == PeerWorkKind.Delegation;
            var capabilities = intent.Capabilities.IsDefault ? ImmutableArray<string>.Empty
                : [.. intent.Capabilities.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
            foreach (var recipient in intent.To)
            {
                var chain = kind == PeerWorkKind.Delegation ? parent.Chain.Add(actor) : [];
                var would = new WorkItem(Derive(parent.ItemId, "child", ordinal++), kind, actor, recipient, parent.ItemId, parent.Depth + 1,
                    isPrivate ? PeerVisibility.Recipients : PeerVisibility.Room, isPrivate ? [actor, recipient] : [], intent.Content, capabilities, chain);
                string key = PeerState.Key(would);
                string? reason =
                    would.Depth > budget.MaxDepth ? PeerReasons.Depth :
                    state.HasKey(key) || !seen.Add(key) ? PeerReasons.Duplicate :
                    ++children > budget.MaxFanOut ? PeerReasons.FanOut :
                    queued >= budget.MaxWorkItems ? PeerReasons.BudgetExhausted : null;
                if (reason is null && kind == PeerWorkKind.Delegation)
                    reason = delegations >= budget.MaxDelegations ? PeerReasons.DelegationLimit :
                        parent.Chain.Contains(recipient) || recipient == actor ? PeerReasons.DelegationCycle :
                        !capabilities.All(Delegable(state, parent, actor).Contains) ? PeerReasons.DelegationEscalation :
                        !policy.AuthorizeDelegation(room.RoomId, actor, recipient, capabilities) ? PeerReasons.DelegationDenied : null;
                if (reason is not null) { Refuse(reason, would); continue; }
                events.Add(New(PeerEventKind.Enqueued) with { Item = would });
                queued++;
                if (kind == PeerWorkKind.Delegation) delegations++;
            }
        }
    }

    // What the actor may pass on: its own live grants, narrowed further if it is itself working under a delegation.
    ImmutableHashSet<string> Delegable(PeerState state, WorkItem parent, Guid actor)
    {
        var own = policy.Effective(state.Room.RoomId, actor);
        var set = (own.IsDefault ? [] : own).ToImmutableHashSet(StringComparer.Ordinal);
        return parent.Kind == PeerWorkKind.Delegation ? set.Intersect(parent.Capabilities) : set;
    }
}
