using System.Collections.Immutable;
using System.Text.Json;
using Poe.Contracts;

namespace Poe.Tools.Mcp;

// In-memory request/response interface. Authentication and transport belong to the host (C16 McpHttpEndpoint).
// Speaks the initialize-era ("legacy") MCP revisions only: 2025-11-25 and 2025-06-18. The stateless 2026-07-28 revision
// has no initialize; its server/discover probe gets a plain Method not found, which dual-era clients read as a legacy server.
public sealed class McpPeer(IMcpTools tools)
{
    public McpPeer(ReadGateway gateway):this(new ReadTools(gateway)) {}

    // The latest revision this peer speaks, offered when a client asks for any version it does not support.
    public const string Protocol="2025-11-25";
    public static readonly ImmutableArray<string> SupportedVersions=["2025-11-25","2025-06-18"];
    // Client capabilities whose value must be an object when present. Unknown capability names are tolerated (later
    // revisions add them); none of them is ever used, because this peer never sends a request to the client.
    static readonly string[] ObjectCapabilities=["roots","sampling","elicitation","tasks","experimental","extensions"];
    readonly object gate=new();
    readonly Dictionary<string,CancellationTokenSource> pending=[];
    bool initialized,ready;
    string? version;

    /// <summary>The revision agreed in initialize, or null before it. HTTP checks MCP-Protocol-Version against it.</summary>
    public string? NegotiatedVersion { get { lock (gate) return version; } }

    internal static bool Shape(JsonElement obj,string[] required,params string[] optional) =>
        obj.ValueKind==JsonValueKind.Object && required.All(k=>obj.TryGetProperty(k,out _)) &&
        obj.EnumerateObject().All(p=>required.Contains(p.Name) || optional.Contains(p.Name));
    static bool Params(JsonElement p,string[] required,params string[] optional) => Shape(p,required,[..optional,"_meta"]) &&
        (!p.TryGetProperty("_meta",out var meta) || meta.ValueKind==JsonValueKind.Object);
    internal static bool String(JsonElement e,string name)=>e.TryGetProperty(name,out var v)&&v.ValueKind==JsonValueKind.String;
    // The answer has to carry the id, and half a surrogate pair can be parsed but not written back.
    internal static bool ValidId(JsonElement e)
    {
        if (e.ValueKind!=JsonValueKind.String) return e.ValueKind==JsonValueKind.Number && e.TryGetInt64(out _);
        try { e.GetString(); return true; }
        catch (InvalidOperationException) { return false; }
    }
    // A revision identifier is a date, YYYY-MM-DD in ASCII digits. Anything else is refused rather than downgraded.
    static bool VersionShape(string v)=>v.Length==10 && v[4]=='-' && v[7]=='-' &&
        v.Where((c,i)=>i is not (4 or 7)).All(char.IsAsciiDigit);
    // Client-supplied text made safe for an audit code: at most 64 of [A-Za-z0-9._+-], anything else becomes '_'.
    static string Label(string text)=>text.Length==0?"_":new string([..text.Take(64).Select(c=>char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '+' or '-'?c:'_')]);
    static bool Capabilities(JsonElement c)
    {
        if (c.ValueKind!=JsonValueKind.Object) return false;
        foreach (var name in ObjectCapabilities)
            if (c.TryGetProperty(name,out var v) && v.ValueKind!=JsonValueKind.Object) return false;
        foreach (var map in new[]{"extensions","experimental"})
            if (c.TryGetProperty(map,out var m) && m.EnumerateObject().Any(p=>p.Value.ValueKind!=JsonValueKind.Object)) return false;
        return !c.TryGetProperty("roots",out var roots) || !roots.TryGetProperty("listChanged",out var changed) ||
            changed.ValueKind is JsonValueKind.True or JsonValueKind.False;
    }
    static string IdKey(JsonElement e)=>e.ValueKind==JsonValueKind.String?"s:"+e.GetString():"n:"+e.GetInt64().ToString(System.Globalization.CultureInfo.InvariantCulture);

    public async Task<JsonElement?> ExchangeAsync(ReadOnlyMemory<byte> frame,CancellationToken cancellation=default)
    {
        object? id=null;
        JsonElement Error(int code,string message,object? data=null)
        {
            tools.Audit("protocol","rpc.invalid");
            return data==null?JsonSerializer.SerializeToElement(new {jsonrpc="2.0",id,error=new {code,message}}):
                JsonSerializer.SerializeToElement(new {jsonrpc="2.0",id,error=new {code,message,data}});
        }
        JsonElement Success(object result)=>JsonSerializer.SerializeToElement(new {jsonrpc="2.0",id,result});
        if (frame.Length>tools.MaxFrameBytes) return Error(-32600,"Frame too large");
        try
        {
            using var doc=JsonDocument.Parse(frame,new JsonDocumentOptions {MaxDepth=8,AllowDuplicateProperties=false});
            var root=doc.RootElement;
            if (root.ValueKind!=JsonValueKind.Object) return Error(-32600,"Invalid request");
            bool identified=root.TryGetProperty("id",out var rpcId);
            if (identified && ValidId(rpcId)) id=rpcId.Clone();
            if (!String(root,"jsonrpc") || root.GetProperty("jsonrpc").GetString()!="2.0" || !String(root,"method"))
                return Error(-32600,"Invalid request");
            var method=root.GetProperty("method").GetString();
            var args=root.TryGetProperty("params",out var supplied)?supplied:JsonSerializer.SerializeToElement(new {});
            if (!identified)
            {
                lock (gate)
                {
                    if (method=="notifications/initialized" && initialized && Shape(root,["jsonrpc","method"],"params") && Params(args,[])) ready=true;
                    if (method=="notifications/cancelled" && Params(args,["requestId"],"reason") && ValidId(args.GetProperty("requestId")) &&
                        pending.TryGetValue(IdKey(args.GetProperty("requestId")),out var waiter)) waiter.Cancel();
                }
                return null;
            }
            if (id==null || !Shape(root,["jsonrpc","id","method"],"params")) return Error(-32600,"Invalid request");
            if (method=="ping") return Params(args,[])?Success(new {}):Error(-32602,"Invalid parameters");
            // The 2026-07-28 probe. A legacy-only server answers with an ordinary JSON-RPC error, never a modern one
            // (-32020 to -32022), so a dual-era client falls back to initialize; a modern-only client fails closed.
            if (method=="server/discover") return Error(-32601,"Method not found");
            lock (gate)
            {
                if (method=="initialize")
                {
                    if (initialized || !Params(args,["protocolVersion","capabilities","clientInfo"]) ||
                        !String(args,"protocolVersion") || !Capabilities(args.GetProperty("capabilities")) ||
                        args.GetProperty("clientInfo") is not {ValueKind:JsonValueKind.Object} client ||
                        !String(client,"name") || !String(client,"version")) return Error(-32602,"Invalid initialization");
                    string requested=args.GetProperty("protocolVersion").GetString()!;
                    if (!VersionShape(requested)) return Error(-32602,"Unsupported protocol version",new {supported=SupportedVersions});
                    // Lifecycle, version negotiation: the requested version when supported, otherwise the latest supported
                    // one; a client that cannot speak it disconnects. Older and newer dates are both answered this way.
                    version=SupportedVersions.Contains(requested)?requested:Protocol;
                    initialized=true;
                    tools.Audit("protocol",version==requested?"mcp.version-accepted":"mcp.version-offered");
                    // Pilot evidence: which client negotiated what. Only a sanitised name, version and capability names.
                    tools.Audit("protocol",$"mcp.client {Label(client.GetProperty("name").GetString()!)} {Label(client.GetProperty("version").GetString()!)} {version} caps={
                        string.Join(',',args.GetProperty("capabilities").EnumerateObject().Select(p=>Label(p.Name)).Order(StringComparer.Ordinal).Take(8))}");
                    // Only tools, with no list-change notifications: no resources, prompts, logging, completions or tasks,
                    // and no extensions, whatever the client advertises.
                    return Success(new {protocolVersion=version,capabilities=new {tools=new {listChanged=false}},serverInfo=new {name=tools.ServerName,version="1"}});
                }
                if (!ready) return Error(-32002,"Initialization required");
            }
            if (method=="tools/list")
            {
                if (!Params(args,[],"cursor") || (args.TryGetProperty("cursor",out var c) && c.ValueKind!=JsonValueKind.String))
                    return Error(-32602,"Invalid parameters");
                var cursor=args.TryGetProperty("cursor",out c)?c.GetString():null;
                var offered=await tools.ListAsync(cancellation);
                return Success(new {tools=offered.Where(t=>string.CompareOrdinal(t.Name,cursor)>0).Select(t=>t.Definition)});
            }
            if (method!="tools/call") return Error(-32601,"Method not found");
            // `arguments` is optional in the schema; a missing one reaches tool input validation below.
            if (!Params(args,["name"],"arguments") || !String(args,"name")) return Error(-32602,"Invalid parameters");
            string tool=args.GetProperty("name").GetString()!;
            if (!tools.Has(tool)) return Error(-32602,"Tool unavailable");
            // 2025-11-25 (SEP-1303): input validation errors are tool execution errors, so the model can correct itself.
            // 2025-06-18 keeps them as protocol errors. An unknown tool is a protocol error in both.
            bool toolErrors=NegotiatedVersion=="2025-11-25";
            JsonElement Invalid()=>toolErrors?Success(new {isError=true,content=new[]{new {type="text",text=tools.InvalidCode}}}):Error(-32602,"Invalid arguments");
            if (tools.Bind(tool,args.TryGetProperty("arguments",out var input)?input:null) is not { } call) { if (toolErrors) tools.Audit(tool,tools.InvalidCode); return Invalid(); }
            using var stop=CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            string key=IdKey(rpcId);
            lock (gate)
            {
                if (pending.Count>=ReadGateway.MaxCallsPerTurn || !pending.TryAdd(key,stop)) return Error(-32600,"Request unavailable");
            }
            try
            {
                var reply=await call(stop.Token);
                if (stop.IsCancellationRequested) return null;
                if (reply.Failed && reply.Text==tools.InvalidCode) return Invalid();
                return Success(new {isError=reply.Failed,content=new[]{new {type="text",text=reply.Text}}});
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return null; }
            finally { lock(gate) pending.Remove(key); }
        }
        catch (JsonException) {return Error(-32700,"Invalid JSON");}
        catch (ContractException) {return Error(-32602,"Invalid parameters");}
        catch (InvalidOperationException) {return Error(-32602,"Invalid parameters");}
    }
}
