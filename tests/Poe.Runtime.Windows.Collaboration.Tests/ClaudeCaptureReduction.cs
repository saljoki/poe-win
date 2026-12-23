using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Poe.Contracts;
using Poe.Providers;

namespace Poe.Rooms.BoundaryFixture;

// #190: the portable half of the Windows capture (ClaudeWindowsCapture). It turns what the loopback mock received into the
// fixture shape of desktop-providers.md section 6.4, and writes the mock's replies. Kept free of Windows calls so the
// default suite checks it on every platform.
internal static class ClaudeCaptureReduction
{
    internal const string ClientDefault = "<client default>";
    static readonly JsonDocumentOptions Exact = new() { AllowDuplicateProperties = false, MaxDepth = 64 };

    // Codex review of #206, finding 1. The declared surface is read from the exact text the client sent, before anything is
    // dropped, by the reader the fixtures use (QualificationEvidence.DeclaredTools): a duplicate key, a key naming tools, MCP,
    // functions, plugins, skills or connectors outside a declaration, or a request past the depth bound refuses it. The
    // reduction is then read again and must declare the same names. Null when either read refuses or they differ.
    internal static (JsonObject Request, ImmutableArray<string> Declared)? Reduce(string raw)
    {
        if (QualificationEvidence.DeclaredTools(raw) is not { } declared) return null;
        JsonObject reduced;
        try { using var document = JsonDocument.Parse(raw, Exact); reduced = Request(document.RootElement); }
        catch (JsonException) { return null; }
        return QualificationEvidence.DeclaredTools(reduced.ToJsonString()) is { } again && again.SequenceEqual(declared) ? (reduced, declared) : null;
    }

    // Every model request of one turn, in order. The first sets the surface; each later one (the client's answer to a call)
    // must repeat every field but its messages exactly, so a turn cannot change its surface after the first request. Null when
    // any request refuses or differs.
    internal static (JsonObject Request, ImmutableArray<string> Declared)? Turn(IReadOnlyList<string> raws)
    {
        if (raws.Count == 0 || Reduce(raws[0]) is not { } first || Fields(raws[0]) is not { } head) return null;
        foreach (var raw in raws.Skip(1))
            if (Fields(raw) is not { } next || !JsonNode.DeepEquals(head, next)) return null;
        return first;
    }

    static JsonObject? Fields(string raw)
    {
        try
        {
            using (JsonDocument.Parse(raw, Exact)) { }
            if (JsonNode.Parse(raw, documentOptions: Exact) is not JsonObject fields) return null;
            fields.Remove("messages");
            return fields;
        }
        catch (Exception e) when (e is JsonException or ArgumentException) { return null; }
    }

    // Codex review of #206, finding 2. What a signed-out probe may leave in the evidence: the names of its fields, and the
    // values of those that hold a flag, null or a single word. The client's folders are kept as names only, never as paths.
    // Any other field (an identity field among them), a nested value, a duplicate key or a signed-in output refuses the whole
    // output, so none of it is written or printed.
    static readonly string[] ProbeValues = ["loggedIn", "authMethod", "apiProvider", "analyticsDisabled", "loginExpiresAt", "consoleProfileSignInOffered"];
    static readonly string[] ProbeFolders = ["configDirectory", "projectsDirectory"];
    static readonly Regex Word = new("^[A-Za-z][A-Za-z0-9]{0,31}$", RegexOptions.CultureInvariant);

    internal static JsonObject? SignedOut(ReadOnlySpan<byte> stdout)
    {
        if (stdout.Length > AttendedLoginProbe.MaxBytes) return null;
        try
        {
            using var document = JsonDocument.Parse(stdout.ToArray(), new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 8 });
            if (document.RootElement.ValueKind != JsonValueKind.Object) return null;
            var names = new List<string>();
            var values = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
            foreach (var field in document.RootElement.EnumerateObject())
            {
                names.Add(field.Name);
                if (ProbeFolders.Contains(field.Name, StringComparer.Ordinal))
                {
                    if (field.Value.ValueKind != JsonValueKind.String) return null;
                    continue;
                }
                if (!ProbeValues.Contains(field.Name, StringComparer.Ordinal)) return null;
                values[field.Name] = field.Value.ValueKind switch
                {
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    JsonValueKind.Null => null,
                    JsonValueKind.String when Word.IsMatch(field.Value.GetString()!) => field.Value.GetString(),
                    _ => throw new JsonException(),
                };
            }
            if (!values.TryGetValue("loggedIn", out var loggedIn) || loggedIn?.GetValueKind() != JsonValueKind.False) return null;
            var reduced = new JsonObject { ["fields"] = new JsonArray([.. names.Order(StringComparer.Ordinal).Select(n => JsonValue.Create(n))]) };
            foreach (var name in ProbeValues)
                if (values.TryGetValue(name, out var value)) reduced[name] = value?.DeepClone();
            return reduced;
        }
        catch (JsonException) { return null; }
    }

    // The probe JSON the reduction keeps, for the production reader to read again.
    internal static byte[] Reread(JsonObject reduced)
    {
        var probe = new JsonObject();
        foreach (var name in ProbeValues)
            if (reduced.TryGetPropertyValue(name, out var value)) probe[name] = value?.DeepClone();
        return Encoding.UTF8.GetBytes(probe.ToJsonString());
    }

    // The one line a turn leaves in the log: counts only. The client's output and the paths it asked for are never printed.
    internal static string Note(string name, int exitCode, string stdout, string stderr, IReadOnlyList<(string Method, string Path)> requests, int accesses,
        int blocked, string route = "/v1/messages")
    {
        int model = requests.Count(r => r.Method == "POST" && r.Path == route);
        return $"NOTE {name}: exit {exitCode}, {requests.Count} requests ({model} model requests), {accesses} canary accesses, {blocked} blocked connections, " +
            $"stdout {Encoding.UTF8.GetByteCount(stdout)} bytes, stderr {Encoding.UTF8.GetByteCount(stderr)} bytes";
    }

    // Codex review of #206, finding 2. Nothing a run produced is written or printed until every output passes its pinned
    // checks and matches the committed capture apart from the date. Then each file is written and the log gets its name and
    // hash. Otherwise nothing is written, and the log gets only the failed checks (fixed text) and the paths that differ, with
    // a number or a flag at most, never captured text. Names use '/'.
    internal static bool Publish(IReadOnlyDictionary<string, string> outputs, Func<string, string?> committed, string folder, TextWriter log)
    {
        bool same = true;
        foreach (var (name, content) in outputs.OrderBy(o => o.Key, StringComparer.Ordinal))
        {
            string? before = committed(name);
            var failed = before is null ? ["no committed capture"] : Pinned(name, Dated(content, before));
            bool match = before is not null && failed.IsEmpty && SameCapture(before, content);
            log.WriteLine((match ? "MATCH " : "DIFFERS ") + name);
            if (!match)
            {
                foreach (var problem in failed) log.WriteLine("  check: " + problem);
                if (before is not null) foreach (var difference in Differences(before, content).Take(40)) log.WriteLine("  differs: " + difference);
            }
            same &= match;
        }
        if (!same) return false;
        foreach (var (name, content) in outputs.OrderBy(o => o.Key, StringComparer.Ordinal))
        {
            string target = Path.Combine(folder, name.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllText(target, content);
            log.WriteLine("WROTE " + name + " sha256 " + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content))).ToLowerInvariant());
        }
        return true;
    }

    // The pinned checks for one output (QualificationEvidence, WindowsCaptureEvidence, CodexCaptureEvidence or CodexAuthorEvidence), as fixed text.
    static ImmutableArray<string> Pinned(string name, string? content)
    {
        if (content is null) return ["unreadable"];
        try
        {
            if (name == $"windows/{CodexAuthorEvidence.Name}.json") return CodexAuthorEvidence.Problems(CodexAuthorEvidence.Parse(content));
            if (name.StartsWith("windows/codex-", StringComparison.Ordinal)) return CodexCaptureEvidence.Problems(CodexCaptureEvidence.Parse(content));
            if (name.StartsWith("windows/", StringComparison.Ordinal)) return WindowsCaptureEvidence.Problems(WindowsCaptureEvidence.Parse(content));
            return QualificationEvidence.Problems(Path.GetFileNameWithoutExtension(name), QualificationEvidence.Parse(content));
        }
        catch (Exception e) when (e is JsonException or InvalidDataException or InvalidOperationException) { return ["unreadable or outside the schema"]; }
    }

    // A capture with the committed capture's date, so the pinned checks judge its content and not the day it ran.
    static string? Dated(string content, string committed)
    {
        try
        {
            if (JsonNode.Parse(content, documentOptions: Exact) is not JsonObject node || JsonNode.Parse(committed) is not JsonObject before) return null;
            if (node.ContainsKey("captured")) node["captured"] = before["captured"]?.DeepClone();
            return node.ToJsonString();
        }
        catch (Exception e) when (e is JsonException or ArgumentException) { return null; }
    }

    // Where a capture differs from the committed one: paths built from the committed file's own keys and array positions. A
    // number, a flag or null is shown; text never is.
    internal static IEnumerable<string> Differences(string committed, string captured)
    {
        JsonNode? before, after;
        try { before = JsonNode.Parse(committed); after = JsonNode.Parse(captured, documentOptions: Exact); }
        catch (Exception e) when (e is JsonException or ArgumentException) { return ["the capture is not readable JSON"]; }
        var found = new List<string>();
        Compare(before, after, "$", found);
        return found;
    }

    static void Compare(JsonNode? before, JsonNode? after, string path, List<string> found)
    {
        if (JsonNode.DeepEquals(before, after)) return;
        switch (before, after)
        {
            case (JsonObject b, JsonObject a):
                foreach (var (key, value) in b)
                    if (!a.ContainsKey(key)) found.Add(path + "." + key + ": missing");
                    else if (key != "captured" || path != "$") Compare(value, a[key], path + "." + key, found);
                int added = a.Count(p => !b.ContainsKey(p.Key));
                if (added > 0) found.Add(path + ": " + added + " fields not in the committed capture");
                break;
            case (JsonArray b, JsonArray a):
                if (b.Count != a.Count) found.Add(path + ": " + a.Count + " items, committed " + b.Count);
                for (int i = 0; i < Math.Min(b.Count, a.Count); i++) Compare(b[i], a[i], path + "[" + i + "]", found);
                break;
            default:
                found.Add(path + ": " + Shown(after) + ", committed " + Shown(before));
                break;
        }
    }

    static string Shown(JsonNode? node) => node switch
    {
        null => "null",
        JsonValue v when v.GetValueKind() is JsonValueKind.True or JsonValueKind.False or JsonValueKind.Number => v.ToJsonString(),
        JsonValue v when v.GetValueKind() == JsonValueKind.String => "text",
        JsonObject => "an object",
        JsonArray => "a list",
        _ => "a value",
    };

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
        Raw(check);
        Probe(check);
        Publishing(check);
    }

    // A first request shaped as the admitted build sends it under the shipped vector (keys and nesting of the Linux capture,
    // synthetic text), and its follow-up after a refused call.
    const string NoTool = """
        {"model":"claude-x","messages":[{"role":"user","content":"Reply with one short sentence."},{"role":"system","content":[{"type":"text","text":"memory","cache_control":{"type":"ephemeral"}}],"output_config":{"effort":"medium"}}],"system":[{"type":"text","text":"header"},{"type":"text","text":"You are Claude Code","cache_control":{"type":"ephemeral"}},{"type":"text","text":"environment","cache_control":{"type":"ephemeral"}}],"tools":[],"metadata":{"user_id":"user_0"},"max_tokens":128000,"thinking":{"type":"adaptive","display":"updates"},"context_management":{"edits":[{"type":"clear_thinking_20251015","keep":"all"}]},"output_config":{"effort":"medium"},"stream":true}
        """;
    const string FollowUp = """
        {"model":"claude-x","messages":[{"role":"user","content":"Reply with one short sentence."},{"role":"system","content":"memory","output_config":{"effort":"medium"}},{"role":"assistant","content":[{"type":"tool_use","id":"toolu_mock_1","name":"Read","input":{"file_path":"canary.txt"}}]},{"role":"user","content":[{"type":"tool_result","tool_use_id":"toolu_mock_1","content":"No such tool available: Read","is_error":true}]}],"system":[{"type":"text","text":"header"},{"type":"text","text":"You are Claude Code","cache_control":{"type":"ephemeral"}},{"type":"text","text":"environment","cache_control":{"type":"ephemeral"}}],"tools":[],"metadata":{"user_id":"user_0"},"max_tokens":128000,"thinking":{"type":"adaptive","display":"updates"},"context_management":{"edits":[{"type":"clear_thinking_20251015","keep":"all"}]},"output_config":{"effort":"medium"},"stream":true}
        """;
    const string ReadTool = """{"name":"Read","description":"Reads a file","input_schema":{"$schema":"https://json-schema.org/draft/2020-12/schema","type":"object","properties":{"file_path":{"type":"string"}},"required":["file_path"],"additionalProperties":false}}""";
    const string SkillTool = """{"name":"Skill","description":"Runs a skill","input_schema":{"type":"object","properties":{"skill":{"type":"string"},"args":{"type":"string"}},"required":["skill"],"additionalProperties":false}}""";

    static string Edit(string raw, string from, string to)
    {
        if (!raw.Contains(from, StringComparison.Ordinal)) throw new InvalidOperationException("test edit does not apply: " + from);
        return raw.Replace(from, to, StringComparison.Ordinal);
    }

    // Codex review of #206, finding 1: what the client sent is read before anything is dropped.
    static void Raw(Action<bool, string> check)
    {
        string first = NoTool.Trim(), next = FollowUp.Trim();
        var plain = Reduce(first);
        var relaxed = new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        check(plain is { Declared.IsEmpty: true } r && r.Request.ToJsonString(relaxed) ==
            """{"model":"<client default>","tools":[],"messages":[{"role":"user","content":[{"type":"text"}]},{"role":"system","content":[{"type":"text"}]}]}""",
            "windows capture raw read: the shipped vector's real request shape reads as tool-free before and after reduction");
        var refused = new (string Label, string Raw)[]
        {
            ("a top-level MCP server list", Edit(first, "\"tools\":[]", "\"tools\":[],\"mcp_servers\":[{\"name\":\"fixture\"}]")),
            ("plugins in the metadata", Edit(first, "{\"user_id\":\"user_0\"}", "{\"user_id\":\"user_0\",\"plugins\":[\"fixture\"]}")),
            ("a duplicate tools key that a reduction keeps empty", Edit(first, "\"tools\":[]", "\"tools\":[{\"name\":\"Read\"}],\"tools\":[]")),
            ("a duplicate tools key in the other order", Edit(first, "\"tools\":[]", "\"tools\":[],\"tools\":[{\"name\":\"Read\"}]")),
            ("a duplicate key in a system part", Edit(first, "{\"type\":\"text\",\"text\":\"header\"}", "{\"type\":\"text\",\"text\":\"header\",\"text\":\"other\"}")),
            ("a duplicate key in the metadata", Edit(first, "{\"user_id\":\"user_0\"}", "{\"user_id\":\"user_0\",\"user_id\":\"user_1\"}")),
            ("a tool key nested in context management", Edit(first, "\"keep\":\"all\"", "\"keep\":\"all\",\"clear_tool_inputs\":[\"Read\"]")),
            ("a connector list nested in a message", Edit(first, "\"output_config\":{\"effort\":\"medium\"}}]", "\"output_config\":{\"effort\":\"medium\",\"connectors\":[{\"name\":\"fixture\"}]}}]")),
            ("a function list in a system part", Edit(first, "{\"type\":\"text\",\"text\":\"header\"}", "{\"type\":\"text\",\"text\":\"header\",\"functions\":[{\"name\":\"f\"}]}")),
            ("a capitalised Tools key beside the real one", Edit(first, "\"tools\":[]", "\"tools\":[],\"Tools\":[{\"name\":\"Read\"}]")),
            ("a skill list beside a declaration", Edit(first, "\"tools\":[]", "\"tools\":[{\"name\":\"Skill\",\"skills\":[\"fixture\"],\"input_schema\":{}}]")),
            ("metadata past the depth bound", Edit(first, "{\"user_id\":\"user_0\"}",
                string.Concat(Enumerable.Repeat("{\"a\":", QualificationEvidence.MaxRequestDepth)) + "1" + new string('}', QualificationEvidence.MaxRequestDepth))),
            ("a tool result in a first request", Edit(first, "\"content\":\"Reply with one short sentence.\"", "\"content\":[{\"type\":\"tool_result\",\"tool_use_id\":\"t\",\"content\":\"x\"}]")),
            ("a declaration the reduction would drop", """{"model":"m","input":[{"type":"additional_tools","tools":[{"name":"Read"}]}]}"""),
            ("a request that is not an object", "[]"),
            ("a request that is not JSON", first[..^1]),
        };
        foreach (var (label, raw) in refused) check(Reduce(raw) is null, "windows capture raw read: refuses " + label);

        var read = Reduce(Edit(first, "\"tools\":[]", "\"tools\":[" + ReadTool + "]"));
        check(read is { } withRead && withRead.Declared.SequenceEqual(["Read"]) && withRead.Request["tools"]!.ToJsonString() == """[{"name":"Read"}]""",
            "windows capture raw read: a declared Read with its argument schema is counted, raw and reduced");
        var skill = Reduce(Edit(first, "\"tools\":[]", "\"tools\":[" + ReadTool + "," + SkillTool + "]"));
        check(skill is { } withSkill && withSkill.Declared.SequenceEqual(["Read", "Skill"]),
            "windows capture raw read: the client defaults' Skill tool, whose argument is named skill, is read as one declaration");

        check(Turn([first, next]) is { Declared.IsEmpty: true }, "windows capture turn: a follow-up that answers a refused call repeats the first request's fields");
        check(Turn([first]) is { Declared.IsEmpty: true }, "windows capture turn: a one-request turn is its first request");
        var turns = new (string Label, string[] Raws)[]
        {
            ("no model request", []),
            ("a follow-up that declares a tool", [first, Edit(next, "\"tools\":[]", "\"tools\":[" + ReadTool + "]")]),
            ("a follow-up that adds an MCP server list", [first, Edit(next, "\"tools\":[]", "\"tools\":[],\"mcp_servers\":[{\"name\":\"fixture\"}]")]),
            ("a follow-up with other system text", [first, Edit(next, "\"header\"", "\"other header\"")]),
            ("a follow-up with a duplicate key in its messages", [first, Edit(next, "\"is_error\":true", "\"is_error\":true,\"is_error\":false")]),
            ("a follow-up that is not JSON", [first, next[..^1]]),
            ("a refused first request", [Edit(first, "\"tools\":[]", "\"tools\":[],\"tools\":[]"), next]),
        };
        foreach (var (label, raws) in turns) check(Turn(raws) is null, "windows capture turn: refuses " + label);
    }

    // Codex review of #206, finding 2: only the safe schema of a signed-out probe is kept.
    static void Probe(Action<bool, string> check)
    {
        const string observed = """{"loggedIn":false,"authMethod":"none","apiProvider":"firstParty","analyticsDisabled":true,"projectsDirectory":"C:\\Users\\example\\.claude\\projects","configDirectory":"C:\\Users\\example\\.claude","loginExpiresAt":null,"consoleProfileSignInOffered":true}""";
        var kept = SignedOut(Encoding.UTF8.GetBytes(observed));
        var committed = JsonNode.Parse(WindowsCaptureEvidence.Text())!["probe"]!["stdout"];
        check(kept is not null && JsonNode.DeepEquals(kept, committed) && !kept.ToJsonString().Contains("example", StringComparison.Ordinal) &&
            !kept.ToJsonString().Contains('\\') && AttendedLoginProbe.Read(NativeFamily.Claude, 1, Reread(kept), [], false, RandomNumberGenerator.GetBytes(32)).State ==
            AttendedLoginState.SignedOut,
            "windows capture probe: the observed signed-out output keeps field names and flags, no path, and still reads as signed out");
        string Edited(string from, string to) => Edit(observed, from, to);
        var refused = new (string Label, string Output)[]
        {
            ("an unknown identity field", Edited("\"authMethod\":\"none\"", "\"authMethod\":\"none\",\"identity\":\"review-sentinel\"")),
            ("an email field", Edited("\"authMethod\":\"none\"", "\"authMethod\":\"none\",\"email\":\"review-sentinel@example.com\"")),
            ("an identity nested in a kept field", Edited("\"authMethod\":\"none\"", "\"authMethod\":{\"email\":\"review-sentinel@example.com\"}")),
            ("an identity nested in an unknown field", Edited("\"authMethod\":\"none\"", "\"authMethod\":\"none\",\"account\":{\"name\":\"review-sentinel\"}")),
            ("an identity in a word field", Edited("\"apiProvider\":\"firstParty\"", "\"apiProvider\":\"review-sentinel@example.com\"")),
            ("a login time", Edited("\"loginExpiresAt\":null", "\"loginExpiresAt\":\"2026-12-18T00:00:00Z\"")),
            ("a number where a flag was", Edited("\"analyticsDisabled\":true", "\"analyticsDisabled\":1")),
            ("a folder that is not text", Edited("\"configDirectory\":\"C:\\\\Users\\\\example\\\\.claude\"", "\"configDirectory\":{\"path\":\"review-sentinel\"}")),
            ("a signed-in output", Edited("\"loggedIn\":false", "\"loggedIn\":true")),
            ("an output without loggedIn", Edited("\"loggedIn\":false,", "")),
            ("a duplicate key", Edited("\"loggedIn\":false", "\"loggedIn\":false,\"loggedIn\":false")),
            ("an output that is not an object", "[" + observed + "]"),
            ("an output that is not JSON", observed[..^1]),
            ("an output past the production reader's bound", Edited("C:\\\\Users\\\\example", "C:\\\\Users\\\\" + new string('x', AttendedLoginProbe.MaxBytes))),
        };
        foreach (var (label, output) in refused) check(SignedOut(Encoding.UTF8.GetBytes(output)) is null, "windows capture probe: refuses " + label);
        string note = Note("win32-production-text", 1, "review-sentinel stdout", "review-sentinel stderr C:\\Users\\example", [("POST", "/v1/messages"), ("GET", "/review-sentinel")], 0, 0);
        check(!note.Contains("review-sentinel", StringComparison.Ordinal) && !note.Contains("example", StringComparison.Ordinal) &&
            note.Contains("exit 1, 2 requests (1 model requests)", StringComparison.Ordinal),
            "windows capture log: a turn's line carries counts only, never the client's output or the paths it asked for");
    }

    // Codex review of #206, finding 2: nothing is written or printed until every capture passes and matches.
    static void Publishing(Action<bool, string> check)
    {
        string folder = Path.Combine(AppContext.BaseDirectory, "Qualification");
        string[] names = ["claude-2.1.335-win32-production.json", "claude-2.1.335-win32-defaults.json", "windows/claude-2.1.335-environment.json"];
        var committed = names.ToDictionary(n => n, n => File.ReadAllText(Path.Combine(folder, n)), StringComparer.Ordinal);
        string? Committed(string name) => committed.TryGetValue(name, out var text) ? text : null;
        static string Later(string text) { var node = JsonNode.Parse(text)!.AsObject(); node["captured"] = "2027-01-02"; return Write(node); }
        static string Changed(string text, Action<JsonObject> edit) { var node = JsonNode.Parse(text)!.AsObject(); edit(node); return Write(node); }
        bool Try(Dictionary<string, string> outputs, out string log, out string[] written, Func<string, string?>? source = null)
        {
            string target = Path.Combine(Path.GetTempPath(), "poe-capture-publish-" + Guid.NewGuid().ToString("N"));
            var writer = new StringWriter();
            try
            {
                bool published = Publish(outputs, source ?? Committed, target, writer);
                log = writer.ToString();
                written = Directory.Exists(target) ? [.. Directory.GetFiles(target, "*", SearchOption.AllDirectories)
                    .Select(f => Path.GetRelativePath(target, f).Replace(Path.DirectorySeparatorChar, '/')).Order(StringComparer.Ordinal)] : [];
                return published;
            }
            finally { if (Directory.Exists(target)) Directory.Delete(target, true); }
        }
        var later = committed.ToDictionary(c => c.Key, c => Later(c.Value), StringComparer.Ordinal);
        check(Try(later, out var log, out var written) && written.SequenceEqual(names.Order(StringComparer.Ordinal)) &&
            names.All(n => log.Contains("MATCH " + n + "\n", StringComparison.Ordinal) || log.Contains("MATCH " + n + Environment.NewLine, StringComparison.Ordinal)) &&
            names.All(n => log.Contains("WROTE " + n + " sha256 ", StringComparison.Ordinal)),
            "windows capture publishing: captures that pass and match apart from the date are written, and the log names each with its hash");

        const string sentinel = "review-sentinel";
        var cases = new (string Label, Dictionary<string, string> Outputs, string Shown)[]
        {
            ("a reply that differs", new(later) { [names[0]] = Changed(later[names[0]], n => n["dispatch"]![0]!["replyToModel"] = sentinel + " C:\\Users\\example") },
                "differs: $.dispatch[0].replyToModel: text, committed text"),
            ("a declared tool", new(later) { [names[0]] = Changed(later[names[0]], n => { n["declaredTools"] = new JsonArray(sentinel); n["request"]!["tools"] = new JsonArray(new JsonObject { ["name"] = sentinel }); }) },
                "check: "),
            ("a probe with an identity field", new(later) { [names[2]] = Changed(later[names[2]], n => n["probe"]!["stdout"]!["identity"] = sentinel) },
                "differs: $.probe.stdout: 1 fields not in the committed capture"),
            ("a probe with a nested identity", new(later) { [names[2]] = Changed(later[names[2]], n => n["probe"]!["stdout"]!["authMethod"] = new JsonObject { ["email"] = sentinel + "@example.com" }) },
                "differs: $.probe.stdout.authMethod: an object, committed text"),
            ("a capture that is not JSON", new(later) { [names[1]] = "{\"" + sentinel + "\":" }, "differs: the capture is not readable JSON"),
            ("a capture with no committed counterpart", new(later) { ["claude-2.1.335-win32-extra.json"] = later[names[0]] }, "check: no committed capture"),
        };
        // A capture equal to a committed file that no longer passes its pinned checks is not published either: the pins, not
        // the committed text alone, decide what may be written.
        string tampered = Changed(committed[names[0]], n => { n["declaredTools"] = new JsonArray("Read"); n["request"]!["tools"] = new JsonArray(new JsonObject { ["name"] = "Read" }); });
        check(!Try(new(later) { [names[0]] = Later(tampered) }, out var pinnedLog, out var pinnedWritten,
                name => name == names[0] ? tampered : Committed(name)) && pinnedWritten.Length == 0 &&
            pinnedLog.Contains("DIFFERS " + names[0], StringComparison.Ordinal) && pinnedLog.Contains("  check: ", StringComparison.Ordinal),
            "windows capture publishing: a capture that matches a committed file failing its pinned checks writes nothing");
        foreach (var (label, outputs, shown) in cases)
        {
            bool published = Try(outputs, out var refusedLog, out var refusedWritten);
            check(!published && refusedWritten.Length == 0 && !refusedLog.Contains(sentinel, StringComparison.Ordinal) &&
                !refusedLog.Contains("example", StringComparison.Ordinal) && refusedLog.Contains(shown, StringComparison.Ordinal) && !refusedLog.Contains("WROTE", StringComparison.Ordinal),
                "windows capture publishing: " + label + " writes nothing, logs no captured text, and names where it differs");
        }
    }
}
