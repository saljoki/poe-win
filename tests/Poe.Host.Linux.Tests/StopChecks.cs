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
        public ILogger CreateLogger(string category) => category.EndsWith("HostPump", StringComparison.Ordinal) ? this : NullLogger.Instance;
        public IDisposable? BeginScope<T>(T state) where T : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<T>(LogLevel level, EventId id, T state, Exception? e, Func<T, Exception?, string> format)
        {
            if (level == LogLevel.Error) { Interlocked.Increment(ref Errors); Unclean.TrySetResult(); }
            if (level != LogLevel.Warning) return;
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

    static async Task StopDuringStartup()
    {
        await using var fixture = new StopFixture(CleanCancel, Task.CompletedTask);
        Guid roomId; int status = -1; string? error = null;
        await using (var seed = await fixture.BuildAsync()) roomId = await StopFixture.StartRoomAsync(seed);
        await using (var host = await fixture.BuildAsync(also: services => services.AddHostedService<StopWhileStarting>()))
        {
            try { status = await LinuxRoomsHost.RunAsync(host).WaitAsync(StopWait); }
            catch (OperationCanceledException e) { error = e.GetType().Name; }
        }
        var (room, events, recovered) = await fixture.ReopenAsync(roomId);
        Check(error == null && status == 0, "stop during startup: the host stops and exits 0 (" + (error ?? status.ToString()) + ")");
        Check(room.State == RoomState.Paused && events[^1] is { State: RoomState.Paused, Reason: RoomReasons.HostStopped } && !recovered,
            "stop during startup: the running room is Paused/hostStopped");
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
        Guid roomId; long version; int status; bool reported;
        await using (var host = await fixture.BuildAsync(TimeSpan.FromMilliseconds(400)))
        {
            var running = LinuxRoomsHost.RunAsync(host);
            roomId = await StopFixture.StartRoomAsync(host);
            await fixture.Entered.Task.WaitAsync(StopWait);
            version = (await host.Services.GetRequiredService<IRoomStore>().GetAsync(roomId, default)).Version;
            using var other = fixture.Hold(readers: false);
            host.Lifetime.StopApplication();
            reported = await ReportedWhileHeld(fixture) && !running.IsCompleted;
            if (released) other.Close();
            status = await running.WaitAsync(StopWait);
        }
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

    // A scheduler that failed did not finish. There is no Running room here, so only its own state can say so.
    static async Task FaultedScheduler()
    {
        await using var fixture = new StopFixture(CleanCancel, Task.CompletedTask);
        await using var host = await fixture.BuildAsync();
        var engine = host.Services.GetRequiredService<RoomService>();
        var store = host.Services.GetRequiredService<IRoomStore>();
        var roomId = await StopFixture.StartRoomAsync(host);
        fixture.Log.ThrowOnWarning = true;
        // The engine refuses a caller that is not the operator, and the log refuses the pump's warning about it.
        using var pump = new LinuxRoomsHost.HostPump(store, engine, new Caller(Guid.NewGuid()), host.Services.GetRequiredService<ILogger<LinuxRoomsHost.HostPump>>());
        await pump.StartAsync(default);
        await Task.WhenAny(pump.ExecuteTask!).WaitAsync(StopWait);
        await engine.CommandAsync(host.Services.GetRequiredService<Caller>(), roomId, RoomAction.Cancel,
            new((await store.GetAsync(roomId, default)).Version, Guid.NewGuid()), default);
        Exception? stopError = null;
        try { await pump.StopAsync(default).WaitAsync(StopWait); } catch (InvalidOperationException e) { stopError = e; }
        Check(pump.ExecuteTask!.IsFaulted && stopError != null, "a scheduler that failed on its own makes the stop unsuccessful");
    }
}
