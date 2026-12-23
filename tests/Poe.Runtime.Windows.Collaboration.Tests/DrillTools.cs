using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Poe.Contracts;
using Poe.Runtime.Windows.Collaboration;
using Poe.Tools.Host;
using Poe.Tools.Mcp;

namespace Poe.Rooms.BoundaryFixture;

// The real broker and endpoint on a plain loopback listener, for the seat checks and the drill. The Rooms host's own
// listener (ToolListener) lives in PoeWin, which this project does not reference; its checks are --tool-listener.
internal sealed class DrillTools : IRoomReadSource, IAsyncDisposable
{
    internal const string Text="A synthetic room message for the seat drill.";
    readonly DirectoryInfo directory=Directory.CreateTempSubdirectory("poe-seat-tools-");
    readonly SqliteReceiptStore receipts;
    readonly ToolHost host;
    readonly WebApplication app;
    McpHttpEndpoint? endpoint;
    TurnBinding? current;

    internal Guid Message {get;}=Guid.NewGuid();
    internal int Reads {get;private set;}
    internal string? LastToken {get;private set;}

    static DrillTools()
    {
        if(!OperatingSystem.IsWindows())return;
        SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_winsqlite3());
        SQLitePCL.raw.FreezeProvider();
    }

    internal static async Task<DrillTools> StartAsync()
    {
        var tools=new DrillTools();
        await tools.app.StartAsync();
        var address=new Uri(tools.app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
        tools.endpoint=new(tools.host,address.Port);
        return tools;
    }

    DrillTools()
    {
        receipts=SqliteReceiptStore.Open(Path.Combine(directory.FullName,"receipts.db"));
        host=new(receipts,binding=>binding==current?PilotTools.Grant(binding,Classification.NonSensitive,[Capability.ReadOnlyTools],["room_message"]):null,PilotTools.Reader(this));
        var builder=WebApplication.CreateEmptyBuilder(new());
        builder.WebHost.UseKestrel(k=>k.Listen(IPAddress.Loopback,0,l=>l.Protocols=HttpProtocols.Http1));
        app=builder.Build();
        app.Run(ServeAsync);
    }

    // One turn's tools, as the Rooms host opens them.
    internal async Task Open(TurnRequest turn,Func<SeatTools,Task> run,CancellationToken cancellation)
    {
        var binding=new TurnBinding(new(Guid.NewGuid()),turn.RoomId,Guid.NewGuid(),turn.AgentId,Guid.NewGuid(),turn.TurnId,"drill.v1");
        current=binding;
        LastToken=host.OpenTurn(binding).Value;
        try {await run(new(endpoint!.Url,LastToken,["room_message"]));}
        finally {host.CloseTurn(binding);current=null;}
    }

    // The status a request with the last turn's token gets now.
    internal async Task<int> LastTokenStatus()
    {
        using var client=new HttpClient(new SocketsHttpHandler {UseProxy=false});
        using var request=new HttpRequestMessage(HttpMethod.Post,endpoint!.Url){Content=new StringContent("{}",new System.Net.Http.Headers.MediaTypeHeaderValue("application/json"))};
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Authorization=new("Bearer",LastToken);
        using var response=await client.SendAsync(request);
        return (int)response.StatusCode;
    }

    async Task ServeAsync(HttpContext context)
    {
        using var body=new MemoryStream();
        await context.Request.Body.CopyToAsync(body,context.RequestAborted);
        string? Header(string name)=>context.Request.Headers.TryGetValue(name,out var value)?value.ToString():null;
        var reply=context.Request.Path!="/mcp"?new(404,null,null,null,default):await endpoint!.HandleAsync(new(context.Request.Method,Header("Host"),Header("Origin"),
            Header("Authorization"),Header("Content-Type"),Header("Accept"),Header("MCP-Protocol-Version"),Header("Mcp-Session-Id"),body.ToArray()),context.RequestAborted);
        context.Response.StatusCode=reply.Status;
        if(reply.ContentType!=null)context.Response.ContentType=reply.ContentType;
        if(reply.SessionId!=null)context.Response.Headers["Mcp-Session-Id"]=reply.SessionId;
        if(reply.Allow!=null)context.Response.Headers["Allow"]=reply.Allow;
        await context.Response.Body.WriteAsync(reply.Body,context.RequestAborted);
    }

    public Task<Message?> MessageAsync(Guid roomId,Guid messageId,CancellationToken cancellation)
    {
        if(messageId!=Message)return Task.FromResult<Message?>(null);
        Reads++;
        return Task.FromResult<Message?>(new(Message,roomId,1,SenderKind.Operator,Guid.NewGuid(),[],MessageKind.Question,null,null,DateTimeOffset.UtcNow,Text,[],"operator",Visibility.Room));
    }
    public Task<RoomEvidence?> EvidenceAsync(Guid roomId,Guid agentId,Guid evidenceId,CancellationToken cancellation)=>Task.FromResult<RoomEvidence?>(null);

    public async ValueTask DisposeAsync()
    {
        await app.DisposeAsync();
        receipts.Dispose();
        directory.Delete(recursive:true);
    }
}
