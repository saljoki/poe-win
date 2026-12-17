using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Poe.Collaboration.Engine.Peer;
using Poe.Collaboration.Store;
using Poe.Contracts;
using Poe.Providers;
using Poe.Runtime.Windows.Collaboration;
using PoeWin;

// #176 owner decision: verified owner release of usage and sign-in account holds on the operator-certificate route.
// Fixture seats stand in for native seats: each is bound to a real A02 SeatUsageHoldFile in a temporary directory and to
// a stub status that never launches anything. No provider, account or network is used.
internal static class AlphaHostHoldChecks
{
    const string Holds = AlphaRoomsEndpoints.Prefix + "/account-holds";
    const string Release = Holds + "/release";
    const string Authority = "127.0.0.1:8741";
    const string Origin = "https://" + Authority;
    static readonly SeatHoldKey CodexKey = SeatHoldKey.Create(NativeSeatProvider.Codex, "S-1-5-21-100-200-300-1001");
    static readonly SeatHoldKey ClaudeKey = SeatHoldKey.Create(NativeSeatProvider.Claude, "S-1-5-21-100-200-300-1001");
    static readonly SeatHoldKey OtherKey = SeatHoldKey.Create(NativeSeatProvider.Codex, "S-1-5-21-100-200-300-1002");
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static async Task Run(X509Certificate2 server, X509Certificate2 peer, X509Certificate2 stranger, bool listener)
    {
        await CheckInertWithoutSeatsAsync(server, peer);
        await CheckUsageReleaseAsync(server, peer, stranger);
        await CheckPartialWriteAsync(server, peer);
        await CheckSignInReleaseAsync(server, peer);
        await CheckUnknownStaysAsync(server, peer);
        await CheckWrongAccountAsync(server, peer);
        await CheckInterruptedRequestAsync(server, peer);
        if (listener) await CheckMutualTlsAsync(server, peer, stranger);
    }

    static RoomsPilot.Options Options(X509Certificate2 server, X509Certificate2 peer, int port = 8741) =>
        new(true, port, server.GetCertHashString(HashAlgorithmName.SHA256), peer.GetCertHashString(HashAlgorithmName.SHA256),
            ConfigVersion: 2, Features: new(AlphaRoom: true));

    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("FAIL " + message);
        Console.WriteLine("PASS " + message);
    }

    static async Task ExpectCode(ErrorCode expected, string message, Func<Task> operation)
    {
        try { await operation(); }
        catch (ContractException e) when (e.Code == expected) { Check(true, message); return; }
        catch (ContractException e) { throw new InvalidOperationException($"FAIL {message}: got {e.Code}, expected {expected}"); }
        throw new InvalidOperationException($"FAIL {message}: expected {expected}");
    }

    sealed class HoldClock : TimeProvider
    {
        long ticks = DateTimeOffset.UtcNow.UtcTicks;
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref ticks), TimeSpan.Zero);
        public void Advance(TimeSpan by) => Interlocked.Add(ref ticks, by.Ticks);
    }

    // A native seat's status without a launcher. Like A02's GatedSeat, a Ready seat reports its A02 record: held is
    // UsageHeld, an unended launch is Unknown and an unreadable record is held.
    sealed class StubSeat(Guid agentId, SeatHoldKey key, string directory, TimeProvider clock) : INativeSeat
    {
        public NativeSeatAvailability Availability = NativeSeatAvailability.Ready;
        public bool Throws;
        public Guid AgentId => agentId;
        public NativeSeatProvider Provider => key.Provider;
        public SeatHoldKey HoldKey => key;

        public Task<NativeSeatStatus> StatusAsync(CancellationToken cancellation)
        {
            if (Throws) throw new IOException("Fixture status fault.");
            var availability = Availability;
            if (availability == NativeSeatAvailability.Ready)
            {
                try
                {
                    var state = SeatUsageHoldFile.Open(directory, key, clock).Read();
                    availability = state.Held ? NativeSeatAvailability.UsageHeld
                        : state.Pending.Count != 0 ? NativeSeatAvailability.Unknown : NativeSeatAvailability.Ready;
                }
                catch (Exception) { availability = NativeSeatAvailability.UsageHeld; }
            }
            return Task.FromResult(new NativeSeatStatus(agentId, key.Provider, availability,
                availability == NativeSeatAvailability.Ready ? null : "fixture.status"));
        }

        public Task<AgentRegistration> DiscoverAsync(CancellationToken cancellation) => throw new NotSupportedException();
        public Task<ProviderHealth> HealthAsync(CancellationToken cancellation) => throw new NotSupportedException();
        public Task<TurnResult> InvokeAsync(TurnRequest request, CancellationToken cancellation) => throw new NotSupportedException();
    }

    // The production NativeSeatAccount with a count of A02 clearances and optional faults.
    sealed class TrackedSeat(StubSeat stub, string directory, TimeProvider clock) : IAlphaSeatAccount
    {
        readonly NativeSeatAccount inner = new(stub, directory, clock);
        public StubSeat Stub => stub;
        public int Clears;
        public bool ClearFails, ClearIgnored;
        public Action? AfterClear;
        public Guid AgentId => inner.AgentId;
        public SeatHoldKey Key => inner.Key;
        public Task<NativeSeatStatus> StatusAsync(CancellationToken cancellation) => inner.StatusAsync(cancellation);
        public SeatUsageHoldState ReadUsageHold() => inner.ReadUsageHold();
        public void ClearUsageHold(SeatHoldClearance clearance)
        {
            Clears++;
            if (ClearFails) throw new IOException("Fixture clearance fault.");
            if (!ClearIgnored) inner.ClearUsageHold(clearance);
            AfterClear?.Invoke();
        }
        public SeatUsageHoldState Record() => SeatUsageHoldFile.Open(directory, Key).Read();
    }

    // Fixture adapters whose scripted stops behave like A02's seat: UsageLimited latches the A02 hold, AuthRequired marks
    // the seat signed out, Unknown leaves the A02 launch unended.
    sealed class Bench : IDisposable
    {
        public readonly string Data = Integration.PrivateDirectory();
        public readonly string Directory = System.IO.Directory.CreateTempSubdirectory("poe-seat-holds-").FullName;
        public readonly HoldClock Clock = new();
        public readonly List<TrackedSeat> Seats = [];
        public readonly Dictionary<Guid, Queue<TurnStatus>> Stops = [];
        public readonly Guid LaunchOwner = Guid.NewGuid();
        public bool LeaveUnended;
        public int Launches;

        public TrackedSeat Bind(int fixture, SeatHoldKey key)
        {
            if (Seats.All(s => s.Key != key)) SeatUsageHoldFile.Initialize(Directory, key);
            var seat = new TrackedSeat(new StubSeat(AlphaRooms.FixtureAgent(fixture), key, Directory, Clock), Directory, Clock);
            Seats.Add(seat);
            return seat;
        }

        public void Stop(Guid agent, TurnStatus status)
        {
            if (!Stops.TryGetValue(agent, out var queue)) Stops[agent] = queue = new();
            queue.Enqueue(status);
        }

        public Task<WebApplication> BuildAsync(X509Certificate2 server, X509Certificate2 peer,
            Microsoft.AspNetCore.Hosting.Server.IServer? listener = null, int port = 8741) =>
            RoomsPilot.BuildAsync(Options(server, peer, port), server, Data, listenerOverride: listener,
                alphaHooks: new(a => new Scripted(a, this), Clock: Clock, SeatAccounts: Seats));

        public void Dispose()
        {
            System.IO.Directory.Delete(Data, true);
            System.IO.Directory.Delete(Directory, true);
        }

        sealed class Scripted(IProviderAdapter inner, Bench bench) : IProviderAdapter
        {
            public Task<AgentRegistration> DiscoverAsync(CancellationToken ct) => inner.DiscoverAsync(ct);
            public Task<ProviderHealth> HealthAsync(CancellationToken ct) => inner.HealthAsync(ct);
            public Task<TurnResult> InvokeAsync(TurnRequest request, CancellationToken ct)
            {
                Interlocked.Increment(ref bench.Launches);
                if (!bench.Stops.TryGetValue(request.AgentId, out var queue) || !queue.TryDequeue(out var status))
                    return inner.InvokeAsync(request, ct);
                var seat = bench.Seats.FirstOrDefault(s => s.AgentId == request.AgentId);
                if (seat is not null)
                {
                    var record = SeatUsageHoldFile.Open(bench.Directory, seat.Key, bench.Clock);
                    var launch = Guid.NewGuid();
                    if (record.TryBegin(bench.LaunchOwner, launch) != SeatUsageAdmission.Admitted)
                        throw new InvalidOperationException("Fixture seat was not admitted.");
                    // Another launch on the account that never ended, e.g. an Unknown elsewhere.
                    if (bench.LeaveUnended) record.TryBegin(bench.LaunchOwner, Guid.NewGuid());
                    if (status == TurnStatus.AuthRequired) seat.Stub.Availability = NativeSeatAvailability.AuthRequired;
                    if (status != TurnStatus.Unknown) record.End(launch, status == TurnStatus.UsageLimited);
                }
                return Task.FromResult(new TurnResult(status, null, null, "fixture.stop", []));
            }
        }
    }

    // In-memory dispatch through the real route, filter and authentication.
    static async Task<(int Status, JsonElement Data)> Send(AlphaHostChecks.InMemoryServer listener, X509Certificate2 certificate,
        string path, object? body = null, string? origin = Origin, string? control = "1")
    {
        var http = new DefaultHttpContext();
        http.Connection.RemoteIpAddress = IPAddress.Loopback;
        http.Connection.ClientCertificate = certificate;
        http.Request.Method = body is null ? "GET" : "POST";
        http.Request.Scheme = "https";
        http.Request.Host = new(Authority);
        http.Request.Path = path;
        if (origin != null) http.Request.Headers.Origin = origin;
        if (control != null) http.Request.Headers["X-Poe-Operator"] = control;
        using var input = body is null ? null : new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new { schemaVersion = 1, data = body }, Json));
        if (input is not null)
        {
            http.Request.Body = input;
            http.Request.ContentLength = input.Length;
            http.Request.ContentType = "application/json";
        }
        using var response = new MemoryStream();
        http.Response.Body = response;
        await listener.Dispatch(http.Features);
        if (http.Response.Headers.CacheControl != "no-store") throw new InvalidOperationException("FAIL account-hold response is cacheable");
        using var json = JsonDocument.Parse(response.ToArray());
        return (http.Response.StatusCode, json.RootElement.GetProperty("data").Clone());
    }

    static object Request(Guid key, SeatHoldKey account, AlphaAccountHold hold, DateTimeOffset? reset = null, bool? signedIn = null,
        string? reason = null) => new
    {
        idempotencyKey = key, accountKey = account.Id, roomId = hold.RoomId, sequence = hold.Sequence,
        reason = reason ?? (hold.Reason == AlphaHoldReason.UsageLimited ? "usageLimited" : "authRequired"),
        limitResetObservedUtc = reset, signInConfirmed = signedIn
    };

    static async Task<AlphaRoomSnapshot> RunUntilStoppedAsync(AlphaRooms host, Caller owner, Guid[] agents, bool pump)
    {
        var draft = await host.CreateAsync(owner, Guid.NewGuid(), "Hold fixture", "Compare two fixture designs.",
            [.. agents.Select((a, i) => new Participant(a, $"Role {i + 1}"))], 5, default);
        var started = await host.Rooms.CommandAsync(owner, draft.Room.RoomId, draft.State.Version, Guid.NewGuid(), AlphaRoomCommand.Start, null, default);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        for (;;)
        {
            if (!pump) await host.Rooms.StepAsync(owner, started.Room.RoomId, default);
            var room = await host.Rooms.GetAsync(owner, started.Room.RoomId, default);
            if (room.State.State != PeerRoomState.Running && !room.State.OpenClaim.HasValue) return room;
            await Task.Delay(20, timeout.Token);
        }
    }

    static async Task<AlphaAccountHold> HoldOf(AlphaRooms host, Caller owner, SeatHoldKey key) =>
        (await ((AlphaRoomService)host.Rooms).GetAccountHoldsAsync(owner, AlphaAccounts.FromHoldKey(key.Id), default)).Single();

    static async Task<bool> Selectable(AlphaRooms host, Caller owner, Guid agent) =>
        (await host.AgentsAsync(owner, default)).Single(a => a.Id == agent).Selectable;

    static async Task CheckInertWithoutSeatsAsync(X509Certificate2 server, X509Certificate2 peer)
    {
        string data = Integration.PrivateDirectory();
        try
        {
            var listener = new AlphaHostChecks.InMemoryServer();
            await using var app = await RoomsPilot.BuildAsync(Options(server, peer), server, data, listenerOverride: listener);
            await app.StartAsync();
            var owner = app.Services.GetRequiredService<Caller>();
            var host = app.Services.GetRequiredService<AlphaRooms>();
            var list = await Send(listener, peer, Holds);
            var fake = new AlphaAccountHold(Guid.Empty, Guid.Empty, Guid.NewGuid(), 3, AlphaHoldReason.UsageLimited, DateTimeOffset.UnixEpoch);
            var post = await Send(listener, peer, Release, Request(Guid.NewGuid(), CodexKey, fake, DateTimeOffset.UtcNow));
            Check(list.Status == 200 && list.Data.GetProperty("accounts").GetArrayLength() == 0 && post.Status == 404,
                "hold recovery: production composes no native seat account, so the route lists none and releases nothing");
            await ExpectCode(ErrorCode.Unauthorized, "hold recovery: a non-owner cannot list account holds",
                () => host.Holds.ListAsync(new Caller(Guid.NewGuid()), default));
            await app.StopAsync();
        }
        finally { Directory.Delete(data, true); }
    }

    static async Task CheckUsageReleaseAsync(X509Certificate2 server, X509Certificate2 peer, X509Certificate2 stranger)
    {
        using var bench = new Bench();
        var seat = bench.Bind(0, CodexKey);
        Guid agent = seat.AgentId, partner = AlphaRooms.FixtureAgent(1);
        AlphaAccountHold hold;
        Guid key = Guid.NewGuid();
        long releaseSequence;
        var listener = new AlphaHostChecks.InMemoryServer();
        await using (var app = await bench.BuildAsync(server, peer, listener))
        {
            await app.StartAsync();
            var owner = app.Services.GetRequiredService<Caller>();
            var host = app.Services.GetRequiredService<AlphaRooms>();
            bench.Stop(agent, TurnStatus.UsageLimited);
            var room = await RunUntilStoppedAsync(host, owner, [agent, partner], pump: true);
            hold = await HoldOf(host, owner, CodexKey);
            int launches = bench.Launches;
            var listed = await Send(listener, peer, Holds);
            var account = listed.Data.GetProperty("accounts").EnumerateArray().Single();
            var shown = account.GetProperty("holds").EnumerateArray().Single();
            Check(hold.Reason == AlphaHoldReason.UsageLimited && seat.Record().Held && !await Selectable(host, owner, agent) &&
                account.GetProperty("accountKey").GetString() == CodexKey.Id && account.GetProperty("provider").GetString() == "codex" &&
                account.GetProperty("seat").GetProperty("usageHold").GetString() == "held" &&
                account.GetProperty("seat").GetProperty("availability").GetString() == "usageHeld" &&
                shown.GetProperty("reason").GetString() == "usageLimited" && shown.GetProperty("sequence").GetInt64() == hold.Sequence &&
                shown.GetProperty("releasable").GetBoolean() && shown.GetProperty("blockedReason").ValueKind == JsonValueKind.Null,
                "hold recovery (usage): the operator route shows the held account, its settlement and the A02 hold");

            bench.Clock.Advance(TimeSpan.FromSeconds(30));
            var now = bench.Clock.GetUtcNow();
            var valid = Request(key, CodexKey, hold, now.AddSeconds(-5));
            async Task Refused(int status, string check, object body, X509Certificate2? certificate = null, string? origin = Origin,
                string? control = "1")
            {
                var result = await Send(listener, certificate ?? peer, Release, body, origin, control);
                Check(result.Status == status && seat.Record().Held && seat.Clears == 0 && !await Selectable(host, owner, agent) &&
                    await HoldOf(host, owner, CodexKey) == hold,
                    $"hold recovery (usage) refuses {check} with HTTP {status} and leaves both holds");
            }
            await Refused(401, "the wrong operator certificate", valid, certificate: stranger);
            await Refused(403, "a foreign Origin", valid, origin: "https://127.0.0.1:1");
            await Refused(403, "a missing Origin", valid, origin: null);
            await Refused(403, "a missing operator intent header", valid, control: null);
            await Refused(403, "an early reset", Request(key, CodexKey, hold, hold.HeldUtc.AddSeconds(-1)));
            await Refused(403, "a reset at the hold time", Request(key, CodexKey, hold, hold.HeldUtc));
            await Refused(403, "a future reset", Request(key, CodexKey, hold, now.AddMinutes(1)));
            await Refused(403, "a missing reset", Request(key, CodexKey, hold));
            await Refused(400, "a sign-in attestation on a usage hold", Request(key, CodexKey, hold, now, signedIn: true));
            await Refused(400, "an Unknown reason", Request(key, CodexKey, hold, now, reason: "unknown"));
            await Refused(404, "an account key the host has not enrolled", Request(key, OtherKey, hold, now));
            await Refused(404, "a sequence that is not a hold", Request(key, CodexKey, hold with { Sequence = hold.Sequence + 1 }, now));
            await ExpectCode(ErrorCode.Unauthorized, "hold recovery (usage) refuses a non-owner caller",
                () => host.Holds.ReleaseAsync(new Caller(Guid.NewGuid()), key,
                    new(CodexKey.Id, hold.RoomId, hold.Sequence, hold.Reason, now), default));

            var released = await Send(listener, peer, Release, valid);
            releaseSequence = released.Data.GetProperty("release").GetProperty("sequence").GetInt64();
            Check(released.Status == 200 && seat.Clears == 1 && seat.Record() is { Held: false, Pending.Count: 0 } &&
                await host.Holds.ListAsync(owner, default) is [{ Holds.Length: 0, Releases.Length: 1 }] &&
                released.Data.GetProperty("account").GetProperty("seat").GetProperty("availability").GetString() == "ready" &&
                await Selectable(host, owner, agent),
                "hold recovery (usage) clears the A02 seat hold, appends the release and re-admits the account");
            var replay = await Send(listener, peer, Release, valid);
            Check(replay.Status == 200 && seat.Clears == 1 &&
                replay.Data.GetProperty("release").GetProperty("sequence").GetInt64() == releaseSequence,
                "hold recovery (usage): a duplicate request returns the original release without clearing again");
            var changed = await Send(listener, peer, Release, Request(key, CodexKey, hold, now.AddSeconds(-4)));
            var stale = await Send(listener, peer, Release, Request(Guid.NewGuid(), CodexKey, hold, now.AddSeconds(-5)));
            Check(changed.Status == 409 && stale.Status == 409 && seat.Clears == 1,
                "hold recovery (usage): a changed retry conflicts and a stale release of a released hold is refused");

            // No replay of interrupted work: the held room stays cancel-only and nothing is dispatched for it.
            var held = await host.Rooms.GetAsync(owner, room.Room.RoomId, default);
            await host.Rooms.StepAsync(owner, room.Room.RoomId, default);
            Check((await host.AllowedActionsAsync(held, default, null)).SequenceEqual(["cancel"]) && bench.Launches == launches,
                "hold recovery (usage): the room that stopped is not resumed and its interrupted turn is never replayed");
            await host.Rooms.CommandAsync(owner, room.Room.RoomId, held.State.Version, Guid.NewGuid(), AlphaRoomCommand.Cancel, null, default);
            await app.StopAsync();
        }

        await using (var app = await bench.BuildAsync(server, peer, listener = new()))
        {
            await app.StartAsync();
            var owner = app.Services.GetRequiredService<Caller>();
            var host = app.Services.GetRequiredService<AlphaRooms>();
            var list = await host.Holds.ListAsync(owner, default);
            Check(list is [{ Holds.Length: 0, Releases: [var record] }] && record.Sequence == releaseSequence &&
                record.LimitResetObservedUtc is not null && record.SeatHoldClearedUtc is not null && await Selectable(host, owner, agent),
                "hold recovery (usage): the release and its evidence survive a host restart");

            // A new limit holds the account again; the earlier release never reaches it.
            bench.Clock.Advance(TimeSpan.FromSeconds(30));
            bench.Stop(agent, TurnStatus.UsageLimited);
            var room = await RunUntilStoppedAsync(host, owner, [agent, partner], pump: true);
            var newer = await HoldOf(host, owner, CodexKey);
            var old = await Send(listener, peer, Release, Request(Guid.NewGuid(), CodexKey, hold, bench.Clock.GetUtcNow()));
            Check(newer.RoomId == room.Room.RoomId && seat.Record().Held && !await Selectable(host, owner, agent) && old.Status == 409,
                "hold recovery (usage): a new limit after release holds the account again and the old hold cannot be named");
            bench.Clock.Advance(TimeSpan.FromSeconds(30));
            var again = await Send(listener, peer, Release, Request(Guid.NewGuid(), CodexKey, newer, bench.Clock.GetUtcNow().AddSeconds(-1)));
            Check(again.Status == 200 && seat.Clears == 2 && !seat.Record().Held && await Selectable(host, owner, agent),
                "hold recovery (usage): the new hold is released by its own verified request");
            var stopped = await host.Rooms.GetAsync(owner, room.Room.RoomId, default);
            await host.Rooms.CommandAsync(owner, room.Room.RoomId, stopped.State.Version, Guid.NewGuid(), AlphaRoomCommand.Cancel, null, default);
            await app.StopAsync();
        }
    }

    static async Task CheckPartialWriteAsync(X509Certificate2 server, X509Certificate2 peer)
    {
        using var bench = new Bench();
        var seat = bench.Bind(0, CodexKey);
        Guid agent = seat.AgentId, partner = AlphaRooms.FixtureAgent(1);
        AlphaAccountHold hold;
        var key = Guid.NewGuid();
        object request;
        var listener = new AlphaHostChecks.InMemoryServer();
        await using (var app = await bench.BuildAsync(server, peer, listener))
        {
            await app.StartAsync();
            var owner = app.Services.GetRequiredService<Caller>();
            var host = app.Services.GetRequiredService<AlphaRooms>();
            bench.Stop(agent, TurnStatus.UsageLimited);
            var room = await RunUntilStoppedAsync(host, owner, [agent, partner], pump: true);
            await host.Rooms.CommandAsync(owner, room.Room.RoomId, room.State.Version, Guid.NewGuid(), AlphaRoomCommand.Cancel, null, default);
            hold = await HoldOf(host, owner, CodexKey);
            bench.Clock.Advance(TimeSpan.FromSeconds(30));
            request = Request(key, CodexKey, hold, bench.Clock.GetUtcNow().AddSeconds(-1));

            // The A02 write fails: nothing is released.
            seat.ClearFails = true;
            var failed = await Send(listener, peer, Release, request);
            seat.ClearFails = false;
            Check(failed.Status == 503 && seat.Record().Held && await HoldOf(host, owner, CodexKey) == hold && !await Selectable(host, owner, agent),
                "hold recovery (partial): a failed A02 clearance leaves both holds and admission closed");

            // A02 returns but its record still reads held: the fresh read refuses the store write.
            seat.ClearIgnored = true;
            var unverified = await Send(listener, peer, Release, request);
            seat.ClearIgnored = false;
            Check(unverified.Status == 503 && seat.Clears == 2 && seat.Record().Held && await HoldOf(host, owner, CodexKey) == hold &&
                !await Selectable(host, owner, agent),
                "hold recovery (partial): the store is released only after a fresh read shows the A02 hold clear");

            // The A02 write succeeds and the store write fails: admission stays closed.
            using (var blocker = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(bench.Data, "rooms.sqlite"), Pooling = false }.ToString()))
            {
                blocker.Open();
                using (var begin = blocker.CreateCommand()) { begin.CommandText = "BEGIN IMMEDIATE"; begin.ExecuteNonQuery(); }
                var interrupted = await Send(listener, peer, Release, request);
                Check(interrupted.Status == 503 && seat.Clears == 3 && !seat.Record().Held && await HoldOf(host, owner, CodexKey) == hold &&
                    !await Selectable(host, owner, agent),
                    "hold recovery (partial): a store fault after the A02 clearance keeps the store hold and admission closed");
                await ExpectCode(ErrorCode.Denied, "hold recovery (partial): a new room on the half-released account is refused",
                    () => host.CreateAsync(owner, Guid.NewGuid(), "Blocked", "Brief", [new(agent, "A"), new(partner, "B")], 5, default));
                using var rollback = blocker.CreateCommand();
                rollback.CommandText = "ROLLBACK";
                rollback.ExecuteNonQuery();
            }
            await app.StopAsync();
        }

        // Restart between the two writes: the store still holds the account until the owner retries.
        await using (var app = await bench.BuildAsync(server, peer, listener = new()))
        {
            await app.StartAsync();
            var owner = app.Services.GetRequiredService<Caller>();
            var host = app.Services.GetRequiredService<AlphaRooms>();
            Check(!seat.Record().Held && await HoldOf(host, owner, CodexKey) == hold && !await Selectable(host, owner, agent) &&
                (await host.AgentsAsync(owner, default)).Single(a => a.Id == agent).Reason == "usageHeld",
                "hold recovery (partial): after a restart between the writes the account is still held");
            var retried = await Send(listener, peer, Release, request);
            Check(retried.Status == 200 && seat.Clears == 4 && await Selectable(host, owner, agent) &&
                (await host.Holds.ListAsync(owner, default)) is [{ Holds.Length: 0, Releases.Length: 1 }],
                "hold recovery (partial): retrying the same request completes both writes once");
            await app.StopAsync();
        }
    }

    static async Task CheckSignInReleaseAsync(X509Certificate2 server, X509Certificate2 peer)
    {
        using var bench = new Bench();
        var seat = bench.Bind(0, CodexKey);
        Guid agent = seat.AgentId, partner = AlphaRooms.FixtureAgent(1);
        var listener = new AlphaHostChecks.InMemoryServer();
        AlphaAccountHold hold;
        await using (var app = await bench.BuildAsync(server, peer, listener))
        {
            await app.StartAsync();
            var owner = app.Services.GetRequiredService<Caller>();
            var host = app.Services.GetRequiredService<AlphaRooms>();
            bench.Stop(agent, TurnStatus.AuthRequired);
            var room = await RunUntilStoppedAsync(host, owner, [agent, partner], pump: true);
            await host.Rooms.CommandAsync(owner, room.Room.RoomId, room.State.Version, Guid.NewGuid(), AlphaRoomCommand.Cancel, null, default);
            hold = await HoldOf(host, owner, CodexKey);
            var listed = (await host.Holds.ListAsync(owner, default)).Single();
            Check(hold.Reason == AlphaHoldReason.AuthRequired && listed.Holds.Single() is { Releasable: false, BlockedReason: "seat.not_ready" } &&
                listed.Seat.Availability == "authRequired" && !await Selectable(host, owner, agent),
                "hold recovery (sign-in): the account is held and shown not ready until the seat signs in");

            bench.Clock.Advance(TimeSpan.FromSeconds(30));
            async Task Refused(int status, string check, object body)
            {
                var result = await Send(listener, peer, Release, body);
                Check(result.Status == status && await HoldOf(host, owner, CodexKey) == hold && seat.Clears == 0 && !await Selectable(host, owner, agent),
                    $"hold recovery (sign-in) refuses {check} with HTTP {status}");
            }
            await Refused(403, "a missing sign-in confirmation", Request(Guid.NewGuid(), CodexKey, hold));
            await Refused(403, "a false sign-in confirmation", Request(Guid.NewGuid(), CodexKey, hold, signedIn: false));
            await Refused(400, "a reset attestation on a sign-in hold", Request(Guid.NewGuid(), CodexKey, hold, bench.Clock.GetUtcNow(), signedIn: true));
            await Refused(409, "a seat that still reports AuthRequired", Request(Guid.NewGuid(), CodexKey, hold, signedIn: true));
            seat.Stub.Availability = NativeSeatAvailability.Unavailable;
            await Refused(409, "a seat that reports Unavailable", Request(Guid.NewGuid(), CodexKey, hold, signedIn: true));
            seat.Stub.Availability = NativeSeatAvailability.Ready;
            seat.Stub.Throws = true;
            await Refused(503, "a seat whose status cannot be read", Request(Guid.NewGuid(), CodexKey, hold, signedIn: true));
            seat.Stub.Throws = false;
            await app.StopAsync();
        }

        // The owner signs the seat account in and restarts the host; A02's seat then reports a fresh Ready.
        await using (var app = await bench.BuildAsync(server, peer, listener = new()))
        {
            await app.StartAsync();
            var owner = app.Services.GetRequiredService<Caller>();
            var host = app.Services.GetRequiredService<AlphaRooms>();
            Check(await HoldOf(host, owner, CodexKey) == hold && !await Selectable(host, owner, agent),
                "hold recovery (sign-in): a restart alone does not release the hold");
            var released = await Send(listener, peer, Release, Request(Guid.NewGuid(), CodexKey, hold, signedIn: true));
            var record = (await host.Holds.ListAsync(owner, default)).Single().Releases.Single();
            Check(released.Status == 200 && seat.Clears == 0 && record.SignInConfirmed && record.ReadyObservedUtc is not null &&
                record.SeatHoldClearedUtc is null && await Selectable(host, owner, agent),
                "hold recovery (sign-in) records the confirmation and a fresh Ready, and re-admits the account");

            // Re-admission checks Ready again: a seat signed out after the release cannot start.
            var draft = await host.CreateAsync(owner, Guid.NewGuid(), "Readmit", "Compare two fixture designs.",
                [new(agent, "A"), new(partner, "B")], 5, default);
            seat.Stub.Availability = NativeSeatAvailability.AuthRequired;
            await ExpectCode(ErrorCode.Denied, "hold recovery (sign-in): Start refuses a bound seat that is not Ready",
                () => host.Rooms.CommandAsync(owner, draft.Room.RoomId, draft.State.Version, Guid.NewGuid(), AlphaRoomCommand.Start, null, default));
            Check(!(await host.AllowedActionsAsync(draft, default, null)).Contains("start") && !await Selectable(host, owner, agent),
                "hold recovery (sign-in): an unready bound seat is not offered for Start or selection");
            seat.Stub.Availability = NativeSeatAvailability.Ready;
            var started = await host.Rooms.CommandAsync(owner, draft.Room.RoomId, draft.State.Version, Guid.NewGuid(), AlphaRoomCommand.Start, null, default);
            Check(started.State.State == PeerRoomState.Running, "hold recovery (sign-in): a Ready seat starts again");
            await app.StopAsync();
        }
    }

    static async Task CheckUnknownStaysAsync(X509Certificate2 server, X509Certificate2 peer)
    {
        using var bench = new Bench();
        var seat = bench.Bind(0, CodexKey);
        var limited = bench.Bind(2, ClaudeKey);
        Guid agent = seat.AgentId, partner = AlphaRooms.FixtureAgent(1);
        var listener = new AlphaHostChecks.InMemoryServer();
        await using var app = await bench.BuildAsync(server, peer, listener);
        await app.StartAsync();
        var owner = app.Services.GetRequiredService<Caller>();
        var host = app.Services.GetRequiredService<AlphaRooms>();
        bench.Stop(agent, TurnStatus.Unknown);
        var room = await RunUntilStoppedAsync(host, owner, [agent, partner], pump: true);
        await host.Rooms.CommandAsync(owner, room.Room.RoomId, room.State.Version, Guid.NewGuid(), AlphaRoomCommand.Cancel, null, default);
        var hold = await HoldOf(host, owner, CodexKey);
        bench.Clock.Advance(TimeSpan.FromSeconds(30));
        var now = bench.Clock.GetUtcNow();
        var usage = await Send(listener, peer, Release, Request(Guid.NewGuid(), CodexKey, hold, now, reason: "usageLimited"));
        var signIn = await Send(listener, peer, Release, Request(Guid.NewGuid(), CodexKey, hold, signedIn: true, reason: "authRequired"));
        var view = (await host.Holds.ListAsync(owner, default)).Single(a => a.AccountKey == CodexKey.Id);
        Check(hold.Reason == AlphaHoldReason.Unknown && usage.Status == 403 && signIn.Status == 403 && seat.Clears == 0 &&
            seat.Record().Pending.Count == 1 && view.Holds.Single() is { Reason: "unknown", Releasable: false, BlockedReason: "hold.unknown" } &&
            view.Seat.UsageHold == "unended" && await HoldOf(host, owner, CodexKey) == hold,
            "hold recovery: Unknown stays held, and its unended A02 launch is never cleared by this route");

        // A usage hold whose A02 record also has an unended launch is Unknown on the seat: refused before any clearance.
        bench.Stop(limited.AgentId, TurnStatus.UsageLimited);
        bench.LeaveUnended = true;
        var other = await RunUntilStoppedAsync(host, owner, [limited.AgentId, partner], pump: true);
        await host.Rooms.CommandAsync(owner, other.Room.RoomId, other.State.Version, Guid.NewGuid(), AlphaRoomCommand.Cancel, null, default);
        var limit = await HoldOf(host, owner, ClaudeKey);
        bench.Clock.Advance(TimeSpan.FromSeconds(30));
        var refused = await Send(listener, peer, Release, Request(Guid.NewGuid(), ClaudeKey, limit, bench.Clock.GetUtcNow()));
        Check(refused.Status == 403 && limited.Clears == 0 && limited.Record() is { Held: true, Pending.Count: 1 } &&
            (await host.Holds.ListAsync(owner, default)).Single(a => a.AccountKey == ClaudeKey.Id).Holds.Single().BlockedReason == "seat.unended_launch",
            "hold recovery: a usage hold with an unended A02 launch stays held and nothing is cleared");
        await app.StopAsync();
    }

    static async Task CheckWrongAccountAsync(X509Certificate2 server, X509Certificate2 peer)
    {
        using var bench = new Bench();
        var seat = bench.Bind(0, CodexKey);
        var provider = bench.Bind(1, ClaudeKey);
        var account = bench.Bind(2, OtherKey);
        var listener = new AlphaHostChecks.InMemoryServer();
        await using var app = await bench.BuildAsync(server, peer, listener);
        await app.StartAsync();
        var owner = app.Services.GetRequiredService<Caller>();
        var host = app.Services.GetRequiredService<AlphaRooms>();
        bench.Stop(seat.AgentId, TurnStatus.UsageLimited);
        var room = await RunUntilStoppedAsync(host, owner, [seat.AgentId, provider.AgentId], pump: true);
        await host.Rooms.CommandAsync(owner, room.Room.RoomId, room.State.Version, Guid.NewGuid(), AlphaRoomCommand.Cancel, null, default);
        var hold = await HoldOf(host, owner, CodexKey);
        bench.Clock.Advance(TimeSpan.FromSeconds(30));
        var now = bench.Clock.GetUtcNow();
        var otherProvider = await Send(listener, peer, Release, Request(Guid.NewGuid(), ClaudeKey, hold, now));
        var otherAccount = await Send(listener, peer, Release, Request(Guid.NewGuid(), OtherKey, hold, now));
        Check(otherProvider.Status == 403 && otherAccount.Status == 403 && seat.Clears + provider.Clears + account.Clears == 0 &&
            seat.Record().Held && await HoldOf(host, owner, CodexKey) == hold &&
            !await Selectable(host, owner, seat.AgentId) && await Selectable(host, owner, provider.AgentId) && await Selectable(host, owner, account.AgentId),
            "hold recovery: another provider or Windows account can neither release nor clear the hold, and stays available");
        await app.StopAsync();
    }

    static async Task CheckInterruptedRequestAsync(X509Certificate2 server, X509Certificate2 peer)
    {
        using var bench = new Bench();
        var seat = bench.Bind(0, CodexKey);
        await using var app = await bench.BuildAsync(server, peer);
        var owner = app.Services.GetRequiredService<Caller>();
        var host = app.Services.GetRequiredService<AlphaRooms>();
        bench.Stop(seat.AgentId, TurnStatus.UsageLimited);
        var room = await RunUntilStoppedAsync(host, owner, [seat.AgentId, AlphaRooms.FixtureAgent(1)], pump: false);
        await host.Rooms.CommandAsync(owner, room.Room.RoomId, room.State.Version, Guid.NewGuid(), AlphaRoomCommand.Cancel, null, default);
        var hold = await HoldOf(host, owner, CodexKey);
        bench.Clock.Advance(TimeSpan.FromSeconds(30));
        using var request = new CancellationTokenSource();
        seat.AfterClear = request.Cancel;
        var (release, _) = await host.Holds.ReleaseAsync(owner, Guid.NewGuid(),
            new(CodexKey.Id, hold.RoomId, hold.Sequence, hold.Reason, bench.Clock.GetUtcNow()), request.Token);
        Check(request.IsCancellationRequested && release.Sequence == 1 && !seat.Record().Held && await Selectable(host, owner, seat.AgentId),
            "hold recovery: a request that goes away after the A02 clearance still completes the store release");
    }

    static async Task CheckMutualTlsAsync(X509Certificate2 server, X509Certificate2 peer, X509Certificate2 stranger)
    {
        using var bench = new Bench();
        var seat = bench.Bind(0, CodexKey);
        using var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        int port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        reservation.Stop();
        var origin = new Uri($"https://127.0.0.1:{port}/");
        await using var app = await bench.BuildAsync(server, peer, port: port);
        await app.StartAsync();
        var owner = app.Services.GetRequiredService<Caller>();
        var host = app.Services.GetRequiredService<AlphaRooms>();
        bench.Stop(seat.AgentId, TurnStatus.UsageLimited);
        var room = await RunUntilStoppedAsync(host, owner, [seat.AgentId, AlphaRooms.FixtureAgent(1)], pump: true);
        await host.Rooms.CommandAsync(owner, room.Room.RoomId, room.State.Version, Guid.NewGuid(), AlphaRoomCommand.Cancel, null, default);
        var hold = await HoldOf(host, owner, CodexKey);
        bench.Clock.Advance(TimeSpan.FromSeconds(30));
        string payload = JsonSerializer.Serialize(new { schemaVersion = 1,
            data = Request(Guid.NewGuid(), CodexKey, hold, bench.Clock.GetUtcNow().AddSeconds(-1)) }, Json);
        StringContent Body() => new(payload, Encoding.UTF8, "application/json");
        using (var unauthorized = Integration.Client(origin, server, stranger))
        {
            try
            {
                using var wrong = await unauthorized.PostAsync(Release, Body());
                Check(!wrong.IsSuccessStatusCode && seat.Clears == 0, "hold recovery over mTLS rejects the wrong operator certificate");
            }
            catch (HttpRequestException) { Check(seat.Clears == 0, "hold recovery over mTLS rejects the wrong operator certificate in TLS"); }
        }
        using var http = Integration.Client(origin, server, peer);
        using (var foreign = new HttpRequestMessage(HttpMethod.Post, Release) { Content = Body() })
        {
            foreign.Headers.Remove("Origin");
            foreign.Headers.TryAddWithoutValidation("Origin", "https://127.0.0.1:1");
            using var response = await http.SendAsync(foreign);
            Check(response.StatusCode == HttpStatusCode.Forbidden && seat.Clears == 0, "hold recovery over mTLS rejects a foreign Origin");
        }
        using (var released = await http.PostAsync(Release, Body()))
        {
            Check(released.StatusCode == HttpStatusCode.OK && released.Headers.CacheControl?.NoStore == true && seat.Clears == 1 &&
                !seat.Record().Held && await Selectable(host, owner, seat.AgentId),
                "hold recovery over mTLS releases a verified usage hold for the enrolled operator");
        }
        await app.StopAsync();
    }
}
