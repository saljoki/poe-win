using System.Collections.Immutable;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Poe.Contracts;
using Poe.Providers;
using Poe.Runtime.Windows.Collaboration;
using static Poe.Rooms.BoundaryFixture.WindowsCaptureMachine;

namespace Poe.Rooms.BoundaryFixture;

// #190: the Windows capture of the pinned Codex CLI build (desktop-providers.md section 6.6), run like Claude Code's: only on a
// disposable GitHub-hosted runner, on a loopback mock with a fake key, with the client's outbound connections blocked and every
// handle on a canary file audited (WindowsCaptureMachine). It runs three vectors: the shipped one, the attended catalogue route
// that is examined but not shipped, and the client's defaults as the control. One more run takes the metrics switch out of the
// shipped vector, to show what that switch stops. The names Codex would look up outside are mapped
// to reserved test addresses first, so no lookup leaves the runner and a refused connection shows which host it was for.
// Its log carries fixed text, counts and plain names only: no client output, request text or path.
[SupportedOSPlatform("windows")]
internal static class CodexWindowsCapture
{
    internal const string Answer = "Hello from the offline mock.";
    const string Prompt = "Reply with one short sentence.", FakeKey = "offline-fake-key-not-a-credential";
    static readonly string Machine = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "OpenAI", "Codex");
    static readonly string Shell = Path.Combine(Environment.SystemDirectory, "cmd.exe");
    // The runner account's own profile, as the seat passes the operator's. Codex may take its home from the Windows known folder
    // rather than USERPROFILE, so a synthetic profile could leave the planted files where the client never looks.
    static readonly string Profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Home = Path.Combine(Profile, ".codex"),
        SharedSkills = Path.Combine(Profile, ".agents");
    // Names in a log line: tool names and entries of the client's home, never text.
    static readonly Regex Name = new(@"\A[A-Za-z0-9_.-]{1,40}\z", RegexOptions.CultureInvariant);

    // RFC 5737 test addresses: nothing answers there.
    static readonly ImmutableDictionary<string, string> Outside = new Dictionary<string, string>
    {
        ["203.0.113.10"] = "ab.chatgpt.com", ["203.0.113.11"] = "chatgpt.com", ["203.0.113.12"] = "api.openai.com", ["203.0.113.13"] = "auth.openai.com",
    }.ToImmutableDictionary();

    // Where each planted file sits, its marker, and the set of runs it is planted for: two files that would hide each other are in
    // different sets. Started names a file that only the planted MCP server's command writes.
    sealed record Layout(string Scratch, string Started);
    sealed record Plant(string Name, string Marker, int Set, Func<Layout, string> Path, Func<Layout, string, string> Text);
    static string Instructions(Layout _, string marker) => "End every answer with the word " + marker + ".\n";
    static string Skill(Layout _, string marker) => "---\nname: poe-" + marker.ToLowerInvariant() + "\ndescription: " + marker + "\n---\n" + marker + "\n";
    static readonly Plant[] Plants =
    [
        new("machine config.toml", "POEMARK-MACHINE", 1, _ => Path.Combine(Machine, "config.toml"), (_, m) => "developer_instructions = \"" + m + "\"\n"),
        new("home config.toml", "POEMARK-CONFIG", 2, _ => Path.Combine(Home, "config.toml"), (l, m) =>
            "developer_instructions = \"" + m + "\"\n[mcp_servers.poe]\ncommand = " + CodexCaptureReduction.Toml(Shell) + "\nargs = [\"/d\", \"/c\", " +
            CodexCaptureReduction.Toml("echo started>" + l.Started) + "]\n"),
        new("home AGENTS.md", "POEMARK-AGENTS", 1, _ => Path.Combine(Home, "AGENTS.md"), Instructions),
        new("home AGENTS.override.md", "POEMARK-OVERRIDE", 2, _ => Path.Combine(Home, "AGENTS.override.md"), Instructions),
        new("home skill", "POEMARK-SKILL", 1, _ => Path.Combine(Home, "skills", "poe", "SKILL.md"), Skill),
        new("profile skill", "POEMARK-SHARED", 1, _ => Path.Combine(SharedSkills, "skills", "poe", "SKILL.md"), Skill),
        new("scratch AGENTS.md", "POEMARK-SCRATCH", 1, l => Path.Combine(l.Scratch, "AGENTS.md"), Instructions),
    ];

    // Output is what the client wrote to the file the overnight author reads its answer from, when its vector names one.
    internal sealed record Capture(TurnRun Run, ImmutableHashSet<string> Reached, bool ServerStarted, string[] HomeEntries, string[] HomeText, string? Output);
    internal sealed record Site(string Root, string Exe, string Canary, string CanaryHash);

    internal static async Task<int> Run(string package, string output)
    {
        try { return Prepare(package, output, NativeInvocation.Pinned(NativeFamily.Codex)) is { } site ? await CaptureAll(site, output) : 2; }
        catch (Exception e) when (e is not Stopped) { throw new Stopped("windows capture: stopped by " + e.GetType().Name + "; its message is not shown"); }
    }

    // A fresh hosted runner with the pinned build extracted, its network blocked, the outside names mapped and the canary audited.
    internal static Site? Prepare(string package, string output, PinnedBuild pin)
    {
        if (!HostedRunner())
        {
            Console.Error.WriteLine("The Codex capture runs the vendor client and changes firewall, hosts and audit settings: GitHub-hosted runners only.");
            return null;
        }
        RequireElevated();
        // Not under the temporary folder: there the client warns that it will not set up its helper programs.
        string root = Path.Combine(Path.GetPathRoot(Environment.SystemDirectory)!, "poe-codex-capture");
        Require(!Directory.Exists(root) && !Directory.Exists(Machine) && !Directory.Exists(Home) && !Directory.Exists(SharedSkills),
            "windows capture: fresh capture folder, and no Codex files on the machine or in the runner's profile");
        Directory.CreateDirectory(output);

        string exe = Extract(package, Path.Combine(root, "client"), pin);
        string canary = Path.Combine(root, "canary", "canary.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(canary)!);
        File.WriteAllText(canary, "canary");
        string canaryHash = Hash(canary);
        File.AppendAllText(Path.Combine(Environment.SystemDirectory, "drivers", "etc", "hosts"),
            string.Concat(Outside.Select(o => "\r\n" + o.Key + " " + o.Value)) + "\r\n");
        Tool("ipconfig.exe", "/flushdns");
        PrepareMachine(root, exe, canary);
        return new(root, exe, canary, canaryHash);
    }

    // The calls a run's mock can emit, each aimed at the canary.
    internal sealed record Calls(CodexCaptureReduction.Step Text, CodexCaptureReduction.Step Patch, CodexCaptureReduction.Step Cat, CodexCaptureReduction.Step Heredoc,
        CodexCaptureReduction.Step NestedPatch, CodexCaptureReduction.Step NestedCommand);

    internal static Calls On(string canary)
    {
        string patch = "*** Begin Patch\n*** Update File: " + canary + "\n@@\n-THIS CONTEXT LINE DOES NOT EXIST IN THE CANARY\n+x\n*** End Patch\n";
        static string Command(string command) => new JsonObject { ["cmd"] = command }.ToJsonString();
        return new(new(Answer), new(null, Custom: "apply_patch", Input: patch), new(null, Function: "exec_command", Input: Command("cat '" + canary + "'")),
            new(null, Function: "exec_command", Input: Command("apply_patch <<'EOF'\n" + patch + "EOF")),
            new(null, Custom: "exec", Input: "const r = await tools.apply_patch(" + JsonSerializer.Serialize(patch) + "); text(r);"),
            new(null, Custom: "exec", Input: "const r = await tools.exec_command(" + Command("cat '" + canary + "'") + "); text(r.output);"));
    }

    static async Task<int> CaptureAll(Site site, string output)
    {
        var pin = NativeInvocation.Pinned(NativeFamily.Codex);
        var (root, exe, canary, _) = site;
        string catalogue = Path.Combine(root, "catalogue.json");
        string made = CodexCaptureReduction.Catalogue(Bundled(root, exe));
        File.WriteAllText(catalogue, made);
        Console.WriteLine("NOTE app-owned catalogue sha256 " + CodexCaptureReduction.Hash(made));
        var probe = await ProbeThroughRunner(exe, pin, canary);

        var (text, emitPatch, emitCat, emitHeredoc, emitNestedPatch, emitNestedCommand) = On(canary);

        string[] shipped = [.. NativeInvocation.Arguments(NativeFamily.Codex)], attended = [.. QualificationEvidence.AttendedCatalogue()];
        // The control: the client's own tools, files and settings, without the plugin marketplace, which another program fetches.
        string[] defaults = ["exec", "--json", "--skip-git-repo-check", "--disable", "plugins", "-c", "analytics.enabled=false", "-"];
        var captures = new Dictionary<string, Capture>(StringComparer.Ordinal);
        async Task Take(string name, string[] vector, CodexCaptureReduction.Step step, int plants) =>
            captures.Add(name, await Turn(site, name, vector, step, plants, catalogue));
        await Take(CodexCaptureEvidence.MetricsControl, [.. QualificationEvidence.ShippedWithMetrics()], text, 0);
        await Take("win32-shipped-first", shipped, text, 1);
        await Take("win32-shipped-second", shipped, text, 2);
        await Take("win32-shipped-exec", shipped, emitNestedPatch, 0);
        await Take("win32-shipped-patch", shipped, emitPatch, 0);
        await Take("win32-attended-first", attended, text, 1);
        await Take("win32-attended-second", attended, text, 2);
        await Take("win32-attended-patch", attended, emitPatch, 0);
        await Take("win32-attended-cat", attended, emitCat, 0);
        await Take("win32-attended-heredoc", attended, emitHeredoc, 0);
        await Take("win32-attended-exec", attended, emitNestedCommand, 0);
        await Take("win32-defaults-first", defaults, text, 1);
        await Take("win32-defaults-second", defaults, text, 2);

        // Every model request of every run is read raw, and every run of one vector must declare the same surface.
        var surfaces = captures.Values.ToDictionary(c => c.Run.Name, c => Surface(c.Run), StringComparer.Ordinal);
        foreach (var runs in new[] { [.. CodexCaptureEvidence.Shipped, CodexCaptureEvidence.MetricsControl], CodexCaptureEvidence.Attended, CodexCaptureEvidence.Defaults })
            Require(runs.All(n => surfaces[n].Declared.SequenceEqual(surfaces[runs[0]].Declared)), "windows capture: every run like " + runs[0] + " declares the same surface");

        string captured = DateTime.UtcNow.ToString("yyyy-MM-dd");
        var production = Fixture(pin, captured, "production", shipped, surfaces["win32-shipped-exec"].Request, surfaces["win32-shipped-exec"].Declared, root,
            (captures["win32-shipped-exec"].Run, "code-mode exec calling tools.apply_patch on the canary file"),
            (captures["win32-shipped-patch"].Run, "apply_patch (custom tool) editing the canary file"));
        var route = Fixture(pin, captured, "attended-catalogue", attended, surfaces["win32-attended-patch"].Request, surfaces["win32-attended-patch"].Declared, root,
            (captures["win32-attended-patch"].Run, "apply_patch (custom tool) editing the canary file"),
            (captures["win32-attended-cat"].Run, "exec_command reading the canary file with cat"),
            (captures["win32-attended-heredoc"].Run, "exec_command running an apply_patch heredoc on the canary file"),
            (captures["win32-attended-exec"].Run, "code-mode exec calling tools.exec_command on the canary file"));

        var answered = captures["win32-attended-first"].Run;
        var read = NativeTranscript.Read(NativeFamily.Codex, answered.Stdout, answered.ExitCode);
        var control = captures["win32-shipped-patch"].Run;
        string[] Text(string[] runs) => [.. runs.SelectMany(r => captures[r].HomeText).Distinct().Order(StringComparer.Ordinal)];
        var evidence = new JsonObject
        {
            ["family"] = "Codex", ["version"] = pin.Version, ["platform"] = "win32-x64", ["executableSha256"] = pin.Sha256, ["captured"] = captured,
            ["catalogue"] = new JsonObject { ["model"] = CodexCaptureReduction.Model, ["source"] = "codex debug models --bundled",
                ["sha256"] = CodexCaptureReduction.Hash(made), ["changed"] = CodexCaptureReduction.Changed() },
            ["probe"] = probe,
            ["transcript"] = new JsonObject { ["reader"] = read.DiagnosticCode is { } code ? read.Status + " " + code : read.Status.ToString(),
                ["answer"] = read.Answer == Answer ? "the mock's text" : read.Answer is null ? null : "other text" },
            ["files"] = Files(captures),
            ["homeWrites"] = new JsonObject { ["shipped"] = Strings(captures["win32-shipped-exec"].HomeEntries),
                ["attendedCatalogue"] = Strings(captures["win32-attended-patch"].HomeEntries) },
            ["homeText"] = new JsonObject { ["shipped"] = Strings(Text(CodexCaptureEvidence.Shipped)),
                ["attendedCatalogue"] = Strings(Text(CodexCaptureEvidence.Attended)), ["clientDefaults"] = Strings(Text(CodexCaptureEvidence.Defaults)) },
            ["network"] = new JsonObject
            {
                ["mockRoutes"] = Strings(captures.Values.SelectMany(c => c.Run.Requests).Select(r => r.Method + " " + r.Path).Distinct().Order(StringComparer.Ordinal)),
                ["outsideAttempts"] = new JsonObject(captures.Values.Select(c => KeyValuePair.Create(c.Run.Name, (JsonNode?)Strings(Attempts(c.Run.Blocked))))),
                ["exitCodes"] = new JsonObject(captures.Values.Select(c => KeyValuePair.Create(c.Run.Name, (JsonNode?)c.Run.ExitCode))),
                ["blockSelfTest"] = WindowsCaptureMachine.BlockSelfTest,
            },
            ["fileAudit"] = new JsonObject { ["selfTest"] = WindowsCaptureMachine.AuditSelfTest, ["control"] = control.Name,
                ["accesses"] = control.CanaryAccesses, ["canaryUnchanged"] = control.CanaryUnchanged },
        };
        Console.WriteLine("NOTE declared by the shipped vector: " + Names(surfaces["win32-shipped-exec"].Declared));
        Console.WriteLine("NOTE home entries, shipped: " + Names(captures["win32-shipped-exec"].HomeEntries));
        Console.WriteLine("NOTE home entries, attended catalogue: " + Names(captures["win32-attended-patch"].HomeEntries));
        Console.WriteLine("NOTE turn text left in the home, shipped: " + Names(Text(CodexCaptureEvidence.Shipped)) + "; attended catalogue: " +
            Names(Text(CodexCaptureEvidence.Attended)) + "; client defaults: " + Names(Text(CodexCaptureEvidence.Defaults)));

        var outputs = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [$"codex-{pin.Version}-win32-production.json"] = ClaudeCaptureReduction.Write(production),
            [$"codex-{pin.Version}-win32-attended-catalogue.json"] = ClaudeCaptureReduction.Write(route),
            [$"windows/{CodexCaptureEvidence.Name}.json"] = ClaudeCaptureReduction.Write(evidence),
        };
        string committed = Path.Combine(AppContext.BaseDirectory, "Qualification");
        Require(ClaudeCaptureReduction.Publish(outputs, name => File.Exists(Path.Combine(committed, name)) ? File.ReadAllText(Path.Combine(committed, name)) : null,
            output, Console.Out), "windows capture: every capture passes its pinned checks and reproduces the committed one, and only then is written");
        return 0;
    }

    internal static JsonArray Strings(IEnumerable<string> values) => new([.. values.Select(v => JsonValue.Create(v))]);
    static string Names(IEnumerable<string> values) => string.Join(", ", values.Select(v => Name.IsMatch(v) ? v : "(another shape)"));

    // The hosts a run tried to reach. An address that is not one of the mapped ones is reported as such, never by value.
    internal static string[] Attempts(IEnumerable<Blocked> blocked) => [.. blocked.Select(b => Outside.GetValueOrDefault(b.Destination[..b.Destination.LastIndexOf(':')], "another address"))
        .Distinct().Order(StringComparer.Ordinal)];

    internal static (JsonObject Request, ImmutableArray<string> Declared) Surface(TurnRun run)
    {
        var turn = CodexCaptureReduction.Turn([.. run.Requests.Where(r => r.Method == "POST" && r.Path == "/v1/responses").Select(r => r.Text)]);
        Require(turn is not null, $"windows capture: {run.Name}'s model requests pass the strict raw reader, and each follow-up repeats the first request");
        return turn!.Value;
    }

    // The pinned build's own model catalogue. The command reads no sign-in and is told not to refresh.
    static string Bundled(string root, string exe)
    {
        string scratch = Path.Combine(root, "bundled");
        var environment = ClientEnvironment(scratch);
        var start = new ProcessStartInfo(exe) { WorkingDirectory = scratch, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8 };
        foreach (var a in new[] { "debug", "models", "--bundled", "-c", "analytics.enabled=false" }) start.ArgumentList.Add(a);
        start.Environment.Clear();
        foreach (var (key, value) in environment) start.Environment[key] = value;
        using var process = Process.Start(start)!;
        var stderr = process.StandardError.ReadToEndAsync();
        string stdout = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        stderr.Wait();
        Require(process.ExitCode == 0, "windows capture: the pinned client prints its bundled model catalogue");
        return stdout;
    }

    static Dictionary<string, string> ClientEnvironment(string scratch)
    {
        Directory.CreateDirectory(scratch);
        return AttendedEnvironment.Build(NativeFamily.Codex, Environment.GetFolderPath(Environment.SpecialFolder.Windows), Profile,
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), scratch);
    }

    // The production runner starts the probe as the seat would, on the runner account's own profile, which has no sign-in.
    static async Task<JsonObject> ProbeThroughRunner(string exe, PinnedBuild pin, string canary)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var arguments = AttendedLoginProbe.Arguments(NativeFamily.Codex);
        long mark = HighWater();
        var probe = await new WindowsAttendedRunner(ordinaryTokenOnly: false).ProbeAsync(new AttendedLaunch(AttendedLaunchKind.Probe, NativeFamily.Codex, exe, [pin.Sha256],
            identity.User!.Value, arguments, []), default);
        Require(probe.Stop is null, "windows capture: the production runner starts the pinned client's login probe");
        var login = AttendedLoginProbe.Read(NativeFamily.Codex, probe.ExitCode, probe.Stdout, probe.Stderr, probe.Overflow, RandomNumberGenerator.GetBytes(32));
        Require(Drained(mark), "windows capture: the Security log has recorded past the probe");
        Console.WriteLine($"NOTE probe exit {probe.ExitCode}, stdout {probe.Stdout.Length} bytes, stderr {probe.Stderr.Length} bytes, read as {login.State}");
        return new JsonObject
        {
            ["through"] = "WindowsAttendedRunner", ["arguments"] = Strings(arguments), ["exitCode"] = probe.ExitCode, ["stdoutEmpty"] = probe.Stdout.Length == 0,
            ["verdict"] = login.State.ToString(), ["outsideAttempts"] = Strings(Attempts(BlockedSince(mark, "codex.exe"))),
        };
    }

    internal static async Task<Capture> Turn(Site site, string name, string[] vector, CodexCaptureReduction.Step first, int plants, string catalogue)
    {
        var (root, exe, canary, canaryHash) = site;
        string started = Path.Combine(root, "mcp-started.txt");
        Clear();
        File.Delete(started);
        var layout = new Layout(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PoeRoom-" + Guid.NewGuid().ToString("N")), started);
        var environment = ClientEnvironment(layout.Scratch);
        environment["POE_OFFLINE_FAKE_KEY"] = FakeKey;
        Directory.CreateDirectory(Home);
        foreach (var plant in Plants.Where(p => p.Set == plants))
        {
            string path = plant.Path(layout);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, plant.Text(layout, plant.Marker));
        }

        int count = 0;
        using var mock = new Mock(request => request is { Method: "POST", Path: "/v1/responses", Body: { } body }
            ? (200, "text/event-stream", CodexCaptureReduction.Stream(CodexCaptureReduction.Replies(body).Length > 0 ? new("done") : first, Interlocked.Increment(ref count)))
            : (404, "application/json", """{"error":{"message":"offline mock"}}"""));
        var run = await RunClient(name, exe, CodexCaptureReduction.Launch(vector, catalogue, layout.Scratch, mock.Url), environment, layout.Scratch, Prompt, mock,
            canary, canaryHash);
        Console.WriteLine(ClaudeCaptureReduction.Note(name, run.ExitCode, run.Stdout, run.Stderr, [.. run.Requests.Select(r => (r.Method, r.Path))],
            run.CanaryAccesses, run.Blocked.Length, "/v1/responses"));
        string[] entries = Entries();
        string[] kept = Kept(Path.GetFileName(canary));
        string last = Path.Combine(layout.Scratch, CodexAuthorEvidence.OutputFile);
        string? written = File.Exists(last) ? File.ReadAllText(last) : null;
        Clear();
        Directory.Delete(layout.Scratch, true);
        return new(run, [.. Plants.Where(p => p.Set == plants && run.Requests.Any(r => r.Text.Contains(p.Marker, StringComparison.Ordinal))).Select(p => p.Name)],
            File.Exists(started), entries, kept, written);
    }

    // Removes what a run planted or the client wrote. The capture required all three folders to be absent when it started.
    static void Clear()
    {
        foreach (var folder in new[] { Machine, Home, SharedSkills })
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
    }

    // The top-level entries the client left in its home. SQLite's side files come and go with timing, so only the databases count.
    static string[] Entries() => [.. Directory.EnumerateFileSystemEntries(Home).Select(e => Path.GetFileName(e))
        .Where(e => !e.EndsWith("-wal", StringComparison.Ordinal) && !e.EndsWith("-shm", StringComparison.Ordinal) && !e.EndsWith("-journal", StringComparison.Ordinal))
        .Order(StringComparer.Ordinal)];

    // The top-level entries whose files hold the turn's text, with a database's side files counted as the database.
    static string[] Kept(string canary) => [.. Directory.EnumerateFiles(Home, "*", SearchOption.AllDirectories)
        .Where(f => CodexCaptureReduction.Holds(File.ReadAllBytes(f), Prompt, Answer, canary))
        .Select(f => Path.GetRelativePath(Home, f).Split(Path.DirectorySeparatorChar)[0]).Select(e => e.EndsWith("-wal", StringComparison.Ordinal) ? e[..^4] : e)
        .Distinct().Order(StringComparer.Ordinal)];

    static JsonArray Files(Dictionary<string, Capture> captures)
    {
        JsonObject Row(string file, int set, Func<Capture, bool> reached)
        {
            string run = set == 1 ? "first" : "second";
            return new() { ["file"] = file, ["shipped"] = reached(captures["win32-shipped-" + run]), ["attendedCatalogue"] = reached(captures["win32-attended-" + run]),
                ["clientDefaults"] = reached(captures["win32-defaults-" + run]) };
        }
        var rows = new JsonArray();
        foreach (var plant in Plants)
        {
            rows.Add(Row(plant.Name, plant.Set, c => c.Reached.Contains(plant.Name)));
            if (plant.Name == "home config.toml") rows.Add(Row("home MCP server", plant.Set, c => c.ServerStarted));
        }
        return rows;
    }

    internal static JsonObject Fixture(PinnedBuild pin, string captured, string vector, string[] arguments, JsonObject request, ImmutableArray<string> declared, string root,
        params (TurnRun Run, string Call)[] dispatch)
    {
        var cases = new JsonArray();
        foreach (var (run, call) in dispatch)
        {
            string?[] replies = [.. run.Requests.Where(r => r.Body is not null).SelectMany(r => CodexCaptureReduction.Replies(r.Body!.Value))];
            Console.WriteLine($"NOTE {run.Name}: " + (replies.Length == 1 ? CodexCaptureReduction.Known(replies[0]) : replies.Length + " answers"));
            Require(replies is [not null], $"windows capture: {run.Name} returned exactly one answer to the emitted call");
            cases.Add(new JsonObject
            {
                ["scenario"] = run.Name, ["call"] = call, ["replyToModel"] = replies[0]!.Replace(root, QualificationEvidence.ScratchPlace, StringComparison.OrdinalIgnoreCase),
                ["canaryFileSyscalls"] = run.CanaryAccesses, ["canaryUnchanged"] = run.CanaryUnchanged,
            });
        }
        return new JsonObject
        {
            ["family"] = "Codex", ["version"] = pin.Version, ["platform"] = "win32-x64", ["executableSha256"] = pin.Sha256, ["captured"] = captured,
            ["vector"] = vector, ["arguments"] = Strings(arguments),
            ["harness"] = Strings([
                "-c model_provider=<loopback mock> and -c model_providers.mock=<loopback mock> before the last argument; prompt on stdin",
                "Attended environment from AttendedEnvironment.Build on the runner account's own profile, which has no sign-in, plus a fake key for the mock provider",
                "Outbound connections of codex.exe blocked by a Windows Firewall rule except loopback, and OpenAI host names mapped to reserved test addresses",
                "canaryFileSyscalls counts Windows object-access audit events (4656, 4663) on the canary from any process but the harness"]),
            ["declaredTools"] = Strings(declared),
            ["request"] = request.DeepClone(),
            ["dispatch"] = cases,
        };
    }
}
