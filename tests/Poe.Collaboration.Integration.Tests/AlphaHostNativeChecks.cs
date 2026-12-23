using System.Collections.Immutable;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Poe.Collaboration.Engine;
using Poe.Collaboration.Engine.Peer;
using Poe.Collaboration.Store;
using Poe.Contracts;
using Poe.Providers;
using Poe.Runtime.Windows.Collaboration;
using PoeWin;

internal static class AlphaHostNativeChecks
{
    const string HostSid = "S-1-5-21-100-200-300-1000";
    const string Install = @"C:\Fixture\PoeWin";
    const string Prefix = AlphaRoomsEndpoints.Prefix;
    static readonly string Image = Install + @"\" + new string('b', 64) + @"\PoeWin.exe";
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static async Task RunAsync(X509Certificate2 server, X509Certificate2 peer)
    {
        string data = Integration.PrivateDirectory(), directory = Integration.PrivateDirectory();
        try { await RunAsync(server, peer, data, directory); }
        finally { Directory.Delete(data, true); Directory.Delete(directory, true); }
    }

    static async Task RunAsync(X509Certificate2 server, X509Certificate2 peer, string data, string directory)
    {
        var options = new RoomsPilot.Options(true, 8741, server.GetCertHashString(HashAlgorithmName.SHA256),
            peer.GetCertHashString(HashAlgorithmName.SHA256),
            [Seat("codex", "1001"), Seat("claude", "1002")], 2, new(AlphaRoom: true));
        var activations = Plan(options);
        var keys = activations.Select(SeatHoldKey.For).ToArray();
        var participants = Participants(options);
        var requests = new List<TurnRequest>();
        var holds = keys.Select(k => SeatUsageHoldFile.Open(directory, k)).ToArray();
        SeatUsageHoldFile.Initialize(directory, keys[0]);
        var fixture = ForBroker(directory, async (activation, request, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            var record = SeatUsageHoldFile.Open(directory, SeatHoldKey.For(activation)).Read();
            Check(record is { Held: false, Pending.Count: 1 }, "A02 records the native attempt before the broker");
            requests.Add(request);
            await Task.Yield();
            return new(TurnStatus.Success, $"Fixture response from {request.Role}.", new(2, 3), null,
                request.Purpose == TurnPurpose.Synthesis ? ["Fixture dissent."] : []);
        });

        var listener = new AlphaHostChecks.InMemoryServer();
        await using (var app = await RoomsPilot.BuildAsync(options, server, data, activations,
            listenerOverride: listener, alphaHooks: new(NativeFixture: fixture with { Qualified = false })))
        {
            var (host, owner) = Services(app.Services);
            await app.StartAsync();
            var available = await Get(listener, peer, Prefix + "/availability");
            var catalog = await Get(listener, peer, Prefix + "/agents");
            var accounts = await Get(listener, peer, Prefix + "/account-holds");
            Check(available.GetProperty("mode").GetString() == "native" &&
                available.GetProperty("native").GetProperty("state").GetString() == "disabled" &&
                available.GetProperty("native").GetProperty("reason").GetString() == "qualificationRequired",
                "Alpha reports native composition without reporting production readiness");
            Check(catalog.GetArrayLength() == 2 && catalog.EnumerateArray().All(a =>
                    a.GetProperty("mode").GetString() == "native" && !a.GetProperty("selectable").GetBoolean()) &&
                catalog.EnumerateArray().Single(a => a.GetProperty("id").GetGuid() == participants[0].AgentId)
                    .GetProperty("reason").GetString() == "qualificationRequired" &&
                accounts.GetProperty("accounts").EnumerateArray().Select(a => a.GetProperty("accountKey").GetString()).ToHashSet()
                    .SetEquals(keys.Select(k => k.Id)), "Alpha lists only its two nonselectable native seats and binds recovery by HoldKey.Id");
            var legacy = await app.Services.GetRequiredService<RoomService>().ListAgentsAsync(owner, null, 10, default);
            Check(legacy.Items.All(a => a.ExecutionProfile == "fixture.synthetic"), "Alpha keeps native adapters outside the legacy engine");
            await Denied(() => Create(host, owner, participants));
            Check(requests.Count == 0, "qualification denial precedes native contact");
            await app.StopAsync();
        }

        Guid draft;
        await using (var app = await RoomsPilot.BuildAsync(options, server, data, activations, alphaHooks: new(NativeFixture: fixture)))
        {
            var (host, owner) = Services(app.Services);
            var agents = await host.AgentsAsync(owner, default);
            Check(agents.Single(a => a.Id == participants[0].AgentId).Selectable &&
                agents.Single(a => a.Id == participants[1].AgentId) is { Selectable: false, Reason: "usageHeld", Quota: "held" },
                "native catalog uses StatusAsync and fails closed on a missing hold file");
            await Denied(() => Create(host, owner, participants));
            SeatUsageHoldFile.Initialize(directory, keys[1]);
        }
        await using (var app = await RoomsPilot.BuildAsync(options, server, data, activations, alphaHooks: new(NativeFixture: fixture)))
        {
            var (host, owner) = Services(app.Services);
            var created = await Create(host, owner, participants);
            Check(created.Room.AccountIds.SequenceEqual(keys.Select(key => AlphaAccounts.FromHoldKey(key.Id))) &&
                AlphaRooms.Execution(created.Room) == "native", "the native room persists stable seat accounts and reports native execution");
            var run = await Command(host, owner, created, AlphaRoomCommand.Start);
            for (int i = 0; i < 6; i++) await host.Rooms.StepAsync(owner, run.Room.RoomId, default);
            var completed = await host.Rooms.GetAsync(owner, run.Room.RoomId, default);
            Check(completed.State.State == PeerRoomState.Completed && requests.Count == 5 &&
                requests.Take(2).Select(r => r.AgentId).SequenceEqual(participants.Select(p => p.AgentId)) &&
                requests.Take(2).All(r => r.Purpose == TurnPurpose.InitialAssessment && r.Context.Messages.All(m => m.SenderKind != SenderKind.Agent)) &&
                requests.Skip(2).Take(2).All(r => r.Purpose == TurnPurpose.PeerReply) && requests[^1].Purpose == TurnPurpose.Synthesis &&
                requests.All(r => r.AllowedCapabilities.SequenceEqual([Capability.StructuredResponse])) &&
                completed.State.Items.Single(i => i.Item.Kind == PeerWorkKind.Synthesis).Disagreements.SequenceEqual(["Fixture dissent."]) &&
                holds.All(hold => hold.Read() is { Held: false, Pending.Count: 0 }),
                "native stand-ins complete separate assessments, peer replies and synthesis through structured-only admission");

            created = await Create(host, owner, participants);
            draft = created.Room.RoomId;
            var corrupted = Path.Combine(directory, keys[1].Id + ".hold.json");
            var bytes = File.ReadAllBytes(corrupted);
            File.WriteAllText(corrupted, "{}");
            Check(!((await host.AgentsAsync(owner, default)).Single(a => a.Id == participants[1].AgentId).Selectable) &&
                !(await host.AllowedActionsAsync(created, default, false)).Contains("start"), "corrupt native hold blocks selection and start controls");
            await Denied(() => Command(host, owner, created, AlphaRoomCommand.Start));
            File.WriteAllBytes(corrupted, bytes);
        }

        var differentAccount = options with { Seats = [options.Seats![0] with { AccountSid = "S-1-5-21-100-200-300-1003" }, options.Seats[1]] };
        var replacement = Plan(differentAccount);
        SeatUsageHoldFile.Initialize(directory, SeatHoldKey.For(replacement[0]));
        await using (var app = await RoomsPilot.BuildAsync(differentAccount, server, data, replacement,
            alphaHooks: new(NativeFixture: fixture)))
        {
            var (host, owner) = Services(app.Services);
            var created = await host.Rooms.GetAsync(owner, draft, default);
            Check((await host.AgentsAsync(owner, default)).All(a => a.Selectable) &&
                !(await host.AllowedActionsAsync(created, default, false)).Contains("start"),
                "changing a seat account keeps earlier native drafts pinned to their original account");
            await Denied(() => Command(host, owner, created, AlphaRoomCommand.Start));
        }

        var foreignLaunch = Guid.NewGuid();
        var before = new AlphaHostHooks(BeforeDispatch: (_, _) =>
        {
            Check(holds[1].TryBegin(Guid.NewGuid(), foreignLaunch) == SeatUsageAdmission.Admitted,
                "fixture adds another seat's unended launch immediately before dispatch");
            return Task.CompletedTask;
        }, NativeFixture: fixture);
        await using (var app = await RoomsPilot.BuildAsync(options, server, data, activations, alphaHooks: before))
        {
            var (host, owner) = Services(app.Services);
            var created = await host.Rooms.GetAsync(owner, draft, default);
            await Command(host, owner, created, AlphaRoomCommand.Start);
            await host.Rooms.StepAsync(owner, draft, default);
            var stopped = await host.Rooms.GetAsync(owner, draft, default);
            Check(requests.Count == 5 && stopped.Events.Single(e => e.Kind == PeerEventKind.Settled) is
                { Status: TurnStatus.Denied, Reason: "host.admission_refused" } && holds[1].Read().Pending.Count == 1,
                "pre-dispatch StatusAsync denies a newly unready partner without broker contact or hold clearance");
            await Command(host, owner, stopped, AlphaRoomCommand.Cancel);
        }
        holds[1].End(foreignLaunch, false);

        int uncertainCalls = 0;
        var unknown = ForBroker(directory, (_, _, _) =>
        {
            uncertainCalls++;
            return Task.FromResult(new TurnResult(TurnStatus.Unknown, null, null, "runtime.cleanup_unverified", []));
        });
        await using (var app = await RoomsPilot.BuildAsync(options, server, data, activations,
            alphaHooks: new(NativeFixture: unknown)))
        {
            var (host, owner) = Services(app.Services);
            var run = await Command(host, owner, await Create(host, owner, participants), AlphaRoomCommand.Start);
            await host.Rooms.StepAsync(owner, run.Room.RoomId, default);
            var stopped = await host.Rooms.GetAsync(owner, run.Room.RoomId, default);
            var store = (AlphaRoomService)host.Rooms;
            Check(uncertainCalls == 1 && await store.GetHoldAsync(AlphaAccounts.FromHoldKey(keys[0].Id), default) == TurnStatus.Unknown &&
                await store.GetHoldAsync(options.Seats![0].ProviderId, default) is null && holds[0].Read().Pending.Count == 1,
                "Unknown native settlement holds both the A02 attempt and the stable Alpha account");
            await Command(host, owner, stopped, AlphaRoomCommand.Cancel);
        }

        // Remove the stand-in's launch record to isolate the Alpha quarantine on restart.
        holds[0].End(holds[0].Read().Pending.Single().Launch, false);
        var reenrolled = options with { Seats = [options.Seats![0] with { AgentId = Guid.NewGuid(), ProviderId = Guid.NewGuid() }, options.Seats[1]] };
        await using (var app = await RoomsPilot.BuildAsync(reenrolled, server, data, Plan(reenrolled),
            alphaHooks: new(NativeFixture: unknown)))
        {
            var (host, owner) = Services(app.Services);
            var sameAccount = (await host.AgentsAsync(owner, default)).Single(a => a.Id == reenrolled.Seats![0].AgentId);
            Check(sameAccount is { Selectable: false, Quota: "held", Reason: PeerReasons.TurnUnknown } &&
                holds[0].Read() is { Held: false, Pending.Count: 0 }, "native Alpha quarantine survives restart and new enrollment GUIDs");
            await Denied(() => Create(host, owner, Participants(reenrolled)));
            Check(uncertainCalls == 1, "re-enrolled Unknown account cannot contact the broker again");
        }
    }

    static RoomsPilot.SeatOptions Seat(string family, string rid) => new(family, Guid.NewGuid(), Guid.NewGuid(), family + "-stand-in",
        "S-1-5-21-100-200-300-" + rid, @"C:\Fixture\" + family + ".exe", new string('a', 64), OperatorConsentUtc: DateTimeOffset.UtcNow.AddMinutes(-1),
        AcceptedRisks: family == "codex" ? [SeatRisks.CodexApplyPatchReads] : null);

    static AlphaNativeFixture ForBroker(string directory, Func<SeatActivation, TurnRequest, CancellationToken, Task<TurnResult>> invoke) =>
        new(directory, (activation, hold, clock) => NativeSeats.ForCheck(activation, (request, ct) => invoke(activation, request, ct), hold, clock));

    static IReadOnlyList<SeatActivation> Plan(RoomsPilot.Options options) => RoomsPilot.PlanSeats(options, HostSid, Image, Install,
        directory =>
        {
            var seat = options.Seats!.Single(s => directory == Install + @"\rooms-seat-" + s.Family);
            return new SeatEnrollment(seat.Family, seat.AgentId, seat.ProviderId, seat.ModelId, seat.AccountSid, HostSid,
                seat.Executable, seat.ExecutableSha256, null, null, Image, seat.OperatorConsentUtc!.Value.AddMinutes(-1));
        }, TimeProvider.System, () => new([], []));

    static ImmutableArray<Participant> Participants(RoomsPilot.Options options) =>
        [new(options.Seats![0].AgentId, "Compare assumptions"), new(options.Seats[1].AgentId, "Check constraints")];

    static (AlphaRooms Host, Caller Owner) Services(IServiceProvider provider) =>
        (provider.GetRequiredService<AlphaRooms>(), provider.GetRequiredService<Caller>());

    static Task<AlphaRoomSnapshot> Create(AlphaRooms host, Caller owner, ImmutableArray<Participant> participants) =>
        host.CreateAsync(owner, Guid.NewGuid(), "Native fixture room", "Compare the local fixture designs.", participants, 1, default);

    static Task<AlphaRoomSnapshot> Command(AlphaRooms host, Caller owner, AlphaRoomSnapshot room, AlphaRoomCommand command) =>
        host.Rooms.CommandAsync(owner, room.Room.RoomId, room.State.Version, Guid.NewGuid(), command, null, default);

    static async Task<JsonElement> Get(AlphaHostChecks.InMemoryServer server, X509Certificate2 peer, string path)
    {
        var http = new DefaultHttpContext();
        http.Connection.RemoteIpAddress = IPAddress.Loopback;
        http.Connection.ClientCertificate = peer;
        http.Request.Scheme = "https";
        http.Request.Host = new("127.0.0.1:8741");
        http.Request.Method = "GET";
        http.Request.Path = path;
        using var response = new MemoryStream();
        http.Response.Body = response;
        await server.Dispatch(http.Features);
        Check(http.Response.StatusCode == 200, $"authenticated native Alpha GET {path}");
        return JsonSerializer.Deserialize<JsonElement>(response.ToArray(), Json).GetProperty("data");
    }

    static async Task Denied(Func<Task> action)
    {
        try { await action(); }
        catch (ContractException error) when (error.Code == ErrorCode.Denied) { return; }
        throw new InvalidOperationException("Alpha native admission should have been denied.");
    }

    static void Check(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException("FAIL " + name);
        Console.WriteLine("PASS " + name);
    }
}
