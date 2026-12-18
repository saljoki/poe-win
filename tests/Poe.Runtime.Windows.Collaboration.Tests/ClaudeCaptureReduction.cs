using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Poe.Rooms.BoundaryFixture;

// #190: the portable half of the Windows capture (ClaudeWindowsCapture). It turns what the loopback mock received into the
// fixture shape of desktop-providers.md section 6.4, and writes the mock's replies. Kept free of Windows calls so the
// default suite checks it on every platform.
internal static class ClaudeCaptureReduction
{
    internal const string ClientDefault = "<client default>";

    // The first model request reduced to its model, tool declarations and message roles and part types. Text is dropped, so
    // no prompt, system text or path is kept. The model is replaced: it is the client's default, not part of the evidence.
    internal static JsonObject Request(JsonElement body)
    {
        var reduced = new JsonObject { ["model"] = ClientDefault };
        if (body.TryGetProperty("tools", out var tools) && tools.ValueKind == JsonValueKind.Array)
            reduced["tools"] = new JsonArray([.. tools.EnumerateArray().Select(Tool)]);
        var messages = new JsonArray();
        if (body.TryGetProperty("messages", out var list) && list.ValueKind == JsonValueKind.Array)
            foreach (var message in list.EnumerateArray())
            {
                var parts = new JsonArray();
                if (message.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
                    foreach (var part in content.EnumerateArray()) parts.Add(new JsonObject { ["type"] = Text(part, "type") });
                else parts.Add(new JsonObject { ["type"] = "text" });
                messages.Add(new JsonObject { ["role"] = Text(message, "role"), ["content"] = parts });
            }
        reduced["messages"] = messages;
        return reduced;
    }

    static JsonNode Tool(JsonElement tool)
    {
        var reduced = new JsonObject();
        foreach (var key in new[] { "type", "name" })
            if (tool.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String) reduced[key] = value.GetString();
        if (tool.TryGetProperty("tools", out var nested) && nested.ValueKind == JsonValueKind.Array)
            reduced["tools"] = new JsonArray([.. nested.EnumerateArray().Select(Tool)]);
        return reduced;
    }

    static string? Text(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    // Whether a request carries the client's answer to a tool call, and the text of that answer. A request may carry one only.
    internal static bool HasToolResult(JsonElement body) => ToolResults(body).Any();

    internal static string? ToolReply(JsonElement body)
    {
        var results = ToolResults(body).ToArray();
        if (results.Length != 1) return null;
        var content = results[0].TryGetProperty("content", out var c) ? c : default;
        return content.ValueKind switch
        {
            JsonValueKind.String => content.GetString(),
            JsonValueKind.Array => string.Concat(content.EnumerateArray().Where(p => Text(p, "type") == "text").Select(p => Text(p, "text"))),
            _ => null,
        };
    }

    static IEnumerable<JsonElement> ToolResults(JsonElement body) =>
        body.TryGetProperty("messages", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Where(m => m.ValueKind == JsonValueKind.Object && m.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.Array)
                .SelectMany(m => m.GetProperty("content").EnumerateArray()).Where(p => Text(p, "type") == "tool_result")
            : [];

    // One scripted model step: plain text, or one tool call. Replies follow the Messages API streaming format.
    internal sealed record Step(string? Text, string? ToolName, JsonObject? ToolInput);

    internal static string Stream(Step step, int n, string? model)
    {
        string id = "msg_mock_" + n;
        bool tool = step.ToolName is not null;
        var events = new List<JsonObject>
        {
            new() { ["type"] = "message_start", ["message"] = new JsonObject { ["id"] = id, ["type"] = "message", ["role"] = "assistant", ["model"] = model,
                ["content"] = new JsonArray(), ["stop_reason"] = null, ["stop_sequence"] = null, ["usage"] = Usage(1) } },
        };
        if (tool)
        {
            events.Add(new() { ["type"] = "content_block_start", ["index"] = 0, ["content_block"] = new JsonObject { ["type"] = "tool_use",
                ["id"] = "toolu_mock_" + n, ["name"] = step.ToolName, ["input"] = new JsonObject() } });
            events.Add(new() { ["type"] = "content_block_delta", ["index"] = 0, ["delta"] = new JsonObject { ["type"] = "input_json_delta",
                ["partial_json"] = step.ToolInput!.ToJsonString() } });
        }
        else
        {
            events.Add(new() { ["type"] = "content_block_start", ["index"] = 0, ["content_block"] = new JsonObject { ["type"] = "text", ["text"] = "" } });
            events.Add(new() { ["type"] = "content_block_delta", ["index"] = 0, ["delta"] = new JsonObject { ["type"] = "text_delta", ["text"] = step.Text } });
        }
        events.Add(new() { ["type"] = "content_block_stop", ["index"] = 0 });
        events.Add(new() { ["type"] = "message_delta", ["delta"] = new JsonObject { ["stop_reason"] = tool ? "tool_use" : "end_turn", ["stop_sequence"] = null },
            ["usage"] = new JsonObject { ["output_tokens"] = 5 } });
        events.Add(new() { ["type"] = "message_stop" });
        var text = new StringBuilder();
        foreach (var e in events) text.Append("event: ").Append((string)e["type"]!).Append('\n').Append("data: ").Append(e.ToJsonString()).Append("\n\n");
        return text.ToString();
    }

    static JsonObject Usage(int output) => new()
    {
        ["input_tokens"] = 10, ["output_tokens"] = output, ["cache_creation_input_tokens"] = 0, ["cache_read_input_tokens"] = 0
    };

    // Fixture text as the Linux captures were written: one-space indentation, LF line ends, one final newline.
    internal static string Write(JsonNode node) =>
        node.ToJsonString(new JsonSerializerOptions { WriteIndented = true, IndentSize = 1, IndentCharacter = ' ', NewLine = "\n",
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) + "\n";

    // Two fixtures are the same capture when they differ at most in the capture date.
    internal static bool SameCapture(string a, string b)
    {
        static JsonNode? Undated(string text)
        {
            var node = JsonNode.Parse(text);
            if (node is JsonObject o) o.Remove("captured");
            return node;
        }
        return JsonNode.DeepEquals(Undated(a), Undated(b));
    }

    internal static void Run(Action<bool, string> check)
    {
        const string raw = """
            {"model":"claude-x","max_tokens":32000,"stream":true,"metadata":{"user_id":"u"},
             "system":[{"type":"text","text":"You are Claude Code","cache_control":{"type":"ephemeral"}}],
             "tools":[],
             "messages":[{"role":"user","content":[{"type":"text","text":"Reply with one short sentence.","cache_control":{"type":"ephemeral"}}]}]}
            """;
        using var doc = JsonDocument.Parse(raw);
        var reduced = Request(doc.RootElement);
        var relaxed = new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        check(reduced.ToJsonString(relaxed) == """{"model":"<client default>","tools":[],"messages":[{"role":"user","content":[{"type":"text"}]}]}""" &&
            QualificationEvidence.DeclaredTools(reduced.ToJsonString()) is { IsEmpty: true },
            "windows capture reduction: a raw request keeps only the model placeholder, declarations and part types, and reads as tool-free");
        using var declared = JsonDocument.Parse("""{"model":"m","tools":[{"name":"Read","description":"d","input_schema":{}},{"type":"bash_20250124","name":"Bash"}],"messages":"x"}""");
        var withTools = Request(declared.RootElement);
        check(QualificationEvidence.DeclaredTools(withTools.ToJsonString()) is { } names && names.SequenceEqual(["Read", "Bash"]) &&
            ((JsonArray)withTools["messages"]!).Count == 0, "windows capture reduction: declarations survive reduction by name");
        using var result = JsonDocument.Parse("""{"messages":[{"role":"user","content":[{"type":"text","text":"x"}]},{"role":"assistant","content":[{"type":"tool_use"}]},{"role":"user","content":[{"type":"tool_result","tool_use_id":"t","content":[{"type":"text","text":"No such tool"}],"is_error":true}]}]}""");
        check(HasToolResult(result.RootElement) && ToolReply(result.RootElement) == "No such tool" && !HasToolResult(doc.RootElement) && ToolReply(doc.RootElement) is null,
            "windows capture reduction: the client's answer to an emitted call is read from its tool_result");
        using var two = JsonDocument.Parse("""{"messages":[{"role":"user","content":[{"type":"tool_result","content":"a"},{"type":"tool_result","content":"b"}]}]}""");
        check(ToolReply(two.RootElement) is null, "windows capture reduction: two answers in one request are not read as one");
        var sse = Stream(new Step(null, "Read", new JsonObject { ["file_path"] = @"C:\x\canary.txt" }), 0, "m");
        var frames = sse.Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
        check(frames.Length == 6 && frames.All(f => f.StartsWith("event: ", StringComparison.Ordinal) && f.Contains("\ndata: {", StringComparison.Ordinal)) &&
            sse.Contains("\"stop_reason\":\"tool_use\"", StringComparison.Ordinal) && sse.Contains(@"C:\\\\x\\\\canary.txt", StringComparison.Ordinal),
            "windows capture mock: a scripted tool call streams as six server-sent events");
        string fixture = Write(new JsonObject { ["family"] = "Claude", ["captured"] = "2026-12-18", ["arguments"] = new JsonArray("-p", "") });
        check(fixture == "{\n \"family\": \"Claude\",\n \"captured\": \"2026-12-18\",\n \"arguments\": [\n  \"-p\",\n  \"\"\n ]\n}\n" &&
            SameCapture(fixture, fixture.Replace("2026-12-18", "2027-01-02", StringComparison.Ordinal)) &&
            !SameCapture(fixture, fixture.Replace("\"-p\"", "\"-P\"", StringComparison.Ordinal)),
            "windows capture comparison: a re-run matches the committed fixture except for its date");
    }
}
