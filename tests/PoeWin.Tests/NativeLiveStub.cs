using System.Diagnostics;
using System.Security.Principal;

internal static class NativeLiveStub
{
    internal static bool Run(string[] args)
    {
        if (!OperatingSystem.IsWindows()) return false;
        if (args is ["--live-stub-child"])
        {
            Thread.Sleep(TimeSpan.FromMinutes(10));
            return true;
        }
        if (args is not (["credential-manager", "get"] or ["-c","credential.helper=","clone","--quiet","--",_,_] or
            ["remote","get-url","origin"] or ["rev-parse", _] or ["remote-control", ..])) return false;
        using var identity = WindowsIdentity.GetCurrent();
        if (!identity.Name.EndsWith("\\PoeWinLive",StringComparison.OrdinalIgnoreCase) ||
            new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)) throw new Exception("Wrong live identity");
        string cwd = Environment.CurrentDirectory;
        switch (args)
        {
            case ["credential-manager","get"]:
                if (Console.In.ReadToEnd() is not ("protocol=https\nhost=github.com\n\n" or
                    "protocol=https\nhost=github.com\npath=sample/live\n\n" or "protocol=https\nhost=github.com\npath=sample/live.git\n\n" or
                    "protocol=https\nhost=github.com\npath=sample/replacement\n\n" or "protocol=https\nhost=github.com\npath=sample/replacement.git\n\n"))
                    throw new Exception("Wrong GCM query");
                return true;
            case ["-c","credential.helper=","clone","--quiet","--",var origin,var name]:
                Console.Write(new string('o', 65536));
                Console.Error.Write(new string('w', 65536));
                if (name == "live-failed-clone") { Environment.ExitCode = 1; return true; }
                var git = Directory.CreateDirectory(Path.Combine(cwd,name,".git"));
                File.WriteAllText(Path.Combine(git.FullName,"origin"),origin);
                return true;
            case ["remote","get-url","origin"]:
                Console.WriteLine(File.ReadAllText(Path.Combine(cwd,".git","origin"))); return true;
            case ["rev-parse","--is-shallow-repository"]:
                Console.WriteLine("false"); return true;
            case ["rev-parse","--show-toplevel"]:
                Console.WriteLine(cwd); return true;
            case ["remote-control","--spawn","worktree","--capacity","3","--name","poe-live-drill" or "poe-live-replacement"]:
                if (Console.IsOutputRedirected || Console.IsInputRedirected || Console.IsErrorRedirected)
                    throw new Exception("CLI requires a terminal");
                string config = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),".claude.json");
                using (var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(config)))
                    if (!doc.RootElement.GetProperty("projects").GetProperty(cwd.Replace('\\','/')).GetProperty("hasTrustDialogAccepted").GetBoolean())
                        throw new Exception("Fixture clone was not pre-trusted");
                try
                {
                    File.ReadAllText(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"PoeWin","state","worker.sid"));
                    throw new Exception("Live account could read coordinator state");
                }
                catch (UnauthorizedAccessException) { }
                string attempt = Path.Combine(cwd,"attempt");
                int n = File.Exists(attempt) ? int.Parse(File.ReadAllText(attempt)) + 1 : 1;
                File.WriteAllText(attempt,n.ToString());
                if (n <= 2) { Environment.ExitCode = 18; return true; }
                using (var child = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--live-stub-child"){UseShellExecute=false})!)
                {
                    File.WriteAllText(Path.Combine(cwd,"live-stub-pids"),Environment.ProcessId + " " + child.Id);
                    Thread.Sleep(TimeSpan.FromMinutes(10));
                }
                return true;
            default: throw new Exception("Unexpected live stub arguments");
        }
    }
}
