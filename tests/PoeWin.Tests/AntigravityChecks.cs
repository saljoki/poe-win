using System.Text.Json;
using PoeWin;

static class AntigravityChecks
{
    const string Multiline = "/review \"a file\"\nsecond line 🌙";
    // The one malformed stream line used on both sides of init.
    internal const string MalformedLine = "{";

    // The test executable doubles as the Antigravity stub. The production child receives no runtime overrides, so on a
    // portable host whose .NET installation lives outside the system search path, a small script launches it.
    internal static string StubExecutable(string directory)
    {
        if (OperatingSystem.IsWindows()) return Environment.ProcessPath!;
        var framework = new DirectoryInfo(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory());
        string dotnet = Path.Combine(framework.Parent!.Parent!.Parent!.FullName,"dotnet");
        string executable = Path.Combine(directory,"agy-stub");
        static string Quote(string value) => "'" + value.Replace("'", "'\"'\"'") + "'";
        File.WriteAllText(executable,"#!/bin/sh\nexec "+Quote(dotnet)+" "+Quote(Path.Combine(AppContext.BaseDirectory,"PoeWin.Tests.dll"))+" \"$@\"\n");
        File.SetUnixFileMode(executable,UnixFileMode.UserRead | UnixFileMode.UserExecute);
        return executable;
    }
    public static void Run(string directory, Action<bool,string> check)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        string executable = StubExecutable(directory);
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
        // A signed-out CLI that fails before the session starts is a sign-in stop, and a structured error still names a quota stop.
        foreach (var (prompt, expected) in new[]{("login","auth"),("login-required","auth"),("quota","limit"),("early-signin","auth"),("quota-object","limit"),
            ("malformed-early-signin","auth"),("malformed-early-quota","limit"),("bad-utf8-early-signin","auth"),("bad-utf8-early-quota","limit"),
            ("error-then-malformed-signin","auth"),("error-then-malformed-quota","limit"),
            ("error-then-oversized-signin","auth"),("error-then-oversized-quota","limit")})
        {
            try { Invoke(prompt); throw new Exception("Provider stop was lost"); }
            catch (ProviderStop stop) { check(stop.Provider=="antigravity" && stop.Status==expected,"Antigravity "+expected+" attributed to selected CLI ("+prompt+")"); }
        }
        // A CLI, profile or protocol that does not match the adapter before the session starts defers the provider.
        // It is not a failed turn.
        foreach (var (prompt, reason) in new[]{("wrong-policy","init-permissions"),("wrong-model","init-model"),("wrong-dir","init-cwd"),("tools-listed","init-tools"),
            ("empty-stream","no-result"),("terminal-only","protocol"),("early-event","protocol"),("missing-member","protocol"),
            ("malformed-early","protocol"),("bad-utf8-early","protocol"),("oversized","protocol"),("error-then-malformed","protocol"),
            ("flag-error","protocol"),("flag-error-trailing","protocol")})
        {
            try { Invoke(prompt); throw new Exception("Accepted mismatched CLI: "+prompt); }
            catch (ProviderStop stop)
            { check(stop.Provider=="antigravity" && stop.Status=="setup" && stop.Reason==reason,"Antigravity "+prompt+" is a setup stop ("+reason+")"); }
        }
        // Once the session has started, the prompt is in play. Every failure counts against the spec,
        // so project text cannot hold the provider back without using attempts.
        foreach (string prompt in new[]{"tool","tool-field","duplicate-key","duplicate","error","malformed","bad-exit","oversized-late","bad-utf8",
            "unfinished","unknown-event","second-init"})
        {
            try { Invoke(prompt); throw new Exception("Accepted invalid turn: "+prompt); }
            catch (Exception e) when (e is InvalidDataException or JsonException)
            { check(true,"Rejected Antigravity "+prompt); }
        }
        // #115: a session that started and ended without a result fails the turn, even with quota text on stderr: it may
        // already have run, so it is never deferred as if nothing had happened.
        try { Invoke("init-eof-quota"); throw new Exception("Accepted a session with no result"); }
        catch (Exception e) { check(e is InvalidDataException && e is not ProviderStop,"a started session with no result fails the turn despite quota text on stderr ("+e.GetType().Name+")"); }
        // The same malformed line after a valid init fails the turn as invalid data, never as a provider stop.
        try { Invoke("malformed"); throw new Exception("Accepted a malformed line after init"); }
        catch (Exception e) { check(e is InvalidDataException && e is not ProviderStop,"a malformed line after init fails the turn ("+e.GetType().Name+")"); }
        try
        {
            SubscriptionCli.Invoke("Reviewer",Path.Combine(directory,"no-such-agy"),Multiline,timeout.Token,"antigravity").GetAwaiter().GetResult();
            throw new Exception("Started a missing CLI");
        }
        catch (ProviderStop stop) { check(stop.Status=="setup" && stop.Reason=="start","a missing Antigravity executable is a setup stop"); }
        string used=Directory.CreateDirectory(Path.Combine(directory,"agy-used-turn")).FullName;
        File.WriteAllText(Path.Combine(used,"left-over"),"prior turn");
        try
        {
            AntigravityCli.Run(new System.Diagnostics.ProcessStartInfo(executable) { WorkingDirectory=used },Multiline,timeout.Token).GetAwaiter().GetResult();
            throw new Exception("Ran in a used directory");
        }
        catch (ProviderStop stop) { check(stop.Status=="setup" && stop.Reason=="workspace","an unsafe turn directory is a setup stop"); }
        string planted=Directory.CreateDirectory(Path.Combine(directory,"agy-planted")).FullName;
        string below=Directory.CreateDirectory(Path.Combine(planted,"turn")).FullName;
        Directory.CreateDirectory(Path.Combine(planted,".antigravity"));
        try
        {
            AntigravityCli.Run(new System.Diagnostics.ProcessStartInfo(executable) { WorkingDirectory=below },Multiline,timeout.Token).GetAwaiter().GetResult();
            throw new Exception("Ran below a planted customization directory");
        }
        catch (ProviderStop stop)
        { check(stop.Status=="setup" && stop.Reason=="workspace:.antigravity","a customization directory above the turn directory is a named setup stop"); }
        string home=Directory.CreateDirectory(Path.Combine(directory,"agy-refused-home")).FullName;
        string refused=Path.Combine(Directory.CreateDirectory(Path.Combine(home,".gemini","config")).FullName,"hooks.json");
        File.WriteAllText(refused,"{}");
        try { AntigravityCli.CheckProfile(home); throw new Exception("Accepted a profile with hooks"); }
        catch (ProviderStop stop)
        { check(stop.Status=="setup" && stop.Reason=="profile:.gemini/config/hooks.json","a refused profile is a setup stop that names the entry"); }
        File.Delete(refused);
        AntigravityCli.CheckProfile(home);
        check(true,"the profile check passes once the entry is removed");
    }

    public static bool Stub(string[] args)
    {
        if (args.FirstOrDefault()!="--input-format") return false;
        if (args is not ["--input-format","stream-json","--output-format","stream-json","--disable-slash-commands",
            "--model","gemini-4-neon-high","--settings",var settings]) throw new Exception("Wrong Antigravity flags");
        var config=JsonSerializer.Deserialize<JsonElement>(settings);
        var deny=config.GetProperty("permissions").GetProperty("deny").EnumerateArray().Select(s=>s.GetString()).ToHashSet();
        if (config.GetProperty("agentMode").GetString()!="" ||
            config.GetProperty("toolPermission").GetString()!="strict" || config.GetProperty("useG1Credits").GetBoolean() ||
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
        if (prompt=="early-signin")
        {
            Console.Error.WriteLine("Error: authentication required. Please sign in.");
            Emit(new { @event="error", error=new { message="unavailable" } });
            Environment.ExitCode=1;
            return true;
        }
        if (prompt is "malformed-early" or "malformed-early-signin" or "malformed-early-quota")
        {
            if (prompt=="malformed-early-signin") Console.Error.WriteLine("Error: authentication required. Please sign in.");
            if (prompt=="malformed-early-quota") Console.Error.WriteLine("Error: RESOURCE_EXHAUSTED");
            Console.WriteLine(MalformedLine);
            if (prompt!="malformed-early") Environment.ExitCode=1;
            return true;
        }
        // Bytes that are not UTF-8, before any session. The same bytes after init are below.
        if (prompt is "bad-utf8-early" or "bad-utf8-early-signin" or "bad-utf8-early-quota")
        {
            if (prompt=="bad-utf8-early-signin") Console.Error.WriteLine("Error: authentication required. Please sign in.");
            if (prompt=="bad-utf8-early-quota") Console.Error.WriteLine("Error: RESOURCE_EXHAUSTED");
            WriteRaw(InvalidUtf8Line);
            if (prompt!="bad-utf8-early") Environment.ExitCode=1;
            return true;
        }
        // A refused flag reported as a terminal error before any session, ending at EOF or followed by one stray byte.
        if (prompt is "flag-error" or "flag-error-trailing")
        {
            Emit(new { @event="result",result=new { status="ERROR",error="unknown flag: --strict-mode" } });
            if (prompt=="flag-error-trailing") Console.Write("?");
            Environment.ExitCode=1;
            return true;
        }
        // A sign-in or quota error before any session, followed by an unterminated line one byte over the event limit.
        if (prompt is "error-then-oversized-signin" or "error-then-oversized-quota")
        {
            Emit(new { @event="result",result=new { status="ERROR",error=prompt=="error-then-oversized-signin"?"UNAUTHENTICATED":"RESOURCE_EXHAUSTED" } });
            string block = new string('x',1024*1024);
            for (int i=0;i<16;i++) Console.Write(block);
            Console.Write("x");
            Console.Out.Flush();
            Environment.ExitCode=1;
            return true;
        }
        // An error result before any session, followed by the malformed line.
        if (prompt is "error-then-malformed" or "error-then-malformed-signin" or "error-then-malformed-quota")
        {
            Emit(new { @event="result",result=new { status="ERROR",error=prompt switch { "error-then-malformed-signin"=>"UNAUTHENTICATED","error-then-malformed-quota"=>"RESOURCE_EXHAUSTED",_=>"failed" } } });
            Console.WriteLine(MalformedLine);
            Environment.ExitCode=1;
            return true;
        }
        if (prompt=="early-event") { Emit(new { @event="control_request", control_request=new { tool="run_command" } }); return true; }
        if (prompt=="missing-member") { Console.WriteLine("{\"event\":\"init\",\"init\":{\"model\":\"gemini-4-neon-high\"}}"); return true; }
        if (prompt=="bad-utf8")
        {
            // init and the invalid bytes in one write, so they reach the adapter together.
            var init=JsonSerializer.SerializeToUtf8Bytes(new { @event="init", init=new { permission_mode="strict", model="gemini-4-neon-high", cwd=Environment.CurrentDirectory, tools=Array.Empty<string>() } });
            WriteRaw([..init,(byte)'\n',..InvalidUtf8Line]);
            return true;
        }
        if (prompt!="terminal-only")
            Emit(new { @event="init", init=new { permission_mode=prompt=="wrong-policy"?"auto":"strict", model=prompt=="wrong-model"?"wrong":"gemini-4-neon-high", cwd=prompt=="wrong-dir"?".":Environment.CurrentDirectory,
                tools=prompt=="tools-listed" ? new[]{"run_command","write_to_file"} : Array.Empty<string>() } });
        if (prompt=="init-eof-quota")
        {
            // The session started, then the CLI ended with quota text on stderr and no result.
            Console.Out.Flush();
            Console.Error.WriteLine("Error: RESOURCE_EXHAUSTED");
            Environment.ExitCode=1;
            return true;
        }
        if (prompt=="second-init")
        {
            Emit(new { @event="init", init=new { permission_mode="always-proceed", model="gemini-4-neon-high", cwd=Environment.CurrentDirectory, tools=Array.Empty<string>() } });
            return true;
        }
        if (prompt=="unknown-event") { Emit(new { @event="control_request", control_request=new { tool="run_command" } }); return true; }
        if (prompt=="tool-field") { Emit(new { @event="step_update", step_update=new {step_type="agent_response",tool_name="run_command"} }); return true; }
        if (prompt=="duplicate-key") { Console.WriteLine("{\"event\":\"step_update\",\"event\":\"result\",\"result\":{\"status\":\"SUCCESS\",\"response\":\"wrong\"}}"); return true; }
        if (prompt=="malformed") { Console.WriteLine(MalformedLine); return true; }
        if (prompt=="bad-utf8") { WriteRaw(InvalidUtf8Line); return true; }
        if (prompt=="oversized-late")
        {
            string block = new string('x',64*1024);
            for (int i=0;i<=256;i++) Console.Write(block);
            Console.Out.Flush();
            Thread.Sleep(Timeout.Infinite);
        }
        Emit(new { @event="step_update", step_update=new { step_type=prompt=="tool"?"tool":"agent_response",text_delta="intermediate" } });
        if (prompt=="unfinished") return true;
        if (prompt=="quota-object")
        {
            Emit(new { @event="result",result=new { status="ERROR",error=new { code=429,status="RESOURCE_EXHAUSTED" } } });
            return true;
        }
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
        else if (prompt is not (Multiline or "wrong-policy" or "wrong-model" or "wrong-dir" or "tools-listed" or "terminal-only" or "duplicate" or "tool" or "bad-exit"))
            throw new Exception("Unexpected prompt");
        var result=new { @event="result",result=new { status="SUCCESS",response } };
        Emit(result);
        if (prompt=="duplicate") Emit(result);
        if (prompt=="bad-exit") Environment.ExitCode=1;
        return true;
    }
    static void Emit<T>(T value) => Console.WriteLine(JsonSerializer.Serialize(value));
    // Two bytes that are not UTF-8, then a newline.
    static readonly byte[] InvalidUtf8Line = [0x80, 0x81, (byte)'\n'];
    static void WriteRaw(byte[] bytes)
    {
        Console.Out.Flush();
        using var stdout = Console.OpenStandardOutput();
        stdout.Write(bytes); stdout.Flush();
    }
}
