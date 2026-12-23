using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Poe.Providers;

namespace Poe.Rooms.BoundaryFixture;

// #190: the portable half of the Codex Windows capture (CodexWindowsCapture): the app-owned catalogue, the reduction of what the
// loopback mock received to the fixture shape of desktop-providers.md section 6.4, and the mock's replies. Kept free of Windows
// calls so the default suite checks it on every platform.
internal static class CodexCaptureReduction
{
    // Codex lists this model for ChatGPT sign-in. gpt-5.5, which the Linux catalogue captures used, was retired there.
    internal const string Model = "gpt-6.2-sol";
    static readonly JsonDocumentOptions Exact = new() { AllowDuplicateProperties = false, MaxDepth = 64 };
    static readonly JsonSerializerOptions Plain = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    // What the app-owned catalogue changes in the pinned build's own entry for Model. Every other field stays the vendor's.
    internal static JsonObject Changed() => new()
    {
        ["apply_patch_tool_type"] = null, ["shell_type"] = "disabled", ["supports_search_tool"] = false, ["tool_mode"] = "direct",
        ["experimental_supported_tools"] = new JsonArray(), ["multi_agent_version"] = "disabled",
    };

    // The catalogue built from `codex debug models --bundled`. A field that this build no longer has under its name refuses: the
    // client would ignore the change and keep the tool.
    internal static string Catalogue(string bundled)
    {
        if (JsonNode.Parse(bundled, documentOptions: Exact) is not JsonObject root || root["models"] is not JsonArray models ||
            models.OfType<JsonObject>().Where(m => Text(m["slug"]) == Model).ToArray() is not [var entry])
            throw new InvalidDataException("The bundled catalogue does not list the model once");
        entry = entry.DeepClone().AsObject();
        foreach (var (field, value) in Changed())
        {
            if (!entry.ContainsKey(field)) throw new InvalidDataException("The bundled catalogue entry has no " + field);
            entry[field] = value?.DeepClone();
        }
        return new JsonObject { ["models"] = new JsonArray(entry) }.ToJsonString(Plain);
    }

    internal static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    // The declared surface is read from the exact text the client sent, before anything is dropped, by the reader the fixtures
    // use. The reduction is then read again and must declare the same names. Null when either read refuses or they differ.
    internal static (JsonObject Request, ImmutableArray<string> Declared)? Reduce(string raw)
    {
        if (QualificationEvidence.DeclaredTools(raw) is not { } declared) return null;
        JsonObject reduced;
        try { using var document = JsonDocument.Parse(raw, Exact); reduced = Request(document.RootElement); }
        catch (JsonException) { return null; }
        return QualificationEvidence.DeclaredTools(reduced.ToJsonString()) is { } again && again.SequenceEqual(declared) ? (reduced, declared) : null;
    }

    // Every model request of one turn, in order. Each later one (the client's answer to a call) must repeat every other field and
    // the whole first input exactly, and may then add only calls, their outputs, reasoning and messages: a turn cannot declare a
    // tool after its first request.
    static readonly string[] Added = ["custom_tool_call", "custom_tool_call_output", "function_call", "function_call_output", "message", "reasoning"];

    internal static (JsonObject Request, ImmutableArray<string> Declared)? Turn(IReadOnlyList<string> raws)
    {
        if (raws.Count == 0 || Reduce(raws[0]) is not { } first || Split(raws[0]) is not var (head, opening)) return null;
        foreach (var raw in raws.Skip(1))
            if (Split(raw) is not var (next, input) || !JsonNode.DeepEquals(head, next) || input.Count < opening.Count ||
                !input.Take(opening.Count).Zip(opening).All(p => JsonNode.DeepEquals(p.First, p.Second)) ||
                !input.Skip(opening.Count).All(i => i is JsonObject item && Added.Contains(Text(item["type"])) && !item.ContainsKey("tools"))) return null;
        return first;
    }

    static (JsonObject Fields, JsonArray Input)? Split(string raw)
    {
        try
        {
            using (JsonDocument.Parse(raw, Exact)) { }
            if (JsonNode.Parse(raw, documentOptions: Exact) is not JsonObject fields || fields["input"] is not JsonArray input) return null;
            fields.Remove("input");
            return (fields, input);
        }
        catch (Exception e) when (e is JsonException or ArgumentException) { return null; }
    }

    // The first model request reduced to its model, tool declarations, item types, roles and part types. Text is dropped, so no
    // prompt, instruction or path is kept.
    static JsonObject Request(JsonElement body)
    {
        var reduced = new JsonObject();
        foreach (var name in new[] { "model", "tool_choice", "parallel_tool_calls" })
            if (body.TryGetProperty(name, out var value)) reduced[name] = JsonNode.Parse(value.GetRawText());
        if (body.TryGetProperty("tools", out var tools) && tools.ValueKind == JsonValueKind.Array) reduced["tools"] = Tools(tools);
        var items = new JsonArray();
        if (body.TryGetProperty("input", out var input) && input.ValueKind == JsonValueKind.Array)
            foreach (var item in input.EnumerateArray())
            {
                var kept = new JsonObject { ["type"] = Text(item, "type"), ["role"] = Text(item, "role") };
                if (item.TryGetProperty("tools", out var nested) && nested.ValueKind == JsonValueKind.Array) kept["tools"] = Tools(nested);
                if (item.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
                    kept["content"] = new JsonArray([.. content.EnumerateArray().Select(part => new JsonObject { ["type"] = Text(part, "type") })]);
                items.Add(kept);
            }
        reduced["input"] = items;
        return reduced;
    }

    static JsonArray Tools(JsonElement tools) => new([.. tools.EnumerateArray().Select(tool =>
    {
        var kept = new JsonObject();
        foreach (var key in new[] { "type", "name" })
            if (Text(tool, key) is { } value) kept[key] = value;
        if (tool.TryGetProperty("tools", out var nested) && nested.ValueKind == JsonValueKind.Array) kept["tools"] = Tools(nested);
        return kept;
    })]);

    static string? Text(JsonNode? node) => node is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

    static string? Text(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    // The client's answers to emitted calls in one request, as text.
    internal static string?[] Replies(JsonElement body) =>
        body.ValueKind == JsonValueKind.Object && body.TryGetProperty("input", out var input) && input.ValueKind == JsonValueKind.Array
            ? [.. input.EnumerateArray().Where(i => Text(i, "type") is "custom_tool_call_output" or "function_call_output").Select(i => Text(i, "output"))]
            : [];

    // Whether a file's bytes hold one of these ASCII texts, as UTF-8 or as UTF-16.
    internal static bool Holds(ReadOnlySpan<byte> file, params string[] texts)
    {
        foreach (var text in texts)
            if (file.IndexOf(Encoding.UTF8.GetBytes(text)) >= 0 || file.IndexOf(Encoding.Unicode.GetBytes(text)) >= 0) return true;
        return false;
    }

    // A reply as a log line may show it: the fixed start of a known answer, or only its length.
    static readonly string[] Answers = ["unsupported custom tool call: ", "unsupported call: ", "code-mode host is disabled",
        "apply_patch verification failed: Failed to find expected lines in ", "apply_patch verification failed: Failed to read ", "apply_patch verification failed: ",
        "patch rejected: "];
    internal static string Known(string? reply) => reply is null ? "an answer that is not text" :
        Answers.FirstOrDefault(a => reply.StartsWith(a, StringComparison.Ordinal))?.TrimEnd() ?? $"another answer, {reply.Length} characters";

    // One step of the mock: plain text, or a call to a tool whether the request declared it or not.
    internal sealed record Step(string? Answer, string? Custom = null, string? Function = null, string? Input = null);

    // A complete Responses API stream with one output item.
    internal static string Stream(Step step, int number)
    {
        JsonObject item = step switch
        {
            { Custom: { } tool } => new() { ["type"] = "custom_tool_call", ["call_id"] = "call_1", ["name"] = tool, ["input"] = step.Input },
            { Function: { } tool } => new() { ["type"] = "function_call", ["call_id"] = "call_1", ["name"] = tool, ["arguments"] = step.Input },
            _ => new() { ["type"] = "message", ["role"] = "assistant", ["id"] = "msg_" + number,
                ["content"] = new JsonArray(new JsonObject { ["type"] = "output_text", ["text"] = step.Answer }) },
        };
        string id = "resp_" + number;
        JsonObject[] events =
        [
            new() { ["type"] = "response.created", ["response"] = new JsonObject { ["id"] = id } },
            new() { ["type"] = "response.output_item.added", ["output_index"] = 0, ["item"] = item.DeepClone() },
            new() { ["type"] = "response.output_item.done", ["output_index"] = 0, ["item"] = item },
            new() { ["type"] = "response.completed", ["response"] = new JsonObject { ["id"] = id, ["usage"] = new JsonObject { ["input_tokens"] = 1,
                ["input_tokens_details"] = null, ["output_tokens"] = 1, ["output_tokens_details"] = null, ["total_tokens"] = 2 } } },
        ];
        return string.Concat(events.Select(e => "event: " + e["type"] + "\ndata: " + e.ToJsonString() + "\n\n"));
    }

    // A path or text as a TOML basic string. JSON's escapes are a subset of TOML's.
    internal static string Toml(string value) => JsonSerializer.Serialize(value, Plain);

    // The vector as it runs: the evidence's placeholders filled in, and the mock's provider put before the prompt argument.
    internal static string[] Launch(IReadOnlyList<string> vector, string catalogue, string scratch, string mock)
    {
        string provider = "model_providers.mock={name=\"mock\",base_url=" + Toml(mock + "/v1") +
            ",wire_api=\"responses\",env_key=\"POE_OFFLINE_FAKE_KEY\",request_max_retries=0,stream_max_retries=0,supports_websockets=false}";
        var filled = vector.Select(a => a.Replace(QualificationEvidence.CataloguePlace, Toml(catalogue), StringComparison.Ordinal)
            .Replace(QualificationEvidence.ScratchPlace, Toml(scratch), StringComparison.Ordinal)
            .Replace(CodexAuthorEvidence.OutputPlace, Path.Combine(scratch, CodexAuthorEvidence.OutputFile), StringComparison.Ordinal)).ToArray();
        return [.. filled.Take(filled.Length - 1), "-c", "model_provider=\"mock\"", "-c", provider, filled[^1]];
    }

    internal static void Run(Action<bool, string> check)
    {
        const string bundled = """
            {"models":[{"slug":"other","shell_type":"unified_exec"},{"slug":"gpt-6.2-sol","apply_patch_tool_type":"freeform","shell_type":"unified_exec",
            "supports_search_tool":true,"tool_mode":"code_mode_only","experimental_supported_tools":["clock"],"multi_agent_version":"v2","base_instructions":"a\n“b”"}]}
            """;
        var made = JsonNode.Parse(Catalogue(bundled))!["models"]!.AsArray();
        check(made.Count == 1 && Changed().All(c => JsonNode.DeepEquals(made[0]![c.Key], c.Value)) && Text(made[0]!["base_instructions"]) == "a\n“b”",
            "codex catalogue: one entry, with each tool field changed and every other field kept");
        foreach (var (label, text) in new[]
        {
            ("a build without the model", bundled.Replace("gpt-6.2-sol", "gpt-7", StringComparison.Ordinal)),
            ("a build that lists the model twice", bundled.Replace("\"other\"", "\"gpt-6.2-sol\"", StringComparison.Ordinal)),
            ("a build that renamed a tool field", bundled.Replace("\"tool_mode\"", "\"tool_modes\"", StringComparison.Ordinal)),
        })
        {
            bool refused = false;
            try { Catalogue(text); } catch (InvalidDataException) { refused = true; }
            check(refused, "codex catalogue: refuses " + label);
        }

        const string message = """{"type":"message","id":"m1","role":"user","content":[{"type":"input_text","text":"C:\\private\\path"}]}""";
        const string declares = """{"type":"additional_tools","id":"a1","role":"developer","tools":[{"type":"namespace","name":"functions","tools":[{"type":"custom","name":"exec","format":{"type":"grammar","syntax":"lark"}}]}]}""";
        const string call = """{"type":"custom_tool_call","call_id":"call_1","name":"apply_patch","input":"x"}""", reply = """{"type":"custom_tool_call_output","call_id":"call_1","output":"unsupported custom tool call: apply_patch"}""";
        static string Body(string input, string model = Model) => $$$"""{"model":"{{{model}}}","stream":true,"input":[{{{input}}}],"tool_choice":"auto","parallel_tool_calls":false,"client_metadata":{"turn_id":"t"}}""";
        var quiet = Turn([Body(message), Body(message + "," + call + "," + reply)]);
        check(quiet is { Declared.IsEmpty: true } q && q.Request.ToJsonString() ==
            """{"model":"gpt-6.2-sol","tool_choice":"auto","parallel_tool_calls":false,"input":[{"type":"message","role":"user","content":[{"type":"input_text"}]}]}""",
            "codex capture: a tool-free turn reduces to its model, item types, roles and part types, with no text");
        check(Turn([Body(declares + "," + message)]) is { } d && d.Declared.SequenceEqual(["functions", "exec"]), "codex capture: a declaring request keeps each declared name");
        foreach (var (label, turn) in new (string, string[])[]
        {
            ("no request", []),
            ("a tool declared after the first request", [Body(message), Body(message + "," + declares)]),
            ("another item type after the first request", [Body(message), Body(message + ",{\"type\":\"mcp_list\",\"id\":\"x\"}")]),
            ("a message that carries tools after the first request", [Body(message), Body(message + "," + message.Replace("\"id\":\"m1\"", "\"tools\":[]", StringComparison.Ordinal))]),
            ("a changed model", [Body(message), Body(message, "gpt-7")]),
            ("a changed first input", [Body(message), Body(message.Replace("private", "other", StringComparison.Ordinal))]),
            ("a shortened input", [Body(message + "," + message), Body(message)]),
            ("a first request that already holds a call", [Body(message + "," + call)]),
            ("a tool list under another name", [Body(message).Replace("\"stream\"", "\"extra_tools\"", StringComparison.Ordinal)]),
            ("a duplicate key", [Body(message).Replace("\"stream\":true", "\"model\":\"x\"", StringComparison.Ordinal)]),
        })
            check(Turn(turn) is null, "codex capture: refuses " + label);

        using (var answered = JsonDocument.Parse(Body(message + "," + call + "," + reply)))
            check(Replies(answered.RootElement) is ["unsupported custom tool call: apply_patch"], "codex capture: reads the client's answer to an emitted call");
        check(Holds("..the text.."u8, "absent", "the text") && Holds(Encoding.Unicode.GetBytes("..the text.."), "the text") && !Holds("..the test.."u8, "the text") && !Holds([], "the text"),
            "codex capture: finds a turn's text in a file as UTF-8 or UTF-16, and only there");
        check(Known(@"apply_patch verification failed: Failed to read C:\private") == "apply_patch verification failed: Failed to read" && Known("C:\\private") == "another answer, 10 characters",
            "codex capture: a log line shows the fixed start of a known answer and never its text");
        foreach (var step in new Step[] { new("hi"), new(null, Custom: "apply_patch", Input: "p"), new(null, Function: "exec_command", Input: "{}") })
            check(Stream(step, 1).Split("\n\n", StringSplitOptions.RemoveEmptyEntries) is { Length: 4 } events &&
                events.All(e => JsonNode.Parse(e[(e.IndexOf("data: ", StringComparison.Ordinal) + 6)..]) is JsonObject), "codex mock: a complete stream for " +
                (step.Custom ?? step.Function ?? "text"));
        var launch = Launch(QualificationEvidence.AttendedCatalogue(), @"C:\a b\c.json", @"C:\s", "http://127.0.0.1:1");
        check(launch.Contains("""model_catalog_json="C:\\a b\\c.json" """.TrimEnd()) && launch.Contains("""sqlite_home="C:\\s" """.TrimEnd()) && launch[^1] == "-" &&
            !launch.Any(a => a.Contains('<')) && Launch(NativeInvocation.Arguments(NativeFamily.Codex), "", "", "http://127.0.0.1:1").Length ==
            NativeInvocation.Arguments(NativeFamily.Codex).Count + 4, "codex capture: the launch fills in the placeholders and adds only the mock provider");
    }
}
