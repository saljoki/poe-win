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
        const string Thinking = """{"type":"system","subtype":"thinking_tokens","estimated_tokens":12,"estimated_tokens_delta":12,"uuid":"u","session_id":"s"}""";
        check(Claude(Lines(Thinking, ClaudeInit, Thinking, Text, Thinking, Thinking, Text, Thinking, Result)) is { Status: TurnStatus.Success, Answer: "answer" },
            "decision 23: thinking_tokens events before init, before and between assistant events with a thinking block are skipped");
        foreach (var notice in new[] { """{"type":"system","subtype":"api_retry","attempt":1}""", Thinking, """{"type":"system","subtype":"status","status":"compacting"}""",
            """{"type":"system","subtype":"informational","content":"note","level":"info"}""" })
        {
            check(Claude(Lines(notice, ClaudeInit, Text, Result)).Status == TurnStatus.Success, "decision 23: " + notice[..notice.IndexOf(',', 25)] + " before init is skipped");
            check(Claude(Lines(ClaudeInit, Text, notice, Text, Result)).Status == TurnStatus.Success, "decision 23: " + notice[..notice.IndexOf(',', 25)] + " between assistant events is skipped");
        }
        check(NativeTranscript.ClaudeSkippedSystem.SequenceEqual(["api_retry", "thinking_tokens", "status", "informational"]),
            "decision 23: exactly api_retry, thinking_tokens, status and informational are the skipped system subtypes");
        var thinkingCensus = NativeCensus.Of(NativeFamily.Claude, Lines(Thinking, ClaudeInit, Thinking, Text, Result));
        check(thinkingCensus.Events.GetValueOrDefault("system/thinking_tokens") == 2 && thinkingCensus.ToolCalls == 0,
            "census: skipped system subtypes are counted under system/<subtype>");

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
            check(Is(Codex(head + "{\"type\":\"item." + phase + "\",\"item\":{\"id\":\"i\",\"type\":\"unknown_item\"}}\n" + message + end), NativeTranscript.Failure),
                $"decision 22: Codex item.{phase} unknown_item keeps provider.failure");
            string warning = "{\"type\":\"item." + phase + "\",\"item\":{\"id\":\"w\",\"type\":\"error\",\"message\":\"config warning\"}}\n";
            check(Codex(head + warning + message + end) is { Status: TurnStatus.Success, Answer: "final" },
                $"decision 22: a Codex item.{phase} of type error (a client warning) between turn.started and the answer is skipped");
            check(Codex(head.Replace("{\"type\":\"turn.started\"}\n", warning + "{\"type\":\"turn.started\"}\n") + message + end) is { Status: TurnStatus.Success, Answer: "final" },
                $"decision 22: a Codex item.{phase} of type error before turn.started is skipped");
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
            ("an api_retry event after the result", Lines(ClaudeInit, Text, Result, """{"type":"system","subtype":"api_retry","attempt":1}""")),
            ("a thinking_tokens event after the result", Lines(ClaudeInit, Text, Result, """{"type":"system","subtype":"thinking_tokens","estimated_tokens":1,"estimated_tokens_delta":1}""")),
            ("a status event after the result", Lines(ClaudeInit, Text, Result, """{"type":"system","subtype":"status","status":null}""")),
            ("an informational event after the result", Lines(ClaudeInit, Text, Result, """{"type":"system","subtype":"informational","content":"x","level":"info"}""")),
            ("a system event without a subtype", Lines(ClaudeInit, """{"type":"system"}""", Text, Result)),
            ("a result without is_error", Lines(ClaudeInit, Text, Result.Replace("\"is_error\":false,", ""))),
            ("a result whose is_error is not a boolean", Lines(ClaudeInit, Text, Result.Replace("\"is_error\":false", "\"is_error\":\"false\""))),
            ("a successful result without result", Lines(ClaudeInit, Text, Result.Replace("\"result\":\"answer\",", ""))),
            ("a successful result whose result is not a string", Lines(ClaudeInit, Text, Result.Replace("\"result\":\"answer\"", "\"result\":1"))),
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

        // A refused reply keeps the tokens a verified client reported for the turn. Anything else reports none, so the turn
        // stays charged at its whole reservation.
        const string Counts = "\"usage\":{\"input_tokens\":30,\"cache_creation_input_tokens\":4,\"cache_read_input_tokens\":6,\"output_tokens\":9}";
        var counted = new TokenUsage(40, 9);
        string claudeResult = Result.Replace("\"usage\":{\"output_tokens\":2}", Counts, StringComparison.Ordinal);
        string claudeError = claudeResult.Replace("\"is_error\":false", "\"is_error\":true", StringComparison.Ordinal);
        string claudeStopped = """{"type":"result","subtype":"error_during_execution","is_error":true,""" + Counts + "}";
        string tooLong = new('x', Wire.MaxTextBytes + 1);
        string codexEnd = "{\"type\":\"turn.completed\"," + Counts + "}", codexLong = message.Replace("final", tooLong, StringComparison.Ordinal);
        var codexCounted = new TokenUsage(30, 9);
        check(claudeResult != Result && claudeError != claudeResult && codexLong != message, "refused usage: control: the edited transcripts differ");
        check(Claude(Lines(ClaudeInit, Text, claudeResult)) is { Status: TurnStatus.Success } read && read.Usage == counted &&
            Codex(head + message + codexEnd) is { Status: TurnStatus.Success } other && other.Usage == codexCounted, "refused usage: control: both answers are read with these counts");
        foreach (var (name, result, usage) in new (string, TurnResult, TokenUsage)[] {
            ("a Claude result marked is_error", Claude(Lines(ClaudeInit, Text, claudeError)), counted),
            ("a Claude error_during_execution result", Claude(Lines(ClaudeInit, Text, claudeStopped)), counted),
            ("a Claude error result with a failing exit", Claude(Lines(ClaudeInit, Text, claudeStopped) + "\n", 1), counted),
            ("a Claude answer with a failing exit", Claude(Lines(ClaudeInit, Text, claudeResult), 1), counted),
            ("a blank Claude answer", Claude(Lines(ClaudeInit, Text, claudeResult.Replace("\"answer\"", "\" \"", StringComparison.Ordinal))), counted),
            ("an overlong Claude answer", Claude(Lines(ClaudeInit, Text, claudeResult.Replace("\"answer\"", "\"" + tooLong + "\"", StringComparison.Ordinal))), counted),
            ("a Codex turn with no answer", Codex(head + codexEnd), codexCounted),
            ("an overlong Codex answer", Codex(head + codexLong + codexEnd), codexCounted),
            ("a Codex answer with a failing exit", Codex(head + message + codexEnd, 1), codexCounted) })
            check(Is(result, NativeTranscript.Failure) && result.Usage == usage, "refused usage: " + name + " is refused and keeps its reported tokens");
        foreach (var (name, result, code) in new (string, TurnResult, string)[] {
            ("a Claude init that is not verified", Claude(Lines(Init("apiKeySource", "\"env\""), Text, claudeResult)), NativeTranscript.ClientUnverified),
            ("a Claude init that is not verified, with a failing exit", Claude(Lines(Init("apiKeySource", "\"env\""), Text, claudeResult), 1), NativeTranscript.Failure),
            ("no Claude init", Claude(Lines(Text, claudeError)), NativeTranscript.ClientUnverified),
            ("a second Claude result", Claude(Lines(ClaudeInit, Text, claudeResult, claudeResult)), NativeTranscript.ClientUnverified),
            ("a second result after a Claude error", Claude(Lines(ClaudeInit, Text, claudeError, claudeResult)), NativeTranscript.Failure),
            ("a Claude result without its answer", Claude(Lines(ClaudeInit, Text, claudeResult.Replace("\"result\":\"answer\",", "", StringComparison.Ordinal))), NativeTranscript.ClientUnverified),
            ("a Claude tool call", Claude(Lines(ClaudeInit, """{"type":"assistant","message":{"content":[{"type":"tool_use","id":"t"}]}}""", claudeError)), NativeTranscript.ToolCall),
            ("a negative count in a Claude error", Claude(Lines(ClaudeInit, Text, claudeError.Replace("30", "-1", StringComparison.Ordinal))), NativeTranscript.Failure),
            ("a Claude total that is too large", Claude(Lines(ClaudeInit, Text, claudeError.Replace("30", "9007199254740991", StringComparison.Ordinal))), NativeTranscript.Failure),
            ("a Claude total that is too large, with an answer", Claude(Lines(ClaudeInit, Text, claudeResult.Replace("30", "9007199254740991", StringComparison.Ordinal))), NativeTranscript.Failure),
            ("a Codex event after the turn ended", Codex(head + message + codexEnd + "\n" + message), NativeTranscript.Failure),
            ("a Codex turn that never ended", Codex(head + message, 1), NativeTranscript.Failure),
            ("a Codex tool call", Codex(head + "{\"type\":\"item.completed\",\"item\":{\"type\":\"command_execution\"}}\n" + codexEnd), NativeTranscript.ToolCall),
            ("output over the limit", Codex(head + codexEnd.PadRight(NativeTranscript.MaxOutputBytes)), NativeTranscript.Failure) })
            check(Is(result, code) && result.Usage == null, "refused usage: " + name + " reports no tokens");
        foreach (var row in new[] { "{\"type\":\"fixture.error\",\"code\":\"quota_exhausted\"}", "{\"type\":\"fixture.error\",\"code\":\"login_required\"}" })
            check(Claude(Lines(row, ClaudeInit, Text, claudeError), 1) is { Usage: null } late && Is(late, NativeTranscript.Failure),
                "refused usage: a stop code followed by more output is neither a stop nor a count");

        foreach (var family in Enum.GetValues<NativeFamily>())
            check(Is(NativeTranscript.Read(family, "{\"type\":\"fixture.error\",\"code\":\"other\"}", 2), NativeTranscript.Failure),
                $"decision 27: {family} non-zero exit with a fixture.error of unknown code => Failed / provider.failure");
        check(Is(Codex(head + "{\"type\":\"error\",\"message\":\"stream error\"}\n" + message + end), NativeTranscript.Failure),
            "decision 22: a top-level Codex error event still fails the turn");
        check(Is(Codex(head + message + "{\"type\":\"turn.failed\",\"error\":{\"message\":\"x\"}}"), NativeTranscript.Failure),
            "decision 22: a Codex turn.failed still fails the turn");
        check(Is(Codex(head + "{\"type\":\"item.completed\",\"item\":{\"id\":\"w\",\"type\":\"error\",\"message\":\"only a warning\"}}\n" + end), NativeTranscript.Failure),
            "decision 22: a Codex error item is never the answer: a turn with only a warning has none");
        check(Codex(head + message + "{\"type\":\"item.completed\",\"item\":{\"id\":\"w\",\"type\":\"error\",\"message\":\"late\"}}\n" + end) is { Answer: "final" },
            "decision 22: a Codex error item after the answer does not replace it");
        check(Is(Codex("{\"type\":\"item.completed\",\"item\":{\"id\":\"w\",\"type\":\"error\",\"message\":\"x\"}}\n" + head + message + end), NativeTranscript.Failure),
            "decision 22: a Codex error item before thread.started still fails the turn");
        check(Is(Codex(head.Replace("{\"type\":\"turn.started\"}\n", "{\"type\":\"item.completed\",\"item\":{\"id\":\"r\",\"type\":\"reasoning\"}}\n{\"type\":\"turn.started\"}\n") + message + end), NativeTranscript.Failure),
            "decision 22: a Codex item other than a warning before turn.started fails the turn");
        var codexWarnings = NativeCensus.Of(NativeFamily.Codex, head + "{\"type\":\"item.completed\",\"item\":{\"type\":\"error\",\"message\":\"x\"}}\n" + message + end);
        check(codexWarnings.Items.GetValueOrDefault("error") == 1 && codexWarnings.ToolCalls == 0, "census: Codex error items are counted and are not tool calls");

        // Decision 22: the census finds a tool call where the reader cannot parse the line, and it decides.
        foreach (var type in NativeCensus.ClaudeToolEvents)
        {
            string row = "{\"type\":\"" + type + "\",\"tool_use_id\":\"t\",\"tool_name\":\"Bash\",\"parent_tool_use_id\":null}";
            check(Is(Claude(Lines(ClaudeInit, row, Text, Result)), NativeTranscript.ToolCall) && NativeCensus.Of(NativeFamily.Claude, row).ToolCalls == 1,
                $"decision 22: a Claude top-level {type} event is a tool call");
        }
        check(NativeCensus.ClaudeToolEvents.SequenceEqual(["tool_progress", "tool_use_summary"]), "decision 22: tool_progress and tool_use_summary are the Claude tool events");
        string Nest(string inner, int depth) => string.Concat(Enumerable.Repeat("{\"a\":", depth)) + inner + new string('}', depth);
        string deepTool = "{\"type\":\"assistant\",\"parent_tool_use_id\":null,\"message\":{\"content\":[{\"type\":\"tool_use\",\"id\":\"t\",\"input\":" + Nest("1", 20) + "}]}}";
        string deepText = deepTool.Replace("\"tool_use\"", "\"text\"");
        check(Is(Claude(Lines(ClaudeInit, deepText, Result)), NativeTranscript.Failure),
            "decision 22: control: a text block nested past the reader's depth is a reader failure");
        check(Is(Claude(Lines(ClaudeInit, deepTool, Result)), NativeTranscript.ToolCall) && NativeCensus.Of(NativeFamily.Claude, deepTool).ToolCalls == 1,
            "decision 22: a Claude tool call in a line nested past the reader's depth is provider.tool_call");
        string deepCodex = "{\"type\":\"item.started\",\"item\":{\"type\":\"command_execution\",\"x\":" + Nest("1", 20) + "}}\n";
        check(Is(Codex(head + deepCodex + message + end), NativeTranscript.ToolCall), "decision 22: a Codex tool item nested past the reader's depth is provider.tool_call");
        foreach (var (name, row) in new[] {
            ("a repeated message member", "{\"type\":\"assistant\",\"parent_tool_use_id\":null,\"message\":{\"content\":[{\"type\":\"tool_use\",\"id\":\"t\"}]},\"message\":{\"content\":[{\"type\":\"text\",\"text\":\"x\"}]}}"),
            ("a repeated content member", "{\"type\":\"assistant\",\"parent_tool_use_id\":null,\"message\":{\"content\":[{\"type\":\"tool_use\",\"id\":\"t\"}],\"content\":[{\"type\":\"text\",\"text\":\"x\"}]}}"),
            ("a repeated block type", "{\"type\":\"assistant\",\"parent_tool_use_id\":null,\"message\":{\"content\":[{\"type\":\"tool_use\",\"type\":\"text\",\"text\":\"x\"}]}}"),
            ("a repeated parent_tool_use_id", "{\"type\":\"assistant\",\"parent_tool_use_id\":\"toolu_1\",\"parent_tool_use_id\":null,\"message\":{\"content\":[{\"type\":\"text\",\"text\":\"x\"}]}}"),
            ("a repeated event type", "{\"type\":\"tool_progress\",\"type\":\"rate_limit_event\"}") })
            check(Is(Claude(Lines(ClaudeInit, row, Text, Result)), NativeTranscript.ToolCall) && NativeCensus.Of(NativeFamily.Claude, row).ToolCalls > 0,
                "decision 22: a Claude tool call hidden behind " + name + " is provider.tool_call");
        check(Is(Codex(head + "{\"type\":\"item.started\",\"item\":{\"type\":\"command_execution\"},\"item\":{\"type\":\"reasoning\"}}\n" + message + end), NativeTranscript.ToolCall) &&
            Is(Codex(head + "{\"type\":\"item.started\",\"item\":{\"type\":\"command_execution\",\"type\":\"reasoning\"}}\n" + message + end), NativeTranscript.ToolCall),
            "decision 22: a Codex tool item hidden behind a repeated item or item type is provider.tool_call");
        string overTool = Lines(ClaudeInit, claudeTool, Text, Result) + "\n" + new string(' ', NativeTranscript.MaxOutputBytes);
        check(Is(Claude(overTool), NativeTranscript.ToolCall), "decision 22: a Claude tool call in output over the limit is provider.tool_call (Read)");
        var overKept = new NativeOutput();
        var overResult = await NativeTranscript.CaptureAsync(NativeFamily.Claude, new MemoryStream(Encoding.UTF8.GetBytes(overTool)), new MemoryStream([]), Task.FromResult(0), default, overKept);
        check(Is(overResult, NativeTranscript.ToolCall) && overKept.StdoutOverLimit && overKept.Census!.ToolCalls == 1 && overKept.Result == overResult,
            "decision 22: a tool call in output over the limit is provider.tool_call and the kept census counts it (CaptureAsync)");
        string codexOver = head + "{\"type\":\"item.started\",\"item\":{\"type\":\"command_execution\"}}\n" + message + end + "\n" + new string(' ', NativeTranscript.MaxOutputBytes);
        check(Is(Codex(codexOver), NativeTranscript.ToolCall), "decision 22: a Codex tool item in output over the limit is provider.tool_call");
        check(Is(Claude(Lines(ClaudeInit, Text, Result) + "\n" + new string(' ', NativeTranscript.MaxOutputBytes)), NativeTranscript.Failure),
            "decision 22: control: output over the limit without a tool call stays provider.failure");
        var badKept = new NativeOutput();
        byte[] badBytes = [.. Encoding.UTF8.GetBytes(Lines(ClaudeInit, claudeTool) + "\n"), 0xff, 0xfe, (byte)'\n', .. Encoding.UTF8.GetBytes(Result)];
        var bad = await NativeTranscript.CaptureAsync(NativeFamily.Claude, new MemoryStream(badBytes), new MemoryStream([]), Task.FromResult(0), default, badKept);
        check(Is(bad, NativeTranscript.ToolCall) && badKept.Census!.ToolCalls == 1, "decision 22: a tool call in output that is not valid UTF-8 is provider.tool_call");
        var straddle = new NativeOutput();
        byte[] longer = new byte[NativeTranscript.MaxOutputBytes + 10];
        Random.Shared.NextBytes(longer);
        await NativeTranscript.CaptureAsync(NativeFamily.Codex, new OddReads(longer, 1000), new MemoryStream([]), Task.FromResult(0), default, straddle);
        check(straddle.Stdout.SequenceEqual(longer[..NativeTranscript.MaxOutputBytes]) && straddle.StdoutLength == longer.Length,
            "decision 22: over the limit exactly the first 128 KiB are kept for the census, also from reads that do not align");
        // No transcript in which the census finds a tool call returns Success.
        foreach (var text in new[] { Lines(ClaudeInit, claudeTool, Text, Result), Lines(ClaudeInit, Text, Result, claudeTool), Lines(claudeTool, ClaudeInit, Text, Result) })
            check(NativeCensus.Of(NativeFamily.Claude, text).ToolCalls > 0 && Claude(text).Status != TurnStatus.Success, "decision 22: a transcript whose census finds a tool call never succeeds");

        // The initial event: arrays of at most 256 entries, and the census takes the first init.
        string Tools(int n) => "[" + string.Join(",", Enumerable.Repeat("\"EndConversation\"", n)) + "]";
        check(Claude(Lines(Init("tools", Tools(256)), Text, Result)).Status == TurnStatus.Success &&
            NativeCensus.Of(NativeFamily.Claude, Init("tools", Tools(256))).Init!.Tools!.Value.Length == 256,
            "decision 23: an init with 256 tools is read");
        check(Is(Claude(Lines(Init("tools", Tools(257)), Text, Result)), NativeTranscript.ClientUnverified) &&
            NativeCensus.Of(NativeFamily.Claude, Init("tools", Tools(257))).Init!.Tools == null,
            "decision 23: an init with 257 tools is not read (the 256-entry cap)");
        string Servers(int n) => "[" + string.Join(",", Enumerable.Repeat("{\"name\":\"s\",\"status\":\"failed\"}", n)) + "]";
        check(NativeCensus.Of(NativeFamily.Claude, Init("mcp_servers", Servers(256))).Init!.McpServers!.Value.Length == 256 &&
            NativeCensus.Of(NativeFamily.Claude, Init("mcp_servers", Servers(257))).Init!.McpServers == null,
            "census: the MCP server list of the initial event is read up to 256 entries");
        check(NativeCensus.Of(NativeFamily.Claude, Lines(Init("claude_code_version", "\"2.1.999\""), ClaudeInit, Text, Result)).Init!.Version == "2.1.999",
            "census: the first init event is the one recorded");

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
        var oddHead = new NativeOutput();
        await NativeTranscript.CaptureAsync(NativeFamily.Claude, new MemoryStream(Encoding.UTF8.GetBytes(transcript)), new OddReads(stderrBytes, 999),
            Task.FromResult(0), default, oddHead);
        check(oddHead.StderrHead.Length == NativeOutput.StderrHeadBytes && oddHead.StderrHead.SequenceEqual(stderrBytes[..NativeOutput.StderrHeadBytes]) &&
            oddHead.StderrLength == stderrBytes.Length, "decision 25: the stderr head is cut at exactly 16 KiB when reads do not align");
        var big = new NativeOutput();
        var over = await NativeTranscript.CaptureAsync(NativeFamily.Codex, new MemoryStream(new byte[NativeTranscript.MaxOutputBytes + 10]), new MemoryStream([]),
            Task.FromResult(0), default, big);
        check(over.Status == TurnStatus.Failed && big.StdoutOverLimit && big.StdoutLength == NativeTranscript.MaxOutputBytes + 10 &&
            big.Stdout.Length == NativeTranscript.MaxOutputBytes && big.StderrLength == 0,
            "decision 25: stdout over the bound is kept only up to the bound and marked");
        var invalid = new NativeOutput();
        await NativeTranscript.CaptureAsync(NativeFamily.Codex, new MemoryStream([0xff, 0xfe, 0x00]), new MemoryStream([]), Task.FromResult(0), default, invalid);
        check(invalid.Stdout.SequenceEqual(new byte[] { 0xff, 0xfe, 0x00 }), "decision 25: stdout that is not UTF-8 is kept as its bytes");

        // Cancelled while the client's exit or its stderr is awaited: a limit it reported in full holds the account, whoever stopped the turn.
        const string Limit = "{\"type\":\"fixture.error\",\"code\":\"quota_exhausted\"}\n", SignIn = "{\"type\":\"fixture.error\",\"code\":\"login_required\"}\n";
        foreach (var family in Enum.GetValues<NativeFamily>())
            foreach (var (output, outputOpen, errorOpen, exit, limited, name) in new[] {
                (Limit, false, false, 1, true, "a limit whose exit follows"), (Limit, false, true, 1, true, "a limit with stderr still open"),
                (Limit, true, false, 1, false, "a limit row with stdout still open"), (Limit, false, false, 0, false, "a limit row followed by exit 0"),
                (SignIn, false, false, 1, false, "a sign-in stop"), ("", false, false, 1, false, "no output") })
            {
                using var stop = new CancellationTokenSource();
                var ending = new TaskCompletionSource<int>();
                static Stream Pipe(string text, bool open) => open ? new OpenPipe(Encoding.UTF8.GetBytes(text)) : new MemoryStream(Encoding.UTF8.GetBytes(text));
                var reading = NativeTranscript.CaptureAsync(family, Pipe(output, outputOpen), Pipe("", errorOpen), ending.Task, stop.Token);
                bool waiting = !reading.IsCompleted;
                stop.Cancel();
                ending.SetResult(exit);
                TurnResult? ended = null;
                try { ended = await reading.WaitAsync(TimeSpan.FromSeconds(30)); } catch (OperationCanceledException) { }
                check(waiting && ended?.Status == (limited ? TurnStatus.UsageLimited : null), $"{family} cancelled capture: {name} {(limited ? "is still reported" : "ends as cancelled")}");
            }
    }
}

// Gives its bytes and then stays open until its reader is cancelled.
internal sealed class OpenPipe(byte[] bytes) : MemoryStream(bytes)
{
    public override async ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken cancel = default)
    {
        if (Position == Length) await Task.Delay(Timeout.InfiniteTimeSpan, cancel);
        return await base.ReadAsync(destination, cancel);
    }
}

// A stream that returns reads of an odd size, so a bound falls inside a read.
internal sealed class OddReads(byte[] bytes, int size) : MemoryStream(bytes)
{
    public override ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken cancel = default) =>
        base.ReadAsync(destination[..Math.Min(size, destination.Length)], cancel);
}
