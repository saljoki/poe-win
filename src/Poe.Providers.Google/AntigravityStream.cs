using System.Text;
using System.Text.Json;
using Poe.Contracts;

namespace Poe.Providers.Google;

// How a reading of the CLI's stream-json output stopped early. Setup: the CLI ended or misbehaved before it
// started a session, so nothing reached the model. Auth and Limit: the CLI reported a sign-in or quota stop.
// Turn: the session had started and its output broke the protocol, so the turn fails.
public enum AntigravityStop { Setup, Auth, Limit, Turn }

public sealed class AntigravityStreamException(AntigravityStop stop, string code) : Exception("Antigravity stream stopped: " + code)
{
    public AntigravityStop Stop { get; } = stop;
    // A fixed code chosen by this reader, never text from the CLI.
    public string Code { get; } = code;
}

// What a complete reading found. Text is the answer of a SUCCESS result. Usage is null unless the CLI's counters
// settle it. A failed result's error text stays inside: it is only ever searched for a known stop (Classify), and it
// is not a public member, so neither a caller nor ToString can log it.
public sealed class AntigravityReading
{
    internal AntigravityReading(string? text, string? error, bool finished, bool initialized, TokenUsage? usage)
    { Text = text; Error = error; Finished = finished; Initialized = initialized; Usage = usage; }
    public string? Text { get; }
    public bool Finished { get; }
    public bool Initialized { get; }
    public TokenUsage? Usage { get; }
    internal string? Error { get; }
    // "auth", "limit" or "fail": the result's error and the given diagnostics, searched together for a known stop.
    public string Classify(string diagnostics) => AntigravityStream.ClassifyFailure(Error + "\n" + diagnostics);
    public override string ToString() => $"AntigravityReading {{ Initialized = {Initialized}, Finished = {Finished}, Answered = {Text != null} }}";
}

// The one stream-json reader, for the overnight host and for a Rooms seat. It takes a stream, because each host owns its process. A change
// here changes both: src/PoeWin/AntigravityCli.cs only maps the stops to its own (ReadResponse), as AntigravityTranscript does for Rooms.
// Before the CLI reports init, every mismatch is a setup stop. After init, it fails the turn. Init must attest an empty tool list (below).
// Once a result is in, any more output is a mismatch too, but a sign-in or quota stop that the result reported still decides. A last line
// that the end of the output cut off says nothing.
public static class AntigravityStream
{
    public const int MaxEvent = 16 * 1024 * 1024;
    public const int MaxErrorChars = 4096;
    static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static string ClassifyFailure(string diagnostics)
    {
        // The overnight host's general classification (PoeWin.ProviderStop.Classify), and what this CLI says besides. A limit comes first, as
        // there: its message can name the sign-in as the way to more, and a seat in Rooms must be held for it.
        if (new[] { "RESOURCE_EXHAUSTED", "rate limit", "usage limit", "quota exceeded", "too many requests" }.Any(x => diagnostics.Contains(x, StringComparison.OrdinalIgnoreCase))) return "limit";
        if (diagnostics.Contains("UNAUTHENTICATED", StringComparison.OrdinalIgnoreCase)
            || diagnostics.Contains("not authenticated", StringComparison.OrdinalIgnoreCase)
            || diagnostics.Contains("authentication required", StringComparison.OrdinalIgnoreCase)
            || diagnostics.Contains("please sign in", StringComparison.OrdinalIgnoreCase)) return "auth";
        if (new[] { "not logged in", "please log in", "please run /login", "codex login", "authentication failed", "unauthorized" }.Any(x => diagnostics.Contains(x, StringComparison.OrdinalIgnoreCase))) return "auth";
        return "fail";
    }

    static AntigravityStreamException Setup(string code) => new(AntigravityStop.Setup, code);
    static AntigravityStreamException Turn(string code) => new(AntigravityStop.Turn, code);

    // models: the model slugs and labels the init event may report. cwd: the working directory the session must report.
    public static async Task<AntigravityReading> ReadAsync(Stream stream, string cwd, IReadOnlyCollection<string> models,
        long maxTotal, CancellationToken cancel)
    {
        var line = new MemoryStream();
        byte[] buffer = new byte[8192];
        bool initialized = false, finished = false, first = true;
        string? answer = null, error = null;
        TokenUsage? usage = null;
        long total = 0;
        int count;
        while ((count = await stream.ReadAsync(buffer, cancel)) > 0)
        {
            // What lies within the bound is read first: a result in it decides, however the pipe split the output.
            bool over = count > maxTotal - total;
            if (over) count = (int)(maxTotal - total);
            total += count;
            for (int start = 0; start < count;)
            {
                // Any byte after a result: the error that result reported decides at once, before any size or decoding check can replace it.
                if (finished) throw AfterResult();
                int end = Array.IndexOf(buffer, (byte)'\n', start, count - start);
                int len = (end < 0 ? count : end) - start;
                if (line.Length + len > MaxEvent) throw Oversize("event_too_large");
                line.Write(buffer, start, len);
                if (end < 0) break;
                ParseEvent(whole: true);
                start = end + 1;
            }
            if (over) throw Oversize("stream_too_large");
        }
        if (line.Length > 0) ParseEvent(whole: false);
        return new AntigravityReading(answer, error, finished, initialized, usage);

        // Output too large to be a session before init is a CLI that does not speak the protocol; after init it fails the turn.
        Exception Oversize(string what) => finished ? AfterResult() : initialized ? Turn(what) : Setup("protocol");

        // Output after a result. The error it reported decides, so a signed-out or over-quota CLI is still reported as such; anything else
        // is a protocol mismatch.
        Exception AfterResult() => error != null && ClassifyFailure(error) is "auth" or "limit"
            ? new AntigravityStreamException(ClassifyFailure(error) == "auth" ? AntigravityStop.Auth : AntigravityStop.Limit, ClassifyFailure(error))
            : initialized ? Turn("data_after_result") : Setup("protocol");

        // whole: the line had its newline. Without one, a line that cannot be read is one that the CLI's end cut off.
        void ParseEvent(bool whole)
        {
            var bytes = line.GetBuffer().AsSpan(0, (int)line.Length);
            // A UTF-8 byte order mark at the start of the stream is skipped.
            if (first && bytes.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF])) bytes = bytes[3..];
            first = false;
            string text;
            JsonDocument record;
            // A line that is not UTF-8 or not JSON is a protocol mismatch like any other.
            try { text = StrictUtf8.GetString(bytes); }
            catch (DecoderFallbackException) { if (whole) throw Mismatch(); return; }
            try { record = JsonDocument.Parse(text, new JsonDocumentOptions { AllowDuplicateProperties = false }); }
            catch (JsonException) { if (whole) throw Mismatch(); return; }
            using var parsed = record;
            line.SetLength(0);
            // A record without the documented members is a protocol mismatch, as is an unknown event.
            try { Dispatch(record.RootElement); }
            catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException) { throw Mismatch(); }
        }

        Exception Mismatch() => initialized ? Turn("protocol") : Setup("protocol");

        void Dispatch(JsonElement root)
        {
            switch (root.GetProperty("event").GetString())
            {
                case "init" when !initialized:
                    var init = root.GetProperty("init");
                    if (!init.TryGetProperty("model", out var model) || model.GetString() is not { } reported || !models.Contains(reported))
                        throw Setup("init-model");
                    var actual = init.GetProperty("cwd").GetString();
                    if (!string.Equals(actual, cwd, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                        throw Setup("init-cwd");
                    if (init.GetProperty("permission_mode").GetString() != "strict")
                        throw Setup("init-permissions");
                    // The documented init lists "all available tools". This route is text only, so the session must
                    // attest that none is available: a missing, malformed or non-empty list refuses it before the turn.
                    if (!init.TryGetProperty("tools", out var tools) || tools.ValueKind != JsonValueKind.Array || tools.GetArrayLength() != 0)
                        throw Setup("init-tools");
                    initialized = true;
                    break;
                case "step_update" when initialized:
                    var step = root.GetProperty("step_update");
                    if (step.GetProperty("step_type").GetString() is not ("user_input" or "agent_response" or "checkpoint")
                        || step.TryGetProperty("tool_name", out _) || step.TryGetProperty("tool_info", out _) || step.TryGetProperty("subagent_info", out _))
                        throw Turn("tool_call");
                    break;
                case "result":
                    var result = root.GetProperty("result");
                    finished = true;
                    if (result.GetProperty("status").GetString() == "SUCCESS")
                    {
                        if (!initialized) throw Setup("protocol");
                        answer = result.GetProperty("response").GetString();
                        if (string.IsNullOrWhiteSpace(answer) || Encoding.UTF8.GetByteCount(answer) > 8 * 1024 * 1024)
                            throw Turn("response_size");
                        usage = Usage(result);
                    }
                    else
                    {
                        // A failed result reports what it used whether or not it carries an error detail.
                        usage = Usage(result);
                        if (result.TryGetProperty("error", out var reason))
                        {
                            // The error may be text or a structured value. Either is only searched for a known stop.
                            error = reason.ValueKind == JsonValueKind.String ? reason.GetString() : reason.GetRawText();
                            if (error is { Length: > MaxErrorChars }) error = error[..MaxErrorChars];
                        }
                    }
                    break;
                default: throw Mismatch();
            }
        }
    }

    // The headless reference documents result.usage with input_tokens, output_tokens, thinking_tokens,
    // cache_read_tokens and total_tokens, cumulative for the session (each Rooms turn is a fresh session). It does not
    // say whether input includes cache reads or output includes thinking. Its own streaming example (input 10,418,
    // output 589, thinking 551, cache-read 8,113, total 11,007) has both already included. Each way of counting is
    // tried against total_tokens; usage is reported only when every reading that reconciles gives the same result. A
    // reading that counts thinking inside output needs thinking <= output, and one that counts cache reads inside input
    // needs cache-read <= input: a part cannot exceed the count it is included in.
    // The contract's input includes cached input, and thinking counts as output. A counter that is present but not a
    // valid count makes usage unknown; a missing optional counter is zero. Usage never changes the turn's outcome.
    internal static TokenUsage? Usage(JsonElement result)
    {
        if (!result.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object) return null;
        bool valid = true;
        long? Count(string name, bool required)
        {
            if (!usage.TryGetProperty(name, out var v)) { if (required) valid = false; return required ? null : 0; }
            if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out long n) && n is >= 0 and <= 1_000_000_000_000) return n;
            valid = false; return null;
        }
        long? input = Count("input_tokens", true), output = Count("output_tokens", true), total = Count("total_tokens", true),
            thinking = Count("thinking_tokens", false), cache = Count("cache_read_tokens", false);
        if (!valid) return null;
        var readings = new HashSet<(long, long)>();
        foreach (bool thinkingApart in new[] { false, true })
            foreach (bool cacheApart in new[] { false, true })
                if ((thinkingApart || thinking <= output) && (cacheApart || cache <= input) && input!.Value + output!.Value + (thinkingApart ? thinking!.Value : 0) + (cacheApart ? cache!.Value : 0) == total)
                    readings.Add((input.Value + (cacheApart ? cache!.Value : 0), output.Value + (thinkingApart ? thinking!.Value : 0)));
        return readings.Count == 1 ? new(readings.First().Item1, readings.First().Item2) : null;
    }
}
