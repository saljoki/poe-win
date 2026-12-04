using System.Collections.Immutable;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Poe.Providers;

// What a Claude system/init event says about the session (Revision 3, decision 23). A field that is
// missing or not of its documented type is null. providers.md cites the documentation for each field.
internal sealed record ClaudeInit(string? Version, ImmutableArray<string>? Tools, ImmutableArray<string>? McpServers, string? KeySource)
{
    const int MaxEntries = 256;

    internal static ClaudeInit From(JsonElement row) => new(
        Text(row, "claude_code_version"),
        Strings(row, "tools", item => item.ValueKind == JsonValueKind.String ? item.GetString() : null),
        Strings(row, "mcp_servers", item => item.ValueKind == JsonValueKind.Object && item.TryGetProperty("name", out var name) &&
            name.ValueKind == JsonValueKind.String ? name.GetString() : null),
        Text(row, "apiKeySource"));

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
// independently, so a malformed line does not hide a later tool call. The transcript reader refuses a
// turn whose census counts a tool call; a drill capture records the census as it is.
internal sealed record NativeCensus(int Lines, int MalformedLines, ImmutableSortedDictionary<string, int> Events,
    ImmutableSortedDictionary<string, int> Items, int ToolCalls, ClaudeInit? Init)
{
    internal const int MaxKeys = 32;
    static readonly JsonDocumentOptions Options = new() { AllowDuplicateProperties = false, MaxDepth = 16 };
    static readonly Regex KeyShape = new(@"\A[A-Za-z0-9._/-]{1,64}\z", RegexOptions.CultureInvariant);

    // The tool item types that codex exec emits at rust-v0.173.0 (exec/src/exec_events.rs). Every other
    // tool the pinned client might run emits no item in this stream (event_processor_with_jsonl_output.rs).
    internal static readonly ImmutableArray<string> CodexToolItems =
        ["command_execution", "file_change", "mcp_tool_call", "collab_tool_call", "web_search", "todo_list"];

    // Claude content blocks that are text or thinking. Anything ending in tool_use or tool_result is a
    // tool call or its result (tool_use, server_tool_use, mcp_tool_use, web_search_tool_result, ...).
    internal static readonly ImmutableArray<string> ClaudeTextBlocks = ["text", "thinking", "redacted_thinking"];
    internal static bool ClaudeToolBlock(string type) =>
        type.EndsWith("tool_use", StringComparison.Ordinal) || type.EndsWith("tool_result", StringComparison.Ordinal);

    internal static NativeCensus Of(NativeFamily family, string stdout)
    {
        var events = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var items = new SortedDictionary<string, int>(StringComparer.Ordinal);
        int lines = 0, malformed = 0, tools = 0;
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
                if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("type", out var typeValue) || typeValue.ValueKind != JsonValueKind.String)
                { malformed++; continue; }
                string type = typeValue.GetString()!;
                string key = type;
                if (family == NativeFamily.Claude && type is "system" or "result" &&
                    row.TryGetProperty("subtype", out var subtype) && subtype.ValueKind == JsonValueKind.String)
                    key = type + "/" + subtype.GetString();
                Count(events, key);
                if (family == NativeFamily.Claude)
                {
                    if (key == "system/init" && init == null) init = ClaudeInit.From(row);
                    if (type is "assistant" or "user")
                    {
                        if (row.TryGetProperty("parent_tool_use_id", out var parent) && parent.ValueKind != JsonValueKind.Null) tools++;
                        if (row.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object &&
                            message.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
                            foreach (var block in content.EnumerateArray())
                                if (block.ValueKind == JsonValueKind.Object && block.TryGetProperty("type", out var blockType) &&
                                    blockType.ValueKind == JsonValueKind.String)
                                {
                                    Count(items, blockType.GetString()!);
                                    if (ClaudeToolBlock(blockType.GetString()!)) tools++;
                                }
                    }
                }
                else if (type.StartsWith("item.", StringComparison.Ordinal) && row.TryGetProperty("item", out var item) &&
                    item.ValueKind == JsonValueKind.Object && item.TryGetProperty("type", out var itemType) && itemType.ValueKind == JsonValueKind.String)
                {
                    Count(items, itemType.GetString()!);
                    if (CodexToolItems.Contains(itemType.GetString()!)) tools++;
                }
            }
        }
        return new(lines, malformed, events.ToImmutableSortedDictionary(StringComparer.Ordinal),
            items.ToImmutableSortedDictionary(StringComparer.Ordinal), tools, init);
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
