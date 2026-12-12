using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Poe.Collaboration.Engine.Peer;
using Poe.Contracts;
using Poe.Usage;
using PoeWin;

internal static class AlphaHostChecks
{
    const string Prefix = AlphaRoomsEndpoints.Prefix;
    const string Rooms = Prefix + "/rooms";

    internal static async Task Run(X509Certificate2 server, X509Certificate2 peer, X509Certificate2 stranger, bool listener)
    {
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
        await CheckRosterAsync(server, peer);
        await CheckDeadlineAsync(server, peer);
        await CheckCancelLateAsync(server, peer);
        await CheckUnknownAsync(server, peer);
        await CheckStorageLinksAsync(server, peer);
        if (listener) await CheckHttpAsync(server, peer, stranger);
    }

    static RoomsPilot.Options Options(X509Certificate2 server, X509Certificate2 peer, int port = 8741) =>
        new(true, port, server.GetCertHashString(HashAlgorithmName.SHA256), peer.GetCertHashString(HashAlgorithmName.SHA256),
            ConfigVersion: 2, Features: new(AlphaRoom: true));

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

    static async Task CheckCancelLateAsync(X509Certificate2 server, X509Certificate2 peer)
    {
        string data = Integration.PrivateDirectory();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var hooks = new AlphaHostHooks(a => new Observer(a, async (_, _) =>
            {
                entered.SetResult();
                await release.Task;
                return new(TurnStatus.Success, "Late output that must never appear in history.", null, null, []);
            }));
            await using var app = await RoomsPilot.BuildAsync(Options(server, peer), server, data, alphaHooks: hooks);
            var host = app.Services.GetRequiredService<AlphaRooms>();
            var owner = app.Services.GetRequiredService<Caller>();
            var room = await Command(host, owner, await Create(host, owner), AlphaRoomCommand.Start);
            var step = host.Rooms.StepAsync(owner, room.Room.RoomId, default);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            room = await host.Rooms.GetAsync(owner, room.Room.RoomId, default);
            await Command(host, owner, room, AlphaRoomCommand.Cancel);
            release.TrySetResult();
            await step.WaitAsync(TimeSpan.FromSeconds(10));
            var stopped = await host.Rooms.GetAsync(owner, room.Room.RoomId, default);
            Check(stopped.State.State == PeerRoomState.Cancelled && stopped.State.OpenClaim is null &&
                stopped.Events.Count(e => e.Kind == PeerEventKind.Claimed) == 1 &&
                stopped.Events.All(e => e.Answer == null) && !await host.Rooms.StepAsync(owner, room.Room.RoomId, default),
                "alpha Cancel stops dispatch and withholds the late result");
        }
        finally { release.TrySetResult(); Directory.Delete(data, true); }
    }

    static async Task CheckUnknownAsync(X509Certificate2 server, X509Certificate2 peer)
    {
        string data = Integration.PrivateDirectory();
        try
        {
            Guid roomId;
            int calls = 0;
            var hooks = new AlphaHostHooks(a => new Observer(a, (_, _) =>
            {
                Interlocked.Increment(ref calls);
                return Task.FromResult(new TurnResult(TurnStatus.Unknown, null, null, "fixture.uncertain", []));
            }));
            await using (var app = await RoomsPilot.BuildAsync(Options(server, peer), server, data, alphaHooks: hooks))
            {
                var host = app.Services.GetRequiredService<AlphaRooms>();
                var owner = app.Services.GetRequiredService<Caller>();
                var started = await Command(host, owner, await Create(host, owner), AlphaRoomCommand.Start);
                roomId = started.Room.RoomId;
                await host.Rooms.StepAsync(owner, roomId, default);
            }

            await using (var app = await RoomsPilot.BuildAsync(Options(server, peer), server, data, alphaHooks: hooks))
            {
                var host = app.Services.GetRequiredService<AlphaRooms>();
                var owner = app.Services.GetRequiredService<Caller>();
                var room = await host.Rooms.GetAsync(owner, roomId, default);
                await ExpectCode(ErrorCode.Denied, () => Command(host, owner, room, AlphaRoomCommand.Resume));
                await ExpectCode(ErrorCode.Denied, () => host.CreateAsync(owner, Guid.NewGuid(), room.Room.Title,
                    room.Room.Brief, room.Room.Participants, room.Room.DeadlineMinutes, default));
                var original = await host.CreateAsync(owner, roomId, room.Room.Title, room.Room.Brief,
                    room.Room.Participants, room.Room.DeadlineMinutes, default);
                var agents = await host.AgentsAsync(owner, default);
                Check(!await host.Rooms.StepAsync(owner, roomId, default) && calls == 1 &&
                    original.State.State == PeerRoomState.Draft && original.State.Version == 1 &&
                    room.State.StateReason == PeerReasons.TurnUnknown && room.Events.Count(e => e.Status == TurnStatus.Unknown) == 1 &&
                    agents.Count(a => a.Quota == "held" && !a.Selectable) == 1,
                    "alpha Unknown remains one settlement after restart, cannot resume or reuse its account");
            }
        }
        finally { Directory.Delete(data, true); }
    }

    static async Task CheckStorageLinksAsync(X509Certificate2 server, X509Certificate2 peer)
    {
        if (!OperatingSystem.IsLinux()) return;
        string data = Integration.PrivateDirectory();
        try
        {
            var target = Path.Combine(data, "target");
            using (var file = new FileStream(target, new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
            }))
                file.WriteByte(42);
            var database = Path.Combine(data, "alpha-registry.sqlite");
            Check(Link(target, database) == 0, "created fixture hard link");
            await ExpectLinkRejection(server, peer, data);
            File.Delete(database);
            File.CreateSymbolicLink(database + "-journal", target);
            await ExpectLinkRejection(server, peer, data);
            Check(File.ReadAllBytes(target).SequenceEqual(new byte[] { 42 }), "alpha rejects linked database and side file without changing target");
        }
        finally { Directory.Delete(data, true); }
    }

    static async Task ExpectLinkRejection(X509Certificate2 server, X509Certificate2 peer, string data)
    {
        try { await using var app = await RoomsPilot.BuildAsync(Options(server, peer), server, data); }
        catch (UnauthorizedAccessException) { return; }
        throw new InvalidOperationException("Alpha accepted linked storage.");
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
                var legacy = Wire.Encode(new CreateRoom(Guid.NewGuid(), null, "Legacy room", RoomMode.Roundtable,
                    [.. registered[..2]], RoomLimits.Pilot, Classification.NonSensitive));
                await Raw(http, RoomApi.Prefix + "/rooms", Encoding.UTF8.GetString(legacy), HttpStatusCode.Forbidden);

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
        DateTimeOffset now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => now;
        internal void Advance(TimeSpan delta) => now += delta;
    }
}
