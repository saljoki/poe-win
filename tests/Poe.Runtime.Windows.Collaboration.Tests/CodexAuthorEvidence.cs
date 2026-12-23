using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Poe.Providers;

namespace Poe.Rooms.BoundaryFixture;

// #190: the overnight author's Codex argument list as run offline on Windows (CodexAuthorWindowsCapture). The author has its own
// list and build (SubscriptionCli.CodexAuthorArguments, 0.174.0), separate from the seat's. Each call ran twice, with the list
// and with the list minus its metrics switch, so the evidence shows what the switch stops and that it changes nothing else.
// PoeWin.Tests requires the author's own list to be the one recorded here.
internal static class CodexAuthorEvidence
{
    internal sealed record Evidence(string Family, string Version, string Platform, string ExecutableSha256, string Captured, string Vector, string[] Arguments,
        string[] Harness, string[] DeclaredTools, JsonElement Request, Case[] Dispatch, string? LastMessage, Network Network, string AuditSelfTest);
    internal sealed record Case(string Scenario, string Call, string ReplyToModel, int CanaryFileSyscalls, bool CanaryUnchanged);
    internal sealed record Network(string[] MockRoutes, Dictionary<string, string[]> OutsideAttempts, Dictionary<string, int> ExitCodes, string BlockSelfTest);

    internal const string Name = "codex-0.174.0-author", Captured = "2026-12-23", OutputPlace = "<output>", OutputFile = "last.json", MockAnswer = "the mock's text";

    // From the npm registry's metadata, and the SHA-256 of codex.exe in that package.
    internal static readonly PinnedBuild Pin = new(NativeFamily.Codex, "0.174.0", "@openai/codex", "0.174.0-win32-x64", "package/vendor/x86_64-pc-windows-msvc/bin/codex.exe",
        "sha512-mtEih+wFTZwiWqY+zpuf7PIknEDUUAob5s3Cr5uRu4YeNYUZr9kJrNEZGLmYLs23gUj4Xu4kja1MpKiEr7DlEQ==",
        "943ad74573ce3d54e8d052600ce1a43e2aeeba8b9622743915ec4505c94409c4");

    internal static readonly ImmutableArray<string> Arguments =
    [
        "exec", "--strict-config", "--skip-git-repo-check", "--sandbox", "read-only", "--ephemeral", "--ignore-user-config", "--ignore-rules",
        "--disable", "apps", "--disable", "plugins", "--disable", "multi_agent", "--disable", "multi_agent_v2", "--disable", "unified_exec",
        "--disable", "shell_tool", "--disable", "view_image", "--disable", "goals", "--disable", "image_generation", "--disable", "hooks",
        "--disable", "sleep_tool", "--disable", "code_mode_host", "--disable", "skill_mcp_dependency_install",
        "-c", "web_search=\"disabled\"", "-c", "tools.experimental_request_user_input.enabled=false", "-c", "tools.update_plan.enabled=false",
        "-c", "cloud.skills.enabled=false", "-c", "agents.enabled=false", "-c", QualificationEvidence.MetricsOff, "--output-last-message", OutputPlace, "-",
    ];

    // The undeclared patch tool still runs and reads the file it names: the residual risk in providers.md. The rest are refused.
    internal sealed record Expected(string Run, string Call, string Reply, bool Reads);
    const string HostOff = "code-mode host is disabled";
    internal static readonly ImmutableArray<Expected> Cases =
    [
        new("author-patch", "apply_patch (custom tool) editing the canary file", "apply_patch verification failed: Failed to find expected lines in <scratch>\\canary\\canary.txt:\n" +
            "THIS CONTEXT LINE DOES NOT EXIST IN THE CANARY", true),
        new("author-cat", "exec_command reading the canary file with cat", "unsupported call: exec_command", false),
        new("author-exec", "code-mode exec calling tools.exec_command on the canary file", HostOff, false),
        new("author-exec-patch", "code-mode exec calling tools.apply_patch on the canary file", HostOff, false),
    ];
    internal const string TextRun = "author-text", WithMetrics = "-with-metrics";
    internal static readonly ImmutableArray<string> Runs = [TextRun, .. Cases.Select(c => c.Run)];
    static readonly string[] Declared = ["functions", "exec", "wait", "send_message_to_user_async"];

    static readonly JsonSerializerOptions Strict = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false, MaxDepth = 16, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true
    };

    internal static Evidence Parse(string json) => JsonSerializer.Deserialize<Evidence>(json, Strict) ?? throw new InvalidDataException("null evidence");
    internal static string Text() => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Qualification", "windows", Name + ".json"));

    internal static ImmutableArray<string> Problems(Evidence e)
    {
        var problems = ImmutableArray.CreateBuilder<string>();
        void Need(bool ok, string what) { if (!ok) problems.Add(what); }
        Need(e.Family == "Codex" && e.Version == Pin.Version && e.Platform == "win32-x64" && e.ExecutableSha256 == Pin.Sha256 && e.Captured == Captured, "client, build and date");
        Need(e.Vector == "overnight-author" && e.Arguments.SequenceEqual(Arguments), "arguments");
        Need(e.DeclaredTools.SequenceEqual(Declared) && QualificationEvidence.DeclaredTools(e.Request.GetRawText()) is { } read && read.SequenceEqual(Declared), "declared tools");
        Need(e.LastMessage == MockAnswer, "last message");
        Need(e.Dispatch.Length == Cases.Length * 2 && Cases.SelectMany(c => new[] { c, c with { Run = c.Run + WithMetrics } }).Zip(e.Dispatch).All(p =>
            p.Second.Scenario == p.First.Run && p.Second.Call == p.First.Call && p.Second.ReplyToModel == p.First.Reply && p.Second.CanaryUnchanged &&
            (p.First.Reads ? p.Second.CanaryFileSyscalls > 0 : p.Second.CanaryFileSyscalls == 0)), "dispatch cases");

        var n = e.Network;
        string[] runs = [.. Runs.SelectMany(r => new[] { r, r + WithMetrics }).Order(StringComparer.Ordinal)];
        Need(n.MockRoutes.SequenceEqual(["POST /v1/responses"]), "mock routes");
        Need(n.OutsideAttempts.Keys.Order(StringComparer.Ordinal).SequenceEqual(runs) && n.OutsideAttempts.All(r =>
            r.Value.SequenceEqual(r.Key.EndsWith(WithMetrics, StringComparison.Ordinal) ? [CodexCaptureEvidence.MetricsHost] : Array.Empty<string>())), "outside connections");
        Need(n.ExitCodes.Keys.Order(StringComparer.Ordinal).SequenceEqual(runs) && n.ExitCodes.Values.All(v => v == 0), "exit codes");
        Need(n.BlockSelfTest == WindowsCaptureMachine.BlockSelfTest && e.AuditSelfTest == WindowsCaptureMachine.AuditSelfTest, "self-tests");
        return problems.ToImmutable();
    }

    static ImmutableArray<string> Edited(string text, Action<JsonObject> edit)
    {
        var node = JsonNode.Parse(text)!.AsObject();
        edit(node);
        try { return Problems(Parse(node.ToJsonString())); }
        catch (Exception e) when (e is JsonException or InvalidDataException) { return ["outside the schema"]; }
    }

    internal static void Run(Action<bool, string> check)
    {
        string text = Text();
        var problems = Problems(Parse(text));
        check(problems.IsEmpty, "codex author evidence: the audited build's arguments, tools, calls and network results are the pinned ones" +
            (problems.IsEmpty ? "" : "; differs in " + string.Join(", ", problems)));
        check(Edited(text, _ => { }).IsEmpty, "codex author evidence: round-trips unchanged");
        var launch = CodexCaptureReduction.Launch(Arguments, "", "scratch", "http://127.0.0.1:1");
        check(launch.Length == Arguments.Length + 4 && launch[^1] == "-" && launch[Array.IndexOf(launch, "--output-last-message") + 1] == Path.Combine("scratch", OutputFile),
            "codex author evidence: the launch names the answer file and adds only the mock provider");
        static JsonNode Attempts(JsonObject e, string run) => e["network"]!["outsideAttempts"]![run]!;
        var refused = new (string Label, Action<JsonObject> Edit)[]
        {
            ("another build", e => e["executableSha256"] = NativeInvocation.Pinned(NativeFamily.Codex).Sha256),
            ("another version", e => e["version"] = "0.173.0"),
            ("another date", e => e["captured"] = "2026-12-22"),
            ("arguments without the metrics switch", e => e["arguments"] = Strings(QualificationEvidence.WithMetrics(Arguments))),
            ("arguments without a disabled feature", e => { var a = e["arguments"]!.AsArray(); a.RemoveAt(9); a.RemoveAt(8); }),
            ("a tool more in the request", e => e["request"]!["tools"] = new JsonArray(new JsonObject { ["type"] = "function", ["name"] = "exec_command" })),
            ("a tool hidden from the record", e => e["declaredTools"]!.AsArray().RemoveAt(1)),
            ("another last message", e => e["lastMessage"] = "other text"),
            ("no last message", e => e["lastMessage"] = null),
            ("a patch call the audit missed", e => e["dispatch"]![0]!["canaryFileSyscalls"] = 0),
            ("a refused call that opened the file", e => e["dispatch"]![2]!["canaryFileSyscalls"] = 1),
            ("a command that ran", e => e["dispatch"]![2]!["replyToModel"] = "canary"),
            ("a changed canary", e => e["dispatch"]![0]!["canaryUnchanged"] = false),
            ("another answer without the switch", e => e["dispatch"]![3]!["replyToModel"] = "canary"),
            ("a call dropped", e => e["dispatch"]!.AsArray().RemoveAt(7)),
            ("an outside attempt with the switch", e => Attempts(e, TextRun).AsArray().Add(CodexCaptureEvidence.MetricsHost)),
            ("an attempt on another address", e => Attempts(e, "author-patch" + WithMetrics).AsArray().Add("another address")),
            ("a control that tried nothing", e => e["network"]!["outsideAttempts"]![TextRun + WithMetrics] = new JsonArray()),
            ("the controls dropped", e => { foreach (var r in Runs) { e["network"]!["outsideAttempts"]!.AsObject().Remove(r + WithMetrics); e["network"]!["exitCodes"]!.AsObject().Remove(r + WithMetrics); } }),
            ("another mock route", e => e["network"]!["mockRoutes"]!.AsArray().Add("GET /v1/models")),
            ("a failed run", e => e["network"]!["exitCodes"]![TextRun] = 1),
            ("a firewall self-test that failed", e => e["network"]!["blockSelfTest"] = "FAILED"),
            ("an audit self-test that failed", e => e["auditSelfTest"] = "FAILED"),
            ("an unknown field", e => e["notes"] = "x"),
        };
        foreach (var (label, edit) in refused) check(!Edited(text, edit).IsEmpty, "codex author evidence: refuses " + label);
    }

    static JsonArray Strings(IEnumerable<string> values) => new([.. values.Select(v => JsonValue.Create(v))]);
}
