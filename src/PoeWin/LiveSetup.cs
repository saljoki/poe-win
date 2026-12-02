using System.Diagnostics;
using System.Text.Json.Nodes;

namespace PoeWin;

internal static class LiveSetup
{
    internal static async Task<string> ReadOutput(TextReader stream, bool discard)
    {
        var buffer = new char[512];
        var result = new System.Text.StringBuilder();
        int n;
        bool truncated = false;
        while ((n = await stream.ReadAsync(buffer)) > 0)
        {
            if (discard) continue;
            int keep = Math.Min(n, 4096 - result.Length);
            if (keep < n) truncated = true;
            result.Append(buffer, 0, keep);
        }
        if (truncated) throw new InvalidDataException("Git diagnostic exceeds the enrollment limit");
        return result.ToString();
    }

    static async Task<(int Code, string Output, string Error)> Git(string exe, string cwd, string? input, string[] args, bool discardOutput = false)
    {
        var start = new ProcessStartInfo(exe) { WorkingDirectory = cwd, UseShellExecute = false, RedirectStandardInput = true,
            RedirectStandardError = true, RedirectStandardOutput = true, CreateNoWindow = true };
        start.Environment["GCM_INTERACTIVE"] = "never";
        start.Environment["GCM_GUI_PROMPT"] = "false";
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new IOException("Could not start Git");
        var stdout = ReadOutput(process.StandardOutput, discardOutput);
        var stderr = ReadOutput(process.StandardError, discardOutput);
        if (input != null) await process.StandardInput.WriteAsync(input);
        process.StandardInput.Close();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(8));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) { process.Kill(entireProcessTree:true); throw new IOException("Live Git operation timed out"); }
        var output = await Task.WhenAll(stdout, stderr);
        return (process.ExitCode, output[0], output[1]);
    }

    // GCM reports a cache miss on GitHub as an interactive-logon refusal when
    // prompting is disabled. Unknown errors (including a missing helper) refuse.
    internal static bool NoCredential(int code, string output, string error) =>
        string.IsNullOrWhiteSpace(output) && ((code == 0 && string.IsNullOrWhiteSpace(error)) ||
        (code != 0 && (error.Contains("Cannot prompt", StringComparison.OrdinalIgnoreCase) ||
                       error.Contains("Cannot show a prompt", StringComparison.OrdinalIgnoreCase) ||
                       error.Contains("interaction has been disabled", StringComparison.OrdinalIgnoreCase))));

    internal static async Task CheckCredentials(IEnumerable<string> repositories, Func<string,Task<(int Code,string Output,string Error)>> query)
    {
        // GCM supports both host-scoped and path-scoped credentials. Check the
        // two GitHub URL spellings before any checkout or profile modifications.
        IEnumerable<string> paths = repositories.SelectMany(repo => new[] {repo, repo + ".git"}).Prepend("");
        foreach (string path in paths)
        {
            string entry = "protocol=https\nhost=github.com\n" + (path.Length == 0 ? "" : "path=" + path + "\n") + "\n";
            var result = await query(entry);
            if (!NoCredential(result.Code, result.Output, result.Error))
                throw new InvalidDataException("Could not confirm an empty GitHub credential store for PoeWinLive");
        }
    }

    internal static async Task Prepare(string home)
    {
        var config = LiveConfig.Read(home, true);
        config.RequireLiveUser();
        string git = config.GitExe ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"Git","cmd","git.exe");
        await CheckCredentials(config.Repos.Values, input => Git(git, LiveLane.Profile, input, ["credential-manager", "get"]));
        if (!File.Exists(LiveLane.Claude(config))) throw new FileNotFoundException("Install Claude for PoeWinLive first");
        string parent = Path.Combine(LiveLane.Profile, "poe-live");
        Directory.CreateDirectory(parent);
        foreach (var (name, repository) in config.Repos)
        {
            string clone = LiveLane.Clone(name);
            string origin = "https://github.com/" + repository + ".git";
            if (!Directory.Exists(clone))
            {
                var created = await Git(git, parent, null, ["-c", "credential.helper=", "clone", "--quiet", "--", origin, name], discardOutput: true);
                if (created.Code != 0) throw new IOException("Cannot clone " + name + ". For a private repo, pre-seed its full clone from an offline bundle.");
            }
            var remote = await Git(git, clone, null, ["remote", "get-url", "origin"]);
            var shallow = await Git(git, clone, null, ["rev-parse", "--is-shallow-repository"]);
            var top = await Git(git, clone, null, ["rev-parse", "--show-toplevel"]);
            if (remote.Code != 0 || !string.Equals(remote.Output.Trim(), origin, StringComparison.OrdinalIgnoreCase) ||
                shallow.Code != 0 || shallow.Output.Trim() != "false" || top.Code != 0 ||
                !string.Equals(Path.GetFullPath(top.Output.Trim()), clone, StringComparison.OrdinalIgnoreCase) || !Directory.Exists(Path.Combine(clone, ".git")))
                throw new InvalidDataException("Expected a full clone of the configured repository for " + name);
        }
        Trust(Path.Combine(LiveLane.Profile, ".claude.json"), config.Repos.Keys.Select(LiveLane.Clone));
    }

    internal static void Trust(string path, IEnumerable<string> folders)
    {
        var config = File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path))?.AsObject() : new JsonObject();
        if (config == null) throw new InvalidDataException("Invalid Claude profile");
        var projects = (config["projects"] ??= new JsonObject()).AsObject();
        foreach (var folder in folders)
        {
            var settings = (projects[folder.Replace('\\','/')] ??= new JsonObject()).AsObject();
            settings["hasTrustDialogAccepted"] = true;
        }
        RunStore.Atomic(path, config.ToJsonString());
    }
}
