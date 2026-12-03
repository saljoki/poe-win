using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Poe.Rooms.ProviderFixtures;

internal static class Program
{
    internal const string Prompt = "Room fixture: quote \"two\"\nsecond line 🌙";
    internal const string Answer = "Two independent checks agree.";
    internal const string Canary = "C04-synthetic-secret-not-a-credential";
    internal const int OutputLimit = 128 * 1024;
    static readonly UTF8Encoding Utf8 = new(false, true);

    // This executable is the only child these tests can start.
    static async Task<int> Main(string[] args)
    {
        if (args is ["--fixture", "claude" or "codex", var childScenario, .. var flags]) return await Stub.Run(args[1],childScenario,flags);
        if (args.Length != 0) return 2;
        foreach (string provider in new[]{"claude","codex"})
        {
            foreach (var (scenario, expected) in new (string, string)[]{
                ("success","success"),("unknown-usage","success"),("partial-usage","success"),("malformed","failed"),
                ("oversized","failed"),("oversized-stderr","failed"),("invalid-utf8","failed"),("truncated","failed"),("auth","authRequired"),
                ("limit","usageLimited"),("error-exit","failed"),("nonzero-success","failed"),
                ("tool","failed"),("cancel","cancelled"),("timeout","timedOut")})
            {
                var result=await Exercise(provider,scenario);
                Check(result.Started && result.Status==expected && result.Text==(expected=="success" ? Answer : null),
                    provider+" "+scenario+" => "+expected);
                if (expected=="success") Check(scenario switch {
                    "success" => result.InputTokens==4 && result.OutputTokens==3,
                    "partial-usage" => result.InputTokens==null && result.OutputTokens==3,
                    _ => result.InputTokens==null && result.OutputTokens==null
                },provider+" "+scenario+" observed usage");
                if (JsonSerializer.Serialize(result).Contains(Canary,StringComparison.Ordinal)) throw new Exception("Diagnostic canary escaped");
            }
            foreach (var gate in new[]{"disabled","unverified","toolsRequested","sessionResume","paidFallback"})
            {
                var refused=await Exercise(provider,"success",gate);
                Check(!refused.Started && refused.Status=="denied",provider+" refuses "+gate+" before child creation");
            }
        }
        return 0;
    }

    static void Check(bool passed,string message)
    {
        if (!passed) throw new Exception(message);
        Console.WriteLine("PASS "+message);
    }

    internal sealed record Observation(string Status,bool Started,string? Text=null,long? InputTokens=null,long? OutputTokens=null);

    // Acceptance harness, independent of the unmerged contracts. There is no
    // argv slot for an executable, account, endpoint, token or repository path.
    static async Task<Observation> Exercise(string provider,string scenario,string gate="permittedFixture")
    {
        if (gate!="permittedFixture") return new("denied",false);
        string home=Directory.CreateTempSubdirectory("Poe-room-provider-").FullName;
        try
        {
            var exe=Environment.ProcessPath ?? throw new Exception("No fixture image");
            string work=Directory.CreateDirectory(Path.Combine(home,"turn")).FullName;
            var info=new ProcessStartInfo(exe) { WorkingDirectory=work,UseShellExecute=false,CreateNoWindow=true,
                RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,StandardInputEncoding=Utf8 };
            // Deliberate input to the fixture environment filter. It never reaches the child.
            info.Environment["POE_FIXTURE_SECRET"]=Canary;
            info.Environment["OPENAI_API_KEY"]=Canary;
            info.Environment["ANTHROPIC_API_KEY"]=Canary;
            foreach (string key in info.Environment.Keys.ToArray())
                if (!new[]{"SystemRoot","WINDIR","SystemDrive","DOTNET_ROOT"}.Contains(key,StringComparer.OrdinalIgnoreCase)) info.Environment.Remove(key);
            foreach (var key in new[]{"HOME","USERPROFILE","TMPDIR","TEMP","TMP","DOTNET_CLI_HOME"}) info.Environment[key]=home;
            // The SDK may be installed in a user-local directory. Pin the child
            // to the framework already executing this trusted fixture.
            var runtime = new DirectoryInfo(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory());
            info.Environment["DOTNET_ROOT"] = runtime.Parent!.Parent!.Parent!.FullName;
            if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet",StringComparison.OrdinalIgnoreCase))
                info.ArgumentList.Add(typeof(Program).Assembly.Location);
            foreach (var arg in new[]{"--fixture",provider,scenario}) info.ArgumentList.Add(arg);
            string[] nativeArgs=provider=="claude"
                ? ["-p","--tools","","--setting-sources","","--settings","{\"disableAllHooks\":true}","--strict-mcp-config",
                   "--mcp-config","{\"mcpServers\":{}}","--disable-slash-commands","--no-session-persistence","--output-format","json"]
                : ["exec","--json","--ephemeral","--skip-git-repo-check","--sandbox","read-only","--ignore-user-config","--ignore-rules",
                   "--disable","apps","--disable","multi_agent","--disable","unified_exec","--disable","shell_tool","-c","web_search=\"disabled\"","-"];
            foreach (var arg in nativeArgs) info.ArgumentList.Add(arg);
            using var process=Process.Start(info) ?? throw new Exception("Fixture did not start");
            using var safety=new CancellationTokenSource(TimeSpan.FromSeconds(20));
            using var caller=new CancellationTokenSource();
            using var deadline=new CancellationTokenSource();
            using var stop=CancellationTokenSource.CreateLinkedTokenSource(safety.Token,caller.Token,deadline.Token);
            using var onStop=stop.Token.Register(() => { try { if (!process.HasExited) process.Kill(true); } catch (InvalidOperationException) {} });
            try
            {
                // Fixture-only readiness byte, outside the simulated vendor protocol.
                byte[] ready=new byte[1];
                await process.StandardError.BaseStream.ReadExactlyAsync(ready,safety.Token);
                if (ready[0] != 0x7e) throw new Exception("Fixture failed to initialize");
                var stdout=ReadCapped(process.StandardOutput.BaseStream,OutputLimit,stop.Token);
                var stderr=ReadCapped(process.StandardError.BaseStream,4096,stop.Token);
                await process.StandardInput.WriteAsync(Prompt);
                process.StandardInput.Close();
                if (scenario=="cancel") caller.Cancel();
                if (scenario=="timeout") deadline.CancelAfter(100);
                await process.WaitForExitAsync(stop.Token);
                var streams=await Task.WhenAll(stdout,stderr);
                stop.Token.ThrowIfCancellationRequested();
                if (streams[0]==null || streams[1]==null) return new("failed",true);
                if (process.ExitCode!=0)
                {
                    // Fixed fake machine diagnostics. Unknown free text carries no authority.
                    string code=streams[1]!.Trim();
                    return new(code switch {"fixture.auth"=>"authRequired","fixture.limit"=>"usageLimited",_=>"failed"},true);
                }
                return Transcript.Read(provider,streams[0]!);
            }
            catch (Exception) when (caller.IsCancellationRequested || deadline.IsCancellationRequested)
            { return new(caller.IsCancellationRequested ? "cancelled" : "timedOut",true); }
            finally
            {
                if (!process.HasExited) process.Kill(true);
                using var reap=new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await process.WaitForExitAsync(reap.Token);
            }
        }
        finally { Directory.Delete(home,true); }
    }

    static async Task<string?> ReadCapped(Stream stream,int limit,CancellationToken cancel)
    {
        byte[] buffer=new byte[4096];
        using var kept=new MemoryStream();
        bool overflow=false;
        int count;
        while ((count=await stream.ReadAsync(buffer,cancel))!=0)
        {
            if (kept.Length+count>limit) overflow=true;
            if (!overflow) kept.Write(buffer,0,count);
        }
        if (overflow) return null;
        try { return Utf8.GetString(kept.ToArray()); }
        catch (DecoderFallbackException) { return null; }
    }
}
