using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.ExceptionServices;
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
        await StopUnderWriterContention(released: true, readers: true);
        await StopUnderWriterContention(released: false);
        await LateRelease(readers: false);
        await LateRelease(readers: true);
        await SpentBudget();
        await FaultedScheduler();
        await RefusedRoom(busyOnce: false);
        await RefusedRoom(busyOnce: true);
        await RefusedOutcome(RoomAction.Pause);
        await RefusedOutcome(RoomAction.Cancel);
        await FinishedRoom();
        await UnownedClaim();
        await UnownedClaim(RoomAction.Pause);
        await UnownedClaim(RoomAction.Cancel);
        await StopPastTheShutdownBudget();
        await StopPastTheShutdownBudget(refusals: 5);
        await StopPastTheShutdownBudget(refusals: int.MaxValue);
        await StopPastTheShutdownBudget(refusals: 3, pauses: true);
        await DispatchEndsWithTheStop();
        await StopDuringStartup(schedulerStarted: false, completes: false, abandoned: true);
        await StopDuringStartup(schedulerStarted: false, completes: false);
        await StopDuringStartup(schedulerStarted: true, completes: false);
        await StopDuringStartup(schedulerStarted: true, completes: true);
        await StopDuringStartup(schedulerStarted: false, completes: false, early: true);
        await StopRunsOnce(early: false);
        await StopRunsOnce(early: true);
        await StopRunsOnce(early: true, stuck: true);
    }

    // Records a pump's host-stop events and signals the first retry and the reported failure.
    internal sealed class StopLog : ILogger<RoomsPilot.PilotPump>, ILoggerProvider
    {
        internal readonly TaskCompletionSource Retried = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Failed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource PassFailed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Retries, Unclean;
        internal bool RefusePassWarnings;
        public ILogger CreateLogger(string category) => this;
        public void Dispose() { }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? e, Func<TState, Exception?, string> format)
        {
            if (id.Id == 5103) { Interlocked.Increment(ref Retries); Retried.TrySetResult(); }
            if (id.Id == 5102) { Interlocked.Increment(ref Unclean); Failed.TrySetResult(); }
            if (format(state, e).Contains("scheduler pass failed")) PassFailed.TrySetResult();
            if (id.Id == 5101 && RefusePassWarnings) throw new InvalidOperationException("fixed fixture");
        }

        // Well inside the 5 s that the store waits for a busy database, so the caller can still release it in the same attempt.
        internal async Task<bool> ReportedWhileHeld() =>
            await Task.WhenAny(Failed.Task, Task.Delay(TimeSpan.FromSeconds(2.5))) == Failed.Task;
    }

    // Another process holds the database: against writers only, or against readers too. Closing the connection releases it.
    internal static SqliteConnection Hold(string data, bool readers)
    {
        var other = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(data, "rooms.sqlite"), Pooling = false }.ToString());
        other.Open();
        using var hold = other.CreateCommand();
        hold.CommandText = readers ? "PRAGMA locking_mode=EXCLUSIVE; BEGIN EXCLUSIVE;" : "BEGIN IMMEDIATE;";
        hold.ExecuteNonQuery();
        return other;
    }

    // A real store that answers some calls differently. Answer returns null to pass the call on.
    internal class StoreProxy : DispatchProxy
    {
        IRoomStore inner = null!;
        Func<string, object?[], Task?> answer = null!;
        internal static IRoomStore Over(IRoomStore inner, Func<string, object?[], Task?> answer)
        {
            var store = Create<IRoomStore, StoreProxy>();
            ((StoreProxy)(object)store).inner = inner;
            ((StoreProxy)(object)store).answer = answer;
            return store;
        }
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (answer(method!.Name, args!) is { } different) return different;
            try { return method.Invoke(inner, args); }
            catch (TargetInvocationException e) { ExceptionDispatchInfo.Throw(e.InnerException!); throw; }
        }
    }

    // Refuses the outcome of a turn, or the pause that follows it, as a busy database does, this many times.
    static IRoomStore RefusingOutcomes(IRoomStore store, int times, bool pauses = false) => StoreProxy.Over(store, (name, args) =>
        (pauses ? name == nameof(IRoomStore.AppendAsync) && ((ImmutableArray<EventWrite>)args[3]!).Any(e => e is StateWrite { State: RoomState.Paused }) : name == nameof(IRoomStore.CompleteAsync)) &&
            times > 0 && times-- > 0 ? throw new ContractException(ErrorCode.Unavailable) : null);

    // The host waits for its lifetime before it resolves its services.
    sealed class LifetimeFixture(Action? beforeServices = null) : IHostLifetime
    {
        public Task WaitForStartAsync(CancellationToken ct) { beforeServices?.Invoke(); return Task.CompletedTask; }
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
    static async Task StopUnderWriterContention(bool released, bool readers = false)
    {
        string label = !released ? "host stop while another writer outlasts the shutdown budget"
            : $"host stop while another writer briefly {(readers ? "locks" : "holds")} the database";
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
                using var holder = Hold(data, readers);
                // The store waits up to 5 s for a busy database on each attempt.
                using var budget = new CancellationTokenSource(released ? TimeSpan.FromSeconds(60) : TimeSpan.FromSeconds(2));
                var stopping = pump.StopAsync(budget.Token);
                if (released)
                {
                    await Task.WhenAny(log.Retried.Task, stopping).WaitAsync(TimeSpan.FromSeconds(30));
                    holder.Close();
                    Exception? refused = null;
                    try { await stopping.WaitAsync(TimeSpan.FromSeconds(30)); } catch (ContractException e) { refused = e; }
                    var after = await store.GetAsync(roomId, default);
                    Check(refused == null && log.Retries >= 1 && log.Unclean == 0 && after.State == RoomState.Paused &&
                        (await Events(store, roomId))[^1] is { State: RoomState.Paused, Reason: RoomReasons.HostStopped },
                        $"{label}: the pause is retried and lands, and the stop is clean ({log.Retries} retries)");
                    return;
                }
                Exception? stopError = null;
                try { await stopping.WaitAsync(TimeSpan.FromSeconds(30)); } catch (InvalidOperationException e) { stopError = e; }
                holder.Close();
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

    // Codex review of #85: the production host stops with a 250 ms budget while a turn is still finishing its cancellation.
    // As in ServeAsync, the host owns the store and is disposed as soon as RunMonitoredAsync returns. The stop must be
    // reported unsuccessful at the deadline, the store must stay open until the scheduler settles the turn, and the
    // provider's eventual Unknown, its usage and the turnUnknown pause must be durable after the host is disposed.
    // With refusals, the database then refuses the turn's outcome for a while, or for longer than the host waits. With
    // pauses, it takes the outcome and refuses the pause that follows it.
    static async Task StopPastTheShutdownBudget(int refusals = 0, bool pauses = false)
    {
        bool lost = refusals == int.MaxValue;
        string label = "host stop past the shutdown budget during a turn" + (lost ? " whose outcome the database refuses for longer than the host waits" :
            pauses ? " whose pause the database refuses at first" :
            refusals > 0 ? " whose outcome the database refuses at first" : "");
        var actor = new Caller(Guid.NewGuid());
        string data = Integration.PrivateDirectory();
        try
        {
            var entered = new TaskCompletionSource<TurnRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var hosted = new TaskCompletionSource<(IHost Host, Guid Room)>(TaskCreationOptions.RunContinuationsAsynchronously);
            var log = new StopLog();
            async Task<int> Serve()
            {
                var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
                builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromMilliseconds(250));
                builder.Services.AddSingleton<IHostLifetime, LifetimeFixture>();
                builder.Services.AddSingleton(_ => new SqliteRoomStore(data)); // owned and disposed by the host
                builder.Services.AddSingleton(sp => RefusingOutcomes(sp.GetRequiredService<SqliteRoomStore>(), refusals, pauses));
                builder.Services.AddSingleton(actor);
                builder.Services.AddSingleton(sp => Engine(sp.GetRequiredService<IRoomStore>(), actor, TimeProvider.System, [],
                    a => new SlowCleanupSeat(a, entered, release.Task)));
                builder.Services.AddSingleton<ILogger<RoomsPilot.PilotPump>>(log);
                builder.Services.AddSingleton<RoomsPilot.PilotPump>();
                builder.Services.AddHostedService(sp => sp.GetRequiredService<RoomsPilot.PilotPump>());
                using var host = builder.Build();
                var engine = host.Services.GetRequiredService<RoomService>();
                var agents = RoomsPilot.SyntheticIds;
                var draft = await engine.CreateRoomAsync(actor, new(Guid.NewGuid(), null, "Shutdown budget fixture", RoomMode.Roundtable,
                    [new(agents[0].Agent, "Author"), new(agents[1].Agent, "Reviewer")], RoomLimits.Pilot, Classification.NonSensitive), default);
                var brief = await engine.PostMessageAsync(actor, draft.RoomId, new(draft.Version, Guid.NewGuid(), [], MessageKind.Question, null, "Wait for shutdown."), default);
                await engine.CommandAsync(actor, draft.RoomId, RoomAction.Start, new(brief.Version, Guid.NewGuid()), default);
                hosted.SetResult((host, draft.RoomId));
                return await RoomsPilot.RunMonitoredAsync(host, host.Services.GetRequiredService<RoomsPilot.PilotPump>(), lost ? TimeSpan.FromSeconds(2) : null);
            }
            var serving = Serve();
            var (running, roomId) = await hosted.Task.WaitAsync(Bound);
            var inFlight = await entered.Task.WaitAsync(Bound);
            running.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
            await log.Failed.Task.WaitAsync(Bound);
            Check(!serving.IsCompleted && log.Unclean == 1,
                $"{label}: the stop is reported unsuccessful at the deadline, and the host keeps its store while the turn settles");
            release.SetResult();
            Exception? stopError = null;
            try { await serving.WaitAsync(Bound); } catch (InvalidOperationException e) { stopError = e; }
            Check(stopError != null, $"{label}: the service run still ends with the failed stop after the turn settles");
            // The host and its store are disposed now. Reopen and check what survived.
            using var reopened = new SqliteRoomStore(data);
            var settled = await Events(reopened, roomId);
            if (lost)
            {
                Check(settled[^1].Kind == EventKind.TurnClaimed && (await reopened.RecoverIncompleteAsync(default)).SequenceEqual([roomId]),
                    $"{label}: the wait is bounded, and the turn is left to startup recovery");
                return;
            }
            Check(settled[^1] is { Kind: EventKind.StateChanged, State: RoomState.Paused, Reason: RoomReasons.TurnUnknown } &&
                settled[^2].Turn is { Status: TurnStatus.Unknown, DiagnosticCode: "runtime.cleanup_unverified" } unknown &&
                unknown.TurnId == inFlight.TurnId && unknown.Usage == new TokenUsage(3, 1) && settled.All(e => e.Message?.TurnId != inFlight.TurnId) &&
                (await reopened.RecoverIncompleteAsync(default)).IsEmpty,
                $"{label}: after the host is disposed, the Unknown keeps its diagnostic and usage and the room is paused turnUnknown, with nothing left to recover");
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(data, true); }
    }

    // The first attempt is still blocked in the store when the budget runs out, and succeeds soon after.
    static async Task LateRelease(bool readers)
    {
        string label = $"host stop with the database {(readers ? "locked" : "held by another writer")} until just after the budget";
        var actor = new Caller(Guid.NewGuid());
        string data = Integration.PrivateDirectory();
        try
        {
            using var store = new SqliteRoomStore(data);
            var (roomId, engine) = await BetweenTurns(store, actor, TimeProvider.System, []);
            long version = (await store.GetAsync(roomId, default)).Version;
            var log = new StopLog();
            var pump = new RoomsPilot.PilotPump(store, engine, actor, log);
            using var other = Hold(data, readers);
            using var budget = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
            var stopping = Task.Run(() => pump.StopAsync(budget.Token));
            bool reported = await log.ReportedWhileHeld() && !stopping.IsCompleted;
            other.Close();
            Exception? stopError = null;
            try { await stopping.WaitAsync(Bound); } catch (InvalidOperationException e) { stopError = e; }
            var room = await store.GetAsync(roomId, default);
            Check(reported, $"{label}: the failure is reported at the deadline, while the store is still blocked");
            Check(stopError != null && log.Unclean == 1 && log.Retries == 0, $"{label}: the late write does not make the stop clean, and the failure is reported once");
            Check(room.State == RoomState.Paused && room.Version == version + 1 && (await Events(store, roomId))[^1].Reason == RoomReasons.HostStopped,
                $"{label}: the write in progress is not torn, and the pause lands once");
        }
        finally { Directory.Delete(data, true); }
    }

    // Another service used the whole budget first. The store is free, so only the deadline can stop a pause from landing.
    static async Task SpentBudget()
    {
        var actor = new Caller(Guid.NewGuid());
        string data = Integration.PrivateDirectory();
        try
        {
            using var store = new SqliteRoomStore(data);
            var (roomId, engine) = await BetweenTurns(store, actor, TimeProvider.System, []);
            long version = (await store.GetAsync(roomId, default)).Version;
            var log = new StopLog();
            Exception? stopError = null;
            try { await new RoomsPilot.PilotPump(store, engine, actor, log).StopAsync(new CancellationToken(true)).WaitAsync(Bound); }
            catch (InvalidOperationException e) { stopError = e; }
            Check(stopError != null && log.Unclean == 1 && await store.GetAsync(roomId, default) is { State: RoomState.Running } room && room.Version == version,
                "host stop with the budget already spent: it is unsuccessful and starts no pause");
        }
        finally { Directory.Delete(data, true); }
    }

    // A scheduler that failed did not finish. There is no Running room at the stop, so only its own state can say so.
    static async Task FaultedScheduler()
    {
        var actor = new Caller(Guid.NewGuid());
        string data = Integration.PrivateDirectory();
        try
        {
            using var store = new SqliteRoomStore(data);
            var (roomId, engine) = await BetweenTurns(store, actor, TimeProvider.System, []);
            // The store refuses the scheduler's first pass, and the log refuses the pump's warning about it. Both work at the stop.
            var refusing = true;
            var proxy = StoreProxy.Over(store, (name, _) => refusing && name == nameof(IRoomStore.ListAsync) ? throw new ContractException(ErrorCode.Unavailable) : null);
            var log = new StopLog { RefusePassWarnings = true };
            using var pump = new RoomsPilot.PilotPump(proxy, engine, actor, log, store);
            await pump.StartAsync(default);
            await Task.WhenAny(pump.ExecuteTask!).WaitAsync(Bound);
            refusing = false;
            await engine.CommandAsync(actor, roomId, RoomAction.Cancel, new((await store.GetAsync(roomId, default)).Version, Guid.NewGuid()), default);
            Exception? stopError = null;
            try { await pump.StopAsync(default).WaitAsync(Bound); } catch (InvalidOperationException e) { stopError = e; }
            Check(pump.ExecuteTask!.IsFaulted && stopError != null && log is { Unclean: 1, Retries: 0 }, "a scheduler that failed on its own makes the host stop unsuccessful");
        }
        finally { Directory.Delete(data, true); }
    }

    // The first Running room refuses every pause. The second one must be paused all the same, also when it moves on during
    // the first attempt, and the refusal must then end the stop at once.
    static async Task RefusedRoom(bool busyOnce)
    {
        string label = "host stop with one room that refuses its pause" + (busyOnce ? " and another that moves on at first" : "");
        var actor = new Caller(Guid.NewGuid());
        string data = Integration.PrivateDirectory();
        try
        {
            using var store = new SqliteRoomStore(data);
            var (roomId, _) = await BetweenTurns(store, actor, TimeProvider.System, []);
            var refusing = Guid.Parse("00000000-0000-4000-8000-000000000001");
            bool busy = busyOnce;
            Task Moved() { busy = false; throw new ContractException(ErrorCode.StaleVersion); }
            // SQLite allows one Running room, so the refusing one exists only in the inventory.
            async Task<Inventory<Room>> List(Guid? after) => after is null
                ? new([(await store.GetAsync(roomId, default)) with { RoomId = refusing, State = RoomState.Running }, .. (await store.ListAsync(null, RoomApi.MaxPageSize, default)).Items])
                : await store.ListAsync(after, RoomApi.MaxPageSize, default);
            var proxy = StoreProxy.Over(store, (name, args) => name switch
            {
                nameof(IRoomStore.ListAsync) => List((Guid?)args[0]),
                nameof(IRoomStore.GetAsync) when (Guid)args[0]! == refusing => throw new ContractException(ErrorCode.UnsupportedVersion),
                nameof(IRoomStore.AppendAsync) when busy => Moved(),
                _ => null
            });
            var log = new StopLog();
            Exception? stopError = null;
            try { await new RoomsPilot.PilotPump(proxy, Engine(proxy, actor, TimeProvider.System, []), actor, log, store).StopAsync(default).WaitAsync(Bound); }
            catch (InvalidOperationException e) { stopError = e; }
            Check((await store.GetAsync(roomId, default)).State == RoomState.Paused && (await Events(store, roomId))[^1].Reason == RoomReasons.HostStopped, $"{label}: the other room is paused");
            Check(stopError != null && log.Unclean == 1 && log.Retries == (busyOnce ? 2 : 1), $"{label}: the stop is unsuccessful, and ends once only that refusal is left ({log.Retries})");
        }
        finally { Directory.Delete(data, true); }
    }

    // The operator stops a room during its turn, and the store refuses the outcome. Nothing dispatches that room again, so
    // only the host stop can still write it.
    static async Task RefusedOutcome(RoomAction action)
    {
        string label = $"host stop after a refused outcome in a room with an operator {action}";
        var actor = new Caller(Guid.NewGuid());
        string data = Integration.PrivateDirectory();
        try
        {
            using var store = new SqliteRoomStore(data);
            var entered = new TaskCompletionSource<TurnRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            // Two refusals in the turn and two in the first attempt of the stop.
            var proxy = RefusingOutcomes(store, 4);
            var (roomId, engine) = await BetweenTurns(proxy, actor, TimeProvider.System, [], a => new SlowCleanupSeat(a, entered, release.Task));
            var step = engine.StepAsync(actor, roomId, default);
            await entered.Task.WaitAsync(Bound);
            await engine.CommandAsync(actor, roomId, action, new((await store.GetAsync(roomId, default)).Version, Guid.NewGuid()), default);
            release.SetResult();
            ErrorCode? refused = null;
            try { await step.WaitAsync(Bound); } catch (ContractException e) { refused = e.Code; }
            var log = new StopLog();
            await new RoomsPilot.PilotPump(proxy, engine, actor, log, store).StopAsync(default).WaitAsync(Bound);
            var events = await Events(store, roomId);
            Check(refused == ErrorCode.Unavailable && log is { Unclean: 0, Retries: 1 } &&
                events.Single(e => e.Kind == EventKind.TurnCompleted).Turn is { Status: TurnStatus.Unknown, DiagnosticCode: "runtime.cleanup_unverified" } turn && turn.Usage == new TokenUsage(3, 1) &&
                (await store.GetAsync(roomId, default)).State == (action == RoomAction.Pause ? RoomState.Paused : RoomState.Cancelled) &&
                (await store.RecoverIncompleteAsync(default)).IsEmpty, $"{label}: the outcome, its diagnostic and its usage are written, and the stop is clean");
        }
        finally { Directory.Delete(data, true); }
    }

    // The scheduler has run the last turn, and the store refuses the change of state that completes the room, also in the
    // first attempt of the stop. The room is over: the stop completes it, and there is nothing to resume.
    static async Task FinishedRoom()
    {
        const string label = "host stop after the last turn of a room that the store would not complete";
        var actor = new Caller(Guid.NewGuid());
        string data = Integration.PrivateDirectory();
        try
        {
            using var store = new SqliteRoomStore(data);
            bool refusing = true;
            var proxy = StoreProxy.Over(store, (name, args) => refusing && name == nameof(IRoomStore.AppendAsync) &&
                ((ImmutableArray<EventWrite>)args[3]!).Any(e => e is StateWrite { State: RoomState.Paused or RoomState.Completed }) ? throw new ContractException(ErrorCode.Unavailable) : null);
            var (roomId, engine) = await BetweenTurns(proxy, actor, TimeProvider.System, []);
            var log = new StopLog();
            using var pump = new RoomsPilot.PilotPump(proxy, engine, actor, log, store);
            await pump.StartAsync(default);
            await log.PassFailed.Task.WaitAsync(Bound);
            var done = await Events(store, roomId);
            Check(done.Count(e => e.Turn?.Status == TurnStatus.Success) == RoomLimits.Pilot.MaxTurns && (await store.GetAsync(roomId, default)).State == RoomState.Running,
                $"{label}: every turn is written and the room is still Running");
            var stopping = pump.StopAsync(default);
            await Task.WhenAny(log.Retried.Task, stopping).WaitAsync(Bound);
            refusing = false;
            await stopping.WaitAsync(Bound);
            var events = await Events(store, roomId);
            Check(log is { Unclean: 0, Retries: >= 1 } && events.Length == done.Length + 1 && events[^1] is { State: RoomState.Completed, Reason: RoomReasons.SynthesisRecorded },
                $"{label}: the room is Completed/synthesisRecorded, not paused, and the stop is clean ({events[^1].State}/{events[^1].Reason})");
            var seats = new List<Counting>();
            using var next = new RoomsPilot.PilotPump(store, Engine(store, actor, TimeProvider.System, seats), actor, log);
            await next.StartAsync(default);
            await next.StopAsync(default).WaitAsync(Bound);
            Check((await Events(store, roomId)).Length == events.Length && seats.All(s => s.Calls == 0), $"{label}: the next host adds nothing to it");
        }
        finally { Directory.Delete(data, true); }
    }

    // The store took a claim but its answer was lost, so nobody runs that turn. The next startup recovery settles it. Until
    // then the turn has no outcome, and the stop must say so, also when the operator has paused or cancelled the room.
    static async Task UnownedClaim(RoomAction? action = null)
    {
        var actor = new Caller(Guid.NewGuid());
        string data = Integration.PrivateDirectory();
        try
        {
            using var store = new SqliteRoomStore(data);
            var (roomId, _) = await BetweenTurns(store, actor, TimeProvider.System, []);
            var claimed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task<TurnClaim> Lose(object?[] args)
            {
                await store.ClaimAsync((TurnRequest)args[0]!, (long)args[1]!, default);
                claimed.TrySetResult();
                throw new IOException("fixed fixture");
            }
            var proxy = StoreProxy.Over(store, (name, args) => name == nameof(IRoomStore.ClaimAsync) ? Lose(args) : null);
            var log = new StopLog();
            var engine = Engine(proxy, actor, TimeProvider.System, []);
            using var pump = new RoomsPilot.PilotPump(proxy, engine, actor, log, store);
            await pump.StartAsync(default);
            await claimed.Task.WaitAsync(Bound);
            if (action is { } command) await engine.CommandAsync(actor, roomId, command, new((await store.GetAsync(roomId, default)).Version, Guid.NewGuid()), default);
            Exception? stopError = null;
            try { await pump.StopAsync(default).WaitAsync(Bound); } catch (InvalidOperationException e) { stopError = e; }
            var state = action switch { null => RoomState.Running, RoomAction.Pause => RoomState.Paused, _ => RoomState.Cancelled };
            Check(stopError != null && log is { Unclean: 1, Retries: 1 } && (await store.GetAsync(roomId, default)).State == state &&
                (await store.RecoverIncompleteAsync(default)).SequenceEqual([roomId]),
                $"host stop with a claim that nobody runs: the room is still {state}, the stop is unsuccessful at once, and the claim is left to startup recovery");
        }
        finally { Directory.Delete(data, true); }
    }

    // Holds every turn until it is cancelled, and then confirms the stop. onCancel runs first, on the thread that cancels.
    sealed class HeldSeat(IProviderAdapter adapter, TaskCompletionSource<TurnRequest> entered, TaskCompletionSource cancelled, Action? onCancel) : IProviderAdapter
    {
        public Task<AgentRegistration> DiscoverAsync(CancellationToken ct) => adapter.DiscoverAsync(ct);
        public Task<ProviderHealth> HealthAsync(CancellationToken ct) => adapter.HealthAsync(ct);
        public async Task<TurnResult> InvokeAsync(TurnRequest request, CancellationToken ct)
        {
            var held = Task.Delay(Timeout.InfiniteTimeSpan, ct);
            ct.Register(() => onCancel?.Invoke());
            entered.TrySetResult(request);
            try { await held; }
            finally { cancelled.TrySetResult(); }
            throw new InvalidOperationException("Held fixture unexpectedly resumed.");
        }
    }

    // Another hosted service, in place of Kestrel or a channel worker.
    internal sealed class Neighbour(Func<CancellationToken, Task> start, Func<CancellationToken, Task> stop) : IHostedService
    {
        public Task StartAsync(CancellationToken ct) => start(ct);
        public Task StopAsync(CancellationToken ct) => stop(ct);
    }

    // Runs the production host with a Running room and a held turn, then reopens the store that the host owned.
    static async Task<(int? Status, string? Error, Room Room, RoomEvent[] Events, StopLog Log)> ServeWith(Func<IServiceProvider, Neighbour> neighbour,
        bool neighbourFirst, TaskCompletionSource<TurnRequest> entered, TaskCompletionSource cancelled, bool stopInTurn, Action? onCancel = null, bool abandoned = false, bool early = false)
    {
        var actor = new Caller(Guid.NewGuid());
        var log = new StopLog();
        string data = Integration.PrivateDirectory();
        try
        {
            Guid roomId; int? status = null; string? error = null;
            using (var seed = new SqliteRoomStore(data))
            {
                (roomId, var engine) = await BetweenTurns(RefusingOutcomes(seed, int.MaxValue), actor, TimeProvider.System, []);
                // A host that ended here left the claim open.
                if (abandoned) try { await engine.StepAsync(actor, roomId, default); } catch (ContractException e) when (e.Code == ErrorCode.Unavailable) { }
            }
            var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
            builder.Services.AddSingleton<IHostLifetime>(sp => new LifetimeFixture(early ? sp.GetRequiredService<IHostApplicationLifetime>().StopApplication : null));
            builder.Services.AddSingleton<IRoomStore>(_ => new SqliteRoomStore(data));
            builder.Services.AddSingleton(actor);
            builder.Services.AddSingleton(sp => Engine(sp.GetRequiredService<IRoomStore>(), actor, TimeProvider.System, [], a => new HeldSeat(a, entered, cancelled, onCancel)));
            builder.Services.AddSingleton<ILogger<RoomsPilot.PilotPump>>(log);
            builder.Services.AddSingleton<RoomsPilot.PilotPump>();
            if (neighbourFirst) builder.Services.AddSingleton<IHostedService>(neighbour);
            builder.Services.AddHostedService(sp => sp.GetRequiredService<RoomsPilot.PilotPump>());
            if (!neighbourFirst) builder.Services.AddSingleton<IHostedService>(neighbour);
            using (var host = builder.Build())
            {
                var running = RoomsPilot.RunMonitoredAsync(host, host.Services.GetRequiredService<RoomsPilot.PilotPump>());
                if (stopInTurn)
                {
                    await entered.Task.WaitAsync(Bound);
                    host.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
                }
                try { status = await running.WaitAsync(Bound * 3); }
                catch (Exception e) when (e is InvalidOperationException or OperationCanceledException) { error = e.GetType().Name; }
            }
            using var reopened = new SqliteRoomStore(data);
            return (status, error, await reopened.GetAsync(roomId, default), await Events(reopened, roomId), log);
        }
        finally { Directory.Delete(data, true); }
    }

    // Kestrel stops before the pump and can wait for an open connection. That must not keep turns running.
    static async Task DispatchEndsWithTheStop()
    {
        const string label = "host stop while another service is still stopping";
        var entered = new TaskCompletionSource<TurnRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool first = false, reached = false;
        // The seat's own cancellation callback blocks until the other service is asked to stop.
        var (status, error, room, events, log) = await ServeWith(_ => new(_ => Task.CompletedTask, async _ =>
        {
            stopping.SetResult();
            first = await Task.WhenAny(cancelled.Task, Task.Delay(Bound)) == cancelled.Task;
        }), false, entered, cancelled, stopInTurn: true, () => reached = stopping.Task.Wait(Bound));
        Check(first, $"{label}: the turn in flight is cancelled at once");
        Check(reached, $"{label}: a slow cancellation does not hold up the other service");
        Check(status == 0 && log.Unclean == 0 && room.State == RoomState.Paused && events[^1].Reason == RoomReasons.HostStopped &&
            events.Count(e => e.Kind == EventKind.TurnClaimed) == 1, $"{label}: no other turn starts, the room is Paused/hostStopped and the host exits 0 ({error ?? status.ToString()})");
    }

    // The stop cancels the startup, and with it a scheduler that has already started. Neither is a failure.
    static async Task StopDuringStartup(bool schedulerStarted, bool completes, bool abandoned = false, bool early = false)
    {
        string label = "stop during startup, " + (early ? "before the host has resolved its services" : abandoned ? "before the recovery of an abandoned turn" : !schedulerStarted ? "before the scheduler starts" :
            completes ? "after the scheduler, with a startup that still completes" : "after the scheduler has started");
        var entered = new TaskCompletionSource<TurnRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var console = Console.Out;
        using var printed = new StringWriter();
        Console.SetOut(printed);
        var serving = ServeWith(services => new(async ct =>
        {
            if (schedulerStarted) await entered.Task.WaitAsync(Bound, CancellationToken.None);
            services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
            if (completes) await Task.WhenAny(services.GetRequiredService<RoomsPilot.PilotPump>().ExecuteTask!).WaitAsync(Bound, CancellationToken.None);
            else if (schedulerStarted) ct.ThrowIfCancellationRequested();
        }, _ => Task.CompletedTask), !schedulerStarted, entered, cancelled, stopInTurn: false, abandoned: abandoned, early: early);
        try { await serving; }
        finally { Console.SetOut(console); }
        var (status, error, room, events, log) = await serving;
        Check(status == 0 && log.Unclean == 0, $"{label}: the host stops and exits 0 ({error ?? status.ToString()})");
        string reason = abandoned ? RoomReasons.RecoveredUnknown : RoomReasons.HostStopped;
        Check(room.State == RoomState.Paused && events[^1].Reason == reason &&
            events.Count(e => e.Kind == EventKind.TurnClaimed) == (schedulerStarted || abandoned ? 1 : 0), $"{label}: the running room is Paused/{reason}");
        Check(printed.ToString().Contains("stopped while it was starting") != completes, $"{label}: the console says {(completes ? "nothing about a cancelled start" : "that the start was cancelled")}");
    }

    sealed class CountedPump(StopLog log, bool stuck) : RoomsPump(log)
    {
        internal int Stops;
        protected override Task ExecuteAsync(CancellationToken ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct);
        protected override Task SettlePendingAsync(CancellationToken ct) => Task.CompletedTask;
        protected override Task PauseRunningRoomsAsync(CancellationToken budget)
        {
            Stops++;
            return stuck ? Task.Delay(Timeout.InfiniteTimeSpan, budget) : Task.CompletedTask;
        }
    }

    // The .NET host stops the pump unless the stop came before it resolved its services. Then the run does, within the same budget.
    static async Task StopRunsOnce(bool early, bool stuck = false)
    {
        string label = $"a stop {(early ? "before the host has resolved its services" : "after the start")}{(stuck ? " that cannot finish" : "")}";
        var log = new StopLog();
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = stuck ? TimeSpan.FromMilliseconds(250) : Bound);
        builder.Services.AddSingleton<IHostLifetime>(sp => new LifetimeFixture(early ? sp.GetRequiredService<IHostApplicationLifetime>().StopApplication : null));
        var pump = new CountedPump(log, stuck);
        builder.Services.AddHostedService(_ => pump);
        using var host = builder.Build();
        var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
        using var started = lifetime.ApplicationStarted.Register(lifetime.StopApplication);
        string outcome;
        try { outcome = (await RoomsPilot.RunMonitoredAsync(host, pump).WaitAsync(Bound)).ToString(); }
        catch (InvalidOperationException e) { outcome = e.GetType().Name; }
        Check(outcome == (stuck ? nameof(InvalidOperationException) : "0") && pump.Stops == 1 && log.Unclean == (stuck ? 1 : 0),
            $"{label}: the pump is stopped once, {(stuck ? "the shutdown budget ends it and the failure is reported" : "and the host exits 0")} ({outcome}, {pump.Stops})");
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
