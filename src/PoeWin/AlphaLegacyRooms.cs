using Poe.Contracts;

namespace PoeWin;

// The workspace uses the existing authenticated assets and can still display v1 history.
// A host only dispatches the room version selected in its private configuration.
internal sealed class AlphaLegacyRooms(IRoomService legacy) : IRoomService
{
    public Task<Inventory<AgentRegistration>> ListAgentsAsync(Caller caller, Guid? afterId, int limit, CancellationToken ct) =>
        legacy.ListAgentsAsync(caller, afterId, limit, ct);
    public Task<Inventory<Room>> ListRoomsAsync(Caller caller, Guid? afterId, int limit, CancellationToken ct) =>
        legacy.ListRoomsAsync(caller, afterId, limit, ct);
    public Task<Room> GetRoomAsync(Caller caller, Guid roomId, CancellationToken ct) =>
        legacy.GetRoomAsync(caller, roomId, ct);
    public Task<Room> CreateRoomAsync(Caller caller, CreateRoom input, CancellationToken ct) =>
        throw new ContractException(ErrorCode.Denied);
    public Task<Room> CommandAsync(Caller caller, Guid roomId, RoomAction action, RoomCommand input, CancellationToken ct) =>
        throw new ContractException(ErrorCode.Denied);
    public Task<Room> PostMessageAsync(Caller caller, Guid roomId, PostMessage input, CancellationToken ct) =>
        throw new ContractException(ErrorCode.Denied);
    public Task<Page<Message>> MessagesAsync(Caller caller, Guid roomId, long after, int limit, CancellationToken ct) =>
        legacy.MessagesAsync(caller, roomId, after, limit, ct);
    public Task<Page<RoomEvent>> EventsAsync(Caller caller, Guid roomId, long after, int limit, CancellationToken ct) =>
        legacy.EventsAsync(caller, roomId, after, limit, ct);
}
