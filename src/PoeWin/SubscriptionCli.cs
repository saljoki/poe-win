using System.Diagnostics;
using System.Text;

namespace PoeWin;

public static class SubscriptionCli
{
    const int Limit=8*1024*1024;
    public static async Task<string> Invoke(string role,string executable,string prompt,CancellationToken cancel)
    {
        string cwd=Directory.CreateTempSubdirectory("PoeWin-agent-").FullName;
        try
        {
            string output=Path.Combine(cwd,"last.json");
            var start=new ProcessStartInfo(executable) { WorkingDirectory=cwd,UseShellExecute=false,
                RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,StandardInputEncoding=new UTF8Encoding(false) };
            string[] args=role=="Author" ? ["exec","--skip-git-repo-check","--sandbox","read-only","--ephemeral",
                "--disable","shell_tool","--output-last-message",output,"-"] :
                ["-p","--tools","","--strict-mcp-config","--mcp-config","{\"mcpServers\":{}}","--disable-slash-commands","--no-session-persistence","--output-format","text"];
            foreach (var arg in args) start.ArgumentList.Add(arg);
            foreach (string key in new[]{"GITHUB_TOKEN","GH_TOKEN","OPENAI_API_KEY","ANTHROPIC_API_KEY","ANTHROPIC_AUTH_TOKEN"})
                start.Environment.Remove(key);
            using var proc=Process.Start(start) ?? throw new IOException("Agent did not start");
            try
            {
                var stderr=proc.StandardError.BaseStream.CopyToAsync(Stream.Null,cancel);
                var stdout=ReadBounded(proc.StandardOutput,cancel);
                await proc.StandardInput.WriteAsync(prompt.AsMemory(),cancel);
                proc.StandardInput.Close();
                await Task.WhenAll(stdout,stderr,proc.WaitForExitAsync(cancel));
                if (proc.ExitCode!=0) throw new InvalidOperationException("Agent returned failure");
                if (role=="Reviewer") return await stdout;
                using var last=File.OpenText(output);
                return await ReadBounded(last,cancel);
            }
            finally { if (!proc.HasExited) proc.Kill(true); }
        }
        finally { Directory.Delete(cwd,true); }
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
