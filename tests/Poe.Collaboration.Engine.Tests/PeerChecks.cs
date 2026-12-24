using System.Collections.Immutable;
using Poe.Collaboration.Engine.Peer;
using Poe.Contracts;

namespace EngineScenarios;

// In-memory append-only log with optimistic versioning, like the durable store C27 will provide.
internal sealed class MemoryPeerLog : IPeerLog
{
    readonly Dictionary<Guid, List<PeerEvent>> rooms = [];
    internal int Appends;
    // Runs once, inside the next read, before the read returns (to interleave a host stop with a settlement read).
    internal Func<Task>? DuringNextRead;
    // The next append fails: before it is written, or after it is written and before it is acknowledged.
    internal Exception? RefuseNextAppend;
    internal bool LoseNextAcknowledgement;
    public async Task<ImmutableArray<PeerEvent>> ReadAsync(Guid roomId, CancellationToken cancellation)
    {
        if (Interlocked.Exchange(ref DuringNextRead, null) is { } hook) await hook();
        return rooms.TryGetValue(roomId, out var list) ? list.ToImmutableArray() : [];
    }
    public Task<long> AppendAsync(Guid roomId, long expectedVersion, ImmutableArray<PeerEvent> events, CancellationToken cancellation)
    {
        var list = rooms.TryGetValue(roomId, out var existing) ? existing : rooms[roomId] = [];
        if (Interlocked.Exchange(ref RefuseNextAppend, null) is { } refusal) throw refusal;
        if (list.Count != expectedVersion) throw new ContractException(ErrorCode.StaleVersion);
        foreach (var e in events) list.Add(e with { Sequence = list.Count + 1 });
        Appends++;
        if (LoseNextAcknowledgement) { LoseNextAcknowledgement = false; throw new IOException("fixed fixture"); }
        return Task.FromResult((long)list.Count);
    }
    internal void Raw(Guid roomId, PeerEvent e) { var list = rooms[roomId]; list.Add(e with { Sequence = list.Count + 1 }); }
}

// A clock whose timers fire only when the test advances it, so a 50-day deadline can be driven deterministically.
internal sealed class SteppedClock : TimeProvider
{
    DateTimeOffset now = DateTimeOffset.UnixEpoch;
    readonly List<SteppedTimer> timers = [];
    // Runs once, inside the next read, after the time was taken.
    internal Action? OnNextRead;
    public override DateTimeOffset GetUtcNow()
    {
        DateTimeOffset read;
        lock (timers) read = now;
        Interlocked.Exchange(ref OnNextRead, null)?.Invoke();
        return read;
    }
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new SteppedTimer(this, callback, state);
        timer.Change(dueTime, period);
        return timer;
    }
    internal void Advance(TimeSpan by)
    {
        List<SteppedTimer> due;
        lock (timers) { now += by; due = [.. timers.Where(t => t.Due is { } d && d <= now)]; foreach (var t in due) t.Due = null; }
        foreach (var t in due) t.Fire();
    }
    internal sealed class SteppedTimer(SteppedClock clock, TimerCallback callback, object? state) : ITimer
    {
        internal DateTimeOffset? Due;
        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (clock.timers)
            {
                clock.timers.Remove(this);
                Due = dueTime == Timeout.InfiniteTimeSpan ? null : clock.now + dueTime;
                if (Due is not null) clock.timers.Add(this);
            }
            return true;
        }
        internal void Fire() => callback(state);
        public void Dispose() { lock (clock.timers) clock.timers.Remove(this); }
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }
}

internal sealed class GrantPolicy : IPeerPolicy
{
    internal readonly Dictionary<Guid, ImmutableArray<string>> Grants = [];
    internal readonly HashSet<Guid> DenyDispatch = [];
    internal bool VetoDelegation;
    internal readonly List<(Guid Agent, WorkItem Item, ImmutableArray<string> Effective)> Dispatches = [];
    public ImmutableArray<string> Effective(Guid roomId, Guid agentId) => Grants.TryGetValue(agentId, out var g) ? g : [];
    public bool AuthorizeDispatch(Guid roomId, Guid agentId, WorkItem item, ImmutableArray<string> effective)
    { Dispatches.Add((agentId, item, effective)); OnDispatch?.Invoke(agentId); return !DenyDispatch.Contains(agentId); }
    // Runs inside AuthorizeDispatch, after the claim and before the agent is called.
    internal Action<Guid>? OnDispatch;
    internal Exception? DelegationFault;
    public bool AuthorizeDelegation(Guid roomId, Guid delegator, Guid delegatee, ImmutableArray<string> delegated) =>
        DelegationFault is { } fault ? throw fault : !VetoDelegation;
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
    const string ScreenDown = "SCREEN-DOWN";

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
        TimeProvider? custom;
        internal readonly Dictionary<Guid, ScriptedAgent> Agents = [];
        internal readonly List<(Guid Agent, PeerWorkKind Kind)> Calls = [];
        internal PeerCoordinator Coordinator;
        internal readonly PeerRoom Room;
        internal Harness(PeerBudget? budget = null, string brief = "Choose a storage engine.", TimeProvider? clock = null)
        {
            custom = clock;
            foreach (var id in new[] { A, B, C })
                Agents[id] = new ScriptedAgent(id, (w, _) => Task.FromResult(Answer("ack from " + id)));
            Policy.Grants[A] = ["tools.read", "tools.write"];
            Policy.Grants[B] = ["tools.read"];
            Policy.Grants[C] = ["tools.read"];
            Room = new(Guid.Parse("00000000-0000-4000-8000-000000000100"), [A, B, C], brief,
                budget ?? new(24, 3, 4, 4, DateTimeOffset.UnixEpoch.AddHours(1)));
            Coordinator = NewCoordinator();
        }
        internal PeerCoordinator NewCoordinator() => new(Log, Policy, Agents.Values.Select(a => (IPeerAgent)new Recording(a, Calls)), Screen, custom ?? Clock);
        // The credential screen; an answer containing ScreenDown makes the screen itself fail.
        static bool Screen(string v) => v.Contains(ScreenDown) ? throw new InvalidOperationException("screen offline") : v.Contains(Secret);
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
        await ReviewFindings(check);
        await AgentFaults(check);
        await RefusedSettlements(check);
    }

    // #124: the log refuses a settlement for a moment. The outcome is kept and written later, from the log as it is then.
    static async Task RefusedSettlements(Action<bool, string> check)
    {
        static Exception Busy() => new ContractException(ErrorCode.Unavailable);
        // One turn for A. meanwhile runs after its settlement was refused.
        async Task<(Harness H, Guid Item, CancellationTokenSource Host, Func<Task<PeerEvent[]>> Settled)> Refused(string row, Func<CancellationToken, Task<PeerOutcome>> reply,
            Action<Harness, CancellationTokenSource>? inTurn = null, Action<MemoryPeerLog>? fault = null, TimeProvider? clock = null, Exception? expected = null)
        {
            var h = new Harness(clock: clock);
            var host = new CancellationTokenSource();
            h.Agents[A].Reply = async (_, ct) =>
            {
                inTurn?.Invoke(h, host);
                if (fault is null) h.Log.RefuseNextAppend = expected ?? Busy(); else fault(h.Log);
                return await reply(ct);
            };
            await h.Coordinator.OpenAsync(h.Room, default);
            Exception? thrown = null;
            try { await h.Coordinator.StepAsync(h.Room.RoomId, host.Token); } catch (Exception e) { thrown = e; }
            var state = await h.Coordinator.ReadAsync(h.Room.RoomId, default);
            var item = state.Items.Single(i => i.Item.To == A).Item.ItemId;
            check(thrown is ContractException or IOException && (fault is not null || state.OpenClaim == item), "peer: a refused settlement is reported and leaves the claim open: " + row);
            return (h, item, host, async () => [.. (await h.Events()).Where(e => e.Kind == PeerEventKind.Settled && e.ItemId == item)]);
        }
        static Task<PeerOutcome> Reply(PeerOutcome outcome) => Task.FromResult(outcome);
        static Task<PeerOutcome> Stop(CancellationToken ct) => Task.FromCanceled<PeerOutcome>(ct);

        // A confirmed host stop is written once, and the item goes back to the queue.
        var stopped = await Refused("host stop", Stop, (_, host) => host.Cancel());
        await stopped.H.Coordinator.SettlePendingAsync(default);
        await stopped.H.Coordinator.SettlePendingAsync(default);
        var after = await stopped.H.Coordinator.ReadAsync(stopped.H.Room.RoomId, default);
        check(await stopped.Settled() is [{ Status: TurnStatus.Cancelled, Reason: PeerReasons.Interrupted }] && after.OpenClaim is null &&
            after[stopped.Item].State == PeerItemState.Queued, "peer: a confirmed stop that the log refused is written once, as confirmed");

        // Still refused: the outcome is kept for the next attempt.
        var twice = await Refused("refused twice", Stop, (_, host) => host.Cancel());
        int refusals = 0;
        foreach (var refusal in new Exception[] { new IOException("fixed fixture"), Busy(), new ContractException(ErrorCode.StaleVersion) })
        {
            twice.H.Log.RefuseNextAppend = refusal;
            try { await twice.H.Coordinator.SettlePendingAsync(default); } catch (Exception e) when (e == refusal) { refusals++; }
        }
        await twice.H.Coordinator.SettlePendingAsync(default);
        check(refusals == 3 && await twice.Settled() is [{ Reason: PeerReasons.Interrupted }], "peer: a settlement that is refused again is reported, kept and then written once");

        // An unconfirmed ending stays Unknown, with its own diagnostic, whatever happens in the meantime.
        var unknown = await Refused("Unknown", _ => Reply(new(TurnStatus.Unknown, null, [], [], "runtime.cleanup_unverified")), (_, host) => host.Cancel());
        await unknown.H.Coordinator.SettlePendingAsync(default);
        check(await unknown.Settled() is [{ Status: TurnStatus.Unknown, Reason: "runtime.cleanup_unverified" }] &&
            await unknown.H.Coordinator.ReadAsync(unknown.H.Room.RoomId, default) is { State: PeerRoomState.Paused, StateReason: PeerReasons.TurnUnknown }, "peer: an Unknown that the log refused is written as Unknown and pauses the room");

        // The append was written but not acknowledged.
        var lost = await Refused("lost acknowledgement", _ => Reply(Answer("the answer")), fault: log => log.LoseNextAcknowledgement = true);
        int appends = lost.H.Log.Appends;
        await lost.H.Coordinator.SettlePendingAsync(default);
        check(await lost.Settled() is [{ Status: TurnStatus.Success }] && lost.H.Log.Appends == appends, "peer: a settlement whose acknowledgement was lost is not written twice");

        // A recovery settled the claim first. Its record stands.
        var recovered = await Refused("recovered first", _ => Reply(Answer("the answer")));
        await recovered.H.NewCoordinator().StepAsync(recovered.H.Room.RoomId, default);
        appends = recovered.H.Log.Appends;
        await recovered.H.Coordinator.SettlePendingAsync(default);
        check(await recovered.Settled() is [{ Status: TurnStatus.Unknown, Reason: PeerReasons.RecoveredUnknown, Answer: null }] && recovered.H.Log.Appends == appends,
            "peer: a refused settlement never overwrites a recovery's record");

        // The next step writes it too, before it dispatches anything else.
        var stepped = await Refused("next step", _ => Reply(Answer("the answer")));
        await stepped.H.Coordinator.StepAsync(stepped.H.Room.RoomId, default);
        check(await stepped.Settled() is [{ Status: TurnStatus.Success, Answer: "the answer" }] && stepped.H.Calls.Count(c => c.Agent == A) == 1 && stepped.H.Calls.Count == 2,
            "peer: without a stop, the next step writes the refused answer and goes on without calling the agent again");

        // What the operator or the host did before the write counts, as for any late answer.
        foreach (var (row, command, reason, kept) in new (string, Func<Harness, Task>, string, PeerRoomState)[]
        {
            ("cancel", h => h.Coordinator.CancelAsync(h.Room.RoomId, default), PeerReasons.Operator, PeerRoomState.Cancelled),
            ("pause", h => h.Coordinator.PauseAsync(h.Room.RoomId, default), PeerReasons.InterruptedLate, PeerRoomState.Paused),
            ("pause and resume", async h => { await h.Coordinator.PauseAsync(h.Room.RoomId, default); await h.Coordinator.ResumeAsync(h.Room.RoomId, default); },
                PeerReasons.InterruptedLate, PeerRoomState.Running),
        })
        {
            var late = await Refused("operator " + row, _ => Reply(Answer("the answer")));
            await command(late.H);
            await late.H.Coordinator.SettlePendingAsync(default);
            check(await late.Settled() is [{ Status: TurnStatus.Cancelled, Answer: null } settled] && settled.Reason == reason &&
                (await late.H.Coordinator.ReadAsync(late.H.Room.RoomId, default)).State == kept, "peer: an operator " + row + " before the refused answer is written discards the answer");
        }
        var hostStop = await Refused("host stop after the answer", _ => Reply(Answer("the answer")));
        hostStop.Host.Cancel();
        await hostStop.H.Coordinator.SettlePendingAsync(default);
        check(await hostStop.Settled() is [{ Status: TurnStatus.Cancelled, Reason: PeerReasons.InterruptedLate, Answer: null }],
            "peer: a host stop before the refused answer is written discards the answer");

        // An operator note moves the log on. The answer is written at the new version.
        var steered = await Refused("operator note", _ => Reply(Answer("the answer")));
        steered.H.Log.Raw(steered.H.Room.RoomId, new(0, PeerEventKind.Steered, DateTimeOffset.UnixEpoch, Reason: PeerReasons.Operator, Text: "Note."));
        await steered.H.Coordinator.SettlePendingAsync(default);
        check(await steered.Settled() is [{ Status: TurnStatus.Success, Answer: "the answer" }], "peer: a refused answer is written after an operator note");

        // The turn ended in time. Waiting for the log does not make it late.
        var clock = new SteppedClock();
        var inTime = await Refused("deadline passes while the log is busy", _ => Reply(Answer("the answer")), clock: clock);
        clock.Advance(TimeSpan.FromHours(2));
        await inTime.H.Coordinator.SettlePendingAsync(default);
        check(await inTime.Settled() is [{ Status: TurnStatus.Success, Answer: "the answer" }], "peer: an answer in time stays one when the log is busy past the deadline");

        // A refusal that would only repeat is not kept: the claim is recovered as Unknown, once.
        var final = await Refused("final refusal", _ => Reply(Answer("the answer")), expected: new ContractException(ErrorCode.TooLarge));
        await final.H.Coordinator.SettlePendingAsync(default);
        bool none = await final.Settled() is [];
        await final.H.Coordinator.StepAsync(final.H.Room.RoomId, default);
        check(none && await final.Settled() is [{ Status: TurnStatus.Unknown, Reason: PeerReasons.RecoveredUnknown }], "peer: a settlement that the log refuses for good is dropped and recovered as Unknown");

        // The coordinator's own fault while it plans the intents is no refusal by the log. The next step recovers the claim,
        // and another room goes on.
        foreach (var (row, intent) in new[] { ("credential screen", Ask(ScreenDown, B)), ("delegation policy", Delegate(B, "Read it.", "tools.read")) })
        {
            var h = new Harness();
            h.Policy.DelegationFault = new InvalidOperationException("fixed fixture");
            h.Script(A, w => w.RoomId == h.Room.RoomId ? Answer("the answer", default, intent) : Answer("ack"));
            var other = h.Room with { RoomId = Guid.Parse("00000000-0000-4000-8000-000000000200") };
            await h.Coordinator.OpenAsync(h.Room, default);
            await h.Coordinator.OpenAsync(other, default);
            async Task<string> Step(Guid room)
            {
                try { return (await h.Coordinator.StepAsync(room, default)).ToString(); }
                catch (Exception e) when (e is ContractException or InvalidOperationException) { return e.GetType().Name; }
            }
            string first = await Step(h.Room.RoomId), second = await Step(h.Room.RoomId), next = await Step(other.RoomId);
            var state = await h.Coordinator.ReadAsync(h.Room.RoomId, default);
            check(first != "True" && second == "False" && state is { State: PeerRoomState.Paused, StateReason: PeerReasons.TurnUnknown, OpenClaim: null } &&
                (await h.Events()).Single(e => e.Kind == PeerEventKind.Settled) is { Status: TurnStatus.Unknown, Reason: PeerReasons.RecoveredUnknown } &&
                h.Calls.Count(c => c.Agent == A) == 2, $"peer: a {row} that fails on an intent leaves the claim to the next step, which recovers it as Unknown ({first}, {second})");
            check(next == "True", $"peer: a {row} that failed on an intent does not hold up another room ({next})");
        }

        // A limit or a sign-in failure is no answer. If it came first, it is recorded as itself, so that the account is held.
        foreach (var status in new[] { TurnStatus.UsageLimited, TurnStatus.AuthRequired })
            foreach (var (row, command, kept) in new (string, Func<Harness, CancellationTokenSource, Task>, PeerRoomState)[]
            {
                ("a host stop", (_, host) => host.CancelAsync(), PeerRoomState.Running),
                ("an operator pause", (h, _) => h.Coordinator.PauseAsync(h.Room.RoomId, default), PeerRoomState.Paused),
                ("an operator pause and resume", async (h, _) => { await h.Coordinator.PauseAsync(h.Room.RoomId, default); await h.Coordinator.ResumeAsync(h.Room.RoomId, default); }, PeerRoomState.Running),
                ("an operator cancel", (h, _) => h.Coordinator.CancelAsync(h.Room.RoomId, default), PeerRoomState.Cancelled),
            })
                foreach (bool cameFirst in new[] { true, false })
                {
                    string label = $"{status} that came {(cameFirst ? "before" : "after")} {row}";
                    var limit = await Refused(label, _ => Reply(new(status, null, [], [], "provider.stop")), cameFirst ? null : (h, host) => command(h, host).GetAwaiter().GetResult());
                    if (cameFirst) await command(limit.H, limit.Host);
                    await limit.H.Coordinator.SettlePendingAsync(default);
                    var expect = kept == PeerRoomState.Cancelled ? (TurnStatus.Cancelled, PeerReasons.Operator) :
                        cameFirst ? (status, "provider.stop") : (TurnStatus.Cancelled, PeerReasons.InterruptedLate);
                    check(await limit.Settled() is [{ Status: { } written } settled] && (written, settled.Reason) == expect &&
                        (await limit.H.Coordinator.ReadAsync(limit.H.Room.RoomId, default)).State == kept, $"peer: a refused {label} is written as {expect.Item1}/{expect.Item2}");
                }

        // Another command is waiting for the busy log when the turn ends, so the settlement has to wait too. What happens in
        // the meantime does not count as having reached the turn. Resume is refused: it only holds the place.
        foreach (var (row, waiting, meanwhile, kept, answer) in new (string, Func<Harness, Task>, Action<SteppedClock, CancellationTokenSource>, PeerRoomState, TurnStatus)[]
        {
            ("an operator's pause is written first", h => h.Coordinator.PauseAsync(h.Room.RoomId, default), (_, _) => { }, PeerRoomState.Paused, TurnStatus.Cancelled),
            ("the host stops", h => h.Coordinator.ResumeAsync(h.Room.RoomId, default), (_, host) => host.Cancel(), PeerRoomState.Running, TurnStatus.Cancelled),
            ("the deadline passes", h => h.Coordinator.ResumeAsync(h.Room.RoomId, default), (time, _) => time.Advance(TimeSpan.FromHours(2)), PeerRoomState.Running, TurnStatus.Success),
        })
            foreach (var status in new[] { TurnStatus.UsageLimited, TurnStatus.AuthRequired, TurnStatus.Success })
            {
                var time = new SteppedClock();
                var h = new Harness(clock: time);
                using var host = new CancellationTokenSource();
                var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var free = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var command = Task.CompletedTask;
                h.Agents[A].Reply = (_, _) =>
                {
                    h.Log.DuringNextRead = () => free.Task;
                    command = waiting(h);
                    // The coordinator's first look at the clock after the turn. If there is none, it is waiting already.
                    time.OnNextRead = () => { meanwhile(time, host); ended.TrySetResult(); };
                    return Reply(status == TurnStatus.Success ? Answer("the answer") : new(status, null, [], [], "provider.stop"));
                };
                await h.Coordinator.OpenAsync(h.Room, default);
                var step = h.Coordinator.StepAsync(h.Room.RoomId, host.Token);
                if (await Task.WhenAny(ended.Task, Task.Delay(TimeSpan.FromSeconds(2))) != ended.Task) Interlocked.Exchange(ref time.OnNextRead, null)?.Invoke();
                bool held = !command.IsCompleted && !step.IsCompleted;
                free.SetResult();
                try { await command; } catch (ContractException e) when (e.Code == ErrorCode.InvalidState) { }
                await step;
                var settled = (await h.Events()).Single(e => e.Kind == PeerEventKind.Settled);
                check(held && settled.Status == (status == TurnStatus.Success ? answer : status) && (await h.Coordinator.ReadAsync(h.Room.RoomId, default)).State == kept,
                    $"peer: {status} while {row} and the log is busy is written as {settled.Status}/{settled.Reason}");
            }
    }

    // Every string the log holds, so a test can prove that an agent's exception text never reaches it.
    static string Persisted(IEnumerable<PeerEvent> events) => string.Join('\n', events.SelectMany(e => new[]
    {
        e.Reason, e.Answer, e.Room?.Brief, e.Item?.Content,
        e.Disagreements.IsDefault ? null : string.Join('\n', e.Disagreements),
        e.Item is { Capabilities.IsDefault: false } i ? string.Join('\n', i.Capabilities) : null,
    }).Where(s => s is not null));

    // Review of Codex's #152 (Should fix 2): an exception thrown by an agent once its invocation has started has an
    // unknown effect. It settles once as Unknown / provider.diagnostic (the code from Amendment 3,
    // docs/specs/rooms-contract-v1-amendments.md §10; the Unknown status is a C15 decision), closes the claim and pauses a
    // running room; it is never rethrown with the claim left open, never Failed, and its message is never kept.
    static async Task AgentFaults(Action<bool, string> check)
    {
        const string Leak = "launcher said token=" + Secret + " for seat";
        // Runs one dispatch for an agent A that faults. Returns whether the step threw, and the log afterwards.
        async Task<(Harness H, Exception? Thrown, PeerState State, ImmutableArray<PeerEvent> Events, Guid Item)> Fault(
            Func<PeerWork, CancellationToken, Task<PeerOutcome>> reply, Func<Harness, Task>? during = null, CancellationTokenSource? host = null,
            TimeProvider? clock = null)
        {
            var h = new Harness(clock: clock);
            var entered = new TaskCompletionSource();
            h.Agents[A].Reply = (w, ct) => { entered.TrySetResult(); return reply(w, ct); };
            await h.Coordinator.OpenAsync(h.Room, default);
            var step = h.Coordinator.StepAsync(h.Room.RoomId, host?.Token ?? default);
            Exception? thrown = null;
            if (during is not null) { await entered.Task; await during(h); }
            try { await step; } catch (Exception e) { thrown = e; }
            var state = await h.Coordinator.ReadAsync(h.Room.RoomId, default);
            return (h, thrown, state, await h.Events(), state.Items.Single(i => i.Item.To == A && i.Item.Kind == PeerWorkKind.Assessment).Item.ItemId);
        }
        bool SettledOnceUnknown((Harness H, Exception? Thrown, PeerState State, ImmutableArray<PeerEvent> Events, Guid Item) r)
        {
            var settled = r.Events.Where(e => e.Kind == PeerEventKind.Settled && e.ItemId == r.Item).ToList();
            return r.Thrown is null && r.State.OpenClaim is null && settled.Count == 1 &&
                settled[0] is { Status: TurnStatus.Unknown, Reason: PeerReasons.ProviderDiagnostic, Answer: null } &&
                r.State[r.Item] is { State: PeerItemState.Settled, Status: TurnStatus.Unknown, Answer: null, Claims: 1 } && r.State[r.Item].Disagreements.IsEmpty;
        }
        bool PausedUnknown(PeerState s) => s.State == PeerRoomState.Paused && s.StateReason == PeerReasons.TurnUnknown;

        // 1. A ContractException (for example the seat's v1 Validate() refusing a malformed Unknown), thrown synchronously
        // or from the returned task, and any other exception, each settle Unknown / provider.diagnostic and pause.
        foreach (var (row, reply) in new (string, Func<PeerWork, CancellationToken, Task<PeerOutcome>>)[]
        {
            ("a ContractException thrown synchronously", (w, ct) => throw new ContractException(ErrorCode.InvalidInput)),
            ("a ContractException from its task", async (w, ct) => { await Task.Yield(); throw new ContractException(ErrorCode.InvalidInput); }),
            ("an arbitrary exception thrown synchronously", (w, ct) => throw new InvalidOperationException(Leak)),
            ("an arbitrary exception from its task", async (w, ct) => { await Task.Yield(); throw new InvalidOperationException(Leak); }),
            ("its own cancellation, unrelated to any stop", async (w, ct) => { await Task.Yield(); throw new TaskCanceledException(Leak); }),
        })
        {
            var r = await Fault(reply);
            check(SettledOnceUnknown(r) && PausedUnknown(r.State), "peer: an agent that throws " + row + " settles once as Unknown / provider.diagnostic and pauses the room");
            int before = r.Events.Length;
            check(!await r.H.Coordinator.StepAsync(r.H.Room.RoomId, default) && (await r.H.Events()).Length == before,
                "peer: after " + row + " a paused room records nothing more and dispatches nothing");
            if (r.State.State == PeerRoomState.Paused) await r.H.Coordinator.ResumeAsync(r.H.Room.RoomId, default);
            var done = await r.H.Run();
            check(r.H.Calls.Count(c => c.Agent == A) == 1 && done[r.Item].Status == TurnStatus.Unknown &&
                  (await r.H.Events()).Count(e => e.Kind == PeerEventKind.Settled && e.ItemId == r.Item) == 1 &&
                  done.Items.Where(i => i.Item.ItemId != r.Item).All(i => i.Status == TurnStatus.Success),
                "peer: after " + row + " and a resume, the Unknown item is never dispatched again and the rest proceed");
        }

        // 2. Thrown after the operator stopped the turn: still Unknown, never requeued, and the room keeps the operator's
        // state and reason (Amendment 3, §10 point 5).
        foreach (var (kind, expected) in new[] { (PeerEventKind.Paused, PeerRoomState.Paused), (PeerEventKind.Cancelled, PeerRoomState.Cancelled) })
        foreach (var (row, fault) in new (string, Func<Exception>)[] { ("a ContractException", () => new ContractException(ErrorCode.InvalidInput)), ("an arbitrary exception", () => new InvalidOperationException(Leak)) })
        {
            var r = await Fault(async (w, ct) => { try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { } throw fault(); },
                h => kind == PeerEventKind.Paused ? h.Coordinator.PauseAsync(h.Room.RoomId, default) : h.Coordinator.CancelAsync(h.Room.RoomId, default));
            check(SettledOnceUnknown(r) && r.State.State == expected && r.State.StateReason == PeerReasons.Operator &&
                  !r.Events.Any(e => e.Kind == PeerEventKind.Paused && e.Reason == PeerReasons.TurnUnknown),
                "peer: an agent that throws " + row + " after an operator " + (kind == PeerEventKind.Paused ? "pause" : "cancel") + " settles once as Unknown, is not requeued and keeps the operator's state");
        }

        // 3. Thrown during host cancellation: Unknown, not the requeue a confirmed stop gets; the running room pauses.
        foreach (var (row, fault) in new (string, Func<Exception>)[] { ("a ContractException", () => new ContractException(ErrorCode.Unavailable)), ("an arbitrary exception", () => new InvalidOperationException(Leak)) })
        {
            using var host = new CancellationTokenSource();
            var r = await Fault(async (w, ct) => { try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { } throw fault(); },
                _ => host.CancelAsync(), host);
            check(SettledOnceUnknown(r) && PausedUnknown(r.State), "peer: an agent that throws " + row + " during host cancellation settles once as Unknown and pauses the room");
        }

        // Precedence is unchanged: a confirmed stop (the agent observed the host or operator stop) still requeues, and
        // cancellation by the turn deadline is still TimedOut.
        using (var host = new CancellationTokenSource())
        {
            var r = await Fault(async (w, ct) => { await Task.Delay(Timeout.Infinite, ct); return Answer("never"); }, _ => host.CancelAsync(), host);
            check(r.Thrown is null && r.State[r.Item] is { State: PeerItemState.Queued, Claims: 1 } && r.State.OpenClaim is null && r.State.State == PeerRoomState.Running &&
                  r.Events.Single(e => e.Kind == PeerEventKind.Settled && e.ItemId == r.Item) is { Status: TurnStatus.Cancelled, Reason: PeerReasons.Interrupted },
                "peer: an agent that observes the host stop is still requeued");
        }
        var paused = await Fault(async (w, ct) => { await Task.Delay(Timeout.Infinite, ct); return Answer("never"); }, h => h.Coordinator.PauseAsync(h.Room.RoomId, default));
        check(paused.Thrown is null && paused.State[paused.Item].State == PeerItemState.Queued && paused.State.StateReason == PeerReasons.Operator,
            "peer: an agent that observes an operator pause is still requeued");
        var deadline = new SteppedClock();
        var timed = await Fault(async (w, ct) => { await Task.Delay(Timeout.Infinite, ct); return Answer("never"); },
            _ => { deadline.Advance(TimeSpan.FromHours(2)); return Task.CompletedTask; }, clock: deadline);
        check(timed.Thrown is null && timed.State[timed.Item] is { State: PeerItemState.Settled, Status: TurnStatus.TimedOut, Claims: 1 } && timed.State.OpenClaim is null,
            "peer: an agent cancelled by the turn deadline is still TimedOut");
        // Unknown is never rewritten by the deadline: an agent that faults once the deadline has cancelled it is Unknown.
        var lateFault = new SteppedClock();
        var timedFault = await Fault(async (w, ct) => { try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { } throw new InvalidOperationException(Leak); },
            _ => { lateFault.Advance(TimeSpan.FromHours(2)); return Task.CompletedTask; }, clock: lateFault);
        check(SettledOnceUnknown(timedFault) && PausedUnknown(timedFault.State), "peer: an agent that throws after the deadline cancelled it settles once as Unknown");

        // 4. The exception text, here carrying a credential, never reaches any stored or published field: only fixed codes.
        foreach (var fault in new Func<Exception>[] { () => new InvalidOperationException(Leak), () => new TaskCanceledException(Leak),
            () => new AggregateException(Leak, new InvalidOperationException(Leak)) })
        {
            var r = await Fault((w, ct) => throw fault());
            if (r.State.State == PeerRoomState.Paused) await r.H.Coordinator.ResumeAsync(r.H.Room.RoomId, default);
            var done = await r.H.Run();
            var stored = Persisted(await r.H.Events());
            check(SettledOnceUnknown(r), "peer: an agent exception (" + fault().GetType().Name + ") carrying a credential settles once as Unknown / provider.diagnostic");
            check(!stored.Contains(Secret) && !stored.Contains("launcher said") &&
                  !new[] { A, B, C }.SelectMany(v => done.Notes(v)).Any(n => n.Answer.Contains(Secret) || n.Request.Contains(Secret)) &&
                  !new[] { A, B, C }.SelectMany(v => done.Unresolved(v)).Any(d => d.Disagreement.Contains(Secret)),
                "peer: an agent exception's message (" + fault().GetType().Name + ") is never stored or published");
        }

        // 6. A confirmed stop is identified by the token, not by timing (internal review of #172). An agent's own cancellation
        // (a TaskCanceledException carrying a foreign token, as a provider HTTP timeout does) that escapes after a pause,
        // a host stop or the deadline is an agent fault: one Unknown settlement, never requeued, never run again.
        using var foreign = new CancellationTokenSource();
        foreign.Cancel();
        Func<PeerWork, CancellationToken, Task<PeerOutcome>> ownTimeoutAfterStop = async (w, ct) =>
        {
            try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { }
            throw new TaskCanceledException("http timeout " + Leak, null, foreign.Token);
        };
        async Task NeverAgain((Harness H, Exception? Thrown, PeerState State, ImmutableArray<PeerEvent> Events, Guid Item) r, string row)
        {
            // A second call would answer at once, so a wrongly requeued item shows up as a second call, not a hang.
            r.H.Agents[A].Reply = (w, _) => Task.FromResult(Answer("second run"));
            if (r.State.State == PeerRoomState.Paused) await r.H.Coordinator.ResumeAsync(r.H.Room.RoomId, default);
            await r.H.Run();
            check(r.H.Calls.Count(c => c.Agent == A) == 1 && (await r.H.Events()).Count(e => e.Kind == PeerEventKind.Settled && e.ItemId == r.Item) == 1 &&
                  !Persisted(await r.H.Events()).Contains(Secret), "peer: " + row + ", the item is never dispatched again and nothing of the exception is stored");
        }
        var fp = await Fault(ownTimeoutAfterStop, h => h.Coordinator.PauseAsync(h.Room.RoomId, default));
        check(SettledOnceUnknown(fp) && fp.State.State == PeerRoomState.Paused && fp.State.StateReason == PeerReasons.Operator,
            "peer: an agent's own cancellation (foreign token) after an operator pause settles once as Unknown, not as a confirmed stop");
        await NeverAgain(fp, "after a foreign-token cancellation following a pause");
        using (var host = new CancellationTokenSource())
        {
            var fh = await Fault(ownTimeoutAfterStop, _ => host.CancelAsync(), host);
            check(SettledOnceUnknown(fh) && PausedUnknown(fh.State), "peer: an agent's own cancellation (foreign token) after a host stop settles once as Unknown and pauses the room");
            await NeverAgain(fh, "after a foreign-token cancellation following a host stop");
        }
        var foreignDeadline = new SteppedClock();
        var fd = await Fault(ownTimeoutAfterStop, _ => { foreignDeadline.Advance(TimeSpan.FromHours(2)); return Task.CompletedTask; }, clock: foreignDeadline);
        check(SettledOnceUnknown(fd) && PausedUnknown(fd.State), "peer: an agent's own cancellation (foreign token) after the deadline settles once as Unknown, not TimedOut");
        await NeverAgain(fd, "after a foreign-token cancellation following the deadline");

        // Re-review of 893a078 (N10): a cancellation with no token, or with a token the agent linked itself, is not ours
        // either. Each, after a pause, a host stop or the deadline, settles once as Unknown and is never requeued.
        foreach (var (shape, unwind) in new (string, Func<CancellationToken, Task>)[]
        {
            ("new OperationCanceledException()", _ => throw new OperationCanceledException()),
            ("TaskCanceledException(message)", _ => throw new TaskCanceledException("http timeout " + Leak)),
            ("TaskCompletionSource.SetCanceled()", _ => { var tcs = new TaskCompletionSource(); tcs.SetCanceled(); return tcs.Task; }),
            ("an agent-linked token", ct => { using var own = CancellationTokenSource.CreateLinkedTokenSource(ct); own.Token.ThrowIfCancellationRequested(); return Task.CompletedTask; }),
        })
        foreach (var stopKind in new[] { "pause", "host stop", "deadline" })
        {
            using var host = new CancellationTokenSource();
            var clock = new SteppedClock();
            var r = await Fault(async (w, ct) =>
                {
                    try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { }
                    await unwind(ct);
                    return Answer("never");
                },
                h => stopKind switch
                {
                    "pause" => h.Coordinator.PauseAsync(h.Room.RoomId, default),
                    "host stop" => host.CancelAsync(),
                    _ => Task.Run(() => clock.Advance(TimeSpan.FromHours(2))),
                }, host, clock);
            bool roomOk = stopKind == "pause" ? r.State is { State: PeerRoomState.Paused, StateReason: PeerReasons.Operator } : PausedUnknown(r.State);
            check(SettledOnceUnknown(r) && roomOk, "peer: " + shape + " after a " + stopKind + " settles once as Unknown / provider.diagnostic, not a confirmed stop");
            await NeverAgain(r, shape + " after a " + stopKind);
        }

        // Our token, thrown before we cancelled it, is not a confirmed stop either.
        var early = await Fault(async (w, ct) => { await Task.Yield(); throw new OperationCanceledException(ct); });
        check(SettledOnceUnknown(early) && PausedUnknown(early.State), "peer: an agent that throws a cancellation with our token before any stop settles once as Unknown");

        // A confirmed stop still requeues when the agent wraps nothing: our token's exception escapes after the stop.
        var ours = await Fault(async (w, ct) => { try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { } ct.ThrowIfCancellationRequested(); return Answer("never"); },
            h => h.Coordinator.PauseAsync(h.Room.RoomId, default));
        check(ours.Thrown is null && ours.State[ours.Item] is { State: PeerItemState.Queued, Claims: 1 } &&
              ours.Events.Single(e => e.Kind == PeerEventKind.Settled && e.ItemId == ours.Item) is { Status: TurnStatus.Cancelled, Reason: PeerReasons.Interrupted },
            "peer: an agent that rethrows our own cancellation after a pause is still a confirmed stop and is requeued");

        // Race: the agent's own timeout and an operator pause land together, many times. Whichever wins, the turn settles
        // exactly once as Unknown and the item is never run again.
        int raced = 0, pauseWon = 0, bad = 0;
        for (int run = 0; run < 200; run++)
        {
            var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var r = await Fault(async (w, ct) => { await go.Task; throw new TaskCanceledException("http timeout", null, foreign.Token); },
                async h =>
                {
                    async Task<bool> Pause() { try { await h.Coordinator.PauseAsync(h.Room.RoomId, default); return true; } catch (ContractException e) when (e.Code == ErrorCode.InvalidState) { return false; } }
                    // A third of the runs pause first, a third release first, and a third race both on the thread pool.
                    bool won = (run % 3) switch
                    {
                        0 => await Pause() & go.TrySetResult(),
                        1 => go.TrySetResult() & await Task.Run(Pause),
                        _ => await Task.WhenAll(Task.Run(Pause), Task.Run(() => go.TrySetResult())).ContinueWith(t => t.Result[0]),
                    };
                    if (won) pauseWon++;
                });
            raced++;
            if (r.State.State == PeerRoomState.Paused) await r.H.Coordinator.ResumeAsync(r.H.Room.RoomId, default);
            await r.H.Run();
            var settled = (await r.H.Events()).Where(e => e.Kind == PeerEventKind.Settled && e.ItemId == r.Item).ToList();
            if (!SettledOnceUnknown(r) || settled.Count != 1 || r.H.Calls.Count(c => c.Agent == A) != 1) bad++;
        }
        Console.WriteLine("INFO peer race: the operator pause won " + pauseWon + " of " + raced + " runs");
        check(raced == 200 && bad == 0, "peer: an agent's own cancellation racing an operator pause (200 runs) always settles exactly once as Unknown and is never run again");

        // The outer handler (dispatch policy and screen) uses the same token test: a policy that faults with a foreign
        // cancellation while a pause is pending is not a confirmed stop. The turn fails without calling the agent, settles
        // once as Cancelled (interrupted late, nothing kept) and is never requeued.
        var pf = new Harness();
        pf.Policy.OnDispatch = agent =>
        {
            if (agent != A) return;
            pf.Coordinator.PauseAsync(pf.Room.RoomId, default).GetAwaiter().GetResult();
            throw new OperationCanceledException("policy timeout", foreign.Token);
        };
        await pf.Coordinator.OpenAsync(pf.Room, default);
        await pf.Coordinator.StepAsync(pf.Room.RoomId, default);
        pf.Policy.OnDispatch = null;
        var pfState = await pf.Coordinator.ReadAsync(pf.Room.RoomId, default);
        var pfItem = pfState.Items.Single(i => i.Item.To == A).Item.ItemId;
        check(pfState.OpenClaim is null && pfState[pfItem] is { State: PeerItemState.Settled, Status: TurnStatus.Cancelled, Answer: null, Claims: 1 } &&
              (await pf.Events()).Single(e => e.Kind == PeerEventKind.Settled && e.ItemId == pfItem).Reason == PeerReasons.InterruptedLate &&
              pf.Agents[A].Seen.Count == 0 && pfState.StateReason == PeerReasons.Operator,
            "peer: a dispatch-policy fault with a foreign cancellation during a pause is not a confirmed stop and is not requeued");
        await pf.Coordinator.ResumeAsync(pf.Room.RoomId, default);
        await pf.Run();
        check(pf.Agents[A].Seen.Count == 0 && (await pf.Events()).Count(e => e.Kind == PeerEventKind.Settled && e.ItemId == pfItem) == 1,
            "peer: after resume that item is never dispatched");

        // Codex review of ff11c1e: an agent's cancellation callback that throws must not replace the outcome. The callback
        // faults the agent's task and then throws during its own cleanup, when the deadline, a pause or a host stop cancels
        // the token. The turn still settles once as Unknown / provider.diagnostic before any recovery, the stop's caller
        // (the coordinator's own pause) is not failed by it, and a later step cannot replay the claim.
        foreach (var stopKind in new[] { "deadline", "pause", "host stop" })
        {
            using var host = new CancellationTokenSource();
            var clock = new SteppedClock();
            Exception? stopThrew = null;
            var r = await Fault((w, ct) =>
                {
                    var tcs = new TaskCompletionSource<PeerOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
                    ct.Register(() => { tcs.TrySetException(new InvalidOperationException(Leak)); throw new InvalidOperationException("cleanup " + Leak); });
                    return tcs.Task;
                },
                async h =>
                {
                    try
                    {
                        if (stopKind == "deadline") await Task.Run(() => clock.Advance(TimeSpan.FromHours(2)));
                        else if (stopKind == "pause") await h.Coordinator.PauseAsync(h.Room.RoomId, default);
                        else await host.CancelAsync();
                    }
                    catch (Exception e) { stopThrew = e; }
                }, host, clock);
            // The log as it stands before any further step: exactly one settlement, and no open claim left for recovery.
            var before = r.Events;
            bool roomOk = stopKind == "pause" ? r.State is { State: PeerRoomState.Paused, StateReason: PeerReasons.Operator } : PausedUnknown(r.State);
            check(SettledOnceUnknown(r) && roomOk && !Persisted(before).Contains(Secret) && !Persisted(before).Contains("cleanup"),
                "peer: an agent cancellation callback that throws on the " + stopKind + " still settles the turn once as Unknown / provider.diagnostic");
            // Host cancellation is the caller's own source: its callbacks' exceptions are the caller's to see.
            check(stopKind == "host stop" || stopThrew is null, "peer: an agent cancellation callback that throws does not fail the coordinator's " + stopKind);
            r.H.Coordinator = r.H.NewCoordinator();
            await r.H.Coordinator.StepAsync(r.H.Room.RoomId, default);
            var after = await r.H.Events();
            check(after.Length == before.Length && r.H.Calls.Count(c => c.Agent == A) == 1 && !after.Any(e => e.Reason == PeerReasons.RecoveredUnknown),
                "peer: after a throwing cancellation callback on the " + stopKind + ", a later step records nothing and cannot replay the claim");
        }

        // 7. A ContractException raised by the coordinator itself (here an unavailable credential screen after a Success) is
        // not an agent outcome: it is rethrown with the claim open, and the next step recovers it once as Unknown.
        var screen = new Harness();
        screen.Script(A, w => Answer("answer with " + ScreenDown));
        await screen.Coordinator.OpenAsync(screen.Room, default);
        Exception? screenThrown = null;
        try { await screen.Coordinator.StepAsync(screen.Room.RoomId, default); } catch (Exception e) { screenThrown = e; }
        var screenState = await screen.Coordinator.ReadAsync(screen.Room.RoomId, default);
        var screenItem = screenState.Items.Single(i => i.Item.To == A).Item.ItemId;
        check(screenThrown is ContractException { Code: ErrorCode.Unavailable } && screenState.OpenClaim == screenItem &&
              !(await screen.Events()).Any(e => e.Kind == PeerEventKind.Settled),
            "peer: a coordinator-side ContractException (credential screen down) is rethrown and leaves the claim open");
        await screen.Coordinator.StepAsync(screen.Room.RoomId, default);
        screenState = await screen.Coordinator.ReadAsync(screen.Room.RoomId, default);
        check(screenState.OpenClaim is null && screenState[screenItem] is { Status: TurnStatus.Unknown, Answer: null } &&
              (await screen.Events()).Single(e => e.Kind == PeerEventKind.Settled).Reason == PeerReasons.RecoveredUnknown &&
              PausedUnknown(screenState) && screen.Calls.Count == 1 && !Persisted(await screen.Events()).Contains(ScreenDown),
            "peer: the next step recovers that claim once as Unknown, with no second agent call and nothing of the answer stored");

        // 5. An out-of-memory condition is not an agent outcome: it propagates, and the claim it leaves is recovered once as
        // engine.recoveredUnknown with no further adapter call.
        var oom = await Fault((w, ct) => throw new OutOfMemoryException());
        check(oom.Thrown is OutOfMemoryException && oom.State.OpenClaim == oom.Item, "peer: an out-of-memory fault propagates and leaves the claim for recovery");
        oom.H.Coordinator = oom.H.NewCoordinator();
        await oom.H.Coordinator.StepAsync(oom.H.Room.RoomId, default);
        var recovered = await oom.H.Coordinator.ReadAsync(oom.H.Room.RoomId, default);
        check(recovered.OpenClaim is null && (await oom.H.Events()).Single(e => e.Kind == PeerEventKind.Settled && e.ItemId == oom.Item).Reason == PeerReasons.RecoveredUnknown &&
              oom.H.Calls.Count == 1, "peer: that claim is recovered once as Unknown without calling the agent again");
    }

    // Codex's review of aeaacb8 on #137: each case reproduced and pinned.
    static async Task ReviewFindings(Action<bool, string> check)
    {
        // 1a. An adapter diagnostic cannot act as coordinator control.
        var d = new Harness();
        int dCalls = 0;
        d.Script(A, w => { dCalls++; return Answer("A", default, Ask("q", B)) with { Diagnostic = PeerReasons.Interrupted }; });
        await d.Coordinator.OpenAsync(d.Room, default);
        var ds = await d.Run();
        var dItem = ds.Items.Single(i => i.Item.To == A && i.Item.Kind == PeerWorkKind.Assessment);
        check(dCalls == 1 && dItem.State == PeerItemState.Settled && dItem.Status == TurnStatus.Success && dItem.Answer == "A" &&
              ds.Items.Count(i => i.Item.Kind == PeerWorkKind.Question) == 1, "peer: an adapter's 'interrupted' diagnostic neither requeues nor discards completed work");
        check((await d.Events()).Single(e => e.Kind == PeerEventKind.Settled && e.ItemId == dItem.Item.ItemId).Reason == PeerReasons.ProviderDiagnostic,
            "peer: a coordinator-reserved diagnostic from an adapter is recorded as provider.diagnostic");

        // 1b. A credential in a diagnostic never reaches the log; 1c. approved Unknown evidence survives.
        var e = new Harness();
        e.Script(A, w => new(TurnStatus.Failed, null, [], [], "provider." + Secret));
        e.Agents[B].Reply = (w, _) => Task.FromResult(new PeerOutcome(TurnStatus.Failed, null, [], [], "not a code " + Secret));
        e.Agents[C].Reply = (w, _) => Task.FromResult(new PeerOutcome(TurnStatus.Unknown, null, [], [], "runtime.cleanup_unverified"));
        await e.Coordinator.OpenAsync(e.Room, default);
        await e.Run();
        var events = await e.Events();
        var failed = events.Where(x => x.Kind == PeerEventKind.Settled && x.Status == TurnStatus.Failed).ToList();
        check(failed.Count == 2 && failed.All(x => x.Reason == PeerReasons.ProviderDiagnostic) && !events.Any(x => (x.Reason ?? "").Contains(Secret)),
            "peer: a credential-bearing or malformed diagnostic is replaced, never stored");
        check(events.Where(x => x.Kind == PeerEventKind.Settled).Select(x => x.Reason).Contains("runtime.cleanup_unverified"),
            "peer: an explicit Unknown keeps its screened diagnostic (Amendment 3)");

        // 2. A question or review inside delegated work keeps the chain and the ceiling.
        foreach (var viaReview in new[] { false, true })
        {
            var m = new Harness();
            m.Script(A, w => w.Item.Kind == PeerWorkKind.Assessment ? Answer("A", default, Delegate(B, "read for me", "tools.read")) : Answer("a"));
            m.Script(B, w => w.Item.Kind == PeerWorkKind.Delegation
                ? Answer("B", default, viaReview ? Review("opinion?", true, C) : new PeerIntent(IntentKind.Ask, [C], "opinion?", true)) : Answer("b"));
            m.Script(C, w => w.Item.Kind is PeerWorkKind.Question or PeerWorkKind.ReviewRequest ? Answer("C", default, Delegate(A, "write it", "tools.write")) : Answer("c"));
            m.Policy.Grants[C] = ["tools.read", "tools.write"];
            await m.Coordinator.OpenAsync(m.Room, default);
            var ms = await m.Run();
            var probe = m.Policy.Dispatches.Single(x => x.Agent == C && x.Item.Kind != PeerWorkKind.Assessment);
            check(probe.Effective.SequenceEqual(["tools.read"]) && probe.Item.Chain.SequenceEqual([A, B]),
                "peer: work requested inside a delegation (" + (viaReview ? "review" : "question") + ") inherits its chain and ceiling");
            check(ms.Items.Count(i => i.Item.Kind == PeerWorkKind.Delegation) == 1 && ms.SuppressionReasons.Any(r => r is PeerReasons.DelegationEscalation or PeerReasons.DelegationCycle) &&
                  !m.Policy.Dispatches.Any(x => x.Effective.Contains("tools.write") && x.Item.Kind == PeerWorkKind.Delegation),
                "peer: a descendant cannot delegate write back up a read-only path (" + (viaReview ? "review" : "question") + ")");
        }

        // 3a. Pause then resume before a non-cooperative agent returns: its late success keeps its answer, queues nothing, never reruns.
        var p = new Harness();
        var inside = new TaskCompletionSource(); var go = new TaskCompletionSource();
        int pCalls = 0;
        p.Agents[A].Reply = async (w, _) => { if (pCalls++ == 0) { inside.TrySetResult(); await go.Task; } return Answer("A late", default, Ask("stale", B)); };
        await p.Coordinator.OpenAsync(p.Room, default);
        var step = p.Coordinator.StepAsync(p.Room.RoomId, default);
        await inside.Task;
        await p.Coordinator.PauseAsync(p.Room.RoomId, default);
        await p.Coordinator.ResumeAsync(p.Room.RoomId, default);
        go.SetResult(); await step;
        var ps = await p.Run();
        var pItem = ps.Items.Single(i => i.Item.To == A && i.Item.Kind == PeerWorkKind.Assessment);
        check(pCalls == 1 && pItem.Claims == 1 && pItem.State == PeerItemState.Settled && pItem.Status == TurnStatus.Cancelled && pItem.Answer is null &&
              !ps.Items.Any(i => i.Item.Kind == PeerWorkKind.Question) && ps.SuppressionReasons.Contains(PeerReasons.InterruptedLate),
            "peer: a claim interrupted by pause/resume settles once as Cancelled, is not rerun and its stale intents are dropped");
        check(!ps.Notes(B).Any(n => n.Answer.Contains("A late")) && !ps.Notes(C).Any(n => n.Answer.Contains("A late")),
            "peer: another seat never reads the late answer of a claim interrupted by pause/resume");

        // 3b. Still paused when the agent reports success: kept once, not rerun on resume.
        var q = new Harness();
        var qIn = new TaskCompletionSource(); var qGo = new TaskCompletionSource();
        int qCalls = 0;
        q.Agents[A].Reply = async (w, _) => { qCalls++; qIn.TrySetResult(); await qGo.Task; return Answer("A done", default, Ask("stale", B)); };
        await q.Coordinator.OpenAsync(q.Room, default);
        var qStep = q.Coordinator.StepAsync(q.Room.RoomId, default);
        await qIn.Task;
        await q.Coordinator.PauseAsync(q.Room.RoomId, default);
        qGo.SetResult(); await qStep;
        await q.Coordinator.ResumeAsync(q.Room.RoomId, default);
        var qs = await q.Run();
        var qItem = qs.Items.Single(i => i.Item.To == A && i.Item.Kind == PeerWorkKind.Assessment);
        check(qCalls == 1 && qItem.Status == TurnStatus.Cancelled && qItem.Answer is null && qItem.Claims == 1 &&
              !qs.Items.Any(i => i.Item.Kind == PeerWorkKind.Question) && !qs.Notes(B).Any(n => n.Answer.Contains("A done")),
            "peer: a success reported while paused settles once as Cancelled, is never run again and is not published");

        // 2b. Host stop with a slow return: the adapter returns success after the host token fired.
        var hs = new Harness();
        var hsIn = new TaskCompletionSource(); var hsGo = new TaskCompletionSource();
        int hsCalls = 0;
        hs.Agents[A].Reply = async (w, _) => { hsCalls++; hsIn.TrySetResult(); await hsGo.Task; return Answer("A after host stop", default, Ask("more", B)); };
        await hs.Coordinator.OpenAsync(hs.Room, default);
        using var hostToken = new CancellationTokenSource();
        var hsStep = hs.Coordinator.StepAsync(hs.Room.RoomId, hostToken.Token);
        await hsIn.Task;
        await hostToken.CancelAsync();
        hsGo.SetResult(); await hsStep;
        var hss = await hs.Coordinator.ReadAsync(hs.Room.RoomId, default);
        var hsItem = hss.Items.Single(i => i.Item.To == A);
        check(hsItem.Status == TurnStatus.Cancelled && hsItem.Answer is null && !hss.Items.Any(i => i.Item.Kind == PeerWorkKind.Question) &&
              !hss.Notes(B).Any(n => n.Answer.Contains("after host stop")) && hss.State == PeerRoomState.Running,
            "peer: a late success after a host stop is not published and creates no work");
        await hs.Run();
        check(hsCalls == 1, "peer: the late host-stopped claim is not run again");

        // Review of 86a17a9 (1): a host stop that lands during the settlement's own log read still withholds a known result.
        var sr = new Harness();
        using var srHost = new CancellationTokenSource();
        sr.Agents[A].Reply = (w, _) =>
        {
            sr.Log.DuringNextRead = () => srHost.CancelAsync();
            return Task.FromResult(Answer("A in the settlement window", ["A dissents"], Ask("follow-up", B)));
        };
        await sr.Coordinator.OpenAsync(sr.Room, default);
        await sr.Coordinator.StepAsync(sr.Room.RoomId, srHost.Token);
        var srs = await sr.Coordinator.ReadAsync(sr.Room.RoomId, default);
        var srItem = srs.Items.Single(i => i.Item.To == A);
        check(srItem.Status == TurnStatus.Cancelled && srItem.Answer is null && srItem.Disagreements.IsEmpty && srItem.Claims == 1 &&
              !srs.Items.Any(i => i.Item.Kind == PeerWorkKind.Question) && !srs.Notes(B).Any(n => n.Answer.Contains("settlement window")),
            "peer: a host stop during the settlement read cancels the known result once, with no answer, dissent or child");

        // Review of 86a17a9 (3): a malformed Unknown keeps no provider evidence; a well-formed one keeps its screened code.
        var mu = new Harness();
        mu.Agents[A].Reply = (w, _) => Task.FromResult(new PeerOutcome(TurnStatus.Unknown, null, [], [], "runtime.cleanup_unverified"));
        mu.Agents[B].Reply = (w, _) => Task.FromResult(new PeerOutcome(TurnStatus.Unknown, "illegal answer", ["illegal dissent"], [Ask("illegal", C)], "runtime.cleanup_unverified"));
        await mu.Coordinator.OpenAsync(mu.Room, default);
        await mu.Coordinator.StepAsync(mu.Room.RoomId, default);
        await mu.Coordinator.ResumeAsync(mu.Room.RoomId, default);
        await mu.Coordinator.StepAsync(mu.Room.RoomId, default);
        var muEvents = await mu.Events();
        var mus = await mu.Coordinator.ReadAsync(mu.Room.RoomId, default);
        Guid aId = mus.Items.Single(i => i.Item.To == A).Item.ItemId, bId = mus.Items.Single(i => i.Item.To == B).Item.ItemId;
        var settledA = muEvents.Single(e => e.Kind == PeerEventKind.Settled && e.ItemId == aId);
        var settledB = muEvents.Single(e => e.Kind == PeerEventKind.Settled && e.ItemId == bId);
        check(settledA is { Status: TurnStatus.Unknown, Reason: "runtime.cleanup_unverified" } && settledB is { Status: TurnStatus.Unknown, Reason: PeerReasons.ProviderDiagnostic, Answer: null } &&
              mus.State == PeerRoomState.Paused && !mus.Items.Any(i => i.Item.Kind == PeerWorkKind.Question) && mus[settledB.ItemId!.Value].Disagreements.IsEmpty,
            "peer: side by side, a well-formed Unknown keeps its screened diagnostic and a malformed one records provider.diagnostic; both stay Unknown and pause");

        // Review of 6113cc6: an Unknown envelope is held to the common outcome rule before its diagnostic is kept, so an
        // uninitialised dissent or intent array is malformed, not merely empty.
        foreach (var (row, dissent, intents, expected) in new (string, ImmutableArray<string>, ImmutableArray<PeerIntent>, string)[]
        {
            ("initialised dissent and intents", [], [], "runtime.cleanup_unverified"),
            ("uninitialised dissent", default, [], PeerReasons.ProviderDiagnostic),
            ("uninitialised intents", [], default, PeerReasons.ProviderDiagnostic),
        })
        {
            var ur = new Harness();
            foreach (var seat in ur.Agents.Values)
                seat.Reply = (w, _) => Task.FromResult(new PeerOutcome(TurnStatus.Unknown, null, dissent, intents, "runtime.cleanup_unverified"));
            await ur.Coordinator.OpenAsync(ur.Room, default);
            await ur.Coordinator.StepAsync(ur.Room.RoomId, default);
            var urSettled = (await ur.Events()).Where(e => e.Kind == PeerEventKind.Settled).ToList();
            var urs = await ur.Coordinator.ReadAsync(ur.Room.RoomId, default);
            check(urSettled.Count == 1 && urSettled[0] is { Status: TurnStatus.Unknown, Answer: null } && urSettled[0].Reason == expected &&
                  urs.State == PeerRoomState.Paused && urs.StateReason == PeerReasons.TurnUnknown && urs.Items.Count(i => i.Item.Kind == PeerWorkKind.Question) == 0,
                "peer: an Unknown with " + row + " stays Unknown, pauses and records " + expected);
        }

        // Review of 86a17a9 (2): a deadline beyond one timer's range is re-armed, not cut short.
        var sc = new SteppedClock();
        var lr = new Harness(new(24, 3, 4, 4, DateTimeOffset.UnixEpoch.AddDays(50)), clock: sc);
        var lrIn = new TaskCompletionSource();
        bool lrCancelled = false;
        lr.Agents[A].Reply = async (w, ct) =>
        {
            lrIn.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { lrCancelled = true; throw; }
            return Answer("never");
        };
        await lr.Coordinator.OpenAsync(lr.Room, default);
        var lrStep = lr.Coordinator.StepAsync(lr.Room.RoomId, default);
        await lrIn.Task;
        sc.Advance(TimeSpan.FromDays(24.9));
        await Task.Delay(50);
        check(!lrCancelled && !lrStep.IsCompleted, "peer: the first timer interval passing does not end a turn whose deadline is still ahead");
        sc.Advance(TimeSpan.FromDays(24.9));
        await Task.Delay(50);
        check(!lrCancelled && !lrStep.IsCompleted, "peer: neither does the second, 0.2 days before the deadline");
        sc.Advance(TimeSpan.FromDays(0.3));
        await lrStep;
        var lrs = await lr.Coordinator.ReadAsync(lr.Room.RoomId, default);
        check(lrCancelled && lrs.Items.Single(i => i.Item.To == A).Status == TurnStatus.TimedOut, "peer: the turn times out at the true deadline");

        // 3. A far deadline is accepted without a false orphan.
        var far = new Harness(new(24, 3, 4, 4, DateTimeOffset.UnixEpoch.AddDays(50)));
        await far.Coordinator.OpenAsync(far.Room, default);
        check(await far.Coordinator.StepAsync(far.Room.RoomId, default) && far.Calls.Count == 1, "peer: a deadline beyond the timer range still dispatches the turn");
        var farState = await far.Run();
        check(farState.Items.All(i => i.Status == TurnStatus.Success) && farState.OpenClaim is null && !farState.Items.Any(i => i.Status == TurnStatus.Unknown),
            "peer: a far deadline never produces an orphan or an Unknown incident");

        // 4. A crash after a terminal cancel (or while paused) still recovers the orphan exactly once, with no adapter call.
        foreach (var terminal in new[] { PeerEventKind.Cancelled, PeerEventKind.Paused })
        {
            var r = new Harness();
            await r.Coordinator.OpenAsync(r.Room, default);
            var first = (await r.Events()).First(x => x.Kind == PeerEventKind.Enqueued).Item!;
            r.Log.Raw(r.Room.RoomId, new(0, PeerEventKind.Claimed, r.Clock.GetUtcNow(), ItemId: first.ItemId, ClaimToken: Guid.NewGuid()));
            r.Log.Raw(r.Room.RoomId, new(0, terminal, r.Clock.GetUtcNow(), Reason: PeerReasons.Operator));
            r.Coordinator = r.NewCoordinator();
            await r.Coordinator.StepAsync(r.Room.RoomId, default);
            var rs = await r.Coordinator.ReadAsync(r.Room.RoomId, default);
            check(rs.OpenClaim is null && rs[first.ItemId].Status == TurnStatus.Unknown && r.Calls.Count == 0 &&
                  rs.State == (terminal == PeerEventKind.Cancelled ? PeerRoomState.Cancelled : PeerRoomState.Paused) && rs.StateReason == PeerReasons.Operator,
                "peer: an orphan claim in a " + terminal.ToString().ToLowerInvariant() + " room is recovered as Unknown without changing the room state");
            int before = (await r.Events()).Length;
            await r.Coordinator.StepAsync(r.Room.RoomId, default);
            check((await r.Events()).Length == before, "peer: orphan recovery happens once");
        }

        // 5. The deadline is enforced at settlement too.
        var t = new Harness();
        t.Agents[A].Reply = (w, _) => { t.Clock.Advance(TimeSpan.FromHours(2)); return Task.FromResult(Answer("too late", default, Ask("late q", B))); };
        await t.Coordinator.OpenAsync(t.Room, default);
        await t.Coordinator.StepAsync(t.Room.RoomId, default);
        var ts = await t.Coordinator.ReadAsync(t.Room.RoomId, default);
        var tItem = ts.Items.Single(i => i.Item.To == A);
        check(tItem.Status == TurnStatus.TimedOut && tItem.Answer is null && !ts.Items.Any(i => i.Item.Kind == PeerWorkKind.Question) &&
              ts.Notes(B).IsEmpty, "peer: an answer settled after the deadline is discarded with its intents");
        await t.Run();
        check((await t.Coordinator.ReadAsync(t.Room.RoomId, default)).StateReason == PeerReasons.Deadline, "peer: the room then stops on its deadline");

        // Boundaries: initial assessments must fit the budget; only seats are viewers.
        await Reject(check, ErrorCode.InvalidInput, () => new Harness(new(2, 3, 4, 4, DateTimeOffset.UnixEpoch.AddHours(1))).Coordinator
            .OpenAsync(new Harness(new(2, 3, 4, 4, DateTimeOffset.UnixEpoch.AddHours(1))).Room, default), "peer: a budget smaller than the seat count is refused at open");
        await Reject(check, ErrorCode.Denied, () => Task.Run(() => ts.Notes(Stranger)), "peer: a non-seat cannot read a room's notes");
        await Reject(check, ErrorCode.Denied, () => Task.Run(() => ts.Unresolved(Stranger)), "peer: a non-seat cannot read a room's dissent");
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
        check(bs.Items.Where(i => i.Item.To != C).All(i => i.Status == TurnStatus.Failed) && bs.Items.All(i => i.Answer is null), "peer: malformed outcomes fail closed");
        // An adapter crash has an unknown effect, so it is not Failed: it settles Unknown and pauses the room (see AgentFaults).
        check(bs.Items.Single(i => i.Item.To == C).Status == TurnStatus.Unknown && bs.State == PeerRoomState.Paused && bs.StateReason == PeerReasons.TurnUnknown,
            "peer: an adapter crash fails closed as Unknown and pauses the room");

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
