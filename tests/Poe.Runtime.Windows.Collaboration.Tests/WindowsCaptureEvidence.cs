using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Poe.Contracts;
using Poe.Providers;

namespace Poe.Rooms.BoundaryFixture;

// #190: what the Windows capture (ClaudeWindowsCapture) found beyond the tool surface, as data. What each part must show is
// fixed here, not read from the file: the probe's real output through the production reader, the init and the transcript
// reader's verdicts, which planted memory files reach a request, the network, and the file-audit control.
internal static class WindowsCaptureEvidence
{
    internal sealed record Evidence(string Family, string Version, string Platform, string ExecutableSha256, string Captured, Probe Probe, Init Init,
        MemoryRow[] Memory, Network Network, FileAudit FileAudit);
    internal sealed record Probe(string Through, string[] Arguments, int ExitCode, ProbeOutput Stdout, string Verdict, int BlockedConnections);
    // The signed-out probe reduced by ClaudeCaptureReduction.SignedOut: the names of its fields, and the values of the fields that
    // hold a flag, null or a word. No folder path or identity value is kept (Codex review of #206, finding 2).
    internal sealed record ProbeOutput(string[] Fields, bool LoggedIn, string AuthMethod, string ApiProvider, bool AnalyticsDisabled,
        string? LoginExpiresAt, bool ConsoleProfileSignInOffered);
    internal sealed record Init(string Version, string[] Tools, string[] McpServers, string KeySource, int ExitCode, string Reader,
        string ReaderWithKeySourceNone, string? Answer);
    internal sealed record MemoryRow(string File, bool WithSwitches, bool WithoutSwitches, bool ClientDefaults);
    internal sealed record Network(string[] MockRoutes, Dictionary<string, int> BlockedConnections, string[] BlockedDestinations,
        Dictionary<string, int> ExitCodes, string BlockSelfTest);
    internal sealed record FileAudit(string SelfTest, GrantedRead GrantedRead);
    internal sealed record GrantedRead(string[] Arguments, int Accesses, bool ReplyHasCanaryText, bool CanaryUnchanged);

    internal const string Name = "claude-2.1.335-environment", Captured = "2026-12-18";
    static readonly string[] Runs = ["win32-production-text", "win32-production-read", "win32-production-bash", "win32-production-agents",
        "win32-unswitched-claude", "win32-unswitched-agents", "win32-defaults-read", "win32-defaults-claude", "win32-defaults-agents", "win32-granted-read"];
    static readonly string[] Files = ["managed CLAUDE.md", "user CLAUDE.md", "user rules", "profile CLAUDE.md", "scratch CLAUDE.md",
        "scratch CLAUDE.local.md", "profile AGENTS.md", "scratch AGENTS.md"];
    // The shipped vector without the attended switches still loads the managed memory file, as on Linux (section 5.3).
    static readonly string[] LoadedWithoutSwitches = ["managed CLAUDE.md"];
    // The fields the admitted build's signed-out probe printed on the runner. Another field, an identity field among them, is
    // never written: the capture refuses it before writing anything.
    static readonly string[] ProbeFields = ["analyticsDisabled", "apiProvider", "authMethod", "configDirectory", "consoleProfileSignInOffered", "loggedIn",
        "loginExpiresAt", "projectsDirectory"];

    static readonly JsonSerializerOptions Strict = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false, MaxDepth = 16, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true
    };

    internal static Evidence Parse(string json) => JsonSerializer.Deserialize<Evidence>(json, Strict) ?? throw new InvalidDataException("null evidence");

    internal static string Text() => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Qualification", "windows", Name + ".json"));

    internal static ImmutableArray<string> Problems(Evidence e)
    {
        var pin = NativeInvocation.Pinned(NativeFamily.Claude);
        var problems = ImmutableArray.CreateBuilder<string>();
        void Need(bool ok, string what) { if (!ok) problems.Add(what); }
        Need(e.Family == "Claude" && e.Version == pin.Version && e.Platform == "win32-x64" && e.ExecutableSha256 == pin.Sha256 && e.Captured == Captured,
            "client, build and date");

        var p = e.Probe;
        Need(p.Through == "WindowsAttendedRunner" && p.Arguments.SequenceEqual(AttendedLoginProbe.Arguments(NativeFamily.Claude)), "probe route and arguments");
        var o = p.Stdout;
        byte[] stdout = ClaudeCaptureReduction.Reread(JsonSerializer.SerializeToNode(o, Strict)!.AsObject());
        Need(p.ExitCode == 1 && !o.LoggedIn && p.Verdict == "SignedOut" &&
            AttendedLoginProbe.Read(NativeFamily.Claude, p.ExitCode, stdout, [], false, RandomNumberGenerator.GetBytes(32)).State == AttendedLoginState.SignedOut,
            "probe output read as signed out");
        Need(o.Fields.SequenceEqual(ProbeFields), "probe fields");
        Need(o.AuthMethod == "none" && o.ApiProvider == "firstParty" && o.AnalyticsDisabled && o.LoginExpiresAt is null && o.ConsoleProfileSignInOffered,
            "probe values");
        Need(p.BlockedConnections == 0, "probe network");

        var i = e.Init;
        Need(i.Version == pin.Version && i.Tools.All(t => NativeInvocation.ClaudeAcceptedTools.Contains(t)) && i.McpServers.Length == 0 && i.ExitCode == 0,
            "init tools and MCP servers");
        Need(i.KeySource == "ANTHROPIC_API_KEY" && i.Reader == TurnStatus.Failed + " provider.client_unverified", "reader refuses the capture's key source");
        Need(i.ReaderWithKeySourceNone == TurnStatus.Success.ToString() && i.Answer == "the mock's text", "reader accepts the real stream otherwise");

        Need(e.Memory.Select(m => m.File).SequenceEqual(Files), "planted memory files");
        Need(e.Memory.All(m => !m.WithSwitches), "memory with the attended switches");
        Need(e.Memory.Where(m => m.WithoutSwitches).Select(m => m.File).SequenceEqual(LoadedWithoutSwitches), "memory without the switches");
        Need(e.Memory.All(m => m.ClientDefaults), "memory control under the client's defaults");

        var n = e.Network;
        Need(n.MockRoutes.SequenceEqual(["POST /v1/messages"]), "mock routes");
        Need(n.BlockedConnections.Keys.Order(StringComparer.Ordinal).SequenceEqual(Runs.Order(StringComparer.Ordinal)) &&
            n.BlockedConnections.Values.All(v => v == 0) && n.BlockedDestinations.Length == 0, "blocked connections");
        Need(n.ExitCodes.Keys.Order(StringComparer.Ordinal).SequenceEqual(Runs.Order(StringComparer.Ordinal)) && n.ExitCodes.Values.All(v => v == 0), "exit codes");
        Need(n.BlockSelfTest == WindowsCaptureMachine.BlockSelfTest, "firewall self-test");

        var g = e.FileAudit.GrantedRead;
        Need(e.FileAudit.SelfTest == WindowsCaptureMachine.AuditSelfTest && g.Arguments.SequenceEqual(["-p", "--allowedTools", "Read", "--output-format", "stream-json", "--verbose"]) &&
            g.Accesses > 0 && g.ReplyHasCanaryText && g.CanaryUnchanged, "file-audit control");
        return problems.ToImmutable();
    }

    static ImmutableArray<string> Edited(string text, Action<JsonObject> edit)
    {
        var node = JsonNode.Parse(text)!.AsObject();
        edit(node);
        try { return Problems(Parse(node.ToJsonString())); }
        catch (JsonException e) { return ["unreadable: " + e.Message]; }
    }

    internal static void Run(Action<bool, string> check)
    {
        string text = Text();
        var problems = Problems(Parse(text));
        check(problems.IsEmpty, "windows qualification evidence: the admitted build's probe, init, memory, network and file-audit results are the pinned ones" +
            (problems.IsEmpty ? "" : "; differs in " + string.Join(", ", problems)));
        check(Edited(text, _ => { }).IsEmpty, "windows qualification evidence: round-trips unchanged");
        var refused = new (string Label, Action<JsonObject> Edit)[]
        {
            ("a signed-in probe", e => { e["probe"]!["exitCode"] = 0; e["probe"]!["stdout"]!["loggedIn"] = true; }),
            ("a probe that names an account", e => e["probe"]!["stdout"]!["email"] = "someone@example.com"),
            ("a probe field outside the safe schema", e => e["probe"]!["stdout"]!["identity"] = "review-sentinel"),
            ("a probe that keeps a folder path", e => e["probe"]!["stdout"]!["configDirectory"] = @"C:\Users\runneradmin\.claude"),
            ("a probe that lists an identity field", e => e["probe"]!["stdout"]!["fields"]!.AsArray().Add("email")),
            ("a probe that drops a field", e => e["probe"]!["stdout"]!["fields"]!.AsArray().RemoveAt(0)),
            ("a probe signed in on another method", e => e["probe"]!["stdout"]!["authMethod"] = "claude.ai"),
            ("a probe with a login time", e => e["probe"]!["stdout"]!["loginExpiresAt"] = "2026-12-18T00:00:00Z"),
            ("a probe output past the production reader's bound", e => e["probe"]!["stdout"]!["padding"] = new string('x', AttendedLoginProbe.MaxBytes)),
            ("a probe not run through the production runner", e => e["probe"]!["through"] = "Process.Start"),
            ("a probe that tried the network", e => e["probe"]!["blockedConnections"] = 1),
            ("an init that lists a tool", e => e["init"]!["tools"] = new JsonArray("Read")),
            ("an init that lists an MCP server", e => e["init"]!["mcpServers"] = new JsonArray("fixture")),
            ("a reader that accepts the capture's key", e => e["init"]!["reader"] = "Success"),
            ("a reader that refuses the subscription stream", e => e["init"]!["readerWithKeySourceNone"] = "Failed provider.client_unverified"),
            ("a memory file loaded with the switches", e => e["memory"]![0]!["withSwitches"] = true),
            ("a memory file that never loads, even by default", e => e["memory"]![7]!["clientDefaults"] = false),
            ("another file loaded without the switches", e => e["memory"]![6]!["withoutSwitches"] = true),
            ("a memory row dropped", e => e["memory"]!.AsArray().RemoveAt(3)),
            ("a blocked connection", e => e["network"]!["blockedConnections"]!["win32-production-text"] = 1),
            ("a run dropped", e => e["network"]!["exitCodes"]!.AsObject().Remove("win32-granted-read")),
            ("another mock route", e => e["network"]!["mockRoutes"]!.AsArray().Add("GET /api/hello")),
            ("a granted read the audit missed", e => e["fileAudit"]!["grantedRead"]!["accesses"] = 0),
            ("another build", e => e["executableSha256"] = "bddfd8542422b9ffa26d9d21e5cad439fa825a211ec471cbe36b79ba51fbd848"),
            ("a firewall self-test that failed", e => e["network"]!["blockSelfTest"] = "FAILED"),
            ("an audit self-test that failed", e => e["fileAudit"]!["selfTest"] = "FAILED"),
            ("an unknown field", e => e["notes"] = "x"),
        };
        foreach (var (label, edit) in refused)
            check(!Edited(text, edit).IsEmpty, "windows qualification evidence: refuses " + label);
    }
}
