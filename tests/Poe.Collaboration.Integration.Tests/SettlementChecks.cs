using Microsoft.Extensions.Logging.Abstractions;
using Poe.Collaboration.Engine;
using Poe.Collaboration.Store;
using Poe.Contracts;
using Poe.Providers;
using PoeWin;

// Issue #75: an operator pause or cancel during a turn whose adapter then reports Unknown, driven through the
// real RoomService and the real SqliteRoomStore, then reopened. Expected values come from
// docs/specs/rooms-contract-v1-amendments.md section 10 (Amendment 3) and rules 2.2, 2.6 and 2.7.
internal static class SettlementChecks
{
    // The launchers write this code as a literal (SeatJob, SeatBroker, LinuxTurnLauncher); there is no shared constant.
    const string Cleanup = "runtime.cleanup_unverified";
    static readonly TokenUsage Usage = new(5, 2);
    static readonly TimeSpan Bound = TimeSpan.FromSeconds(15);

    static void Check(bool value, string name)
    {
        if (!value) throw new InvalidOperationException("FAIL " + name);
        Console.WriteLine("PASS " + name);
    }

    // Holds the turn until the test releases it, then reports Unknown with usage, as a launcher that
    // cannot confirm its process tree is gone. Every call is counted so a replay is visible.
    sealed class HeldUnknownSeat(IProviderAdapter adapter) : IProviderAdapter
    {
        internal readonly TaskCompletionSource<TurnRequest> Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Signalled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Calls;
        public Task<AgentRegistration> DiscoverAsync(CancellationToken ct) => adapter.DiscoverAsync(ct);
        public Task<ProviderHealth> HealthAsync(CancellationToken ct) => adapter.HealthAsync(ct);
        public async Task<TurnResult> InvokeAsync(TurnRequest request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            using var signal = ct.Register(() => Signalled.TrySetResult());
            Entered.TrySetResult(request);
            await Release.Task;
            return new(TurnStatus.Unknown, null, Usage, Cleanup, []);
        }
    }

    // After reopen: records every dispatch and answers with the synthetic fixture.
    sealed class Recorder(IProviderAdapter adapter, List<TurnRequest> seen) : IProviderAdapter
    {
        public Task<AgentRegistration> DiscoverAsync(CancellationToken ct) => adapter.DiscoverAsync(ct);
        public Task<ProviderHealth> HealthAsync(CancellationToken ct) => adapter.HealthAsync(ct);
        public Task<TurnResult> InvokeAsync(TurnRequest request, CancellationToken ct)
        {
            lock (seen) seen.Add(request);
            return adapter.InvokeAsync(request, ct);
        }
    }

    static RoomService Engine(IRoomStore store, Caller actor, Func<IProviderAdapter, IProviderAdapter> wrap)
    {
        var prompt = new RoomPrompt(SecretScan.Matches);
        var pairs = RoomsPilot.SyntheticIds.Select(id =>
        {
            var synthetic = NativeAdapter.CreateSynthetic(id.Agent, id.Provider);
            return (synthetic.DiscoverAsync(default).GetAwaiter().GetResult(), wrap(synthetic));
        }).ToArray();
        return new RoomService(store, new RoomsPilot.PilotPolicy(actor), pairs, RoomsPilot.PolicyVersion, c => c == actor, prompt.ContainsCredential);
    }

    static async Task<RoomEvent[]> Events(IRoomStore store, Guid roomId)
    {
        var page = await store.ReadAsync(roomId, 0, RoomApi.MaxPageSize, default);
        if (page.Items.Length >= RoomApi.MaxPageSize) throw new InvalidOperationException("FAIL settlement fixture history exceeds one page");
        return [.. page.Items];
    }

    internal static async Task Run()
    {
        await OperatorStopThenUnknown(RoomAction.Pause);
        await OperatorStopThenUnknown(RoomAction.Cancel);
        await GenuineFailureAndForgedFailure();
    }

    // Reports a genuine provider failure with usage, as an adapter whose turn failed.
    sealed class FailingSeat(IProviderAdapter adapter) : IProviderAdapter
    {
        internal int Calls;
        public Task<AgentRegistration> DiscoverAsync(CancellationToken ct) => adapter.DiscoverAsync(ct);
        public Task<ProviderHealth> HealthAsync(CancellationToken ct) => adapter.HealthAsync(ct);
        public Task<TurnResult> InvokeAsync(TurnRequest request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(new TurnResult(TurnStatus.Failed, null, Usage, "fixture.failed", []));
        }
    }

    // Issue #75: the engine still records a genuine turn failure through SQLite, while an operator-identified append of
    // turnFailed is refused without changing the room (contract 2.2 and 2.3).
    static async Task GenuineFailureAndForgedFailure()
    {
        var actor = new Caller(Guid.NewGuid());
        string data = Integration.PrivateDirectory();
        try
        {
            Guid roomId;
            var seats = new List<FailingSeat>();
            using (var store = new SqliteRoomStore(data))
            {
                var engine = Engine(store, actor, a => { var seat = new FailingSeat(a); seats.Add(seat); return seat; });
                var agents = RoomsPilot.SyntheticIds;
                var draft = await engine.CreateRoomAsync(actor, new(Guid.NewGuid(), null, "Failure fixture", RoomMode.Roundtable,
                    [new(agents[0].Agent, "Author"), new(agents[1].Agent, "Reviewer")], RoomLimits.Pilot, Classification.NonSensitive), default);
                roomId = draft.RoomId;
                var brief = await engine.PostMessageAsync(actor, roomId, new(draft.Version, Guid.NewGuid(), [], MessageKind.Question, null, "Fail the turn."), default);
                await engine.CommandAsync(actor, roomId, RoomAction.Start, new(brief.Version, Guid.NewGuid()), default);
                await engine.StepAsync(actor, roomId, default);
            }
            using (var reopened = new SqliteRoomStore(data))
            {
                var engine = Engine(reopened, actor, a => { var seat = new FailingSeat(a); seats.Add(seat); return seat; });
                var room = await reopened.GetAsync(roomId, default);
                var events = await Events(reopened, roomId);
                var settled = events.Where(e => e.Kind == EventKind.TurnCompleted).ToArray();
                Check(room.State == RoomState.Paused && events[^1] is { Kind: EventKind.StateChanged, State: RoomState.Paused, Reason: RoomReasons.TurnFailed } &&
                    settled.Length == 1 && settled[0].Turn is { Status: TurnStatus.Failed, DiagnosticCode: "fixture.failed" } t && t.Usage == Usage &&
                    !events.Any(e => e.Message?.TurnId == t.TurnId) && seats.Sum(s => s.Calls) == 1,
                    "genuine adapter failure: the engine records turnFailed, the Failed turn and its usage through SQLite after reopen");
                Check(!await engine.StepAsync(actor, roomId, default) && seats.Sum(s => s.Calls) == 1,
                    "genuine adapter failure: the paused room is not dispatched without an operator start");

                // The operator resumes, then tries to write turnFailed directly to the store under its own identity.
                var running = await engine.CommandAsync(actor, roomId, RoomAction.Start, new(room.Version, Guid.NewGuid()), default);
                var before = await Events(reopened, roomId);
                var forged = new MutationIdentity(actor.ActorId, Guid.NewGuid(), "transition", new string('0', 64));
                try
                {
                    await reopened.AppendAsync(roomId, running.Version, forged, [new StateWrite(RoomState.Paused, RoomReasons.TurnFailed)], default);
                    throw new InvalidOperationException("FAIL an operator-identified turnFailed append was accepted");
                }
                catch (ContractException e) when (e.Code == ErrorCode.Denied) { }
                var after = await reopened.GetAsync(roomId, default);
                Check(after.State == RoomState.Running && after.Version == running.Version && (await Events(reopened, roomId)).Length == before.Length,
                    "operator-identified turnFailed is Denied and leaves the room Running at the same version");
                var cancelled = await engine.CommandAsync(actor, roomId, RoomAction.Cancel, new(after.Version, Guid.NewGuid()), default);
                Check(cancelled.State == RoomState.Cancelled, "the room refused a forged turnFailed still obeys the operator");
            }
        }
        finally { Directory.Delete(data, true); }
    }

    static async Task OperatorStopThenUnknown(RoomAction action)
    {
        bool pause = action == RoomAction.Pause;
        string label = pause ? "operator pause" : "operator cancel";
        string operatorReason = pause ? RoomReasons.OperatorPause : RoomReasons.OperatorCancel;
        var operatorState = pause ? RoomState.Paused : RoomState.Cancelled;
        var actor = new Caller(Guid.NewGuid());
        string data = Integration.PrivateDirectory();
        try
        {
            Guid roomId;
            TurnRequest inFlight;
            long settledVersion;
            var seats = new List<HeldUnknownSeat>();
            using (var store = new SqliteRoomStore(data))
            {
                var engine = Engine(store, actor, a => { var seat = new HeldUnknownSeat(a); seats.Add(seat); return seat; });
                var agents = RoomsPilot.SyntheticIds;
                var draft = await engine.CreateRoomAsync(actor, new(Guid.NewGuid(), null, "Settlement fixture", RoomMode.Roundtable,
                    [new(agents[0].Agent, "Author"), new(agents[1].Agent, "Reviewer")], RoomLimits.Pilot, Classification.NonSensitive), default);
                roomId = draft.RoomId;
                var brief = await engine.PostMessageAsync(actor, roomId, new(draft.Version, Guid.NewGuid(), [], MessageKind.Question, null, "Hold the turn."), default);
                await engine.CommandAsync(actor, roomId, RoomAction.Start, new(brief.Version, Guid.NewGuid()), default);

                var step = engine.StepAsync(actor, roomId, default);
                inFlight = await Task.WhenAny(seats.Select(s => s.Entered.Task)).Unwrap().WaitAsync(Bound);
                var seat = seats.Single(s => s.Entered.Task.IsCompleted);
                var current = await store.GetAsync(roomId, default);
                var stopped = await engine.CommandAsync(actor, roomId, action, new(current.Version, Guid.NewGuid()), default);
                var before = await Events(store, roomId);
                // Rule 2.6: the operator's change commits at once, while the claim is still open.
                Check(stopped.State == operatorState && before[^1] is { Kind: EventKind.StateChanged } change && change.Reason == operatorReason &&
                    !before.Any(e => e.Kind == EventKind.TurnCompleted) && !step.IsCompleted,
                    $"{label} mid-turn commits {operatorReason} before the provider call settles");
                await seat.Signalled.Task.WaitAsync(Bound);
                Check(true, $"{label} mid-turn signals cancellation to the provider call");
                seat.Release.SetResult();
                Check(await step.WaitAsync(Bound), $"{label} mid-turn: the held step settles once released");

                var events = await Events(store, roomId);
                var settled = events.Where(e => e.Kind == EventKind.TurnCompleted).ToArray();
                // Amendment 3 point 1 and amended rule 2.6: Unknown is never rewritten to Cancelled.
                Check(settled.Length == 1 && settled[0].Turn is { Status: TurnStatus.Unknown, DiagnosticCode: Cleanup } t &&
                    t.TurnId == inFlight.TurnId && t.Usage == Usage,
                    $"{label} then adapter Unknown stores the turn Unknown with {Cleanup} and its usage through SQLite");
                Check(!events.Any(e => e.Message?.TurnId == inFlight.TurnId), $"{label} then adapter Unknown stores no provider message");
                // Amendment 3 point 5: the operator's state and reason stand; no turnUnknown is appended.
                var lastState = events.Last(e => e.Kind == EventKind.StateChanged);
                Check(events[^1].Kind == EventKind.TurnCompleted && lastState.State == operatorState && lastState.Reason == operatorReason &&
                    !events.Any(e => e.Reason is RoomReasons.TurnUnknown or RoomReasons.RecoveredUnknown),
                    $"{label} then adapter Unknown keeps {operatorReason} and appends no turnUnknown");
                Check(seats.Sum(s => s.Calls) == 1, $"{label} then adapter Unknown called the provider once");
                settledVersion = events[^1].Sequence;
                Check(!await engine.StepAsync(actor, roomId, default) && seats.Sum(s => s.Calls) == 1,
                    $"{label} then adapter Unknown: the same engine does not dispatch again");
            }

            // Reopen the database with a fresh store and engine, and run the production startup path.
            var replays = new List<TurnRequest>();
            using (var reopened = new SqliteRoomStore(data))
            {
                var engine = Engine(reopened, actor, a => new Recorder(a, replays));
                var pump = new RoomsPilot.PilotPump(reopened, engine, actor, NullLogger<RoomsPilot.PilotPump>.Instance);
                await pump.StartAsync(default); // RecoverIncompleteAsync, then the scheduler loop.
                try { Check(!await engine.StepAsync(actor, roomId, default), $"{label} then Unknown: after reopen a step dispatches nothing"); }
                finally { await pump.StopAsync(default); }

                var room = await reopened.GetAsync(roomId, default);
                var events = await Events(reopened, roomId);
                var settled = events.Where(e => e.Kind == EventKind.TurnCompleted).ToArray();
                var lastState = events.Last(e => e.Kind == EventKind.StateChanged);
                Check(room.State == operatorState && room.Version == settledVersion && lastState.Reason == operatorReason &&
                    settled.Length == 1 && settled[0].Turn is { Status: TurnStatus.Unknown, DiagnosticCode: Cleanup } t &&
                    t.TurnId == inFlight.TurnId && t.Usage == Usage && !events.Any(e => e.Message?.TurnId == inFlight.TurnId),
                    $"{label} then Unknown: reopened SQLite keeps the turn Unknown/{Cleanup} with usage, no message, and {operatorReason}");
                Check(!events.Any(e => e.Reason == RoomReasons.RecoveredUnknown || e.Turn?.DiagnosticCode == RoomReasons.RecoveredUnknown) &&
                    events.Count(e => e.Kind == EventKind.TurnClaimed) == 1 && replays.Count == 0,
                    $"{label} then Unknown: startup recovery rewrites nothing and never replays the turn");

                if (pause)
                {
                    // Amendment 3 point 6 and rule 2.7: only an operator Start dispatches the slot again, as a new turn.
                    var resumed = await engine.CommandAsync(actor, roomId, RoomAction.Start, new(room.Version, Guid.NewGuid()), default);
                    Check(resumed.State == RoomState.Running && await engine.StepAsync(actor, roomId, default) && replays.Count == 1 &&
                        replays[0].TurnId != inFlight.TurnId && replays[0].AgentId == inFlight.AgentId &&
                        replays[0].Round == inFlight.Round && replays[0].Purpose == inFlight.Purpose,
                        "operator Start after the reopened Unknown pause dispatches the same slot under a new turn id");
                }
                else
                {
                    // Rule 2.2: Cancelled is terminal.
                    try
                    {
                        await engine.CommandAsync(actor, roomId, RoomAction.Start, new(room.Version, Guid.NewGuid()), default);
                        throw new InvalidOperationException("FAIL a cancelled room with an Unknown turn was started");
                    }
                    catch (ContractException e) when (e.Code == ErrorCode.InvalidState) { }
                    Check(!await engine.StepAsync(actor, roomId, default) && replays.Count == 0 &&
                        (await reopened.GetAsync(roomId, default)).Version == settledVersion,
                        "operator cancel then Unknown: the reopened room stays Cancelled and is never dispatched");
                }
            }
        }
        finally { Directory.Delete(data, true); }
    }
}
