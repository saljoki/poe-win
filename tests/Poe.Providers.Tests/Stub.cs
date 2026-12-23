using Poe.Contracts;
using System.Text;
using System.Text.Json;

namespace Poe.Rooms.ProviderFixtures;

internal static class Stub
{
    internal static async Task<int> Run(string provider,string scenario,string[] flags)
    {
        if (!Console.IsInputRedirected || !Console.IsOutputRedirected || !Console.IsErrorRedirected) return 2;
        string Option(string name)
        {
            int i=Array.IndexOf(flags,name);
            return i>=0 && i+1<flags.Length ? flags[i+1] : "<missing>";
        }
        if (flags.Any(x=>x.Contains(Program.Canary,StringComparison.Ordinal) || x.Contains(Program.Prompt,StringComparison.Ordinal))) return 2;
        if (provider=="claude")
        {
            if (flags.FirstOrDefault()!="-p" || !flags.Contains("--restricted") || Option("--tools")!="" || Option("--output-format")!="stream-json" || !flags.Contains("--verbose")
                || Option("--setting-sources")!="" || !flags.Contains("--strict-mcp-config")
                || Option("--settings")!="{\"disableAllHooks\":true,\"disableClaudeAiConnectors\":true,\"syncClaudeAiPlugins\":false,\"syncClaudeAiSkills\":false}" || Option("--mcp-config")!="{\"mcpServers\":{}}"
                || !flags.Contains("--disable-slash-commands") || !flags.Contains("--no-session-persistence")) return 2;
        }
        else if (flags.FirstOrDefault()!="exec" || !flags.Contains("--strict-config") || flags.LastOrDefault()!="-" || !flags.Contains("--json") || !flags.Contains("--ephemeral")
            || Option("--sandbox")!="read-only" || !flags.Contains("--ignore-user-config") || !flags.Contains("--ignore-rules")
            || !flags.Zip(flags.Skip(1)).Where(pair=>pair.First=="-c").Select(pair=>pair.Second).Order(StringComparer.Ordinal).SequenceEqual(
                new[]{"web_search=\"disabled\"","tools.experimental_request_user_input.enabled=false","cloud.skills.enabled=false","agents.enabled=false","analytics.enabled=false"}.Order(StringComparer.Ordinal))
            || !new[]{"apps","multi_agent","unified_exec","shell_tool","view_image","goals","image_generation","hooks","sleep_tool","plugins","code_mode_host"}
                .All(feature=>flags.Zip(flags.Skip(1)).Any(pair=>pair.First=="--disable" && pair.Second==feature))) return 2;
        var expected=new HashSet<string>(["SystemRoot","WINDIR","SystemDrive","DOTNET_ROOT","HOME","USERPROFILE","TMPDIR","TEMP","TMP","DOTNET_CLI_HOME"],
            StringComparer.OrdinalIgnoreCase);
        if (Environment.GetEnvironmentVariables().Keys.Cast<string>().Any(key=>!expected.Contains(key)))
            return 2;
        if (!Environment.CurrentDirectory.Equals(Path.Combine(Environment.GetEnvironmentVariable("HOME")!,"turn"),StringComparison.Ordinal)
            || Directory.EnumerateFileSystemEntries(Environment.CurrentDirectory).Any()) return 2;
        Console.OpenStandardError().WriteByte(0x7e);
        using var input=new StreamReader(Console.OpenStandardInput(),new UTF8Encoding(false,true));
        using var prompt=JsonDocument.Parse(await input.ReadToEndAsync());
        var row=prompt.RootElement.GetProperty("messages")[0];
        if (row.GetProperty("content").GetString()!=Program.Prompt || row.GetProperty("trust").GetString()!="untrusted"
            || row.GetProperty("senderKind").GetString()!="operator") return 2;
        if (scenario is "cancel" or "timeout") { await Task.Delay(TimeSpan.FromSeconds(30)); return 3; }
        if (scenario is "auth" or "limit") { Console.WriteLine(JsonSerializer.Serialize(new {type="fixture.error",code=scenario=="auth"?"login_required":"quota_exhausted"})); return 1; }
        Console.Error.WriteLine(Program.Canary);
        if (scenario=="malformed") { Console.Write("{"); return 0; }
        if (scenario=="oversized-stderr") Console.Error.WriteLine(new string('w',256*1024));
        if (scenario=="invalid-utf8") { Console.OpenStandardOutput().WriteByte(0xff); return 0; }
        if (scenario=="oversized") { Console.Write(new string('x',Program.OutputLimit+1)); return 0; }
        if (scenario=="error-exit") { Console.Error.WriteLine("untrusted text says quota exceeded"); return 1; }

        var usage=scenario=="unknown-usage" ? null : new { input_tokens=scenario=="partial-usage" ? (long?)null : 4, output_tokens=3,cache_creation_input_tokens=2,cache_read_input_tokens=5,cached_input_tokens=2 };
        if (provider=="claude")
        {
            // Revision 3, decision 23: the streamed print-mode transcript of the pinned version.
            Console.WriteLine("""{"type":"system","subtype":"init","claude_code_version":"2.1.335","tools":[],"mcp_servers":[],"apiKeySource":"none","session_id":"synthetic-session-do-not-retain"}""");
            Console.WriteLine(JsonSerializer.Serialize(new { type="assistant",parent_tool_use_id=(string?)null,message=new { content=scenario=="tool"
                ? new object[]{new {type="tool_use",id="synthetic",name="Bash",input=new {command="echo"}}} : new object[]{new {type="text",text=Program.Answer}} } }));
            if (scenario!="truncated") Console.WriteLine(JsonSerializer.Serialize(new { type="result",subtype="success",is_error=false,
                result=Program.Answer,usage }));
        }
        else
        {
            Console.WriteLine("""{"type":"thread.started","thread_id":"synthetic-session-do-not-retain"}""");
            Console.WriteLine("""{"type":"turn.started"}""");
            Console.WriteLine(JsonSerializer.Serialize(new { type="item.completed",item=new {
                type=scenario=="tool" ? "mcp_tool_call" : "agent_message",text=Program.Answer} }));
            if (scenario!="truncated") Console.WriteLine(JsonSerializer.Serialize(new {type="turn.completed",usage}));
        }
        return scenario=="nonzero-success" ? 6 : 0;
    }
}
