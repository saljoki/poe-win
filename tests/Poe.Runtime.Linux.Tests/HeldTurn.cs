using System.Diagnostics;
using Poe.Contracts;
using Poe.Host.Linux;
using Poe.Runtime.Linux;
using static Checks;

// End-to-end stops through the installed root launcher (#124 descendant kill). The host side is the real
// LauncherClient, run as poe-rooms in its own process. The launcher is the installed socket-activated unit and
// the worker is the installed fixture in its transient unit and bubblewrap. Nothing in the launcher or worker is
// changed for the drill: the drill only slows turn units with a runtime drop-in and freezes the turn cgroup once
// the launcher holds its kill handle, so the fixture cannot answer before the stop under test arrives.
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
internal static class HeldTurn
{
    const string DropIn = "/run/systemd/system/poe-rooms-turn-.service.d";
    const string Throttle = "5000 100000"; // CPUQuota=5%
    // Under QEMU software emulation the 5% CPU fixture can take longer than 45 s to start.
    // Its deadline must leave time to observe the frozen tree even at the setup limit.
    static readonly TimeSpan PinTimeout = TimeSpan.FromSeconds(120);
    static readonly TimeSpan DeadlineBudget = PinTimeout + TimeSpan.FromSeconds(15);
    const string ClientDirectory = "/var/tmp/poe-rooms-drill-client";
    const string Slice = "/sys/fs/cgroup/system.slice";

    internal sealed record Held(Guid Nonce, NativeDrill.Observed[] Members);

    static string Run(string file, params string[] args)
    {
        var info = new ProcessStartInfo(file) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) info.ArgumentList.Add(a);
        using var p = Process.Start(info)!;
        string output = p.StandardOutput.ReadToEnd();
        p.StandardError.ReadToEnd();
        p.WaitForExit();
        return p.ExitCode + ":" + output.Trim();
    }

    // Applies to every poe-rooms-turn-*.service started after the reload, including the launcher's own units.
    internal static void Slow(bool on)
    {
        if (on)
        {
            Directory.CreateDirectory(DropIn);
            File.WriteAllText(DropIn + "/50-poe-drill-slow.conf", "[Service]\nCPUQuota=5%\n");
        }
        else if (Directory.Exists(DropIn)) Directory.Delete(DropIn, recursive: true);
        Check(Run("/usr/bin/systemctl", "daemon-reload").StartsWith("0:", StringComparison.Ordinal),
            on ? "drill slows new turn units with a runtime drop-in" : "drill removes its turn drop-in");
    }

    internal static HashSet<string> Existing() =>
        Directory.Exists(Slice) ? [.. Directory.EnumerateDirectories(Slice, "poe-rooms-turn-*.service")] : [];

    static int LauncherPid()
    {
        string pid = Run("/usr/bin/systemctl", "show", "-p", "MainPID", "--value", "poe-rooms-launcher.service")[2..];
        return int.Parse(pid, System.Globalization.CultureInfo.InvariantCulture);
    }

    // Waits for a new turn cgroup and for the launcher to hold that cgroup's kill handle, which it opens only after
    // the worker reported ready and the limits were verified. Then freezes the cgroup so the fixture cannot answer.
    internal static async Task<Held> WaitPinnedAndFreeze(HashSet<string> before, Task finished, TimeSpan bound, Task<string>? errors = null)
    {
        var timer = Stopwatch.StartNew();
        string? group = null;
        while (timer.Elapsed < bound)
        {
            if (finished.IsCompleted)
                throw new InvalidOperationException("FAIL the held turn settled before the launcher pinned its cgroup: " +
                    (finished is Task<string> text ? text.Result.Trim() : "") + (errors == null ? "" : " " + (await errors).Trim()));
            group ??= Directory.Exists(Slice) ? Directory.EnumerateDirectories(Slice, "poe-rooms-turn-*.service").FirstOrDefault(d => !before.Contains(d)) : null;
            if (group != null && Pinned(group)) break;
            await Task.Delay(5);
        }
        if (group == null || !Pinned(group)) throw new TimeoutException("FAIL the launcher did not pin a new turn cgroup within " + bound);
        File.WriteAllText(Path.Combine(group, "cgroup.freeze"), "1");
        string name = Path.GetFileName(group);
        var nonce = Guid.ParseExact(name["poe-rooms-turn-".Length..^".service".Length], "N");
        Check(File.ReadAllText(Path.Combine(group, "cpu.max")).Trim() == Throttle, "held turn unit runs under the drill's CPU quota");
        while (!File.ReadAllLines(Path.Combine(group, "cgroup.events")).Contains("frozen 1"))
        {
            if (timer.Elapsed > bound) throw new TimeoutException("FAIL the held turn cgroup did not freeze");
            await Task.Delay(5);
        }
        var members = NativeDrill.Members(nonce);
        Check(members.Any(p => NativeDrill.Command(p.Pid) == "/worker\0--fixture\0") && members.Length >= 2 &&
            members.Any(p => NativeDrill.Uid(p.Pid) is >= 61184 and <= 65519),
            "launcher's own turn holds a worker tree under a dynamic UID, pinned and frozen before it can answer");
        return new(nonce, members);
    }

    static bool Pinned(string group)
    {
        string target = Path.Combine(group, "cgroup.kill");
        int pid;
        try { pid = LauncherPid(); }
        catch (FormatException) { return false; }
        if (pid <= 0) return false;
        try
        {
            foreach (string fd in Directory.EnumerateFileSystemEntries("/proc/" + pid + "/fd"))
            {
                try { if (new FileInfo(fd).LinkTarget == target) return true; }
                catch (IOException) { }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return false;
    }

    // A copy of this drill that the host account can execute; the published drill directory is private to root.
    static string ClientCopy()
    {
        if (Directory.Exists(ClientDirectory)) Directory.Delete(ClientDirectory, recursive: true);
        Directory.CreateDirectory(ClientDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
            UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        string source = AppContext.BaseDirectory, executable = Path.GetFileName(Environment.ProcessPath!);
        const UnixFileMode Readable = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
        const UnixFileMode Executable = Readable | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
        foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(source, file), target = Path.Combine(ClientDirectory, relative);
            string? parent = Path.GetDirectoryName(target);
            if (parent != null && !Directory.Exists(parent)) Directory.CreateDirectory(parent, Executable);
            File.Copy(file, target);
            // An executable the host account cannot read is not dumpable, and the .NET host then cannot resolve its own path.
            File.SetUnixFileMode(target, relative == executable ? Executable : Readable);
        }
        // Directory creation honours the process umask (077 in the guest drill); set every directory's mode explicitly.
        File.SetUnixFileMode(ClientDirectory, Executable);
        foreach (string dir in Directory.EnumerateDirectories(ClientDirectory, "*", SearchOption.AllDirectories)) File.SetUnixFileMode(dir, Executable);
        return Path.Combine(ClientDirectory, executable);
    }

    sealed class Client(Process process) : IDisposable
    {
        internal Task<string> Outcome { get; } = process.StandardOutput.ReadToEndAsync();
        internal Task<string> Errors { get; } = process.StandardError.ReadToEndAsync();
        internal void Cancel() { process.StandardInput.WriteLine("cancel"); process.StandardInput.Flush(); }
        public void Dispose()
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            process.Dispose();
        }
    }

    static Client Start(string executable, uint uid, uint gid, string mode)
    {
        var info = new ProcessStartInfo("/usr/bin/setpriv") {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = "/" };
        info.Environment.Clear();
        info.Environment["PATH"] = "/usr/bin:/bin";
        info.Environment["HOME"] = "/nonexistent";
        info.Environment["DOTNET_EnableDiagnostics"] = "0";
        foreach (string arg in new[] { "--reuid=" + uid, "--regid=" + gid, "--clear-groups", "--no-new-privs", "--inh-caps=-all",
            "--bounding-set=-all", "--", executable, "--host-client", mode })
            info.ArgumentList.Add(arg);
        return new(Process.Start(info)!);
    }

    static (TurnStatus Status, string? Code) Parse(string output)
    {
        var line = output.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.StartsWith("OUTCOME ", StringComparison.Ordinal))
            ?? throw new InvalidOperationException("FAIL host client printed no outcome: " + output);
        var parts = line.Split(' ');
        return (Enum.Parse<TurnStatus>(parts[1]), parts[2] == "-" ? null : parts[2]);
    }

    // Native: the host's LauncherClient, the installed launcher and the installed fixture, one stop at a time.
    internal static async Task Verify(uint uid, uint gid)
    {
        string client = ClientCopy();
        Slow(true);
        try
        {
            foreach (string mode in new[] { "cancel", "deadline", "stop" })
            {
                var before = Existing();
                using var running = Start(client, uid, gid, mode);
                var held = await WaitPinnedAndFreeze(before, running.Outcome, PinTimeout, running.Errors);
                var timer = Stopwatch.StartNew();
                if (mode == "cancel") running.Cancel();
                if (mode == "stop")
                    Check(Run("/usr/bin/systemctl", "stop", "poe-rooms-launcher.service").StartsWith("0:", StringComparison.Ordinal),
                        "installed launcher stops while its turn is held");
                // A fast start can leave nearly the entire deadline ahead of us. Allow settlement after it.
                var wait = mode == "deadline" ? DeadlineBudget + TimeSpan.FromSeconds(30) : TimeSpan.FromSeconds(90);
                var (status, code) = Parse(await running.Outcome.WaitAsync(wait));
                var expected = mode == "deadline" ? (TurnStatus.TimedOut, "runtime.deadline") : (TurnStatus.Cancelled, "runtime.cancelled");
                Check((status, code) == expected, "host LauncherClient receives the launcher's settled " + expected.Item1 + " after a " + mode +
                    " through the installed launcher (" + timer.Elapsed.TotalSeconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " s)");
                await NativeDrill.WaitGone(held.Nonce, held.Members);
                Check(!Directory.Exists(Path.Combine(Slice, "poe-rooms-turn-" + held.Nonce.ToString("N") + ".service")),
                    "the " + mode + " through the installed launcher killed the worker tree and removed its cgroup");
            }
        }
        finally { Slow(false); }
        Check(Run("/usr/bin/systemctl", "is-active", "poe-rooms-launcher.socket") == "0:active", "launcher socket stays active after the launcher stopped");
        using var plain = Start(client, uid, gid, "plain");
        var (after, _) = Parse(await plain.Outcome.WaitAsync(TimeSpan.FromSeconds(90)) + await plain.Errors);
        Check(after == TurnStatus.Success, "socket activation restarts the launcher and the next host turn succeeds");
        Directory.Delete(ClientDirectory, recursive: true);
    }

    // The host side, run as poe-rooms by Verify. Prints one OUTCOME line.
    internal static async Task<int> HostClient(string mode)
    {
        if (Posix.geteuid() == 0 || mode is not ("cancel" or "deadline" or "stop" or "plain")) return 2;
        var request = Request(Guid.NewGuid()) with {
            AgentId = LauncherProtocol.Registration.AgentId,
            DeadlineUtc = DateTimeOffset.UtcNow + (mode == "deadline" ? DeadlineBudget : TimeSpan.FromMinutes(5)) };
        using var cancel = new CancellationTokenSource();
        _ = Task.Run(async () => {
            while (await Console.In.ReadLineAsync() is { } line)
                if (line == "cancel") cancel.Cancel();
        });
        var result = await new LauncherClient().LaunchAsync(LauncherProtocol.Registration, request, cancel.Token);
        Console.WriteLine("OUTCOME " + result.Status + " " + (result.DiagnosticCode ?? "-"));
        return 0;
    }
}
