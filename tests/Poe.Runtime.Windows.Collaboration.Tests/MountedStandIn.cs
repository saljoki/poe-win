using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Poe.Providers;

namespace Poe.Rooms.BoundaryFixture;

// What the pinned clients do with the room tools, as far as the seat needs it: find the one server in the launch, take the
// token from the environment, call one tool and report it in the transcript. Shared by the drill's stand-in client and the
// portable checks. It states the expected launch itself, so it also checks the code that composed it.
internal sealed record MountedStandIn(NativeFamily Family,Uri Url,string Token,string[] Tools)
{
    const string TokenVariable="POE_TOOLS_TOKEN",Prefix="mcp__poe__";

    // Null for any launch other than the seat's own vector with exactly the documented addition at its documented place.
    internal static MountedStandIn? Parse(NativeFamily family,IReadOnlyList<string> args,Func<string,string?> environment)
    {
        if(environment(TokenVariable) is not {Length:43} token || args.Any(a=>a.Contains(token,StringComparison.Ordinal)))return null;
        var seat=NativeInvocation.Arguments(family).ToArray();
        string url;string[] tools;IEnumerable<string> expected;
        try
        {
            if(family==NativeFamily.Claude)
            {
                int value=Array.IndexOf(seat,"--mcp-config")+1,count=args.Count-seat.Length-1;
                if(count<1 || environment("MCP_PROTOCOL_NEGOTIATION")!="legacy")return null;
                url=JsonNode.Parse(args[value])!["mcpServers"]!["poe"]!["url"]!.GetValue<string>();
                tools=args.Skip(value+2).Take(count).Select(t=>t.StartsWith(Prefix,StringComparison.Ordinal)?t[Prefix.Length..]:"").ToArray();
                expected=[..seat[..value],"{\"mcpServers\":{\"poe\":{\"type\":\"http\",\"url\":\""+url+"\",\"headers\":{\"Authorization\":\"Bearer ${POE_TOOLS_TOKEN}\"}}}}",
                    "--allowedTools",..tools.Select(t=>Prefix+t),..seat[(value+1)..]];
            }
            else
            {
                const string server="mcp_servers.poe.";
                string Value(string name)=>args.Single(a=>a.StartsWith(server+name+"=",StringComparison.Ordinal))[(server.Length+name.Length+1)..];
                if(environment("MCP_PROTOCOL_NEGOTIATION")!=null)return null;
                url=JsonSerializer.Deserialize<string>(Value("url"))!;
                tools=JsonSerializer.Deserialize<string[]>(Value("enabled_tools"))!;
                expected=[..seat[..^1],..new[]{"url=\""+url+"\"","bearer_token_env_var=\"POE_TOOLS_TOKEN\"","enabled_tools=["+string.Join(',',tools.Select(t=>"\""+t+"\""))+"]",
                    "required=true","startup_timeout_sec=10","tool_timeout_sec=10"}.SelectMany(v=>new[]{"-c",server+v}),"-"];
            }
        }
        catch(Exception e) when(e is JsonException or InvalidOperationException or NullReferenceException or ArgumentException){return null;}
        return args.SequenceEqual(expected) && Uri.TryCreate(url,UriKind.Absolute,out var address) && address.Host=="127.0.0.1"
            ? new(family,address,token,tools) : null;
    }

    // Connects, lists the tools it was promised and reads one room message.
    internal async Task<string> ReadAsync(Guid message)
    {
        using var client=new HttpClient(new SocketsHttpHandler {UseProxy=false,AllowAutoRedirect=false}){Timeout=TimeSpan.FromSeconds(10)};
        string? session=null;
        async Task<JsonElement> Send(string body,int status=200)
        {
            using var request=new HttpRequestMessage(HttpMethod.Post,Url){Content=new ByteArrayContent(Encoding.UTF8.GetBytes(body))};
            request.Content.Headers.ContentType=new("application/json");
            request.Headers.Accept.ParseAdd("application/json");request.Headers.Accept.ParseAdd("text/event-stream");
            request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",Token);
            if(session!=null){request.Headers.Add("Mcp-Session-Id",session);request.Headers.Add("MCP-Protocol-Version","2025-11-25");}
            using var response=await client.SendAsync(request);
            if((int)response.StatusCode!=status)throw new HttpRequestException("The broker answered "+(int)response.StatusCode,null,response.StatusCode);
            if(session==null && response.Headers.TryGetValues("Mcp-Session-Id",out var ids))session=ids.Single();
            var bytes=await response.Content.ReadAsByteArrayAsync();
            return bytes.Length==0?default:JsonSerializer.Deserialize<JsonElement>(bytes).GetProperty("result");
        }
        await Send("""{"jsonrpc":"2.0","id":0,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"stand-in","version":"1"}}}""");
        await Send("""{"jsonrpc":"2.0","method":"notifications/initialized"}""",202);
        var listed=(await Send("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""")).GetProperty("tools").EnumerateArray().Select(t=>t.GetProperty("name").GetString()!);
        if(!listed.Order(StringComparer.Ordinal).SequenceEqual(Tools))throw new InvalidDataException("The broker offers other tools than the launch");
        var result=await Send("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/call\",\"params\":{\"name\":\"room_message\",\"arguments\":{\"id\":\""+message.ToString("D")+"\"}}}");
        if(result.GetProperty("isError").GetBoolean())throw new InvalidDataException("The broker refused the read");
        return result.GetProperty("content")[0].GetProperty("text").GetString()!;
    }

    // The transcript of a turn that made that one call and answered with what it read.
    internal IEnumerable<string> Transcript(string read)
    {
        static string Line(object value)=>JsonSerializer.Serialize(value);
        if(Family==NativeFamily.Claude)
        {
            var names=Tools.Select(t=>Prefix+t).Prepend("EndConversation").ToArray();
            yield return Line(new {type="system",subtype="init",claude_code_version="2.1.335",tools=names,mcp_servers=new[]{new {name="poe",status="connected"}},apiKeySource="none",model="stand-in",session_id="stand-in"});
            yield return Line(new {type="assistant",parent_tool_use_id=(string?)null,message=new {content=new[]{new {type="tool_use",id="toolu_stand_in",name=Prefix+"room_message",input=new {id="m"}}}}});
            yield return Line(new {type="user",parent_tool_use_id=(string?)null,message=new {role="user",content=new[]{new {type="tool_result",tool_use_id="toolu_stand_in",content=new[]{new {type="text",text=read}}}}}});
            yield return Line(new {type="result",subtype="success",is_error=false,result=read,usage=new {input_tokens=3,cache_creation_input_tokens=0,cache_read_input_tokens=0,output_tokens=2}});
            yield break;
        }
        object Call(string status)=>new {id="item_1",type="mcp_tool_call",server="poe",tool="room_message",arguments=new {id="m"},status};
        yield return Line(new {type="thread.started"});
        yield return Line(new {type="turn.started"});
        yield return Line(new {type="item.started",item=Call("in_progress")});
        yield return Line(new {type="item.completed",item=Call("completed")});
        yield return Line(new {type="item.completed",item=new {type="agent_message",text=read}});
        yield return Line(new {type="turn.completed",usage=new {input_tokens=3,output_tokens=2}});
    }
}
