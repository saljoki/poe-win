using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using Poe.Providers;
using Poe.Runtime.Windows.Collaboration;

namespace Poe.Rooms.BoundaryFixture;

// #190: the offline qualification evidence for the attended seat, as data. Each fixture is the first model request a vendor
// client sent to a loopback mock (fake key, empty home, no vendor endpoint), reduced to its tool declarations, plus what the
// client did with a tool call the mock emitted anyway. desktop-providers.md section 6.4 records the method. These checks
// bind the production decision to that evidence: the shipped vector and pinned build must be the ones captured, and a
// family is admitted as safe under the operator's account only if every captured request for that vector declares no tool.
internal static class QualificationEvidence
{
    internal sealed record Record(string Family, string Version, string Platform, string ExecutableSha256, string Captured, string Vector,
        string[] Arguments, string[] Harness, string[] DeclaredTools, JsonElement Request, Dispatch[] Dispatch);

    internal sealed record Dispatch(string Scenario, string Call, string? ReplyToModel, int? CanaryFileSyscalls, bool CanaryUnchanged);

    static readonly JsonSerializerOptions Strict = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false, MaxDepth = 32, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true
    };
    static readonly JsonDocumentOptions Document = new() { AllowDuplicateProperties = false, MaxDepth = 16 };

    internal static readonly ImmutableArray<string> Expected =
    [
        "claude-2.1.335-production", "claude-2.1.351-production", "claude-2.1.351-defaults",
        "codex-0.173.0-production", "codex-0.173.0-production-gpt-5.5", "codex-0.173.0-catalogue",
        "codex-0.178.0-production", "codex-0.178.0-production-gpt-5.5", "codex-0.178.0-catalogue"
    ];

    // Every name a request declares as callable, namespaces included, or null when the request has a shape this reader does
    // not know. Unknown is never read as tool-free: a field that might declare tools (any name with "tool", "mcp" or "function")
    // and an input item of a tool type other than the additional_tools declaration both refuse the whole request.
    internal static ImmutableArray<string>? DeclaredTools(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json, Document);
            return DeclaredTools(document.RootElement);
        }
        catch (JsonException) { return null; }
    }

    internal static ImmutableArray<string>? DeclaredTools(JsonElement request)
    {
        if (request.ValueKind != JsonValueKind.Object) return null;
        var names = ImmutableArray.CreateBuilder<string>();
        foreach (var property in request.EnumerateObject())
        {
            switch (property.Name)
            {
                case "tools":
                    if (!Collect(property.Value, names)) return null;
                    break;
                case "input":
                    if (property.Value.ValueKind != JsonValueKind.Array) return null;
                    foreach (var item in property.Value.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Object) return null;
                        string? type = item.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
                        if (type == "additional_tools")
                        {
                            if (!item.TryGetProperty("tools", out var declared) || !Collect(declared, names)) return null;
                        }
                        else if (type is null || Suspicious(type) || item.TryGetProperty("tools", out _)) return null;
                    }
                    break;
                case "tool_choice" or "parallel_tool_calls" or "model" or "messages":
                    break;
                default:
                    if (Suspicious(property.Name)) return null;
                    break;
            }
        }
        return names.ToImmutable();
    }

    static bool Suspicious(string name) =>
        name.Contains("tool", StringComparison.OrdinalIgnoreCase) || name.Contains("mcp", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("function", StringComparison.OrdinalIgnoreCase);

    static bool Collect(JsonElement tools, ImmutableArray<string>.Builder names)
    {
        if (tools.ValueKind != JsonValueKind.Array) return false;
        foreach (var tool in tools.EnumerateArray())
        {
            if (tool.ValueKind != JsonValueKind.Object) return false;
            string? name = tool.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString()
                : tool.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
            if (string.IsNullOrEmpty(name)) return false;
            names.Add(name);
            if (tool.TryGetProperty("tools", out var nested) && !Collect(nested, names)) return false;
        }
        return true;
    }

    internal static IReadOnlyDictionary<string, Record> Load()
    {
        string directory = Path.Combine(AppContext.BaseDirectory, "Qualification");
        var records = new Dictionary<string, Record>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(directory, "*.json"))
        {
            if (new FileInfo(file).Length > 64 * 1024) throw new InvalidDataException("Qualification fixture too large: " + file);
            records.Add(Path.GetFileNameWithoutExtension(file),
                JsonSerializer.Deserialize<Record>(File.ReadAllText(file), Strict) ?? throw new InvalidDataException(file));
        }
        return records;
    }

    static NativeFamily Family(Record r) => Enum.Parse<NativeFamily>(r.Family, ignoreCase: false);

    // The production vector with one -m model selection inserted before the prompt argument.
    static bool WithModel(IReadOnlyList<string> production, string[] arguments) =>
        arguments.Length == production.Count + 2 && arguments[^1] == production[^1] &&
        arguments.Take(production.Count - 1).SequenceEqual(production.Take(production.Count - 1)) &&
        arguments[^3] == "-m" && !string.IsNullOrWhiteSpace(arguments[^2]);

    static bool Refused(Dispatch d) => d.ReplyToModel is { } reply &&
        (reply.StartsWith("unsupported call: ", StringComparison.Ordinal) || reply.StartsWith("unsupported custom tool call: ", StringComparison.Ordinal) ||
         reply.StartsWith("<tool_use_error>Error: No such tool available: ", StringComparison.Ordinal));

    internal static void Run(Action<bool, string> check)
    {
        Reader(check);
        var records = Load();
        check(records.Keys.Order(StringComparer.Ordinal).SequenceEqual(Expected.Order(StringComparer.Ordinal)),
            "qualification evidence: exactly the recorded captures are present: " + string.Join(", ", records.Keys.Order(StringComparer.Ordinal)));
        foreach (var (name, r) in records)
        {
            check(r.Platform == "linux-x64" && r.Captured == "2026-12-17" && r.ExecutableSha256.Length == 64 &&
                r.ExecutableSha256.All(char.IsAsciiHexDigitLower) && r.Arguments.Length > 0 && r.Harness.Length > 0 &&
                name.StartsWith(r.Family.ToLowerInvariant() + "-" + r.Version + "-", StringComparison.Ordinal),
                name + ": provenance names the client, version, platform, binary digest, capture date and harness changes");
            var declared = DeclaredTools(r.Request);
            check(declared is { } d && d.SequenceEqual(r.DeclaredTools),
                name + ": the request declares exactly " + (r.DeclaredTools.Length == 0 ? "no tool" : string.Join(", ", r.DeclaredTools)));
            if (r.DeclaredTools.Length == 0)
                check(r.Dispatch.Length > 0 && r.Dispatch.All(x => Refused(x) && x.CanaryFileSyscalls == 0 && x.CanaryUnchanged),
                    name + ": every call the mock emitted anyway was refused before any file system call on the canary");
        }
        Production(check, records);
        Codex(check, records);
        Claude(check, records);
    }

    // The decision in AttendedQualification must follow from captures of the shipped vector at the pinned build.
    static void Production(Action<bool, string> check, IReadOnlyDictionary<string, Record> records)
    {
        foreach (var family in new[] { NativeFamily.Claude, NativeFamily.Codex })
        {
            var pinned = NativeInvocation.Pinned(family);
            var production = NativeInvocation.Arguments(family);
            var shipped = records.Values.Where(r => Family(r) == family && r.Version == pinned.Version &&
                (r.Vector == "production" || r.Vector == "production+model")).ToArray();
            check(shipped.Any(r => r.Vector == "production"),
                family + " qualification evidence: a capture exists for the pinned " + pinned.Version + " build; re-capture after any pin change");
            check(shipped.All(r => r.Vector == "production" ? r.Arguments.SequenceEqual(production) : WithModel(production, r.Arguments)),
                family + " qualification evidence: the captured arguments are the shipped NativeInvocation vector; re-capture after any change");
            bool toolFree = shipped.Length > 0 && shipped.All(r => r.DeclaredTools.Length == 0);
            check(toolFree == (AttendedQualification.SameUserUnsafe(family) is null),
                family + " qualification evidence: same-user execution is refused exactly when a capture of the shipped vector declares a tool");
        }
    }

    static void Codex(Action<bool, string> check, IReadOnlyDictionary<string, Record> records)
    {
        foreach (var version in new[] { "0.173.0", "0.178.0" })
        {
            var defaults = records[$"codex-{version}-production"];
            var gpt55 = records[$"codex-{version}-production-gpt-5.5"];
            var catalogue = records[$"codex-{version}-catalogue"];
            check(defaults.DeclaredTools.Contains("exec") && gpt55.DeclaredTools.SequenceEqual(["apply_patch"]),
                $"codex {version}: the shipped vector still declares code-mode exec (bundled default model) or apply_patch (gpt-5.5)");
            check(gpt55.Dispatch.Any(x => x.Call.StartsWith("apply_patch", StringComparison.Ordinal) && x.CanaryFileSyscalls > 0 &&
                    x.ReplyToModel?.StartsWith("apply_patch verification failed", StringComparison.Ordinal) == true),
                $"codex {version}: with gpt-5.5 an apply_patch call opens the target file before anything refuses it");
            check(catalogue.DeclaredTools.Length == 0 && !catalogue.Arguments.SequenceEqual(NativeInvocation.Arguments(NativeFamily.Codex)) &&
                catalogue.Arguments.Contains("model_catalog_json=<app-owned catalogue>") && catalogue.Arguments.Contains("shell_snapshot") &&
                catalogue.Arguments.Contains("project_doc_max_bytes=0"),
                $"codex {version}: only a separate model catalogue route is tool-free, and it is not the shipped vector");
        }
        check(AttendedQualification.SameUserUnsafe(NativeFamily.Codex) is not null && AttendedQualification.ReviewedTerms(NativeFamily.Codex) is null,
            "codex qualification: still refused under the operator's account and without reviewed OpenAI terms");
    }

    static void Claude(Action<bool, string> check, IReadOnlyDictionary<string, Record> records)
    {
        var latest = records["claude-2.1.351-production"];
        var defaults = records["claude-2.1.351-defaults"];
        check(latest.DeclaredTools.Length == 0 && latest.Arguments.SequenceEqual(NativeInvocation.Arguments(NativeFamily.Claude)) &&
            !AttendedQualification.Production.Digests(NativeFamily.Claude).Contains(latest.ExecutableSha256, StringComparer.OrdinalIgnoreCase) &&
            NativeInvocation.Pinned(NativeFamily.Claude).Version != latest.Version,
            "claude 2.1.351: the shipped vector is tool-free on the latest release too, but that build is examined, not admitted");
        check(defaults.DeclaredTools.Contains("Read") && defaults.DeclaredTools.Contains("Bash") &&
            defaults.Dispatch.All(x => x.CanaryFileSyscalls > 0),
            "claude 2.1.351 control: without the vector the same reader sees the built-in tools, and a Read reaches the file system");
    }

    // The reader alone, on synthetic requests. Every shape it does not understand is refused rather than read as tool-free.
    static void Reader(Action<bool, string> check)
    {
        check(DeclaredTools("{}") is { IsEmpty: true } && DeclaredTools("""{"model":"m","tools":[],"tool_choice":"auto","parallel_tool_calls":false}""") is { IsEmpty: true },
            "qualification reader: a request with no declarations or an empty tools list declares no tool");
        check(DeclaredTools("""{"tools":[{"type":"custom","name":"apply_patch"}]}""") is { } a && a.SequenceEqual(["apply_patch"]),
            "qualification reader: a top-level tool is declared");
        check(DeclaredTools("""{"input":[{"type":"message","role":"user"},{"type":"additional_tools","tools":[{"type":"namespace","name":"functions","tools":[{"type":"custom","name":"exec"}]}]}]}""")
                is { } b && b.SequenceEqual(["functions", "exec"]),
            "qualification reader: tools declared in an additional_tools input item and nested in a namespace are declared");
        check(DeclaredTools("""{"tools":[{"type":"namespace","name":"outer","tools":[{"type":"namespace","name":"inner","tools":[{"name":"deep"}]}]}]}""")
                is { } c && c.SequenceEqual(["outer", "inner", "deep"]),
            "qualification reader: namespaces nest");
        check(DeclaredTools("""{"tools":[{"type":"web_search"}]}""") is { } w && w.SequenceEqual(["web_search"]),
            "qualification reader: a hosted tool with a type and no name is declared");
        foreach (var (label, json) in new[]
        {
            ("unknown tool field", """{"additional_tools":[]}"""),
            ("legacy functions field", """{"functions":[]}"""),
            ("MCP servers, even empty", """{"mcp_servers":[]}"""),
            ("tool call item in the first request", """{"input":[{"type":"custom_tool_call","name":"apply_patch"}]}"""),
            ("untyped input item", """{"input":[{"role":"user"}]}"""),
            ("tools on another input item", """{"input":[{"type":"message","tools":[]}]}"""),
            ("additional_tools without a list", """{"input":[{"type":"additional_tools"}]}"""),
            ("tools not a list", """{"tools":{}}"""),
            ("tool not an object", """{"tools":["apply_patch"]}"""),
            ("tool with no name or type", """{"tools":[{"description":"x"}]}"""),
            ("nested tools not a list", """{"tools":[{"name":"ns","tools":{}}]}"""),
            ("duplicate tools property", """{"tools":[],"tools":[{"name":"apply_patch"}]}"""),
            ("not an object", """[]"""),
            ("malformed", """{"tools":["""),
            ("nesting past the depth bound", string.Concat(Enumerable.Repeat("{\"a\":", 20)) + "1" + new string('}', 20)),
        })
            check(DeclaredTools(json) is null, "qualification reader: refuses " + label);
    }
}
