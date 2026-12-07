using System.Security.AccessControl;
using System.Security.Principal;
using Poe.Collaboration.Engine;
using Poe.Collaboration.Store;
using Poe.Contracts;
using Poe.Providers;

if (args is not [var phase, var state] || phase is not ("seed" or "rollback" or "forward"))
    throw new ArgumentException("Expected a drill phase and its temporary state directory.");
#if PREDECESSOR
Require(phase == "rollback", "predecessor must run the rollback phase");
#else
Require(phase != "rollback", "rollback must run the predecessor build");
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

await VerifySnapshot(save: phase == "seed");
var replay = await engine.CommandAsync(caller, roomId, RoomAction.Start, start, default);
Require(replay is { State: RoomState.Running, Version: 3 }, "retry returned the original running v3 receipt");
Compare("start", replay, save: false);
await VerifySnapshot(save: false);
Console.WriteLine($"PASS {phase}: exact paused v4 header, four ordered events and original v3 Start receipt preserved.");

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
