using System.Text;
using System.Text.Json.Nodes;

namespace Poe.Rooms.BoundaryFixture;

// One turn of Grok (ACP on standard input and output) and of Antigravity (stream-json), as far as a seat needs it. Shared by the
// drill's stand-in client, the portable checks and the integration checks' three-provider room. It states the launch it expects
// itself, so it also checks the code that composed it.
internal static class ContainedStandIn
{
    internal const string Answer="synthetic seat response";
    // What the turn's role label asks of the stand-in. hold waits and confirms a stop where the protocol has one. The deaf ones
    // ignore it. orphan answers and exits, and leaves a child that still holds its pipes.
    internal const string Complete="fixture-complete",Orphan="fixture-orphan",Hold="fixture-hold",Deaf="fixture-deaf",Tool="fixture-tool",DeafTool="fixture-deaf-tool";
    static readonly string[] Shared=["APPDATA","HOME","LOCALAPPDATA","SystemRoot","TEMP","TMP","USERPROFILE","WINDIR"];

    // Null for any launch other than exactly the documented one. names are the variables the client can see.
    internal static string? Client(IReadOnlyList<string> args,Func<string,string?> environment,IEnumerable<string> names)
    {
        bool Only(params string[] more)=>names.Order(StringComparer.OrdinalIgnoreCase)
            .SequenceEqual(Shared.Concat(more).Order(StringComparer.OrdinalIgnoreCase),StringComparer.OrdinalIgnoreCase);
        if(args.SequenceEqual(["--no-auto-update","agent","stdio"]))
            return Only("GROK_DISABLE_AUTOUPDATER") && environment("GROK_DISABLE_AUTOUPDATER")=="1" ? "Grok" : null;
        if(args.Count==9 && args.Take(6).SequenceEqual(["--input-format","stream-json","--output-format","stream-json","--disable-slash-commands","--model"]) &&
            args[7]=="--settings" && JsonNode.Parse(args[8]) is JsonObject settings && (string?)settings["toolPermission"]=="strict" &&
            (bool?)settings["useG1Credits"]==false && (bool?)settings["allowNonWorkspaceAccess"]==false)
            return Only() ? "Antigravity" : null;
        return null;
    }

    static string Role(string? prompt)=>(string?)JsonNode.Parse(prompt!)!["role"]??throw new InvalidDataException("No role in the prompt");
    static async Task Say(Stream output,JsonObject message)
    {
        await output.WriteAsync(Encoding.UTF8.GetBytes(message.ToJsonString()+"\n"));
        await output.FlushAsync();
    }

    // prompted runs once the prompt has arrived and before anything answers it. read gets the whole text that arrived.
    internal static async Task<int> GrokAsync(Stream input,Stream output,string cwd,Func<string,Task> prompted,string answer=Answer,Action<string>? read=null)
    {
        using var reader=new StreamReader(input,new UTF8Encoding(false,true),false,4096,leaveOpen:true);
        Task Reply(JsonNode? id,JsonObject result)=>Say(output,new(){["jsonrpc"]="2.0",["id"]=id!.DeepClone(),["result"]=result});
        Task Update(JsonObject update)=>Say(output,new(){["jsonrpc"]="2.0",["method"]="session/update",
            ["params"]=new JsonObject{["sessionId"]="stand-in",["update"]=update}});
        static JsonObject Model(string value)=>new(){["configOptions"]=new JsonArray(new JsonObject{["id"]="model",["currentValue"]=value})};
        JsonNode? waiting=null;
        string? role=null;
        while(await reader.ReadLineAsync() is {} line)
        {
            var message=JsonNode.Parse(line)!;
            var given=message["params"]!;
            switch((string?)message["method"])
            {
                case "initialize":
                    var offered=given["clientCapabilities"]!;
                    if((bool)offered["terminal"]! || (bool)offered["fs"]!["readTextFile"]! || (bool)offered["fs"]!["writeTextFile"]!)return 61;
                    await Reply(message["id"],new(){["protocolVersion"]=1});
                    break;
                case "session/new":
                    if((string?)given["cwd"]!=cwd || given["mcpServers"]!.AsArray().Count!=0)return 62;
                    var created=Model("another-model");created["sessionId"]="stand-in";
                    await Reply(message["id"],created);
                    break;
                case "session/set_config_option":
                    await Reply(message["id"],Model((string)given["value"]!["value"]!));
                    break;
                case "session/prompt":
                    string? asked=(string?)given["prompt"]![0]!["text"];
                    role=Role(asked);
                    read?.Invoke(asked!);
                    await prompted(role);
                    waiting=message["id"];
                    if(role is Tool or DeafTool)await Update(new(){["sessionUpdate"]="tool_call",["toolCallId"]="1"});
                    if(role is not (Complete or Orphan))break;
                    await Update(new(){["sessionUpdate"]="agent_message_chunk",["content"]=new JsonObject{["type"]="text",["text"]=answer}});
                    await Reply(waiting,new(){["stopReason"]="end_turn"});
                    break;
                case "session/cancel":
                    if(role is not (Deaf or DeafTool))await Reply(waiting,new(){["stopReason"]="cancelled"});
                    break;
                default: return 63;
            }
        }
        return 0;
    }

    internal static async Task<int> AntigravityAsync(Stream input,Stream output,string cwd,string model,Func<string,Task> prompted,Func<Task> hold,string answer=Answer,
        Action<string>? read=null)
    {
        using var reader=new StreamReader(input,new UTF8Encoding(false,true),false,4096,leaveOpen:true);
        var turn=JsonNode.Parse(await reader.ReadLineAsync()??throw new InvalidDataException("No turn"))!;
        // Exactly one turn: the input ends after it.
        if((string?)turn["event"]!="user" || await reader.ReadToEndAsync()!="")return 61;
        string? asked=(string?)turn["message"]!["content"];
        string role=Role(asked);
        read?.Invoke(asked!);
        await prompted(role);
        await Say(output,new(){["event"]="init",["init"]=new JsonObject{["cwd"]=cwd,["tools"]=new JsonArray(),["permission_mode"]="strict",["model"]=model}});
        var step=new JsonObject{["step_type"]="agent_response"};
        if(role==Tool)step["tool_name"]="run_command";
        await Say(output,new(){["event"]="step_update",["step_update"]=step});
        if(role is not (Complete or Orphan)){await hold();return 11;}
        await Say(output,new(){["event"]="result",["result"]=new JsonObject{["status"]="SUCCESS",["response"]=answer}});
        return 0;
    }
}
