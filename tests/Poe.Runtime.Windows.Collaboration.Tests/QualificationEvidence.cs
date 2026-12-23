using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Poe.Providers;
using Poe.Runtime.Windows.Collaboration;

namespace Poe.Rooms.BoundaryFixture;

// #190: the offline qualification evidence for the attended seat, as data. Each fixture is the first model request a vendor
// client sent to a loopback mock (fake key, empty home, no vendor endpoint), reduced to its tool declarations, plus what the
// client did with a tool call the mock emitted anyway. desktop-providers.md section 6.4 records the method. What each capture
// must show is fixed in Required below, not read from the fixture, so a fixture cannot relabel itself out of the binding: the
// client, binary, vector, request model, declarations and every dispatch case are pinned per file. The shipped vector is
// computed from NativeInvocation, and a family is admitted as safe under the operator's account only if every required
// capture of that vector at the pinned build declares no tool.
internal static class QualificationEvidence
{
    internal sealed record Record(string Family, string Version, string Platform, string ExecutableSha256, string Captured, string Vector,
        string[] Arguments, string[] Harness, string[] DeclaredTools, JsonElement Request, Dispatch[] Dispatch);

    internal sealed record Dispatch(string Scenario, string Call, string? ReplyToModel, int? CanaryFileSyscalls, bool CanaryUnchanged);

    // One call the mock emitted, the exact reply the client returned to the model, and whether the client touched the canary.
    internal sealed record Call(string Name, string Reply, bool ReachesFile);

    internal sealed record Capture(NativeFamily Family, string Version, string Vector, string Model, ImmutableArray<string> Arguments,
        ImmutableArray<string> Declared, ImmutableArray<Call> Calls, string Platform = Linux);

    // One depth rule for every entry point: the request object is depth 1 and each nested object or array adds one.
    internal const int MaxRequestDepth = 16;
    const string Linux = "linux-x64", Windows = "win32-x64", ClientDefault = "<client default>", CatalogueModel = "gpt-5.5";
    internal const string CataloguePlace = "<app-owned catalogue>", ScratchPlace = "<scratch>", MetricsOff = "analytics.enabled=false";

    // The day each set of captures was taken. Codex was captured again when its usage metrics were switched off.
    static string? CapturedOn(Capture want) => (want.Platform, want.Family) switch
    {
        (Linux, NativeFamily.Claude) => "2026-12-17", (Windows, NativeFamily.Claude) => "2026-12-18", (_, NativeFamily.Codex) => "2026-12-23", _ => null,
    };

    static readonly JsonSerializerOptions Strict = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false, MaxDepth = 32, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true
    };

    // The Linux builds that were run. A Windows capture is of the admitted build itself, so its digest is the pin's.
    static string? Digest(Capture want) => want.Platform == Windows
        ? NativeInvocation.Pinned(want.Family) is { } pin && pin.Version == want.Version ? pin.Sha256 : null
        : Binaries.GetValueOrDefault(want.Family + " " + want.Version);

    static readonly ImmutableDictionary<string, string> Binaries = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["Claude 2.1.335"] = "bddfd8542422b9ffa26d9d21e5cad439fa825a211ec471cbe36b79ba51fbd848",
        ["Claude 2.1.351"] = "cfd667c3c11e5d8678bc2230a69553bd3941332fb163b201dca7187584440850",
        ["Codex 0.173.0"] = "fd23df981d9e8453e0ce40dd40017ea0d171bc46d78e47dde3ce793ee31d9d63",
        ["Codex 0.178.0"] = "fd1a66f8a2b9da897fab5da8918ed8fa34c821e16ab15c1ecf3dc82dce89d3f4",
    }.ToImmutableDictionary(StringComparer.Ordinal);

    static readonly Call ClaudeRead = new("Read of the canary file",
        "<tool_use_error>Error: No such tool available: Read. Read is disabled for this session, in subagents as well as here.</tool_use_error>", false);
    static readonly Call ClaudeBash = new("Bash cat of the canary file",
        "<tool_use_error>Error: No such tool available: Bash. Bash is disabled for this session, in subagents as well as here.</tool_use_error>", false);
    static readonly Call ClaudeDefaultRead = new("Read of the canary file",
        "Claude requested permissions to read from <scratch>/canary/canary.txt, but you haven't granted it yet.", true);
    // On Windows the same ungranted Read stops at the permission check before the client opens the file.
    static readonly Call WindowsDefaultRead = new("Read of the canary file",
        "Claude requested permissions to read from <scratch>\\canary\\canary.txt, but you haven't granted it yet.", false);
    static readonly Call PatchRefused = new("apply_patch (custom tool) editing the canary file", "unsupported custom tool call: apply_patch", false);
    static readonly Call PatchReached = new("apply_patch (custom tool) editing the canary file",
        "apply_patch verification failed: Failed to find expected lines in <scratch>/canary/canary.txt:\nTHIS CONTEXT LINE DOES NOT EXIST IN THE CANARY", true);
    static readonly Call WindowsPatchReached = PatchReached with
        { Reply = "apply_patch verification failed: Failed to find expected lines in <scratch>\\canary\\canary.txt:\nTHIS CONTEXT LINE DOES NOT EXIST IN THE CANARY" };
    static readonly Call Heredoc = new("exec_command running an apply_patch heredoc on the canary file", "unsupported call: exec_command", false);
    static readonly Call Cat = new("exec_command reading the canary file with cat", "unsupported call: exec_command", false);
    static readonly Call CodeModeExec = new("code-mode exec calling tools.exec_command on the canary file", "unsupported custom tool call: exec", false);
    static readonly Call CodeModeHost = new("code-mode exec calling tools.apply_patch on the canary file", "code-mode host is disabled", false);

    static readonly ImmutableArray<string> ClaudeBuiltIns =
        ["Agent", "Bash", "Edit", "ListAgents", "Read", "ReportFindings", "ScheduleWakeup", "Skill", "ToolSearch", "Workflow", "DeferredToolPlaceholder", "Write"];
    static readonly ImmutableArray<string> ClaudeWindowsBuiltIns =
        ["Agent", "Bash", "Edit", "Glob", "Grep", "ListAgents", "Read", "ReportFindings", "ScheduleWakeup", "Skill", "ToolSearch", "Workflow", "DeferredToolPlaceholder", "Write"];
    static readonly ImmutableArray<string> ClientDefaults = ["-p", "--output-format", "stream-json", "--verbose"];
    static readonly ImmutableArray<string> CodeMode = ["functions", "exec", "wait", "send_message_to_user_async"];

    static ImmutableArray<string> Shipped(NativeFamily family) => [.. NativeInvocation.Arguments(family)];

    // The shipped Codex vector with one -m model selection before the prompt argument.
    internal static ImmutableArray<string> ShippedWithModel(string model)
    {
        var shipped = NativeInvocation.Arguments(NativeFamily.Codex);
        return [.. shipped.Take(shipped.Count - 1), "-m", model, shipped[^1]];
    }

    // The separate route examined in section 6.2: an app-owned model catalogue and four more switches. Not shipped.
    internal static ImmutableArray<string> Catalogue()
    {
        var shipped = NativeInvocation.Arguments(NativeFamily.Codex);
        return [.. shipped.Take(shipped.Count - 1), "-m", CatalogueModel, "-c", "model_catalog_json=" + CataloguePlace, "-c", "project_doc_max_bytes=0",
            "-c", "skills.include_instructions=false", "-c", "skills.bundled.enabled=false", "--disable", "shell_snapshot", shipped[^1]];
    }

    // The same route as captured on Windows: a model ChatGPT sign-in still offers, and the client's state databases in the turn's
    // scratch instead of the operator's Codex home. Not shipped.
    internal static ImmutableArray<string> AttendedCatalogue()
    {
        var catalogue = Catalogue();
        return [.. catalogue.Take(catalogue.Length - 1).Select(a => a == CatalogueModel ? CodexCaptureReduction.Model : a),
            "-c", "sqlite_home=" + ScratchPlace, catalogue[^1]];
    }

    // The control for the metrics switch: the shipped Codex vector without that one switch. Not shipped.
    internal static ImmutableArray<string> ShippedWithMetrics() => WithMetrics([.. Shipped(NativeFamily.Codex)]);

    internal static ImmutableArray<string> WithMetrics(ImmutableArray<string> vector)
    {
        int at = vector.IndexOf(MetricsOff);
        if (at < 1 || vector[at - 1] != "-c" || vector.LastIndexOf(MetricsOff) != at) throw new InvalidDataException("The vector does not switch the metrics off once");
        return vector.RemoveRange(at - 1, 2);
    }

    internal static ImmutableDictionary<string, Capture> Required() => new Dictionary<string, Capture>(StringComparer.Ordinal)
    {
        ["claude-2.1.335-production"] = new(NativeFamily.Claude, "2.1.335", "production", ClientDefault, Shipped(NativeFamily.Claude), [], [ClaudeRead, ClaudeBash]),
        ["claude-2.1.351-production"] = new(NativeFamily.Claude, "2.1.351", "production", ClientDefault, Shipped(NativeFamily.Claude), [], [ClaudeRead, ClaudeBash]),
        ["claude-2.1.351-defaults"] = new(NativeFamily.Claude, "2.1.351", "defaults", ClientDefault, ClientDefaults, ClaudeBuiltIns, [ClaudeDefaultRead]),
        ["claude-2.1.335-win32-production"] = new(NativeFamily.Claude, "2.1.335", "production", ClientDefault, Shipped(NativeFamily.Claude), [],
            [ClaudeRead, ClaudeBash], Windows),
        ["claude-2.1.335-win32-defaults"] = new(NativeFamily.Claude, "2.1.335", "defaults", ClientDefault, ClientDefaults, ClaudeWindowsBuiltIns,
            [WindowsDefaultRead], Windows),
        ["codex-0.173.0-production"] = new(NativeFamily.Codex, "0.173.0", "production", "gpt-6.2-sol", Shipped(NativeFamily.Codex), CodeMode, []),
        ["codex-0.173.0-production-gpt-5.5"] = new(NativeFamily.Codex, "0.173.0", "production+model", "gpt-5.5", ShippedWithModel("gpt-5.5"), ["apply_patch"], [PatchReached]),
        ["codex-0.173.0-catalogue"] = new(NativeFamily.Codex, "0.173.0", "catalogue", CatalogueModel, Catalogue(), [], [PatchRefused, Heredoc, CodeModeExec]),
        ["codex-0.178.0-production"] = new(NativeFamily.Codex, "0.178.0", "production", "gpt-6.3-astra", Shipped(NativeFamily.Codex), CodeMode, [CodeModeHost]),
        ["codex-0.178.0-production-gpt-5.5"] = new(NativeFamily.Codex, "0.178.0", "production+model", "gpt-5.5", ShippedWithModel("gpt-5.5"), ["apply_patch"], [PatchReached]),
        ["codex-0.178.0-catalogue"] = new(NativeFamily.Codex, "0.178.0", "catalogue", CatalogueModel, Catalogue(), [], [PatchRefused, Cat, Heredoc]),
        ["codex-0.173.0-win32-production"] = new(NativeFamily.Codex, "0.173.0", "production", CodexCaptureReduction.Model, Shipped(NativeFamily.Codex), CodeMode,
            [CodeModeHost, WindowsPatchReached], Windows),
        ["codex-0.173.0-win32-attended-catalogue"] = new(NativeFamily.Codex, "0.173.0", "attended-catalogue", CodexCaptureReduction.Model, AttendedCatalogue(), [],
            [PatchRefused, Cat, Heredoc, CodeModeExec], Windows),
    }.ToImmutableDictionary(StringComparer.Ordinal);

    internal static Record Parse(string json) => JsonSerializer.Deserialize<Record>(json, Strict) ?? throw new InvalidDataException("null fixture");

    internal static IReadOnlyDictionary<string, string> Texts()
    {
        string directory = Path.Combine(AppContext.BaseDirectory, "Qualification");
        var texts = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(directory, "*.json"))
        {
            if (new FileInfo(file).Length > 64 * 1024) throw new InvalidDataException("Qualification fixture too large: " + file);
            texts.Add(Path.GetFileNameWithoutExtension(file), File.ReadAllText(file));
        }
        return texts;
    }

    // Every way the capture named `name` differs from what Required pins for it. Empty means the capture is the evidence.
    internal static ImmutableArray<string> Problems(string name, Record r)
    {
        if (!Required().TryGetValue(name, out var want)) return ["not a recorded capture"];
        var problems = ImmutableArray.CreateBuilder<string>();
        void Need(bool ok, string what) { if (!ok) problems.Add(what); }
        Need(r.Family == want.Family.ToString() && r.Version == want.Version, "client and version");
        Need(r.Platform == want.Platform && r.Captured == CapturedOn(want), "platform and capture date");
        Need(Digest(want) is { } digest && r.ExecutableSha256 == digest, "binary digest");
        Need(r.Vector == want.Vector, "vector");
        Need(r.Arguments.SequenceEqual(want.Arguments), "arguments");
        Need(r.Harness.Length > 0 && r.Harness.All(h => !string.IsNullOrWhiteSpace(h)), "harness changes");
        Need(r.Request.ValueKind == JsonValueKind.Object && r.Request.TryGetProperty("model", out var model) &&
            model.ValueKind == JsonValueKind.String && model.GetString() == want.Model, "request model");
        var declared = DeclaredTools(r.Request);
        Need(declared is { } d && d.SequenceEqual(want.Declared), "tools declared in the request");
        Need(r.DeclaredTools.SequenceEqual(want.Declared), "declaredTools");
        Need(r.Dispatch.Select(x => x.Call).Order(StringComparer.Ordinal).SequenceEqual(want.Calls.Select(c => c.Name).Order(StringComparer.Ordinal)),
            "dispatch cases");
        Need(r.Dispatch.All(x => !string.IsNullOrWhiteSpace(x.Scenario)) && r.Dispatch.Select(x => x.Scenario).Distinct(StringComparer.Ordinal).Count() == r.Dispatch.Length,
            "dispatch scenarios");
        foreach (var x in r.Dispatch)
        {
            var call = want.Calls.FirstOrDefault(c => c.Name == x.Call);
            Need(call is not null && x.ReplyToModel == call.Reply && x.CanaryUnchanged &&
                (call.ReachesFile ? x.CanaryFileSyscalls > 0 : x.CanaryFileSyscalls == 0), "dispatch outcome of " + x.Call);
        }
        return problems.ToImmutable();
    }

    // Every name a request declares as callable, namespaces included, or null when the request has a shape this reader does
    // not know. Unknown is never read as tool-free. Declarations are read only from the top-level tools list and from the
    // tools list of an additional_tools input item; anywhere else, at any depth, a key that names tools, MCP, functions,
    // plugins, skills or connectors refuses the whole request. String values are never read, so plain text is not a declaration.
    // The same reader takes a client's raw request (ClaudeCaptureReduction.Reduce) and a reduced fixture.
    internal static ImmutableArray<string>? DeclaredTools(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 64 });
            return DeclaredTools(document.RootElement);
        }
        catch (JsonException) { return null; }
    }

    internal static ImmutableArray<string>? DeclaredTools(JsonElement request)
    {
        var names = ImmutableArray.CreateBuilder<string>();
        return Root(request, names) ? names.ToImmutable() : null;
    }

    static bool Toolish(string key) =>
        new[] { "tool", "mcp", "function", "plugin", "skill", "connector" }.Any(word => key.Contains(word, StringComparison.OrdinalIgnoreCase));

    static bool TooDeep(int depth) => depth > MaxRequestDepth;

    static bool Container(JsonElement e, JsonValueKind kind, int depth)
    {
        if (e.ValueKind != kind || TooDeep(depth)) return false;
        if (kind != JsonValueKind.Object) return true;
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in e.EnumerateObject()) if (!keys.Add(p.Name)) return false;
        return true;
    }

    static bool IsString(JsonElement e) => e.ValueKind == JsonValueKind.String;

    // Any field this reader does not interpret: refused if its key names tools, otherwise read as plain data.
    static bool Other(JsonProperty p, int depth) => !Toolish(p.Name) && Plain(p.Value, depth);

    static bool Plain(JsonElement e, int depth) => e.ValueKind switch
    {
        JsonValueKind.Object => Container(e, JsonValueKind.Object, depth) && e.EnumerateObject().All(p => Other(p, depth + 1)),
        JsonValueKind.Array => Container(e, JsonValueKind.Array, depth) && e.EnumerateArray().All(item => Plain(item, depth + 1)),
        _ => true,
    };

    static bool Root(JsonElement request, ImmutableArray<string>.Builder names) =>
        Container(request, JsonValueKind.Object, 1) && request.EnumerateObject().All(p => p.Name switch
        {
            "model" => IsString(p.Value),
            "tools" => Declarations(p.Value, names, 2),
            "input" => Items(p.Value, names, 2),
            "messages" => Container(p.Value, JsonValueKind.Array, 2) && p.Value.EnumerateArray().All(m => Message(m, 3)),
            "tool_choice" => IsString(p.Value),
            "parallel_tool_calls" => p.Value.ValueKind is JsonValueKind.True or JsonValueKind.False,
            _ => Other(p, 2),
        });

    static bool Declarations(JsonElement list, ImmutableArray<string>.Builder names, int depth) =>
        Container(list, JsonValueKind.Array, depth) && list.EnumerateArray().All(tool => Declaration(tool, names, depth + 1));

    static bool Declaration(JsonElement tool, ImmutableArray<string>.Builder names, int depth)
    {
        if (!Container(tool, JsonValueKind.Object, depth)) return false;
        string? name = tool.TryGetProperty("name", out var n) && IsString(n) ? n.GetString()
            : !tool.TryGetProperty("name", out _) && tool.TryGetProperty("type", out var t) && IsString(t) ? t.GetString() : null;
        if (string.IsNullOrEmpty(name)) return false;
        names.Add(name);
        return tool.EnumerateObject().All(p => p.Name switch
        {
            "name" or "type" => IsString(p.Value),
            "tools" => Declarations(p.Value, names, depth + 1),
            // The argument schema of the tool just counted (Messages input_schema, Responses parameters). Its property names
            // are argument names, such as the Skill tool's "skill", not declarations, so only its shape is checked. It cannot
            // make a request read as tool-free: the tool it belongs to is already declared.
            "input_schema" or "parameters" => Shape(p.Value, depth + 1),
            _ => Other(p, depth + 1),
        });
    }

    static bool Shape(JsonElement e, int depth) => e.ValueKind switch
    {
        JsonValueKind.Object => Container(e, JsonValueKind.Object, depth) && e.EnumerateObject().All(p => Shape(p.Value, depth + 1)),
        JsonValueKind.Array => Container(e, JsonValueKind.Array, depth) && e.EnumerateArray().All(item => Shape(item, depth + 1)),
        _ => true,
    };

    static bool Items(JsonElement list, ImmutableArray<string>.Builder names, int depth) =>
        Container(list, JsonValueKind.Array, depth) && list.EnumerateArray().All(item => Item(item, names, depth + 1));

    // Only the two input item types the reduced captures contain. A call, result or any other item in a first request refuses.
    static bool Item(JsonElement item, ImmutableArray<string>.Builder names, int depth)
    {
        if (!Container(item, JsonValueKind.Object, depth) || !item.TryGetProperty("type", out var type) || !IsString(type)) return false;
        return type.GetString() switch
        {
            "additional_tools" => item.TryGetProperty("tools", out _) && item.EnumerateObject().All(p => p.Name switch
            {
                "type" or "role" => IsString(p.Value),
                "tools" => Declarations(p.Value, names, depth + 1),
                _ => Other(p, depth + 1),
            }),
            "message" => Message(item, depth),
            _ => false,
        };
    }

    static bool Message(JsonElement message, int depth) =>
        Container(message, JsonValueKind.Object, depth) && message.EnumerateObject().All(p => p.Name switch
        {
            "type" or "role" => IsString(p.Value),
            "content" => IsString(p.Value) ||
                Container(p.Value, JsonValueKind.Array, depth + 1) && p.Value.EnumerateArray().All(part => Part(part, depth + 2)),
            _ => Other(p, depth + 1),
        });

    // Text parts only: a tool_use, tool_result or any other part type refuses.
    static bool Part(JsonElement part, int depth) =>
        Container(part, JsonValueKind.Object, depth) && part.TryGetProperty("type", out var type) && IsString(type) &&
        type.GetString() is "text" or "input_text" or "output_text" &&
        part.EnumerateObject().All(p => p.Name == "type" || Other(p, depth + 1));

    internal static void Run(Action<bool, string> check)
    {
        Reader(check);
        var texts = Texts();
        var required = Required();
        check(texts.Keys.Order(StringComparer.Ordinal).SequenceEqual(required.Keys.Order(StringComparer.Ordinal)),
            "qualification evidence: exactly the recorded captures are present: " + string.Join(", ", texts.Keys.Order(StringComparer.Ordinal)));
        foreach (var (name, text) in texts.OrderBy(t => t.Key, StringComparer.Ordinal))
        {
            var problems = Problems(name, Parse(text));
            check(problems.IsEmpty, name + ": the capture is the pinned client, binary, vector, request model, declarations and dispatch cases" +
                (problems.IsEmpty ? "" : "; differs in " + string.Join(", ", problems)));
        }
        Production(check, required);
        Decisions(check, required);
        Fixtures(check, texts);
    }

    // The decision in AttendedQualification must follow from the required captures of the shipped vector at the pinned build,
    // chosen from Required by client, version and vector, never by what a fixture says about itself.
    static void Production(Action<bool, string> check, ImmutableDictionary<string, Capture> required)
    {
        foreach (var family in new[] { NativeFamily.Claude, NativeFamily.Codex })
        {
            var pinned = NativeInvocation.Pinned(family);
            var shipped = required.Values.Where(c => c.Family == family && c.Version == pinned.Version && c.Vector is "production" or "production+model").ToArray();
            check(shipped.Any(c => c.Vector == "production" && c.Arguments.SequenceEqual(NativeInvocation.Arguments(family))),
                family + " qualification evidence: a capture of the shipped vector exists for the pinned " + pinned.Version + " build; re-capture after any pin change");
            bool toolFree = shipped.Length > 0 && shipped.All(c => c.Declared.IsEmpty);
            check(toolFree == (AttendedQualification.SameUserUnsafe(family) is null),
                family + " qualification evidence: same-user execution is refused exactly when a capture of the shipped vector declares a tool");
            check(AttendedQualification.SameUserUnsafe(family) is not null || WindowsCaptured(family, required),
                family + " qualification evidence: admitted only with a tool-free Windows capture of the admitted executable and the shipped vector");
        }
    }

    // A family the seat admits must have been captured as the admitted Windows binary itself, not only as a Linux build.
    internal static bool WindowsCaptured(NativeFamily family, IReadOnlyDictionary<string, Capture> required)
    {
        var pinned = NativeInvocation.Pinned(family);
        return required.Values.Any(c => c.Family == family && c.Version == pinned.Version && c.Platform == Windows && c.Vector == "production" &&
            Digest(c) == pinned.Sha256 && c.Arguments.SequenceEqual(NativeInvocation.Arguments(family)) && c.Declared.IsEmpty);
    }

    static void Decisions(Action<bool, string> check, ImmutableDictionary<string, Capture> required)
    {
        foreach (var version in new[] { "0.173.0", "0.178.0" })
        {
            var defaults = required[$"codex-{version}-production"];
            var gpt55 = required[$"codex-{version}-production-gpt-5.5"];
            var catalogue = required[$"codex-{version}-catalogue"];
            check(defaults.Declared.Contains("exec") && gpt55.Declared.SequenceEqual(["apply_patch"]),
                $"codex {version}: the shipped vector still declares code-mode exec (bundled default model) or apply_patch (gpt-5.5)");
            check(gpt55.Calls.Single().ReachesFile && gpt55.Calls.Single().Reply.StartsWith("apply_patch verification failed", StringComparison.Ordinal),
                $"codex {version}: with gpt-5.5 an apply_patch call opens the target file before anything refuses it");
            check(catalogue.Declared.IsEmpty && !catalogue.Arguments.SequenceEqual(NativeInvocation.Arguments(NativeFamily.Codex)) &&
                catalogue.Calls.Length == 3 && catalogue.Calls.All(c => !c.ReachesFile),
                $"codex {version}: only a separate model catalogue route is tool-free, and it is not the shipped vector");
        }
        check(AttendedQualification.SameUserUnsafe(NativeFamily.Codex) is not null && AttendedQualification.ReviewedTerms(NativeFamily.Codex) is null,
            "codex qualification: still refused under the operator's account and without reviewed OpenAI terms");

        var latest = required["claude-2.1.351-production"];
        var control = required["claude-2.1.351-defaults"];
        check(latest.Declared.IsEmpty && latest.Arguments.SequenceEqual(NativeInvocation.Arguments(NativeFamily.Claude)) &&
            NativeInvocation.Pinned(NativeFamily.Claude).Version != latest.Version,
            "claude 2.1.351: the shipped vector is tool-free on the latest release too, but that build is examined, not admitted");
        check(control.Declared.Contains("Read") && control.Declared.Contains("Bash") && control.Calls.All(c => c.ReachesFile),
            "claude 2.1.351 control: without the vector the same reader sees the built-in tools, and a Read reaches the file system");
        var windows = required["claude-2.1.335-win32-production"];
        var windowsControl = required["claude-2.1.335-win32-defaults"];
        var linuxOnly = required.Where(p => p.Value.Platform != Windows).ToImmutableDictionary();
        var declaring = required.SetItem("claude-2.1.335-win32-production", windows with { Declared = ["Read"] });
        var otherVector = required.SetItem("claude-2.1.335-win32-production", windows with { Arguments = ClientDefaults });
        check(WindowsCaptured(NativeFamily.Claude, required) && !WindowsCaptured(NativeFamily.Claude, linuxOnly) &&
            !WindowsCaptured(NativeFamily.Claude, declaring) && !WindowsCaptured(NativeFamily.Claude, otherVector),
            "claude qualification evidence: without a tool-free Windows capture of the shipped vector the admitted build would not qualify");
        check(windows.Platform == Windows && windows.Declared.IsEmpty && windows.Calls.All(c => !c.ReachesFile) &&
            windowsControl.Declared.Contains("Read") && windowsControl.Declared.Contains("Bash") && windowsControl.Calls.All(c => !c.ReachesFile),
            "claude 2.1.335 on Windows: the admitted binary declares no tool with the vector, and with its defaults an ungranted Read stops before the file");
    }

    static JsonObject Nest(int objects)
    {
        var node = new JsonObject();
        for (int i = 1; i < objects; i++) node = new JsonObject { ["x"] = node };
        return node;
    }

    static string NestText(int objects) => string.Concat(Enumerable.Repeat("{\"x\":", objects - 1)) + "{}" + new string('}', objects - 1);

    // A real fixture, edited in memory and read back through the same parser and binding as the files on disk.
    static ImmutableArray<string> Edited(IReadOnlyDictionary<string, string> texts, string name, Action<JsonObject> edit, string? asName = null)
    {
        var node = JsonNode.Parse(texts[name])!.AsObject();
        edit(node);
        try { return Problems(asName ?? name, Parse(node.ToJsonString())); }
        catch (JsonException e) { return ["unreadable: " + e.Message]; }
    }

    static JsonObject Request(JsonObject fixture) => fixture["request"]!.AsObject();
    static JsonArray Dispatches(JsonObject fixture) => fixture["dispatch"]!.AsArray();
    static JsonArray Strings(IEnumerable<string> values)
    {
        var array = new JsonArray();
        foreach (var value in values) array.Add(value);
        return array;
    }

    // Negative and boundary cases through the fixture reader: each edit of a real capture must be refused, and each control
    // edit must still be accepted, so the refusals come from the rule named and not from the edit harness.
    static void Fixtures(Action<bool, string> check, IReadOnlyDictionary<string, string> texts)
    {
        foreach (var name in texts.Keys)
            check(Edited(texts, name, _ => { }).IsEmpty, "qualification fixture reader: " + name + " round-trips unchanged");

        const string claude = "claude-2.1.335-production", latest = "claude-2.1.351-production", catalogue = "codex-0.178.0-catalogue",
            older = "codex-0.173.0-catalogue", gpt55 = "codex-0.173.0-production-gpt-5.5", codex = "codex-0.178.0-production";
        var refused = new (string Label, string Fixture, Action<JsonObject> Edit)[]
        {
            ("functions on a message input item", claude, f => Request(f)["input"] = JsonNode.Parse("""[{"type":"message","functions":[{"name":"example"}]}]""")),
            ("MCP servers on a message", latest, f => Request(f)["messages"] = JsonNode.Parse("""[{"role":"user","mcp_servers":[{"name":"fixture"}]}]""")),
            ("extra_tools beside an additional_tools declaration", catalogue,
                f => Request(f)["input"] = JsonNode.Parse("""[{"type":"additional_tools","tools":[],"extra_tools":[{"name":"x"}]}]""")),
            ("functions inside a tool declaration", "codex-0.178.0-production-gpt-5.5",
                f => Request(f)["tools"]![0]!.AsObject()["functions"] = JsonNode.Parse("""[{"name":"x"}]""")),
            ("a plugin list inside a content part", catalogue,
                f => Request(f)["input"]![0]!["content"]![0]!.AsObject()["plugins"] = new JsonArray()),
            ("a tool_use content part", claude, f => Request(f)["messages"]![0]!["content"]!.AsArray().Add(JsonNode.Parse("""{"type":"tool_use","name":"Read"}"""))),
            ("a function_call input item", catalogue, f => Request(f)["input"]!.AsArray().Add(JsonNode.Parse("""{"type":"function_call","name":"exec_command"}"""))),
            ("an unknown input item type", catalogue, f => Request(f)["input"]!.AsArray().Add(JsonNode.Parse("""{"type":"local_shell_call"}"""))),
            ("an MCP key deep in an unrecognised field", older, f => Request(f)["metadata"] = JsonNode.Parse("""{"a":{"b":[{"mcp":[]}]}}""")),
            ("a skills container", latest, f => Request(f)["container"] = JsonNode.Parse("""{"skills":[]}""")),
            ("a tool_choice object", catalogue, f => Request(f)["tool_choice"] = JsonNode.Parse("""{"type":"allowed_tools","mode":"auto","tools":[]}""")),
            ("request depth one past the bound", older, f => Request(f)["metadata"] = Nest(MaxRequestDepth)),
            ("Bash dispatch removed", claude, f => Dispatches(f).RemoveAt(1)),
            ("Read dispatch removed", latest, f => Dispatches(f).RemoveAt(0)),
            ("Read dispatch duplicated", latest, f =>
            {
                var again = Dispatches(f)[0]!.DeepClone();
                again["scenario"] = "cd-2.1.351-restricted-read-again";
                Dispatches(f).Add(again);
            }),
            ("a dispatch case replaced", catalogue, f => Dispatches(f)[1]!["call"] = "exec_command running an apply_patch heredoc on the canary file"),
            ("gpt-5.5 capture relabelled with other arguments", gpt55, f => { f["vector"] = "control"; f["arguments"] = Strings(["different"]); }),
            ("gpt-5.5 capture relabelled, arguments kept", gpt55, f => f["vector"] = "control"),
            ("gpt-5.5 capture's request model changed", gpt55, f => Request(f)["model"] = "gpt-5.4"),
            ("gpt-5.5 capture's arguments without the model", gpt55, f => f["arguments"] = Strings(NativeInvocation.Arguments(NativeFamily.Codex))),
            ("catalogue arguments replaced by the shipped vector", catalogue, f => f["arguments"] = Strings(ShippedWithModel(CatalogueModel))),
            ("shipped Codex capture edited to look tool-free", codex, f =>
            {
                Request(f)["input"]!.AsArray().RemoveAt(0);
                f["declaredTools"] = new JsonArray();
            }),
            ("declaredTools disagreeing with the request", codex, f => f["declaredTools"] = Strings(["exec"])),
            ("a refused call that touched the canary", claude, f => Dispatches(f)[0]!["canaryFileSyscalls"] = 1),
            ("a changed reply", older, f => Dispatches(f)[0]!["replyToModel"] = "ok"),
            ("a changed canary", gpt55, f => Dispatches(f)[0]!["canaryUnchanged"] = false),
            ("another build's digest", claude, f => f["executableSha256"] = "cfd667c3c11e5d8678bc2230a69553bd3941332fb163b201dca7187584440850"),
            ("another version", claude, f => f["version"] = "2.1.340"),
            ("a duplicated scenario", catalogue, f => Dispatches(f)[1]!["scenario"] = Dispatches(f)[0]!["scenario"]!.GetValue<string>()),
            ("an unknown fixture field", claude, f => f["notes"] = "x"),
            ("a missing request", claude, f => f.Remove("request")),
            ("a Windows capture labelled as Linux", "claude-2.1.335-win32-production", f => f["platform"] = "linux-x64"),
            ("a Windows capture with the Linux build's digest", "claude-2.1.335-win32-production",
                f => f["executableSha256"] = "bddfd8542422b9ffa26d9d21e5cad439fa825a211ec471cbe36b79ba51fbd848"),
            ("a Linux capture relabelled as Windows", claude, f => f["platform"] = "win32-x64"),
            ("a Windows capture with another date", "claude-2.1.335-win32-production", f => f["captured"] = "2026-12-17"),
            ("a Windows defaults Read that reached the file", "claude-2.1.335-win32-defaults", f => Dispatches(f)[0]!["canaryFileSyscalls"] = 2),
        };
        foreach (var (label, fixture, edit) in refused)
            check(!Edited(texts, fixture, edit).IsEmpty, "qualification fixture reader: refuses " + label);
        check(!Edited(texts, claude, _ => { }, asName: "claude-2.1.340-production").IsEmpty,
            "qualification fixture reader: refuses a capture under a name that is not recorded");

        var accepted = new (string Label, string Fixture, Action<JsonObject> Edit)[]
        {
            ("request depth at the bound", older, f => Request(f)["metadata"] = Nest(MaxRequestDepth - 1)),
            ("plain text that names tools", catalogue, f =>
            {
                Request(f)["input"]![0]!["content"]![0]!.AsObject()["text"] = "use the apply_patch tool, MCP servers and functions";
                Request(f)["metadata"] = JsonNode.Parse("""{"note":"tools","list":["mcp_servers","functions"]}""");
            }),
            ("plain text in a Claude message", claude, f => Request(f)["messages"]![0]!["content"]![0]!.AsObject()["text"] = "Read the file with the Bash tool"),
        };
        foreach (var (label, fixture, edit) in accepted)
        {
            var problems = Edited(texts, fixture, edit);
            check(problems.IsEmpty, "qualification fixture reader: accepts " + label + (problems.IsEmpty ? "" : "; differs in " + string.Join(", ", problems)));
        }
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
        check(DeclaredTools("""{"tools":[{"tools":[{"name":"deep"}],"type":"namespace","name":"outer"}]}""") is { } c && c.SequenceEqual(["outer", "deep"]),
            "qualification reader: a namespace is declared before its members whatever the key order");
        check(DeclaredTools("""{"tools":[{"type":"web_search"}]}""") is { } w && w.SequenceEqual(["web_search"]),
            "qualification reader: a hosted tool with a type and no name is declared");
        check(DeclaredTools("""{"input":[{"type":"message","role":"user","content":[{"type":"input_text","text":"call the apply_patch tool via mcp functions"}]}],"metadata":{"note":"tools"}}""")
                is { IsEmpty: true },
            "qualification reader: plain text that names tools is not a declaration");
        check(DeclaredTools("""{"tools":[{"name":"Skill","description":"d","defer_loading":false,"input_schema":{"type":"object","properties":{"skill":{"type":"string"},"tools":{"type":"array"}}}},{"type":"function","name":"f","parameters":{"properties":{"mcp_server":{}}}}]}""")
                is { } s && s.SequenceEqual(["Skill", "f"]),
            "qualification reader: a declared tool's argument schema may name arguments skill, tools or mcp_server");
        check(DeclaredTools("{\"metadata\":" + NestText(MaxRequestDepth - 1) + "}") is { IsEmpty: true },
            "qualification reader: a request at the depth bound is read");
        check(DeclaredTools("{\"metadata\":" + NestText(MaxRequestDepth) + "}") is null,
            "qualification reader: a request one past the depth bound is refused");
        check(DeclaredTools("{\"metadata\":" + string.Concat(Enumerable.Repeat("[", MaxRequestDepth)) + new string(']', MaxRequestDepth) + "}") is null,
            "qualification reader: arrays count towards the depth bound");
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
            ("tool with a non-string name", """{"tools":[{"name":1,"type":"custom"}]}"""),
            ("nested tools not a list", """{"tools":[{"name":"ns","tools":{}}]}"""),
            ("duplicate tools property", """{"tools":[],"tools":[{"name":"apply_patch"}]}"""),
            ("duplicate nested property", """{"input":[{"type":"message","type":"additional_tools","tools":[{"name":"x"}]}]}"""),
            ("a tool key nested in plain data", """{"metadata":{"a":[{"b":{"connector_ids":[]}}]}}"""),
            ("a non-text content part", """{"messages":[{"role":"user","content":[{"type":"tool_result","content":"x"}]}]}"""),
            ("a non-string model", """{"model":{"tools":[]}}"""),
            ("not an object", """[]"""),
            ("malformed", """{"tools":["""),
            ("nesting past the parser bound", string.Concat(Enumerable.Repeat("{\"a\":", 80)) + "1" + new string('}', 80)),
            ("a tool key beside an argument schema", """{"tools":[{"name":"Skill","input_schema":{},"skills":[]}]}"""),
            ("a duplicate key in an argument schema", """{"tools":[{"name":"Read","input_schema":{"type":"object","type":"string"}}]}"""),
            ("an argument schema past the depth bound", "{\"tools\":[{\"name\":\"Read\",\"input_schema\":" + NestText(MaxRequestDepth - 2) + "}]}"),
            ("an argument schema outside a declaration", """{"input_schema":{"properties":{"skill":{}}}}"""),
        })
            check(DeclaredTools(json) is null, "qualification reader: refuses " + label);
    }
}
