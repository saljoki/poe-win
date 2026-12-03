using System.Text.Json;
using Poe.Contracts;

namespace Poe.Tools.Mcp;

// In-memory request/response interface. C11 owns authentication and any transport.
public sealed class McpPeer(ReadGateway gateway)
{
    public const string Protocol="2025-06-18";
    readonly object gate=new();
    readonly Dictionary<string,CancellationTokenSource> pending=[];
    bool initialized,ready;

    static bool Shape(JsonElement obj,string[] required,params string[] optional) =>
        obj.ValueKind==JsonValueKind.Object && required.All(k=>obj.TryGetProperty(k,out _)) &&
        obj.EnumerateObject().All(p=>required.Contains(p.Name) || optional.Contains(p.Name));
    static bool Params(JsonElement p,string[] required,params string[] optional) => Shape(p,required,[..optional,"_meta"]) &&
        (!p.TryGetProperty("_meta",out var meta) || meta.ValueKind==JsonValueKind.Object);
    static bool String(JsonElement e,string name)=>e.TryGetProperty(name,out var v)&&v.ValueKind==JsonValueKind.String;
    static bool ValidId(JsonElement e)=>e.ValueKind==JsonValueKind.String || (e.ValueKind==JsonValueKind.Number && e.TryGetInt64(out _));
    static string IdKey(JsonElement e)=>e.ValueKind==JsonValueKind.String?"s:"+e.GetString():"n:"+e.GetInt64().ToString(System.Globalization.CultureInfo.InvariantCulture);

    public async Task<JsonElement?> ExchangeAsync(ReadOnlyMemory<byte> frame,CancellationToken cancellation=default)
    {
        object? id=null;
        JsonElement Error(int code,string message)
        {
            gateway.Audit("protocol","rpc.invalid");
            return JsonSerializer.SerializeToElement(new {jsonrpc="2.0",id,error=new {code,message}});
        }
        JsonElement Success(object result)=>JsonSerializer.SerializeToElement(new {jsonrpc="2.0",id,result});
        if (frame.Length>8192) return Error(-32600,"Frame too large");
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
            lock (gate)
            {
                if (method=="initialize")
                {
                    if (initialized || !Params(args,["protocolVersion","capabilities","clientInfo"]) ||
                        !String(args,"protocolVersion") || args.GetProperty("capabilities").ValueKind!=JsonValueKind.Object ||
                        args.GetProperty("clientInfo") is not {ValueKind:JsonValueKind.Object} client ||
                        !String(client,"name") || !String(client,"version")) return Error(-32602,"Invalid initialization");
                    initialized=true;
                    return Success(new {protocolVersion=Protocol,capabilities=new {tools=new {}},serverInfo=new {name="poe-read-fixture",version="1"}});
                }
                if (!ready) return Error(-32002,"Initialization required");
            }
            if (method=="tools/list")
            {
                if (!Params(args,[],"cursor") || (args.TryGetProperty("cursor",out var c) && c.ValueKind!=JsonValueKind.String))
                    return Error(-32602,"Invalid parameters");
                var cursor=args.TryGetProperty("cursor",out c)?c.GetString():null;
                var tools=gateway.List().Where(t=>string.CompareOrdinal(t,cursor)>0).Select(tool=>{
                    var key=ReadGateway.Parameters[tool];
                    return new {name=tool,inputSchema=new {type="object",properties=new Dictionary<string,object>{
                        [key]=new {type="string",description="Nonempty, at most 256 UTF-8 bytes; no control characters."}},
                        required=new[]{key},additionalProperties=false}};
                });
                return Success(new {tools});
            }
            if (method!="tools/call") return Error(-32601,"Method not found");
            if (!Params(args,["name","arguments"]) || !String(args,"name")) return Error(-32602,"Invalid parameters");
            string tool=args.GetProperty("name").GetString()!;
            if (!ReadGateway.Parameters.TryGetValue(tool,out var parameter)) return Error(-32602,"Tool unavailable");
            var input=args.GetProperty("arguments");
            if (!Shape(input,[parameter]) || !String(input,parameter)) return Error(-32602,"Invalid arguments");
            var request=gateway.Bind(tool,parameter,input.GetProperty(parameter).GetString()!);
            using var stop=CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            string key=IdKey(rpcId);
            lock (gate)
            {
                if (pending.Count>=ReadGateway.MaxCallsPerTurn || !pending.TryAdd(key,stop)) return Error(-32600,"Request unavailable");
            }
            try
            {
                var outcome=await gateway.ExecuteAsync(gateway.Binding.Caller,request,stop.Token);
                if (stop.IsCancellationRequested) return null;
                if (outcome.DiagnosticCode=="read.invalid") return Error(-32602,"Invalid arguments");
                bool failed=outcome.Status!=ToolStatus.Success;
                return Success(new {isError=failed,content=new[]{new {type="text",text=failed?outcome.DiagnosticCode:outcome.UntrustedOutput??""}}});
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return null; }
            finally { lock(gate) pending.Remove(key); }
        }
        catch (JsonException) {return Error(-32700,"Invalid JSON");}
        catch (ContractException) {return Error(-32602,"Invalid parameters");}
        catch (InvalidOperationException) {return Error(-32602,"Invalid parameters");}
    }
}
