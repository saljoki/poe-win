using System.Text.Json;
using PoeWin;

static class AntigravityChecks
{
    const string Multiline = "/review \"a file\"\nsecond line 🌙";
    public static void Run(string directory, Action<bool,string> check)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        string executable = Environment.ProcessPath!;
        if (!OperatingSystem.IsWindows())
        {
            // The production child receives no runtime overrides. Use the same filter even on a
            // portable test host whose .NET installation lives outside the system search path.
            var framework = new DirectoryInfo(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory());
            string dotnet = Path.Combine(framework.Parent!.Parent!.Parent!.FullName,"dotnet");
            executable = Path.Combine(directory,"agy-stub");
            static string Quote(string value) => "'" + value.Replace("'", "'\"'\"'") + "'";
            File.WriteAllText(executable,"#!/bin/sh\nexec "+Quote(dotnet)+" "+Quote(Path.Combine(AppContext.BaseDirectory,"PoeWin.Tests.dll"))+" \"$@\"\n");
            File.SetUnixFileMode(executable,UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }
        string Invoke(string prompt,string role="Reviewer") =>
            SubscriptionCli.Invoke(role, executable, prompt, timeout.Token, "antigravity").GetAwaiter().GetResult();
        string? previous = Environment.GetEnvironmentVariable("GEMINI_API_KEY");
        Environment.SetEnvironmentVariable("GEMINI_API_KEY","offline-test-canary");
        try
        {
            foreach (var role in new[]{"Author","Reviewer"})
                check(Invoke(Multiline,role) == "final result 🌙", role + " Antigravity receives one literal Unicode prompt on stdin");
        }
        finally { Environment.SetEnvironmentVariable("GEMINI_API_KEY", previous); }
        foreach (var (prompt, expected) in new[]{("login","auth"),("login-required","auth"),("quota","limit")})
        {
            try { Invoke(prompt); throw new Exception("Provider stop was lost"); }
            catch (ProviderStop stop) { check(stop.Provider=="antigravity" && stop.Status==expected,"Antigravity "+expected+" attributed to selected CLI"); }
        }
        foreach (string prompt in new[]{"tool","wrong-policy","wrong-model","wrong-dir","tool-field","duplicate-key","empty-stream","terminal-only","duplicate","unfinished","error","malformed","bad-exit","oversized"})
        {
            try { Invoke(prompt); throw new Exception("Accepted invalid turn: "+prompt); }
            catch (Exception e) when (e is InvalidDataException or JsonException)
            { check(true,"Rejected Antigravity "+prompt); }
        }
    }

    public static bool Stub(string[] args)
    {
        if (args.FirstOrDefault()!="--input-format") return false;
        if (args is not ["--input-format","stream-json","--output-format","stream-json","--disable-slash-commands",
            "--model","gemini-4-neon-high","--settings",var settings]) throw new Exception("Wrong Antigravity flags");
        var config=JsonSerializer.Deserialize<JsonElement>(settings);
        var deny=config.GetProperty("permissions").GetProperty("deny").EnumerateArray().Select(s=>s.GetString()).ToHashSet();
        if (config.GetProperty("toolPermission").GetString()!="strict" || config.GetProperty("useG1Credits").GetBoolean() ||
            !deny.SetEquals(["command(*)","unsandboxed(*)","read_file(*)","write_file(*)","read_url(*)","execute_url(*)","mcp(*)"]))
            throw new Exception("Missing native subscription restrictions");
        if (Directory.EnumerateFileSystemEntries(Environment.CurrentDirectory).Any()) throw new Exception("CLI working directory not empty");
        foreach (var key in new[]{"GITHUB_TOKEN","GEMINI_API_KEY","GOOGLE_APPLICATION_CREDENTIALS","ANTIGRAVITY_API_KEY"})
            if (Environment.GetEnvironmentVariable(key)!=null) throw new Exception("Inherited a credential override");
        using var frame=JsonDocument.Parse(Console.ReadLine() ?? throw new Exception("Missing user frame"));
        if (Console.ReadLine()!=null || frame.RootElement.GetProperty("event").GetString()!="user") throw new Exception("Expected one prompt and EOF");
        var prompt=frame.RootElement.GetProperty("message").GetProperty("content").GetString();
        if (prompt=="empty-stream") return true;
        if (prompt=="oversized")
        {
            string block = new string('x',64*1024);
            for (int i=0;i<=256;i++) Console.Write(block);
            Console.Out.Flush();
            Thread.Sleep(Timeout.Infinite);
        }
        if (prompt!="terminal-only")
            Emit(new { @event="init", init=new { permission_mode=prompt=="wrong-policy"?"auto":"strict", model=prompt=="wrong-model"?"wrong":"gemini-4-neon-high", cwd=prompt=="wrong-dir"?".":Environment.CurrentDirectory } });
        if (prompt=="tool-field") { Emit(new { @event="step_update", step_update=new {step_type="agent_response",tool_name="run_command"} }); return true; }
        if (prompt=="duplicate-key") { Console.WriteLine("{\"event\":\"step_update\",\"event\":\"result\",\"result\":{\"status\":\"SUCCESS\",\"response\":\"wrong\"}}"); return true; }
        if (prompt=="malformed") { Console.WriteLine("{"); return true; }
        Emit(new { @event="step_update", step_update=new { step_type=prompt=="tool"?"tool":"agent_response",text_delta="intermediate" } });
        if (prompt=="unfinished") return true;
        if (prompt is "error" or "quota" or "login" or "login-required")
        {
            Emit(new { @event="result",result=new { status="ERROR",error=prompt switch { "quota"=>"RESOURCE_EXHAUSTED","login"=>"UNAUTHENTICATED","login-required"=>"authentication required",_=>"failed" } } });
            return true;
        }
        string response="final result 🌙";
        if (prompt!=null && (prompt.StartsWith("Independently review",StringComparison.Ordinal) || prompt.StartsWith("Implement the ready spec",StringComparison.Ordinal)))
        {
            OvernightChecks.DeniedCredential();
            response=prompt.StartsWith("Implement",StringComparison.Ordinal) ? "[{\"path\":\"src/result.txt\",\"content\":\"new\"}]" : "{\"verdict\":\"approve\",\"reason\":\"fixture review\"}";
        }
        else if (prompt is not (Multiline or "wrong-policy" or "wrong-model" or "wrong-dir" or "terminal-only" or "duplicate" or "tool" or "bad-exit"))
            throw new Exception("Unexpected prompt");
        var result=new { @event="result",result=new { status="SUCCESS",response } };
        Emit(result);
        if (prompt=="duplicate") Emit(result);
        if (prompt=="bad-exit") Environment.ExitCode=1;
        return true;
    }
    static void Emit<T>(T value) => Console.WriteLine(JsonSerializer.Serialize(value));
}
