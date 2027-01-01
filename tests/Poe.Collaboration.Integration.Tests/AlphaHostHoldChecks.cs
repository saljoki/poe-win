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
    internal const string Holds = AlphaRoomsEndpoints.Prefix + "/account-holds";
    internal const string Release = Holds + "/release";
    const string Authority = "127.0.0.1:8741";
    const string Origin = "https://" + Authority;
    static readonly SeatHoldKey CodexKey = SeatHoldKey.Create(NativeSeatProvider.Codex, "S-1-5-21-100-200-300-1001");
    static readonly SeatHoldKey ClaudeKey = SeatHoldKey.Create(NativeSeatProvider.Claude, "S-1-5-21-100-200-300-1001");
    static readonly SeatHoldKey OtherKey = SeatHoldKey.Create(NativeSeatProvider.Codex, "S-1-5-21-100-200-300-1002");
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static async Task Run(X509Certificate2 server, X509Certificate2 peer, X509Certificate2 stranger, bool listener)
    {
        await CheckInertWithoutSeatsAsync(server, peer);
        await CheckEveryProviderAsync(server, peer);
        await CheckUsageReleaseAsync(server, peer, stranger);
        await CheckSeatAgreementAsync(server, peer);
        await CheckPartialWriteAsync(server, peer);
        await CheckRetryBlockedAsync(server, peer);
        await CheckAccountIdentityAsync(server, peer);
        await CheckReboundDraftAsync(server, peer);
        await CheckSignInReleaseAsync(server, peer);
        await CheckUnknownReleaseAsync(server, peer);
        await CheckUnknownBesideAnotherAsync(server, peer);
        await CheckSeatRecordReleaseAsync(server, peer);
        await CheckWrongAccountAsync(server, peer);
        await CheckInterruptedRequestAsync(server, peer);
        if (listener) await CheckMutualTlsAsync(server, peer, stranger);
        AlphaHoldContractSample.Check();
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

    sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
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
        public bool Throws, Unqualified;
        public Guid AgentId => agentId;
        public NativeSeatProvider Provider => key.Provider;
        public SeatHoldKey HoldKey => key;

        public Task<NativeSeatStatus> StatusAsync(CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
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
            return Task.FromResult(new NativeSeatStatus(agentId, key.Provider, availability, Unqualified ? AlphaNativeSeat.QualificationRequired :
                availability == NativeSeatAvailability.Ready ? null : "fixture.status"));
        }

        public Task<AgentRegistration> DiscoverAsync(CancellationToken cancellation) => throw new NotSupportedException();
        public Task<ProviderHealth> HealthAsync(CancellationToken cancellation) => throw new NotSupportedException();
        public Task<TurnResult> InvokeAsync(TurnRequest request, CancellationToken cancellation) => throw new NotSupportedException();
    }

    // The production NativeSeatAccount with a count of A02 clearances and optional faults.
    sealed class TrackedSeat(StubSeat stub, string directory, TimeProvider clock, ISeatProcessProbe processes) : IAlphaSeatAccount
    {
        readonly NativeSeatAccount inner = new(stub, directory, clock, processes);
        public StubSeat Stub => stub;
        public int Clears;
        public bool ClearFails, ClearIgnored;
        public Action? BeforeClear, AfterClear;
        public Guid AgentId => inner.AgentId;
        public SeatHoldKey Key => inner.Key;
        public Task<NativeSeatStatus> StatusAsync(CancellationToken cancellation) => inner.StatusAsync(cancellation);
        public SeatUsageHoldState ReadUsageHold() => inner.ReadUsageHold();
        public void ClearUsageHold(SeatHoldClearance clearance)
        {
            Clears++;
            BeforeClear?.Invoke();
            if (ClearFails) throw new IOException("Fixture clearance fault.");
            if (!ClearIgnored) inner.ClearUsageHold(clearance);
            AfterClear?.Invoke();
        }
        public bool LaunchesEnded(IReadOnlySet<Guid> earlier) => inner.LaunchesEnded(earlier);
        public bool EndLaunches(IReadOnlySet<Guid> earlier)
        {
            Ends++;
            BeforeEnd?.Invoke();
            if (EndFails) throw new IOException("Fixture record fault.");
            return EndIgnored || inner.EndLaunches(earlier);
        }
        public int Ends;
        public bool EndFails, EndIgnored;
        public Action? BeforeEnd;
        public SeatUsageHoldState Record() => SeatUsageHoldFile.Open(directory, Key).Read();
    }

    // The process list of the fixture machine. The seat worker of every recorded launch is in it until a check ends it.
    internal sealed class FixtureProcesses : ISeatProcessProbe
    {
        // No number that this test process can have, which would count as ended: Linux stays below it, and those of Windows are multiples of 4.
        public const uint Worker = 4_194_305;
        public readonly List<SeatProcess> Running = [new(4, 0, "System", null), new(Worker, 4, "poe-seat-worker.exe", null)];
        public bool Fails;
        public IReadOnlyList<SeatProcess> List() => Fails ? throw new IOException("Fixture process list fault.") : [.. Running];
        public void Client(bool running)
        {
            Running.RemoveAll(p => p.Pid == Worker);
            if (running) Running.Add(new(Worker, 4, "poe-seat-worker.exe", null));
        }
    }

    // Fixture adapters whose scripted stops behave like A02's seat: UsageLimited latches the A02 hold, AuthRequired marks
    // the seat signed out, Unknown leaves the A02 launch unended.
    sealed class Bench : IDisposable
    {
        public readonly string Data = Integration.PrivateDirectory();
        public readonly string Directory = System.IO.Directory.CreateTempSubdirectory("poe-seat-holds-").FullName;
        public readonly HoldClock Clock = new();
        public readonly FixtureProcesses Processes = new();
        public readonly List<TrackedSeat> Seats = [];
        public readonly Dictionary<Guid, Queue<TurnStatus>> Stops = [];
        public readonly Guid LaunchOwner = Guid.NewGuid();
        public bool LeaveUnended;
        public int Launches;

        // Enrolls the fixture agent as a native seat on the key. A key's A02 record is created once and kept across re-enrollment.
        public TrackedSeat Bind(int fixture, SeatHoldKey key) => Bind(AlphaRooms.FixtureAgent(fixture), key);

        public TrackedSeat Bind(Guid agent, SeatHoldKey key)
        {
            if (!File.Exists(Path.Combine(Directory, key.Id + ".hold.json"))) SeatUsageHoldFile.Initialize(Directory, key);
            var seat = new TrackedSeat(new StubSeat(agent, key, Directory, Clock), Directory, Clock, Processes);
            Seats.Add(seat);
            return seat;
        }

        // Another host's writer on the same A02 record, with its own clock.
        public SeatUsageHoldFile OtherHost(SeatHoldKey key, TimeProvider clock) => SeatUsageHoldFile.Open(Directory, key, clock);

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
                    var (started, _) = record.Recorder(bench.Processes);
                    if (record.TryBegin(bench.LaunchOwner, launch) != SeatUsageAdmission.Admitted)
                        throw new InvalidOperationException("Fixture seat was not admitted.");
                    started(FixtureProcesses.Worker);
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
    internal static async Task<(int Status, JsonElement Data)> Send(AlphaHostChecks.InMemoryServer listener, X509Certificate2 certificate,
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

    internal static object Request(Guid key, SeatHoldKey account, AlphaAccountHold hold, DateTimeOffset? reset = null, bool? signedIn = null,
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

    internal static async Task<AlphaAccountHold> HoldOf(AlphaRooms host, Caller owner, SeatHoldKey key) =>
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

    // The runtime's own list of providers decides: the host lists a seat of each, and the sample makes the dashboard read them all.
    static async Task CheckEveryProviderAsync(X509Certificate2 server, X509Certificate2 peer)
    {
        using var bench = new Bench();
        var providers = Enum.GetValues<NativeSeatProvider>();
        foreach (var provider in providers) bench.Bind(Guid.NewGuid(), SeatHoldKey.Create(provider, CodexKey.AccountSid));
        var listener = new AlphaHostChecks.InMemoryServer();
        await using var app = await bench.BuildAsync(server, peer, listener);
        await app.StartAsync();
        var list = await Send(listener, peer, Holds);
        AlphaHoldContractSample.Record("everyProvider", list.Status, list.Data);
        Check(list.Data.GetProperty("accounts").EnumerateArray().Select(a => (a.GetProperty("provider").GetString(), a.GetProperty("accountKey").GetString()))
                .ToHashSet().SetEquals(bench.Seats.Select(s => ((string?)AlphaRoomsEndpoints.Code(s.Key.Provider), (string?)s.Key.Id))),
            $"hold recovery: the route lists the hold record of a seat of each provider ({string.Join(", ", providers)})");
        await app.StopAsync();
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
            AlphaHoldContractSample.Record("usageHeld", listed.Status, listed.Data);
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
            var early = await Send(listener, peer, Release, Request(key, CodexKey, hold, hold.HeldUtc.AddSeconds(-1)));
            AlphaHoldContractSample.Record("earlyReset", early.Status, early.Data);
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
            AlphaHoldContractSample.Record("usageRelease", released.Status, released.Data, valid);
            var after = await Send(listener, peer, Holds);
            AlphaHoldContractSample.Record("usageReleased", after.Status, after.Data);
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
            AlphaHoldContractSample.Record("staleRelease", stale.Status, stale.Data);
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

    // Codex review of #199, B1: the list offers a release only when the route would accept it. Every seat on the key is
    // observed, whichever reports first, and a status that cannot be read refuses as it does on the route.
    static async Task CheckSeatAgreementAsync(X509Certificate2 server, X509Certificate2 peer)
    {
        foreach (int[] fixtures in new[] { new[] { 0 }, [0, 2] })
        {
            using var bench = new Bench();
            TrackedSeat[] bound = [.. fixtures.Select(f => bench.Bind(f, CodexKey))];
            Guid partner = AlphaRooms.FixtureAgent(1);
            string seats = fixtures.Length == 1 ? "one seat" : "two seats on the key";
            var listener = new AlphaHostChecks.InMemoryServer();
            await using var app = await bench.BuildAsync(server, peer, listener);
            await app.StartAsync();
            var owner = app.Services.GetRequiredService<Caller>();
            var host = app.Services.GetRequiredService<AlphaRooms>();
            bench.Stop(bound[0].AgentId, TurnStatus.UsageLimited);
            var room = await RunUntilStoppedAsync(host, owner, [bound[0].AgentId, partner], pump: true);
            await host.Rooms.CommandAsync(owner, room.Room.RoomId, room.State.Version, Guid.NewGuid(), AlphaRoomCommand.Cancel, null, default);
            var hold = await HoldOf(host, owner, CodexKey);
            bench.Clock.Advance(TimeSpan.FromSeconds(30));

            async Task Blocked(string condition, string reason, int status)
            {
                var listed = await Send(listener, peer, Holds);
                var shown = listed.Data.GetProperty("accounts").EnumerateArray().Single().GetProperty("holds").EnumerateArray().Single();
                bool offered = shown.GetProperty("releasable").GetBoolean();
                string? blocked = shown.GetProperty("blockedReason").GetString();
                var posted = await Send(listener, peer, Release, Request(Guid.NewGuid(), CodexKey, hold, bench.Clock.GetUtcNow().AddSeconds(-1)));
                bool selectable = false;
                foreach (var seat in bound) selectable |= await Selectable(host, owner, seat.AgentId);
                Check(!offered && blocked == reason && posted.Status == status && bound.Sum(s => s.Clears) == 0 && bound[0].Record().Held &&
                    (await host.Holds.ListAsync(owner, default)).Single().Releases.Length == 0 && await HoldOf(host, owner, CodexKey) == hold &&
                    !selectable,
                    $"hold recovery ({seats}): {condition} is shown as {reason}, and the route refuses it with HTTP {status} and changes nothing" +
                    (offered ? " [listed as releasable]" : "") + (blocked != reason ? $" [listed as {blocked ?? "null"}]" : "") +
                    (posted.Status != status ? $" [route returned {posted.Status}]" : ""));
            }

            // Each seat in turn reports Unknown; the others read the A02 record and report UsageHeld, before or after it.
            foreach (var seat in bound)
            {
                seat.Stub.Availability = NativeSeatAvailability.Unknown;
                await Blocked($"seat {Array.IndexOf(bound, seat) + 1} of {bound.Length} reporting Unknown", "seat.unknown", 409);
                seat.Stub.Availability = NativeSeatAvailability.Ready;
            }
            bound[^1].Stub.Throws = true;
            await Blocked($"seat {bound.Length} of {bound.Length} whose status cannot be read", "seat.unavailable", 503);
            bound[^1].Stub.Throws = false;

            var listedAfter = await Send(listener, peer, Holds);
            var offeredAfter = listedAfter.Data.GetProperty("accounts").EnumerateArray().Single().GetProperty("holds").EnumerateArray().Single();
            var released = await Send(listener, peer, Release, Request(Guid.NewGuid(), CodexKey, hold, bench.Clock.GetUtcNow().AddSeconds(-1)));
            bool readmitted = true;
            foreach (var seat in bound) readmitted &= await Selectable(host, owner, seat.AgentId);
            Check(offeredAfter.GetProperty("releasable").GetBoolean() && released.Status == 200 && bound.Sum(s => s.Clears) == 1 &&
                !bound[0].Record().Held && readmitted,
                $"hold recovery ({seats}): once every seat reports normally the hold is offered and released, and every seat is admitted");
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
        DateTimeOffset reset;
        Guid stoppedRoom, draftRoom;
        var listener = new AlphaHostChecks.InMemoryServer();
        await using (var app = await bench.BuildAsync(server, peer, listener))
        {
            await app.StartAsync();
            var owner = app.Services.GetRequiredService<Caller>();
            var host = app.Services.GetRequiredService<AlphaRooms>();
            draftRoom = (await host.CreateAsync(owner, Guid.NewGuid(), "Waiting", "Compare two fixture designs.",
                [new(agent, "A"), new(partner, "B")], 5, default)).Room.RoomId;
            bench.Stop(agent, TurnStatus.UsageLimited);
            stoppedRoom = (await RunUntilStoppedAsync(host, owner, [agent, partner], pump: true)).Room.RoomId;
            hold = await HoldOf(host, owner, CodexKey);
            bench.Clock.Advance(TimeSpan.FromSeconds(30));
            reset = bench.Clock.GetUtcNow().AddSeconds(-1);
            request = Request(key, CodexKey, hold, reset);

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

            // Codex review 7816473856, point 3: neither Resume nor Start admits the half-released account after the restart.
            int launches = bench.Launches;
            var stopped = await host.Rooms.GetAsync(owner, stoppedRoom, default);
            await ExpectCode(ErrorCode.Denied, "hold recovery (partial): after the restart the stopped room cannot resume",
                () => host.Rooms.CommandAsync(owner, stoppedRoom, stopped.State.Version, Guid.NewGuid(), AlphaRoomCommand.Resume, null, default));
            await host.Rooms.CommandAsync(owner, stoppedRoom, stopped.State.Version, Guid.NewGuid(), AlphaRoomCommand.Cancel, null, default);
            var waiting = await host.Rooms.GetAsync(owner, draftRoom, default);
            await ExpectCode(ErrorCode.Denied, "hold recovery (partial): after the restart a draft room on the account cannot start",
                () => host.Rooms.CommandAsync(owner, draftRoom, waiting.State.Version, Guid.NewGuid(), AlphaRoomCommand.Start, null, default));
            Check(!(await host.AllowedActionsAsync(waiting, default, null)).Contains("start") && bench.Launches == launches,
                "hold recovery (partial): the draft room is not offered Start and nothing was launched");

            // A launch that another host begins on the seat before the retry refuses it; the launch and the store hold survive.
            int clears = seat.Clears;
            var elsewhere = bench.OtherHost(CodexKey, bench.Clock);
            var launch = Guid.NewGuid();
            Check(elsewhere.TryBegin(Guid.NewGuid(), launch) == SeatUsageAdmission.Admitted, "hold recovery (partial): another host begins a launch on the clear seat");
            var pending = await Send(listener, peer, Release, request);
            Check(pending.Status == 409 && seat.Clears == clears && seat.Record().Pending.Select(p => p.Launch).SequenceEqual([launch]) &&
                await HoldOf(host, owner, CodexKey) == hold && !await Selectable(host, owner, agent),
                "hold recovery (partial): a launch begun before the retry refuses it, and the launch and the store hold survive");
            elsewhere.End(launch, false);

            // A launch that begins between the host's read and the A02 write. A02 refuses it under the lock of its write, even
            // when the other host's clock ran backwards so that the launch seems to predate the attested reset.
            foreach (var (name, begun) in new[] { ("after the attested reset", bench.Clock.GetUtcNow()),
                ("under a clock rolled back before the attested reset", reset.AddMinutes(-5)) })
            {
                var late = Guid.NewGuid();
                seat.BeforeClear = () => bench.OtherHost(CodexKey, new FixedClock(begun)).TryBegin(Guid.NewGuid(), late);
                var raced = await Send(listener, peer, Release, request);
                seat.BeforeClear = null;
                Check(raced.Status == 403 && seat.Record().Pending.Select(p => p.Launch).SequenceEqual([late]) &&
                    await HoldOf(host, owner, CodexKey) == hold && !await Selectable(host, owner, agent) &&
                    (await host.Holds.ListAsync(owner, default)) is [{ Releases.Length: 0 }],
                    $"hold recovery (partial): a launch begun {name} between the host's read and the A02 write refuses the retry, and the launch and the store hold survive");
                bench.OtherHost(CodexKey, bench.Clock).End(late, false);
            }

            clears = seat.Clears;
            var retried = await Send(listener, peer, Release, request);
            long sequence = retried.Data.GetProperty("release").GetProperty("sequence").GetInt64();
            var replay = await Send(listener, peer, Release, request);
            Check(retried.Status == 200 && replay.Status == 200 && seat.Clears == clears + 1 && await Selectable(host, owner, agent) &&
                replay.Data.GetProperty("release").GetProperty("sequence").GetInt64() == sequence &&
                (await host.Holds.ListAsync(owner, default)) is [{ Holds.Length: 0, Releases.Length: 1 }],
                "hold recovery (partial): retrying the same request completes both writes once, and a further retry adds nothing");

            // The old key cannot release a newer hold: its replay returns the original record, and its key with new data conflicts.
            bench.Clock.Advance(TimeSpan.FromSeconds(30));
            bench.Stop(agent, TurnStatus.UsageLimited);
            var room = await RunUntilStoppedAsync(host, owner, [agent, partner], pump: true);
            var newer = await HoldOf(host, owner, CodexKey);
            clears = seat.Clears;
            var old = await Send(listener, peer, Release, request);
            var reused = await Send(listener, peer, Release, Request(key, CodexKey, newer, bench.Clock.GetUtcNow()));
            Check(old.Status == 200 && old.Data.GetProperty("release").GetProperty("sequence").GetInt64() == sequence && reused.Status == 409 &&
                seat.Clears == clears && seat.Record().Held && await HoldOf(host, owner, CodexKey) == newer && !await Selectable(host, owner, agent) &&
                (await host.Holds.ListAsync(owner, default)) is [{ Holds.Length: 1, Releases.Length: 1 }],
                "hold recovery (partial): the old idempotency key releases nothing again, and the newer hold stays");
            var current = await host.Rooms.GetAsync(owner, room.Room.RoomId, default);
            await host.Rooms.CommandAsync(owner, room.Room.RoomId, current.State.Version, Guid.NewGuid(), AlphaRoomCommand.Cancel, null, default);
            await app.StopAsync();
        }
    }

    // Codex review 7816473856, point 3: after a fault between the two writes, a newer limit or an Unknown on the account before
    // the retry refuses the same request. Neither the newer condition nor the old hold is released.
    static async Task CheckRetryBlockedAsync(X509Certificate2 server, X509Certificate2 peer)
    {
        foreach (var blocker in new[] { "a newer limit on the seat", "an Unknown on the account" })
        {
            using var bench = new Bench();
            var seat = bench.Bind(0, CodexKey);
            Guid agent = seat.AgentId, partner = AlphaRooms.FixtureAgent(1);
            AlphaAccountHold hold;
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
                request = Request(Guid.NewGuid(), CodexKey, hold, bench.Clock.GetUtcNow().AddSeconds(-1));
                using var blocking = Database(bench);
                Sql(blocking, "BEGIN IMMEDIATE");
                var interrupted = await Send(listener, peer, Release, request);
                Sql(blocking, "ROLLBACK");
                Check(interrupted.Status == 503 && !seat.Record().Held && await HoldOf(host, owner, CodexKey) == hold,
                    $"hold recovery (retry after {blocker}): the A02 hold is cleared and the store write fails");
                await app.StopAsync();
            }

            bench.Clock.Advance(TimeSpan.FromSeconds(30));
            if (blocker.Contains("limit"))
            {
                var elsewhere = bench.OtherHost(CodexKey, bench.Clock);
                var launch = Guid.NewGuid();
                elsewhere.TryBegin(Guid.NewGuid(), launch);
                elsewhere.End(launch, true);
            }
            else
            {
                using var raw = Database(bench);
                Sql(raw, $"INSERT INTO alpha_quarantine VALUES(4,'{AlphaAccounts.FromHoldKey(CodexKey.Id):D}')");
            }
            await using (var app = await bench.BuildAsync(server, peer, listener = new()))
            {
                await app.StartAsync();
                var owner = app.Services.GetRequiredService<Caller>();
                var host = app.Services.GetRequiredService<AlphaRooms>();
                int clears = seat.Clears;
                var retried = await Send(listener, peer, Release, request);
                var view = (await host.Holds.ListAsync(owner, default)).Single();
                Check(retried.Status == 403 && view.Releases.Length == 0 && !await Selectable(host, owner, agent) &&
                    (blocker.Contains("limit")
                        ? seat.Record().Held && await HoldOf(host, owner, CodexKey) == hold
                        : seat.Clears == clears && await ((AlphaRoomService)host.Rooms).GetHoldAsync(AlphaAccounts.FromHoldKey(CodexKey.Id), default) == TurnStatus.Unknown &&
                          view.Holds.All(h => h is { Releasable: false, BlockedReason: AlphaHoldRecovery.Unknown })),
                    $"hold recovery (retry after {blocker}): the same request is refused and nothing is released");
                await app.StopAsync();
            }
        }
    }

    // Codex review 7816473856, point 2: native seat accounts are keyed by SeatHoldKey.Id in this store's own namespace. A hold
    // recorded under a seat's provider registration (an old store, before the seat was bound to its key) is never re-keyed:
    // it keeps every seat on that key held and this route cannot release it. A hold follows the key across re-enrollment.
    static async Task CheckAccountIdentityAsync(X509Certificate2 server, X509Certificate2 peer)
    {
        using var bench = new Bench();
        var first = bench.Bind(2, CodexKey);
        Guid unbound = AlphaRooms.FixtureAgent(0), partner = AlphaRooms.FixtureAgent(1);
        AlphaAccountHold hold, legacy;
        var listener = new AlphaHostChecks.InMemoryServer();
        await using (var app = await bench.BuildAsync(server, peer, listener))
        {
            await app.StartAsync();
            var owner = app.Services.GetRequiredService<Caller>();
            var host = app.Services.GetRequiredService<AlphaRooms>();
            var provider = (await host.AgentsAsync(owner, default)).Single(a => a.Id == unbound).ProviderId;
            bench.Stop(unbound, TurnStatus.UsageLimited);
            var room = await RunUntilStoppedAsync(host, owner, [unbound, partner], pump: true);
            await host.Rooms.CommandAsync(owner, room.Room.RoomId, room.State.Version, Guid.NewGuid(), AlphaRoomCommand.Cancel, null, default);
            legacy = (await ((AlphaRoomService)host.Rooms).GetAccountHoldsAsync(owner, provider, default)).Single();
            bench.Stop(first.AgentId, TurnStatus.UsageLimited);
            room = await RunUntilStoppedAsync(host, owner, [first.AgentId, partner], pump: true);
            await host.Rooms.CommandAsync(owner, room.Room.RoomId, room.State.Version, Guid.NewGuid(), AlphaRoomCommand.Cancel, null, default);
            hold = await HoldOf(host, owner, CodexKey);
            Check(legacy.AccountId == provider && hold.AgentId == first.AgentId && first.Record().Held,
                "hold recovery (identity): an unbound seat is held under its provider registration, a bound seat under its hold key");
            await app.StopAsync();
        }

        // An old store: drop the #176 tables so that only the legacy quarantine rows and the room history remain.
        using (var raw = Database(bench)) Sql(raw, "DROP TABLE alpha_releases; DROP TABLE alpha_holds;");
        // Re-enrollment: the key now names the formerly unbound agent, which carries the legacy hold.
        bench.Seats.Clear();
        var rebound = bench.Bind(0, CodexKey);
        await using (var app = await bench.BuildAsync(server, peer, listener = new()))
        {
            await app.StartAsync();
            var owner = app.Services.GetRequiredService<Caller>();
            var host = app.Services.GetRequiredService<AlphaRooms>();
            var view = (await host.Holds.ListAsync(owner, default)).Single();
            Check(await HoldOf(host, owner, CodexKey) == hold && view.AgentIds.SequenceEqual([unbound]) && view.Holds.Length == 2 &&
                view.Holds.All(h => h is { Releasable: false, BlockedReason: AlphaHoldRecovery.Legacy }) &&
                view.Holds.Any(h => h.RoomId == legacy.RoomId && h.Sequence == legacy.Sequence) && !await Selectable(host, owner, unbound),
                "hold recovery (identity): an old store rebuilds the key's hold, and the legacy hold under the provider registration keeps the seat held");
            await ExpectCode(ErrorCode.Denied, "hold recovery (identity): a new room on a seat with a legacy hold is refused",
                () => host.CreateAsync(owner, Guid.NewGuid(), "Legacy", "Brief", [new(unbound, "A"), new(partner, "B")], 5, default));
            bench.Clock.Advance(TimeSpan.FromSeconds(30));
            var now = bench.Clock.GetUtcNow();
            var keyed = await Send(listener, peer, Release, Request(Guid.NewGuid(), CodexKey, hold, now));
            var named = await Send(listener, peer, Release, Request(Guid.NewGuid(), CodexKey, legacy, now));
            Check(keyed.Status == 403 && named.Status == 403 && rebound.Clears == 0 && rebound.Record().Held &&
                await HoldOf(host, owner, CodexKey) == hold && (await host.Holds.ListAsync(owner, default)).Single().Releases.Length == 0,
                "hold recovery (identity): neither the key's hold nor the unmatched legacy hold is released while the legacy hold remains");
            await app.StopAsync();
        }

        // Re-enrollment under another agent ID with no legacy hold: the key's hold follows the account and its release re-admits it.
        bench.Seats.Clear();
        var renewed = bench.Bind(1, CodexKey);
        await using (var app = await bench.BuildAsync(server, peer, listener = new()))
        {
            await app.StartAsync();
            var owner = app.Services.GetRequiredService<Caller>();
            var host = app.Services.GetRequiredService<AlphaRooms>();
            var before = (await host.Holds.ListAsync(owner, default)).Single();
            Check(await HoldOf(host, owner, CodexKey) == hold && before.Holds is [{ Releasable: true }] && !await Selectable(host, owner, renewed.AgentId),
                "hold recovery (identity): re-enrolled under another agent ID, the provider and Windows account is still held");
            bench.Clock.Advance(TimeSpan.FromSeconds(30));
            var released = await Send(listener, peer, Release, Request(Guid.NewGuid(), CodexKey, hold, bench.Clock.GetUtcNow()));
            Check(released.Status == 200 && renewed.Clears == 1 && !renewed.Record().Held && await Selectable(host, owner, renewed.AgentId) &&
                !await Selectable(host, owner, unbound),
                "hold recovery (identity): the verified release re-admits the re-enrolled seat; the legacy hold still holds its own seat");
            await app.StopAsync();
        }

        // Both agents enrolled on the key once its own hold is released: the remaining legacy hold holds the account for both.
        bench.Seats.Clear();
        bench.Bind(0, CodexKey);
        var sharing = bench.Bind(1, CodexKey);
        Guid other = AlphaRooms.FixtureAgent(2);
        await using (var app = await bench.BuildAsync(server, peer, listener = new()))
        {
            await app.StartAsync();
            var owner = app.Services.GetRequiredService<Caller>();
            var host = app.Services.GetRequiredService<AlphaRooms>();
            var view = (await host.Holds.ListAsync(owner, default)).Single();
            Check(!sharing.Record().Held && view.Holds is [var shown] && shown is { Releasable: false, BlockedReason: AlphaHoldRecovery.Legacy } &&
                shown.RoomId == legacy.RoomId && shown.Sequence == legacy.Sequence &&
                !await Selectable(host, owner, unbound) && !await Selectable(host, owner, sharing.AgentId),
                "hold recovery (identity): with only a legacy hold left, every seat on the key stays held");
            await ExpectCode(ErrorCode.Denied, "hold recovery (identity): a new room on another seat of that account is refused",
                () => host.CreateAsync(owner, Guid.NewGuid(), "Shared", "Brief", [new(sharing.AgentId, "A"), new(other, "B")], 5, default));
            await app.StopAsync();
        }
    }

    // A sign-in hold leaves the A02 record clear and the seat reports Ready after a restart, so the store hold is the only
    // guard. A draft created before its seat was bound to the held key names other accounts; Start checks the seat's accounts
    // as they are now.
    static async Task CheckReboundDraftAsync(X509Certificate2 server, X509Certificate2 peer)
    {
        using var bench = new Bench();
        var first = bench.Bind(2, CodexKey);
        Guid later = AlphaRooms.FixtureAgent(1), partner = AlphaRooms.FixtureAgent(0);
        AlphaAccountHold hold;
        Guid draft;
        await using (var app = await bench.BuildAsync(server, peer, new AlphaHostChecks.InMemoryServer()))
        {
            await app.StartAsync();
            var owner = app.Services.GetRequiredService<Caller>();
            var host = app.Services.GetRequiredService<AlphaRooms>();
            draft = (await host.CreateAsync(owner, Guid.NewGuid(), "Before binding", "Compare two fixture designs.",
                [new(later, "A"), new(partner, "B")], 5, default)).Room.RoomId;
            bench.Stop(first.AgentId, TurnStatus.AuthRequired);
            var room = await RunUntilStoppedAsync(host, owner, [first.AgentId, partner], pump: true);
            await host.Rooms.CommandAsync(owner, room.Room.RoomId, room.State.Version, Guid.NewGuid(), AlphaRoomCommand.Cancel, null, default);
            hold = await HoldOf(host, owner, CodexKey);
            await app.StopAsync();
        }

        bench.Seats.Clear();
        var rebound = bench.Bind(1, CodexKey);
        var listener = new AlphaHostChecks.InMemoryServer();
        await using (var app = await bench.BuildAsync(server, peer, listener))
        {
            await app.StartAsync();
            var owner = app.Services.GetRequiredService<Caller>();
            var host = app.Services.GetRequiredService<AlphaRooms>();
            var waiting = await host.Rooms.GetAsync(owner, draft, default);
            Check(hold.Reason == AlphaHoldReason.AuthRequired && !rebound.Record().Held &&
                (await rebound.StatusAsync(default)).Availability == NativeSeatAvailability.Ready &&
                !waiting.Room.AccountIds.Contains(AlphaAccounts.FromHoldKey(CodexKey.Id)) &&
                !(await host.AllowedActionsAsync(waiting, default, null)).Contains("start") && !await Selectable(host, owner, later),
                "hold recovery (identity): a seat bound to a held key after its draft was created is held, and the draft is not offered Start");
            await ExpectCode(ErrorCode.Denied, "hold recovery (identity): Start refuses that draft although its recorded accounts are not held",
                () => host.Rooms.CommandAsync(owner, draft, waiting.State.Version, Guid.NewGuid(), AlphaRoomCommand.Start, null, default));
            var released = await Send(listener, peer, Release, Request(Guid.NewGuid(), CodexKey, hold, signedIn: true));
            var started = await host.Rooms.CommandAsync(owner, draft, waiting.State.Version, Guid.NewGuid(), AlphaRoomCommand.Start, null, default);
            Check(released.Status == 200 && started.State.State == PeerRoomState.Running,
                "hold recovery (identity): after the verified sign-in release the draft starts");
            await app.StopAsync();
        }
    }

    static SqliteConnection Database(Bench bench)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(bench.Data, "rooms.sqlite"), Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    static void Sql(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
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
            var shown = await Send(listener, peer, Holds);
            AlphaHoldContractSample.Record("signInNotReady", shown.Status, shown.Data);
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
            var signInRequest = Request(Guid.NewGuid(), CodexKey, hold, signedIn: true);
            var released = await Send(listener, peer, Release, signInRequest);
            AlphaHoldContractSample.Record("signInRelease", released.Status, released.Data, signInRequest);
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

    // 1 January 2027: an Unknown turn holds its account until the owner releases it, and the host releases it only after it has
    // confirmed that the client of the lost turn is no longer running. The turn itself stays Unknown.
    static async Task CheckUnknownReleaseAsync(X509Certificate2 server, X509Certificate2 peer)
    {
        using var bench = new Bench();
        var seat = bench.Bind(0, CodexKey);
        var limited = bench.Bind(2, ClaudeKey);
        Guid agent = seat.AgentId, partner = AlphaRooms.FixtureAgent(1);
        AlphaAccountHold hold;
        Guid stopped;
        var request = Guid.NewGuid();
        object valid;
        string? Blocked(AlphaHoldRecovery.AccountView account) => account.Holds.Single() is { Releasable: false } shown ? shown.BlockedReason : null;
        var listener = new AlphaHostChecks.InMemoryServer();
        await using (var app = await bench.BuildAsync(server, peer, listener))
        {
            await app.StartAsync();
            var owner = app.Services.GetRequiredService<Caller>();
            var host = app.Services.GetRequiredService<AlphaRooms>();
            bench.Stop(agent, TurnStatus.Unknown);
            var room = await RunUntilStoppedAsync(host, owner, [agent, partner], pump: true);
            stopped = room.Room.RoomId;
            await host.Rooms.CommandAsync(owner, stopped, room.State.Version, Guid.NewGuid(), AlphaRoomCommand.Cancel, null, default);
            hold = await HoldOf(host, owner, CodexKey);
            valid = Request(request, CodexKey, hold, reason: "unknown");
            bench.Clock.Advance(TimeSpan.FromSeconds(30));
            var now = bench.Clock.GetUtcNow();
            var usage = await Send(listener, peer, Release, Request(Guid.NewGuid(), CodexKey, hold, now, reason: "usageLimited"));
            var signIn = await Send(listener, peer, Release, Request(Guid.NewGuid(), CodexKey, hold, signedIn: true, reason: "authRequired"));
            Check(hold.Reason == AlphaHoldReason.Unknown && usage.Status == 403 && signIn.Status == 403 && seat.Clears == 0 && seat.Ends == 0 &&
                seat.Record().Pending.Count == 1 && await HoldOf(host, owner, CodexKey) == hold,
                "hold recovery (unknown): a release for a usage limit or a sign-in never releases an Unknown hold");
            var withReset = await Send(listener, peer, Release, Request(Guid.NewGuid(), CodexKey, hold, now, reason: "unknown"));
            var withSignIn = await Send(listener, peer, Release, Request(Guid.NewGuid(), CodexKey, hold, signedIn: false, reason: "unknown"));
            Check(withReset.Status == 400 && withSignIn.Status == 400 && seat.Ends == 0,
                "hold recovery (unknown): a release takes neither a reset time nor a sign-in confirmation");

            // Even with the client gone, a launch of this run is not confirmed: this host could still be starting it.
            bench.Processes.Client(running: false);
            var unconfirmed = await Send(listener, peer, Release, valid);
            var unknownList = await Send(listener, peer, Holds);
            AlphaHoldContractSample.Record("unknownHeld", unknownList.Status, unknownList.Data);
            var view = (await host.Holds.ListAsync(owner, default)).Single(a => a.AccountKey == CodexKey.Id);
            Check(unconfirmed.Status == 409 && seat.Ends == 0 && seat.Record().Pending.Count == 1 && view.Seat.UsageHold == "unended" &&
                Blocked(view) == "seat.client_unconfirmed" && await HoldOf(host, owner, CodexKey) == hold,
                "hold recovery (unknown): a launch of this run is never confirmed as ended, so Poe is restarted first");
            bench.Processes.Client(running: true);

            // A usage hold whose A02 record also has an unended launch is Unknown on the seat: refused before any clearance.
            bench.Stop(limited.AgentId, TurnStatus.UsageLimited);
            bench.LeaveUnended = true;
            var other = await RunUntilStoppedAsync(host, owner, [limited.AgentId, partner], pump: true);
            bench.LeaveUnended = false;
            await host.Rooms.CommandAsync(owner, other.Room.RoomId, other.State.Version, Guid.NewGuid(), AlphaRoomCommand.Cancel, null, default);
            var limit = await HoldOf(host, owner, ClaudeKey);
            bench.Clock.Advance(TimeSpan.FromSeconds(30));
            var refused = await Send(listener, peer, Release, Request(Guid.NewGuid(), ClaudeKey, limit, bench.Clock.GetUtcNow()));
            Check(refused.Status == 409 && limited.Clears == 0 && limited.Record() is { Held: true, Pending.Count: 1 } &&
                Blocked((await host.Holds.ListAsync(owner, default)).Single(a => a.AccountKey == ClaudeKey.Id)) == "seat.client_unconfirmed",
                "hold recovery: a usage hold with an unended A02 launch stays held and nothing is cleared");
            await app.StopAsync();
        }

        long sequence;
        await using (var app = await bench.BuildAsync(server, peer, listener = new()))
        {
            await app.StartAsync();
            var owner = app.Services.GetRequiredService<Caller>();
            var host = app.Services.GetRequiredService<AlphaRooms>();
            async Task<AlphaHoldRecovery.AccountView> View() => (await host.Holds.ListAsync(owner, default)).Single(a => a.AccountKey == CodexKey.Id);
            async Task Stays(int status, string blocked, string check)
            {
                int ends = seat.Ends;
                var answer = await Send(listener, peer, Release, valid);
                Check(answer.Status == status && Blocked(await View()) == blocked && seat.Ends == ends && seat.Record().Pending.Count == 1 &&
                    await HoldOf(host, owner, CodexKey) == hold && !await Selectable(host, owner, agent), "hold recovery (unknown): " + check);
            }
            await Stays(409, "seat.client_unconfirmed", "the account stays held while the seat worker of the lost turn is still running");
            bench.Processes.Fails = true;
            await Stays(409, "seat.client_unconfirmed", "a process list that cannot be read confirms nothing");
            bench.Processes.Fails = false;
            bench.Processes.Running.Clear();
            await Stays(409, "seat.client_unconfirmed", "an empty process list confirms nothing");
            bench.Processes.Running.Add(new(4, 0, "System", null));
            async Task Offered(string check) => Check((await View()).Holds.Single() is { Reason: "unknown", Releasable: true, BlockedReason: null },
                "hold recovery (unknown): " + check);
            await Offered("after a restart, with the client gone, the list offers the release");

            // The client is all that counts: not a later process under its number, nor what the seat reports, nor the time.
            bench.Processes.Running.Add(new(FixtureProcesses.Worker, 4, "notepad.exe", null));
            await Offered("another program under the number of the ended client does not keep the account held");
            seat.Stub.Availability = NativeSeatAvailability.AuthRequired;
            await Offered("a seat that is signed out can be released from its lost turn");
            seat.Stub.Throws = true;
            await Offered("a seat whose status cannot be read can be released from its lost turn");
            (seat.Stub.Throws, seat.Stub.Availability) = (false, NativeSeatAvailability.Ready);
            bench.Clock.Advance(TimeSpan.FromHours(-1));
            await Offered("a clock that was ahead when the turn was lost does not keep the account held");
            bench.Clock.Advance(TimeSpan.FromHours(1));
            seat.Stub.Unqualified = true;
            await Stays(403, AlphaNativeSeat.QualificationRequired, "a seat that is not qualified keeps its hold");
            seat.Stub.Unqualified = false;
            string file = Path.Combine(bench.Directory, CodexKey.Id + ".hold.json");
            byte[] whole = File.ReadAllBytes(file);
            File.WriteAllText(file, "{}");
            var damaged = await Send(listener, peer, Release, valid);
            string? shown = Blocked(await View());
            File.WriteAllBytes(file, whole);
            Check(damaged.Status == 503 && shown == "seat.usage_hold_unreadable" && await HoldOf(host, owner, CodexKey) == hold,
                "hold recovery (unknown): a seat record that cannot be read keeps the hold");
            await ExpectCode(ErrorCode.Unauthorized, "hold recovery (unknown) refuses a non-owner caller",
                () => host.Holds.ReleaseAsync(new Caller(Guid.NewGuid()), request, new(CodexKey.Id, hold.RoomId, hold.Sequence, hold.Reason), default));

            // The A02 write fails, leaves the launch, or finds one that began after the host's look.
            seat.EndFails = true;
            var failed = await Send(listener, peer, Release, valid);
            seat.EndFails = false;
            seat.EndIgnored = true;
            var unverified = await Send(listener, peer, Release, valid);
            seat.EndIgnored = false;
            Check(failed.Status == 503 && unverified.Status == 503 && seat.Record().Pending.Count == 1 && await HoldOf(host, owner, CodexKey) == hold,
                "hold recovery (unknown): the store is released only after a fresh read shows that no launch is pending");
            foreach (bool recorded in new[] { true, false })
            {
                var late = Guid.NewGuid();
                seat.BeforeEnd = () =>
                {
                    var writer = bench.OtherHost(CodexKey, bench.Clock);
                    var started = recorded ? writer.Recorder(bench.Processes).Started : null;
                    writer.TryBegin(bench.LaunchOwner, late);
                    bench.Processes.Client(running: true);
                    started?.Invoke(FixtureProcesses.Worker);
                    bench.Processes.Client(running: false);
                };
                var raced = await Send(listener, peer, Release, valid);
                seat.BeforeEnd = null;
                Check(raced.Status == 409 && seat.Record().Pending.Count == 2 && await HoldOf(host, owner, CodexKey) == hold,
                    $"hold recovery (unknown): a launch {(recorded ? "whose client has ended already" : "without a recorded client")}, begun between the look and the A02 write, refuses the release, and both launches survive");
                bench.OtherHost(CodexKey, bench.Clock).End(late, false);
            }
            // The last writer recorded no process, so from here on nothing is known about the pending launch.
            await Stays(409, "seat.client_unconfirmed", "a launch without recorded processes is never confirmed as ended");
            await app.StopAsync();
        }

        // The same account after a second lost turn is a new hold with its own launch, so a fresh record stands in for that.
        File.Delete(Path.Combine(bench.Directory, CodexKey.Id + ".hold.json"));
        SeatUsageHoldFile.Initialize(bench.Directory, CodexKey);
        var lost = bench.OtherHost(CodexKey, bench.Clock);
        var (record, _) = lost.Recorder(bench.Processes);
        lost.TryBegin(bench.LaunchOwner, Guid.NewGuid());
        bench.Processes.Client(running: true);
        record(FixtureProcesses.Worker);
        bench.Processes.Client(running: false);
        await using (var app = await bench.BuildAsync(server, peer, listener = new()))
        {
            await app.StartAsync();
            var owner = app.Services.GetRequiredService<Caller>();
            var host = app.Services.GetRequiredService<AlphaRooms>();
            using (var blocker = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(bench.Data, "rooms.sqlite"), Pooling = false }.ToString()))
            {
                blocker.Open();
                using (var begin = blocker.CreateCommand()) { begin.CommandText = "BEGIN IMMEDIATE"; begin.ExecuteNonQuery(); }
                var interrupted = await Send(listener, peer, Release, valid);
                Check(interrupted.Status == 503 && seat.Record().Pending.Count == 0 && await HoldOf(host, owner, CodexKey) == hold &&
                    !await Selectable(host, owner, agent),
                    "hold recovery (unknown): a store fault after the A02 write keeps the store hold and admission closed");
                using var rollback = blocker.CreateCommand();
                rollback.CommandText = "ROLLBACK";
                rollback.ExecuteNonQuery();
            }
            int launches = bench.Launches;
            var released = await Send(listener, peer, Release, valid);
            AlphaHoldContractSample.Record("unknownRelease", released.Status, released.Data, valid);
            sequence = released.Data.GetProperty("release").GetProperty("sequence").GetInt64();
            var replay = await Send(listener, peer, Release, valid);
            var again = await Send(listener, peer, Release, Request(Guid.NewGuid(), CodexKey, hold, reason: "unknown"));
            var saved = (await host.Holds.ListAsync(owner, default)).Single(a => a.AccountKey == CodexKey.Id);
            Check(released.Status == 200 && replay.Status == 200 && again.Status == 409 &&
                replay.Data.GetProperty("release").GetProperty("sequence").GetInt64() == sequence &&
                saved is { Holds.Length: 0, Seat.UsageHold: "clear" } && saved.Releases.Single() is { Reason: "unknown", ClientEndedUtc: not null,
                    SeatHoldClearedUtc: null, ReadyObservedUtc: null, LimitResetObservedUtc: null, SignInConfirmed: false } &&
                await Selectable(host, owner, agent) && bench.Launches == launches,
                "hold recovery (unknown): the retry completes the release once, records the host's confirmation and launches nothing");
            var history = await host.Rooms.GetAsync(owner, stopped, default);
            Check(history.State.State == PeerRoomState.Cancelled && history.Events.Single(e => e.Sequence == hold.Sequence).Status == TurnStatus.Unknown,
                "hold recovery (unknown): the lost turn stays Unknown in its room");
            await app.StopAsync();
        }
        await using (var app = await bench.BuildAsync(server, peer, listener = new()))
        {
            await app.StartAsync();
            var owner = app.Services.GetRequiredService<Caller>();
            var host = app.Services.GetRequiredService<AlphaRooms>();
            Check(await Selectable(host, owner, agent) &&
                (await RunUntilStoppedAsync(host, owner, [agent, partner], pump: true)).State.State == PeerRoomState.Completed,
                "hold recovery (unknown): the release survives a restart and the account takes part in a new room");
            await app.StopAsync();
        }
    }

    // An Unknown beside another hold keeps the account held, whichever of them a request names: a second Unknown, or a hold from before
    // the seat was bound to its key. So does an index row that no settlement explains. Their clients have all ended.
    static async Task CheckUnknownBesideAnotherAsync(X509Certificate2 server, X509Certificate2 peer)
    {
        Guid partner = AlphaRooms.FixtureAgent(1);
        async Task Lose(WebApplication app, Bench bench, Guid agent, TurnStatus ending)
        {
            var (owner, host) = (app.Services.GetRequiredService<Caller>(), app.Services.GetRequiredService<AlphaRooms>());
            bench.Stop(agent, ending);
            var room = await RunUntilStoppedAsync(host, owner, [agent, partner], pump: true);
            await host.Rooms.CommandAsync(owner, room.Room.RoomId, room.State.Version, Guid.NewGuid(), AlphaRoomCommand.Cancel, null, default);
        }
        static object Named(SeatHoldKey key, AlphaHoldRecovery.HoldView hold, DateTimeOffset now) => new
        {
            idempotencyKey = Guid.NewGuid(), accountKey = key.Id, hold.RoomId, hold.Sequence, hold.Reason,
            limitResetObservedUtc = hold.Reason == "usageLimited" ? now : (DateTimeOffset?)null,
            signInConfirmed = hold.Reason == "authRequired" ? true : (bool?)null
        };

        using (var bench = new Bench())
        {
            TrackedSeat[] bound = [bench.Bind(0, CodexKey), bench.Bind(2, OtherKey)];
            await using (var app = await bench.BuildAsync(server, peer, new AlphaHostChecks.InMemoryServer()))
            {
                await app.StartAsync();
                foreach (var seat in bound) await Lose(app, bench, seat.AgentId, TurnStatus.Unknown);
                await app.StopAsync();
            }
            // A crafted index: both settlements under the first account, and rows of the second that nothing explains any more.
            using (var raw = Database(bench)) Sql(raw, "DROP TRIGGER alpha_holds_update; UPDATE alpha_holds SET " +
                $"account='{AlphaAccounts.FromHoldKey(CodexKey.Id):D}' WHERE account='{AlphaAccounts.FromHoldKey(OtherKey.Id):D}'");
            bench.Processes.Client(running: false);
            var listener = new AlphaHostChecks.InMemoryServer();
            await using (var app = await bench.BuildAsync(server, peer, listener))
            {
                await app.StartAsync();
                var (owner, host) = (app.Services.GetRequiredService<Caller>(), app.Services.GetRequiredService<AlphaRooms>());
                async Task<AlphaHoldRecovery.HoldView[]> Shown(SeatHoldKey key) => (await host.Holds.ListAsync(owner, default)).Single(a => a.AccountKey == key.Id).Holds;
                var (two, unexplained) = (await Shown(CodexKey), await Shown(OtherKey));
                List<int> answers = [];
                foreach (var hold in two) answers.Add((await Send(listener, peer, Release, Named(CodexKey, hold, bench.Clock.GetUtcNow()))).Status);
                var row = await Send(listener, peer, Release, Named(OtherKey, unexplained.Single(), bench.Clock.GetUtcNow()));
                Check(two.Length == 2 && two.All(h => h is { Reason: "unknown", Releasable: false, BlockedReason: AlphaHoldRecovery.Unknown }) &&
                    answers.SequenceEqual([403, 403]) && (await Shown(CodexKey)).SequenceEqual(two),
                    "hold recovery (unknown): two lost turns on one account keep it held, and neither can be released");
                Check(unexplained.Single() is { Sequence: 0, AgentId: null, HeldUtc: null, Reason: "unknown", Releasable: false, BlockedReason: AlphaHoldRecovery.Unknown } &&
                    row.Status == 409 && (await Shown(OtherKey)).SequenceEqual(unexplained) && bound.All(s => s.Ends == 0 && s.Record().Pending.Count == 1),
                    "hold recovery (unknown): an index row that no lost turn explains is listed and can never be released");
                await app.StopAsync();
            }
        }

        // The same for two holds that could each be released alone.
        using (var bench = new Bench())
        {
            TrackedSeat[] bound = [bench.Bind(0, CodexKey), bench.Bind(2, OtherKey)];
            var listener = new AlphaHostChecks.InMemoryServer();
            await using var app = await bench.BuildAsync(server, peer, listener);
            await app.StartAsync();
            await Lose(app, bench, bound[0].AgentId, TurnStatus.UsageLimited);
            await Lose(app, bench, bound[1].AgentId, TurnStatus.AuthRequired);
            using (var raw = Database(bench)) Sql(raw, "DROP TRIGGER alpha_holds_update; UPDATE alpha_holds SET " +
                $"account='{AlphaAccounts.FromHoldKey(CodexKey.Id):D}' WHERE account='{AlphaAccounts.FromHoldKey(OtherKey.Id):D}'");
            bench.Clock.Advance(TimeSpan.FromSeconds(30));
            var (owner, host) = (app.Services.GetRequiredService<Caller>(), app.Services.GetRequiredService<AlphaRooms>());
            async Task<AlphaHoldRecovery.HoldView[]> Shown() => (await host.Holds.ListAsync(owner, default)).Single(a => a.AccountKey == CodexKey.Id).Holds;
            var two = await Shown();
            List<int> answers = [];
            foreach (var hold in two) answers.Add((await Send(listener, peer, Release, Named(CodexKey, hold, bench.Clock.GetUtcNow()))).Status);
            Check(two.Select(h => h.Reason).Order().SequenceEqual(["authRequired", "usageLimited"]) &&
                two.All(h => h is { Releasable: false, BlockedReason: AlphaHoldRecovery.Multiple }) &&
                answers.SequenceEqual([409, 409]) && (await Shown()).SequenceEqual(two) && bound[0].Clears == 0,
                "hold recovery: two holds of different kinds on one account keep it held, and neither can be released");
            await app.StopAsync();
        }

        foreach (var (before, blocked) in new[] { (TurnStatus.UsageLimited, AlphaHoldRecovery.Legacy), (TurnStatus.Unknown, AlphaHoldRecovery.Unknown) })
        {
            using var bench = new Bench();
            var first = bench.Bind(2, CodexKey);
            Guid unbound = AlphaRooms.FixtureAgent(0);
            await using (var app = await bench.BuildAsync(server, peer, new AlphaHostChecks.InMemoryServer()))
            {
                await app.StartAsync();
                await Lose(app, bench, unbound, before);
                await Lose(app, bench, first.AgentId, TurnStatus.Unknown);
                await app.StopAsync();
            }
            // The seat's record also notes a limit for a turn that was stopped.
            var (writer, launch) = (bench.OtherHost(CodexKey, bench.Clock), Guid.NewGuid());
            writer.Recorder(bench.Processes);
            writer.TryBegin(bench.LaunchOwner, launch);
            writer.End(launch, usageLimited: true);
            bench.Clock.Advance(TimeSpan.FromSeconds(30));
            bench.Processes.Client(running: false);
            bench.Seats.Clear();
            var rebound = bench.Bind(0, CodexKey);
            var listener = new AlphaHostChecks.InMemoryServer();
            await using (var app = await bench.BuildAsync(server, peer, listener))
            {
                await app.StartAsync();
                var (owner, host) = (app.Services.GetRequiredService<Caller>(), app.Services.GetRequiredService<AlphaRooms>());
                var shown = (await host.Holds.ListAsync(owner, default)).Single().Holds;
                List<int> answers = [];
                foreach (var hold in shown) answers.Add((await Send(listener, peer, Release, Named(CodexKey, hold, bench.Clock.GetUtcNow()))).Status);
                // A limit under the old registration is a usage hold already, so the seat's own limit is no row of its own then.
                Check(shown.Select(h => (h.Reason, h.Sequence == 0, h.BlockedReason)).SequenceEqual(before == TurnStatus.Unknown
                        ? [("unknown", false, blocked), ("unknown", false, blocked), ("usageLimited", true, AlphaHoldRecovery.Legacy)]
                        : [("unknown", false, blocked), ("usageLimited", false, blocked)]) && answers.All(status => status == 403) &&
                    rebound.Ends + rebound.Clears == 0 && rebound.Record() is { Held: true, Pending.Count: 1 } &&
                    (await host.Holds.ListAsync(owner, default)).Single().Holds.SequenceEqual(shown),
                    $"hold recovery (unknown): an older hold for {before} under the seat's provider registration keeps every hold on the account");
                await app.StopAsync();
            }
        }
    }

    // The seat's own record can hold an account without a hold in the store, or beside one: a limit noted for a stopped turn, a
    // launch whose end was not saved. Each has its own release, so no account stays held with nothing left to release.
    static async Task CheckSeatRecordReleaseAsync(X509Certificate2 server, X509Certificate2 peer)
    {
        using var bench = new Bench();
        var seat = bench.Bind(0, CodexKey);
        var signedOut = bench.Bind(2, ClaudeKey);
        Guid agent = seat.AgentId, partner = AlphaRooms.FixtureAgent(1);
        static object InSeat(SeatHoldKey key, string reason, DateTimeOffset? reset = null) => new
        {
            idempotencyKey = Guid.NewGuid(), accountKey = key.Id, roomId = Guid.Empty, sequence = 0L, reason, limitResetObservedUtc = reset
        };
        static (string, bool, string?)[] Shown(AlphaHoldRecovery.AccountView account) =>
            [.. account.Holds.Select(h => (h.Reason + (h.Sequence == 0 ? " in the seat" : ""), h.Releasable, h.BlockedReason))];
        // A launch of an earlier run that this account's record still has. Its worker is in the process list until a check ends it.
        void Leave(TrackedSeat of, bool limited)
        {
            var record = bench.OtherHost(of.Key, bench.Clock);
            var (started, _) = record.Recorder(bench.Processes);
            var (first, second) = (Guid.NewGuid(), Guid.NewGuid());
            if (record.TryBegin(bench.LaunchOwner, first) != SeatUsageAdmission.Admitted || record.TryBegin(bench.LaunchOwner, second) != SeatUsageAdmission.Admitted)
                throw new InvalidOperationException("Fixture seat was not admitted.");
            started(FixtureProcesses.Worker);
            record.End(first, limited);
        }
        var listener = new AlphaHostChecks.InMemoryServer();
        AlphaAccountHold signIn, usage;
        await using (var app = await bench.BuildAsync(server, peer, listener))
        {
            await app.StartAsync();
            var owner = app.Services.GetRequiredService<Caller>();
            var host = app.Services.GetRequiredService<AlphaRooms>();
            async Task<AlphaHoldRecovery.AccountView> View(SeatHoldKey key) => (await host.Holds.ListAsync(owner, default)).Single(a => a.AccountKey == key.Id);

            // A limit that only the seat noted, because the owner stopped that turn. It is released in the same run.
            var record = bench.OtherHost(CodexKey, bench.Clock);
            var launch = Guid.NewGuid();
            record.TryBegin(bench.LaunchOwner, launch);
            Check((await View(CodexKey)).Holds.Length == 0, "hold recovery (seat record): the launch of a running turn is not a hold");
            record.End(launch, usageLimited: true);
            bench.Clock.Advance(TimeSpan.FromSeconds(30));
            var now = bench.Clock.GetUtcNow();
            Check(Shown(await View(CodexKey)).SequenceEqual([("usageLimited in the seat", true, null)]) && !await Selectable(host, owner, agent),
                "hold recovery (seat record): a limit that no room recorded is listed and can be released");
            var wrongKind = await Send(listener, peer, Release, InSeat(CodexKey, "unknown"));
            var early = await Send(listener, peer, Release, InSeat(CodexKey, "usageLimited", now.AddMinutes(-5)));
            var noReset = await Send(listener, peer, Release, InSeat(CodexKey, "usageLimited"));
            var late = await Send(listener, peer, Release, InSeat(CodexKey, "usageLimited", now.AddMinutes(5)));
            var offset = await Send(listener, peer, Release, InSeat(CodexKey, "usageLimited", now.ToOffset(TimeSpan.FromHours(1))));
            var halfNamed = await Send(listener, peer, Release, new { idempotencyKey = Guid.NewGuid(), accountKey = CodexKey.Id, roomId = Guid.NewGuid(), sequence = 0L,
                reason = "usageLimited", limitResetObservedUtc = now });
            var otherAccount = await Send(listener, peer, Release, InSeat(ClaudeKey, "usageLimited", now));
            Check(wrongKind.Status == 403 && early.Status == 403 && noReset.Status == 400 && late.Status == 403 && offset.Status == 400 && halfNamed.Status == 400 &&
                otherAccount.Status == 409 && seat.Record().Held,
                "hold recovery (seat record): the release needs its own kind, a reset after the limit and the right account");
            await ExpectCode(ErrorCode.Unauthorized, "hold recovery (seat record) refuses a non-owner caller",
                () => host.Holds.ReleaseAsync(new Caller(Guid.NewGuid()), Guid.NewGuid(), new(CodexKey.Id, Guid.Empty, 0, AlphaHoldReason.UsageLimited, now), default));
            await ExpectCode(ErrorCode.Unauthorized, "hold recovery (seat record): a non-owner does not learn what can be released",
                () => host.Holds.CurrentAsync(new Caller(Guid.NewGuid()), agent, default));
            var released = await Send(listener, peer, Release, InSeat(CodexKey, "usageLimited", now));
            AlphaHoldContractSample.Record("seatRelease", released.Status, released.Data);
            var again = await Send(listener, peer, Release, InSeat(CodexKey, "usageLimited", now));
            Check(released.Status == 200 && released.Data.GetProperty("release").ValueKind == JsonValueKind.Null && again.Status == 409 &&
                !seat.Record().Held && await View(CodexKey) is { Holds.Length: 0, Releases.Length: 0 } && await Selectable(host, owner, agent),
                "hold recovery (seat record): the release clears the seat's record once and adds nothing to the store");

            // A usage limit and a sign-in stop, each beside a launch of the same account that never ended.
            bench.LeaveUnended = true;
            bench.Stop(agent, TurnStatus.UsageLimited);
            var limited = await RunUntilStoppedAsync(host, owner, [agent, partner], pump: true);
            await host.Rooms.CommandAsync(owner, limited.Room.RoomId, limited.State.Version, Guid.NewGuid(), AlphaRoomCommand.Cancel, null, default);
            bench.Stop(signedOut.AgentId, TurnStatus.AuthRequired);
            var stopped = await RunUntilStoppedAsync(host, owner, [signedOut.AgentId, partner], pump: true);
            bench.LeaveUnended = false;
            await host.Rooms.CommandAsync(owner, stopped.Room.RoomId, stopped.State.Version, Guid.NewGuid(), AlphaRoomCommand.Cancel, null, default);
            (usage, signIn) = (await HoldOf(host, owner, CodexKey), await HoldOf(host, owner, ClaudeKey));
            bench.Clock.Advance(TimeSpan.FromSeconds(30));
            Check(Shown(await View(CodexKey)).SequenceEqual([("usageLimited", false, "seat.client_unconfirmed")]) &&
                Shown(await View(ClaudeKey)).SequenceEqual([("authRequired", false, "seat.client_unconfirmed")]),
                "hold recovery (seat record): a launch that may still run keeps a usage and a sign-in hold");
            await app.StopAsync();
        }

        signedOut.Stub.Availability = NativeSeatAvailability.Ready;
        await using (var app = await bench.BuildAsync(server, peer, listener = new()))
        {
            await app.StartAsync();
            var owner = app.Services.GetRequiredService<Caller>();
            var host = app.Services.GetRequiredService<AlphaRooms>();
            async Task<AlphaHoldRecovery.AccountView> View(SeatHoldKey key) => (await host.Holds.ListAsync(owner, default)).Single(a => a.AccountKey == key.Id);
            int clears = seat.Clears;
            var running = await Send(listener, peer, Release, Request(Guid.NewGuid(), CodexKey, usage, bench.Clock.GetUtcNow()));
            Check(running.Status == 409 && seat.Clears == clears && seat.Record() is { Held: true, Pending.Count: 1 },
                "hold recovery (seat record): after a restart the usage hold stays while the client of the other launch is running");
            bench.Processes.Client(running: false);
            signedOut.Stub.Availability = NativeSeatAvailability.AuthRequired;
            var notReady = await Send(listener, peer, Release, Request(Guid.NewGuid(), ClaudeKey, signIn, signedIn: true));
            Check(notReady.Status == 409 && signedOut.Record().Pending.Count == 1 && Shown(await View(ClaudeKey)).SequenceEqual([("authRequired", false, "seat.not_ready")]),
                "hold recovery (seat record): an ended client alone does not release a sign-in hold");
            signedOut.Stub.Availability = NativeSeatAvailability.Ready;
            Check(Shown(await View(CodexKey)).SequenceEqual([("usageLimited", true, null)]) && Shown(await View(ClaudeKey)).SequenceEqual([("authRequired", true, null)]),
                "hold recovery (seat record): once the client has ended, both holds can be released by their own rules");
            // The seat turns out to be signed out once its leftover launch no longer hides that.
            signedOut.BeforeEnd = () => signedOut.Stub.Availability = NativeSeatAvailability.AuthRequired;
            var hidden = await Send(listener, peer, Release, Request(Guid.NewGuid(), ClaudeKey, signIn, signedIn: true));
            signedOut.BeforeEnd = null;
            Check(hidden.Status == 409 && signedOut.Record().Pending.Count == 0 && await HoldOf(host, owner, ClaudeKey) == signIn,
                "hold recovery (seat record): a sign-in hold is released on what the seat reports after its launches are ended");
            signedOut.Stub.Availability = NativeSeatAvailability.Ready;
            var releasedUsage = await Send(listener, peer, Release, Request(Guid.NewGuid(), CodexKey, usage, bench.Clock.GetUtcNow()));
            var releasedSignIn = await Send(listener, peer, Release, Request(Guid.NewGuid(), ClaudeKey, signIn, signedIn: true));
            Check(releasedUsage.Status == 200 && releasedSignIn.Status == 200 && seat.Record() is { Held: false, Pending.Count: 0 } &&
                await Selectable(host, owner, agent) && await Selectable(host, owner, signedOut.AgentId),
                "hold recovery (seat record): a usage and a sign-in hold with a leftover launch are released");
            bench.Stop(agent, TurnStatus.Unknown);
            var lost = await RunUntilStoppedAsync(host, owner, [agent, partner], pump: true);
            await host.Rooms.CommandAsync(owner, lost.Room.RoomId, lost.State.Version, Guid.NewGuid(), AlphaRoomCommand.Cancel, null, default);
            await app.StopAsync();
        }

        // The lost turn had also met its limit, and the other account has a launch whose end was not saved and no hold in the store.
        File.Delete(Path.Combine(bench.Directory, CodexKey.Id + ".hold.json"));
        SeatUsageHoldFile.Initialize(bench.Directory, CodexKey);
        bench.Processes.Client(running: true);
        Leave(seat, limited: true);
        Leave(signedOut, limited: false);
        bench.Processes.Client(running: false);
        await using (var app = await bench.BuildAsync(server, peer, listener = new()))
        {
            await app.StartAsync();
            var owner = app.Services.GetRequiredService<Caller>();
            var host = app.Services.GetRequiredService<AlphaRooms>();
            async Task<AlphaHoldRecovery.AccountView> View(SeatHoldKey key) => (await host.Holds.ListAsync(owner, default)).Single(a => a.AccountKey == key.Id);
            bench.Clock.Advance(TimeSpan.FromSeconds(30));
            Check(Shown(await View(CodexKey)).SequenceEqual([("unknown", true, null), ("usageLimited in the seat", true, null)]),
                "hold recovery (seat record): a limit beside an Unknown hold is listed as its own hold");
            var unknown = await Send(listener, peer, Release, Request(Guid.NewGuid(), CodexKey, await HoldOf(host, owner, CodexKey), reason: "unknown"));
            Check(unknown.Status == 200 && seat.Record() is { Held: true, Pending.Count: 0 } && !await Selectable(host, owner, agent) &&
                Shown(await View(CodexKey)).SequenceEqual([("usageLimited in the seat", true, null)]),
                "hold recovery (seat record): releasing the Unknown hold leaves the limit, which stays releasable");
            var limit = await Send(listener, peer, Release, InSeat(CodexKey, "usageLimited", bench.Clock.GetUtcNow()));
            Check(Shown(await View(ClaudeKey)).SequenceEqual([("unknown in the seat", true, null)]) && !await Selectable(host, owner, signedOut.AgentId),
                "hold recovery (seat record): a launch whose end was not saved is listed after a restart");
            var unsaved = await Send(listener, peer, Release, InSeat(ClaudeKey, "unknown"));
            Check(limit.Status == 200 && unsaved.Status == 200 && signedOut.Record() is { Held: false, Pending.Count: 0 } &&
                await Selectable(host, owner, agent) && await Selectable(host, owner, signedOut.AgentId),
                "hold recovery (seat record): both accounts take part again");

            // A failed sign-in beside a limit that only the seat noted. Neither may wait for the other for good.
            bench.Processes.Client(running: true);
            bench.Stop(signedOut.AgentId, TurnStatus.AuthRequired);
            var stopped = await RunUntilStoppedAsync(host, owner, [signedOut.AgentId, partner], pump: true);
            await host.Rooms.CommandAsync(owner, stopped.Room.RoomId, stopped.State.Version, Guid.NewGuid(), AlphaRoomCommand.Cancel, null, default);
            var (writer, launch) = (bench.OtherHost(ClaudeKey, bench.Clock), Guid.NewGuid());
            writer.TryBegin(bench.LaunchOwner, launch);
            writer.End(launch, usageLimited: true);
            signedOut.Stub.Availability = NativeSeatAvailability.Ready;
            bench.Clock.Advance(TimeSpan.FromSeconds(30));
            var (next, blocked) = await host.Holds.CurrentAsync(owner, signedOut.AgentId, default);
            Check(Shown(await View(ClaudeKey)).SequenceEqual([("authRequired", false, "seat.not_ready"), ("usageLimited in the seat", true, null)]) &&
                next is { Reason: AlphaHoldReason.UsageLimited, Sequence: 0 } && blocked is null,
                "hold recovery (seat record): of two holds, the one that can be released now is offered first");
            limit = await Send(listener, peer, Release, InSeat(ClaudeKey, "usageLimited", bench.Clock.GetUtcNow()));
            var confirmed = await Send(listener, peer, Release, Request(Guid.NewGuid(), ClaudeKey, await HoldOf(host, owner, ClaudeKey), signedIn: true));
            Check(limit.Status == 200 && confirmed.Status == 200 && await Selectable(host, owner, signedOut.AgentId),
                "hold recovery (seat record): once the limit is cleared, the sign-in hold is released by its own rule");
            await app.StopAsync();
        }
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
        Check(request.IsCancellationRequested && release is { Sequence: 1 } && !seat.Record().Held && await Selectable(host, owner, seat.AgentId),
            "hold recovery: a request that goes away after the A02 clearance still completes the store release");

        bench.Stop(seat.AgentId, TurnStatus.Unknown);
        room = await RunUntilStoppedAsync(host, owner, [seat.AgentId, AlphaRooms.FixtureAgent(1)], pump: false);
        await host.Rooms.CommandAsync(owner, room.Room.RoomId, room.State.Version, Guid.NewGuid(), AlphaRoomCommand.Cancel, null, default);
        hold = await HoldOf(host, owner, CodexKey);
        bench.Processes.Client(running: false);
        await app.DisposeAsync();
        await using var later = await bench.BuildAsync(server, peer);
        (owner, host) = (later.Services.GetRequiredService<Caller>(), later.Services.GetRequiredService<AlphaRooms>());
        using var closed = new CancellationTokenSource();
        seat.BeforeEnd = closed.Cancel;
        (release, _) = await host.Holds.ReleaseAsync(owner, Guid.NewGuid(), new(CodexKey.Id, hold.RoomId, hold.Sequence, hold.Reason), closed.Token);
        Check(closed.IsCancellationRequested && release is { Sequence: 2 } && seat.Record().Pending.Count == 0 && await Selectable(host, owner, seat.AgentId),
            "hold recovery: a request that goes away while the lost launches are ended still completes the store release");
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
