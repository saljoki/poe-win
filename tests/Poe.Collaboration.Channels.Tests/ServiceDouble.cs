using Poe.Contracts;

internal sealed class ServiceDouble : IRoomService
{
    internal static readonly Guid First=new("11111111-1111-4111-8111-111111111111");
    internal static readonly Guid Second=new("22222222-2222-4222-8222-222222222222");
    internal static readonly Guid Agent=Guid.NewGuid();
    internal readonly Dictionary<Guid,Room> Rooms=new();
    internal readonly List<(Caller Actor,Guid Room,PostMessage Post)> Posts=[];
    internal readonly Dictionary<(Guid,long),Message> History=[];
    internal int Reads,Pages;
    internal Action? AfterPage;
    internal TaskCompletionSource<Room>? PendingPost;
    internal bool FailGet,Conflict,FailAfterAppend;
    internal ServiceDouble()
    {
        foreach(var id in new[]{First,Second})Rooms[id]=new(id,null,"private fixture title",RoomMode.Roundtable,RoomState.Running,4,
            DateTimeOffset.UnixEpoch,[new(Agent,"first"),new(Guid.NewGuid(),"second")],RoomLimits.Pilot,Classification.NonSensitive,"fixture",Visibility.Room,[Guid.NewGuid()]);
    }
    internal Message Row(Guid room,long n,string text,Visibility visibility=Visibility.Room)=>new(Guid.NewGuid(),room,n,SenderKind.Agent,Agent,
        visibility==Visibility.Recipients?[Guid.NewGuid()]:[],MessageKind.Evidence,null,null,DateTimeOffset.UnixEpoch,text,[],"fixture",visibility);
    public Task<Room> GetRoomAsync(Caller c,Guid room,CancellationToken ct)
    {Reads++;ct.ThrowIfCancellationRequested();if(FailGet)throw new IOException("internal fixture failure");return Task.FromResult(Rooms[room]);}
    public Task<Room> PostMessageAsync(Caller c,Guid room,PostMessage input,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();input.Validate();
        if(Conflict || input.ExpectedVersion!=Rooms[room].Version)throw new ContractException(ErrorCode.StaleVersion);
        if(PendingPost is {} pending)return pending.Task;
        Posts.Add((c,room,input));Rooms[room]=Rooms[room] with {Version=Rooms[room].Version+1};
        if(FailAfterAppend)throw new IOException("lost append response");
        return Task.FromResult(Rooms[room]);
    }
    public Task<Page<Message>> MessagesAsync(Caller c,Guid room,long after,int limit,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();if(limit!=1)throw new Exception("bulk transcript read");
        Pages++;AfterPage?.Invoke();
        return Task.FromResult(History.TryGetValue((room,after+1),out var item)?new Page<Message>([item],Math.Max(after+1,item.Sequence)):new Page<Message>([],after));
    }
    public Task<Room> CommandAsync(Caller c,Guid r,RoomAction a,RoomCommand cmd,CancellationToken ct)=>throw new NotSupportedException();
    public Task<Room> CreateRoomAsync(Caller c,CreateRoom i,CancellationToken ct)=>throw new NotSupportedException();
    public Task<Inventory<Room>> ListRoomsAsync(Caller c,Guid? a,int l,CancellationToken ct)=>throw new NotSupportedException();
    public Task<Inventory<AgentRegistration>> ListAgentsAsync(Caller c,Guid? a,int l,CancellationToken ct)=>throw new NotSupportedException();
    public Task<Page<RoomEvent>> EventsAsync(Caller c,Guid r,long a,int l,CancellationToken ct)=>throw new NotSupportedException();
}

internal sealed class ManualClock : TimeProvider
{
    internal long Now=1893456000;
    public override DateTimeOffset GetUtcNow()=>DateTimeOffset.FromUnixTimeSeconds(Now);
}
