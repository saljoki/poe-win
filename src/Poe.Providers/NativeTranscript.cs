using System.Text;
using System.Text.Json;
using Poe.Contracts;

namespace Poe.Providers;

// Input is the bounded stdout of the selected sandboxed client. Stderr, reasoning,
// native session IDs and unknown error text never cross the result boundary.
public static class NativeTranscript
{
    public const int MaxOutputBytes = 128 * 1024;
    static readonly JsonDocumentOptions Options = new() { AllowDuplicateProperties = false, MaxDepth = 16 };

    // The launcher owns the process and supplies its exit task. Both pipes are
    // drained concurrently through exit, retaining no stderr and bounded stdout.
    public static async Task<TurnResult> CaptureAsync(NativeFamily family,Stream stdout,Stream stderr,
        Task<int> exit,CancellationToken cancellation)
    {
        var output=ReadBoundedAsync(stdout,cancellation);
        var diagnostics=stderr.CopyToAsync(Stream.Null,4096,cancellation);
        await Task.WhenAll(output,diagnostics,exit);
        cancellation.ThrowIfCancellationRequested();
        return Read(family,await output ?? "",await exit);
    }

    static async Task<string?> ReadBoundedAsync(Stream stream,CancellationToken cancellation)
    {
        byte[] buffer=new byte[4096];
        using var kept=new MemoryStream();
        bool overflow=false;
        int count;
        while ((count=await stream.ReadAsync(buffer,cancellation))!=0)
        {
            if (kept.Length+count>MaxOutputBytes) overflow=true;
            if (!overflow) kept.Write(buffer,0,count);
        }
        if (overflow) return null;
        try { return new UTF8Encoding(false,true).GetString(kept.GetBuffer(),0,(int)kept.Length); }
        catch (DecoderFallbackException) { return null; }
    }

    public static TurnResult Read(NativeFamily family, string stdout, int exitCode)
    {
        try
        {
            if (Encoding.UTF8.GetByteCount(stdout) > MaxOutputBytes) return Failed();
            using var lines = new StringReader(stdout);
            string? first = lines.ReadLine();
            if (first == null) return Failed();
            // Only synthetic, structured diagnostic codes are recognized for now.
            // Pinned official clients require separate verification before activation.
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
                using var doc = JsonDocument.Parse(first, Options);
                var row = doc.RootElement;
                if (lines.ReadLine() != null || Type(row) != "result" || row.GetProperty("subtype").GetString() != "success" ||
                    row.GetProperty("is_error").GetBoolean()) return Failed();
                answer = row.GetProperty("result").GetString();
                usage = Usage(row, family);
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

    static TurnResult Failed() => NativeAdapter.Stop(TurnStatus.Failed);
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
