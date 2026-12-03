using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace AdditionalProviderFixtures;

// These values stand in for reviewed C01/C04 enrollment and visibility decisions.
// This fixture has no live HTTP handler, socket, provider executable, or secret store.
internal sealed record LocalEnrollment(bool Enabled, bool OwnerVerified, bool CloudDisabled, bool LicenseApproved,
    string InstalledDigest, string ApprovedDigest, string Endpoint, string Model);
internal sealed record VisibleTurn(string Text, bool ApprovedForProvider);
internal sealed record Outcome(string Status, string? Answer = null, TimeSpan? RetryAfter = null,
    long? InputTokens = null, long? OutputTokens = null);

internal sealed class FakeTransport(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond)
    : HttpMessageHandler
{
    public int Sends { get; private set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        Sends++;
        return respond(request, token);
    }
}

internal static class LocalProtocol
{
    internal const string Endpoint = "http://127.0.0.1:11434/api/chat";
    internal const string Model = "fixture-local:checked";
    internal const int MaxReplyBytes = 32 * 1024;

    internal static async Task<Outcome> Turn(string route, LocalEnrollment e, VisibleTurn turn, FakeTransport transport,
        CancellationToken cancellation = default, CancellationToken deadline = default)
    {
        if (route != "local") return new(route switch
        {
            "grok-acp" => "grok.verify-entitlement-and-permissions",
            "antigravity" => "antigravity.await-review-and-policy",
            "xai-api" or "gemini-api" => "paid.enroll-separately-and-set-cap",
            _ => "provider.unsupported"
        });
        if (!e.Enabled) return new("local.enable-explicitly");
        if (!e.OwnerVerified || !e.CloudDisabled || e.Endpoint != Endpoint) return new("local.verify-listener-and-cloud-mode");
        if (!e.LicenseApproved || e.Model != Model || e.InstalledDigest != e.ApprovedDigest ||
            e.ApprovedDigest.Length != 64 || !e.ApprovedDigest.All(char.IsAsciiHexDigit))
            return new("local.approve-installed-model");
        if (!turn.ApprovedForProvider || string.IsNullOrWhiteSpace(turn.Text) || Encoding.UTF8.GetByteCount(turn.Text) > 8192)
            return new("turn.not-exportable");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, deadline);
        try
        {
            linked.Token.ThrowIfCancellationRequested();
            using var client = new HttpClient(transport, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
            using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint)
            {
                Content = JsonContent.Create(new { model = Model, messages = new[] { new { role = "user", content = turn.Text } },
                    stream = false, options = new { num_predict = 256 } })
            };
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                var retry = response.Headers.RetryAfter;
                var delay = retry?.Delta ?? retry?.Date - DateTimeOffset.UtcNow;
                return new("limit.wait-for-operator-retry", RetryAfter: delay > TimeSpan.Zero ? delay : null);
            }
            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
                return new("auth.verify-local-server");
            if ((int)response.StatusCode is >= 300 and < 400) return new("local.refused-redirect");
            if (response.StatusCode != HttpStatusCode.OK) return new("turn.unknown-no-retry");
            if (response.Content.Headers.ContentLength > MaxReplyBytes) return new("reply.too-large");
            await using var body = await response.Content.ReadAsStreamAsync(linked.Token);
            var bytes = new byte[MaxReplyBytes + 1];
            var length = await body.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, linked.Token);
            if (length > MaxReplyBytes) return new("reply.too-large");
            return ReadReply(bytes.AsMemory(0, length));
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { return new("turn.cancelled"); }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested) { return new("turn.timed-out"); }
        catch (Exception e1) when (e1 is IOException or HttpRequestException or OperationCanceledException)
        { return new("turn.unknown-no-retry"); }
    }

    private static Outcome ReadReply(ReadOnlyMemory<byte> bytes)
    {
        try
        {
            using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 16 });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !Unique(root) || !Text(root, "model", out var model) ||
                model != Model || !root.TryGetProperty("done", out var done) || done.ValueKind != JsonValueKind.True ||
                !Text(root, "done_reason", out var reason) || reason != "stop" || root.TryGetProperty("error", out _) ||
                !root.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object ||
                !Unique(message) || !Text(message, "role", out var role) || role != "assistant")
                return new("reply.invalid-terminal");
            if (message.TryGetProperty("tool_calls", out _)) return new("reply.tools-refused");
            if (!Text(message, "content", out var answer) || string.IsNullOrWhiteSpace(answer) ||
                Encoding.UTF8.GetByteCount(answer) > 8192) return new("reply.invalid-terminal");
            if (!Count(root, "prompt_eval_count", out var input) || !Count(root, "eval_count", out var output))
                return new("reply.invalid-terminal");
            return new("ok", answer, InputTokens: input, OutputTokens: output);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            // System.Text.Json can materialize invalid UTF-8 or unpaired escapes lazily.
            return new("reply.invalid-terminal");
        }
    }

    private static bool Count(JsonElement root, string name, out long? value)
    {
        value = null;
        if (!root.TryGetProperty(name, out var field)) return true;
        if (field.ValueKind != JsonValueKind.Number || !field.TryGetInt64(out var n) || n is < 0 or > 9_007_199_254_740_991) return false;
        value = n;
        return true;
    }

    private static bool Unique(JsonElement item)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        return item.EnumerateObject().All(p => names.Add(p.Name));
    }

    private static bool Text(JsonElement item, string key, out string value)
    {
        value = "";
        if (!item.TryGetProperty(key, out var field) || field.ValueKind != JsonValueKind.String) return false;
        value = field.GetString()!;
        return true;
    }
}
