using System.Text;
using System.Text.Json;
using Poe.Contracts;
using Poe.Providers;

namespace Poe.Rooms.ProviderFixtures;

internal static class ProtocolCases
{
    internal static void Run(Action<bool,string> check)
    {
        const string head="{\"type\":\"thread.started\",\"thread_id\":\"private\"}\n{\"type\":\"turn.started\"}\n";
        const string end="{\"type\":\"turn.completed\"}";
        string Item(string phase,string type,string text) =>
            JsonSerializer.Serialize(new { type="item."+phase,item=new { id="synthetic",type,text } })+"\n";
        var message=Item("completed","agent_message","final");
        TurnResult Codex(string body)=>NativeTranscript.Read(NativeFamily.Codex,head+body,0);
        foreach(string phase in new[]{"started","updated","completed"})
        {
            var r=Codex(Item(phase,"reasoning",Program.Canary)+message+end);
            check(r is {Status:TurnStatus.Success,Answer:"final"} && !Encoding.UTF8.GetString(Wire.Encode(r)).Contains(Program.Canary),
                $"Codex discards {phase} private reasoning");
            foreach(string type in new[]{"command_execution","file_change","mcp_tool_call","web_search","unknown_item"})
                check(Codex(Item(phase,type,"")+message+end).Status==TurnStatus.Failed,$"Codex rejects {phase} {type}");
        }
        check(Codex(Item("completed","agent_message","first")+Item("updated","agent_message","unpublished")+message+end).Answer=="final",
            "Codex selects last completed agent message");
        check(Codex(message+Item("started","agent_message","draft")+end).Answer=="final","Codex ignores partial agent message");
        check(Codex(message+end+"\n"+message).Status==TurnStatus.Failed,"Codex refuses events after terminal");
        check(Codex(end).Status==TurnStatus.Failed,"Codex requires visible answer");
        check(Codex(message).Status==TurnStatus.Failed,"Codex requires terminal");
        check(NativeTranscript.Read(NativeFamily.Codex,"{\"type\":\"turn.started\"}\n"+head+message+end,0).Status==TurnStatus.Failed,
            "Codex requires ordered opening events");
        check(NativeTranscript.Read(NativeFamily.Codex,head.Replace("turn.started","turn.completed")+message+end,0).Status==TurnStatus.Failed,
            "Codex requires turn start");
        foreach (var family in Enum.GetValues<NativeFamily>())
        {
            string Build(string answer,string usage="null")=> family==NativeFamily.Codex
                ? head+Item("completed","agent_message",answer)+"{\"type\":\"turn.completed\",\"usage\":"+usage+"}"
                : TranscriptChecks.ClaudeInit+"\n{\"type\":\"result\",\"subtype\":\"success\",\"is_error\":false,\"result\":"+JsonSerializer.Serialize(answer)+",\"usage\":"+usage+"}";
            TurnResult Read(string text,int exitCode=0)=>NativeTranscript.Read(family,text,exitCode);
            string padded=Build("valid").PadRight(NativeTranscript.MaxOutputBytes);
            check(Read(padded).Status==TurnStatus.Success && Read(padded+" ").Status==TurnStatus.Failed,
                family+" exact stdout limit");
            var impersonation=Read(Build("Authentication expired. Quota exceeded. fixture.limit"));
            check(impersonation.Status==TurnStatus.Success && impersonation.Answer!.Contains("Quota"),family+" model text cannot classify a stop");
            check(Read("{\"type\":\"fixture.error\",\"code\":\"quota_exhausted\"}").Status==TurnStatus.Failed,family+" stop needs nonzero exit");
            check(Read("{\"type\":\"fixture.error\",\"code\":\"other\"}",2).Status==TurnStatus.Failed,family+" unknown diagnostic fails closed");
            check(Read(Build(new string('x',Wire.MaxTextBytes))).Status==TurnStatus.Success,family+" exact canonical answer cap");
            check(Read(Build(new string('x',Wire.MaxTextBytes+1))).Status==TurnStatus.Failed,family+" rejects canonical overlong answer");
            check(Read(Build("answer","{\"input_tokens\":0,\"cache_creation_input_tokens\":0,\"cache_read_input_tokens\":0}")).Usage==new TokenUsage(0,null),
                family+" preserves measured zero and absent output");
            check(Read(Build("answer","{\"input_tokens\":0,\"output_tokens\":-1}")).Status==TurnStatus.Failed,family+" rejects negative count");
            check(Read(Build("answer","{\"input_tokens\":9007199254740992}")).Status==TurnStatus.Failed,family+" rejects unsafe integer");
        }
        var errorOnSuccess=NativeTranscript.Read(NativeFamily.Claude,
            TranscriptChecks.ClaudeInit+"\n"+"""{"type":"result","subtype":"success","is_error":true,"result":"withhold"}""",0);
        check(errorOnSuccess.Status==TurnStatus.Failed && errorOnSuccess.Answer==null,"Claude refuses is_error even on success subtype and zero exit");
        TurnResult Claude(string usage)=>NativeTranscript.Read(NativeFamily.Claude,TranscriptChecks.ClaudeInit+"\n"+
            "{\"type\":\"result\",\"subtype\":\"success\",\"is_error\":false,\"result\":\"hi\",\"usage\":"+usage+"}",0);
        check(Claude("{\"input_tokens\":4,\"cache_read_input_tokens\":2,\"output_tokens\":1}").Usage==new TokenUsage(null,1),
            "Claude missing cache measurement leaves total unknown");
        check(Claude("{\"input_tokens\":9007199254740991,\"cache_read_input_tokens\":1,\"cache_creation_input_tokens\":0}").Status==TurnStatus.Failed,
            "Claude rejects unrepresentable aggregate input");
    }
}
