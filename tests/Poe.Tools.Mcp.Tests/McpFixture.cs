using System.Text.Json;

namespace ToolScenarios;

// One synthetic, pre-authenticated in-memory connection. The JSON-RPC id correlates
// replies on this connection; only the host-provided operation key drives replay.
internal sealed class McpFixture(Broker broker,SessionBinding caller)
{
    const string Protocol="2025-06-18";
    bool initialized,ready;
    static bool Exact(JsonElement obj,params string[] keys) => obj.ValueKind==JsonValueKind.Object &&
        obj.EnumerateObject().Count()==keys.Length && keys.All(k=>obj.TryGetProperty(k,out _));
    static bool String(JsonElement item,out string value)
    {
        value=item.ValueKind==JsonValueKind.String ? item.GetString()! : "";
        return item.ValueKind==JsonValueKind.String;
    }

    internal async Task<JsonElement?> Exchange(byte[] frame,Guid operation)
    {
        object? id=null;
        JsonElement Error(int number,string message)
        {
            broker.ProtocolError(caller);
            return JsonSerializer.SerializeToElement(new {jsonrpc="2.0",id,error=new {code=number,message}});
        }
        JsonElement Success(object result) => JsonSerializer.SerializeToElement(new {jsonrpc="2.0",id,result});
        if(frame.Length>8192)return Error(-32600,"Frame too large");
        try
        {
            using var doc=JsonDocument.Parse(frame,new JsonDocumentOptions {MaxDepth=8,AllowDuplicateProperties=false});
            var root=doc.RootElement;
            if(root.ValueKind!=JsonValueKind.Object || !root.TryGetProperty("jsonrpc",out var version) ||
                !String(version,out var protocol) || protocol!="2.0" || !root.TryGetProperty("method",out var method) ||
                !String(method,out var name))return Error(-32600,"Invalid request");
            if(name=="notifications/initialized" && initialized && (Exact(root,"jsonrpc","method") ||
                (Exact(root,"jsonrpc","method","params") && Exact(root.GetProperty("params")))))
            {ready=true;return null;}
            bool listWithoutParams=name=="tools/list" && Exact(root,"jsonrpc","id","method");
            if((!listWithoutParams && !Exact(root,"jsonrpc","id","method","params")) || !root.TryGetProperty("id",out var rpcId) ||
                rpcId.ValueKind is not (JsonValueKind.String or JsonValueKind.Number))return Error(-32600,"Invalid request");
            id=rpcId.Clone();
            var args=listWithoutParams ? JsonSerializer.SerializeToElement(new {}) : root.GetProperty("params");
            if(name=="initialize")
            {
                if(initialized || !Exact(args,"protocolVersion","capabilities","clientInfo") ||
                    !String(args.GetProperty("protocolVersion"),out _) ||
                    args.GetProperty("capabilities").ValueKind!=JsonValueKind.Object ||
                    !Exact(args.GetProperty("clientInfo"),"name","version") ||
                    !String(args.GetProperty("clientInfo").GetProperty("name"),out _) ||
                    !String(args.GetProperty("clientInfo").GetProperty("version"),out _))return Error(-32602,"Invalid initialization");
                initialized=true;
                return Success(new {protocolVersion=Protocol,capabilities=new {tools=new {}},serverInfo=new {name="poe-fixture",version="1.0"}});
            }
            if(!ready)return Error(-32002,"Initialization required");
            if(name=="tools/list")
            {
                if(!Exact(args))return Error(-32602,"Invalid parameters");
                var tools=broker.List(caller).Select(tool=>{
                    var parameter=ReadCatalog.Parameters[tool];
                    return new {name=tool,inputSchema=new {type="object",properties=new Dictionary<string,object>{
                        [parameter]=new {type="string",maxLength=256}},required=new[]{parameter},additionalProperties=false}};
                });
                return Success(new {tools});
            }
            if(name!="tools/call")return Error(-32601,"Method not found");
            if(!Exact(args,"name","arguments") || !String(args.GetProperty("name"),out string toolName))return Error(-32602,"Invalid parameters");
            if(!ReadCatalog.Parameters.TryGetValue(toolName,out var key))
            {
                await broker.Call(caller,operation,new(toolName,"",""));
                return Error(-32602,"Tool unavailable");
            }
            var arguments=args.GetProperty("arguments");
            if(!Exact(arguments,key) || !String(arguments.GetProperty(key),out var value))return Error(-32602,"Invalid arguments");
            var outcome=await broker.Call(caller,operation,new(toolName,key,value));
            if(outcome.Code=="invalid")return Error(-32602,"Invalid arguments");
            return Success(new {isError=outcome.Code!="ok",content=new[]{new {type="text",text=outcome.Code=="ok"?outcome.Text:outcome.Code}}});
        }
        catch(JsonException) {return Error(-32700,"Invalid JSON");}
        catch(InvalidOperationException) {return Error(-32602,"Invalid parameters");}
    }
}
