using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Poe.Collaboration.Engine.Peer;
using Poe.Collaboration.Store;
using Poe.Contracts;
using PoeWin;

// Amendment 4 for the Alpha pump: when a host stop is clean and how a failed one is reported. DeadlineChecks has the pilot pump.
// Each check runs the composed production host and reads the room before the host and its store are disposed.
internal static partial class AlphaHostChecks
{
    static readonly TimeSpan StopBound = TimeSpan.FromSeconds(30);

    static async Task CheckHostStopAsync(X509Certificate2 server, X509Certificate2 peer, bool listener)
    {
        await CheckStopEndsDispatchAsync(server, peer);
        await CheckStopDuringStartupAsync(server, peer);
        await CheckRefusedStopPauseAsync(server, peer);
        await CheckLateStopPauseAsync(server, peer);
        await CheckStopOfAFinishedRoomAsync(server, peer);
        await CheckStopPastTheBudgetAsync(server, peer);
        await CheckStopPastTheBudgetAsync(server, peer, held: true);
        await CheckRefusedOutcomeAsync(server, peer);
        await CheckLostOutcomeAsync(server, peer);
        await CheckRefusedLimitAsync(server, peer, TurnStatus.UsageLimited, PeerReasons.UsageLimited);
        await CheckRefusedLimitAsync(server, peer, TurnStatus.AuthRequired, PeerReasons.AuthRequired);
        if (listener) await CheckRequestStillArrivingAsync(server, peer);
    }

    // Stands in for Kestrel, which starts after the pump and stops before it.
    sealed class StandInServer(Func<CancellationToken, Task>? start = null, Func<Task>? stop = null) : IServer
    {
        public IFeatureCollection Features { get; } = new FeatureCollection();
        public Task StartAsync<TContext>(IHttpApplication<TContext> application, CancellationToken ct) where TContext : notnull =>
            start?.Invoke(ct) ?? Task.CompletedTask;
        public Task StopAsync(CancellationToken ct) => stop?.Invoke() ?? Task.CompletedTask;
        public void Dispose() { }
    }

    // A composed host with one Running room. Each turn is held until it is cancelled, and then until its cleanup is done.
    sealed class StopFixture : IAsyncDisposable
    {
        readonly string data = Integration.PrivateDirectory();
        internal readonly DeadlineChecks.StopLog Log = new();
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task? Cleanup;
        internal Task<TurnResult>? Result;
        internal Action? InTurn;
        internal int Turns;
        internal WebApplication App = null!;
        Guid roomId;

        internal async Task StartRoomAsync(X509Certificate2 server, X509Certificate2 peer, IServer? listener, TimeSpan? budget = null, int port = 8741)
        {
            var hooks = new AlphaHostHooks(a => new Observer(a, async (_, ct) =>
            {
                Interlocked.Increment(ref Turns);
                InTurn?.Invoke();
                Entered.TrySetResult();
                if (Result is not null) return await Result;
                try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
                catch (OperationCanceledException) when (Cleanup is not null) { }
                finally { Cancelled.TrySetResult(); }
                await Cleanup!;
                return new(TurnStatus.Unknown, null, new(3, 1), "runtime.cleanup_unverified", []);
            }), Clock: new NoGraceClock());
            App = await RoomsPilot.BuildAsync(Options(server, peer, port), server, data, listenerOverride: listener, alphaHooks: hooks);
            App.Services.GetRequiredService<ILoggerFactory>().AddProvider(Log);
            if (budget is { } limit) App.Services.GetRequiredService<IOptions<HostOptions>>().Value.ShutdownTimeout = limit;
            var owner = App.Services.GetRequiredService<Caller>();
            var host = App.Services.GetRequiredService<AlphaRooms>();
            roomId = (await Command(host, owner, await Create(host, owner), AlphaRoomCommand.Start)).Room.RoomId;
        }

        internal Task<AlphaRoomSnapshot> RoomAsync() =>
            App.Services.GetRequiredService<AlphaRooms>().Rooms.GetAsync(App.Services.GetRequiredService<Caller>(), roomId, default);
        internal async Task<TurnStatus[]> HoldsAsync(AlphaRoomSnapshot room)
        {
            var rooms = (AlphaRoomService)App.Services.GetRequiredService<AlphaRooms>().Rooms;
            var holds = new List<TurnStatus>();
            foreach (var account in room.Room.AccountIds)
                if (await rooms.GetHoldAsync(account, default) is { } hold) holds.Add(hold);
            return [.. holds];
        }
        internal AlphaRoomsPump Pump => App.Services.GetRequiredService<AlphaRoomsPump>();
        internal Task<int> RunAsync() => RoomsPilot.RunMonitoredAsync(App, Pump);
        internal Microsoft.Data.Sqlite.SqliteConnection Hold() => DeadlineChecks.Hold(data, readers: false);

        public async ValueTask DisposeAsync()
        {
            if (App is not null) await App.DisposeAsync();
            Directory.Delete(data, true);
        }
    }

    // The synthetic seat gives a cancelled turn one second. A native seat can need longer, so that second never ends here.
    sealed class NoGraceClock : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            base.CreateTimer(callback, state, dueTime == TimeSpan.FromSeconds(1) ? Timeout.InfiniteTimeSpan : dueTime, period);
    }

    static async Task<string> OutcomeAsync(Task<int> running)
    {
        try { return (await running.WaitAsync(StopBound)).ToString(); }
        catch (Exception e) when (e is InvalidOperationException or OperationCanceledException or ContractException) { return e.GetType().Name; }
    }

    static bool PausedByHost(AlphaRoomSnapshot room) => room.State is { State: PeerRoomState.Paused, StateReason: PeerReasons.HostStopped, OpenClaim: null };

    static async Task CheckStopEndsDispatchAsync(X509Certificate2 server, X509Certificate2 peer)
    {
        await using var fixture = new StopFixture();
        bool first = false;
        await fixture.StartRoomAsync(server, peer, new StandInServer(stop: async () =>
            first = await Task.WhenAny(fixture.Cancelled.Task, Task.Delay(TimeSpan.FromSeconds(15))) == fixture.Cancelled.Task));
        var running = fixture.RunAsync();
        await fixture.Entered.Task.WaitAsync(StopBound);
        fixture.App.Lifetime.StopApplication();
        string outcome = await OutcomeAsync(running);
        Check(first, "alpha host stop while the listener is still stopping: the turn in flight is cancelled at once");
        Check(outcome == "0" && fixture.Log.Unclean == 0 && fixture.Turns == 1 && PausedByHost(await fixture.RoomAsync()),
            $"alpha host stop while the listener is still stopping: no other turn starts, the room is paused hostStopped and the host exits 0 ({outcome})");
    }

    static async Task CheckStopDuringStartupAsync(X509Certificate2 server, X509Certificate2 peer)
    {
        await using var fixture = new StopFixture();
        await fixture.StartRoomAsync(server, peer, new StandInServer(async ct =>
        {
            await fixture.Entered.Task.WaitAsync(StopBound, CancellationToken.None);
            fixture.App.Lifetime.StopApplication();
            ct.ThrowIfCancellationRequested();
        }));
        string outcome = await OutcomeAsync(fixture.RunAsync());
        Check(outcome == "0" && fixture.Log.Unclean == 0 && fixture.Turns == 1 && PausedByHost(await fixture.RoomAsync()),
            $"alpha stop during startup: the room is paused hostStopped and the host exits 0 ({outcome})");
    }

    // Between turns: the pump is not started, so only its stop touches the store.
    static async Task CheckRefusedStopPauseAsync(X509Certificate2 server, X509Certificate2 peer)
    {
        await using var fixture = new StopFixture();
        await fixture.StartRoomAsync(server, peer, new StandInServer());
        using var other = fixture.Hold();
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var stopping = Task.Run(() => fixture.Pump.StopAsync(budget.Token));
        await Task.WhenAny(fixture.Log.Retried.Task, stopping).WaitAsync(StopBound);
        other.Close();
        Exception? refused = null;
        try { await stopping.WaitAsync(StopBound); } catch (ContractException e) { refused = e; }
        Check(refused is null && fixture.Log is { Retries: >= 1, Unclean: 0 } && PausedByHost(await fixture.RoomAsync()),
            "alpha host stop while another writer briefly holds the database: the pause is retried and lands, and the stop is clean");
    }

    // The scheduler stops as soon as the last turn is written, before the step that ends the room.
    static async Task CheckStopOfAFinishedRoomAsync(X509Certificate2 server, X509Certificate2 peer)
    {
        await using var fixture = new StopFixture { Result = Task.FromResult(new TurnResult(TurnStatus.Success, "A fixture answer.", new(3, 1), null, [])) };
        await fixture.StartRoomAsync(server, peer, new StandInServer());
        var owner = fixture.App.Services.GetRequiredService<Caller>();
        var rooms = fixture.App.Services.GetRequiredService<AlphaRooms>().Rooms;
        var room = await fixture.RoomAsync();
        int turns = 2 * room.Room.Participants.Length + 1;
        for (int i = 0; i < turns; i++) Check(await rooms.StepAsync(owner, room.Room.RoomId, default), $"alpha host stop after the last turn: turn {i + 1} runs");
        var done = await fixture.RoomAsync();
        fixture.App.Lifetime.StopApplication();
        string outcome = await OutcomeAsync(fixture.RunAsync());
        room = await fixture.RoomAsync();
        Check(done.State.State == PeerRoomState.Running && done.State.Items[^1] is { Item.Kind: PeerWorkKind.Synthesis, Status: TurnStatus.Success } &&
            outcome == "0" && fixture.Log.Unclean == 0 && fixture.Turns == turns && room.Events.Length == done.Events.Length + 1 &&
            room.State is { State: PeerRoomState.Completed, StateReason: PeerReasons.Quiescent },
            $"alpha host stop after the last turn: the room is completed, not paused, and the host exits 0 ({outcome}, {room.State.State}, {room.State.StateReason})");
    }

    // The Alpha pause is one transaction and carries the budget's token, so after the deadline it is rolled back, not written late.
    static async Task CheckLateStopPauseAsync(X509Certificate2 server, X509Certificate2 peer)
    {
        await using var fixture = new StopFixture();
        await fixture.StartRoomAsync(server, peer, new StandInServer());
        var before = await fixture.RoomAsync();
        using var other = fixture.Hold();
        using var budget = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
        var stopping = Task.Run(() => fixture.Pump.StopAsync(budget.Token));
        bool reported = await fixture.Log.ReportedWhileHeld() && !stopping.IsCompleted;
        other.Close();
        Exception? stopError = null;
        try { await stopping.WaitAsync(StopBound); } catch (Exception e) when (e is InvalidOperationException or OperationCanceledException) { stopError = e; }
        var after = await fixture.RoomAsync();
        Check(reported, "alpha host stop with the database held until just after the budget: the failure is reported at the deadline, while the store is still blocked");
        Check(stopError is InvalidOperationException && fixture.Log is { Unclean: 1, Retries: 0 } && after.State.State == PeerRoomState.Running && after.State.Version == before.State.Version,
            "alpha host stop with the database held until just after the budget: the stop is unsuccessful, reported once, and the room is unchanged");
    }

    // Another process holds the database when the seat confirms its stop, and for longer than one write waits.
    static async Task CheckRefusedOutcomeAsync(X509Certificate2 server, X509Certificate2 peer)
    {
        await using var fixture = new StopFixture();
        await fixture.StartRoomAsync(server, peer, new StandInServer());
        var running = fixture.RunAsync();
        await fixture.Entered.Task.WaitAsync(StopBound);
        using var other = fixture.Hold();
        fixture.App.Lifetime.StopApplication();
        await Task.WhenAny(fixture.Log.Retried.Task, running).WaitAsync(StopBound);
        other.Close();
        string outcome = await OutcomeAsync(running);
        var room = await fixture.RoomAsync();
        Check(outcome == "0" && fixture.Log.Unclean == 0 && PausedByHost(room) &&
            room.Events[^2..].Select(e => (e.Kind, e.Reason)).SequenceEqual([(PeerEventKind.Settled, PeerReasons.Interrupted), (PeerEventKind.Paused, PeerReasons.HostStopped)]) &&
            await fixture.HoldsAsync(room) is [],
            $"alpha host stop during a turn while another writer holds the database: the confirmed stop is written once, no account is held and the host exits 0 ({outcome})");
    }

    // The turn ended without an outcome that anyone could write. Trying again cannot help, so the stop does not use up its budget.
    static async Task CheckLostOutcomeAsync(X509Certificate2 server, X509Certificate2 peer)
    {
        await using var fixture = new StopFixture { InTurn = () => throw new OutOfMemoryException("fixed fixture") };
        await fixture.StartRoomAsync(server, peer, new StandInServer());
        string outcome = await OutcomeAsync(fixture.RunAsync());
        var room = await fixture.RoomAsync();
        Check(outcome == nameof(InvalidOperationException) && fixture.Log is { Unclean: 1, Retries: 1 } && room.State is { State: PeerRoomState.Running, OpenClaim: not null },
            $"alpha host stop with a claim that has no outcome: the stop is unsuccessful at once, and the claim is left to startup recovery ({outcome}, {fixture.Log.Retries} attempts)");
    }

    // The seat reports a limit or a sign-in failure while another process holds the database. The host stops before it is written.
    static async Task CheckRefusedLimitAsync(X509Certificate2 server, X509Certificate2 peer, TurnStatus status, string reason)
    {
        var result = new TaskCompletionSource<TurnResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var fixture = new StopFixture { Result = result.Task };
        await fixture.StartRoomAsync(server, peer, new StandInServer());
        var running = fixture.RunAsync();
        await fixture.Entered.Task.WaitAsync(StopBound);
        using var other = fixture.Hold();
        result.SetResult(new(status, null, new(3, 1), "provider.stop", []));
        await Task.WhenAny(fixture.Log.PassFailed.Task, running).WaitAsync(StopBound);
        bool open = (await fixture.RoomAsync()).State.OpenClaim is not null;
        fixture.App.Lifetime.StopApplication();
        other.Close();
        string outcome = await OutcomeAsync(running);
        var room = await fixture.RoomAsync();
        Check(open && outcome == "0" && fixture.Log.Unclean == 0 &&
            room.Events[^2..].Select(e => (e.Kind, e.Status, e.Reason)).SequenceEqual([(PeerEventKind.Settled, status, "provider.stop"), (PeerEventKind.Paused, null, reason)]) &&
            (await fixture.HoldsAsync(room)).SequenceEqual([status]),
            $"alpha host stop before a refused {status} is written: it is written as itself with its pause, the account is held and the host exits 0 ({outcome})");
    }

    // With held, another process also holds the database when the turn ends at last.
    static async Task CheckStopPastTheBudgetAsync(X509Certificate2 server, X509Certificate2 peer, bool held = false)
    {
        string label = "alpha host stop past the budget during a turn" + (held ? " that ends while another writer holds the database" : "");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var fixture = new StopFixture { Cleanup = release.Task };
        await fixture.StartRoomAsync(server, peer, new StandInServer(), TimeSpan.FromMilliseconds(250));
        var running = fixture.RunAsync();
        await fixture.Entered.Task.WaitAsync(StopBound);
        fixture.App.Lifetime.StopApplication();
        bool reported = await Task.WhenAny(fixture.Log.Failed.Task, running, Task.Delay(TimeSpan.FromSeconds(15))) == fixture.Log.Failed.Task;
        // Nothing but the turn can end this wait: the production bound is 13 minutes.
        bool kept = !running.IsCompleted;
        using (var other = held ? fixture.Hold() : null)
        {
            release.SetResult();
            if (held) await Task.WhenAny(fixture.Log.Retried.Task, running).WaitAsync(StopBound);
        }
        string outcome = await OutcomeAsync(running);
        var room = await fixture.RoomAsync();
        Check(reported && kept, $"{label}: the failure is reported at the deadline, and the host keeps its store while the turn settles");
        Check(outcome == nameof(InvalidOperationException) && fixture.Log.Unclean == 1 &&
            room.State is { State: PeerRoomState.Paused, StateReason: PeerReasons.TurnUnknown, OpenClaim: null } &&
            room.Events.Single(e => e.Kind == PeerEventKind.Settled) is { Status: TurnStatus.Unknown, Reason: "runtime.cleanup_unverified" },
            $"{label}: the Unknown and its pause are durable before the failed stop ends the run ({outcome})");
    }

    // A request body that keeps arriving, fast enough for Kestrel and for much longer than the stop budget.
    sealed class SlowBody : HttpContent
    {
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal SlowBody() => Headers.ContentType = new MediaTypeHeaderValue("application/json");
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            while (true)
            {
                await stream.WriteAsync(new byte[512]);
                await stream.FlushAsync();
                Started.TrySetResult();
                await Task.Delay(250);
            }
        }
        protected override bool TryComputeLength(out long length) { length = 65536; return true; }
    }

    // The real Kestrel. Both schedulers use the same listener.
    static async Task CheckRequestStillArrivingAsync(X509Certificate2 server, X509Certificate2 peer)
    {
        const string label = "alpha host stop while an operator request is still arriving";
        using var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        int port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        reservation.Stop();
        await using var fixture = new StopFixture();
        await fixture.StartRoomAsync(server, peer, null, TimeSpan.FromSeconds(12), port);
        var running = fixture.RunAsync();
        await fixture.Entered.Task.WaitAsync(StopBound);
        using var http = Integration.Client(new Uri($"https://127.0.0.1:{port}/"), server, peer);
        http.Timeout = Timeout.InfiniteTimeSpan;
        using var body = new SlowBody();
        using var request = new HttpRequestMessage(HttpMethod.Post, Rooms) { Content = body };
        // The body starts once the endpoint asks for it, so the request is open when the stop comes.
        request.Headers.ExpectContinue = true;
        var sending = http.SendAsync(request);
        await Task.WhenAny(body.Started.Task, sending).WaitAsync(StopBound);
        Check(!sending.IsCompleted, $"{label}: the request is open");
        fixture.App.Lifetime.StopApplication();
        await Task.WhenAny(fixture.Cancelled.Task, sending).WaitAsync(StopBound);
        bool first = fixture.Cancelled.Task.IsCompleted && !sending.IsCompleted;
        string outcome = await OutcomeAsync(running);
        try { (await sending.WaitAsync(StopBound)).Dispose(); } catch (HttpRequestException) { }
        Check(first, $"{label}: the turn in flight is cancelled at once, not after the request");
        Check(outcome == "0" && fixture.Log.Unclean == 0 && fixture.Turns == 1 && PausedByHost(await fixture.RoomAsync()),
            $"{label}: the request is dropped within the budget, the room is paused hostStopped and the host exits 0 ({outcome})");
    }
}
