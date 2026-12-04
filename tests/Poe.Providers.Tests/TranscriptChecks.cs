using System.Text;
using System.Text.Json;
using Poe.Contracts;
using Poe.Providers;

namespace Poe.Rooms.ProviderFixtures;

// Revision 3, decisions 22, 23 and 24 and the census for decision 25. Each refusal is exercised alone,
// against a transcript that the reader accepts without it.
internal static class TranscriptChecks
{
    internal const string ClaudeInit =
        """{"type":"system","subtype":"init","claude_code_version":"2.1.335","tools":[],"mcp_servers":[],"apiKeySource":"none","model":"m","session_id":"s"}""";
    const string Text = """{"type":"assistant","parent_tool_use_id":null,"message":{"content":[{"type":"thinking","thinking":"t"},{"type":"text","text":"x"}]}}""";
    const string Result = """{"type":"result","subtype":"success","is_error":false,"result":"answer","usage":{"output_tokens":2}}""";

    static string Lines(params string[] lines) => string.Join("\n", lines);
    static string Init(string member, string? value) => ClaudeInit.Replace(
        member switch {
            "claude_code_version" => "\"claude_code_version\":\"2.1.335\"", "tools" => "\"tools\":[]",
            "mcp_servers" => "\"mcp_servers\":[]", "apiKeySource" => "\"apiKeySource\":\"none\"", _ => throw new ArgumentException(member) },
        value is null ? "\"removed\":0" : "\"" + member + "\":" + value, StringComparison.Ordinal);

    internal static async Task Run(Action<bool, string> check)
    {
        TurnResult Claude(string text, int exit = 0) => NativeTranscript.Read(NativeFamily.Claude, text, exit);
        TurnResult Codex(string text, int exit = 0) => NativeTranscript.Read(NativeFamily.Codex, text, exit);
        bool Is(TurnResult r, string code) => r.Status == TurnStatus.Failed && r.Answer == null && r.DiagnosticCode == code;

        var good = Claude(Lines(ClaudeInit, Text, Result));
        check(good is { Status: TurnStatus.Success, Answer: "answer" } && good.Usage == new TokenUsage(null, 2),
            "decision 23: init, text and thinking, then one successful result is read");
        check(Claude(Lines(Init("tools", "[\"EndConversation\"]"), Text, Result)).Status == TurnStatus.Success,
            "decision 23: an init that registers only EndConversation, accepted under decision 6, is read");
        foreach (var (name, extra) in new[] { ("rate_limit_event", """{"type":"rate_limit_event","x":1}"""), ("stream_event", """{"type":"stream_event","event":{}}"""),
            ("an unknown type after the result", """{"type":"later","x":1}""") })
            check(Claude(name.StartsWith("an unknown", StringComparison.Ordinal) ? Lines(ClaudeInit, Text, Result, extra) : Lines(ClaudeInit, extra, Text, Result)).Status == TurnStatus.Success,
                "decision 23: unknown top-level type " + name + " is skipped");
        check(Claude(Lines(ClaudeInit, """{"type":"system","subtype":"api_retry","attempt":1}""", Text, Result)).Status == TurnStatus.Success,
            "decision 23: a documented api_retry event after init is skipped");

        // Decision 22: a tool call refuses the turn, wherever it is and whatever else the transcript holds.
        foreach (var block in new[] { "tool_use", "server_tool_use", "mcp_tool_use", "web_search_tool_result", "tool_result" })
            check(Is(Claude(Lines(ClaudeInit, "{\"type\":\"assistant\",\"parent_tool_use_id\":null,\"message\":{\"content\":[{\"type\":\"" + block + "\",\"id\":\"t\"}]}}", Result)),
                NativeTranscript.ToolCall), "decision 22: Claude " + block + " block in an assistant event => provider.tool_call");
        check(Is(Claude(Lines(ClaudeInit, Text, """{"type":"user","message":{"content":[{"type":"tool_result","tool_use_id":"t"}]}}""", Result)), NativeTranscript.ToolCall),
            "decision 22: Claude tool_result in a user event => provider.tool_call");
        check(Is(Claude(Lines(ClaudeInit, Text.Replace("\"parent_tool_use_id\":null", "\"parent_tool_use_id\":\"toolu_1\""), Result)), NativeTranscript.ToolCall),
            "decision 22: Claude subagent message (parent_tool_use_id set) => provider.tool_call");
        string claudeTool = "{\"type\":\"assistant\",\"parent_tool_use_id\":null,\"message\":{\"content\":[{\"type\":\"tool_use\",\"id\":\"t\"}]}}";
        check(Is(Claude(Lines("{", claudeTool)), NativeTranscript.ToolCall), "decision 22: a Claude tool call after a malformed line is still provider.tool_call");
        check(Is(Claude(Lines(ClaudeInit, claudeTool), 1), NativeTranscript.ToolCall), "decision 22: a Claude tool call with a failing exit is still provider.tool_call");
        const string head = "{\"type\":\"thread.started\",\"thread_id\":\"p\"}\n{\"type\":\"turn.started\"}\n";
        const string message = "{\"type\":\"item.completed\",\"item\":{\"id\":\"m\",\"type\":\"agent_message\",\"text\":\"final\"}}\n";
        const string end = "{\"type\":\"turn.completed\"}";
        check(Codex(head + message + end).Status == TurnStatus.Success, "decision 22: the Codex control transcript is read");
        foreach (var phase in new[] { "started", "updated", "completed" })
        {
            foreach (var type in NativeCensus.CodexToolItems)
                check(Is(Codex(head + "{\"type\":\"item." + phase + "\",\"item\":{\"id\":\"i\",\"type\":\"" + type + "\"}}\n" + message + end), NativeTranscript.ToolCall),
                    $"decision 22: Codex item.{phase} {type} => provider.tool_call");
            foreach (var type in new[] { "error", "unknown_item" })
                check(Is(Codex(head + "{\"type\":\"item." + phase + "\",\"item\":{\"id\":\"i\",\"type\":\"" + type + "\"}}\n" + message + end), NativeTranscript.Failure),
                    $"decision 22: Codex item.{phase} {type} keeps provider.failure");
        }
        check(NativeCensus.CodexToolItems.SequenceEqual(["command_execution", "file_change", "mcp_tool_call", "collab_tool_call", "web_search", "todo_list"]),
            "decision 22: the Codex tool item types are those of exec_events.rs at rust-v0.173.0");
        check(Is(Codex(head + message + end + "\n{\"type\":\"item.completed\",\"item\":{\"type\":\"command_execution\"}}"), NativeTranscript.ToolCall),
            "decision 22: a Codex tool item after the terminal event is still provider.tool_call");

        // Decision 23: each check alone gives provider.client_unverified.
        foreach (var (name, text) in new (string, string)[] {
            ("no init event", Lines(Text, Result)),
            ("only unknown event types", Lines("""{"type":"rate_limit_event"}""", """{"type":"later"}""")),
            ("an init of another version", Lines(Init("claude_code_version", "\"2.1.336\""), Text, Result)),
            ("an init without claude_code_version", Lines(Init("claude_code_version", null), Text, Result)),
            ("an init whose version is not a string", Lines(Init("claude_code_version", "2"), Text, Result)),
            ("an init with an MCP server", Lines(Init("mcp_servers", "[{\"name\":\"x\",\"status\":\"connected\"}]"), Text, Result)),
            ("an init without mcp_servers", Lines(Init("mcp_servers", null), Text, Result)),
            ("an init with the key source ANTHROPIC_API_KEY", Lines(Init("apiKeySource", "\"ANTHROPIC_API_KEY\""), Text, Result)),
            ("an init with the key source apiKeyHelper", Lines(Init("apiKeySource", "\"apiKeyHelper\""), Text, Result)),
            ("an init without apiKeySource", Lines(Init("apiKeySource", null), Text, Result)),
            ("an init that registers Bash", Lines(Init("tools", "[\"Bash\"]"), Text, Result)),
            ("an init that registers EndConversation and Read", Lines(Init("tools", "[\"EndConversation\",\"Read\"]"), Text, Result)),
            ("an init without tools", Lines(Init("tools", null), Text, Result)),
            ("an init whose tools are not strings", Lines(Init("tools", "[1]"), Text, Result)),
            ("a second init", Lines(ClaudeInit, ClaudeInit, Text, Result)),
            ("an init after the result", Lines(ClaudeInit, Text, Result, ClaudeInit)),
            ("an assistant event before init", Lines(Text, ClaudeInit, Result)),
            ("an assistant event with an image block", Lines(ClaudeInit, Text.Replace("\"type\":\"thinking\",\"thinking\":\"t\"", "\"type\":\"image\""), Result)),
            ("an assistant event without a message", Lines(ClaudeInit, """{"type":"assistant","parent_tool_use_id":null}""", Result)),
            ("an assistant event after the result", Lines(ClaudeInit, Result, Text)),
            ("a system event of another subtype", Lines(ClaudeInit, """{"type":"system","subtype":"hook_started"}""", Text, Result)),
            ("an api_retry event before init", Lines("""{"type":"system","subtype":"api_retry"}""", ClaudeInit, Text, Result)),
            ("a user event", Lines(ClaudeInit, """{"type":"user","message":{"content":[{"type":"text","text":"x"}]}}""", Text, Result)),
            ("an event without a type", Lines(ClaudeInit, """{"kind":"x"}""", Text, Result)),
            ("a result before init", Lines(Result, ClaudeInit)),
            ("a second result", Lines(ClaudeInit, Text, Result, Result)) })
            check(Is(Claude(text), NativeTranscript.ClientUnverified), "decision 23: " + name + " => provider.client_unverified");
        foreach (var (name, text) in new (string, string)[] {
            ("a result marked is_error", Lines(ClaudeInit, Text, Result.Replace("\"is_error\":false", "\"is_error\":true"))),
            ("an error_during_execution result", Lines(ClaudeInit, Text, Result.Replace("\"subtype\":\"success\"", "\"subtype\":\"error_during_execution\""))),
            ("no result", Lines(ClaudeInit, Text)),
            ("a failing exit with a well-formed transcript", Lines(ClaudeInit, Text, Result)),
            ("a malformed line", Lines(ClaudeInit, "{", Result)) })
            check(Is(Claude(text, name.StartsWith("a failing", StringComparison.Ordinal) ? 1 : 0), NativeTranscript.Failure),
                "decision 27: " + name + " stays Failed / provider.failure");

        // The census: a pure function the reader and the drill capture both use.
        var census = NativeCensus.Of(NativeFamily.Claude, Lines(ClaudeInit.Replace("\"tools\":[]", "\"tools\":[\"EndConversation\"]").Replace("\"mcp_servers\":[]",
            "\"mcp_servers\":[{\"name\":\"docs\",\"status\":\"failed\"}]"), Text, "{", claudeTool, """{"type":"rate_limit_event"}""", Result));
        check(census.Lines == 6 && census.MalformedLines == 1 && census.ToolCalls == 1 &&
            census.Events.SequenceEqual(new Dictionary<string, int> { ["assistant"] = 2, ["rate_limit_event"] = 1, ["result/success"] = 1, ["system/init"] = 1 }.OrderBy(p => p.Key, StringComparer.Ordinal)) &&
            census.Items.SequenceEqual(new Dictionary<string, int> { ["text"] = 1, ["thinking"] = 1, ["tool_use"] = 1 }.OrderBy(p => p.Key, StringComparer.Ordinal)) &&
            census.Init is { Version: "2.1.335", KeySource: "none" } init && init.Tools!.Value.SequenceEqual(["EndConversation"]) && init.McpServers!.Value.SequenceEqual(["docs"]),
            "census: Claude event and block types with counts, tool calls, malformed lines, and version, tools, MCP servers and key source from init");
        var codexCensus = NativeCensus.Of(NativeFamily.Codex, head + "{\"type\":\"item.started\",\"item\":{\"type\":\"reasoning\"}}\n" +
            "{\"type\":\"item.started\",\"item\":{\"type\":\"command_execution\"}}\n{\"type\":\"item.completed\",\"item\":{\"type\":\"command_execution\"}}\n" + message + end);
        check(codexCensus.Lines == 7 && codexCensus.MalformedLines == 0 && codexCensus.ToolCalls == 2 && codexCensus.Init == null &&
            codexCensus.Events.SequenceEqual(new Dictionary<string, int> { ["item.completed"] = 2, ["item.started"] = 2, ["thread.started"] = 1, ["turn.completed"] = 1, ["turn.started"] = 1 }.OrderBy(p => p.Key, StringComparer.Ordinal)) &&
            codexCensus.Items.SequenceEqual(new Dictionary<string, int> { ["agent_message"] = 1, ["command_execution"] = 2, ["reasoning"] = 1 }.OrderBy(p => p.Key, StringComparer.Ordinal)),
            "census: Codex event and item types with counts and tool item events");
        var flood = NativeCensus.Of(NativeFamily.Codex, string.Join("\n", Enumerable.Range(0, 100).Select(i => "{\"type\":\"t" + i + "\"}")) + "\n{\"type\":\"bad name\"}");
        check(flood.Events.Count == NativeCensus.MaxKeys && flood.Events.ContainsKey("(other)") && flood.Events.Values.Sum() == 101,
            "census: distinct type names are bounded and the rest are counted as (other)");
        check(NativeCensus.Of(NativeFamily.Codex, "{\"type\":\"bad name\"}\n{\"type\":\"" + new string('x', 65) + "\"}").Events.SequenceEqual(
            [new KeyValuePair<string, int>("(invalid)", 2)]), "census: a type name of another shape or longer than 64 characters is counted as (invalid)");

        // Decision 24: the pinned-build table.
        foreach (var family in Enum.GetValues<NativeFamily>())
        {
            var build = NativeInvocation.Pinned(family);
            string exe = family == NativeFamily.Claude ? "claude.exe" : "codex.exe";
            bool integrity = build.Integrity.StartsWith("sha512-", StringComparison.Ordinal) &&
                Convert.TryFromBase64String(build.Integrity[7..], new byte[64], out int length) && length == 64;
            check(build.Family == family && System.Text.RegularExpressions.Regex.IsMatch(build.Version, @"\A[0-9]+\.[0-9]+\.[0-9]+\z") &&
                build.PackageVersion.StartsWith(build.Version, StringComparison.Ordinal) && build.Package.StartsWith(family == NativeFamily.Claude ? "@anthropic-ai/" : "@openai/", StringComparison.Ordinal) &&
                build.PathInPackage.StartsWith("package/", StringComparison.Ordinal) && build.PathInPackage.EndsWith("/" + exe, StringComparison.Ordinal) &&
                build.Sha256.Length == 64 && build.Sha256.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f') && integrity,
                $"decision 24: the {family} pinned build is well formed (version, package, path, sha512 integrity, lower-case SHA-256)");
            check(NativeInvocation.Recognise(family, build.Sha256.ToUpperInvariant()) == build && NativeInvocation.Recognise(family, new string('0', 64)) == null &&
                NativeInvocation.Recognise(family, null) == null && NativeInvocation.Recognise(family == NativeFamily.Claude ? NativeFamily.Codex : NativeFamily.Claude, build.Sha256) == null,
                $"decision 24: only the {family} executable hash is recognised as the {family} pinned build");
        }
        check(NativeInvocation.Pinned(NativeFamily.Claude).Sha256 != NativeInvocation.Pinned(NativeFamily.Codex).Sha256, "decision 24: the two pinned builds differ");

        // Decision 25: what the reader keeps inside a drill window, and that it reads the same either way.
        byte[] stderrBytes = new byte[20_000];
        Random.Shared.NextBytes(stderrBytes);
        string transcript = Lines(ClaudeInit, Text, Result);
        var kept = new NativeOutput();
        var inside = await NativeTranscript.CaptureAsync(NativeFamily.Claude, new MemoryStream(Encoding.UTF8.GetBytes(transcript)), new MemoryStream(stderrBytes),
            Task.FromResult(0), default, kept);
        var outside = await NativeTranscript.CaptureAsync(NativeFamily.Claude, new MemoryStream(Encoding.UTF8.GetBytes(transcript)), new MemoryStream(stderrBytes),
            Task.FromResult(0), default);
        check(inside.Answer == outside.Answer && inside.Status == outside.Status && inside.Usage == outside.Usage && kept.Result == inside &&
            kept.Stdout.SequenceEqual(Encoding.UTF8.GetBytes(transcript)) && kept.StdoutLength == Encoding.UTF8.GetByteCount(transcript) && !kept.StdoutOverLimit &&
            kept.StderrHead.SequenceEqual(stderrBytes[..NativeOutput.StderrHeadBytes]) && kept.StderrLength == stderrBytes.Length &&
            kept.Census!.Events.ContainsKey("system/init"),
            "decision 25: inside a window the reader keeps stdout, the first 16 KiB of stderr and its length, the result and the census, and reads the same");
        var big = new NativeOutput();
        var over = await NativeTranscript.CaptureAsync(NativeFamily.Codex, new MemoryStream(new byte[NativeTranscript.MaxOutputBytes + 10]), new MemoryStream([]),
            Task.FromResult(0), default, big);
        check(over.Status == TurnStatus.Failed && big.StdoutOverLimit && big.StdoutLength == NativeTranscript.MaxOutputBytes + 10 &&
            big.Stdout.Length <= NativeTranscript.MaxOutputBytes && big.StderrLength == 0,
            "decision 25: stdout over the bound is kept only up to the bound and marked");
        var invalid = new NativeOutput();
        await NativeTranscript.CaptureAsync(NativeFamily.Codex, new MemoryStream([0xff, 0xfe, 0x00]), new MemoryStream([]), Task.FromResult(0), default, invalid);
        check(invalid.Stdout.SequenceEqual(new byte[] { 0xff, 0xfe, 0x00 }), "decision 25: stdout that is not UTF-8 is kept as its bytes");
    }
}
