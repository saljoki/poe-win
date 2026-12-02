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
            string[] args=role=="Author" ? ["exec","--skip-git-repo-check","--sandbox","read-only","--ephemeral",
                "--ignore-user-config","--ignore-rules","--disable","apps","--disable","multi_agent",
                "--disable","unified_exec","-c","web_search=\"disabled\"","--disable","shell_tool","--output-last-message",output,"-"] :
                ["-p","--tools","","--setting-sources","","--settings","{\"disableAllHooks\":true}","--strict-mcp-config","--mcp-config","{\"mcpServers\":{}}","--disable-slash-commands","--no-session-persistence","--output-format","text"];
            foreach (var arg in args) start.ArgumentList.Add(arg);
            foreach (string key in new[]{"GITHUB_TOKEN","GH_TOKEN","OPENAI_API_KEY","ANTHROPIC_API_KEY","ANTHROPIC_AUTH_TOKEN"})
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
