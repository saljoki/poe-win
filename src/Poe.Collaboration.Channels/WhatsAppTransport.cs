using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Poe.Collaboration.Channels;

// One separately created Rooms agent (never the WhatsApp chat agent) and its creator, bound at enrollment.
//   Account     the stable nonsecret route name (Destination.Account), for example "rooms-whatsapp"
//   AgentId     the Rooms agent's numeric ID, as entry[].id on every update response
//   CreatorId   the digits of the creator's "user:<id>" participant identifier
//   CursorPath  absolute path of this agent's TransportCursor in the host's protected state directory
//   Proxy       an explicit outbound proxy; null means a direct connection (no environment or system proxy)
public sealed record WhatsAppRoomsOptions(string Account, string AgentId, string CreatorId, string CursorPath, Uri? Proxy = null)
{
    public ChannelSecretName Secret => new(ChatChannel.WhatsApp, Account);
}

/// <summary>
/// The Rooms transport on the official WhatsApp Agent Platform (developer manual v1, 25 August 2026,
/// https://api.whatsapp.com/agent/v1), the same API the existing creator-only chat lane uses, on a separate agent.
/// Long polling with GET /updates and a persisted next_offset; no webhook and no listening socket. An agent may only
/// message its creator. Every non-empty response must name the enrolled agent; only a text message from the enrolled
/// creator's exact participant identifier becomes an event, rebuilt from the verified fields alone. Sends follow the
/// manual's retry rules: a 2xx is sent; a 4xx was not sent; 429 and 503 with code 131016 were not accepted and may be
/// sent again after backing off; a 500, a reset or a timeout is uncertain and is never repeated.
/// </summary>
public sealed class WhatsAppRoomsTransport : RoomsTransport
{
    public const string Endpoint = "https://api.whatsapp.com/agent/v1";
    // One under each published per-agent limit (12 sends, 15 polls per rolling minute).
    internal const int MaxPollBytes = 1 << 20, MaxReplyBytes = 64 * 1024, SendsPerMinute = 11, PollsPerMinute = 14;
    internal const string Product = "whatsapp", Platform = "whatsapp_agent_platform";
    static readonly Regex Key = new(@"\A[A-Za-z0-9._~+/=-]{8,512}\z", RegexOptions.CultureInvariant);
    static readonly Regex Wamid = new(@"\Awamid\.[A-Za-z0-9+/=_.-]{1,186}\z", RegexOptions.CultureInvariant);
    static readonly Regex Digits = new(@"\A[1-9][0-9]{0,18}\z", RegexOptions.CultureInvariant);
    static readonly Regex Stamp = new(@"\A[0-9]{1,12}\z", RegexOptions.CultureInvariant);
    readonly WhatsAppRoomsOptions options;
    readonly string recipient;
    int throttled;

    public WhatsAppRoomsTransport(WhatsAppRoomsOptions options, IChannelSecretStore secrets, HttpMessageHandler? handler = null,
        TimeProvider? clock = null) : this(options, secrets, handler, clock, null) { }

    internal WhatsAppRoomsTransport(WhatsAppRoomsOptions options, IChannelSecretStore secrets, HttpMessageHandler? handler, TimeProvider? clock,
        Func<TimeSpan, CancellationToken, Task>? wait)
        : base(ChatChannel.WhatsApp, Checked(options).Account, options.CreatorId, options.Secret, options.CursorPath, secrets, handler, options.Proxy,
            clock, SendsPerMinute, PollsPerMinute, wait)
    {
        this.options = options;
        recipient = "user:" + options.CreatorId;
    }

    static WhatsAppRoomsOptions Checked(WhatsAppRoomsOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.AgentId is null || !Digits.IsMatch(options.AgentId) || options.CreatorId is null || !Digits.IsMatch(options.CreatorId))
            throw new ArgumentException("Invalid WhatsApp Rooms enrollment");
        return options;
    }

    internal static bool ValidKey(string value) => Key.IsMatch(value) && value != "replace-me";
    internal static bool ValidWamid(string? value) => value is not null && Wamid.IsMatch(value);
    internal static string? ParticipantDigits(string? participant) =>
        participant is { Length: > 5 } && participant.StartsWith("user:", StringComparison.Ordinal) && Digits.IsMatch(participant[5..]) ? participant[5..] : null;

    private protected override string? ValidCredential(string value) => ValidKey(value) ? null : "format";

    static HttpRequestMessage Authorized(HttpRequestMessage request, string key)
    {
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return request;
    }

    static int? ErrorCode(byte[] body)
    {
        if (body.Length == 0) return null;
        try
        {
            using var doc = JsonDocument.Parse(body, Strict);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("error", out var error) &&
                   Integer(error, "code") is long code and >= 0 and <= int.MaxValue ? (int)code : null;
        }
        catch (JsonException) { return null; }
    }

    // Manual section 5. delivery: a send, where only an explicit refusal means "not sent".
    ChannelTransportException Failure(HttpReply reply, string key, bool delivery)
    {
        int? code = ErrorCode(reply.Body);
        if (reply.Status == 401 || code == 190 || (reply.Status == 400 && code == 100)) return Reject(key);
        return reply.Status switch
        {
            409 => Throttle(TransportFault.PollConflict, ConflictCooldown),
            // "Back off exponentially": 5 s doubling to 5 minutes, or the provider's Retry-After when it gives one.
            429 => Throttle(TransportFault.RateLimited, reply.RetryAfter is { } h && h > TimeSpan.Zero ? ChannelHttp.Bound((long)Math.Ceiling(h.TotalSeconds))
                : TimeSpan.FromSeconds(5 << Math.Min(Interlocked.Increment(ref throttled) - 1, 6))),
            503 when delivery && code == 131016 => new(TransportFault.Refused),
            >= 500 => new(delivery ? TransportFault.UncertainDelivery : TransportFault.ProviderUnavailable),
            >= 400 and < 500 => new(delivery ? TransportFault.Refused : TransportFault.Malformed),
            _ => new(delivery ? TransportFault.UncertainDelivery : TransportFault.Malformed),
        };
    }

    // There is no identity call; every non-empty update response names the agent and is checked in PollAsync.
    private protected override Task<bool> VerifyAsync(string key, CancellationToken cancellation) => Task.FromResult(false);

    private protected override async Task<PollResult> PollAsync(string key, long? offset, CancellationToken cancellation)
    {
        // Always an explicit offset: an offset-less poll re-resolves the head and can miss messages (manual section 2).
        long from = offset ?? 0;
        var uri = new Uri(string.Create(CultureInfo.InvariantCulture, $"{Endpoint}/updates?offset={from}&limit={BatchLimit}&timeout={PollSeconds}"));
        Recheck(key);
        using var request = Authorized(new HttpRequestMessage(HttpMethod.Get, uri), key);
        var reply = await ChannelHttp.Exchange(http, request, MaxPollBytes, Deadline(TimeSpan.FromSeconds(PollSeconds + 15)), cancellation, delivery: false).ConfigureAwait(false);
        if (reply.Status == 204) { Interlocked.Exchange(ref throttled, 0); return new([], offset, false); }
        if (reply.Status != 200) throw Failure(reply, key, delivery: false);
        Interlocked.Exchange(ref throttled, 0);
        using var doc = Parse(reply.Body, delivery: false);
        var root = doc.RootElement;
        if (Text(root, "object") != Platform || Integer(root, "next_offset") is not long next || next < from ||
            !root.TryGetProperty("entry", out var entries) || entries.ValueKind != JsonValueKind.Array || entries.GetArrayLength() != 1)
            throw new ChannelTransportException(TransportFault.Malformed);
        var entry = entries[0];
        if (Text(entry, "id") is not { } agent) throw new ChannelTransportException(TransportFault.Malformed);
        // A key for another agent (the chat agent, or a replaced one) never delivers into Rooms.
        if (agent != options.AgentId) throw Throttle(TransportFault.IdentityMismatch, ConflictCooldown);
        if (!entry.TryGetProperty("changes", out var changes) || changes.ValueKind != JsonValueKind.Array || changes.GetArrayLength() != 1)
            throw new ChannelTransportException(TransportFault.Malformed);
        var change = changes[0];
        if (Text(change, "field") != "messages" || !change.TryGetProperty("value", out var value) || Text(value, "messaging_product") != Product ||
            !value.TryGetProperty("messages", out var messages) || messages.ValueKind != JsonValueKind.Array || messages.GetArrayLength() > ChannelWorker.MaxBatch)
            throw new ChannelTransportException(TransportFault.Malformed);
        var events = new List<InboundEvent>();
        foreach (var message in messages.EnumerateArray())
            if (Event(message) is { } built) events.Add(built);
        return new(events, next, true);
    }

    // A direct, unforwarded text message with its fields; null for anything else. No creator check here.
    internal static (string From, string Id, string Stamp, string Text)? Direct(JsonElement m)
    {
        try { return Checked(m); }
        catch (InvalidOperationException) { return null; }
    }

    static (string From, string Id, string Stamp, string Text)? Checked(JsonElement m)
    {
        if (m.ValueKind != JsonValueKind.Object || m.GetRawText().Length > MaxEventBytes || Text(m, "type") != "text" || m.TryGetProperty("group_id", out _) ||
            Text(m, "from") is not { } from || Text(m, "id") is not { } id || !ValidWamid(id) ||
            Text(m, "timestamp") is not { } stamp || !Stamp.IsMatch(stamp) || !m.TryGetProperty("text", out var body) ||
            Text(body, "body") is not { Length: >= 1 and <= MaxText } text ||
            m.TryGetProperty("context", out var context) && (context.ValueKind != JsonValueKind.Object ||
                context.TryGetProperty("forwarded", out _) || context.TryGetProperty("frequently_forwarded", out _))) return null;
        return (from, id, stamp, text);
    }

    InboundEvent? Event(JsonElement m)
    {
        if (Direct(m) is not { } d) { CountSkipped(); return null; }
        // Compared in full, as the manual requires; the creator's identifier is never shown or logged.
        if (d.From != recipient) { CountForeign(); return null; }
        if (!Fresh(long.Parse(d.Stamp, NumberStyles.None, CultureInfo.InvariantCulture))) { CountSkipped(); return null; }
        byte[] canonical = JsonSerializer.SerializeToUtf8Bytes(new { from = options.CreatorId, id = d.Id, timestamp = d.Stamp, type = "text", text = new { body = d.Text } });
        return new(canonical, Verified: true);
    }

    private protected override async Task DeliverAsync(string key, string text, CancellationToken cancellation)
    {
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(new
        {
            messaging_product = Product, to = recipient, type = "text", text = new { body = text, preview_url = false }
        });
        for (int attempt = 0; ; attempt++)
        {
            Recheck(key);
            using var request = Authorized(ChannelHttp.Json(HttpMethod.Post, new Uri(Endpoint + "/messages"), body), key);
            var reply = await ChannelHttp.Exchange(http, request, MaxReplyBytes, Deadline(TimeSpan.FromSeconds(30)), cancellation, delivery: true).ConfigureAwait(false);
            if (reply.Status == 200)
            {
                using var doc = Parse(reply.Body, delivery: true);
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("messages", out var sentList) && sentList.ValueKind == JsonValueKind.Array &&
                    sentList.GetArrayLength() == 1 && ValidWamid(Text(sentList[0], "id")) && root.TryGetProperty("contacts", out var contacts) &&
                    contacts.ValueKind == JsonValueKind.Array && contacts.GetArrayLength() == 1 && Text(contacts[0], "wa_id") == recipient) return;
                throw new ChannelTransportException(TransportFault.UncertainDelivery);
            }
            // Not accepted (429, or 503 with 131016): once more after a short back-off. Anything else is final.
            bool notAccepted = reply.Status == 429 || (reply.Status == 503 && ErrorCode(reply.Body) == 131016);
            var delay = reply.RetryAfter is { } h && h > TimeSpan.Zero ? h : InlineRetry;
            if (notAccepted && attempt == 0 && await RetryAllowed(delay, cancellation).ConfigureAwait(false)) continue;
            throw Failure(reply, key, delivery: true);
        }
    }
}
