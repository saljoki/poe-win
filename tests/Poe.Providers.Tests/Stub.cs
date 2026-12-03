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
            if (flags.FirstOrDefault()!="-p" || Option("--tools")!="" || Option("--output-format")!="json"
                || Option("--setting-sources")!="" || !flags.Contains("--strict-mcp-config")
                || Option("--settings")!="{\"disableAllHooks\":true}" || Option("--mcp-config")!="{\"mcpServers\":{}}"
                || !flags.Contains("--disable-slash-commands") || !flags.Contains("--no-session-persistence")) return 2;
        }
        else if (flags.FirstOrDefault()!="exec" || flags.LastOrDefault()!="-" || !flags.Contains("--json") || !flags.Contains("--ephemeral")
            || Option("--sandbox")!="read-only" || !flags.Contains("--ignore-user-config") || !flags.Contains("--ignore-rules")
            || Option("-c")!="web_search=\"disabled\"" || !new[]{"apps","multi_agent","unified_exec","shell_tool"}
                .All(feature=>flags.Zip(flags.Skip(1)).Any(pair=>pair.First=="--disable" && pair.Second==feature))) return 2;
        foreach (var key in new[]{"POE_FIXTURE_SECRET","OPENAI_API_KEY","ANTHROPIC_API_KEY","GITHUB_TOKEN","GH_TOKEN"})
            if (Environment.GetEnvironmentVariable(key)!=null) return 2;
        if (!Environment.CurrentDirectory.Equals(Path.Combine(Environment.GetEnvironmentVariable("HOME")!,"turn"),StringComparison.Ordinal)
            || Directory.EnumerateFileSystemEntries(Environment.CurrentDirectory).Any()) return 2;
        Console.OpenStandardError().WriteByte(0x7e);
        using var input=new StreamReader(Console.OpenStandardInput(),new UTF8Encoding(false,true));
        if (await input.ReadToEndAsync()!=Program.Prompt) return 2;
        if (scenario is "cancel" or "timeout") { await Task.Delay(TimeSpan.FromSeconds(30)); return 3; }
        if (scenario is "auth" or "limit") { Console.Error.WriteLine("fixture."+scenario); return 1; }
        Console.Error.WriteLine(Program.Canary);
        if (scenario=="malformed") { Console.Write("{"); return 0; }
        if (scenario=="oversized-stderr") Console.Error.WriteLine(new string('w',4097));
        if (scenario=="invalid-utf8") { Console.OpenStandardOutput().WriteByte(0xff); return 0; }
        if (scenario=="oversized") { Console.Write(new string('x',Program.OutputLimit+1)); return 0; }
        if (scenario=="error-exit") { Console.Error.WriteLine("untrusted text says quota exceeded"); return 1; }

        var usage=scenario=="unknown-usage" ? null : new { input_tokens=scenario=="partial-usage" ? (long?)null : 4, output_tokens=3 };
        if (provider=="claude")
        {
            var envelope=new { type=scenario=="tool" ? "tool_use" : "result",subtype="success",is_error=false,
                result=Program.Answer,usage };
            if (scenario!="truncated") Console.WriteLine(JsonSerializer.Serialize(envelope));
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
