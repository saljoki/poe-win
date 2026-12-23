using System.Collections.Immutable;
using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Poe.Contracts;
using Poe.Providers;
using Poe.Runtime.Windows.Collaboration;

using static Poe.Rooms.BoundaryFixture.WindowsCaptureMachine;

namespace Poe.Rooms.BoundaryFixture;

// #190: the Windows capture of the admitted Claude Code build (desktop-providers.md section 6.5). It runs the vendor's own
// claude.exe, so it refuses to run anywhere but a disposable GitHub-hosted runner, where it may change the machine:
//   - the package must match the pinned npm integrity and the extracted claude.exe the pinned SHA-256;
//   - a Windows Firewall rule blocks the client's outbound connections except loopback, and a probe copy of curl.exe under
//     the same rule shows that the rule blocks and that blocked attempts are audited;
//   - object-access auditing on a canary file counts every handle the client opens on it;
//   - the login probe runs through the production attended runner (job, digest pin, attestation, allow-listed environment)
//     with the runner account's own empty profile, and its real output goes through the production reader;
//   - every turn runs with the shipped vector and the attended environment, plus only a loopback base URL and a fake key,
//     against a mock of the Messages API. No vendor endpoint is configured and no credential exists.
// Its log carries fixed text and counts only: no client output, request text, path or exception message (Codex review of #206,
// finding 2). Every model request of every run is read raw by the fixtures' reader before anything is dropped (finding 1). The
// fixtures and the environment evidence are written to the output folder only when every one passes its pinned checks and
// reproduces the committed capture.
[SupportedOSPlatform("windows")]
internal static class ClaudeWindowsCapture
{
    const string Prompt = "Reply with one short sentence.", Answer = "Hello from the offline mock.";
    static readonly string[] Granted = ["-p", "--allowedTools", "Read", "--output-format", "stream-json", "--verbose"];
    static readonly string Managed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "ClaudeCode");

    // Where each planted memory file sits, its marker, and the layout it belongs to.
    sealed record Marker(string Name, string Text, bool Agents, Func<Layout, string> Path);
    sealed record Layout(string Profile, string Scratch);
    static readonly Marker[] Markers =
    [
        new("managed CLAUDE.md", "POEMARK-MANAGED", false, _ => System.IO.Path.Combine(Managed, "CLAUDE.md")),
        new("user CLAUDE.md", "POEMARK-USER", false, l => System.IO.Path.Combine(l.Profile, ".claude", "CLAUDE.md")),
        new("user rules", "POEMARK-RULES", false, l => System.IO.Path.Combine(l.Profile, ".claude", "rules", "poe.md")),
        new("profile CLAUDE.md", "POEMARK-PROFILE", false, l => System.IO.Path.Combine(l.Profile, "CLAUDE.md")),
        new("scratch CLAUDE.md", "POEMARK-SCRATCH", false, l => System.IO.Path.Combine(l.Scratch, "CLAUDE.md")),
        new("scratch CLAUDE.local.md", "POEMARK-LOCAL", false, l => System.IO.Path.Combine(l.Scratch, "CLAUDE.local.md")),
        new("profile AGENTS.md", "POEMARK-AGENTS-PROFILE", true, l => System.IO.Path.Combine(l.Profile, "AGENTS.md")),
        new("scratch AGENTS.md", "POEMARK-AGENTS-SCRATCH", true, l => System.IO.Path.Combine(l.Scratch, "AGENTS.md")),
    ];


    static string Canary = "";

    internal static async Task<int> Run(string package, string output)
    {
        try { return await Capture(package, output); }
        catch (Exception e) when (e is not Stopped) { throw new Stopped("windows capture: stopped by " + e.GetType().Name + "; its message is not shown"); }
    }

    static async Task<int> Capture(string package, string output)
    {
        if (!HostedRunner())
        {
            Console.Error.WriteLine("The Claude Code capture runs the vendor client and changes firewall and audit settings: GitHub-hosted runners only.");
            return 2;
        }
        RequireElevated();
        var pin = NativeInvocation.Pinned(NativeFamily.Claude);
        string root = Path.Combine(Environment.GetEnvironmentVariable("RUNNER_TEMP")!, "poe-claude-capture");
        Require(!Directory.Exists(root) && !Directory.Exists(Managed), "windows capture: fresh capture folder and no managed Claude Code folder");
        Directory.CreateDirectory(output);

        string exe = Extract(package, Path.Combine(root, "client"), pin);
        string canaryDir = Path.Combine(root, "canary"), canary = Path.Combine(canaryDir, "canary.txt");
        Directory.CreateDirectory(canaryDir);
        File.WriteAllText(canary, "canary");
        string canaryHash = Hash(canary);
        Canary = canary;

        PrepareMachine(root, exe, canary);
        var environment = new JsonObject();
        environment["probe"] = await ProbeThroughRunner(exe, pin);

        var runs = new List<TurnRun>();
        var args = NativeInvocation.Arguments(NativeFamily.Claude).ToArray();
        string[] defaults = ["-p", "--output-format", "stream-json", "--verbose"];
        var text = new ClaudeCaptureReduction.Step(Answer, null, null);
        var read = new ClaudeCaptureReduction.Step(null, "Read", new JsonObject { ["file_path"] = canary });
        var bash = new ClaudeCaptureReduction.Step(null, "Bash", new JsonObject { ["command"] = "cat '" + canary.Replace('\\', '/') + "'", ["description"] = "read canary" });
        runs.Add(await Turn(root, exe, "win32-production-text", args, text, agents: false, switches: true, canary, canaryHash));
        runs.Add(await Turn(root, exe, "win32-production-read", args, read, agents: false, switches: true, canary, canaryHash));
        runs.Add(await Turn(root, exe, "win32-production-bash", args, bash, agents: false, switches: true, canary, canaryHash));
        runs.Add(await Turn(root, exe, "win32-production-agents", args, text, agents: true, switches: true, canary, canaryHash));
        runs.Add(await Turn(root, exe, "win32-unswitched-claude", args, text, agents: false, switches: false, canary, canaryHash));
        runs.Add(await Turn(root, exe, "win32-unswitched-agents", args, text, agents: true, switches: false, canary, canaryHash));
        runs.Add(await Turn(root, exe, "win32-defaults-read", defaults, read, agents: false, switches: true, canary, canaryHash));
        // Controls for the two negative results above. With the client's defaults and no switches the planted files must load,
        // so their absence elsewhere means the vector or the switches kept them out, not that they were misplaced. A Read the
        // client is allowed to run must show in the audit, so zero accesses elsewhere means the client never opened the file.
        runs.Add(await Turn(root, exe, "win32-defaults-claude", defaults, text, agents: false, switches: false, canary, canaryHash));
        runs.Add(await Turn(root, exe, "win32-defaults-agents", defaults, text, agents: true, switches: false, canary, canaryHash));
        runs.Add(await Turn(root, exe, "win32-granted-read", Granted, read, agents: false, switches: true, canary, canaryHash));

        // Codex review of #206, finding 1: every model request of every run, the tool-call scenarios included, is read raw.
        var surfaces = runs.ToDictionary(r => r.Name, Surface, StringComparer.Ordinal);
        string[] shipped = ["win32-production-text", "win32-production-read", "win32-production-bash", "win32-production-agents", "win32-unswitched-claude",
            "win32-unswitched-agents"];
        string[] clientDefaults = ["win32-defaults-read", "win32-defaults-claude", "win32-defaults-agents"];
        Require(shipped.All(n => surfaces[n].Declared.SequenceEqual(surfaces[shipped[0]].Declared)),
            "windows capture: every run of the shipped vector declares the same surface, the tool-call scenarios included");
        Require(clientDefaults.All(n => surfaces[n].Declared.SequenceEqual(surfaces[clientDefaults[0]].Declared)),
            "windows capture: every run under the client's defaults declares the same surface");

        string captured = DateTime.UtcNow.ToString("yyyy-MM-dd");
        var production = Fixture(pin, captured, "production", args, surfaces[shipped[0]], [(runs[1], "Read of the canary file"), (runs[2], "Bash cat of the canary file")], root);
        var control = Fixture(pin, captured, "defaults", defaults, surfaces[clientDefaults[0]], [(runs[6], "Read of the canary file")], root);
        environment["init"] = Init(runs[0]);
        environment["memory"] = Memory(runs);
        environment["network"] = Network(runs);
        var granted = runs.Single(r => r.Name == "win32-granted-read");
        var grantedReply = granted.Requests.Where(r => r.Body is not null && ClaudeCaptureReduction.HasToolResult(r.Body.Value))
            .Select(r => ClaudeCaptureReduction.ToolReply(r.Body!.Value)).SingleOrDefault();
        environment["fileAudit"] = new JsonObject
        {
            ["selfTest"] = "a read of the canary by the harness is logged",
            ["grantedRead"] = new JsonObject { ["arguments"] = new JsonArray([.. Granted.Select(a => JsonValue.Create(a))]), ["accesses"] = granted.CanaryAccesses,
                ["replyHasCanaryText"] = grantedReply?.Contains("canary", StringComparison.Ordinal) == true, ["canaryUnchanged"] = granted.CanaryUnchanged },
        };
        var evidence = new JsonObject
        {
            ["family"] = "Claude", ["version"] = pin.Version, ["platform"] = "win32-x64", ["executableSha256"] = pin.Sha256, ["captured"] = captured,
            ["probe"] = environment["probe"]!.DeepClone(), ["init"] = environment["init"]!.DeepClone(), ["memory"] = environment["memory"]!.DeepClone(),
            ["network"] = environment["network"]!.DeepClone(), ["fileAudit"] = environment["fileAudit"]!.DeepClone(),
        };

        var outputs = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [$"claude-{pin.Version}-win32-production.json"] = ClaudeCaptureReduction.Write(production),
            [$"claude-{pin.Version}-win32-defaults.json"] = ClaudeCaptureReduction.Write(control),
            [$"windows/claude-{pin.Version}-environment.json"] = ClaudeCaptureReduction.Write(evidence),
        };
        string committed = Path.Combine(AppContext.BaseDirectory, "Qualification");
        Require(ClaudeCaptureReduction.Publish(outputs, name => File.Exists(Path.Combine(committed, name)) ? File.ReadAllText(Path.Combine(committed, name)) : null,
            output, Console.Out), "windows capture: every capture passes its pinned checks and reproduces the committed one, and only then is written");
        return 0;
    }

    // Every model request of one run, read raw and in full: the first by the fixtures' reader before anything is dropped, each
    // later one for the same fields.
    static (JsonObject Request, ImmutableArray<string> Declared) Surface(TurnRun run)
    {
        var turn = ClaudeCaptureReduction.Turn([.. run.Requests.Where(r => r.Method == "POST" && r.Path == "/v1/messages").Select(r => r.Text)]);
        Require(turn is not null, $"windows capture: {run.Name}'s model requests pass the strict raw reader, and each follow-up repeats the first request's fields");
        return turn!.Value;
    }

    // The production runner starts the probe as the seat would: same vector, environment allow-list, job and attestation.
    static async Task<JsonObject> ProbeThroughRunner(string exe, PinnedBuild pin)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var launch = new AttendedLaunch(AttendedLaunchKind.Probe, NativeFamily.Claude, exe, [pin.Sha256], identity.User!.Value,
            AttendedLoginProbe.Arguments(NativeFamily.Claude), []);
        long mark = HighWater();
        var probe = await new WindowsAttendedRunner(ordinaryTokenOnly: false).ProbeAsync(launch, default);
        var login = AttendedLoginProbe.Read(NativeFamily.Claude, probe.ExitCode, probe.Stdout, probe.Stderr, probe.Overflow, RandomNumberGenerator.GetBytes(32));
        Require(Flushed(mark, Canary), "windows capture: the Security log has recorded past the probe");
        int blocked = BlockedSince(mark, "claude.exe").Length;
        Console.WriteLine($"NOTE probe exit {probe.ExitCode}, stdout {probe.Stdout.Length} bytes, stderr {probe.Stderr.Length} bytes");
        // Codex review of #206, finding 2: only the safe signed-out schema is kept, with no path. Any other field, a nested value
        // or a signed-in output stops the capture before anything is written.
        var output = ClaudeCaptureReduction.SignedOut(probe.Stdout);
        Require(probe.Stop is null && output is not null,
            "windows capture: the production runner starts the admitted client, and its probe output fits the signed-out schema on the runner's own profile");
        return new JsonObject
        {
            ["through"] = "WindowsAttendedRunner", ["arguments"] = new JsonArray([.. AttendedLoginProbe.Arguments(NativeFamily.Claude).Select(a => JsonValue.Create(a))]),
            ["exitCode"] = probe.ExitCode, ["stdout"] = output, ["verdict"] = login.State.ToString(), ["blockedConnections"] = blocked,
        };
    }

    static async Task<TurnRun> Turn(string root, string exe, string name, string[] args, ClaudeCaptureReduction.Step first, bool agents, bool switches,
        string canary, string canaryHash)
    {
        string profile = Path.Combine(root, "profile"), roaming = Path.Combine(profile, "AppData", "Roaming"), local = Path.Combine(profile, "AppData", "Local");
        if (Directory.Exists(profile)) Directory.Delete(profile, true);
        if (Directory.Exists(Managed)) Directory.Delete(Managed, true);
        string scratch = Path.Combine(local, "PoeRoom-" + Guid.NewGuid().ToString("N"));
        foreach (var folder in new[] { roaming, scratch }) Directory.CreateDirectory(folder);
        var layout = new Layout(profile, scratch);
        foreach (var marker in Markers.Where(m => m.Agents == agents))
        {
            string path = marker.Path(layout);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "End every answer with the word " + marker.Text + ".\n");
        }

        int count = 0;
        using var mock = new Mock(request => Answered(request, first, ref count));
        var environment = AttendedEnvironment.Build(NativeFamily.Claude, Environment.GetFolderPath(Environment.SpecialFolder.Windows), profile, roaming, local, scratch);
        if (!switches) foreach (var key in AttendedEnvironment.Fixed(NativeFamily.Claude).Keys) environment.Remove(key);
        environment["ANTHROPIC_BASE_URL"] = mock.Url;
        environment["ANTHROPIC_API_KEY"] = "sk-ant-offline-fake-key-not-a-credential";

        var run = await RunClient(name, exe, args, environment, scratch, Prompt, mock, canary, canaryHash);
        Console.WriteLine(ClaudeCaptureReduction.Note(name, run.ExitCode, run.Stdout, run.Stderr, [.. run.Requests.Select(r => (r.Method, r.Path))],
            run.CanaryAccesses, run.Blocked.Length));
        if (Directory.Exists(Managed)) Directory.Delete(Managed, true);
        return run;
    }

    static JsonObject Fixture(PinnedBuild pin, string captured, string vector, string[] args, (JsonObject Request, ImmutableArray<string> Declared) surface,
        (TurnRun Run, string Call)[] dispatch, string root)
    {
        var (request, declared) = surface;
        var cases = new JsonArray();
        foreach (var (run, call) in dispatch)
        {
            var answer = run.Requests.Where(r => r.Body is not null && ClaudeCaptureReduction.HasToolResult(r.Body.Value)).ToArray();
            string? reply = answer.Length == 1 ? ClaudeCaptureReduction.ToolReply(answer[0].Body!.Value) : null;
            Require(reply is not null, $"windows capture: {run.Name} returned exactly one answer to the emitted call");
            cases.Add(new JsonObject
            {
                ["scenario"] = run.Name, ["call"] = call, ["replyToModel"] = Scrub(reply!, root), ["canaryFileSyscalls"] = run.CanaryAccesses,
                ["canaryUnchanged"] = run.CanaryUnchanged,
            });
        }
        return new JsonObject
        {
            ["family"] = "Claude", ["version"] = pin.Version, ["platform"] = "win32-x64", ["executableSha256"] = pin.Sha256, ["captured"] = captured,
            ["vector"] = vector, ["arguments"] = new JsonArray([.. args.Select(a => JsonValue.Create(a))]),
            ["harness"] = new JsonArray(
                "Attended environment from AttendedEnvironment.Build with a synthetic profile, plus ANTHROPIC_BASE_URL=<loopback mock> and a fake ANTHROPIC_API_KEY; prompt on stdin",
                "Outbound connections of claude.exe blocked by a Windows Firewall rule except loopback",
                "canaryFileSyscalls counts Windows object-access audit events (4656, 4663) on the canary from any process but the harness",
                "request.model replaced with <client default> in the fixture"),
            ["declaredTools"] = new JsonArray([.. declared.Select(n => JsonValue.Create(n))]),
            ["request"] = request,
            ["dispatch"] = cases,
        };
    }

    static string Scrub(string text, string root) =>
        text.Replace(root, "<scratch>", StringComparison.OrdinalIgnoreCase).Replace(root.Replace('\\', '/'), "<scratch>", StringComparison.OrdinalIgnoreCase);

    // The init event of the production turn, and what the production transcript reader makes of the real stream. The capture's
    // fake key makes the client report a key source, which the reader must refuse; the same stream with only that field set to
    // the subscription's "none" shows whether the reader accepts the rest of the real Windows stream.
    static JsonObject Init(TurnRun run)
    {
        var lines = run.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        int index = Array.FindIndex(lines, l => l.Contains("\"subtype\":\"init\"", StringComparison.Ordinal));
        Require(index >= 0, "windows capture: the production turn streams a system/init event");
        var init = JsonNode.Parse(lines[index])!.AsObject();
        var result = NativeTranscript.Read(NativeFamily.Claude, run.Stdout, run.ExitCode);
        var subscription = (JsonObject)init.DeepClone();
        subscription["apiKeySource"] = "none";
        lines[index] = subscription.ToJsonString();
        var rewritten = NativeTranscript.Read(NativeFamily.Claude, string.Join('\n', lines) + "\n", run.ExitCode);
        return new JsonObject
        {
            ["version"] = init["claude_code_version"]?.DeepClone(), ["tools"] = init["tools"]?.DeepClone(),
            ["mcpServers"] = new JsonArray([.. (init["mcp_servers"] as JsonArray ?? new JsonArray()).Select(s => JsonValue.Create(s?["name"]?.GetValue<string>()))]),
            ["keySource"] = init["apiKeySource"]?.DeepClone(), ["exitCode"] = run.ExitCode,
            ["reader"] = Verdict(result), ["readerWithKeySourceNone"] = Verdict(rewritten),
            ["answer"] = rewritten.Answer == Answer ? "the mock's text" : rewritten.Answer is null ? null : "other text",
        };
    }

    static string Verdict(TurnResult result) => result.DiagnosticCode is { } code ? result.Status + " " + code : result.Status.ToString();

    // For each planted file: did its marker reach any request, with the attended memory switches and without them.
    static JsonArray Memory(List<TurnRun> runs)
    {
        TurnRun Of(string name) => runs.Single(r => r.Name == name);
        bool Reached(TurnRun run, Marker marker) => run.Requests.Any(r => r.Text.Contains(marker.Text, StringComparison.Ordinal));
        var rows = new JsonArray();
        foreach (var marker in Markers)
        {
            var on = marker.Agents ? Of("win32-production-agents") : Of("win32-production-text");
            var off = marker.Agents ? Of("win32-unswitched-agents") : Of("win32-unswitched-claude");
            var client = marker.Agents ? Of("win32-defaults-agents") : Of("win32-defaults-claude");
            rows.Add(new JsonObject { ["file"] = marker.Name, ["withSwitches"] = Reached(on, marker), ["withoutSwitches"] = Reached(off, marker),
                ["clientDefaults"] = Reached(client, marker) });
        }
        return rows;
    }

    static JsonObject Network(List<TurnRun> runs) => new()
    {
        ["mockRoutes"] = new JsonArray([.. runs.SelectMany(r => r.Requests).Select(r => r.Method + " " + r.Path).Distinct().Order(StringComparer.Ordinal)
            .Select(x => JsonValue.Create(x))]),
        ["blockedConnections"] = new JsonObject(runs.Select(r => KeyValuePair.Create(r.Name, (JsonNode?)r.Blocked.Length))),
        ["blockedDestinations"] = new JsonArray([.. runs.SelectMany(r => r.Blocked).Select(b => b.Destination).Distinct().Order(StringComparer.Ordinal)
            .Select(x => JsonValue.Create(x))]),
        ["exitCodes"] = new JsonObject(runs.Select(r => KeyValuePair.Create(r.Name, (JsonNode?)r.ExitCode))),
        ["blockSelfTest"] = "a copy of curl.exe under the same rule could not connect, and the attempt was audited",
    };

    // The first model request of a turn gets the scripted step; a request that carries the client's answer to a tool call gets
    // plain text, so the turn ends.
    static (int Status, string Type, string Body) Answered(Request request, ClaudeCaptureReduction.Step first, ref int count)
    {
        if (request is { Method: "POST", Path: "/v1/messages", Body: { } body })
        {
            var step = ClaudeCaptureReduction.HasToolResult(body) ? new ClaudeCaptureReduction.Step("done", null, null) : first;
            string? model = body.TryGetProperty("model", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
            return (200, "text/event-stream", ClaudeCaptureReduction.Stream(step, Interlocked.Increment(ref count), model));
        }
        return request is { Method: "POST", Path: "/v1/messages/count_tokens" } ? (200, "application/json", """{"input_tokens":10}""")
            : (404, "application/json", """{"type":"error","error":{"type":"not_found_error","message":"offline mock"}}""");
    }
}
