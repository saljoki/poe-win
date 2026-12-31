using Microsoft.Extensions.Logging;
using System.Net;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Poe.Collaboration.Web;
using Poe.Contracts;

if(args is ["--decode-demo"])
{
    var expected=new[]{"agents","rooms","room","messages","events","messages","events"};
    foreach(var name in expected)
    {
        var line=Console.ReadLine() ?? throw new Exception("incomplete demo capture");
        var parts=line.Split(' ',2);
        if(parts[0]!=name)throw new Exception("unexpected fixture route");
        var bytes=Encoding.UTF8.GetBytes(parts[1]);
        switch(name)
        {
            case "agents": Wire.Decode<Inventory<AgentRegistration>>(bytes);break;
            case "rooms": Wire.Decode<Inventory<Room>>(bytes);break;
            case "room": Wire.Decode<Room>(bytes);break;
            case "events": Wire.Decode<Page<RoomEvent>>(bytes);break;
            case "messages": Wire.Decode<Page<Message>>(bytes);break;
        }
    }
    Console.WriteLine("PASS frozen decoder accepted all seven demo responses");
    return;
}

var origin=new Uri("http://127.0.0.1:8199");
var service=new FixtureService();
var actor=new Caller(Guid.NewGuid());
var builder=WebApplication.CreateBuilder();
builder.Logging.ClearProviders();
await using var app=builder.Build();
var pipeline=new ApplicationBuilder(app.Services);
pipeline.UseRouting();
ICollection<EndpointDataSource>? sources=null;
pipeline.UseEndpoints(routes=>{ sources=routes.DataSources; routes.MapRooms(origin,service,
    h=>ValueTask.FromResult<Caller?>(h.Request.Headers["Test-Operator"].ToString() switch
    {
        "synthetic-operator"=>actor,
        "reserved-system"=>new Caller(Message.SystemSenderId),
        _=>null
    })); });
var dispatch=pipeline.Build();
const string api=RoomApi.Prefix;
var roomPath=api+"/rooms/"+service.Room.RoomId;
int checks=0;
async Task<byte[]> Send(string path,int expected,byte[]? body=null,string? identity="synthetic-operator",
    string? from="http://127.0.0.1:8199",string? control="1",string host="127.0.0.1:8199", bool local=true,
    string? contentType="application/json",Stream? chunked=null)
{
    await using var scope=app.Services.CreateAsyncScope();
    var context=new DefaultHttpContext {RequestServices=scope.ServiceProvider};
    var split=path.Split('?',2);
    context.Connection.RemoteIpAddress=local ? IPAddress.Loopback : IPAddress.Parse("192.0.2.1");
    var request=context.Request;
    request.Method=body==null && chunked==null?"GET":"POST";request.Scheme="http";request.Host=new HostString(host);
    request.Path=split[0];if(split.Length>1)request.QueryString=new QueryString("?"+split[1]);
    if(identity!=null)request.Headers["Test-Operator"]=identity;
    if(from!=null)request.Headers.Origin=from;
    if(control!=null)request.Headers["X-Poe-Operator"]=control;
    if(body!=null){request.Body=new MemoryStream(body);request.ContentLength=body.Length;}
    if(chunked!=null){request.Body=chunked;request.Headers.TransferEncoding="chunked";}
    if(body!=null || chunked!=null)request.ContentType=contentType;
    using var result=new MemoryStream();context.Response.Body=result;
    await dispatch(context);
    if(context.Response.StatusCode!=expected)throw new Exception($"{path} expected {expected}, got {context.Response.StatusCode}: {Encoding.UTF8.GetString(result.ToArray())}");
    if(context.Response.Headers.XFrameOptions!="DENY" || context.Response.Headers.CacheControl!="no-store")
        throw new Exception("missing response headers");
    checks++;return result.ToArray();
}
void Check(bool value,string detail){if(!value)throw new Exception(detail);checks++;}
foreach(var (url,asset) in new[]{
    ("/collaboration/","<title>Poe</title>"),("/collaboration/rooms.js","refresh"),("/collaboration/api.mjs","ApiError"),
    ("/collaboration/rooms.css",":root"),("/collaboration/workspace.mjs","initWorkspace"),("/collaboration/surfaces.mjs","SURFACES"),
    ("/collaboration/alpha.mjs","parseRoom"),("/collaboration/alpha-ui.mjs","bootAlpha"),("/collaboration/design.js","poe.design"),
    ("/collaboration/design-side-by-side.css","--ground"),("/collaboration/design-native.css","--ground"),("/collaboration/design-ledger.css","--ground")})
{
    await Send(url,401,identity:null);
    var bytes=await Send(url,200);
    Check(bytes.Length>100 && Encoding.UTF8.GetString(bytes).Contains(asset),"unmounted asset");
}
Wire.Decode<Inventory<Room>>(await Send(api+"/rooms",200));
Wire.Decode<Inventory<AgentRegistration>>(await Send(api+"/agents?limit=10&afterId="+actor.ActorId,200));
Check(service.AfterId==actor.ActorId && service.Limit==10,"inventory cursor changed");
Wire.Decode<Room>(await Send(roomPath,200));
Wire.Decode<Page<Message>>(await Send(roomPath+"/messages?after=5&limit=10",200));
Wire.Decode<Page<RoomEvent>>(await Send(roomPath+"/events?after=5&limit=10",200));
Check(service.After==5 && service.Limit==10,"feed arguments changed");
var cmd=FixtureService.Bytes("command");
foreach(var action in Enum.GetValues<RoomAction>())
{
    Wire.Decode<Room>(await Send(roomPath+"/"+action.ToString().ToLowerInvariant(),200,cmd));
    Check(service.Action==action && service.LastCaller==actor,"command routed with wrong actor or action");
}
Wire.Decode<Room>(await Send(api+"/rooms",201,FixtureService.Bytes("create-room")));
Wire.Decode<Room>(await Send(roomPath+"/messages",200,FixtureService.Bytes("post-message")));
int writes=service.Writes;
using var chunked=new ChunkedProbe(Wire.MaxFrameBytes+1);
var oversized=Wire.Decode<ApiError>(await Send(roomPath+"/messages",413,chunked:chunked));
Check(oversized.Code==ErrorCode.TooLarge && chunked.Delivered==Wire.MaxFrameBytes+1 && !chunked.ReadPastLimit,
    "streaming cap must refuse the first excess byte without waiting for the rest of the request");
foreach(var (bytes,code) in new[]{
    (await Send(roomPath+"/pause",401,cmd,identity:null),ErrorCode.Unauthorized),
    (await Send(roomPath+"/pause",401,cmd,identity:"reserved-system"),ErrorCode.Unauthorized),
    (await Send(roomPath+"/pause",400,cmd,contentType:"text/plain"),ErrorCode.InvalidInput),
    (await Send(roomPath+"/pause",403,cmd,from:"http://127.0.0.1:8200"),ErrorCode.Denied),
    (await Send(roomPath+"/pause",403,cmd,control:null),ErrorCode.Denied),
    (await Send(api+"/rooms",403,host:"attacker.invalid"),ErrorCode.Denied),
    (await Send(api+"/rooms",403,local:false),ErrorCode.Denied),
    (await Send(roomPath+"/messages",400,"{}"u8.ToArray()),ErrorCode.InvalidInput),
    (await Send(roomPath+"/messages",413,new byte[Wire.MaxFrameBytes+1]),ErrorCode.TooLarge),
    (await Send(api+"/rooms?limit=101",400),ErrorCode.InvalidInput),
    (await Send(api+"/rooms?afterId=bogus",400),ErrorCode.InvalidInput),
    (await Send(roomPath+"/events?after=1&after=2",400),ErrorCode.InvalidInput)})
    Check(Wire.Decode<ApiError>(bytes).Code==code,"wrong error code");
Check(writes==service.Writes,"service saw rejected mutation");
service.Failure=new ContractException(ErrorCode.HostBusy);
Check(Wire.Decode<ApiError>(await Send(roomPath,409)).Code==ErrorCode.HostBusy,"domain conflict changed");
service.Failure=new InvalidOperationException("private failure detail");
Check(Wire.Decode<ApiError>(await Send(roomPath,503)).Detail=="Unavailable","private error leaked");
// Pilot retention defaults (#75): the Rooms HTTP surface reads and appends, and offers no way to delete history or to
// export it. Deletion and external export stay disabled until the owner decides otherwise. This checks names only: the
// workspace decisions route can save the synthetic report, which is not history (storage.md).
var routes=sources!.SelectMany(d=>d.Endpoints).OfType<RouteEndpoint>()
    .Select(e=>(Pattern:e.RoutePattern.RawText??"",Methods:e.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods??[]))
    .Where(r=>r.Pattern.StartsWith(api,StringComparison.Ordinal)).ToArray();
Check(routes.Length>0 && routes.All(r=>r.Methods.Count>0 && r.Methods.All(m=>m is "GET" or "POST")),"Rooms API routes use only GET and POST");
Check(routes.All(r=>!r.Pattern.Contains("export",StringComparison.OrdinalIgnoreCase) && !r.Pattern.Contains("delete",StringComparison.OrdinalIgnoreCase) &&
    !r.Pattern.Contains("purge",StringComparison.OrdinalIgnoreCase) && !r.Pattern.Contains("backup",StringComparison.OrdinalIgnoreCase)),
    "Rooms API offers no export, delete, purge or backup route: "+string.Join(", ",routes.Select(r=>r.Pattern)));
checks += await Poe.Collaboration.Web.Tests.WorkspaceEndpointChecks.RunAsync();
Console.WriteLine($"PASS {checks} Rooms and Workspace HTTP and frozen-wire assertions");

// A chunked sender may never terminate. The component must refuse as soon as the frame limit is crossed.
sealed class ChunkedProbe(int available) : Stream
{
    public int Delivered {get; private set;}
    public bool ReadPastLimit {get; private set;}
    public override ValueTask<int> ReadAsync(Memory<byte> buffer,CancellationToken cancellationToken=default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if(Delivered==available){ReadPastLimit=true;throw new InvalidOperationException("read beyond the oversized prefix");}
        int n=Math.Min(Math.Min(1024,buffer.Length),available-Delivered);
        buffer.Span[..n].Clear();Delivered+=n;return ValueTask.FromResult(n);
    }
    public override bool CanRead=>true;
    public override bool CanSeek=>false;
    public override bool CanWrite=>false;
    public override long Length=>throw new NotSupportedException();
    public override long Position {get=>throw new NotSupportedException();set=>throw new NotSupportedException();}
    public override int Read(byte[] buffer,int offset,int count)=>throw new NotSupportedException();
    public override void Flush()=>throw new NotSupportedException();
    public override long Seek(long offset,SeekOrigin origin)=>throw new NotSupportedException();
    public override void SetLength(long value)=>throw new NotSupportedException();
    public override void Write(byte[] buffer,int offset,int count)=>throw new NotSupportedException();
}

sealed class FixtureService : IRoomService
{
    public Room Room {get;}=Wire.Decode<Room>(Bytes("room"));
    public Caller? LastCaller; public Guid? AfterId; public long After; public int Limit,Writes;
    public Exception? Failure; public RoomAction Action;
    public static byte[] Bytes(string name)=>File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,"Fixtures",name+".json"));
    public Task<Inventory<AgentRegistration>> ListAgentsAsync(Caller c,Guid? id,int limit,CancellationToken ct)
    { AfterId=id;Limit=limit;return Task.FromResult(Wire.Decode<Inventory<AgentRegistration>>(Bytes("agents"))); }
    public Task<Inventory<Room>> ListRoomsAsync(Caller c,Guid? id,int limit,CancellationToken ct)=>Task.FromResult(new Inventory<Room>([Room]));
    public Task<Room> GetRoomAsync(Caller c,Guid id,CancellationToken ct)=>Failure==null ? Task.FromResult(Room) : Task.FromException<Room>(Failure);
    public Task<Page<Message>> MessagesAsync(Caller c,Guid id,long after,int limit,CancellationToken ct)
    { After=after;Limit=limit;return Task.FromResult(Wire.Decode<Page<Message>>(Bytes("messages"))); }
    public Task<Page<RoomEvent>> EventsAsync(Caller c,Guid id,long after,int limit,CancellationToken ct)
    { After=after;Limit=limit;return Task.FromResult(Wire.Decode<Page<RoomEvent>>(Bytes("events"))); }
    public Task<Room> CreateRoomAsync(Caller c,CreateRoom input,CancellationToken ct){ Writes++;LastCaller=c;return Task.FromResult(Room); }
    public Task<Room> CommandAsync(Caller c,Guid id,RoomAction action,RoomCommand input,CancellationToken ct)
    { Writes++;LastCaller=c;Action=action;return Task.FromResult(Room); }
    public Task<Room> PostMessageAsync(Caller c,Guid id,PostMessage input,CancellationToken ct){ Writes++;LastCaller=c;return Task.FromResult(Room); }
}
