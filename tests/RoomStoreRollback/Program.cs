using System.Security.AccessControl;
using System.Security.Principal;
using Poe.Collaboration.Engine;
using Poe.Collaboration.Store;
using Poe.Contracts;
using Poe.Providers;

if (args is not [var phase, var state] || phase is not ("seed" or "rollback" or "forward" or "drained"))
    throw new ArgumentException("Expected a drill phase and its temporary state directory.");
#if PREDECESSOR
Require(phase is "rollback" or "drained", "predecessor must run the rollback phases");
#else
Require(phase is "seed" or "forward", "rollback must run the predecessor build");
#endif

var proof = Path.Combine(state, "proof");
if (phase == "seed")
{
    Require(!Directory.Exists(state), "seed must start with new state");
    var directory = new DirectoryInfo(state);
    if (OperatingSystem.IsWindows())
    {
        using var identity = WindowsIdentity.GetCurrent();
        var acl = new DirectorySecurity();
        acl.SetAccessRuleProtection(true, false);
        acl.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        directory.Create(acl);
    }
    else Directory.CreateDirectory(state, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    Directory.CreateDirectory(proof);
}
else Require(File.Exists(Path.Combine(state, "rooms.sqlite")), "reopen must use the seeded database");

var caller = new Caller(Guid.Parse("00000000-0000-4000-8000-000000000001"));
var start = new RoomCommand(2, Guid.Parse("00000000-0000-4000-8000-000000000002"));
using var store = new SqliteRoomStore(state);
var registrations = new List<(AgentRegistration Registration, IProviderAdapter Adapter)>();
foreach (var (agent, provider) in new[] { (3, 4), (5, 6) })
{
    var adapter = NativeAdapter.CreateSynthetic(FixtureId(agent), FixtureId(provider));
    registrations.Add((await adapter.DiscoverAsync(default), adapter));
}
var engine = new RoomService(store, new NoDispatch(), registrations, "fixture.rollback", actor => actor == caller, _ => false);
Guid roomId;
#if !PREDECESSOR
if (phase == "seed")
{
    var draft = await engine.CreateRoomAsync(caller, new(Guid.NewGuid(), null, "Rollback fixture", RoomMode.Roundtable,
        [new(registrations[0].Registration.AgentId, "author"), new(registrations[1].Registration.AgentId, "critic")],
        RoomLimits.Pilot, Classification.NonSensitive), default);
    roomId = draft.RoomId;
    await engine.PostMessageAsync(caller, roomId, new(draft.Version, Guid.NewGuid(), [], MessageKind.Question, null, "Synthetic brief"), default);
    var original = await engine.CommandAsync(caller, roomId, RoomAction.Start, start, default);
    Require(original is { State: RoomState.Running, Version: 3 }, "original Start returned running v3");
    File.WriteAllBytes(Path.Combine(proof, "start"), Wire.Encode(original));
    Require(await engine.PauseForHostStopAsync(caller, roomId, default), "host stop paused the room");
}
else
#endif
    roomId = (await engine.ListRoomsAsync(caller, null, 2, default)).Items.Single().RoomId;

// Every host recovers interrupted turns at startup. This database holds none for it.
Require((await store.RecoverIncompleteAsync(default)).IsEmpty, "startup recovery changed the paused room");
await VerifySnapshot(save: phase == "seed");
var replay = await engine.CommandAsync(caller, roomId, RoomAction.Start, start, default);
Require(replay is { State: RoomState.Running, Version: 3 }, "retry returned the original running v3 receipt");
Compare("start", replay, save: false);
await VerifySnapshot(save: false);
Console.WriteLine($"PASS {phase}: exact paused v4 header, four ordered events and original v3 Start receipt preserved.");

#if PREDECESSOR
// The Alpha tables block a start here through their trigger alone: this build knows neither the slot nor the account holds.
var restart = new RoomCommand(4, Guid.Parse("00000000-0000-4000-8000-000000000009"));
if (phase == "rollback")
{
    try
    {
        await engine.CommandAsync(caller, roomId, RoomAction.Start, restart, default);
        throw new InvalidOperationException("a paused Alpha room did not block the older host's Start");
    }
    catch (ContractException error) when (error.Code == ErrorCode.Conflict) { }
    await VerifySnapshot(save: false);
    Console.WriteLine("PASS rollback: the older host reads its rooms beside Alpha rooms and cannot start one while an Alpha room is paused.");
}
else
{
    var running = await engine.CommandAsync(caller, roomId, RoomAction.Start, restart, default);
    Require(running is { State: RoomState.Running, Version: 5 }, "the older host starts its room once the Alpha room is cancelled");
    Console.WriteLine("PASS drained: the older host starts its room after the Alpha room is cancelled, also on an account Alpha holds.");
}
#else
await AlphaRooms.RunAsync(store, caller, [(FixtureId(3), FixtureId(4)), (FixtureId(5), FixtureId(6)), (FixtureId(7), FixtureId(8))],
    proof, seed: phase == "seed");
Console.WriteLine(phase == "seed"
    ? "PASS seed: a completed three-seat Alpha room, and an Alpha room paused on an Unknown turn."
    : "PASS forward: both Alpha transcripts, every Alpha receipt and the account hold preserved, and no turn dispatched again.");
#endif

async Task VerifySnapshot(bool save)
{
    var room = await engine.GetRoomAsync(caller, roomId, default);
    Require(room is { State: RoomState.Paused, Version: 4 }, "persisted room is paused at v4");
    Compare("room", room, save);

    List<RoomEvent> events = [];
    long cursor = 0;
    do
    {
        var page = await engine.EventsAsync(caller, roomId, cursor, 2, default);
        if (page.Items.IsEmpty)
        {
            Require(page.NextCursor == cursor, "history ends at the last event");
            break;
        }
        events.AddRange(page.Items);
        Require(events.Count <= 4 && page.NextCursor == events.Count, "history cursor advances in sequence");
        cursor = page.NextCursor;
    } while (true);
    Require(events is [
        { Sequence: 1, Kind: EventKind.RoomCreated, Reason: RoomReasons.Created },
        { Sequence: 2, Kind: EventKind.MessagePosted, Message.Content: "Synthetic brief" },
        { Sequence: 3, Kind: EventKind.StateChanged, State: RoomState.Running, Reason: RoomReasons.OperatorStart },
        { Sequence: 4, Kind: EventKind.StateChanged, State: RoomState.Paused, Reason: RoomReasons.HostStopped }],
        "ordered history records create, brief, Start and host stop");
    foreach (var item in events) Compare($"event-{item.Sequence}", item, save);
}

void Compare<T>(string name, T value, bool save) where T : IContract
{
    var path = Path.Combine(proof, name);
    var bytes = Wire.Encode(value);
    if (save) File.WriteAllBytes(path, bytes);
    else Require(bytes.AsSpan().SequenceEqual(File.ReadAllBytes(path)), $"canonical bytes of {name} changed");
}

static Guid FixtureId(int value) => Guid.Parse($"00000000-0000-4000-8000-{value:D12}");

static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

sealed class NoDispatch : IRoomPolicy
{
    public Task<PolicyDecision> AuthorizeTurnAsync(Caller caller, Room room, AgentRegistration agent, TurnRequest turn, CancellationToken cancellation)
        => throw new InvalidOperationException("Unexpected turn in rollback drill.");
    public Task<PolicyDecision> AuthorizeToolAsync(Caller caller, ToolRequest tool, CancellationToken cancellation)
        => throw new InvalidOperationException("Unexpected tool in rollback drill.");
}
