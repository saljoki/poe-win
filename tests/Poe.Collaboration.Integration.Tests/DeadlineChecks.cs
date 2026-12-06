using Microsoft.Extensions.Logging.Abstractions;
using Poe.Collaboration.Engine;
using Poe.Collaboration.Store;
using Poe.Contracts;
using Poe.Providers;
using PoeWin;

// Issue #75 and Amendment 4: a clean host stop between turns, then a restart after the room's budget would have run out.
// The pilot pump's StopAsync records Paused/hostStopped for the Running room, so the downtime uses none of the budget;
// startup resumes nothing and only the operator can start the room again. Driven through the real RoomService,
// SqliteRoomStore and PilotPump with a controlled clock. The pump is never started, so its stop runs only the host-stop
// pause and no scheduler pass races the test; stopping during a turn is covered by the host shutdown check.
internal static class DeadlineChecks
{
    static readonly TimeSpan Bound = TimeSpan.FromSeconds(15);

    static void Check(bool value, string name)
    {
        if (!value) throw new InvalidOperationException("FAIL " + name);
        Console.WriteLine("PASS " + name);
    }

    sealed class ControlledTime(DateTimeOffset start) : TimeProvider
    {
        DateTimeOffset now = start;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan by) => now += by;
    }

    sealed class Counting(IProviderAdapter adapter) : IProviderAdapter
    {
        internal int Calls;
        public Task<AgentRegistration> DiscoverAsync(CancellationToken ct) => adapter.DiscoverAsync(ct);
        public Task<ProviderHealth> HealthAsync(CancellationToken ct) => adapter.HealthAsync(ct);
        public Task<TurnResult> InvokeAsync(TurnRequest request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            return adapter.InvokeAsync(request, ct);
        }
    }

    static RoomService Engine(IRoomStore store, Caller actor, TimeProvider clock, List<Counting> seats)
    {
        var prompt = new RoomPrompt(SecretScan.Matches);
        var pairs = RoomsPilot.SyntheticIds.Select(id =>
        {
            var synthetic = NativeAdapter.CreateSynthetic(id.Agent, id.Provider);
            var seat = new Counting(synthetic); seats.Add(seat);
            return (synthetic.DiscoverAsync(default).GetAwaiter().GetResult(), (IProviderAdapter)seat);
        }).ToArray();
        return new RoomService(store, new RoomsPilot.PilotPolicy(actor), pairs, RoomsPilot.PolicyVersion, c => c == actor, prompt.ContainsCredential, clock);
    }

    static async Task<RoomEvent[]> Events(IRoomStore store, Guid roomId) =>
        [.. (await store.ReadAsync(roomId, 0, RoomApi.MaxPageSize, default)).Items];

    internal static async Task Run()
    {
        var roomTime = TimeSpan.FromSeconds(RoomLimits.Pilot.RoomTimeoutSeconds);
        await StopBetweenTurnsThenRestart(TimeSpan.FromMinutes(10), roomTime);
        await StopBetweenTurnsThenRestart(roomTime + TimeSpan.FromMinutes(1), roomTime);
    }

    static async Task StopBetweenTurnsThenRestart(TimeSpan downtime, TimeSpan roomTime)
    {
        string label = $"host stop between turns, restart after {downtime.TotalMinutes:F0} min";
        var actor = new Caller(Guid.NewGuid());
        // Start at the real time: the synthetic adapter checks a turn's deadline against the wall clock. The test clock
        // only moves forward, so a dispatched turn's deadline is always in the adapter's future.
        var clock = new ControlledTime(DateTimeOffset.UtcNow);
        string data = Integration.PrivateDirectory();
        try
        {
            Guid roomId; int stoppedEvents; long stoppedVersion;
            var ran = TimeSpan.FromMinutes(1);
            var first = new List<Counting>();
            using (var store = new SqliteRoomStore(data, clock))
            {
                var engine = Engine(store, actor, clock, first);
                var agents = RoomsPilot.SyntheticIds;
                var draft = await engine.CreateRoomAsync(actor, new(Guid.NewGuid(), null, "Deadline fixture", RoomMode.Roundtable,
                    [new(agents[0].Agent, "Author"), new(agents[1].Agent, "Reviewer")], RoomLimits.Pilot, Classification.NonSensitive), default);
                roomId = draft.RoomId;
                var brief = await engine.PostMessageAsync(actor, roomId, new(draft.Version, Guid.NewGuid(), [], MessageKind.Question, null, "Assess the plan."), default);
                await engine.CommandAsync(actor, roomId, RoomAction.Start, new(brief.Version, Guid.NewGuid()), default);
                clock.Advance(ran);
                Check(await engine.StepAsync(actor, roomId, default).WaitAsync(Bound) && first.Sum(s => s.Calls) == 1, $"{label}: the first turn completes before the stop");
                int before = (await Events(store, roomId)).Length;
                // Clean stop between turns: the pilot pump's StopAsync pauses the Running room.
                await new RoomsPilot.PilotPump(store, engine, actor, NullLogger<RoomsPilot.PilotPump>.Instance).StopAsync(default).WaitAsync(Bound);
                var stopped = await store.GetAsync(roomId, default);
                var events = await Events(store, roomId);
                stoppedVersion = stopped.Version; stoppedEvents = events.Length;
                Check(stopped.State == RoomState.Paused && events.Length == before + 1 &&
                    events[^1] is { Kind: EventKind.StateChanged, State: RoomState.Paused, Reason: RoomReasons.HostStopped },
                    $"{label}: the pump's clean stop records exactly Paused/hostStopped");
            }

            clock.Advance(downtime);
            var second = new List<Counting>();
            using (var reopened = new SqliteRoomStore(data, clock))
            {
                var engine = Engine(reopened, actor, clock, second);
                await reopened.RecoverIncompleteAsync(default); // the pilot pump's startup recovery
                Check(!await engine.StepAsync(actor, roomId, default).WaitAsync(Bound) && second.Sum(s => s.Calls) == 0 &&
                    await reopened.GetAsync(roomId, default) is { State: RoomState.Paused, Version: var v } && v == stoppedVersion &&
                    (await Events(reopened, roomId)).Length == stoppedEvents,
                    $"{label}: startup recovery and the scheduler resume nothing and record no deadline");

                // Nobody but the operator can resume: not the system actor at the store, not another caller at the engine.
                var system = new MutationIdentity(Message.SystemSenderId, Guid.NewGuid(), "transition", new string('0', 64));
                await Refused(ErrorCode.Denied, () => reopened.AppendAsync(roomId, stoppedVersion, system,
                    [new StateWrite(RoomState.Running, RoomReasons.OperatorStart)], default));
                await Refused(ErrorCode.Unauthorized, () => engine.CommandAsync(new Caller(Guid.NewGuid()), roomId, RoomAction.Start,
                    new(stoppedVersion, Guid.NewGuid()), default));
                Check((await reopened.GetAsync(roomId, default)).Version == stoppedVersion && (await Events(reopened, roomId)).Length == stoppedEvents,
                    $"{label}: the system actor and a non-operator caller cannot resume the room");

                var resumed = await engine.CommandAsync(actor, roomId, RoomAction.Start, new(stoppedVersion, Guid.NewGuid()), default);
                Check(resumed.State == RoomState.Running && await engine.StepAsync(actor, roomId, default).WaitAsync(Bound) && second.Sum(s => s.Calls) == 1,
                    $"{label}: the operator's Start dispatches the next turn, so the downtime used no budget");
                clock.Advance(roomTime - ran - TimeSpan.FromMinutes(1));
                Check(await engine.StepAsync(actor, roomId, default).WaitAsync(Bound) && second.Sum(s => s.Calls) == 2,
                    $"{label}: a turn is still dispatched a minute before the budget left at the stop runs out");
                clock.Advance(TimeSpan.FromMinutes(2));
                Check(!await engine.StepAsync(actor, roomId, default).WaitAsync(Bound) && second.Sum(s => s.Calls) == 2 &&
                    (await Events(reopened, roomId))[^1] is { State: RoomState.Completed, Reason: RoomReasons.RoomDeadline },
                    $"{label}: roomDeadline is recorded once the budget left at the stop has run out");
            }
        }
        finally { Directory.Delete(data, true); }
    }

    static async Task Refused(ErrorCode code, Func<Task> action)
    {
        try { await action(); }
        catch (ContractException e) when (e.Code == code) { return; }
        throw new InvalidOperationException($"FAIL expected {code}");
    }
}
