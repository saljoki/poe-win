using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Poe.Providers;

// What a Claude system/init event says about the session (Revision 3, decision 23). A field that is
// missing or not of its documented type is null. providers.md cites the documentation for each field.
internal sealed record ClaudeInit(string? Version, ImmutableArray<string>? Tools, ImmutableArray<string>? McpServers, string? KeySource)
{
    // Every listed server says it is connected. Only a turn with room tools reads it.
    internal bool McpConnected { get; private init; }

    const int MaxEntries = 256;

    internal static ClaudeInit From(JsonElement row) => new(
        Text(row, "claude_code_version"),
        Strings(row, "tools", item => item.ValueKind == JsonValueKind.String ? item.GetString() : null),
        Strings(row, "mcp_servers", item => item.ValueKind == JsonValueKind.Object && item.TryGetProperty("name", out var name) &&
            name.ValueKind == JsonValueKind.String ? name.GetString() : null),
        Text(row, "apiKeySource"))
    {
        McpConnected = row.TryGetProperty("mcp_servers", out var servers) && servers.ValueKind == JsonValueKind.Array &&
            servers.EnumerateArray().All(server => server.ValueKind == JsonValueKind.Object && Text(server, "status") == "connected")
    };

    static string? Text(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    static ImmutableArray<string>? Strings(JsonElement row, string name, Func<JsonElement, string?> select)
    {
        if (!row.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > MaxEntries) return null;
        var items = ImmutableArray.CreateBuilder<string>();
        foreach (var item in value.EnumerateArray())
        {
            if (select(item) is not { } text) return null;
            items.Add(text);
        }
        return items.ToImmutable();
    }
}

// Revision 3, decisions 22 and 25: a census of a client's bounded standard output. It reads every line
// independently, so a malformed line does not hide a later tool call. It reads more leniently than the
// transcript reader (deeper nesting, repeated members, every member of a repeated name), so a tool call it
// can find decides the turn even where the reader could not parse the line. The reader refuses a turn
// whose census counts a tool call; a drill capture records the census as it is.
internal sealed record NativeCensus(int Lines, int MalformedLines, ImmutableSortedDictionary<string, int> Events,
    ImmutableSortedDictionary<string, int> Items, int ToolCalls, ClaudeInit? Init)
{
    // How many of ToolCalls are the room tools this turn was started with. Every other one refuses the turn.
    internal int MountedCalls { get; private init; }

    internal const int MaxKeys = 32;
    internal static readonly JsonDocumentOptions Options = new() { AllowDuplicateProperties = true, MaxDepth = 64 };
    static readonly Regex KeyShape = new(@"\A[A-Za-z0-9._/-]{1,64}\z", RegexOptions.CultureInvariant);
    static readonly UTF8Encoding Lenient = new(false, false);

    // The tool item types that codex exec emits at rust-v0.173.0 (exec/src/exec_events.rs). Every other
    // tool the pinned client might run emits no item in this stream (event_processor_with_jsonl_output.rs).
    internal static readonly ImmutableArray<string> CodexToolItems =
        ["command_execution", "file_change", "mcp_tool_call", "collab_tool_call", "web_search", "todo_list"];

    // Claude top-level event types that only accompany a tool call (Agent SDK reference:
    // SDKToolProgressMessage, SDKToolUseSummaryMessage).
    internal static readonly ImmutableArray<string> ClaudeToolEvents = ["tool_progress", "tool_use_summary"];

    // Claude content blocks that are text or thinking. Anything ending in tool_use or tool_result is a
    // tool call or its result (tool_use, server_tool_use, mcp_tool_use, web_search_tool_result, ...).
    internal static readonly ImmutableArray<string> ClaudeTextBlocks = ["text", "thinking", "redacted_thinking"];
    internal static bool ClaudeToolBlock(string type) =>
        type.EndsWith("tool_use", StringComparison.Ordinal) || type.EndsWith("tool_result", StringComparison.Ordinal);

    // The kept bytes of standard output, decoded leniently: invalid UTF-8 becomes U+FFFD and a line cut
    // at the bound is one malformed line.
    internal static NativeCensus Of(NativeFamily family, byte[] kept, MountedTools? mounted = null) => Of(family, Lenient.GetString(kept), mounted);

    // Every value of every member called name: with repeated members, each one counts.
    static IEnumerable<JsonElement> All(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object ? value.EnumerateObject().Where(p => p.NameEquals(name)).Select(p => p.Value) : [];
    static IEnumerable<string> Strings(JsonElement value, string name) =>
        All(value, name).Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()!);

    // The value of a member that is there exactly once and is text. A call is recognised as a room tool only by such
    // members, so a repeated name cannot hide another tool behind an accepted one.
    static string? Only(JsonElement value, string name) =>
        All(value, name).ToArray() is [{ ValueKind: JsonValueKind.String } only] ? only.GetString() : null;

    // A Claude block that is a call to a room tool, or a reply to one. calls holds every such call by id: its tool while it
    // runs, null once it is answered. A second reply is still counted as the call's own; the reader refuses it.
    static bool ClaudeMounted(JsonElement row, JsonElement block, MountedTools mounted, Dictionary<string, string?> calls)
    {
        switch (Only(row, "type"), Only(block, "type"))
        {
            case ("assistant", "tool_use"):
                return Only(block, "name") is { } name && mounted.Claude(name) && Only(block, "id") is { } called && calls.TryAdd(called, name);
            case ("user", "tool_result"):
                if (Only(block, "tool_use_id") is not { } answered || !calls.ContainsKey(answered)) return false;
                calls[answered] = null;
                return true;
            default: return false;
        }
    }

    // Progress of a room tool call that is running now, under the name it was called by.
    static bool ClaudeRunning(JsonElement row, Dictionary<string, string?> calls) =>
        Only(row, "type") == "tool_progress" && Only(row, "tool_use_id") is { } id && Only(row, "tool_name") is { } name &&
        calls.GetValueOrDefault(id) == name && All(row, "parent_tool_use_id").All(parent => parent.ValueKind == JsonValueKind.Null);

    internal static NativeCensus Of(NativeFamily family, string stdout, MountedTools? mounted = null)
    {
        var events = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var items = new SortedDictionary<string, int>(StringComparer.Ordinal);
        int lines = 0, malformed = 0, tools = 0, accepted = 0;
        var calls = new Dictionary<string, string?>(StringComparer.Ordinal);
        ClaudeInit? init = null;
        using var reader = new StringReader(stdout);
        while (reader.ReadLine() is { } line)
        {
            lines++;
            JsonDocument document;
            try { document = JsonDocument.Parse(line, Options); }
            catch (JsonException) { malformed++; continue; }
            using (document)
            {
                var row = document.RootElement;
                var types = Strings(row, "type").ToList();
                if (types.Count == 0) { malformed++; continue; }
                string type = types[0];
                string key = type;
                if (family == NativeFamily.Claude && type is "system" or "result" &&
                    row.TryGetProperty("subtype", out var subtype) && subtype.ValueKind == JsonValueKind.String)
                    key = type + "/" + subtype.GetString();
                Count(events, key);
                if (family == NativeFamily.Claude)
                {
                    if (key == "system/init" && init == null) init = ClaudeInit.From(row);
                    if (types.Any(t => ClaudeToolEvents.Contains(t)))
                    {
                        tools++;
                        if (ClaudeRunning(row, calls)) accepted++;
                    }
                    if (types.Any(t => t is "assistant" or "user"))
                    {
                        if (All(row, "parent_tool_use_id").Any(parent => parent.ValueKind != JsonValueKind.Null)) tools++;
                        foreach (var message in All(row, "message"))
                            foreach (var content in All(message, "content"))
                                if (content.ValueKind == JsonValueKind.Array)
                                    foreach (var block in content.EnumerateArray())
                                    {
                                        var blockTypes = Strings(block, "type").ToList();
                                        if (blockTypes.Count == 0) continue;
                                        Count(items, blockTypes[0]);
                                        if (!blockTypes.Any(ClaudeToolBlock)) continue;
                                        tools++;
                                        if (mounted != null && ClaudeMounted(row, block, mounted, calls)) accepted++;
                                    }
                    }
                }
                else if (types.Any(t => t.StartsWith("item.", StringComparison.Ordinal)))
                    foreach (var item in All(row, "item"))
                    {
                        var itemTypes = Strings(item, "type").ToList();
                        if (itemTypes.Count == 0) continue;
                        Count(items, itemTypes[0]);
                        if (!itemTypes.Any(t => CodexToolItems.Contains(t))) continue;
                        tools++;
                        if (mounted != null && Only(item, "type") == "mcp_tool_call" && mounted.Codex(Only(item, "server"), Only(item, "tool"))) accepted++;
                    }
            }
        }
        return new(lines, malformed, events.ToImmutableSortedDictionary(StringComparer.Ordinal),
            items.ToImmutableSortedDictionary(StringComparer.Ordinal), tools, init) { MountedCalls = accepted };
    }

    // Type names come from the client. Each key is bounded in length and shape, and the number of keys
    // is bounded, so a census stays small whatever the client prints.
    static void Count(SortedDictionary<string, int> counts, string name)
    {
        string key = KeyShape.IsMatch(name) ? name : "(invalid)";
        if (!counts.ContainsKey(key) && counts.Count >= MaxKeys - 1) key = "(other)";
        counts[key] = counts.TryGetValue(key, out int count) ? count + 1 : 1;
    }
}
