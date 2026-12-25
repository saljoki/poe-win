using System.Text;
using System.Text.Json;
using Poe.Contracts;

namespace Poe.Providers;

// Kept only inside an administrator's drill window (Revision 3, decision 25). Outside a window the
// reader is given none, standard error is discarded and nothing is kept.
internal sealed class NativeOutput
{
    internal const int StderrHeadBytes = 16 * 1024;
    internal byte[] Stdout { get; set; } = [];
    internal long StdoutLength { get; set; }
    internal bool StdoutOverLimit { get; set; }
    internal byte[] StderrHead { get; set; } = [];
    internal long StderrLength { get; set; }
    internal TurnResult? Result { get; set; }
    internal NativeCensus? Census { get; set; }
}

// Input is the bounded stdout of the selected sandboxed client. Stderr, reasoning,
// native session IDs and unknown error text never cross the result boundary.
public static class NativeTranscript
{
    public const int MaxOutputBytes = 128 * 1024;
    // Revision 3: a tool call in the client's own transcript (decision 22), a Claude session the reader
    // could not verify (decision 23), and every other failure of the reader.
    public const string ToolCall = "provider.tool_call", ClientUnverified = "provider.client_unverified", Failure = "provider.failure";
    static readonly JsonDocumentOptions Options = new() { AllowDuplicateProperties = false, MaxDepth = 16 };

    // The launcher owns the process and supplies its exit task. Both pipes are
    // drained concurrently through exit, retaining no stderr and bounded stdout.
    public static Task<TurnResult> CaptureAsync(NativeFamily family,Stream stdout,Stream stderr,
        Task<int> exit,CancellationToken cancellation) => CaptureAsync(family,stdout,stderr,exit,cancellation,null);

    // mounted is given only for a turn that was started with the room tools.

    // With kept, inside a drill window only: the bounded stdout as the reader saw it, the first 16 KiB
    // of stderr and its total length, the result and the census.
    internal static async Task<TurnResult> CaptureAsync(NativeFamily family,Stream stdout,Stream stderr,
        Task<int> exit,CancellationToken cancellation,NativeOutput? kept,MountedTools? mounted=null)
    {
        var output=ReadBoundedAsync(stdout,cancellation,kept);
        var diagnostics=kept==null ? stderr.CopyToAsync(Stream.Null,4096,cancellation) : ReadHeadAsync(stderr,kept,cancellation);
        // Nothing on stderr decides the turn, so a cancel does not wait for its end once the rest is known.
        try { await Task.WhenAll(output,diagnostics,exit); }
        catch (OperationCanceledException) when (output.IsCompletedSuccessfully && exit.IsCompletedSuccessfully) { }
        var (bytes,text)=await output;
        // Decision 22: the census reads the kept bytes, the first 128 KiB when the output ran over the
        // limit or was not valid UTF-8, so a tool call it can find decides the result.
        var census=NativeCensus.Of(family,bytes,mounted);
        var result=Decide(family,census,text,await exit,mounted);
        // A limit the client has reported in full holds the account, whoever stopped the turn.
        if (result.Status!=TurnStatus.UsageLimited) cancellation.ThrowIfCancellationRequested();
        if (kept!=null) { kept.Result=result; kept.Census=census; }
        return result;
    }

    // The first MaxOutputBytes bytes, and the text when the whole output fits and is valid UTF-8.
    static async Task<(byte[] Kept,string? Text)> ReadBoundedAsync(Stream stream,CancellationToken cancellation,NativeOutput? kept)
    {
        byte[] buffer=new byte[4096];
        using var bytes=new MemoryStream();
        bool overflow=false;
        long total=0;
        int count;
        while ((count=await stream.ReadAsync(buffer,cancellation))!=0)
        {
            total+=count;
            int room=MaxOutputBytes-(int)bytes.Length;
            if (count>room) overflow=true;
            if (room>0) bytes.Write(buffer,0,Math.Min(room,count));
        }
        byte[] keptBytes=bytes.ToArray();
        if (kept!=null) { kept.Stdout=keptBytes; kept.StdoutLength=total; kept.StdoutOverLimit=overflow; }
        if (overflow) return (keptBytes,null);
        try { return (keptBytes,new UTF8Encoding(false,true).GetString(keptBytes)); }
        catch (DecoderFallbackException) { return (keptBytes,null); }
    }

    static async Task ReadHeadAsync(Stream stream,NativeOutput kept,CancellationToken cancellation)
    {
        byte[] buffer=new byte[4096];
        using var head=new MemoryStream();
        long total=0;
        int count;
        while ((count=await stream.ReadAsync(buffer,cancellation))!=0)
        {
            total+=count;
            int room=NativeOutput.StderrHeadBytes-(int)head.Length;
            if (room>0) head.Write(buffer,0,Math.Min(room,count));
        }
        kept.StderrHead=head.ToArray();
        kept.StderrLength=total;
    }

    public static TurnResult Read(NativeFamily family, string stdout, int exitCode, MountedTools? mounted = null)
    {
        bool within = Encoding.UTF8.GetByteCount(stdout) <= MaxOutputBytes;
        var census = within ? NativeCensus.Of(family, stdout, mounted) : NativeCensus.Of(family, Encoding.UTF8.GetBytes(stdout)[..MaxOutputBytes], mounted);
        return Decide(family, census, within ? stdout : null, exitCode, mounted);
    }

    // Decision 22: a tool call the census can find refuses the turn before every other outcome, whatever
    // else the transcript holds, whatever the exit code, and whether or not the reader can parse it. With the
    // room tools mounted, the calls the census recognises as theirs are left to the reader's own checks.
    // text is null when the output ran over the limit or was not valid UTF-8.
    internal static TurnResult Decide(NativeFamily family, NativeCensus census, string? text, int exitCode, MountedTools? mounted = null)
    {
        if (census.ToolCalls > census.MountedCalls) return Failed(ToolCall);
        if (text == null) return Failed();
        try
        {
            using var lines = new StringReader(text);
            string? first = lines.ReadLine();
            if (first == null) return Failed();
            // Only synthetic, structured diagnostic codes are recognized for now.
            // Pinned official clients require separate verification before activation (decision 27).
            if (exitCode != 0)
            {
                using var error = JsonDocument.Parse(first, Options);
                var row = error.RootElement;
                if (row.GetProperty("type").GetString() == "fixture.error")
                    return lines.ReadLine() != null ? Failed() : row.GetProperty("code").GetString() switch {
                        "login_required" => NativeAdapter.Stop(TurnStatus.AuthRequired), "quota_exhausted" => NativeAdapter.Stop(TurnStatus.UsageLimited), _ => Failed() };
                // Any other failing exit stays Failed. The transcript is read only for the tokens it reports.
            }
            string? answer = null;
            TokenUsage? usage = null;
            if (family == NativeFamily.Claude)
            {
                var read = ReadClaude(first, lines, mounted);
                if (read.Failure != null) return exitCode == 0 ? read.Failure : Failed(usage: read.Failure.Usage);
                (answer, usage) = (read.Answer, read.Usage);
            }
            else if (family == NativeFamily.Codex)
            {
                using var start = JsonDocument.Parse(first, Options);
                if (Type(start.RootElement) != "thread.started") return Failed();
                bool started = false, complete = false;
                // Room tool calls that have started: the tool, or null once the call has finished.
                var calls = new Dictionary<string, string?>(StringComparer.Ordinal);
                while (lines.ReadLine() is string line)
                {
                    using var doc = JsonDocument.Parse(line, Options);
                    var row = doc.RootElement;
                    if (complete) return Failed();
                    switch (Type(row))
                    {
                        case "item.started": case "item.updated": case "item.completed":
                            var item = row.GetProperty("item");
                            // The client's warnings (config, deprecation, reroute, lag), which the pinned source can
                            // emit before turn.started: skipped, counted by the census, never the answer.
                            if (Type(item) == "error") break;
                            if (!started) return Failed();
                            if (Type(item) == "reasoning") break;
                            if (mounted != null && Type(item) == "mcp_tool_call")
                            {
                                if (!CodexCall(Type(row), item, mounted, calls)) return Failed();
                                break;
                            }
                            // Every other tool item type is refused above with provider.tool_call.
                            if (Type(item) != "agent_message") return Failed();
                            if (Type(row) == "item.completed") answer = item.GetProperty("text").GetString();
                            break;
                        case "turn.started":
                            if (started) return Failed();
                            started = true;
                            break;
                        case "turn.completed":
                            if (!started || calls.Values.Any(open => open != null)) return Failed();
                            usage = Usage(row, family);
                            complete = true;
                            break;
                        default: return Failed();
                    }
                }
                if (!complete) return Failed();
            }
            // The turn ran and reported its tokens, so they are kept even though its answer is refused.
            if (exitCode != 0 || string.IsNullOrWhiteSpace(answer)) return Failed(usage: usage);
            var result = new TurnResult(TurnStatus.Success,answer,usage,null,[]);
            try { result.Validate(); }
            catch (ContractException) { return Failed(usage: usage); }
            return result;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException or
            FormatException or OverflowException or ContractException) { return Failed(); }
    }

    // One item event of a room tool call: it starts once, then finishes once, under the same id and tool. The pinned client sends
    // no update for one, and closes a call that never finished as still in progress when the turn ends: both refuse.
    static bool CodexCall(string? phase, JsonElement item, MountedTools mounted, Dictionary<string, string?> calls)
    {
        if (item.GetProperty("id").GetString() is not { Length: > 0 } id || item.GetProperty("tool").GetString() is not { } tool ||
            !mounted.Codex(item.GetProperty("server").GetString(), tool)) return false;
        string? status = item.GetProperty("status").GetString();
        if (phase == "item.started") return status == "in_progress" && calls.TryAdd(id, tool);
        if (phase != "item.completed" || calls.GetValueOrDefault(id) != tool) return false;
        calls[id] = null;
        // A read the broker refused is reported as failed. The model saw the refusal, not the content.
        return status is "completed" or "failed";
    }

    // Decision 23: the streamed JSON output of print mode. In order: one system/init event that is checked,
    // assistant events with text or thinking only, then exactly one successful result. With the room tools
    // mounted, an assistant event may also call one, and a user event may only answer such a call, once;
    // every call is answered before the result. Unknown top-level
    // types, and system events of the four subtypes in ClaudeSkippedSystem before the result, are skipped
    // (the census counts them); a known type in an unexpected place or shape refuses.
    static (TurnResult? Failure, string? Answer, TokenUsage? Usage) ReadClaude(string first, StringReader lines, MountedTools? mounted)
    {
        bool init = false, done = false;
        var calls = new HashSet<string>(StringComparer.Ordinal);
        var open = new HashSet<string>(StringComparer.Ordinal);
        string? answer = null;
        TokenUsage? usage = null;
        for (string? line = first; line != null; line = lines.ReadLine())
        {
            using var doc = JsonDocument.Parse(line, Options);
            var row = doc.RootElement;
            if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("type", out var typeValue) || typeValue.ValueKind != JsonValueKind.String)
                return (Failed(ClientUnverified), null, null);
            string? subtype = row.TryGetProperty("subtype", out var sub) && sub.ValueKind == JsonValueKind.String ? sub.GetString() : null;
            switch (typeValue.GetString())
            {
                case "system" when subtype == "init":
                    if (init || done || !Verified(ClaudeInit.From(row), mounted)) return (Failed(ClientUnverified), null, null);
                    init = true;
                    break;
                // Notices the pinned client emits in an ordinary turn, wherever they come before the result,
                // init included: they carry no action. The census counts them.
                case "system" when subtype is { } notice && ClaudeSkippedSystem.Contains(notice) && !done:
                    break;
                case "assistant":
                    if (!init || done || Content(row) is not { } content ||
                        content.Any(block => Text(block, "type") is not { } blockType || !(NativeCensus.ClaudeTextBlocks.Contains(blockType) ||
                            blockType == "tool_use" && mounted != null && mounted.Claude(Text(block, "name")) &&
                            Text(block, "id") is { Length: > 0 } id && calls.Add(id) && open.Add(id))))
                        return (Failed(ClientUnverified), null, null);
                    break;
                // Only an open call can be answered, so this can come neither before the init nor after the result.
                case "user" when mounted != null:
                    if (Content(row) is not { Length: > 0 } answers ||
                        answers.Any(block => Text(block, "type") != "tool_result" || Text(block, "tool_use_id") is not { } id || !open.Remove(id)))
                        return (Failed(ClientUnverified), null, null);
                    break;
                case "result":
                    if (!init || done || open.Count > 0) return (Failed(ClientUnverified), null, null);
                    done = true;
                    // A documented field that is missing is decision 23's refusal; a result the client marks as
                    // an error stays Failed (decision 27).
                    if (!row.TryGetProperty("is_error", out var isError) || isError.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        return (Failed(ClientUnverified), null, null);
                    // Its tokens are kept only when it ends the transcript: a later event could change the total.
                    if (subtype != "success" || isError.GetBoolean())
                        return (Failed(usage: string.IsNullOrWhiteSpace(lines.ReadToEnd()) ? Usage(row, NativeFamily.Claude) : null), null, null);
                    if (!row.TryGetProperty("result", out var text) || text.ValueKind != JsonValueKind.String) return (Failed(ClientUnverified), null, null);
                    answer = text.GetString();
                    usage = Usage(row, NativeFamily.Claude);
                    break;
                case "system": case "user":
                    return (Failed(ClientUnverified), null, null);
                default:
                    break;
            }
        }
        if (!init) return (Failed(ClientUnverified), null, null);
        return done ? (null, answer, usage) : (Failed(), null, null);
    }

    // Decision 23 as amended: system subtypes skipped and counted wherever they come before the result.
    internal static readonly System.Collections.Immutable.ImmutableArray<string> ClaudeSkippedSystem = ["api_retry", "thinking_tokens", "status", "informational"];

    // The pinned version, no MCP server, the key source of a subscription login with no API key, and
    // no registered tool but those providers.md accepts under decision 6. With the room tools mounted: their
    // one server, connected, and the granted tools as well.
    static bool Verified(ClaudeInit init, MountedTools? mounted) =>
        init.Version == NativeInvocation.Pinned(NativeFamily.Claude).Version &&
        init.McpServers is { } servers && (mounted == null ? servers.IsEmpty : servers is [MountedTools.Server] && init.McpConnected) &&
        init.KeySource == "none" &&
        init.Tools is { } tools && tools.All(tool => NativeInvocation.ClaudeAcceptedTools.Contains(tool) || mounted != null && mounted.Claude(tool));

    // The content blocks of a message, all of them objects; null for any other shape.
    static JsonElement[]? Content(JsonElement row) =>
        row.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object &&
        message.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array &&
        content.EnumerateArray().All(block => block.ValueKind == JsonValueKind.Object) ? [.. content.EnumerateArray()] : null;
    static string? Text(JsonElement value, string name) =>
        value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String ? field.GetString() : null;

    // usage is given only for a transcript that was read to its end: without it the turn is charged its whole reservation,
    // so output the reader could not follow or verify never lowers its own charge.
    static TurnResult Failed(string code = Failure, TokenUsage? usage = null) => new(TurnStatus.Failed,null,usage,code,[]);
    static string? Type(JsonElement row) => row.GetProperty("type").GetString();
    static long? Counter(JsonElement usage, string key)
    {
        if (!usage.TryGetProperty(key,out var field) || field.ValueKind == JsonValueKind.Null) return null;
        long value = field.GetInt64();
        return value is >= 0 and <= Wire.MaxExactInteger ? value : throw new FormatException();
    }

    static TokenUsage? Usage(JsonElement row, NativeFamily family)
    {
        if (!row.TryGetProperty("usage",out var usage) || usage.ValueKind == JsonValueKind.Null) return null;
        long? input = Counter(usage,"input_tokens");
        long? output = Counter(usage,"output_tokens");
        if (family == NativeFamily.Claude)
            input = checked(input + Counter(usage,"cache_creation_input_tokens") + Counter(usage,"cache_read_input_tokens"));
        if (input == null && output == null) return null;
        var counts = new TokenUsage(input,output);
        counts.Validate();
        return counts;
    }
}
