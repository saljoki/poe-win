using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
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

    static RoomService Engine(IRoomStore store, Caller actor, TimeProvider clock, List<Counting> seats, Func<IProviderAdapter, IProviderAdapter>? wrap = null)
    {
        var prompt = new RoomPrompt(SecretScan.Matches);
        var pairs = RoomsPilot.SyntheticIds.Select(id =>
        {
            var synthetic = NativeAdapter.CreateSynthetic(id.Agent, id.Provider);
            var seat = new Counting(wrap?.Invoke(synthetic) ?? synthetic); seats.Add(seat);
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
        await StopUnderWriterContention(released: true);
        await StopUnderWriterContention(released: false);
        await StopPastTheShutdownBudget();
    }

    // Records the pump's host-stop events and signals the first retry.
    sealed class StopLog : ILogger<RoomsPilot.PilotPump>
    {
        internal readonly TaskCompletionSource Retried = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Retries, Unclean;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? e, Func<TState, Exception?, string> format)
        {
            if (id.Id == 5103) { Interlocked.Increment(ref Retries); Retried.TrySetResult(); }
            if (id.Id == 5102) Interlocked.Increment(ref Unclean);
        }
    }

    sealed class LifetimeFixture : IHostLifetime
    {
        public Task WaitForStartAsync(CancellationToken ct) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
    }

    // A Running room between turns, ready for a host stop: one turn has completed.
    static async Task<(Guid Room, RoomService Engine)> BetweenTurns(IRoomStore store, Caller actor, TimeProvider clock, List<Counting> seats, Func<IProviderAdapter, IProviderAdapter>? wrap = null)
    {
        var engine = Engine(store, actor, clock, seats, wrap);
        var agents = RoomsPilot.SyntheticIds;
        var draft = await engine.CreateRoomAsync(actor, new(Guid.NewGuid(), null, "Host stop fixture", RoomMode.Roundtable,
            [new(agents[0].Agent, "Author"), new(agents[1].Agent, "Reviewer")], RoomLimits.Pilot, Classification.NonSensitive), default);
        var brief = await engine.PostMessageAsync(actor, draft.RoomId, new(draft.Version, Guid.NewGuid(), [], MessageKind.Question, null, "Assess the plan."), default);
        await engine.CommandAsync(actor, draft.RoomId, RoomAction.Start, new(brief.Version, Guid.NewGuid()), default);
        return (draft.RoomId, engine);
    }

    // Codex review of #85: another SQLite writer holds a write transaction while the host stops. A brief hold is waited out
    // within the shutdown budget and the pause lands. A hold that outlasts the budget makes the stop unsuccessful instead of
    // reporting a clean stop with the room still Running.
    static async Task StopUnderWriterContention(bool released)
    {
        string label = released ? "host stop while another writer briefly holds the database" : "host stop while another writer outlasts the shutdown budget";
        var actor = new Caller(Guid.NewGuid());
        var clock = new ControlledTime(DateTimeOffset.UtcNow);
        string data = Integration.PrivateDirectory();
        try
        {
            Guid roomId; long version;
            using (var store = new SqliteRoomStore(data, clock))
            {
                var (room, engine) = await BetweenTurns(store, actor, clock, []);
                Check(await engine.StepAsync(actor, room, default).WaitAsync(Bound), $"{label}: the first turn completes before the stop");
                roomId = room; version = (await store.GetAsync(room, default)).Version;
                var log = new StopLog();
                var pump = new RoomsPilot.PilotPump(store, engine, actor, log);
                using var holder = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(data, "rooms.sqlite"), Pooling = false }.ToString());
                holder.Open();
                using var hold = holder.BeginTransaction(deferred: false);
                // The store waits up to 5 s for a busy database on each attempt.
                using var budget = new CancellationTokenSource(released ? TimeSpan.FromSeconds(60) : TimeSpan.FromSeconds(2));
                var stopping = pump.StopAsync(budget.Token);
                if (released)
                {
                    await log.Retried.Task.WaitAsync(TimeSpan.FromSeconds(30));
                    hold.Rollback();
                    await stopping.WaitAsync(TimeSpan.FromSeconds(30));
                    var after = await store.GetAsync(roomId, default);
                    Check(log.Retries >= 1 && log.Unclean == 0 && after.State == RoomState.Paused &&
                        (await Events(store, roomId))[^1] is { State: RoomState.Paused, Reason: RoomReasons.HostStopped },
                        $"{label}: the pause is retried and lands, and the stop is clean ({log.Retries} retries)");
                    return;
                }
                Exception? stopError = null;
                try { await stopping.WaitAsync(TimeSpan.FromSeconds(30)); } catch (InvalidOperationException e) { stopError = e; }
                hold.Rollback();
                Check(stopError != null && log.Unclean == 1 && log.Retries >= 1, $"{label}: the stop is reported unsuccessful, not clean");
            }
            using (var reopened = new SqliteRoomStore(data, clock))
            {
                var room = await reopened.GetAsync(roomId, default);
                Check(room.State == RoomState.Running && room.Version == version && !(await Events(reopened, roomId)).Any(e => e.Reason == RoomReasons.HostStopped),
                    $"{label}: after reopening, the room is still Running at the same version, as after an unclean exit");
            }
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(data, true); }
    }

    // A seat that is still cleaning up when cancelled: it returns Unknown only once the test releases it.
    sealed class SlowCleanupSeat(IProviderAdapter adapter, TaskCompletionSource<TurnRequest> entered, Task release) : IProviderAdapter
    {
        public Task<AgentRegistration> DiscoverAsync(CancellationToken ct) => adapter.DiscoverAsync(ct);
        public Task<ProviderHealth> HealthAsync(CancellationToken ct) => adapter.HealthAsync(ct);
        public async Task<TurnResult> InvokeAsync(TurnRequest request, CancellationToken ct)
        {
            entered.TrySetResult(request);
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); } catch (OperationCanceledException) { }
            await release;
            return new(TurnStatus.Unknown, null, new(3, 1), "runtime.cleanup_unverified", []);
        }
    }

    // Codex review of #85: the real host stops with a 250 ms budget while a turn is still finishing its cancellation.
    // base.StopAsync gives up at the budget; the host must not report that as a clean stop, and the turn's eventual
    // Unknown must still settle and pause the room with turnUnknown.
    static async Task StopPastTheShutdownBudget()
    {
        const string label = "host stop past the shutdown budget during a turn";
        var actor = new Caller(Guid.NewGuid());
        string data = Integration.PrivateDirectory();
        try
        {
            using var store = new SqliteRoomStore(data);
            var entered = new TaskCompletionSource<TurnRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var (roomId, engine) = await BetweenTurns(store, actor, TimeProvider.System, [], a => new SlowCleanupSeat(a, entered, release.Task));
            var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
            builder.Services.AddSingleton<IHostLifetime, LifetimeFixture>();
            builder.Services.AddSingleton<IRoomStore>(store);
            builder.Services.AddSingleton(actor);
            builder.Services.AddSingleton(engine);
            builder.Services.AddHostedService<RoomsPilot.PilotPump>();
            using var host = builder.Build();
            await host.StartAsync();
            var inFlight = await entered.Task.WaitAsync(Bound);
            Exception? stopError = null;
            using (var budget = new CancellationTokenSource(TimeSpan.FromMilliseconds(250)))
                try { await host.StopAsync(budget.Token).WaitAsync(Bound); } catch (Exception e) when (e is not TimeoutException) { stopError = e; }
            var stopped = await Events(store, roomId);
            Check(stopError != null && stopped[^1] is { Kind: EventKind.TurnClaimed } claimed && claimed.Turn!.TurnId == inFlight.TurnId &&
                (await store.GetAsync(roomId, default)).State == RoomState.Running,
                $"{label}: the host reports an unsuccessful stop while the claim has no durable outcome ({stopError?.GetType().Name})");
            release.SetResult();
            var pump = host.Services.GetServices<IHostedService>().OfType<RoomsPilot.PilotPump>().Single();
            await pump.ExecuteTask!.WaitAsync(Bound);
            var settled = await Events(store, roomId);
            Check(settled[^1] is { Kind: EventKind.StateChanged, State: RoomState.Paused, Reason: RoomReasons.TurnUnknown } &&
                settled[^2].Turn is { Status: TurnStatus.Unknown, DiagnosticCode: "runtime.cleanup_unverified" } unknown &&
                unknown.TurnId == inFlight.TurnId && unknown.Usage == new TokenUsage(3, 1) && settled.All(e => e.Message?.TurnId != inFlight.TurnId),
                $"{label}: the eventual Unknown still settles, keeps its usage and pauses the room with turnUnknown");
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(data, true); }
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
