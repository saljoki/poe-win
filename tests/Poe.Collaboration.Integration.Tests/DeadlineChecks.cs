using Poe.Collaboration.Engine;
using Poe.Collaboration.Store;
using Poe.Contracts;
using Poe.Providers;
using PoeWin;

// Issue #75: a clean host stop between turns, then a restart after the room deadline. Contract rule 2.8 counts
// accumulated Running time from StateChanged timestamps. Amendment 2 point 4 gives hostStopped only to a host token
// signalled while a turn is in flight, so a stop between turns records nothing and the room stays Running.
// Driven through the real RoomService and SqliteRoomStore with a controlled clock. The restart runs startup recovery
// (RecoverIncompleteAsync) and then the scheduler step the pilot pump runs.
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
        // Control: restarting while room time remains dispatches the next turn.
        await StopBetweenTurnsThenRestart(TimeSpan.FromMinutes(10), expired: false);
        // The case under test: the restart comes after the absolute room deadline.
        await StopBetweenTurnsThenRestart(roomTime + TimeSpan.FromMinutes(1), expired: true);
    }

    static async Task StopBetweenTurnsThenRestart(TimeSpan downtime, bool expired)
    {
        string label = expired ? "restart after the room deadline" : "restart within room time";
        var actor = new Caller(Guid.NewGuid());
        // Start at the real time: the synthetic adapter checks a turn's deadline against the wall clock. The test clock
        // only moves forward, so a dispatched turn's deadline is always in the adapter's future.
        var clock = new ControlledTime(DateTimeOffset.UtcNow);
        string data = Integration.PrivateDirectory();
        try
        {
            Guid roomId; long stoppedVersion; int stoppedEvents;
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
                clock.Advance(TimeSpan.FromMinutes(1));
                Check(await engine.StepAsync(actor, roomId, default).WaitAsync(Bound) && first.Sum(s => s.Calls) == 1, $"{label}: the first turn completes before the stop");
                // Clean stop between turns: no turn is in flight, so nothing is recorded and the room stays Running.
                var stopped = await store.GetAsync(roomId, default);
                var events = await Events(store, roomId);
                stoppedVersion = stopped.Version; stoppedEvents = events.Length;
                Check(stopped.State == RoomState.Running && events[^1].Kind == EventKind.TurnCompleted &&
                    !events.Any(e => e.Reason == RoomReasons.HostStopped),
                    $"{label}: a clean stop between turns leaves the room Running with no hostStopped");
            }

            clock.Advance(downtime);
            var second = new List<Counting>();
            using (var reopened = new SqliteRoomStore(data, clock))
            {
                var engine = Engine(reopened, actor, clock, second);
                await reopened.RecoverIncompleteAsync(default); // the pilot pump's startup recovery
                var afterRecovery = await reopened.GetAsync(roomId, default);
                Check(afterRecovery.State == RoomState.Running && afterRecovery.Version == stoppedVersion,
                    $"{label}: startup recovery finds no abandoned claim and leaves the room unchanged");
                bool stepped = await engine.StepAsync(actor, roomId, default).WaitAsync(Bound);
                var room = await reopened.GetAsync(roomId, default);
                var events = await Events(reopened, roomId);
                var added = events[stoppedEvents..];
                if (expired)
                {
                    // Rule 2.8: Running time ran out while the host was down, so the room completes with roomDeadline.
                    Check(room.State == RoomState.Completed && added is [{ Kind: EventKind.StateChanged, State: RoomState.Completed, Reason: RoomReasons.RoomDeadline }],
                        $"{label}: the restart records exactly one Completed/roomDeadline");
                    Check(second.Sum(s => s.Calls) == 0 && !added.Any(e => e.Kind == EventKind.TurnClaimed) &&
                        !events.Any(e => e.Reason is RoomReasons.HostStopped or RoomReasons.RecoveredUnknown) &&
                        !await engine.StepAsync(actor, roomId, default).WaitAsync(Bound) && second.Sum(s => s.Calls) == 0,
                        $"{label}: no further turn is claimed or dispatched, and no hostStopped or recoveredUnknown is written");
                }
                else
                {
                    Check(stepped && room.State == RoomState.Running && second.Sum(s => s.Calls) == 1 &&
                        added.Any(e => e.Kind == EventKind.TurnClaimed) && !added.Any(e => e.Reason == RoomReasons.RoomDeadline),
                        $"{label}: the next turn is dispatched and no deadline is recorded");
                }
            }
        }
        finally { Directory.Delete(data, true); }
    }
}
