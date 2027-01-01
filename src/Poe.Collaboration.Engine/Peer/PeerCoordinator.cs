using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using Poe.Contracts;

namespace Poe.Collaboration.Engine.Peer;

/// <summary>
/// C15: one serial coordinator per leased host for peer rooms of up to eight agents. Agents never call each other or a
/// provider: an agent only answers its claimed work, and asks for more through intents the coordinator verifies, bounds
/// and queues. Every decision is appended to the room's log first; state is always folded back from the log.
/// The Alpha rooms, the desktop Roundtable and the synthetic room use it, each with its own schedule and policy. None of
/// them turns a provider's reply into an intent or permits delegation (docs/collaboration/peer-coordination.md).
/// </summary>
public sealed class PeerCoordinator
{
    readonly IPeerLog log;
    readonly IPeerPolicy policy;
    readonly ImmutableDictionary<Guid, IPeerAgent> agents;
    readonly Func<string, bool> sensitive;
    readonly TimeProvider clock;
    readonly Func<PeerState, PeerSchedule?>? schedule;
    readonly SemaphoreSlim gate = new(1, 1);
    (Guid Room, Guid Item, CancellationTokenSource Stop)? active;

    // A finished turn whose settlement the log has not acknowledged. It keeps what the turn did, not the events: every
    // attempt reads the log again and decides from it. A command recorded meanwhile therefore counts, and a claim that
    // already has an outcome, this one or a recovery's, is left alone. Late and Interrupted say what had reached the turn
    // when it ended: the room's deadline, and a pause, cancel or host stop. Waiting for the log cannot change them.
    sealed record Settlement(Guid RoomId, WorkItem Item, Guid Token, PeerOutcome Outcome, bool ConfirmedStop, bool Late, bool Interrupted, CancellationToken Host);
    Settlement? unsettled;

    public PeerCoordinator(IPeerLog log, IPeerPolicy policy, IEnumerable<IPeerAgent> agents, Func<string, bool> containsCredential, TimeProvider? clock = null)
        : this(log, policy, agents, containsCredential, clock, null) { }

    internal PeerCoordinator(IPeerLog log, IPeerPolicy policy, IEnumerable<IPeerAgent> agents, Func<string, bool> containsCredential,
        TimeProvider? clock, Func<PeerState, PeerSchedule?>? schedule)
    {
        this.log = log ?? throw new ArgumentNullException(nameof(log));
        this.policy = policy ?? throw new ArgumentNullException(nameof(policy));
        sensitive = containsCredential ?? throw new ArgumentNullException(nameof(containsCredential));
        this.agents = agents.ToImmutableDictionary(a => a.AgentId);
        this.clock = clock ?? TimeProvider.System;
        this.schedule = schedule;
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
            await log.AppendAsync(room.RoomId, 0, OpeningEvents(room, clock.GetUtcNow()), cancellation);
            return await Load(room.RoomId, cancellation);
        }
        finally { gate.Release(); }
    }

    internal static ImmutableArray<PeerEvent> OpeningEvents(PeerRoom room, DateTimeOffset now) =>
        [new(0, PeerEventKind.Opened, now, Room: room), .. room.Seats.Select(seat => new PeerEvent(0, PeerEventKind.Enqueued, now,
            Item: new(Derive(room.RoomId, "assessment", seat), PeerWorkKind.Assessment, Guid.Empty, seat,
                null, 0, PeerVisibility.Room, [], room.Brief, [], [])))];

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
            if (active is { } turn && turn.Room == roomId) await Cancel(turn.Stop);
            return await Load(roomId, ct);
        }
        finally { gate.Release(); }
    }

    // Operator mutations share the claim/settlement gate for this room. A replay must never
    // interrupt a new claim, and a late result must see the committed control before it settles.
    internal async Task<AlphaRoomSnapshot> CommitOperatorAsync(Guid roomId, bool interrupts,
        Func<CancellationToken, Task<(AlphaRoomSnapshot Snapshot, bool Changed)>> commit, CancellationToken cancellation)
    {
        await gate.WaitAsync(cancellation);
        try
        {
            var result = await commit(cancellation);
            if (result.Changed && interrupts && active is { } turn && turn.Room == roomId) await Cancel(turn.Stop);
            return result.Snapshot;
        }
        finally { gate.Release(); }
    }

    // What a running room without an open claim does next: it is over, for that reason, or it dispatches the queued item or
    // the scheduled slot. The next step, a host stop and a start all ask this, so that none of them pauses a room that is over.
    static (string? Over, PeerItemView? Queued, PeerSchedule? Slot) Next(PeerState state, DateTimeOffset now, Func<PeerState, PeerSchedule?>? schedule)
    {
        var budget = state.Room.Budget;
        if (now >= budget.DeadlineUtc) return (PeerReasons.Deadline, null, null);
        // Strict FIFO by enqueue order. Opening enqueues every first assessment before any peer work can exist, so all
        // assessments are dispatched first; their context stays empty until the last one settles.
        var queued = state.Items.Where(v => v.State == PeerItemState.Queued).OrderBy(v => v.EnqueuedAt).FirstOrDefault();
        if (queued is not null) return (state.Dispatched >= budget.MaxWorkItems ? PeerReasons.Budget : null, queued, null);
        var slot = state.Dispatched < budget.MaxWorkItems && state.Enqueued < budget.MaxWorkItems ? schedule?.Invoke(state) : null;
        return (slot is null ? PeerReasons.Quiescent : null, null, slot);
    }

    // What a host that stops or starts records for a room that nobody is working on any more.
    internal static ImmutableArray<PeerEvent> RecoveryEvents(PeerState state, DateTimeOffset now, Func<PeerState, PeerSchedule?>? schedule)
    {
        var recovery = ImmutableArray.CreateBuilder<PeerEvent>();
        if (state.OpenClaim is { } orphan)
        {
            recovery.Add(new(0, PeerEventKind.Settled, now, ItemId: orphan, ClaimToken: state.OpenToken,
                Status: TurnStatus.Unknown, Reason: PeerReasons.RecoveredUnknown));
            if (state.State == PeerRoomState.Running) recovery.Add(new(0, PeerEventKind.Paused, now, Reason: PeerReasons.TurnUnknown));
        }
        else if (state.State == PeerRoomState.Running)
        {
            string? over = null;
            // A schedule that cannot read this room must not keep the host from stopping or starting. The room is then paused.
            try { over = Next(state, now, schedule).Over; }
            catch (Exception e) when (e is not OutOfMemoryException) { }
            recovery.Add(new(0, over is null ? PeerEventKind.Paused : PeerEventKind.Stopped, now, Reason: over ?? PeerReasons.HostStopped));
        }
        return recovery.ToImmutable();
    }

    /// <summary>Dispatch at most one work item. Returns false when nothing was dispatched.</summary>
    public async Task<bool> StepAsync(Guid roomId, CancellationToken cancellation)
    {
        WorkItem item; Guid token; PeerWork work; CancellationTokenSource stop;
        await gate.WaitAsync(cancellation);
        try
        {
            if (active is not null) return false;
            await WriteUnsettled();
            var state = await Load(roomId, cancellation);
            // A claim that survived a crash is never replayed: its outcome is Unknown. This runs in any room state, so a
            // claim orphaned in a paused or cancelled room is settled too; only a running room is paused by it.
            if (state.OpenClaim.HasValue)
            {
                await log.AppendAsync(roomId, state.Version, RecoveryEvents(state, clock.GetUtcNow(), schedule), cancellation);
                return false;
            }
            if (state.State != PeerRoomState.Running) return false;
            var (over, next, slot) = Next(state, clock.GetUtcNow(), schedule);
            if (over is not null)
            {
                await log.AppendAsync(roomId, state.Version, [New(PeerEventKind.Stopped) with { Reason = over }], cancellation);
                return false;
            }
            var pending = ImmutableArray.CreateBuilder<PeerEvent>();
            if (slot is not null)
            {
                var scheduled = Schedule(state, slot);
                pending.Add(New(PeerEventKind.Enqueued) with { Item = scheduled });
                next = new(scheduled, PeerItemState.Queued, null, null, [], state.Version + 1, 0);
            }
            item = next!.Item;
            token = Derive(item.ItemId, "claim", next.Claims + 1);
            var effective = Effective(roomId, item);
            pending.Add(New(PeerEventKind.Claimed) with { ItemId = item.ItemId, ClaimToken = token });
            var claimed = await log.AppendAsync(roomId, state.Version, pending.ToImmutable(), cancellation);
            work = new(roomId, item, state.Room.Brief, state.AssessmentPhase ? [] : state.Notes(item.To), state.Room.Budget.DeadlineUtc, effective,
                token, claimed, state.OperatorNotes);
            stop = new CancellationTokenSource();
            active = (roomId, item.ItemId, stop);
        }
        finally { gate.Release(); }

        try
        {
            if (schedule is not null) await Task.Yield();
            var (outcome, confirmedStop) = await Invoke(work, cancellation, stop.Token);
            // Before the gate: an operator's command can hold it for as long as the log is busy.
            bool interrupted = stop.IsCancellationRequested || cancellation.IsCancellationRequested, late = clock.GetUtcNow() >= work.DeadlineUtc;
            await gate.WaitAsync(CancellationToken.None);
            // Whether the host stopped this turn is decided here, at the settlement boundary, whatever the adapter returned.
            try
            {
                unsettled = new(roomId, item, token, outcome, confirmedStop, late, interrupted, cancellation);
                if (!await WriteUnsettled()) throw new ContractException(ErrorCode.Unavailable);
            }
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

    /// <summary>Write the outcome of a finished turn that the log has refused so far. Throws if it is refused again.</summary>
    public async Task SettlePendingAsync(CancellationToken cancellation)
    {
        await gate.WaitAsync(cancellation);
        try { await WriteUnsettled(); }
        finally { gate.Release(); }
    }

    // Returns false if the claim already had an outcome. A busy or unavailable log keeps the settlement for the next attempt.
    // A refusal that would only repeat drops it, and the claim is then recovered as Unknown.
    async Task<bool> WriteUnsettled()
    {
        if (unsettled is not { } pending) return true;
        try
        {
            bool written = await Settle(pending);
            unsettled = null;
            return written;
        }
        catch (ContractException e) when (e.Code is not (ErrorCode.Unavailable or ErrorCode.StaleVersion)) { unsettled = null; throw; }
    }

    WorkItem Schedule(PeerState state, PeerSchedule slot)
    {
        PeerCheck.Require(state.Room.Seats.Contains(slot.To) &&
            (slot.From == Guid.Empty || state.Room.Seats.Contains(slot.From)) &&
            slot.Kind is PeerWorkKind.Question or PeerWorkKind.ReviewRequest or PeerWorkKind.Synthesis &&
            (slot.ParentId is null || state.Items.Any(item => item.Item.ItemId == slot.ParentId && item.Status == TurnStatus.Success)));
        PeerCheck.Text(slot.Content, PeerCheck.MaxContent);
        AlphaRoomText.Validate(slot.Content, PeerCheck.MaxContent);
        if (Sensitive(slot.Content)) throw new ContractException(ErrorCode.Denied);
        return new(Derive(state.Room.RoomId, "strategy", state.Enqueued), slot.Kind, slot.From, slot.To, slot.ParentId,
            0, PeerVisibility.Room, [], slot.Content, [], []);
    }

    // Any item on a delegated path runs with its own grants narrowed to the inherited ceiling; nothing widens or crosses agents.
    ImmutableArray<string> Effective(Guid roomId, WorkItem item) => Within(policy.Effective(roomId, item.To), item.Ceiling);

    static ImmutableArray<string> Within(ImmutableArray<string> own, ImmutableArray<string>? ceiling)
    {
        var set = own.IsDefault ? [] : own;
        return [.. (ceiling is { } bound ? set.Intersect(bound, StringComparer.Ordinal) : set.Distinct(StringComparer.Ordinal)).Order(StringComparer.Ordinal)];
    }

    // An adapter diagnostic is evidence, never control: it must be a well-formed code, carry no credential and not use a
    // coordinator-reserved prefix; otherwise it is recorded as provider.diagnostic.
    string? Evidence(string? code) =>
        code is null ? null
        : PeerCheck.Diagnostic(code) && !code.StartsWith("engine.", StringComparison.Ordinal) && !code.StartsWith("peer.", StringComparison.Ordinal) && !Sensitive(code)
            ? code : PeerReasons.ProviderDiagnostic;

    // Returns the outcome and whether the coordinator itself confirmed a stop (operator pause/cancel or host stop observed
    // as our own token's cancellation). Only that confirmed stop may requeue work; nothing the adapter reports can.
    async Task<(PeerOutcome Outcome, bool ConfirmedStop)> Invoke(PeerWork work, CancellationToken host, CancellationToken stop)
    {
        var item = work.Item;
        // Any UTC deadline is accepted. One timer cannot wait longer than ~24.8 days, so the deadline is re-armed in steps
        // and the turn is cancelled only when the true deadline has passed by this clock.
        using var timeout = new CancellationTokenSource();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(host, stop, timeout.Token);
        using var disarm = new CancellationTokenSource();
        var armed = Arm(work.DeadlineUtc, timeout, disarm.Token);
        try
        {
            if (!agents.TryGetValue(item.To, out var agent) || !policy.AuthorizeDispatch(work.RoomId, item.To, item, work.EffectiveCapabilities))
                return (Stopped(TurnStatus.Denied, PeerReasons.PolicyDenied), false);
            PeerOutcome? outcome;
            try
            {
                if (schedule is not null) linked.Token.ThrowIfCancellationRequested();
                outcome = await agent.RunAsync(work, linked.Token);
            }
            // Once the agent has been invoked, anything it throws other than the coordinator's own confirmed stop has an
            // unknown effect: a ContractException from its own validation (for example a seat refusing a malformed
            // Unknown), a crash, or a cancellation that does not carry the token we passed, even if a stop is pending by
            // then (an agent's own HTTP timeout landing during a pause). C15 settles it once as Unknown with the fixed code
            // Amendment 3 gives a malformed Unknown (docs/specs/rooms-contract-v1-amendments.md, §10 point 1), so the claim
            // closes and a running room pauses; it is never rethrown with the claim left open and never requeued. Recording
            // a throw as Unknown rather than Failed is a C15 decision, not an Amendment 3 requirement. The exception's type
            // and message are evidence nobody screened, so only the fixed code is kept.
            catch (Exception e) when (e is not OutOfMemoryException && !ConfirmsStop(e, linked))
            { return (Stopped(TurnStatus.Unknown, PeerReasons.ProviderDiagnostic), false); }
            if (outcome is null) return (Stopped(TurnStatus.Failed, PeerReasons.InvalidOutcome), false);
            // Unknown stays Unknown whatever else the agent reported (Amendment 3, rooms-contract-v1-amendments.md §10 point 1). Its diagnostic survives,
            // screened, only when the envelope passes the same rule as every other outcome: an Unknown carrying an answer,
            // dissent or intents, or an uninitialised dissent or intent array, keeps nothing the provider supplied and is
            // recorded as provider.diagnostic.
            if (outcome.Status == TurnStatus.Unknown)
                return (Stopped(TurnStatus.Unknown, WellFormed(outcome) ? Evidence(outcome.Diagnostic) : PeerReasons.ProviderDiagnostic), false);
            try
            {
                outcome.Validate();
                if (schedule is not null && outcome.Status == TurnStatus.Success)
                {
                    AlphaRoomText.Validate(outcome.Answer!, PeerCheck.MaxAnswer);
                    foreach (var disagreement in outcome.Disagreements) AlphaRoomText.Validate(disagreement, 512);
                }
            }
            catch (ContractException) { return (Stopped(TurnStatus.Failed, PeerReasons.InvalidOutcome), false); }
            if (outcome.Status == TurnStatus.Success && (Sensitive(outcome.Answer!) || outcome.Disagreements.Any(Sensitive)))
                return (Stopped(TurnStatus.Failed, PeerReasons.Sensitive), false);
            // The timers of a host and its provider can fire a little before the clock reaches their time. A turn that they stopped just
            // before the room's deadline ends with the room, so wait those milliseconds. An operator's command or a host stop ends the wait,
            // and so does its own bound: the timer of the deadline can be late, because it leaves out the time that a computer sleeps.
            if (schedule is not null && outcome.Status is TurnStatus.TimedOut or TurnStatus.Cancelled &&
                work.DeadlineUtc - clock.GetUtcNow() is var left && left > TimeSpan.Zero && left < TimerSlack)
                await Task.Delay(5 * TimerSlack, linked.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            return (outcome with { Diagnostic = Evidence(outcome.Diagnostic) }, false);
        }
        // An operator pause/cancel or a host stop interrupts the turn; the adapter confirmed the stop by letting our own
        // cancellation escape, so the work goes back to the queue (or is cancelled with the room). Running out of time is
        // the agent's outcome.
        catch (OperationCanceledException e) when (ConfirmsStop(e, linked))
        {
            return stop.IsCancellationRequested || host.IsCancellationRequested
                ? (Stopped(TurnStatus.Cancelled, null), true) : (Stopped(TurnStatus.TimedOut, null), false);
        }
        // What remains is the coordinator's own work before or after the agent ran: the dispatch policy and the credential
        // screen. A ContractException there (an unavailable screen) is the coordinator's fault, not the agent's, and is
        // rethrown; the claim it leaves is recovered as Unknown on the next step. Any other policy fault fails the turn.
        catch (ContractException) { throw; }
        catch (Exception e) when (e is not OutOfMemoryException) { return (Stopped(TurnStatus.Failed, PeerReasons.CheckFailed), false); }
        finally { await disarm.CancelAsync(); await armed; }
    }

    async Task Arm(DateTimeOffset deadline, CancellationTokenSource timeout, CancellationToken disarm)
    {
        try
        {
            for (var remaining = deadline - clock.GetUtcNow(); remaining > TimeSpan.Zero; remaining = deadline - clock.GetUtcNow())
                await Task.Delay(remaining < MaxTimerWait ? remaining : MaxTimerWait, clock, disarm);
            await Cancel(timeout);
        }
        catch (OperationCanceledException) when (disarm.IsCancellationRequested) { }
    }

    // Cancels one of the coordinator's own sources. Cancelling runs every callback registered on the turn's token,
    // including the agent's; a callback that throws is the agent's fault, and the turn already records it through its
    // outcome. It must not fault the deadline task (which would replace that outcome and leave the claim open) or the
    // operator's pause or cancel, which is already durable. Every callback still runs; only the aggregate is dropped,
    // unread, so none of its text is kept.
    static async Task Cancel(CancellationTokenSource source)
    {
        try { await source.CancelAsync(); }
        catch (Exception e) when (e is not OutOfMemoryException) { }
    }

    // A confirmed stop is the cancellation the coordinator asked for, identified by token: an OperationCanceledException
    // that carries the linked token we passed, once that token is cancelled. Cancellation with any other token, or with
    // ours before we cancelled it, is not ours to requeue.
    static bool ConfirmsStop(Exception e, CancellationTokenSource linked) =>
        e is OperationCanceledException oce && linked.IsCancellationRequested && oce.CancellationToken == linked.Token;

    static PeerOutcome Stopped(TurnStatus status, string? diagnostic) => new(status, null, [], [], diagnostic);

    static bool WellFormed(PeerOutcome outcome)
    {
        try { outcome.Validate(); return true; } catch (ContractException) { return false; }
    }

    static readonly TimeSpan MaxTimerWait = TimeSpan.FromMilliseconds(int.MaxValue - 1), TimerSlack = TimeSpan.FromSeconds(1);

    async Task<bool> Settle(Settlement pending)
    {
        var (roomId, item, token, outcome, confirmedStop, late, interrupted, host) = pending;
        var state = await Load(roomId, CancellationToken.None);
        // Decided after the state read, at the commit decision: a host stop that arrives while settlement is reading the log
        // still prevents a known result from being published.
        bool hostStopped = host.IsCancellationRequested;
        if (state.OpenClaim != item.ItemId || state.OpenToken != token) return false;
        var events = ImmutableArray.CreateBuilder<PeerEvent>();
        PeerEvent Settled(TurnStatus status, string? reason) =>
            New(PeerEventKind.Settled) with { ItemId = item.ItemId, ClaimToken = token, Status = status, Reason = reason };
        void DropIntents(string reason)
        {
            if (outcome.Status == TurnStatus.Success && !outcome.Intents.IsEmpty)
                events.Add(New(PeerEventKind.Suppressed) with { ItemId = item.ItemId, Reason = reason });
        }
        // The host stop ended this turn without an answer, so the room is not finished and is paused. After its deadline it is
        // over instead, as it is for a stop between turns: a pause would leave only Cancel, because Resume is then refused.
        void EndForHostStop(bool late = false)
        {
            if (schedule is null || !hostStopped || state.State != PeerRoomState.Running) return;
            events.Add(late || clock.GetUtcNow() >= state.Room.Budget.DeadlineUtc
                ? New(PeerEventKind.Stopped) with { Reason = PeerReasons.Deadline }
                : New(PeerEventKind.Paused) with { Reason = PeerReasons.HostStopped });
        }
        if (outcome.Status == TurnStatus.Unknown)
        {
            // Unknown is never rewritten, not by a cancel, a pause or the deadline.
            events.Add(Settled(TurnStatus.Unknown, outcome.Diagnostic));
            if (state.State == PeerRoomState.Running) events.Add(New(PeerEventKind.Paused) with { Reason = PeerReasons.TurnUnknown });
        }
        else if (state.State == PeerRoomState.Cancelled) { events.Add(Settled(TurnStatus.Cancelled, PeerReasons.Operator)); DropIntents(PeerReasons.Operator); }
        // Only a stop the coordinator itself confirmed returns the item to the queue: it committed nothing.
        else if (confirmedStop)
        {
            events.Add(Settled(TurnStatus.Cancelled, PeerReasons.Interrupted));
            EndForHostStop();
        }
        // The authoritative deadline passed during the turn: the late answer and its intents are discarded.
        else if (late)
        {
            events.Add(Settled(TurnStatus.TimedOut, PeerReasons.LateSettlement));
            DropIntents(PeerReasons.LateSettlement);
            EndForHostStop(late);
        }
        // A pause, cancel or host stop reached this claim but the agent finished anyway (frozen Amendment 3, rooms-contract-v1-amendments.md §10 points 1-2):
        // the claim settles once as Cancelled, its answer, dissent and intents are discarded, and it is never run again.
        // A limit or a sign-in failure that came first is no answer. It is recorded as itself, so that the account is held.
        else if ((state.OpenClaimInterrupted || hostStopped) && (interrupted || outcome.Status is not (TurnStatus.UsageLimited or TurnStatus.AuthRequired)))
        {
            events.Add(Settled(TurnStatus.Cancelled, PeerReasons.InterruptedLate));
            DropIntents(PeerReasons.InterruptedLate);
            EndForHostStop();
        }
        else
        {
            events.Add(Settled(outcome.Status, outcome.Diagnostic) with {
                Answer = outcome.Status == TurnStatus.Success ? outcome.Answer : null,
                Disagreements = outcome.Status == TurnStatus.Success ? outcome.Disagreements : [] });
            if (schedule is null)
            {
                if (outcome.Status == TurnStatus.Success)
                {
                    // A fault of the screen or the policy is no refusal by the log: the next step recovers the claim as Unknown.
                    try { Plan(state, item, outcome.Intents, events); } catch { unsettled = null; throw; }
                }
            }
            // A scheduled room needs every turn of its plan, so it cannot go on without this one. It is paused in the same write
            // and never finishes as if the discussion were complete.
            else if (outcome.Status != TurnStatus.Success && state.State == PeerRoomState.Running)
                events.Add(New(PeerEventKind.Paused) with { Reason = outcome.Status switch
                {
                    TurnStatus.AuthRequired => PeerReasons.AuthRequired,
                    TurnStatus.UsageLimited => PeerReasons.UsageLimited,
                    TurnStatus.Denied => PeerReasons.DispatchDenied,
                    TurnStatus.TimedOut => PeerReasons.TimedOut,
                    _ => PeerReasons.TurnFailed
                } });
        }
        await log.AppendAsync(roomId, state.Version, events.ToImmutable(), CancellationToken.None);
        return true;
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
                // Every child, of any kind, carries the causal chain and the inherited ceiling; a delegation narrows it further.
                var chain = parent.Chain.Add(actor);
                ImmutableArray<string>? ceiling = kind == PeerWorkKind.Delegation ? Within(capabilities, parent.Ceiling) : parent.Ceiling;
                var would = new WorkItem(Derive(parent.ItemId, "child", ordinal++), kind, actor, recipient, parent.ItemId, parent.Depth + 1,
                    isPrivate ? PeerVisibility.Recipients : PeerVisibility.Room, isPrivate ? [actor, recipient] : [], intent.Content, capabilities, chain, ceiling);
                string key = PeerState.Key(would);
                string? reason =
                    would.Depth > budget.MaxDepth ? PeerReasons.Depth :
                    state.HasKey(key) || !seen.Add(key) ? PeerReasons.Duplicate :
                    ++children > budget.MaxFanOut ? PeerReasons.FanOut :
                    queued >= budget.MaxWorkItems ? PeerReasons.BudgetExhausted : null;
                if (reason is null && kind == PeerWorkKind.Delegation)
                    reason = delegations >= budget.MaxDelegations ? PeerReasons.DelegationLimit :
                        parent.Chain.Contains(recipient) || recipient == actor ? PeerReasons.DelegationCycle :
                        !capabilities.All(Within(policy.Effective(room.RoomId, actor), parent.Ceiling).Contains) ? PeerReasons.DelegationEscalation :
                        !policy.AuthorizeDelegation(room.RoomId, actor, recipient, capabilities) ? PeerReasons.DelegationDenied : null;
                if (reason is not null) { Refuse(reason, would); continue; }
                events.Add(New(PeerEventKind.Enqueued) with { Item = would });
                queued++;
                if (kind == PeerWorkKind.Delegation) delegations++;
            }
        }
    }
}
