using System.Diagnostics;
using System.Text;

namespace PoeWin;

public static class SubscriptionCli
{
    const int Limit=8*1024*1024;
    public static async Task<string> Invoke(string role,string executable,string prompt,CancellationToken cancel,string? provider=null)
    {
        string cwd=Directory.CreateTempSubdirectory("PoeWin-agent-").FullName;
        try
        {
            string output=Path.Combine(cwd,"last.json");
            var start=new ProcessStartInfo(executable) { WorkingDirectory=cwd,UseShellExecute=false,
                RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,StandardInputEncoding=new UTF8Encoding(false) };
            provider=AgentRole.ProviderFor(role,provider);
            if (provider=="antigravity") return await AntigravityCli.Run(start,prompt,cancel);
            string[] args=role=="Author" ? CodexAuthorArguments(output) :
                ["-p","--tools","","--setting-sources","","--settings","{\"disableAllHooks\":true}","--strict-mcp-config","--mcp-config","{\"mcpServers\":{}}","--disable-slash-commands","--no-session-persistence","--output-format","text"];
            foreach (var arg in args) start.ArgumentList.Add(arg);
            // CODEX_HOME would move Codex's home, and with it the .env that the author guard checks, out of the role
            // account's profile; OPENAI_BASE_URL would redirect its requests (#72).
            foreach (string key in new[]{"GITHUB_TOKEN","GH_TOKEN","OPENAI_API_KEY","ANTHROPIC_API_KEY","ANTHROPIC_AUTH_TOKEN","CODEX_HOME","OPENAI_BASE_URL"})
                start.Environment.Remove(key);
            using var proc=Process.Start(start) ?? throw new IOException("Agent did not start");
            try
            {
                var stderr=ReadTail(proc.StandardError,cancel);
                var stdout=ReadBounded(proc.StandardOutput,cancel);
                await proc.StandardInput.WriteAsync(prompt.AsMemory(),cancel);
                proc.StandardInput.Close();
                await Task.WhenAll(stdout,stderr,proc.WaitForExitAsync(cancel));
                if (proc.ExitCode!=0)
                {
                    string status=ProviderStop.Classify(await stderr+"\n"+await stdout);
                    if (status!="fail") throw new ProviderStop(provider,status);
                    throw new InvalidOperationException("Native agent returned failure");
                }
                if (role=="Reviewer") return await stdout;
                using var last=File.OpenText(output);
                return await ReadBounded(last,cancel);
            }
            finally { if (!proc.HasExited) proc.Kill(true); }
        }
        finally { await RemoveTurnDirectory(cwd); }
    }

    // #72: the overnight author's tool-free turn, audited against Codex rust-v0.174.0 (2d42293d1d32079068f1e4ed8aa70fdbf146ec01,
    // npm @openai/codex@0.174.0-win32-x64). The evidence for each switch is in docs/collaboration/providers.md. It is a separate
    // list from the Rooms seat vector in NativeInvocation, which keeps its own pin.
    internal static string[] CodexAuthorArguments(string output) =>
        ["exec","--strict-config","--skip-git-repo-check","--sandbox","read-only","--ephemeral","--ignore-user-config","--ignore-rules",
            "--disable","apps","--disable","plugins","--disable","multi_agent","--disable","multi_agent_v2","--disable","unified_exec",
            "--disable","shell_tool","--disable","view_image","--disable","goals","--disable","image_generation","--disable","hooks",
            "--disable","sleep_tool","--disable","code_mode_host","--disable","skill_mcp_dependency_install",
            "-c","web_search=\"disabled\"","-c","tools.experimental_request_user_input.enabled=false","-c","tools.update_plan.enabled=false",
            "-c","cloud.skills.enabled=false","-c","agents.enabled=false","--output-last-message",output,"-"];

    static async Task RemoveTurnDirectory(string path)
    {
        // The Windows console host and filesystem filters can retain a sharing lock
        // briefly even after the child process handle has signaled termination.
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            try { Directory.Delete(path,true); return; }
            catch (IOException ex) when (OperatingSystem.IsWindows() && (ex.HResult & 0xffff) is 32 or 33
                && elapsed.Elapsed < TimeSpan.FromSeconds(5))
            { await Task.Delay(100); }
        }
    }
    internal static async Task<string> ReadTail(TextReader source,CancellationToken cancel)
    {
        var tail=new StringBuilder(); var buffer=new char[2048]; int n;
        while ((n=await source.ReadAsync(buffer,cancel))>0)
        {
            tail.Append(buffer,0,n);
            if (tail.Length>4096) tail.Remove(0,tail.Length-4096);
        }
        return tail.ToString();
    }

    static async Task<string> ReadBounded(TextReader source,CancellationToken cancel)
    {
        var text=new StringBuilder(); var buffer=new char[4096];
        int n;
        while ((n=await source.ReadAsync(buffer,cancel))>0)
        {
            if (text.Length+n>Limit) throw new InvalidDataException("Agent output too large");
            text.Append(buffer,0,n);
        }
        return text.ToString().Trim();
    }
}
