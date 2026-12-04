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

    // With kept, inside a drill window only: the bounded stdout as the reader saw it, the first 16 KiB
    // of stderr and its total length, the result and the census.
    internal static async Task<TurnResult> CaptureAsync(NativeFamily family,Stream stdout,Stream stderr,
        Task<int> exit,CancellationToken cancellation,NativeOutput? kept)
    {
        var output=ReadBoundedAsync(stdout,cancellation,kept);
        var diagnostics=kept==null ? stderr.CopyToAsync(Stream.Null,4096,cancellation) : ReadHeadAsync(stderr,kept,cancellation);
        await Task.WhenAll(output,diagnostics,exit);
        cancellation.ThrowIfCancellationRequested();
        string text=await output ?? "";
        var result=Read(family,text,await exit);
        if (kept!=null) { kept.Result=result; kept.Census=NativeCensus.Of(family,text); }
        return result;
    }

    static async Task<string?> ReadBoundedAsync(Stream stream,CancellationToken cancellation,NativeOutput? kept)
    {
        byte[] buffer=new byte[4096];
        using var bytes=new MemoryStream();
        bool overflow=false;
        long total=0;
        int count;
        while ((count=await stream.ReadAsync(buffer,cancellation))!=0)
        {
            total+=count;
            if (bytes.Length+count>MaxOutputBytes) overflow=true;
            if (!overflow) bytes.Write(buffer,0,count);
        }
        if (kept!=null) { kept.Stdout=bytes.ToArray(); kept.StdoutLength=total; kept.StdoutOverLimit=overflow; }
        if (overflow) return null;
        try { return new UTF8Encoding(false,true).GetString(bytes.GetBuffer(),0,(int)bytes.Length); }
        catch (DecoderFallbackException) { return null; }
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

    public static TurnResult Read(NativeFamily family, string stdout, int exitCode)
    {
        try
        {
            if (Encoding.UTF8.GetByteCount(stdout) > MaxOutputBytes) return Failed();
            // Decision 22: a tool call anywhere in the client's transcript refuses the turn, whatever else it holds.
            if (NativeCensus.Of(family,stdout).ToolCalls>0) return Failed(ToolCall);
            using var lines = new StringReader(stdout);
            string? first = lines.ReadLine();
            if (first == null) return Failed();
            // Only synthetic, structured diagnostic codes are recognized for now.
            // Pinned official clients require separate verification before activation (decision 27).
            if (exitCode != 0)
            {
                using var error = JsonDocument.Parse(first, Options);
                var row = error.RootElement;
                if (lines.ReadLine() != null || row.GetProperty("type").GetString() != "fixture.error") return Failed();
                return NativeAdapter.Stop(row.GetProperty("code").GetString() switch {
                    "login_required" => TurnStatus.AuthRequired, "quota_exhausted" => TurnStatus.UsageLimited, _ => TurnStatus.Failed });
            }
            string? answer = null;
            TokenUsage? usage = null;
            if (family == NativeFamily.Claude)
            {
                var read = ReadClaude(first, lines);
                if (read.Failure != null) return read.Failure;
                (answer, usage) = (read.Answer, read.Usage);
            }
            else if (family == NativeFamily.Codex)
            {
                using var start = JsonDocument.Parse(first, Options);
                using var turn = JsonDocument.Parse(lines.ReadLine() ?? "", Options);
                if (Type(start.RootElement) != "thread.started" || Type(turn.RootElement) != "turn.started") return Failed();
                bool complete = false;
                while (lines.ReadLine() is string line)
                {
                    using var doc = JsonDocument.Parse(line, Options);
                    var row = doc.RootElement;
                    if (complete) return Failed();
                    switch (Type(row))
                    {
                        case "item.started": case "item.updated": case "item.completed":
                            var item = row.GetProperty("item");
                            if (Type(item) == "reasoning") break;
                            // The tool item types are refused above with provider.tool_call.
                            if (Type(item) != "agent_message") return Failed();
                            if (Type(row) == "item.completed") answer = item.GetProperty("text").GetString();
                            break;
                        case "turn.completed":
                            usage = Usage(row, family);
                            complete = true;
                            break;
                        default: return Failed();
                    }
                }
                if (!complete) return Failed();
            }
            if (string.IsNullOrWhiteSpace(answer)) return Failed();
            var result = new TurnResult(TurnStatus.Success,answer,usage,null,[]);
            result.Validate();
            return result;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException or
            FormatException or OverflowException or ContractException) { return Failed(); }
    }

    // Decision 23: the streamed JSON output of print mode. In order: one system/init event that is checked,
    // assistant events with text or thinking only, then exactly one successful result. Unknown top-level
    // types are skipped (the census counts them); a known type in an unexpected place or shape refuses.
    static (TurnResult? Failure, string? Answer, TokenUsage? Usage) ReadClaude(string first, StringReader lines)
    {
        bool init = false, done = false;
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
                    if (init || done || !Verified(ClaudeInit.From(row))) return (Failed(ClientUnverified), null, null);
                    init = true;
                    break;
                // Documented retry notice of print mode; it carries no content.
                case "system" when subtype == "api_retry" && init && !done:
                    break;
                case "assistant":
                    if (!init || done || !row.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object ||
                        !message.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array ||
                        content.EnumerateArray().Any(block => block.ValueKind != JsonValueKind.Object || !block.TryGetProperty("type", out var blockType) ||
                            blockType.ValueKind != JsonValueKind.String || !NativeCensus.ClaudeTextBlocks.Contains(blockType.GetString()!)))
                        return (Failed(ClientUnverified), null, null);
                    break;
                case "result":
                    if (!init || done) return (Failed(ClientUnverified), null, null);
                    done = true;
                    // Decision 27: a result the client marks as an error stays Failed.
                    if (subtype != "success" || row.GetProperty("is_error").GetBoolean()) return (Failed(), null, null);
                    answer = row.GetProperty("result").GetString();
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

    // The pinned version, no MCP server, the key source of a subscription login with no API key, and
    // no registered tool but those providers.md accepts under decision 6.
    static bool Verified(ClaudeInit init) =>
        init.Version == NativeInvocation.Pinned(NativeFamily.Claude).Version &&
        init.McpServers is { Length: 0 } && init.KeySource == "none" &&
        init.Tools is { } tools && tools.All(tool => NativeInvocation.ClaudeAcceptedTools.Contains(tool));

    static TurnResult Failed(string code = Failure) => new(TurnStatus.Failed,null,null,code,[]);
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
        return input == null && output == null ? null : new(input,output);
    }
}
