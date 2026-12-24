using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Poe.Collaboration.Engine;
using Poe.Collaboration.Store;
using Poe.Contracts;
using Poe.Host.Linux;
using Poe.Runtime.Linux;

// Amendment 4 point 5 on Linux (#124): a stop is clean only when the scheduler finished and every pause is durable.
// Anything else is a non-zero exit, and the store stays open until a turn still settling has its outcome.
internal static partial class HostChecks
{
    static readonly TimeSpan StopWait = TimeSpan.FromSeconds(30);

    [DllImport("libc", SetLastError = true)] static extern int kill(int pid, int signal);

    static async Task HostStop()
    {
        UnitStopLimits();
        await OrdinaryStop();
        await FailedStopExit();
        await StopDuringStartup();
        await StopDuringStartup(early: true);
        await StopDuringStartup(early: true, abandoned: true);
        await UnownedClaim(null);
        await UnownedClaim(RoomAction.Pause);
        await OutcomeRefusedForGood();
        // Each of these waits until the store has refused a write, twice 5 s or more, so they run side by side.
        await Task.WhenAll(RefusedOutcome(RoomAction.Pause, released: true), RefusedOutcome(RoomAction.Cancel, released: true),
            RefusedOutcome(RoomAction.Pause, released: false), OutcomeAfterFailedStop(), EarlyStopWithBusyStore(), BusyStart());
        await RequestStillArriving();
        await BusyStore(released: true, readers: false);
        await BusyStore(released: true, readers: true);
        await BusyStore(released: false, readers: false);
        await LateRelease(readers: false);
        await LateRelease(readers: true);
        await SpentBudget();
        await LockedStoreExit(released: false);
        await LockedStoreExit(released: true);
        await SettlingAtTheDeadline(released: true);
        await SettlingAtTheDeadline(released: false);
        await FaultedScheduler();
    }

    // The pump's own warnings (a pause that failed) and errors (the stop was not clean).
    sealed class StopLog : ILoggerProvider, ILogger
    {
        internal readonly TaskCompletionSource Retried = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Unclean = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool ThrowOnWarning;
        internal int Errors;
        internal readonly System.Collections.Concurrent.ConcurrentQueue<string> Warnings = new();
        internal int StopRetries => Warnings.Count(w => w.StartsWith("Rooms host stop", StringComparison.Ordinal));
        public ILogger CreateLogger(string category) => category.EndsWith("HostPump", StringComparison.Ordinal) ? this : NullLogger.Instance;
        public IDisposable? BeginScope<T>(T state) where T : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<T>(LogLevel level, EventId id, T state, Exception? e, Func<T, Exception?, string> format)
        {
            if (level == LogLevel.Error) { Interlocked.Increment(ref Errors); Unclean.TrySetResult(); }
            if (level != LogLevel.Warning) return;
            Warnings.Enqueue(format(state, e));
            Retried.TrySetResult();
            if (ThrowOnWarning) throw new InvalidOperationException("fixed fixture");
        }
        public void Dispose() { }
    }

    // The composed host over a real store, launcher socket and listener, in its own directory.
    sealed class StopFixture : IAsyncDisposable
    {
        readonly string root = TempDirectory();
        readonly X509Certificate2 server = Certificate(ServerAuth), peer = Certificate(ClientAuth);
        readonly Poe.Host.Linux.HostOptions options;
        internal readonly LauncherFixture Launcher = new();
        internal readonly StopLog Log = new();
        internal readonly TaskCompletionSource<TurnRequest> Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ProtectedStore Store { get; }

        // The launcher holds every turn until it is cancelled, then settles it once cleanup is done.
        internal StopFixture(TurnResult outcome, Task cleanup)
        {
            options = new(1, true, FreeLoopbackPort(), Pin(server), Pin(peer));
            Store = new(root, Posix.geteuid());
            Launcher.Run = async (request, ct) =>
            {
                Entered.TrySetResult(request);
                try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { }
                Cancelled.TrySetResult();
                await cleanup;
                return outcome;
            };
        }

        internal async Task<WebApplication> BuildAsync(TimeSpan? budget = null, Action<IServiceCollection>? also = null)
        {
            var host = await LinuxRoomsHost.BuildOnAsync(IPAddress.Loopback, options, server, Store.PrepareData(), new LauncherClient(Launcher.Path), also);
            host.Services.GetRequiredService<ILoggerFactory>().AddProvider(Log);
            if (budget is { } limit)
                host.Services.GetRequiredService<IOptions<Microsoft.Extensions.Hosting.HostOptions>>().Value.ShutdownTimeout = limit;
            return host;
        }

        internal HttpClient Connect() => Client(new Uri($"https://127.0.0.1:{options.Port}/"), server, peer);

        internal static async Task<Guid> StartRoomAsync(WebApplication host)
        {
            var engine = host.Services.GetRequiredService<RoomService>();
            var actor = host.Services.GetRequiredService<Caller>();
            var draft = await engine.CreateRoomAsync(actor, new(Guid.NewGuid(), null, "Host stop fixture", RoomMode.Roundtable,
                [new(LauncherProtocol.Registration.AgentId, "Author"), new(LinuxRoomsHost.Synthetic.Agent, "Reviewer")],
                RoomLimits.Pilot, Classification.NonSensitive), default);
            var brief = await engine.PostMessageAsync(actor, draft.RoomId,
                new(draft.Version, Guid.NewGuid(), [], MessageKind.Question, null, "Wait for the stop."), default);
            await engine.CommandAsync(actor, draft.RoomId, RoomAction.Start, new(brief.Version, Guid.NewGuid()), default);
            return draft.RoomId;
        }

        internal static async Task CommandAsync(WebApplication host, Guid roomId, RoomAction action)
        {
            var room = await host.Services.GetRequiredService<IRoomStore>().GetAsync(roomId, default);
            await host.Services.GetRequiredService<RoomService>().CommandAsync(host.Services.GetRequiredService<Caller>(), roomId, action,
                new(room.Version, Guid.NewGuid()), default);
        }

        // A claim in the store that no scheduler knows about, as a host leaves it when it is killed during a turn.
        internal static async Task ClaimAsync(WebApplication host, Guid roomId)
        {
            var store = host.Services.GetRequiredService<IRoomStore>();
            var room = await store.GetAsync(roomId, default);
            await store.ClaimAsync(Request(roomId) with { Role = room.Participants[0].Role }, room.Version, default);
        }

        // Production's own path: configuration on disk, ServeStoreAsync and a real SIGTERM, as systemd sends it.
        internal async Task<(int Status, string Error, Guid Room)> ServeUntilSigtermAsync(Action? beforeStop = null)
        {
            Guid room;
            await using (var seed = await BuildAsync()) room = await StartRoomAsync(seed);
            File.WriteAllText(Store.Config, $"{{\"ConfigVersion\":1,\"Enabled\":true,\"Port\":{options.Port},\"ServerCertificateSha256\":\"{Pin(server)}\",\"OperatorCertificateSha256\":\"{Pin(peer)}\"}}");
            File.WriteAllText(Store.ServerKey, server.ExportCertificatePem() + "\n" + server.GetRSAPrivateKey()!.ExportPkcs8PrivateKeyPem());
            File.SetUnixFileMode(Store.Config, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.SetUnixFileMode(Store.ServerKey, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            var error = Console.Error;
            var captured = new StringWriter();
            Console.SetError(captured);
            try
            {
                var serving = Poe.Host.Linux.Program.Guarded(() => Poe.Host.Linux.Program.ServeStoreAsync(Store, Launcher.Path));
                await Task.WhenAny(serving, Entered.Task).WaitAsync(StopWait);
                if (serving.IsCompleted) throw new InvalidOperationException("FAIL host ended before the stop: " + captured);
                // A stop during startup is a different case: wait until the listener answers.
                using var http = Connect();
                using var bound = new CancellationTokenSource(StopWait);
                while (true)
                {
                    try { using var ready = await http.GetAsync(RoomApi.Prefix + "/agents", bound.Token); break; }
                    catch (HttpRequestException) { await Task.Delay(20, bound.Token); }
                }
                beforeStop?.Invoke();
                if (kill(Environment.ProcessId, 15) != 0) throw new InvalidOperationException("FAIL SIGTERM was not sent");
                return (await serving.WaitAsync(StopWait), captured.ToString(), room);
            }
            finally { Console.SetError(error); }
        }

        // Another process on the same database. A writer blocks every write; an exclusive lock blocks reads as well.
        internal SqliteConnection Hold(bool readers)
        {
            var other = OpenDatabase();
            using var hold = other.CreateCommand();
            hold.CommandText = readers ? "PRAGMA locking_mode=EXCLUSIVE; BEGIN EXCLUSIVE;" : "BEGIN IMMEDIATE;";
            hold.ExecuteNonQuery();
            return other;
        }

        internal SqliteConnection OpenDatabase()
        {
            var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(Store.Data, "rooms.sqlite"), Pooling = false }.ToString());
            db.Open();
            return db;
        }

        // What the next start of the host would find, once this one and its store are gone.
        internal async Task<(Room Room, RoomEvent[] Events, bool Recovered)> ReopenAsync(Guid roomId)
        {
            using var store = new SqliteRoomStore(Store.Data);
            var room = await store.GetAsync(roomId, default);
            RoomEvent[] events = [.. (await store.ReadAsync(roomId, 0, RoomApi.MaxPageSize, default)).Items];
            return (room, events, !(await store.RecoverIncompleteAsync(default)).IsEmpty);
        }

        public async ValueTask DisposeAsync()
        {
            await Launcher.DisposeAsync();
            server.Dispose(); peer.Dispose();
            Directory.Delete(root, true);
        }
    }

    static readonly TurnResult CleanCancel = new(TurnStatus.Cancelled, null, null, "runtime.cancelled", []);
    static readonly TurnResult Unverified = new(TurnStatus.Unknown, null, new(3, 1), "runtime.cleanup_unverified", []);

    // systemd must not kill the host while it is still inside its own stop bounds, and must see the failure.
    static void UnitStopLimits()
    {
        string? installer = null;
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null && installer is null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "install", "linux", "install-host.sh")))
                installer = Path.Combine(d.FullName, "install", "linux", "install-host.sh");
        if (installer is null) { Check(false, "install-host.sh not found above the test binary"); return; }
        var unit = File.ReadAllLines(installer);
        string limit = unit.Single(l => l.StartsWith("TimeoutStopSec=", StringComparison.Ordinal));
        Check(limit.EndsWith("min", StringComparison.Ordinal) &&
            TimeSpan.FromMinutes(int.Parse(limit["TimeoutStopSec=".Length..^3], System.Globalization.CultureInfo.InvariantCulture)) >
            LinuxRoomsHost.StopBudget + LinuxRoomsHost.SettleBound, "unit stop limit covers the host's stop budget and its wait for a settling turn");
        Check(unit.Contains("Restart=on-failure") && !unit.Any(l => l.StartsWith("SuccessExitStatus=", StringComparison.Ordinal)),
            "unit treats every non-zero exit as a failure");
        Check(LinuxRoomsHost.StopBudget > LauncherProtocol.RequestReadTimeout + LauncherProtocol.CancelSettleBound,
            "stop budget outlasts the launcher client's own bounds, so a cancelled turn settles inside it");
        Check(LinuxRoomsHost.SettleBound == TimeSpan.FromSeconds(RoomLimits.Pilot.TurnTimeoutSeconds + 60),
            "the wait for a settling turn is the longest turn timeout plus a minute");
    }

    static async Task OrdinaryStop()
    {
        await using var fixture = new StopFixture(CleanCancel, Task.CompletedTask);
        await using (var host = await fixture.BuildAsync())
            Check(host.Services.GetRequiredService<IOptions<Microsoft.Extensions.Hosting.HostOptions>>().Value.ShutdownTimeout == LinuxRoomsHost.StopBudget,
                "the composed host stops within its stop budget");
        var (status, error, roomId) = await fixture.ServeUntilSigtermAsync();
        var (room, events, recovered) = await fixture.ReopenAsync(roomId);
        Check(status == 0 && error.Length == 0, "SIGTERM during a turn: an ordinary stop exits 0 (" + status + ")");
        Check(room.State == RoomState.Paused && events[^1] is { State: RoomState.Paused, Reason: RoomReasons.HostStopped } && !recovered,
            "SIGTERM during a turn: the room is Paused/hostStopped with nothing left to recover");
    }

    // The store fails outright during the stop. That is neither a clean stop, a refusal to start (3) nor a crash.
    static async Task FailedStopExit()
    {
        await using var fixture = new StopFixture(CleanCancel, Task.CompletedTask);
        var (status, error, _) = await fixture.ServeUntilSigtermAsync(() =>
        {
            using var db = fixture.OpenDatabase();
            using var damage = db.CreateCommand();
            damage.CommandText = "ALTER TABLE rooms RENAME TO rooms_moved";
            damage.ExecuteNonQuery();
        });
        Check(status == 1 && error.Contains("stop was not clean (SqliteException)") && !error.Contains("refused to start"),
            "SIGTERM with a failing store: the served host exits 1 and says the stop was not clean (" + status + ")");
    }

    // Stands for a service that is still starting, after the pump, when the stop arrives. Kestrel is the real one.
    sealed class StopWhileStarting(IHostApplicationLifetime lifetime) : IHostedService
    {
        public Task StartAsync(CancellationToken ct) { lifetime.StopApplication(); ct.ThrowIfCancellationRequested(); return Task.CompletedTask; }
        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
    }

    // .NET waits for the host's lifetime before it resolves the hosted services. After a stop during that wait it stops none.
    sealed class StopBeforeServices(IHostApplicationLifetime lifetime) : IHostLifetime
    {
        public Task WaitForStartAsync(CancellationToken ct) { lifetime.StopApplication(); return Task.CompletedTask; }
        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
    }

    static Action<IServiceCollection> StopWhile(bool early) => services =>
    {
        if (early) services.AddSingleton<IHostLifetime, StopBeforeServices>();
        else services.AddHostedService<StopWhileStarting>();
    };

    static async Task StopDuringStartup(bool early = false, bool abandoned = false)
    {
        string label = "stop during startup" + (early ? ", before the host has resolved its services" : "") + (abandoned ? ", with a turn abandoned earlier" : "");
        await using var fixture = new StopFixture(CleanCancel, Task.CompletedTask);
        Guid roomId; int status = -1; string? error = null;
        await using (var seed = await fixture.BuildAsync())
        {
            roomId = await StopFixture.StartRoomAsync(seed);
            if (abandoned) await StopFixture.ClaimAsync(seed, roomId);
        }
        await using (var host = await fixture.BuildAsync(also: StopWhile(early)))
        {
            try { status = await LinuxRoomsHost.RunAsync(host).WaitAsync(StopWait); }
            catch (OperationCanceledException e) { error = e.GetType().Name; }
        }
        var (room, events, recovered) = await fixture.ReopenAsync(roomId);
        string reason = abandoned ? RoomReasons.RecoveredUnknown : RoomReasons.HostStopped;
        Check(error == null && status == 0, label + ": the host stops and exits 0 (" + (error ?? status.ToString()) + ")");
        Check(room.State == RoomState.Paused && events[^1] is { State: RoomState.Paused } last && last.Reason == reason && !recovered,
            label + ": the running room is Paused/" + reason);
    }

    static async Task EarlyStopWithBusyStore()
    {
        const string label = "stop before the host has resolved its services, with the database held beyond the budget";
        await using var fixture = new StopFixture(CleanCancel, Task.CompletedTask);
        Guid roomId; int status;
        await using (var seed = await fixture.BuildAsync()) roomId = await StopFixture.StartRoomAsync(seed);
        await using (var host = await fixture.BuildAsync(TimeSpan.FromMilliseconds(400), StopWhile(early: true)))
        {
            using var other = fixture.Hold(readers: false);
            status = await Task.Run(() => LinuxRoomsHost.RunAsync(host)).WaitAsync(StopWait);
        }
        Check(status == 1 && fixture.Log.Errors == 1 && (await fixture.ReopenAsync(roomId)).Room.State == RoomState.Running,
            label + ": the same budget ends the stop, and the host exits 1 (" + status + ")");
    }

    // Not a stop: the start fails by itself, so nothing is paused. The host says why instead of crashing.
    static async Task BusyStart()
    {
        await using var fixture = new StopFixture(CleanCancel, Task.CompletedTask);
        Guid roomId; int status;
        await using (var seed = await fixture.BuildAsync()) roomId = await StopFixture.StartRoomAsync(seed);
        await using (var host = await fixture.BuildAsync())
        {
            using var other = fixture.Hold(readers: false);
            status = await Task.Run(() => Poe.Host.Linux.Program.Guarded(() => LinuxRoomsHost.RunAsync(host))).WaitAsync(StopWait);
        }
        Check(status == 3 && fixture.Log.Errors == 0 && (await fixture.ReopenAsync(roomId)).Room.State == RoomState.Running,
            "start with the database held for longer than the store waits: the host refuses with exit 3 and pauses nothing (" + status + ")");
    }

    // The operator's pause or cancel ends the turn while another writer holds the database for longer than the store waits.
    // The outcome is then only in the host's memory, and its room is not Running.
    static async Task RefusedOutcome(RoomAction action, bool released)
    {
        string label = "stop after an operator " + action + " whose turn outcome the store refused" + (released ? "" : " and still refuses");
        var cleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var fixture = new StopFixture(Unverified, cleanup.Task);
        Guid roomId; int status; bool refused;
        await using (var host = await fixture.BuildAsync(released ? null : TimeSpan.FromMilliseconds(400)))
        {
            var running = LinuxRoomsHost.RunAsync(host, released ? null : TimeSpan.Zero);
            roomId = await StopFixture.StartRoomAsync(host);
            await fixture.Entered.Task.WaitAsync(StopWait);
            await StopFixture.CommandAsync(host, roomId, action);
            using var other = fixture.Hold(readers: false);
            cleanup.SetResult();
            await Task.WhenAny(running, fixture.Log.Retried.Task).WaitAsync(StopWait);
            refused = !running.IsCompleted && fixture.Log.Warnings.Single().Contains("(Unavailable)") && await ((SqliteRoomStore)host.Services.GetRequiredService<IRoomStore>()).HasOpenTurnAsync(default);
            if (released) other.Close();
            host.Lifetime.StopApplication();
            status = await running.WaitAsync(StopWait);
        }
        var (room, events, recovered) = await fixture.ReopenAsync(roomId);
        var state = action == RoomAction.Pause ? RoomState.Paused : RoomState.Cancelled;
        if (released)
            Check(refused && status == 0 && fixture.Log.Errors == 0 && room.State == state && !recovered &&
                events[^1].Turn is { Status: TurnStatus.Unknown, DiagnosticCode: "runtime.cleanup_unverified" } turn && turn.Usage == new TokenUsage(3, 1),
                label + ": the outcome and its usage are written, the room stays " + state + " and the host exits 0 (" + status + ")");
        else
            Check(refused && status == 1 && fixture.Log.Errors == 1 && fixture.Log.StopRetries == 1 && fixture.Log.Warnings.Last().Contains("(Unavailable)") &&
                room.State == state && recovered,
                label + ": the reason is logged, the host exits 1 and the turn is left to startup recovery (" + status + ")");
    }

    // The stop ran out of time while the store refused the outcome, and the scheduler has ended without writing it.
    static async Task OutcomeAfterFailedStop()
    {
        const string label = "stop past its budget during a turn whose outcome the store refuses at first";
        await using var fixture = new StopFixture(Unverified, Task.CompletedTask);
        Guid roomId; int status; bool waited;
        await using (var host = await fixture.BuildAsync(TimeSpan.FromMilliseconds(400)))
        {
            var running = LinuxRoomsHost.RunAsync(host);
            roomId = await StopFixture.StartRoomAsync(host);
            await fixture.Entered.Task.WaitAsync(StopWait);
            using var other = fixture.Hold(readers: false);
            host.Lifetime.StopApplication();
            await Task.WhenAny(running, fixture.Log.Retried.Task).WaitAsync(StopWait);
            waited = !running.IsCompleted && fixture.Log.Errors == 1;
            other.Close();
            status = await running.WaitAsync(StopWait);
        }
        var (room, events, recovered) = await fixture.ReopenAsync(roomId);
        Check(status == 1 && waited, label + ": the stop is reported unsuccessful and the host exits 1 (" + status + ")");
        Check(room.State == RoomState.Paused && events[^1] is { State: RoomState.Paused, Reason: RoomReasons.TurnUnknown } &&
            events[^2].Turn is { Status: TurnStatus.Unknown, DiagnosticCode: "runtime.cleanup_unverified" } turn && turn.Usage == new TokenUsage(3, 1) && !recovered,
            label + ": the outcome, its usage and the pause are written before the store closes");
    }

    // The database refuses the outcome in the same way every time.
    static async Task OutcomeRefusedForGood()
    {
        const string label = "stop with a turn outcome that the store refuses for good";
        var cleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var fixture = new StopFixture(Unverified, cleanup.Task);
        Guid roomId; int status;
        await using (var host = await fixture.BuildAsync())
        {
            var running = LinuxRoomsHost.RunAsync(host);
            roomId = await StopFixture.StartRoomAsync(host);
            await fixture.Entered.Task.WaitAsync(StopWait);
            await StopFixture.CommandAsync(host, roomId, RoomAction.Cancel);
            using (var db = fixture.OpenDatabase())
            using (var refuse = db.CreateCommand())
            {
                refuse.CommandText = "CREATE TRIGGER fixed_fixture BEFORE UPDATE OF completion ON turns BEGIN SELECT RAISE(ABORT,'fixed fixture'); END";
                refuse.ExecuteNonQuery();
            }
            cleanup.SetResult();
            await Task.WhenAny(running, fixture.Log.Retried.Task).WaitAsync(StopWait);
            host.Lifetime.StopApplication();
            status = await running.WaitAsync(StopWait);
        }
        // Tried once in the stop and once after it: another attempt cannot help.
        Check(status == 1 && fixture.Log.Errors == 1 && fixture.Log.StopRetries == 2 && fixture.Log.Warnings.Last().Contains("(Conflict)") &&
            (await fixture.ReopenAsync(roomId)).Room.State == RoomState.Cancelled, label + ": the reason is logged and the host exits 1 at once (" + status + ")");
    }

    // Nobody runs this turn, so nobody will write its outcome, whatever its room's state. Only the next start can.
    static async Task UnownedClaim(RoomAction? action)
    {
        await using var fixture = new StopFixture(CleanCancel, Task.CompletedTask);
        Guid roomId; Exception? stopError = null;
        await using (var host = await fixture.BuildAsync())
        {
            var pump = host.Services.GetRequiredService<LinuxRoomsHost.HostPump>();
            await pump.StartAsync(default);
            // Dispatch ends before the room exists, so the scheduler cannot take the turn itself.
            await pump.StoppingAsync(default);
            await Task.WhenAny(pump.ExecuteTask!).WaitAsync(StopWait);
            roomId = await StopFixture.StartRoomAsync(host);
            await StopFixture.ClaimAsync(host, roomId);
            if (action is { } command) await StopFixture.CommandAsync(host, roomId, command);
            try { await pump.StopAsync(default).WaitAsync(StopWait); } catch (InvalidOperationException e) { stopError = e; }
        }
        var (room, _, recovered) = await fixture.ReopenAsync(roomId);
        var state = action is null ? RoomState.Running : RoomState.Paused;
        Check(stopError != null && fixture.Log.Errors == 1 && fixture.Log.StopRetries == 1 && fixture.Log.Warnings.Last().Contains("(InvalidState)") &&
            room.State == state && recovered, "stop with a claim that nobody runs in a " + state + " room: it is unsuccessful at once, and the claim is left to startup recovery");
    }

    // A request body that keeps arriving, fast enough for Kestrel and for much longer than the stop budget.
    sealed class SlowBody : HttpContent
    {
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal SlowBody() => Headers.ContentType = new("application/json");
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            while (true)
            {
                await stream.WriteAsync(new byte[1024]);
                await stream.FlushAsync();
                Started.TrySetResult();
                await Task.Delay(250);
            }
        }
        protected override bool TryComputeLength(out long length) { length = Wire.MaxFrameBytes; return true; }
    }

    // Kestrel stops before the pump and waits for open requests. Neither may keep turns running or use up the stop budget.
    static async Task RequestStillArriving()
    {
        const string label = "stop while an operator request is still arriving";
        await using var fixture = new StopFixture(CleanCancel, Task.CompletedTask);
        Guid roomId; int status; bool first;
        await using (var host = await fixture.BuildAsync(TimeSpan.FromSeconds(12)))
        {
            var running = LinuxRoomsHost.RunAsync(host);
            roomId = await StopFixture.StartRoomAsync(host);
            await fixture.Entered.Task.WaitAsync(StopWait);
            using var http = fixture.Connect();
            using var body = new SlowBody();
            using var request = new HttpRequestMessage(HttpMethod.Post, RoomApi.Prefix + "/rooms") { Content = body };
            // The body starts once the endpoint asks for it, so the request is open when the stop comes.
            request.Headers.ExpectContinue = true;
            var sending = http.SendAsync(request);
            await Task.WhenAny(body.Started.Task, sending).WaitAsync(StopWait);
            Check(!sending.IsCompleted, label + ": the request is open");
            host.Lifetime.StopApplication();
            await Task.WhenAny(fixture.Cancelled.Task, sending).WaitAsync(StopWait);
            first = fixture.Cancelled.Task.IsCompleted && !sending.IsCompleted;
            status = await running.WaitAsync(StopWait);
            try { (await sending.WaitAsync(StopWait)).Dispose(); } catch (HttpRequestException) { }
        }
        var (room, events, recovered) = await fixture.ReopenAsync(roomId);
        Check(first, label + ": the turn in flight is cancelled at once, not after the request");
        Check(status == 0 && fixture.Log.Errors == 0, label + ": the request is dropped within the budget and the stop is clean (" + status + ")");
        Check(fixture.Launcher.Dispatched == 1 && room.State == RoomState.Paused &&
            events[^1] is { State: RoomState.Paused, Reason: RoomReasons.HostStopped } && !recovered,
            label + ": no other turn starts and the room is Paused/hostStopped");
    }

    // Between turns: the pump is not started, so only its stop touches the store.
    static async Task BusyStore(bool released, bool readers)
    {
        string label = "stop with the database " + (readers ? "locked against reads" : "held by another writer") + (released ? " briefly" : " beyond the budget");
        await using var fixture = new StopFixture(CleanCancel, Task.CompletedTask);
        Guid roomId; long version; Exception? stopError = null;
        await using (var host = await fixture.BuildAsync())
        {
            roomId = await StopFixture.StartRoomAsync(host);
            version = (await host.Services.GetRequiredService<IRoomStore>().GetAsync(roomId, default)).Version;
            using var other = fixture.Hold(readers);
            // The store itself waits up to 5 s for a busy database on each attempt.
            using var budget = new CancellationTokenSource(released ? StopWait : TimeSpan.FromSeconds(1));
            var stopping = Task.Run(() => host.Services.GetRequiredService<LinuxRoomsHost.HostPump>().StopAsync(budget.Token));
            await Task.WhenAny(stopping, fixture.Log.Retried.Task).WaitAsync(StopWait);
            if (released) other.Close();
            try { await stopping.WaitAsync(StopWait); }
            catch (Exception e) when (e is InvalidOperationException or ContractException) { stopError = e; }
        }
        var (room, events, _) = await fixture.ReopenAsync(roomId);
        if (released)
            Check(fixture.Log.Retried.Task.IsCompleted && stopError == null && !fixture.Log.Unclean.Task.IsCompleted &&
                room.State == RoomState.Paused && events[^1] is { State: RoomState.Paused, Reason: RoomReasons.HostStopped } && room.Version == version + 1,
                label + ": the pause is retried, lands once and the stop is clean");
        else
            Check(stopError is InvalidOperationException && fixture.Log.Unclean.Task.IsCompleted && room.State == RoomState.Running && room.Version == version,
                label + ": the stop is unsuccessful and the reopened room is still Running, unchanged");
    }

    // The first attempt is still blocked in the store when the budget runs out, and succeeds soon after.
    static async Task LateRelease(bool readers)
    {
        string label = "stop with the database " + (readers ? "locked against reads" : "held by another writer") + " until just after the budget";
        await using var fixture = new StopFixture(CleanCancel, Task.CompletedTask);
        Guid roomId; long version; bool reported; Exception? stopError = null;
        await using (var host = await fixture.BuildAsync())
        {
            roomId = await StopFixture.StartRoomAsync(host);
            version = (await host.Services.GetRequiredService<IRoomStore>().GetAsync(roomId, default)).Version;
            using var other = fixture.Hold(readers);
            using var budget = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
            var stopping = Task.Run(() => host.Services.GetRequiredService<LinuxRoomsHost.HostPump>().StopAsync(budget.Token));
            reported = await ReportedWhileHeld(fixture) && !stopping.IsCompleted;
            other.Close();
            try { await stopping.WaitAsync(StopWait); }
            catch (InvalidOperationException e) { stopError = e; }
        }
        var (room, events, _) = await fixture.ReopenAsync(roomId);
        Check(reported, label + ": the failure is reported at the deadline, while the store is still blocked");
        Check(stopError != null && !fixture.Log.Retried.Task.IsCompleted && fixture.Log.Errors == 1,
            label + ": the stop stays unsuccessful after the late write, and is reported once");
        Check(room.State == RoomState.Paused && events[^1] is { State: RoomState.Paused, Reason: RoomReasons.HostStopped } && room.Version == version + 1,
            label + ": the write in progress is not torn, and the pause lands once");
    }

    // Another service used the whole budget first. The store is free, so only the deadline can stop a pause from landing.
    static async Task SpentBudget()
    {
        await using var fixture = new StopFixture(CleanCancel, Task.CompletedTask);
        Guid roomId; long version; Exception? stopError = null;
        await using (var host = await fixture.BuildAsync())
        {
            roomId = await StopFixture.StartRoomAsync(host);
            version = (await host.Services.GetRequiredService<IRoomStore>().GetAsync(roomId, default)).Version;
            try { await host.Services.GetRequiredService<LinuxRoomsHost.HostPump>().StopAsync(new CancellationToken(true)).WaitAsync(StopWait); }
            catch (InvalidOperationException e) { stopError = e; }
        }
        var (room, _, _) = await fixture.ReopenAsync(roomId);
        Check(stopError != null && fixture.Log.Errors == 1 && room.State == RoomState.Running && room.Version == version,
            "stop with the budget already spent: it is unsuccessful and starts no pause");
    }

    // Well inside the 5 s that the store waits for a busy database, so the caller can still release it during the same attempt.
    static async Task<bool> ReportedWhileHeld(StopFixture fixture) =>
        await Task.WhenAny(fixture.Log.Unclean.Task, Task.Delay(TimeSpan.FromSeconds(2.5))) == fixture.Log.Unclean.Task;

    static async Task LockedStoreExit(bool released)
    {
        string label = "host stop with the database locked " + (released ? "until just after" : "beyond") + " the budget";
        await using var fixture = new StopFixture(CleanCancel, Task.CompletedTask);
        Guid roomId; long version; int status; bool reported; SqliteConnection other;
        await using (var host = await fixture.BuildAsync(TimeSpan.FromMilliseconds(400)))
        {
            var running = LinuxRoomsHost.RunAsync(host, released ? null : TimeSpan.FromMilliseconds(400));
            roomId = await StopFixture.StartRoomAsync(host);
            await fixture.Entered.Task.WaitAsync(StopWait);
            version = (await host.Services.GetRequiredService<IRoomStore>().GetAsync(roomId, default)).Version;
            other = fixture.Hold(readers: false);
            host.Lifetime.StopApplication();
            reported = await ReportedWhileHeld(fixture) && !running.IsCompleted;
            if (released) other.Close();
            status = await running.WaitAsync(StopWait);
        }
        // Not before the host is gone: a write that still waits for the database would land.
        other.Dispose();
        var (room, events, recovered) = await fixture.ReopenAsync(roomId);
        Check(reported && status == 1 && fixture.Log.Errors == 1, label + ": the failure is reported at the deadline, then the host exits 1 (" + status + ")");
        if (released)
            Check(room.State == RoomState.Paused && events[^1] is { State: RoomState.Paused, Reason: RoomReasons.HostStopped } && !recovered,
                label + ": the turn's outcome and pause are durable before the store closes");
        else
            Check(room.State == RoomState.Running && room.Version == version && recovered,
                label + ": the reopened room is still Running and its turn is left to startup recovery");
    }

    static async Task SettlingAtTheDeadline(bool released)
    {
        string label = "turn still settling at the deadline" + (released ? "" : " and past the settle bound");
        var cleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var fixture = new StopFixture(Unverified, cleanup.Task);
        Guid roomId; int status; bool reported;
        await using (var host = await fixture.BuildAsync(TimeSpan.FromMilliseconds(250)))
        {
            var running = LinuxRoomsHost.RunAsync(host, released ? null : TimeSpan.FromMilliseconds(250));
            roomId = await StopFixture.StartRoomAsync(host);
            await fixture.Entered.Task.WaitAsync(StopWait);
            host.Lifetime.StopApplication();
            await Task.WhenAny(running, fixture.Log.Unclean.Task).WaitAsync(StopWait);
            reported = fixture.Log.Unclean.Task.IsCompleted;
            if (released)
            {
                // Nothing but the turn can end this wait: the production bound is 13 minutes.
                reported &= !running.IsCompleted;
                cleanup.SetResult();
            }
            status = await running.WaitAsync(StopWait);
        }
        var turn = (await fixture.Entered.Task).TurnId;
        var (room, events, recovered) = await fixture.ReopenAsync(roomId);
        cleanup.TrySetResult();
        Check(status == 1 && reported, label + ": the stop is reported unsuccessful at the deadline, then the host exits 1 (" + status + ")");
        if (released)
            Check(room.State == RoomState.Paused && events[^1] is { State: RoomState.Paused, Reason: RoomReasons.TurnUnknown } &&
                events[^2].Turn is { Status: TurnStatus.Unknown, DiagnosticCode: "runtime.cleanup_unverified" } settled &&
                settled.TurnId == turn && settled.Usage == new TokenUsage(3, 1) && !recovered,
                label + ": its Unknown, usage and turnUnknown pause are durable before the store closes");
        else
            Check(room.State == RoomState.Running && recovered, label + ": the turn is left to startup recovery");
    }

    // A scheduler that failed did not finish. There is no room here and the store takes every write, so only its own state can say so.
    static async Task FaultedScheduler()
    {
        await using var fixture = new StopFixture(CleanCancel, Task.CompletedTask);
        await using var host = await fixture.BuildAsync();
        var pump = host.Services.GetRequiredService<LinuxRoomsHost.HostPump>();
        void Rename(string from, string to)
        {
            using var db = fixture.OpenDatabase();
            using var rename = db.CreateCommand();
            rename.CommandText = $"ALTER TABLE {from} RENAME TO {to}";
            rename.ExecuteNonQuery();
        }
        // A pass fails, and the log refuses the pump's warning about it. The store works again before the stop.
        fixture.Log.ThrowOnWarning = true;
        await pump.StartAsync(default);
        Rename("rooms", "rooms_moved");
        await Task.WhenAny(pump.ExecuteTask!).WaitAsync(StopWait);
        Rename("rooms_moved", "rooms");
        Exception? stopError = null;
        try { await pump.StopAsync(default).WaitAsync(StopWait); } catch (InvalidOperationException e) { stopError = e; }
        Check(pump.ExecuteTask!.IsFaulted && stopError != null && fixture.Log.StopRetries == 0, "a scheduler that failed on its own makes the stop unsuccessful");
    }
}
