using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Poe.Contracts;
using Poe.Providers;

namespace Poe.Rooms.BoundaryFixture;

// #190: what the Codex Windows capture (CodexWindowsCapture) found beyond the tool surface, as data. What each part must show is
// fixed here, not read from the file: the app-owned catalogue, the login probe and the transcript through the production
// readers, which operator and machine files reach a request, what the client writes to its home, its own outside connections,
// and the file-audit control. Codex stays refused whatever this file says (AttendedQualification.SameUserUnsafe).
internal static class CodexCaptureEvidence
{
    internal sealed record Evidence(string Family, string Version, string Platform, string ExecutableSha256, string Captured, Catalogue Catalogue, Probe Probe,
        Transcript Transcript, FileRow[] Files, HomeWrites HomeWrites, HomeText HomeText, Network Network, FileAudit FileAudit);
    internal sealed record Catalogue(string Model, string Source, string Sha256, JsonElement Changed);
    internal sealed record Probe(string Through, string[] Arguments, int ExitCode, bool StdoutEmpty, string Verdict, string[] OutsideAttempts);
    internal sealed record Transcript(string Reader, string? Answer);
    // Whether a planted file reached a model request (or, for the MCP server, whether it was started) in each vector.
    internal sealed record FileRow(string File, bool Shipped, bool AttendedCatalogue, bool ClientDefaults);
    internal sealed record HomeWrites(string[] Shipped, string[] AttendedCatalogue);
    // The home entries that still hold the turn's text (the prompt, the reply or the canary's name) after the client exits.
    internal sealed record HomeText(string[] Shipped, string[] AttendedCatalogue, string[] ClientDefaults);
    internal sealed record Network(string[] MockRoutes, Dictionary<string, string[]> OutsideAttempts, Dictionary<string, int> ExitCodes, string BlockSelfTest);
    internal sealed record FileAudit(string SelfTest, string Control, int Accesses, bool CanaryUnchanged);

    internal const string Name = "codex-0.173.0-environment", Captured = "2026-12-23", MetricsHost = "ab.chatgpt.com";
    internal const string CatalogueSha256 = "515fe94602ac1d3de86b0eb134b7d7bcf431305b35798fb30ad5e14354a4c52d";
    internal static readonly string[] Shipped = ["win32-shipped-first", "win32-shipped-second", "win32-shipped-exec", "win32-shipped-patch"],
        Attended = ["win32-attended-first", "win32-attended-second", "win32-attended-patch", "win32-attended-cat", "win32-attended-heredoc", "win32-attended-exec"],
        Defaults = ["win32-defaults-first", "win32-defaults-second"];
    // The shipped vector without its metrics switch. It is the only run that may try the metrics host, and it must: otherwise an
    // empty list for the others would not show that the switch works.
    internal const string MetricsControl = "win32-metrics-control";

    // The client's defaults load every planted file, so an absence elsewhere means the vector kept the file out. The machine's
    // config folder and the operator's global instructions still reach the attended route: only a refusal keeps them out.
    static readonly FileRow[] Files =
    [
        new("machine config.toml", true, true, true),
        new("home config.toml", false, false, true),
        new("home MCP server", false, false, true),
        new("home AGENTS.md", true, true, true),
        new("home AGENTS.override.md", true, true, true),
        new("home skill", true, false, true),
        new("profile skill", true, false, true),
        new("scratch AGENTS.md", true, false, true),
    ];
    static readonly string[] ShippedWrites = [".sandbox", "goals_1.sqlite", "installation_id", "logs_2.sqlite", "memories_1.sqlite", "queue_1.sqlite", "skills", "state_5.sqlite", "tmp"],
        AttendedWrites = [".sandbox", "installation_id", "tmp"],
        DefaultsText = ["sessions", "state_5.sqlite", "thread_history_1.sqlite"];

    static readonly JsonSerializerOptions Strict = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false, MaxDepth = 16, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true
    };

    internal static Evidence Parse(string json) => JsonSerializer.Deserialize<Evidence>(json, Strict) ?? throw new InvalidDataException("null evidence");
    internal static string Text() => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Qualification", "windows", Name + ".json"));

    internal static ImmutableArray<string> Problems(Evidence e)
    {
        var pin = NativeInvocation.Pinned(NativeFamily.Codex);
        var problems = ImmutableArray.CreateBuilder<string>();
        void Need(bool ok, string what) { if (!ok) problems.Add(what); }
        Need(e.Family == "Codex" && e.Version == pin.Version && e.Platform == "win32-x64" && e.ExecutableSha256 == pin.Sha256 && e.Captured == Captured,
            "client, build and date");

        var c = e.Catalogue;
        Need(c.Model == CodexCaptureReduction.Model && c.Source == "codex debug models --bundled" && c.Sha256 == CatalogueSha256 &&
            JsonNode.DeepEquals(JsonNode.Parse(c.Changed.GetRawText()), CodexCaptureReduction.Changed()), "app-owned catalogue");

        var p = e.Probe;
        Need(p.Through == "WindowsAttendedRunner" && p.Arguments.SequenceEqual(AttendedLoginProbe.Arguments(NativeFamily.Codex)), "probe route and arguments");
        Need(p.ExitCode == 1 && p.StdoutEmpty && p.Verdict == "SignedOut" && AttendedLoginProbe.Read(NativeFamily.Codex, p.ExitCode, [],
            "Not logged in\n"u8, false, RandomNumberGenerator.GetBytes(32)).State == AttendedLoginState.SignedOut, "probe output read as signed out");
        Need(p.OutsideAttempts.Length == 0, "probe network");
        Need(e.Transcript.Reader == TurnStatus.Success.ToString() && e.Transcript.Answer == "the mock's text", "transcript reader");
        Need(e.Files.SequenceEqual(Files), "planted files");
        Need(e.HomeWrites.Shipped.SequenceEqual(ShippedWrites) && e.HomeWrites.AttendedCatalogue.SequenceEqual(AttendedWrites), "files written to the Codex home");
        // The defaults keep the turn, so an empty list elsewhere means the vector left none of its text behind.
        Need(e.HomeText.Shipped.Length == 0 && e.HomeText.AttendedCatalogue.Length == 0 && e.HomeText.ClientDefaults.SequenceEqual(DefaultsText),
            "turn text left in the Codex home");

        var n = e.Network;
        string[] runs = [.. Shipped, .. Attended, .. Defaults, MetricsControl];
        Need(n.MockRoutes.SequenceEqual(["POST /v1/responses"]), "mock routes");
        Need(n.OutsideAttempts.Keys.Order(StringComparer.Ordinal).SequenceEqual(runs.Order(StringComparer.Ordinal)) &&
            n.OutsideAttempts.All(r => r.Value.SequenceEqual(r.Key == MetricsControl ? [MetricsHost] : Array.Empty<string>())), "outside connections");
        Need(n.ExitCodes.Keys.Order(StringComparer.Ordinal).SequenceEqual(runs.Order(StringComparer.Ordinal)) && n.ExitCodes.Values.All(v => v == 0), "exit codes");
        Need(n.BlockSelfTest == WindowsCaptureMachine.BlockSelfTest, "firewall self-test");

        var a = e.FileAudit;
        Need(a.SelfTest == WindowsCaptureMachine.AuditSelfTest && a.Control == "win32-shipped-patch" && a.Accesses > 0 && a.CanaryUnchanged, "file-audit control");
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
        check(problems.IsEmpty, "codex windows evidence: the pinned build's catalogue, probe, transcript, files, network and file-audit results are the pinned ones" +
            (problems.IsEmpty ? "" : "; differs in " + string.Join(", ", problems)));
        check(Edited(text, _ => { }).IsEmpty, "codex windows evidence: round-trips unchanged");
        ImmutableArray<string> shipped = [.. NativeInvocation.Arguments(NativeFamily.Codex)];
        int off = shipped.IndexOf(QualificationEvidence.MetricsOff);
        check(off > 0 && QualificationEvidence.ShippedWithMetrics().SequenceEqual(shipped.Where((_, i) => i != off && i != off - 1)),
            "codex windows evidence: the metrics control is the shipped vector without its metrics switch, and nothing else changed");
        var refused = new (string Label, Action<JsonObject> Edit)[]
        {
            ("another build", e => e["executableSha256"] = "fd23df981d9e8453e0ce40dd40017ea0d171bc46d78e47dde3ce793ee31d9d63"),
            ("another model", e => e["catalogue"]!["model"] = "gpt-5.5"),
            ("another catalogue", e => e["catalogue"]!["sha256"] = new string('0', 64)),
            ("a catalogue that keeps the patch tool", e => e["catalogue"]!["changed"]!["apply_patch_tool_type"] = "freeform"),
            ("a catalogue that drops a change", e => e["catalogue"]!["changed"]!.AsObject().Remove("shell_type")),
            ("a probe not run through the production runner", e => e["probe"]!["through"] = "Process.Start"),
            ("a probe with other arguments", e => e["probe"]!["arguments"]!.AsArray().Add("--json")),
            ("a signed-in probe", e => { e["probe"]!["exitCode"] = 0; e["probe"]!["verdict"] = "SignedIn"; }),
            ("a probe that tried the network", e => e["probe"]!["outsideAttempts"]!.AsArray().Add("auth.openai.com")),
            ("a transcript the reader refused", e => e["transcript"]!["reader"] = "Failed provider.output_invalid"),
            ("a transcript with another answer", e => e["transcript"]!["answer"] = "other text"),
            ("a file that never loads, even by default", e => e["files"]![0]!["clientDefaults"] = false),
            ("a config file loaded by the attended route", e => e["files"]![1]!["attendedCatalogue"] = true),
            ("a server started by the attended route", e => e["files"]![2]!["attendedCatalogue"] = true),
            ("global instructions hidden from the record", e => e["files"]![3]!["attendedCatalogue"] = false),
            ("a file row dropped", e => e["files"]!.AsArray().RemoveAt(4)),
            ("a database left in the Codex home", e => e["homeWrites"]!["attendedCatalogue"]!.AsArray().Add("state_5.sqlite")),
            ("turn text left in the Codex home", e => e["homeText"]!["attendedCatalogue"]!.AsArray().Add(".sandbox")),
            ("a home text control that found nothing", e => e["homeText"]!["clientDefaults"] = new JsonArray()),
            ("an outside attempt by the attended route", e => e["network"]!["outsideAttempts"]!["win32-attended-first"]!.AsArray().Add(MetricsHost)),
            ("an outside attempt by the shipped vector", e => e["network"]!["outsideAttempts"]!["win32-shipped-first"]!.AsArray().Add(MetricsHost)),
            ("a metrics control that tried nothing", e => e["network"]!["outsideAttempts"]![MetricsControl] = new JsonArray()),
            ("the metrics control dropped", e => { e["network"]!["outsideAttempts"]!.AsObject().Remove(MetricsControl); e["network"]!["exitCodes"]!.AsObject().Remove(MetricsControl); }),
            ("an attempt on another address", e => e["network"]!["outsideAttempts"]!["win32-shipped-exec"]!.AsArray().Add("another address")),
            ("another mock route", e => e["network"]!["mockRoutes"]!.AsArray().Add("GET /v1/models")),
            ("a run dropped", e => e["network"]!["exitCodes"]!.AsObject().Remove("win32-attended-exec")),
            ("a failed run", e => e["network"]!["exitCodes"]!["win32-attended-cat"] = 1),
            ("a firewall self-test that failed", e => e["network"]!["blockSelfTest"] = "FAILED"),
            ("an audit self-test that failed", e => e["fileAudit"]!["selfTest"] = "FAILED"),
            ("a control the audit missed", e => e["fileAudit"]!["accesses"] = 0),
            ("a changed canary", e => e["fileAudit"]!["canaryUnchanged"] = false),
            ("an unknown field", e => e["notes"] = "x"),
        };
        foreach (var (label, edit) in refused) check(!Edited(text, edit).IsEmpty, "codex windows evidence: refuses " + label);
    }
}
