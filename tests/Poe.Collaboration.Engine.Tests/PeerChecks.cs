using System.Collections.Immutable;
using Poe.Collaboration.Engine.Peer;
using Poe.Contracts;

namespace EngineScenarios;

// In-memory append-only log with optimistic versioning, like the durable store C27 will provide.
internal sealed class MemoryPeerLog : IPeerLog
{
    readonly Dictionary<Guid, List<PeerEvent>> rooms = [];
    internal int Appends;
    public Task<ImmutableArray<PeerEvent>> ReadAsync(Guid roomId, CancellationToken cancellation) =>
        Task.FromResult(rooms.TryGetValue(roomId, out var list) ? list.ToImmutableArray() : []);
    public Task<long> AppendAsync(Guid roomId, long expectedVersion, ImmutableArray<PeerEvent> events, CancellationToken cancellation)
    {
        var list = rooms.TryGetValue(roomId, out var existing) ? existing : rooms[roomId] = [];
        if (list.Count != expectedVersion) throw new ContractException(ErrorCode.StaleVersion);
        foreach (var e in events) list.Add(e with { Sequence = list.Count + 1 });
        Appends++;
        return Task.FromResult((long)list.Count);
    }
    internal void Raw(Guid roomId, PeerEvent e) { var list = rooms[roomId]; list.Add(e with { Sequence = list.Count + 1 }); }
}

internal sealed class GrantPolicy : IPeerPolicy
{
    internal readonly Dictionary<Guid, ImmutableArray<string>> Grants = [];
    internal readonly HashSet<Guid> DenyDispatch = [];
    internal bool VetoDelegation;
    internal readonly List<(Guid Agent, WorkItem Item, ImmutableArray<string> Effective)> Dispatches = [];
    public ImmutableArray<string> Effective(Guid roomId, Guid agentId) => Grants.TryGetValue(agentId, out var g) ? g : [];
    public bool AuthorizeDispatch(Guid roomId, Guid agentId, WorkItem item, ImmutableArray<string> effective)
    { Dispatches.Add((agentId, item, effective)); return !DenyDispatch.Contains(agentId); }
    public bool AuthorizeDelegation(Guid roomId, Guid delegator, Guid delegatee, ImmutableArray<string> delegated) => !VetoDelegation;
}

internal sealed class ScriptedAgent(Guid id, Func<PeerWork, CancellationToken, Task<PeerOutcome>> reply) : IPeerAgent
{
    public Guid AgentId { get; } = id;
    internal readonly List<PeerWork> Seen = [];
    internal Func<PeerWork, CancellationToken, Task<PeerOutcome>> Reply = reply;
    public Task<PeerOutcome> RunAsync(PeerWork work, CancellationToken cancellation) { Seen.Add(work); return Reply(work, cancellation); }
}

internal static class PeerChecks
{
    static readonly Guid A = Guid.Parse("00000000-0000-4000-8000-0000000000a1"), B = Guid.Parse("00000000-0000-4000-8000-0000000000b2"),
        C = Guid.Parse("00000000-0000-4000-8000-0000000000c3"), Stranger = Guid.Parse("00000000-0000-4000-8000-0000000000ee");
    const string Secret = "SECRET-TOKEN";

    static PeerOutcome Answer(string text, ImmutableArray<string> dissent = default, params PeerIntent[] intents) =>
        new(TurnStatus.Success, text, dissent.IsDefault ? [] : dissent, [.. intents]);
    static PeerIntent Ask(string text, params Guid[] to) => new(IntentKind.Ask, [.. to], text);
    static PeerIntent Review(string text, bool isPrivate, params Guid[] to) => new(IntentKind.RequestReview, [.. to], text, isPrivate);
    static PeerIntent Delegate(Guid to, string text, params string[] capabilities) => new(IntentKind.Delegate, [to], text, false, [.. capabilities]);

    sealed class Harness
    {
        internal readonly MemoryPeerLog Log = new();
        internal readonly GrantPolicy Policy = new();
        internal readonly ManualClock Clock = new();
        internal readonly Dictionary<Guid, ScriptedAgent> Agents = [];
        internal readonly List<(Guid Agent, PeerWorkKind Kind)> Calls = [];
        internal PeerCoordinator Coordinator;
        internal readonly PeerRoom Room;
        internal Harness(PeerBudget? budget = null, string brief = "Choose a storage engine.")
        {
            foreach (var id in new[] { A, B, C })
                Agents[id] = new ScriptedAgent(id, (w, _) => Task.FromResult(Answer("ack from " + id)));
            Policy.Grants[A] = ["tools.read", "tools.write"];
            Policy.Grants[B] = ["tools.read"];
            Policy.Grants[C] = ["tools.read"];
            Room = new(Guid.Parse("00000000-0000-4000-8000-000000000100"), [A, B, C], brief,
                budget ?? new(24, 3, 4, 4, DateTimeOffset.UnixEpoch.AddHours(1)));
            Coordinator = NewCoordinator();
        }
        internal PeerCoordinator NewCoordinator() => new(Log, Policy, Agents.Values.Select(a => (IPeerAgent)new Recording(a, Calls)), v => v.Contains(Secret), Clock);
        internal void Script(Guid id, Func<PeerWork, PeerOutcome> reply) => Agents[id].Reply = (w, _) => Task.FromResult(reply(w));
        internal async Task<PeerState> Run(int cap = 200)
        {
            for (int i = 0; i < cap && await Coordinator.StepAsync(Room.RoomId, default); i++) { }
            return await Coordinator.ReadAsync(Room.RoomId, default);
        }
        internal async Task<ImmutableArray<PeerEvent>> Events() => await Log.ReadAsync(Room.RoomId, default);
    }

    sealed class Recording(ScriptedAgent inner, List<(Guid, PeerWorkKind)> calls) : IPeerAgent
    {
        public Guid AgentId => inner.AgentId;
        public Task<PeerOutcome> RunAsync(PeerWork work, CancellationToken cancellation) { calls.Add((AgentId, work.Item.Kind)); return inner.RunAsync(work, cancellation); }
    }

    static async Task Reject(Action<bool, string> check, ErrorCode code, Func<Task> action, string name)
    {
        try { await action(); }
        catch (ContractException e) when (e.Code == code) { check(true, name); return; }
        check(false, name);
    }

    internal static async Task Run(Action<bool, string> check)
    {
        await Conversation(check);
        await Recipients(check);
        await Delegation(check);
        await Bounds(check);
        await Recovery(check);
        await Interruptions(check);
        await Guards(check);
        await Determinism(check);
    }

    // Three agents assess independently, then ask, request a private review and delegate; dissent survives.
    static async Task Conversation(Action<bool, string> check)
    {
        var h = new Harness();
        h.Script(A, w => w.Item.Kind == PeerWorkKind.Assessment ? Answer("A: Postgres", default, Ask("Why not SQLite?", B))
            : Answer("A did the delegated sizing: 40 GB"));
        h.Script(B, w => w.Item.Kind == PeerWorkKind.Assessment ? Answer("B: SQLite", default, Review("Check my sizing privately", true, C))
            : Answer("B: SQLite is enough below 50 GB"));
        h.Script(C, w => w.Item.Kind == PeerWorkKind.Assessment ? Answer("C: either", default, Delegate(A, "Size the dataset", "tools.read"))
            : Answer("C: sizing ignores growth", ["B underestimates growth"]));
        await h.Coordinator.OpenAsync(h.Room, default);
        var state = await h.Run();

        check(h.Calls.Take(3).All(c => c.Kind == PeerWorkKind.Assessment) && h.Calls.Take(3).Select(c => c.Agent).ToHashSet().SetEquals([A, B, C]),
            "peer: all three first assessments run before any peer work");
        check(h.Agents.Values.SelectMany(a => a.Seen).Where(w => w.Item.Kind == PeerWorkKind.Assessment).All(w => w.Context.IsEmpty),
            "peer: every first assessment is independent (no peer answer in context)");
        var items = state.Items;
        var question = items.Single(i => i.Item.Kind == PeerWorkKind.Question);
        var review = items.Single(i => i.Item.Kind == PeerWorkKind.ReviewRequest);
        var delegation = items.Single(i => i.Item.Kind == PeerWorkKind.Delegation);
        check(question.Item is { From: var qf, To: var qt, Visibility: PeerVisibility.Room } && qf == A && qt == B && question.Status == TurnStatus.Success,
            "peer: an addressed question goes from its asker to its recipient and is answered");
        check(review.Item.Visibility == PeerVisibility.Recipients && review.Item.Audience.ToHashSet().SetEquals([B, C]),
            "peer: a private review request is visible only to requester and reviewer");
        check(delegation.Item is { From: var df, To: var dt, Depth: 1 } && df == C && dt == A && delegation.Item.Chain.SequenceEqual([C]) &&
              delegation.Item.Visibility == PeerVisibility.Recipients, "peer: a delegation is private, depth-bounded and records its chain");
        var delegated = h.Agents[A].Seen.Single(w => w.Item.Kind == PeerWorkKind.Delegation);
        check(delegated.EffectiveCapabilities.SequenceEqual(["tools.read"]), "peer: the delegate runs with its own grants narrowed to the delegation");
        check(!h.Agents[A].Seen.SelectMany(w => w.Context).Any(n => n.ItemId == review.Item.ItemId) &&
              h.Agents.Values.SelectMany(a => a.Seen).Where(w => w.Item.To != B && w.Item.To != C).SelectMany(w => w.Context).All(n => n.ItemId != review.Item.ItemId),
            "peer: a private review answer is never shown to a third agent");
        check(state.State == PeerRoomState.Completed && state.StateReason == PeerReasons.Quiescent, "peer: the room stops when no work remains");
        check(state.Unresolved(B).Any(u => u.Agent == C && u.Disagreement == "B underestimates growth") && state.Unresolved(A).IsEmpty,
            "peer: unresolved dissent is retained for its audience and not leaked to others");
        check(state.Notes(A).Any(n => n.Answer.StartsWith("B: SQLite is enough")) && state.Notes(C).Any(n => n.ItemId == question.Item.ItemId),
            "peer: a room-visible answer reaches every seat");
    }

    static async Task Recipients(Action<bool, string> check)
    {
        var h = new Harness();
        h.Script(A, w => w.Item.Kind == PeerWorkKind.Assessment ? Answer("A", default,
            Ask("to a stranger", Stranger), Ask("to myself", A), new PeerIntent(IntentKind.Ask, [B, Stranger], "private, partly forged", true),
            new PeerIntent(IntentKind.Ask, [B, B], "twice")) : Answer("x"));
        await h.Coordinator.OpenAsync(h.Room, default);
        var state = await h.Run();
        check(state.Items.All(i => i.Item.Kind == PeerWorkKind.Assessment), "peer: forged, unknown, self and duplicate recipients enqueue nothing");
        check(state.SuppressionReasons.Count(r => r == PeerReasons.RecipientInvalid) == 4, "peer: each refused intent is recorded as evidence");
        check(h.Calls.All(c => c.Kind == PeerWorkKind.Assessment) && !state.Notes(B).Any(n => n.Request.Contains("partly forged")),
            "peer: a private message with one bad recipient is neither delivered nor broadcast");

        var events = await h.Events();
        await Reject(check, ErrorCode.Unavailable, () => Task.Run(() => PeerState.Fold([.. events, events.First(e => e.Kind == PeerEventKind.Settled) with { Sequence = events.Length + 1 }])),
            "peer: a second settlement of the same claim (forged actor) is refused by the fold");
        await Reject(check, ErrorCode.Unavailable, () => Task.Run(() => PeerState.Fold([.. events.Take(2), new PeerEvent(3, PeerEventKind.Settled, DateTimeOffset.UnixEpoch,
            ItemId: events[1].Item!.ItemId, ClaimToken: Guid.NewGuid(), Status: TurnStatus.Success, Answer: "forged")])),
            "peer: a settlement without the live claim token is refused");
    }

    static async Task Delegation(Action<bool, string> check)
    {
        var h = new Harness();
        // B holds only tools.read and tries to delegate tools.write. A (tools.write) delegates read to C, and C, working under that
        // delegation, tries to delegate write onward and to delegate back to A.
        h.Script(B, w => w.Item.Kind == PeerWorkKind.Assessment ? Answer("B", default, Delegate(A, "write it for me", "tools.write")) : Answer("b"));
        h.Script(A, w => w.Item.Kind == PeerWorkKind.Assessment ? Answer("A", default, Delegate(C, "read the logs", "tools.read")) : Answer("a"));
        h.Script(C, w => w.Item.Kind == PeerWorkKind.Delegation
            ? Answer("C read", default, Delegate(B, "write onward", "tools.write"), Delegate(A, "back to you", "tools.read"))
            : Answer("C"));
        await h.Coordinator.OpenAsync(h.Room, default);
        var state = await h.Run();
        var reasons = state.SuppressionReasons;
        check(reasons.Contains(PeerReasons.DelegationEscalation) && !state.Items.Any(i => i.Item.Kind == PeerWorkKind.Delegation && i.Item.Capabilities.Contains("tools.write")),
            "peer: an agent cannot delegate a capability it does not hold");
        check(reasons.Count(r => r == PeerReasons.DelegationEscalation) == 2,
            "peer: a delegate cannot pass on more than it was delegated, even what its delegator holds");
        check(reasons.Contains(PeerReasons.DelegationCycle), "peer: a delegation back along its chain is refused");
        check(h.Policy.Dispatches.Where(d => d.Agent == C && d.Item.Kind == PeerWorkKind.Delegation).All(d => d.Effective.SequenceEqual(["tools.read"])),
            "peer: the policy sees the narrowed set at dispatch");

        // A holds tools.write itself, but while working on C's read-only delegation it cannot spend it for C.
        var deputy = new Harness();
        deputy.Script(C, w => w.Item.Kind == PeerWorkKind.Assessment ? Answer("C", default, Delegate(A, "read for me", "tools.read")) : Answer("c"));
        deputy.Script(A, w => w.Item.Kind == PeerWorkKind.Delegation ? Answer("A", default, Delegate(B, "write on C's behalf", "tools.write")) : Answer("a"));
        await deputy.Coordinator.OpenAsync(deputy.Room, default);
        var deputyState = await deputy.Run();
        check(deputyState.SuppressionReasons.Contains(PeerReasons.DelegationEscalation) && deputyState.Items.Count(i => i.Item.Kind == PeerWorkKind.Delegation) == 1,
            "peer: a delegate cannot spend its own wider grants on behalf of its delegator");

        var veto = new Harness();
        veto.Policy.VetoDelegation = true;
        veto.Script(A, w => w.Item.Kind == PeerWorkKind.Assessment ? Answer("A", default, Delegate(C, "read", "tools.read")) : Answer("a"));
        await veto.Coordinator.OpenAsync(veto.Room, default);
        var vetoed = await veto.Run();
        check(vetoed.SuppressionReasons.Contains(PeerReasons.DelegationDenied) && vetoed.Items.All(i => i.Item.Kind != PeerWorkKind.Delegation),
            "peer: the policy can veto a delegation the engine would allow");

        var limited = new Harness(new(24, 3, 4, 0, DateTimeOffset.UnixEpoch.AddHours(1)));
        limited.Script(A, w => w.Item.Kind == PeerWorkKind.Assessment ? Answer("A", default, Delegate(C, "read", "tools.read")) : Answer("a"));
        await limited.Coordinator.OpenAsync(limited.Room, default);
        check((await limited.Run()).SuppressionReasons.Contains(PeerReasons.DelegationLimit), "peer: the delegation count is bounded");
    }

    static async Task Bounds(Action<bool, string> check)
    {
        // Agents that always ask everyone everything: the room must still stop within its budget.
        var h = new Harness(new(10, 2, 2, 4, DateTimeOffset.UnixEpoch.AddHours(1)));
        int n = 0;
        foreach (var id in new[] { A, B, C })
        {
            var self = id;
            h.Script(id, w => Answer("round " + n++, default, Ask("again " + w.Item.ItemId, [.. new[] { A, B, C }.Where(x => x != self)]),
                Ask("again " + w.Item.ItemId, [.. new[] { A, B, C }.Where(x => x != self)]),
                Ask("also " + w.Item.ItemId, [.. new[] { A, B, C }.Where(x => x != self)])));
        }
        await h.Coordinator.OpenAsync(h.Room, default);
        var state = await h.Run(500);
        var reasons = state.SuppressionReasons;
        check(state.State == PeerRoomState.Completed && state.Dispatched <= 10 && state.Enqueued <= 10, "peer: recursive asking stops within the work budget");
        check(reasons.Contains(PeerReasons.Duplicate), "peer: a repeated identical request is suppressed");
        check(reasons.Contains(PeerReasons.FanOut), "peer: fan-out per settlement is bounded");
        check(reasons.Contains(PeerReasons.Depth) || reasons.Contains(PeerReasons.BudgetExhausted), "peer: depth or budget refuses further work");
        check(state.Items.All(i => i.Item.Depth <= 2), "peer: no item exceeds the depth limit");

        var late = new Harness();
        await late.Coordinator.OpenAsync(late.Room, default);
        late.Clock.Advance(TimeSpan.FromHours(2));
        var stopped = await late.Run();
        check(stopped.State == PeerRoomState.Completed && stopped.StateReason == PeerReasons.Deadline && late.Calls.Count == 0 &&
              stopped.Items.All(i => i.State == PeerItemState.Cancelled), "peer: past the deadline nothing is dispatched and queued work is cancelled");

        var tight = new Harness(new(3, 2, 4, 4, DateTimeOffset.UnixEpoch.AddHours(1)));
        tight.Script(A, w => Answer("A", default, Ask("one more", B)));
        await tight.Coordinator.OpenAsync(tight.Room, default);
        var spent = await tight.Run();
        check(spent.SuppressionReasons.Contains(PeerReasons.BudgetExhausted) && spent.Enqueued == 3, "peer: the work budget refuses new items once full");
    }

    static async Task Recovery(Action<bool, string> check)
    {
        var h = new Harness();
        await h.Coordinator.OpenAsync(h.Room, default);
        var events = await h.Events();
        var first = events.First(e => e.Kind == PeerEventKind.Enqueued).Item!;
        // The host crashed after recording the claim and before settling it.
        h.Log.Raw(h.Room.RoomId, new(0, PeerEventKind.Claimed, h.Clock.GetUtcNow(), ItemId: first.ItemId, ClaimToken: Guid.NewGuid()));
        h.Coordinator = h.NewCoordinator();
        check(!await h.Coordinator.StepAsync(h.Room.RoomId, default) && h.Calls.Count == 0, "peer: recovery does not replay an abandoned claim");
        var state = await h.Coordinator.ReadAsync(h.Room.RoomId, default);
        check(state[first.ItemId].Status == TurnStatus.Unknown && state.State == PeerRoomState.Paused && state.StateReason == PeerReasons.TurnUnknown,
            "peer: an abandoned claim settles as Unknown and pauses the room");
        check(!await h.Coordinator.StepAsync(h.Room.RoomId, default), "peer: a paused room dispatches nothing");
        await h.Coordinator.ResumeAsync(h.Room.RoomId, default);
        state = await h.Run();
        check(h.Calls.Count == 2 && h.Calls.All(c => c.Agent != first.To) && state[first.ItemId].Status == TurnStatus.Unknown,
            "peer: after resume the Unknown item is never dispatched again; the rest proceed");

        var replayed = PeerState.Fold(await h.Events());
        check(replayed.Version == state.Version && replayed.Items.Select(i => (i.Item.ItemId, i.State, i.Status)).SequenceEqual(state.Items.Select(i => (i.Item.ItemId, i.State, i.Status))),
            "peer: the state folds back identically from the durable log");
        check(state.Items.Sum(i => i.Claims) == 3, "peer: each item is claimed at most once");
    }

    static async Task Interruptions(Action<bool, string> check)
    {
        // Cancel while an agent runs: the turn settles Cancelled, its intents are dropped and the queue is cancelled.
        var h = new Harness();
        var started = new TaskCompletionSource();
        h.Agents[A].Reply = async (w, ct) => { started.TrySetResult(); await Task.Delay(Timeout.Infinite, ct); return Answer("never"); };
        h.Script(B, w => Answer("B", default, Ask("q", C)));
        await h.Coordinator.OpenAsync(h.Room, default);
        var step = h.Coordinator.StepAsync(h.Room.RoomId, default);
        await started.Task;
        await h.Coordinator.CancelAsync(h.Room.RoomId, default);
        await step;
        var state = await h.Coordinator.ReadAsync(h.Room.RoomId, default);
        check(state.State == PeerRoomState.Cancelled && state.Items.All(i => i.State is PeerItemState.Cancelled or PeerItemState.Settled) &&
              state.Items.Single(i => i.Item.To == A).Status == TurnStatus.Cancelled && !await h.Coordinator.StepAsync(h.Room.RoomId, default),
            "peer: cancellation stops the running turn and cancels every queued item");

        // Unknown is preserved even when the cancel arrived first.
        var u = new Harness();
        var running = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        u.Agents[A].Reply = async (w, ct) => { running.TrySetResult(); await release.Task; return new(TurnStatus.Unknown, "ignored", ["x"], [Ask("y", B)]); };
        await u.Coordinator.OpenAsync(u.Room, default);
        var unknownStep = u.Coordinator.StepAsync(u.Room.RoomId, default);
        await running.Task;
        await u.Coordinator.CancelAsync(u.Room.RoomId, default);
        release.SetResult();
        await unknownStep;
        var us = await u.Coordinator.ReadAsync(u.Room.RoomId, default);
        var unknownItem = us.Items.Single(i => i.Item.To == A);
        check(unknownItem.Status == TurnStatus.Unknown && unknownItem.Answer is null && us.State == PeerRoomState.Cancelled && us.Enqueued == 3,
            "peer: an Unknown outcome is kept as Unknown, carries nothing, and is not rewritten by a cancel");

        // Pause while running: the item returns to the queue and runs again after resume.
        var p = new Harness();
        var gate = new TaskCompletionSource();
        int attempts = 0;
        p.Agents[A].Reply = async (w, ct) => { if (attempts++ == 0) { gate.TrySetResult(); await Task.Delay(Timeout.Infinite, ct); } return Answer("A done", default, Ask("after resume", B)); };
        await p.Coordinator.OpenAsync(p.Room, default);
        var pausedStep = p.Coordinator.StepAsync(p.Room.RoomId, default);
        await gate.Task;
        await p.Coordinator.PauseAsync(p.Room.RoomId, default);
        await pausedStep;
        var ps = await p.Coordinator.ReadAsync(p.Room.RoomId, default);
        check(ps.State == PeerRoomState.Paused && ps.Items.Single(i => i.Item.To == A).State == PeerItemState.Queued, "peer: a paused turn returns its item to the queue");
        await p.Coordinator.ResumeAsync(p.Room.RoomId, default);
        ps = await p.Run();
        var aItem = ps.Items.Single(i => i.Item.To == A && i.Item.Kind == PeerWorkKind.Assessment);
        check(aItem.Status == TurnStatus.Success && aItem.Claims == 2 && ps.Items.Count(i => i.Item.Kind == PeerWorkKind.Question) == 1,
            "peer: after resume the interrupted item runs once more and its intents apply once");

        // Host stop (the caller's token): the item is requeued, not lost.
        var s = new Harness();
        using var host = new CancellationTokenSource();
        var hostGate = new TaskCompletionSource();
        s.Agents[A].Reply = async (w, ct) => { hostGate.TrySetResult(); await Task.Delay(Timeout.Infinite, ct); return Answer("x"); };
        await s.Coordinator.OpenAsync(s.Room, default);
        var hostStep = s.Coordinator.StepAsync(s.Room.RoomId, host.Token);
        await hostGate.Task;
        await host.CancelAsync();
        await hostStep;
        var ss = await s.Coordinator.ReadAsync(s.Room.RoomId, default);
        check(ss.Items.Single(i => i.Item.To == A).State == PeerItemState.Queued && ss.OpenClaim is null, "peer: a host stop requeues the interrupted item");
    }

    static async Task Guards(Action<bool, string> check)
    {
        var h = new Harness();
        h.Policy.DenyDispatch.Add(B);
        h.Script(A, w => Answer("A leaked " + Secret));
        h.Script(C, w => Answer("C", default, Ask("carry " + Secret, B), Ask("fine", A)));
        h.Agents[B].Reply = (w, _) => Task.FromResult(Answer("should not run"));
        await h.Coordinator.OpenAsync(h.Room, default);
        var state = await h.Run();
        check(state.Items.Single(i => i.Item.To == B && i.Item.Kind == PeerWorkKind.Assessment).Status == TurnStatus.Denied && h.Agents[B].Seen.Count == 0,
            "peer: a dispatch the policy denies never reaches the agent");
        var a = state.Items.Single(i => i.Item.To == A && i.Item.Kind == PeerWorkKind.Assessment);
        check(a.Status == TurnStatus.Failed && a.Answer is null && !state.Notes(C).Any(n => n.Answer.Contains(Secret)), "peer: a credential in an answer fails the turn and is not stored");
        check(state.SuppressionReasons.Contains(PeerReasons.ContentSensitive) && !state.Items.Any(i => i.Item.Content.Contains(Secret)),
            "peer: a credential in a request is refused before it is queued");

        var bad = new Harness();
        bad.Script(A, w => new(TurnStatus.Success, "", [], []));
        bad.Script(B, w => new(TurnStatus.Failed, "text on failure", [], []));
        bad.Agents[C].Reply = (w, _) => throw new InvalidOperationException("adapter crash");
        await bad.Coordinator.OpenAsync(bad.Room, default);
        var bs = await bad.Run();
        check(bs.Items.All(i => i.Status == TurnStatus.Failed) && bs.Items.All(i => i.Answer is null), "peer: malformed outcomes and adapter crashes fail closed");

        await h.Coordinator.OpenAsync(h.Room, default);
        check(true, "peer: opening the same room again is idempotent");
        await Reject(check, ErrorCode.Conflict, () => h.Coordinator.OpenAsync(h.Room with { Brief = "different" }, default), "peer: reopening with different settings conflicts");
        await Reject(check, ErrorCode.Denied, () => new Harness().Coordinator.OpenAsync(new Harness().Room with { Seats = [A, B, Stranger] }, default),
            "peer: a room cannot seat an unregistered agent");
        await Reject(check, ErrorCode.InvalidInput, () => new Harness().Coordinator.OpenAsync(new Harness().Room with { Seats = [A, A, B] }, default),
            "peer: an agent holds one seat");
        await Reject(check, ErrorCode.InvalidInput, () => new Harness().Coordinator.OpenAsync(new Harness().Room with
            { Budget = new(500, 3, 4, 4, DateTimeOffset.UnixEpoch.AddHours(1)) }, default), "peer: budgets have hard ceilings");
        await Reject(check, ErrorCode.InvalidState, () => h.Coordinator.ResumeAsync(h.Room.RoomId, default), "peer: a completed room cannot be resumed");
    }

    static async Task Determinism(Action<bool, string> check)
    {
        async Task<ImmutableArray<PeerEvent>> Once()
        {
            var h = new Harness();
            h.Script(A, w => w.Item.Kind == PeerWorkKind.Assessment ? Answer("A", default, Ask("q1", B, C), Delegate(C, "d", "tools.read")) : Answer("a"));
            h.Script(B, w => Answer("B", default, Review("r", false, A)));
            await h.Coordinator.OpenAsync(h.Room, default);
            await h.Run();
            return await h.Events();
        }
        var x = await Once(); var y = await Once();
        check(x.Length == y.Length && x.Zip(y).All(p => p.First.Kind == p.Second.Kind && p.First.ItemId == p.Second.ItemId &&
            p.First.Item?.ItemId == p.Second.Item?.ItemId && p.First.ClaimToken == p.Second.ClaimToken && p.First.Reason == p.Second.Reason),
            "peer: the same inputs produce the same queue, item IDs and claims");
    }
}
