using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Poe.AgentRegistry;
using Poe.Collaboration.Engine;
using Poe.Collaboration.Engine.Peer;
using Poe.Contracts;
using Poe.Contracts.V2;
using Poe.Policy;
using Poe.Providers;
using Poe.Usage;
using PoeWin;

internal static partial class AlphaHostChecks
{
    const string Prefix = AlphaRoomsEndpoints.Prefix;
    const string Rooms = Prefix + "/rooms";

    internal static async Task Run(X509Certificate2 server, X509Certificate2 peer, X509Certificate2 stranger, bool listener)
    {
        CheckConfiguration(server, peer);
        await AlphaHostNativeChecks.RunAsync(server, peer);
        await CheckRequestBoundaryAsync(server, peer, stranger);
        await CheckAdmissionAsync(server, peer, "stale grant", (turn, _) =>
        {
            turn.Grants.RevokeScope(turn.Work.RoomId, turn.Work.Item.To);
            return Task.CompletedTask;
        });
        await CheckAdmissionAsync(server, peer, "quota cap", (turn, _) =>
        {
            turn.Usage.SetBudget(turn.Work.RoomId, BudgetDimension.Room, turn.Work.RoomId, 0);
            return Task.CompletedTask;
        });
        await CheckAdmissionAsync(server, peer, "stale room revision", async (turn, host) =>
        {
            var room = await host.Rooms.GetAsync(turn.Owner, turn.Work.RoomId, default);
            await Command(host, turn.Owner, room, AlphaRoomCommand.Steer, "Update the focus.");
        });
        await CheckPolicyRefusalAsync(server, peer, "policy.budget_exhausted", (turn, _) =>
            turn.Usage.Reserve(Guid.NewGuid(), new(turn.Work.RoomId, turn.Work.RoomId,
                turn.Registry.List(turn.Owner, null, 10).Single(a => a.AgentId == turn.Work.Item.To).ProviderId), 1400));
        await CheckPolicyRefusalAsync(server, peer, RecordedPolicyEngine.Unrecorded, (_, data) =>
            PolicyDecisionChecks.Execute(Path.Combine(data, HostPolicy.DecisionFile), "DROP TABLE decisions"));
        // The host's own checks, before and after it asks policy. The log does not explain these.
        await CheckPolicyRefusalAsync(server, peer, "host.admission_refused", (turn, _) =>
            turn.Grants.RevokeScope(turn.Work.RoomId, turn.Work.Item.To), logged: "");
        await CheckPolicyRefusalAsync(server, peer, "host.admission_refused", (turn, _) =>
            turn.Usage.SetBudget(turn.Work.RoomId, BudgetDimension.Room, turn.Work.RoomId, 1), logged: "Permitted:policy.permitted");
        await CheckPostReservationAsync();
        await CheckQueuedDispatchAsync(server, peer, "private assessment", PeerReasons.PolicyDenied,
            item => item with { Visibility = PeerVisibility.Recipients, Audience = [item.To] });
        await CheckQueuedDispatchAsync(server, peer, "work kind outside the scheduled slot", "host.slot_refused",
            item => item with { Kind = PeerWorkKind.Question });
        await CheckTurnsAsync(server, peer);
        await CheckRosterAsync(server, peer);
        await CheckDeadlineAsync(server, peer);
        await CheckLateResultAsync(server, peer);
        await CheckInterruptedResultAsync(server, peer, AlphaRoomCommand.Cancel);
        await CheckInterruptedResultAsync(server, peer, AlphaRoomCommand.Pause);
        await CheckHeldSeatAsync(server, peer, "Unknown", TurnStatus.Unknown);
        await CheckHeldSeatAsync(server, peer, "adapter fault", TurnStatus.Unknown,
            _ => throw new InvalidOperationException("Fixture adapter fault"));
        await CheckHeldSeatAsync(server, peer, "invalid result", TurnStatus.Unknown,
            _ => new(TurnStatus.Success, "Invalid usage must withhold this answer.", new(-1, 0), null, []));
        await CheckHeldSeatAsync(server, peer, "provider-routed reply", TurnStatus.Unknown,
            request => new(TurnStatus.Success, "Routing must withhold this answer.", new(2, 3), null, [],
                new(MessageKind.Question, [request.AgentId], null)));
        await CheckHeldSeatAsync(server, peer, "UsageLimited", TurnStatus.UsageLimited);
        await CheckHeldSeatAsync(server, peer, "AuthRequired", TurnStatus.AuthRequired);
        await CheckStorageLinksAsync(server, peer);
        await CheckHostStopAsync(server, peer, listener);
        if (listener) await CheckHttpAsync(server, peer, stranger);
    }

    static RoomsPilot.Options Options(X509Certificate2 server, X509Certificate2 peer, int port = 8741) =>
        new(true, port, server.GetCertHashString(HashAlgorithmName.SHA256), peer.GetCertHashString(HashAlgorithmName.SHA256),
            ConfigVersion: 2, Features: new(AlphaRoom: true));

    static void CheckConfiguration(X509Certificate2 server, X509Certificate2 peer)
    {
        string data = Integration.PrivateDirectory();
        try
        {
            var file = new FileInfo(Path.Combine(data, "pilot.json"));
            var options = Options(server, peer);
            RoomsPilot.Options Read(RoomsPilot.Options submitted)
            {
                File.WriteAllText(file.FullName, JsonSerializer.Serialize(submitted));
                return RoomsPilot.ReadOptions(file);
            }
            void Refuse(RoomsPilot.Options submitted, string reason)
            {
                try { Read(submitted); }
                catch (InvalidDataException e) when (e.Message.Contains(reason, StringComparison.Ordinal)) { return; }
                throw new InvalidOperationException($"Expected Alpha configuration refusal for {reason}.");
            }
            var seat = new RoomsPilot.SeatOptions("codex", Guid.NewGuid(), Guid.NewGuid(), "fixture-model",
                "S-1-5-21-100-200-300-1001", @"C:\Fixture\codex.exe", new string('a', 64));
            Refuse(options with { ConfigVersion = 1 }, "requires ConfigVersion 2");
            Refuse(options with { Seats = [seat] }, "requires a Claude and a Codex seat");
            Refuse(options with { Seats = [seat, seat with { Family = "claude" }] }, "distinct local accounts");
            Refuse(options with { Seats = [seat, seat with { Family = "antigravity", AccountSid = "S-1-5-21-100-200-300-1002" }] },
                "requires a Claude and a Codex seat");
            var claude = seat with { Family = "claude", AgentId = AlphaRooms.FixtureAgent(0), AccountSid = "S-1-5-21-100-200-300-1002" };
            Refuse(options with { Seats = [seat, claude] }, "native identifiers");
            foreach (var other in new RoomsPilot.FeatureOptions[]
            {
                new(AgentRegistry: true), new(ProjectMemory: true), new(Tools: true), new(AdditionalProviders: true),
                new(LiveSessions: true), new(Engineering: true), new(Channels: true), new(Artifacts: true), new(SyntheticRoom: true)
            })
                Refuse(options with { Features = other with { AlphaRoom = true } }, "AlphaRoom must be enabled alone");
            Check(Read(options).Features == new RoomsPilot.FeatureOptions(AlphaRoom: true),
                "alpha protected fixture configuration requires version 2 and exclusive activation");
        }
        finally { Directory.Delete(data, true); }
    }

    static async Task CheckRequestBoundaryAsync(X509Certificate2 server, X509Certificate2 peer, X509Certificate2 stranger)
    {
        string data = Integration.PrivateDirectory();
        try
        {
            var listener = new InMemoryServer();
            await using var app = await RoomsPilot.BuildAsync(Options(server, peer), server, data, listenerOverride: listener);
            await app.StartAsync();
            var owner = app.Services.GetRequiredService<Caller>();
            var host = app.Services.GetRequiredService<AlphaRooms>();
            var engine = app.Services.GetRequiredService<RoomService>();
            var agents = await host.AgentsAsync(owner, default);
            var create = new CreateRequest(Guid.NewGuid(), "Request boundary", "Compare fixture designs.", "roundtable",
                [.. agents.Take(2).Select(a => new Participant(a.Id, "Review"))], 1);
            var valid = JsonSerializer.Serialize(new { schemaVersion = 1, data = create }, Json);
            const string availability = Prefix + "/availability";
            const string authority = "127.0.0.1:8741";
            const string origin = "https://" + authority;

            async Task<byte[]> Send(string path, int expected, string check, byte[]? body = null,
                IPAddress? remote = null, string requestHost = authority, string scheme = "https",
                string? requestOrigin = origin, string? control = "1", bool authenticated = true,
                string contentType = "application/json", bool streamed = false)
            {
                var http = new DefaultHttpContext();
                http.Connection.RemoteIpAddress = remote ?? IPAddress.Loopback;
                http.Connection.ClientCertificate = authenticated ? peer : stranger;
                http.Request.Method = body is null ? "GET" : "POST";
                http.Request.Scheme = scheme;
                http.Request.Host = new(requestHost);
                http.Request.Path = path;
                if (requestOrigin != null) http.Request.Headers.Origin = requestOrigin;
                if (control != null) http.Request.Headers["X-Poe-Operator"] = control;
                using var input = body is null ? null : new MemoryStream(body);
                if (input is not null)
                {
                    http.Request.Body = input;
                    if (!streamed) http.Request.ContentLength = input.Length;
                    http.Request.ContentType = contentType;
                }
                using var response = new MemoryStream();
                http.Response.Body = response;
                await listener.Dispatch(http.Features);
                Check(http.Response.StatusCode == expected, $"alpha {check} (expected HTTP {expected}, got {http.Response.StatusCode})");
                return response.ToArray();
            }

            byte[] Utf8(string value) => Encoding.UTF8.GetBytes(value);
            await Send(availability, 200, "accepts an authenticated same-host GET without Origin", requestOrigin: null);
            await Send(availability, 401, "rejects the wrong operator", authenticated: false);
            await Send(availability, 403, "rejects a non-loopback peer", remote: IPAddress.Parse("192.0.2.10"));
            await Send(availability, 403, "rejects an unexpected Host", requestHost: "localhost:8741");
            await Send(availability, 403, "rejects an HTTP request", scheme: "http");
            await Send(Rooms, 403, "requires Origin on writes", Utf8(valid), requestOrigin: null);
            await Send(Rooms, 403, "requires operator intent on writes", Utf8(valid), control: null);
            await Send(Rooms, 400, "requires JSON content type", Utf8(valid), contentType: "text/plain");
            await Send(Rooms, 413, "bounds a streamed body without Content-Length", Utf8(new string(' ', 65536) + valid), streamed: true);
            await Send(Rooms, 400, "rejects unsupported envelope versions",
                JsonSerializer.SerializeToUtf8Bytes(new { schemaVersion = 2, data = create }, Json));
            await Send(Rooms, 400, "rejects unsupported room modes",
                JsonSerializer.SerializeToUtf8Bytes(new { schemaVersion = 1, data = create with { Mode = "debate" } }, Json));
            await Send(Rooms, 400, "rejects unknown JSON properties", Utf8(valid.Insert(1, "\"unexpected\":true,")));
            await Send(Rooms, 400, "rejects duplicate JSON properties in a valid request", Utf8(valid.Insert(1, "\"schemaVersion\":1,")));
            Check((await host.Rooms.ListAsync(owner, default)).IsEmpty, "alpha rejected requests produce no rooms");

            string legacyRooms = RoomApi.Prefix + "/rooms";
            var legacy = new CreateRoom(Guid.NewGuid(), null, "Valid legacy room", RoomMode.Roundtable,
                [.. RoomsPilot.SyntheticIds.Select(a => new Participant(a.Agent, "Legacy role"))], RoomLimits.Pilot, Classification.NonSensitive);
            await Send(legacyRooms, 403, "blocks legacy creation with valid v1 seats", Wire.Encode(legacy));
            var draft = await engine.CreateRoomAsync(owner, legacy, default);
            string path = $"{legacyRooms}/{draft.RoomId:D}";
            var detail = Wire.Decode<Room>(await Send(path, 200, "keeps legacy history readable"));
            Check(detail.RoomId == draft.RoomId && detail.Version == draft.Version, "alpha returns the existing v1 draft");
            var command = new RoomCommand(draft.Version, Guid.NewGuid());
            var note = new PostMessage(draft.Version, Guid.NewGuid(), [], MessageKind.Question, null, "A valid legacy brief.");
            await Send(path + "/cancel", 403, "blocks a valid legacy command", Wire.Encode(command));
            await Send(path + "/messages", 403, "blocks a valid legacy message", Wire.Encode(note));
            var updated = await engine.PostMessageAsync(owner, draft.RoomId, note, default);
            var cancelled = await engine.CommandAsync(owner, draft.RoomId, RoomAction.Cancel,
                command with { ExpectedVersion = updated.Version }, default);
            Check(updated.Version == draft.Version + 1 && cancelled.State == RoomState.Cancelled,
                "alpha legacy probes would have applied on the writable v1 service");
            await app.StopAsync();
        }
        finally { Directory.Delete(data, true); }
    }

    internal sealed class InMemoryServer : IServer
    {
        public IFeatureCollection Features { get; } = new FeatureCollection();
        public Func<IFeatureCollection, Task> Dispatch { get; private set; } = null!;

        public Task StartAsync<TContext>(IHttpApplication<TContext> application, CancellationToken cancellationToken) where TContext : notnull
        {
            Dispatch = async features =>
            {
                var context = application.CreateContext(features);
                Exception? error = null;
                try { await application.ProcessRequestAsync(context); }
                catch (Exception e) { error = e; throw; }
                finally { application.DisposeContext(context, error); }
            };
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public void Dispose() { }
    }

    static Task<AlphaRoomSnapshot> Command(AlphaRooms host, Caller owner, AlphaRoomSnapshot room, AlphaRoomCommand command,
        string? note = null) => host.Rooms.CommandAsync(owner, room.Room.RoomId, room.State.Version, Guid.NewGuid(), command, note, default);

    static async Task<AlphaRoomSnapshot> Create(AlphaRooms host, Caller owner, int seats = 3)
    {
        var agents = await host.AgentsAsync(owner, default);
        return await host.CreateAsync(owner, Guid.NewGuid(), "Compare designs", "Compare two local fixture designs.",
            [.. agents.Where(a => a.Selectable).Take(seats).Select((a, i) => new Participant(a.Id, $"Role {i + 1}"))], 1, default);
    }

    static async Task CheckAdmissionAsync(X509Certificate2 server, X509Certificate2 peer, string guard, Func<AlphaDispatch, AlphaRooms, Task> mutate)
    {
        string data = Integration.PrivateDirectory();
        try
        {
            int calls = 0;
            AlphaRooms? host = null;
            var hooks = new AlphaHostHooks(a => new Observer(a, (request, ct) =>
            {
                Interlocked.Increment(ref calls);
                return a.InvokeAsync(request, ct);
            }), (turn, _) => mutate(turn, host!));
            await using var app = await RoomsPilot.BuildAsync(Options(server, peer), server, data, alphaHooks: hooks);
            host = app.Services.GetRequiredService<AlphaRooms>();
            var owner = app.Services.GetRequiredService<Caller>();
            var room = await Command(host, owner, await Create(host, owner), AlphaRoomCommand.Start);
            await host.Rooms.StepAsync(owner, room.Room.RoomId, default);
            var stopped = await host.Rooms.GetAsync(owner, room.Room.RoomId, default);
            Check(calls == 0 && stopped.State.State == PeerRoomState.Paused &&
                stopped.State.StateReason == PeerReasons.DispatchDenied, $"alpha {guard} denies before adapter contact");
        }
        finally { Directory.Delete(data, true); }
    }

    // The reason for a refused turn reaches the room's record and the operator's view of it. logged is what the decision log
    // says of the turn: by default the same refusal, if it could be written.
    static async Task CheckPolicyRefusalAsync(X509Certificate2 server, X509Certificate2 peer, string reason, Action<AlphaDispatch, string> refuse,
        string? logged = null)
    {
        string data = Integration.PrivateDirectory();
        try
        {
            int calls = 0;
            Guid turnId = Guid.Empty;
            var listener = new InMemoryServer();
            var hooks = new AlphaHostHooks(a => new Observer(a, (request, ct) =>
            {
                calls++;
                return a.InvokeAsync(request, ct);
            }), (turn, _) =>
            {
                turnId = turn.Work.Item.ItemId;
                refuse(turn, data);
                return Task.CompletedTask;
            });
            await using var app = await RoomsPilot.BuildAsync(Options(server, peer), server, data, listenerOverride: listener, alphaHooks: hooks);
            var host = app.Services.GetRequiredService<AlphaRooms>();
            var owner = app.Services.GetRequiredService<Caller>();
            async Task<JsonElement> View(Guid room)
            {
                var http = new DefaultHttpContext();
                http.Connection.RemoteIpAddress = IPAddress.Loopback;
                http.Connection.ClientCertificate = peer;
                (http.Request.Method, http.Request.Scheme, http.Request.Host, http.Request.Path) = ("GET", "https", new("127.0.0.1:8741"), $"{Rooms}/{room:D}");
                using var body = new MemoryStream();
                http.Response.Body = body;
                await listener.Dispatch(http.Features);
                return JsonDocument.Parse(body.ToArray()).RootElement.GetProperty("data").Clone();
            }
            var draft = await Create(host, owner);
            await app.StartAsync();
            var fresh = await View(draft.Room.RoomId);
            Check(fresh.GetProperty("refusal").ValueKind == JsonValueKind.Null && fresh.GetProperty("failure").ValueKind == JsonValueKind.Null,
                "alpha a room with no refused or failed turn gives no reason");
            await app.Services.GetRequiredService<AlphaRoomsPump>().StopAsync(default);
            var room = await Command(host, owner, draft, AlphaRoomCommand.Start);
            await host.Rooms.StepAsync(owner, room.Room.RoomId, default);
            room = await host.Rooms.GetAsync(owner, room.Room.RoomId, default);
            Check(calls == 0 && room.State.StateReason == PeerReasons.DispatchDenied &&
                room.Events.Single(e => e.Kind == PeerEventKind.Settled) is { Status: TurnStatus.Denied } settled && settled.Reason == reason &&
                (await View(room.Room.RoomId)).GetProperty("refusal").GetString() == reason, $"alpha shows why a turn was refused ({reason})");
            if (logged is not null)
                Check(string.Join(' ', app.Services.GetRequiredService<SqlitePolicyDecisionLog>().Read().Select(r => $"{r.Outcome}:{r.Reason}")) == logged,
                    $"alpha the decision log does not explain a refusal by the host itself ({(logged.Length == 0 ? "no row" : logged)})");
            else if (reason != RecordedPolicyEngine.Unrecorded)
                Check(app.Services.GetRequiredService<SqlitePolicyDecisionLog>().Read() is [{ Kind: PolicyDecisionKind.Turn, Outcome: PolicyOutcome.Denied } row] &&
                    row.Reason == reason && row.TurnId == turnId && row.RoomId == room.Room.RoomId && row.PolicyVersion == "host.alpha.fixture",
                    "alpha the same refusal is in the decision log");
        }
        finally { Directory.Delete(data, true); }
    }

    static async Task CheckPostReservationAsync()
    {
        using var registryDb = new SqliteConnection("Data Source=:memory:");
        using var usageDb = new SqliteConnection("Data Source=:memory:");
        registryDb.Open();
        usageDb.Open();
        var enrollments = new Dictionary<Guid, HostEnrollment>();
        var owner = new Caller(Guid.NewGuid());
        var registry = new AgentInventory(registryDb, owner.ActorId, id => enrollments.GetValueOrDefault(id), _ => false);
        var selected = new List<(InventoryEntry Entry, AgentRegistration Pin)>();
        foreach (int _ in Enumerable.Range(0, 2))
        {
            Guid id = Guid.NewGuid();
            var adapter = NativeAdapter.CreateSynthetic(id, Guid.NewGuid());
            var pin = await adapter.DiscoverAsync(default);
            enrollments.Add(id, new(pin, adapter));
            var enrollment = await registry.EnrollAsync(owner, id, default);
            selected.Add((await registry.SetEnabledAsync(owner, id, enrollment.Revision, true, default), pin));
        }
        var clock = new MutableClock();
        Guid room = Guid.NewGuid();
        var spec = new RoomSpec(room, room, "Reservation boundary", StrategyRef.Roundtable,
            [.. selected.Select(s => new Seat(s.Entry.AgentId, "Evaluate", s.Entry.Revision))],
            new(2, 5, 45, 60, 65536), Classification.NonSensitive, "host.alpha.fixture",
            SyntheticTurnAuthority.RegistryWatermark(registry, owner), SyntheticTurnAuthority.Capabilities);
        var usage = new UsageLedger(usageDb);
        using var decisions = new PolicyDecisionChecks.Fixture();
        var authority = new SyntheticTurnAuthority(owner, spec, registry, usage, selected, new InMemoryGrantAuthority(), decisions.Log,
            clock.GetUtcNow().AddMinutes(1), clock);
        const long version = 5;
        long currentVersion = version;
        bool checkedAfterReservation = false;
        await ExpectCode(ErrorCode.Denied, () => authority.ReserveAsync(selected[0].Entry.AgentId, Guid.NewGuid(), Guid.NewGuid(), version,
            _ => Task.FromResult(currentVersion), default, _ =>
            {
                var totals = usage.Totals(room, BudgetDimension.Room, room);
                checkedAfterReservation = totals.OpenReservations == 1 && totals.BudgetConsumed == 256;
                currentVersion++;
                return Task.CompletedTask;
            }));
        Check(checkedAfterReservation && usage.Totals(room, BudgetDimension.Room, room) is { OpenReservations: 0, UnavailableTurns: 1 },
            "alpha rechecks the room revision after reserving 256 fixture tokens and checking final seat readiness");
    }

    static async Task CheckQueuedDispatchAsync(X509Certificate2 server, X509Certificate2 peer, string guard, string diagnostic,
        Func<WorkItem, WorkItem> change)
    {
        string data = Integration.PrivateDirectory();
        try
        {
            int calls = 0;
            var hooks = new AlphaHostHooks(a => new Observer(a, (request, ct) =>
            {
                calls++;
                return a.InvokeAsync(request, ct);
            }));
            await using var app = await RoomsPilot.BuildAsync(Options(server, peer), server, data, alphaHooks: hooks);
            var host = app.Services.GetRequiredService<AlphaRooms>();
            var owner = app.Services.GetRequiredService<Caller>();
            var room = await Command(host, owner, await Create(host, owner), AlphaRoomCommand.Start);
            var enqueued = room.Events.First(e => e.Kind == PeerEventKind.Enqueued);
            // Simulate an inconsistent queue in this disposable database. Operators cannot edit these immutable events.
            using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(data, "rooms.sqlite"), Pooling = false }.ToString()))
            {
                db.Open();
                using var sql = db.CreateCommand();
                sql.CommandText = "DROP TRIGGER alpha_events_update; UPDATE alpha_events SET data=$data WHERE room=$room AND seq=$seq";
                sql.Parameters.AddWithValue("$data", JsonSerializer.SerializeToUtf8Bytes(enqueued with { Item = change(enqueued.Item!) }));
                sql.Parameters.AddWithValue("$room", room.Room.RoomId.ToString("D"));
                sql.Parameters.AddWithValue("$seq", enqueued.Sequence);
                Check(sql.ExecuteNonQuery() == 1, "alpha fixture changed one queued item");
            }
            await host.Rooms.StepAsync(owner, room.Room.RoomId, default);
            var stopped = await host.Rooms.GetAsync(owner, room.Room.RoomId, default);
            Check(calls == 0 && stopped.Events.Single(e => e.Kind == PeerEventKind.Settled) is { Status: TurnStatus.Denied } rejected &&
                rejected.Reason == diagnostic, $"alpha refuses {guard} before adapter contact");
        }
        finally { Directory.Delete(data, true); }
    }

    static async Task CheckRosterAsync(X509Certificate2 server, X509Certificate2 peer)
    {
        string data = Integration.PrivateDirectory();
        try
        {
            int calls = 0;
            var hooks = new AlphaHostHooks(a => new Observer(a, (request, ct) =>
            {
                Interlocked.Increment(ref calls);
                return a.InvokeAsync(request, ct);
            }), async (turn, cancellation) =>
            {
                var other = turn.Registry.List(turn.Owner, null, 3).First(a => a.AgentId != turn.Work.Item.To);
                await turn.Registry.SetEnabledAsync(turn.Owner, other.AgentId, other.Revision, false, cancellation);
            });
            await using var app = await RoomsPilot.BuildAsync(Options(server, peer), server, data, alphaHooks: hooks);
            var host = app.Services.GetRequiredService<AlphaRooms>();
            var owner = app.Services.GetRequiredService<Caller>();
            var draft = await Create(host, owner);
            await ExpectCode(ErrorCode.NotFound, () => host.Rooms.GetAsync(new(Guid.NewGuid()), draft.Room.RoomId, default));
            var staleDraft = await Create(host, owner);
            var started = await Command(host, owner, draft, AlphaRoomCommand.Start);
            await ExpectCode(ErrorCode.HostBusy, () => Command(host, owner, staleDraft, AlphaRoomCommand.Start));
            await host.Rooms.StepAsync(owner, started.Room.RoomId, default);
            var paused = await host.Rooms.GetAsync(owner, started.Room.RoomId, default);
            Check(paused.State.StateReason == PeerReasons.DispatchDenied && calls == 0,
                "alpha revoked peer prevents even the first seat from speaking");
            await Command(host, owner, paused, AlphaRoomCommand.Cancel);
            await ExpectCode(ErrorCode.Denied, () => Command(host, owner, staleDraft, AlphaRoomCommand.Start));
            var agents = await host.AgentsAsync(owner, default);
            await ExpectCode(ErrorCode.Denied, () => host.CreateAsync(owner, Guid.NewGuid(), draft.Room.Title,
                draft.Room.Brief, draft.Room.Participants, draft.Room.DeadlineMinutes, default));
            await ExpectCode(ErrorCode.InvalidInput, () => host.CreateAsync(owner, Guid.NewGuid(), draft.Room.Title,
                draft.Room.Brief, draft.Room.Participants, 0, default));
            Check(agents.Count(a => a.Selectable) == 2 && calls == 0, "alpha blocks a stale draft and identifies its disabled seat");
        }
        finally { Directory.Delete(data, true); }
    }

    static async Task CheckDeadlineAsync(X509Certificate2 server, X509Certificate2 peer)
    {
        string data = Integration.PrivateDirectory();
        try
        {
            var clock = new MutableClock();
            int calls = 0;
            var hooks = new AlphaHostHooks(a => new Observer(a, (request, ct) =>
            {
                calls++;
                return a.InvokeAsync(request, ct);
            }), Clock: clock);
            await using var app = await RoomsPilot.BuildAsync(Options(server, peer), server, data, alphaHooks: hooks);
            var host = app.Services.GetRequiredService<AlphaRooms>();
            var owner = app.Services.GetRequiredService<Caller>();
            var draft = await Create(host, owner);
            clock.Advance(TimeSpan.FromMinutes(2));
            var active = await Command(host, owner, draft, AlphaRoomCommand.Start);
            Check(active.State.Room.Budget.DeadlineUtc == clock.GetUtcNow().AddMinutes(1), "alpha deadline starts on Start");
            var paused = await Command(host, owner, active, AlphaRoomCommand.Pause);
            clock.Advance(TimeSpan.FromMinutes(2));
            await ExpectCode(ErrorCode.InvalidState, () => Command(host, owner, paused, AlphaRoomCommand.Resume));
            await Command(host, owner, paused, AlphaRoomCommand.Cancel);
            var running = await Command(host, owner, await Create(host, owner), AlphaRoomCommand.Start);
            clock.Advance(TimeSpan.FromMinutes(2));
            await host.Rooms.StepAsync(owner, running.Room.RoomId, default);
            var finished = await host.Rooms.GetAsync(owner, running.Room.RoomId, default);
            Check(finished.State.State == PeerRoomState.Completed && finished.State.StateReason == PeerReasons.Deadline && calls == 0,
                "alpha deadline stops dispatch and refuses expired resume");
        }
        finally { Directory.Delete(data, true); }
    }

    static async Task CheckLateResultAsync(X509Certificate2 server, X509Certificate2 peer)
    {
        string data = Integration.PrivateDirectory();
        try
        {
            var clock = new MutableClock();
            UsageLedger? ledger = null;
            TimeSpan turnLimit = TimeSpan.Zero;
            var hooks = new AlphaHostHooks(a => new Observer(a, (request, _) =>
            {
                turnLimit = request.DeadlineUtc - clock.GetUtcNow();
                clock.Advance(request.DeadlineUtc - clock.GetUtcNow());
                return Task.FromResult(new TurnResult(TurnStatus.Success, "This late answer must be withheld.", new(2, 3), null, []));
            }), (turn, _) =>
            {
                ledger = turn.Usage;
                return Task.CompletedTask;
            }, clock);
            await using var app = await RoomsPilot.BuildAsync(Options(server, peer), server, data, alphaHooks: hooks);
            var host = app.Services.GetRequiredService<AlphaRooms>();
            var owner = app.Services.GetRequiredService<Caller>();
            var active = await Command(host, owner, await Create(host, owner), AlphaRoomCommand.Start);
            var id = active.Room.RoomId;
            await host.Rooms.StepAsync(owner, id, default);
            var stopped = await host.Rooms.GetAsync(owner, id, default);
            var usage = ledger!.Totals(id, BudgetDimension.Room, id);
            Check(turnLimit == TimeSpan.FromSeconds(45) && clock.GetUtcNow() < active.Room.Budget.DeadlineUtc &&
                stopped.Events.Single(e => e.Kind == PeerEventKind.Settled) is { Status: TurnStatus.TimedOut, Answer: null } &&
                stopped.State is { State: PeerRoomState.Paused, StateReason: PeerReasons.TimedOut },
                "alpha fixture retains its 45-second turn deadline, withholds the late result and pauses the room");
            Check(usage is { OpenReservations: 0, UnavailableTurns: 0 } && usage.ReportedTokens == 5,
                "alpha closes the claim's reservation with reported usage even when the answer is withheld");
        }
        finally { Directory.Delete(data, true); }
    }

    static async Task CheckInterruptedResultAsync(X509Certificate2 server, X509Certificate2 peer, AlphaRoomCommand interrupt)
    {
        string data = Integration.PrivateDirectory();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var clock = new MutableClock();
            var hooks = new AlphaHostHooks(a => new Observer(a, async (_, _) =>
            {
                entered.SetResult();
                await release.Task;
                return new(TurnStatus.Success, "Late output that must never appear in history.", null, null, []);
            }), Clock: clock);
            await using var app = await RoomsPilot.BuildAsync(Options(server, peer), server, data, alphaHooks: hooks);
            var host = app.Services.GetRequiredService<AlphaRooms>();
            var owner = app.Services.GetRequiredService<Caller>();
            var room = await Command(host, owner, await Create(host, owner), AlphaRoomCommand.Start);
            var step = host.Rooms.StepAsync(owner, room.Room.RoomId, default);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            room = await host.Rooms.GetAsync(owner, room.Room.RoomId, default);
            await Command(host, owner, room, interrupt);
            await clock.OneSecondTimer.Task.WaitAsync(TimeSpan.FromSeconds(10));
            release.TrySetResult();
            await step.WaitAsync(TimeSpan.FromSeconds(10));
            var stopped = await host.Rooms.GetAsync(owner, room.Room.RoomId, default);
            Check(stopped.State.State == (interrupt == AlphaRoomCommand.Cancel ? PeerRoomState.Cancelled : PeerRoomState.Paused) &&
                stopped.State.OpenClaim is null &&
                stopped.Events.Count(e => e.Kind == PeerEventKind.Claimed) == 1 &&
                stopped.Events.All(e => e.Answer == null) && !await host.Rooms.StepAsync(owner, room.Room.RoomId, default),
                $"alpha fixture {interrupt} keeps the one-second grace and withholds the late result");
            if (interrupt == AlphaRoomCommand.Pause)
            {
                await ExpectCode(ErrorCode.Denied, () => Command(host, owner, stopped, AlphaRoomCommand.Resume));
                await ExpectCode(ErrorCode.Denied, () => Command(host, owner, stopped, AlphaRoomCommand.Steer, "Try a new focus."));
                Check((await host.AllowedActionsAsync(stopped, default, null)).SequenceEqual(["cancel"]),
                    "alpha an unconfirmed late stop leaves only Cancel, even for an operator-paused room");
            }
        }
        finally { release.TrySetResult(); Directory.Delete(data, true); }
    }

    static async Task CheckHeldSeatAsync(X509Certificate2 server, X509Certificate2 peer, string label, TurnStatus status,
        Func<TurnRequest, TurnResult>? result = null)
    {
        string data = Integration.PrivateDirectory();
        try
        {
            Guid roomId;
            int calls = 0;
            Guid heldAgent = Guid.Empty;
            var hooks = new AlphaHostHooks(a => new Observer(a, (request, _) =>
            {
                Interlocked.Increment(ref calls);
                heldAgent = request.AgentId;
                return Task.FromResult(result is null ? new TurnResult(status, null, null, "fixture.stop", []) : result(request));
            }));
            await using (var app = await RoomsPilot.BuildAsync(Options(server, peer), server, data, alphaHooks: hooks))
            {
                var host = app.Services.GetRequiredService<AlphaRooms>();
                var owner = app.Services.GetRequiredService<Caller>();
                var started = await Command(host, owner, await Create(host, owner), AlphaRoomCommand.Start);
                roomId = started.Room.RoomId;
                var waiting = await Create(host, owner);
                await host.Rooms.StepAsync(owner, roomId, default);
                var stopped = await host.Rooms.GetAsync(owner, roomId, default);
                await ExpectCode(ErrorCode.Denied, () => Command(host, owner, stopped, AlphaRoomCommand.Resume));
                await ExpectCode(ErrorCode.Denied, () => Command(host, owner, stopped, AlphaRoomCommand.Steer, "Try a new focus."));
                Check((await host.AllowedActionsAsync(stopped, default, null)).SequenceEqual(["cancel"]),
                    $"alpha {label} failure offers only Cancel");
                await Command(host, owner, stopped, AlphaRoomCommand.Cancel);
                await ExpectCode(ErrorCode.Denied, () => Command(host, owner, waiting, AlphaRoomCommand.Start));
            }

            await using (var app = await RoomsPilot.BuildAsync(Options(server, peer), server, data, alphaHooks: hooks))
            {
                var host = app.Services.GetRequiredService<AlphaRooms>();
                var owner = app.Services.GetRequiredService<Caller>();
                var room = await host.Rooms.GetAsync(owner, roomId, default);
                await ExpectCode(ErrorCode.Denied, () => host.CreateAsync(owner, Guid.NewGuid(), room.Room.Title,
                    room.Room.Brief, room.Room.Participants, room.Room.DeadlineMinutes, default));
                var original = await host.CreateAsync(owner, roomId, room.Room.Title, room.Room.Brief,
                    room.Room.Participants, room.Room.DeadlineMinutes, default);
                var agents = await host.AgentsAsync(owner, default);
                var blocked = agents.Single(a => a.Id == heldAgent);
                var expected = status switch
                {
                    TurnStatus.AuthRequired => (Reason: "authRequired", Quota: "unverified", Authorization: "denied"),
                    TurnStatus.UsageLimited => (Reason: "usageHeld", Quota: "held", Authorization: "unverified"),
                    _ => (Reason: PeerReasons.TurnUnknown, Quota: "held", Authorization: "unverified")
                };
                Check(!await host.Rooms.StepAsync(owner, roomId, default) && calls == 1 &&
                    original.State.State == PeerRoomState.Draft && original.State.Version == 1 &&
                    room.State.State == PeerRoomState.Cancelled &&
                    room.Events.Single(e => e.Kind == PeerEventKind.Settled) is { Answer: null } settlement && settlement.Status == status &&
                    !blocked.Selectable && blocked.Eligibility == "blocked" && (blocked.Reason, blocked.Quota, blocked.Authorization) == expected &&
                    agents.Count(a => a.Selectable) == 2,
                    $"alpha {label} keeps its account unavailable after cancellation and restart without blocking healthy seats");
            }
        }
        finally { Directory.Delete(data, true); }
    }

    static async Task CheckStorageLinksAsync(X509Certificate2 server, X509Certificate2 peer)
    {
        string data = Integration.PrivateDirectory();
        try
        {
            foreach (var name in new[] { "alpha-registry.sqlite", "alpha-usage.sqlite", HostPolicy.DecisionFile })
            {
                // Use a side file so SQLite cannot mistake the fixture bytes for a corrupt database
                // and pass the permission assertion for the wrong reason.
                string side = Path.Combine(data, name + "-journal");
                File.WriteAllBytes(side, [42]);
                if (OperatingSystem.IsWindows())
                {
                    var file = new FileInfo(side);
                    var acl = file.GetAccessControl();
                    acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null),
                        FileSystemRights.Read, AccessControlType.Allow));
                    file.SetAccessControl(acl);
                }
                else File.SetUnixFileMode(side, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
                await ExpectStorageRejection(server, peer, data);
                Check(File.ReadAllBytes(side).SequenceEqual(new byte[] { 42 }), $"alpha rejects shared {name} side files");
                File.Delete(side);
            }

            if (OperatingSystem.IsLinux())
            {
                var target = Path.Combine(data, "target");
                using (var file = new FileStream(target, new FileStreamOptions
                {
                    Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
                }))
                    file.WriteByte(42);
                var database = Path.Combine(data, "alpha-registry.sqlite-wal");
                Check(Link(target, database) == 0, "created fixture hard link");
                await ExpectStorageRejection(server, peer, data);
                File.Delete(database);
                File.CreateSymbolicLink(database, target);
                await ExpectStorageRejection(server, peer, data);
                Check(File.ReadAllBytes(target).SequenceEqual(new byte[] { 42 }), "alpha rejects hard and symbolic links without changing their target");
            }
        }
        finally { Directory.Delete(data, true); }
    }

    static async Task ExpectStorageRejection(X509Certificate2 server, X509Certificate2 peer, string data)
    {
        try { await using var app = await RoomsPilot.BuildAsync(Options(server, peer), server, data); }
        catch (UnauthorizedAccessException) { return; }
        throw new InvalidOperationException("Alpha accepted unsafe storage.");
    }

    [DllImport("libc", EntryPoint = "link")]
    static extern int Link([MarshalAs(UnmanagedType.LPUTF8Str)] string target, [MarshalAs(UnmanagedType.LPUTF8Str)] string link);

    static async Task CheckHttpAsync(X509Certificate2 server, X509Certificate2 peer, X509Certificate2 stranger)
    {
        string data = Integration.PrivateDirectory();
        using var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        int port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        reservation.Stop();
        var options = Options(server, peer, port);
        var origin = new Uri($"https://127.0.0.1:{port}/");
        using var http = Integration.Client(origin, server, peer);
        var seen = new ConcurrentQueue<TurnRequest>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int blocking = 0;
        var hooks = new AlphaHostHooks(a => new Observer(a, async (request, ct) =>
        {
            seen.Enqueue(request);
            if (Interlocked.Exchange(ref blocking, 0) == 1)
            {
                entered.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            return await a.InvokeAsync(request, ct);
        }));

        try
        {
            string retainedPath = "";
            string retainedTranscript = "";
            await using (var app = await RoomsPilot.BuildAsync(options, server, data, alphaHooks: hooks))
            {
                await app.StartAsync();
                using var unauthorized = Integration.Client(origin, server, stranger);
                try
                {
                    using var wrong = await unauthorized.GetAsync(Prefix + "/availability");
                    Check(!wrong.IsSuccessStatusCode, "alpha rejects wrong operator certificate");
                }
                catch (HttpRequestException) { Check(true, "alpha rejects wrong operator certificate in TLS"); }

                var status = await Get(http, Prefix + "/availability");
                Check(Text(status, "mode") == "synthetic" && Text(status.GetProperty("native"), "state") == "disabled" &&
                    (await Get(http, Rooms)).GetArrayLength() == 0 && seen.IsEmpty,
                    "alpha mount has no startup exercise or live route");
                var agents = await Get(http, Prefix + "/agents");
                Check(agents.GetArrayLength() == 3 && agents.EnumerateArray().All(a => a.GetProperty("selectable").GetBoolean()),
                    "alpha mTLS returns three enrolled fixture agents");
                var registered = agents.EnumerateArray().Select((a, i) =>
                    new Participant(a.GetProperty("id").GetGuid(), "Position " + (i + 1))).ToArray();

                var available = await Get(http, RoomApi.Prefix + "/workspace");
                Check(available.GetProperty("enabledModes").EnumerateArray().Single().GetString() == "roundtable" &&
                    app.Services.GetService<RoomsPilot.PilotPump>() is null,
                    "alpha uses the normal authenticated workspace with only one scheduler");

                var create = new CreateRequest(Guid.NewGuid(), "First comparison", "", "roundtable", registered[..2], 10);
                await Post(http, Rooms, create with { Participants = [registered[0], new(Guid.NewGuid(), "Unknown seat")] }, HttpStatusCode.Forbidden);
                await Post(http, Rooms, create with { Title = "ghp_" + new string('a', 25) }, HttpStatusCode.Forbidden);
                await Post(http, Rooms, create with { Title = new string('æ', 200) }, HttpStatusCode.RequestEntityTooLarge);
                await Post(http, Rooms, create with { Brief = new string('æ', 2049) }, HttpStatusCode.RequestEntityTooLarge);
                await Raw(http, Rooms, """{"schemaVersion":1,"schemaVersion":1,"data":{}}""", HttpStatusCode.BadRequest);
                await Raw(http, Rooms, """{"schemaVersion":1,"data":null}""", HttpStatusCode.BadRequest);
                await Raw(http, Rooms, new string(' ', 65537), HttpStatusCode.RequestEntityTooLarge);
                await Raw(http, Rooms, """{"schemaVersion":1,"data":{}}""", HttpStatusCode.Forbidden, wrongOrigin: true);
                await Raw(http, Rooms, """{"schemaVersion":1,"data":{}}""", HttpStatusCode.Forbidden, duplicateHeader: true);
                var draft = await Post(http, Rooms, create, HttpStatusCode.Created);
                string path = Rooms + "/" + Text(draft, "id");
                Check(Text(draft, "state") == "draft" && draft.GetProperty("deadlineUtc").ValueKind == JsonValueKind.Null &&
                    !HasAction(draft, "start") && seen.IsEmpty, "alpha creates durably without dispatch before Start");
                var replay = await Post(http, Rooms, create, HttpStatusCode.Created);
                Check(Revision(draft) == Revision(replay) && Text(draft, "id") == Text(replay, "id"), "alpha create retries preserve the original receipt");
                await Post(http, Rooms, create with { Title = "Conflict" }, HttpStatusCode.Conflict);
                var edit = new CommandRequest(Guid.NewGuid(), Revision(draft), "Compare two approaches.");
                var ready = await Post(http, path + "/edit-brief", edit);
                var editReplay = await Post(http, path + "/edit-brief", edit);
                Check(Revision(ready) == Revision(editReplay) && HasAction(ready, "start"), "alpha edit retry returns its original receipt");
                await Post(http, path + "/edit-brief", edit with { Text = "different" }, HttpStatusCode.Conflict);
                await Post(http, path + "/start", new CommandRequest(Guid.NewGuid(), Revision(draft)), HttpStatusCode.Conflict);

                Volatile.Write(ref blocking, 1);
                await Post(http, path + "/start", new CommandRequest(Guid.NewGuid(), Revision(ready)));
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                var working = await Get(http, path);
                await Post(http, path + "/pause", new CommandRequest(Guid.NewGuid(), Revision(working)));
                var paused = await Poll(http, path, room => HasAction(room, "resume"));
                var steered = await Post(http, path + "/steer", new CommandRequest(Guid.NewGuid(), Revision(paused), "Focus on isolation."));
                await Post(http, path + "/resume", new CommandRequest(Guid.NewGuid(), Revision(steered)));
                var completed = await Poll(http, path, room => Text(room, "state") == "completed");
                Check(Text(completed, "synthesis").Contains("Position 1") && completed.GetProperty("disagreements").GetArrayLength() == 2,
                    "alpha mTLS paused, steered, and resumed a two-seat room with synthesis and dissent");
                var transcript = await Get(http, path + "/messages?limit=2");
                var firstPage = transcript.GetProperty("items").EnumerateArray().ToArray();
                long after = transcript.GetProperty("nextAfter").GetInt64();
                var tail = await Get(http, path + "/messages?after=" + after);
                Check(firstPage.Length == 2 && tail.GetProperty("items").EnumerateArray().All(m => m.GetProperty("sequence").GetInt64() > after),
                    "alpha history cursors preserve settled order across pages");

                create = create with { IdempotencyKey = Guid.NewGuid(), Brief = "Assess a three-seat fixture.", Participants = registered };
                var another = await Post(http, Rooms, create, HttpStatusCode.Created);
                retainedPath = Rooms + "/" + Text(another, "id");
                await Post(http, retainedPath + "/start", new CommandRequest(Guid.NewGuid(), Revision(another)));
                await Poll(http, retainedPath, room => Text(room, "state") == "completed");
                var history = await Get(http, retainedPath + "/messages");
                retainedTranscript = history.GetRawText();
                var rows = history.GetProperty("items").EnumerateArray().ToArray();
                Check(rows.Count(m => Text(m, "kind") == "assessment") == 3 && rows.Count(m => Text(m, "kind") == "peerReply") == 3 &&
                    rows.Last().GetProperty("kind").GetString() == "synthesis" &&
                    seen.Where(t => t.Purpose == TurnPurpose.InitialAssessment).All(t => t.Context.Messages.All(m => m.SenderKind != SenderKind.Agent)) &&
                    seen.Where(t => t.Purpose == TurnPurpose.PeerReply).All(t => t.Context.Messages.Any(m => m.SenderKind == SenderKind.Agent && m.SenderId != t.AgentId)) &&
                    seen.All(t => t.AllowedCapabilities.SequenceEqual([Capability.StructuredResponse]) && !t.Context.Messages.Any(m => m.Visibility != Visibility.Room)),
                    "alpha mTLS three-agent roundtable preserves attributed peers, independent assessments and the tool-off boundary");
                await app.StopAsync();
            }
            await using (var app = await RoomsPilot.BuildAsync(options, server, data, alphaHooks: hooks))
            {
                await app.StartAsync();
                Check((await Get(http, retainedPath + "/messages")).GetRawText() == retainedTranscript, "alpha mTLS reopens identical durable history");
                await app.StopAsync();
            }
            await using (var app = await RoomsPilot.BuildAsync(options with { Features = null }, server, data))
            {
                await app.StartAsync();
                using var absent = await http.GetAsync(Prefix + "/availability");
                using var legacy = await http.GetAsync(RoomApi.Prefix + "/rooms");
                Check(absent.StatusCode == HttpStatusCode.NotFound && legacy.IsSuccessStatusCode, "alpha feature off leaves v1 and unmounts v2");
                await app.StopAsync();
            }
        }
        finally { Directory.Delete(data, true); }
    }

    // #174/#177: the real host on loopback with disposable certificates and synthetic agents, for a person at a browser or,
    // given alpha-host-browser.cjs, for that suite: it runs its journey, then reopens the rooms after a host restart.
    internal static async Task ServeAsync(X509Certificate2 server, X509Certificate2 peer, string? suite)
    {
        string root = Integration.PrivateDirectory();
        try
        {
            using var reservation = new TcpListener(IPAddress.Loopback, 0);
            reservation.Start();
            int port = ((IPEndPoint)reservation.LocalEndpoint).Port;
            reservation.Stop();
            string pfx = Path.Combine(root, "operator.pfx");
            File.WriteAllBytes(pfx, peer.Export(X509ContentType.Pfx));
            // Fixture turns finish at once. A long first turn lets the operator steer and pause a room before its revision moves,
            // and the later turns are slow enough to see it running after Resume.
            var begun = new HashSet<Guid>();
            var hooks = new AlphaHostHooks(a => new Observer(a, async (request, ct) =>
            {
                bool first = begun.Add(request.RoomId);
                // The page offers Pause while admission is still checking the claimed revision.
                // Signal the browser only after the first turn has actually reached its adapter.
                if (first && suite is not null)
                    File.WriteAllText(Path.Combine(root, $"dispatched-{begun.Count}"), "");
                await Task.Delay(TimeSpan.FromSeconds(first ? 30 : 2), ct);
                return await a.InvokeAsync(request, ct);
            }));
            foreach (string? phase in suite is null ? new string?[] { null } : ["journey", "reopen"])
            {
                await using var app = await RoomsPilot.BuildAsync(Options(server, peer, port), server, Path.Combine(root, "data"), alphaHooks: hooks);
                await app.StartAsync();
                if (phase is null)
                {
                    Console.WriteLine($"Synthetic host: https://127.0.0.1:{port}/collaboration/");
                    Console.WriteLine($"Operator certificate, no password: {pfx}");
                    Console.WriteLine("Ctrl+C stops the host and deletes its rooms and certificate.");
                    await app.WaitForShutdownAsync();
                    continue;
                }
                var start = new ProcessStartInfo("node", [suite!]) { UseShellExecute = false };
                foreach (var (name, value) in new[] { ("ALPHA_HOST", $"https://127.0.0.1:{port}"), ("ALPHA_CLIENT_PFX", pfx),
                    ("ALPHA_STATE", Path.Combine(root, "rooms.json")), ("ALPHA_PHASE", phase), ("ALPHA_CONTROLS", "1") })
                    start.Environment[name] = value;
                start.Environment["ALPHA_DISPATCH_DIR"] = root;
                using var browser = Process.Start(start)!;
                await browser.WaitForExitAsync();
                Check(browser.ExitCode == 0, "alpha dashboard " + phase + " in a browser against the real host");
                await app.StopAsync();
            }
        }
        finally { Directory.Delete(root, true); }
    }

    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    sealed record CreateRequest(Guid IdempotencyKey, string Title, string Brief, string Mode, Participant[] Participants, int DeadlineMinutes);
    sealed record CommandRequest(Guid IdempotencyKey, long ExpectedRevision, string? Text = null);

    static Task<JsonElement> Post<T>(HttpClient client, string path, T body, HttpStatusCode expected = HttpStatusCode.OK) =>
        Raw(client, path, JsonSerializer.Serialize(new { schemaVersion = 1, data = body }, Json), expected);

    static async Task<JsonElement> Raw(HttpClient client, string path, string body, HttpStatusCode expected,
        bool wrongOrigin = false, bool duplicateHeader = false)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        if (wrongOrigin) request.Headers.TryAddWithoutValidation("Origin", "https://127.0.0.1:1");
        if (duplicateHeader) request.Headers.TryAddWithoutValidation("X-Poe-Operator", new[] { "1", "1" });
        using var response = await client.SendAsync(request);
        return await Read(response, expected);
    }

    static async Task<JsonElement> Get(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        return await Read(response, HttpStatusCode.OK);
    }

    static async Task<JsonElement> Read(HttpResponseMessage response, HttpStatusCode expected)
    {
        if (response.StatusCode != expected)
            throw new InvalidOperationException($"Expected {expected} for {response.RequestMessage!.RequestUri!.AbsolutePath}, got {response.StatusCode}.");
        CheckHeaders(response);
        using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
        if (json.RootElement.GetProperty("schemaVersion").GetInt32() != 1) throw new InvalidOperationException("Unexpected alpha schema.");
        return json.RootElement.GetProperty("data").Clone();
    }

    static void CheckHeaders(HttpResponseMessage response)
    {
        if (response.Headers.CacheControl?.NoStore != true || !response.Headers.TryGetValues("X-Content-Type-Options", out var values) ||
            values.Single() != "nosniff") throw new InvalidOperationException("Missing alpha security headers.");
    }

    static async Task<JsonElement> Poll(HttpClient client, string path, Func<JsonElement, bool> complete)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        for (;;)
        {
            var room = await Get(client, path);
            if (complete(room)) return room;
            await Task.Delay(40, timeout.Token);
        }
    }

    static string Text(JsonElement json, string name) => json.GetProperty(name).GetString()!;
    static long Revision(JsonElement json) => json.GetProperty("revision").GetInt64();
    static bool HasAction(JsonElement json, string name) => json.GetProperty("allowedActions").EnumerateArray().Any(a => a.GetString() == name);

    static async Task ExpectCode(ErrorCode expected, Func<Task> operation)
    {
        try { await operation(); }
        catch (ContractException e) when (e.Code == expected) { return; }
        throw new InvalidOperationException($"Expected alpha error {expected}.");
    }

    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("FAIL " + message);
        Console.WriteLine("PASS " + message);
    }

    sealed class Observer(IProviderAdapter adapter, Func<TurnRequest, CancellationToken, Task<TurnResult>> invoke) : IProviderAdapter
    {
        public Task<AgentRegistration> DiscoverAsync(CancellationToken ct) => adapter.DiscoverAsync(ct);
        public Task<ProviderHealth> HealthAsync(CancellationToken ct) => adapter.HealthAsync(ct);
        public Task<TurnResult> InvokeAsync(TurnRequest request, CancellationToken ct) => invoke(request, ct);
    }

    sealed class MutableClock : TimeProvider
    {
        long utcTicks = DateTimeOffset.UtcNow.UtcTicks;
        internal readonly TaskCompletionSource OneSecondTimer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref utcTicks), TimeSpan.Zero);
        internal void Advance(TimeSpan delta) => Interlocked.Add(ref utcTicks, delta.Ticks);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            if (dueTime == TimeSpan.FromSeconds(1)) OneSecondTimer.TrySetResult();
            return timer;
        }
    }
}
