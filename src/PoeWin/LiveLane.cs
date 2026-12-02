using System.ComponentModel;
using System.Diagnostics;
using System.Security.Principal;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PoeWin;

internal sealed record LiveConfig(string Sid, string? ClaudeExe, string? GitExe, Dictionary<string,string> Repos)
{
    internal static LiveConfig Read(string home, bool setup = false)
    {
        string path = Path.Combine(home, "live", setup ? "pending.json" : "config.json");
        var config = JsonSerializer.Deserialize<LiveConfig>(File.ReadAllText(path)) ?? throw new InvalidDataException("Live configuration missing");
        if (config.Repos is not { Count: > 0 and <= 8 } || config.Repos.Any(r =>
                !Regex.IsMatch(r.Key, @"\A[a-z0-9][a-z0-9-]{0,40}\z") ||
                !Regex.IsMatch(r.Value, @"\A[A-Za-z0-9][A-Za-z0-9_-]{0,99}/[A-Za-z0-9][A-Za-z0-9_-]{0,99}\z")))
            throw new InvalidDataException("Invalid live target");
        return config;
    }

    internal void RequireLiveUser()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        using var identity = WindowsIdentity.GetCurrent();
        if (identity.User?.Value != Sid || new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            throw new UnauthorizedAccessException("Run only under the configured ordinary live account");
    }
}

internal static class LiveLane
{
    internal const int NeedsSetup = 78;
    internal static string Profile => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    internal static string Clone(string name) => Path.Combine(Profile, "poe-live", name);
    internal static string Claude(LiveConfig config) => config.ClaudeExe ?? Path.Combine(Profile, ".local", "bin", "claude.exe");

    internal static void Serve(string home)
    {
        var config = LiveConfig.Read(home);
        config.RequireLiveUser();
        var retries = config.Repos.Keys.ToDictionary(n => n, _ => new LiveRetry());
        var jobs = new Dictionary<string, (WindowsJob Job, LiveTerminal Terminal)>();
        using var stop = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; stop.Cancel(); };
        Console.CancelKeyPress += cancel;
        var clock = Stopwatch.StartNew();
        TimeSpan nextWrite = TimeSpan.Zero;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                var now = clock.Elapsed;
                bool changed = false;
                foreach (var (name, retry) in retries)
                {
                    if (jobs.TryGetValue(name, out var pair) && (pair.Job.Exited(0) || pair.Terminal.Prompt.IsCompletedSuccessfully && pair.Terminal.Prompt.Result))
                    {
                        int code = pair.Job.Exited(0) ? unchecked((int)pair.Job.ExitCode()) : NeedsSetup;
                        jobs.Remove(name);
                        pair.Job.Dispose();
                        pair.Terminal.Dispose();
                        retry.Exited(now, pair.Terminal.Prompt.Result ? NeedsSetup : code == NeedsSetup ? 1 : code);
                        changed = true;
                    }
                    if (retry.Next is { } due && now >= due)
                    {
                        retry.Starting(now);
                        try
                        {
                            var terminal = new LiveTerminal();
                            try { jobs[name] = (WindowsJob.StartConsole(Claude(config), Clone(name),
                                "remote-control --spawn worktree --capacity 3 --name poe-" + name, terminal), terminal); }
                            catch { terminal.Dispose(); throw; }
                        }
                        catch (Win32Exception e) { retry.Exited(now, e.NativeErrorCode); }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { retry.Exited(now, e.HResult); }
                        changed = true;
                    }
                }
                if (changed || now >= nextWrite)
                {
                    var report = new LiveStatus(DateTimeOffset.UtcNow, retries.ToDictionary(r => r.Key, r => r.Value.Status));
                    try { report.Write(); nextWrite = now + TimeSpan.FromSeconds(20); }
                    catch (IOException) { nextWrite = now + TimeSpan.FromSeconds(1); }
                }
                stop.Token.WaitHandle.WaitOne(250);
            }
        }
        finally
        {
            Console.CancelKeyPress -= cancel;
            foreach (var pair in jobs.Values) { pair.Job.Dispose(); pair.Terminal.Dispose(); }
        }
    }

    enum Escape { Text, Start, Csi, Osc, OscEnd }

    internal static async Task<bool> SetupPrompt(TextReader reader, Func<TimeSpan>? elapsed = null)
    {
        var clock = Stopwatch.StartNew();
        elapsed ??= () => clock.Elapsed;
        var buffer = new char[1024];
        string overlap = "";
        Escape escape = Escape.Text;
        int n;
        while ((n = await reader.ReadAsync(buffer)) > 0)
        {
            if (elapsed() >= TimeSpan.FromMinutes(1)) return false;
            // ConPTY emits VT. Formatting can split a prompt, and terminal titles
            // can contain arbitrary text that was never presented as a prompt.
            var plain = new System.Text.StringBuilder(overlap);
            for (int i = 0; i < n; i++)
            {
                char c = buffer[i];
                switch (escape)
                {
                    case Escape.Text:
                        if (c == '\u001b') escape = Escape.Start;
                        else plain.Append(c);
                        break;
                    case Escape.Start:
                        escape = c switch { '[' => Escape.Csi, ']' => Escape.Osc, _ => Escape.Text };
                        break;
                    case Escape.Csi:
                        if (c is >= '@' and <= '~')
                        {
                            if (c == 'C') plain.Append(' '); // TUIs advance the cursor between words.
                            escape = Escape.Text;
                        }
                        break;
                    case Escape.Osc:
                        if (c == '\a') escape = Escape.Text;
                        else if (c == '\u001b') escape = Escape.OscEnd;
                        break;
                    case Escape.OscEnd:
                        escape = c == '\\' ? Escape.Text : Escape.Osc;
                        break;
                }
            }
            string chunk = plain.ToString();
            if (chunk.Contains("workspace not trusted", StringComparison.OrdinalIgnoreCase) ||
                chunk.Contains("enable remote control?", StringComparison.OrdinalIgnoreCase)) return true;
            overlap = chunk.Length > 24 ? chunk[^24..] : chunk;
        }
        return false;
    }

}
