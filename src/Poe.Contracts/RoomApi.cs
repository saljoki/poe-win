using System.Collections.Immutable;

namespace Poe.Contracts;

public static class RoomApi
{
    public const string Prefix = "/api/v1/collaboration";
    public const int DefaultPageSize = 50;
    public const int MaxPageSize = 100;
    public static void ValidatePage(long after,int limit) => Check.Require(after is >=0 and <=Wire.MaxExactInteger && limit is >=1 and <=MaxPageSize);
    public static int HttpStatus(ErrorCode code) => code switch
    {
        ErrorCode.InvalidInput or ErrorCode.UnsupportedVersion => 400, ErrorCode.Unauthorized => 401, ErrorCode.Denied => 403,
        ErrorCode.NotFound => 404, ErrorCode.StaleVersion or ErrorCode.Conflict or ErrorCode.InvalidState or ErrorCode.HostBusy => 409,
        ErrorCode.TooLarge => 413, ErrorCode.Unavailable => 503, _ => throw new ArgumentOutOfRangeException(nameof(code))
    };
}
public sealed record ApiError(ErrorCode Code,string Detail) : IContract
{
    // v1 errors are the v1 code set; the v2-only codes cannot be encoded or decoded in a v1 ApiError.
    public void Validate() { Check.Require(Enum.IsDefined(Code) && Code<=ErrorCode.HostBusy); Check.Text(Detail,256); }
}
public sealed record Inventory<T>(ImmutableArray<T> Items) : IContract where T : IContract
{
    public void Validate() { Check.List(Items,RoomApi.MaxPageSize); foreach (var item in Items) item.Validate(); }
}
public interface ISequenced : IContract { Guid RoomId { get; } long Sequence { get; } }
public sealed record Page<T>(ImmutableArray<T> Items,long NextCursor) : IContract where T : ISequenced
{
    public void Validate()
    {
        Check.Require(NextCursor is >=0 and <=Wire.MaxExactInteger); Check.List(Items,RoomApi.MaxPageSize);
        long prior=0;
        foreach (var item in Items)
        {
            item.Validate(); Check.Require(item.RoomId==Items[0].RoomId && item.Sequence>prior && item.Sequence<=NextCursor); prior=item.Sequence;
        }
    }
}

public sealed record CreateRoom(Guid IdempotencyKey,Guid? ProjectId,string Title,RoomMode Mode,
    ImmutableArray<Participant> Participants,RoomLimits Limits,Classification Classification) : IContract
{
    public void Validate()
    {
        Check.Id(IdempotencyKey); Room.CheckSettings(ProjectId,Title,Mode,Participants,Limits,Classification);
    }
}
public sealed record RoomCommand(long ExpectedVersion,Guid IdempotencyKey) : IContract
{
    public void Validate() { Check.Require(ExpectedVersion is >=1 and <=Wire.MaxExactInteger); Check.Id(IdempotencyKey); }
}
public sealed record PostMessage(long ExpectedVersion,Guid IdempotencyKey,ImmutableArray<Guid> RecipientIds,
    MessageKind Kind,Guid? ReplyTo,string Content) : IContract
{
    public void Validate()
    {
        new RoomCommand(ExpectedVersion,IdempotencyKey).Validate();
        Check.Ids(RecipientIds,2); if (ReplyTo.HasValue) Check.Id(ReplyTo.Value);
        Check.Require(Kind is MessageKind.Proposal or MessageKind.Question or MessageKind.Challenge or MessageKind.Evidence or MessageKind.Review);
        Check.MessageText(Content);
    }
}
public enum RoomAction { Start, Pause, Cancel }
public interface IRoomService
{
    Task<Inventory<AgentRegistration>> ListAgentsAsync(Caller caller,Guid? afterId,int limit,CancellationToken cancellation);
    Task<Inventory<Room>> ListRoomsAsync(Caller caller,Guid? afterId,int limit,CancellationToken cancellation);
    Task<Room> GetRoomAsync(Caller caller,Guid roomId,CancellationToken cancellation);
    Task<Room> CreateRoomAsync(Caller caller,CreateRoom input,CancellationToken cancellation);
    Task<Room> CommandAsync(Caller caller,Guid roomId,RoomAction action,RoomCommand input,CancellationToken cancellation);
    Task<Room> PostMessageAsync(Caller caller,Guid roomId,PostMessage input,CancellationToken cancellation);
    Task<Page<Message>> MessagesAsync(Caller caller,Guid roomId,long after,int limit,CancellationToken cancellation);
    Task<Page<RoomEvent>> EventsAsync(Caller caller,Guid roomId,long after,int limit,CancellationToken cancellation);
}
