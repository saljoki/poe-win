using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Poe.Collaboration.Channels;

// One separately created Rooms bot (never the alert bot) and the creator bound to it at enrollment.
//   Account     the stable nonsecret route name (Destination.Account), for example "rooms-telegram"
//   BotId       the Rooms bot's numeric ID: the token prefix, confirmed with getMe
//   CreatorId   the creator's numeric Telegram user ID, bound by the enrollment code
//   CursorPath  absolute path of this bot's TransportCursor in the host's protected state directory
//   Proxy       an explicit outbound proxy; null means a direct connection (no environment or system proxy)
public sealed record TelegramRoomsOptions(string Account, long BotId, long CreatorId, string CursorPath, Uri? Proxy = null)
{
    public ChannelSecretName Secret => new(ChatChannel.Telegram, Account);
}

/// <summary>
/// The Rooms transport on the official Telegram Bot API (https://core.telegram.org/bots/api). Long polling with
/// getUpdates and a persisted offset; no webhook and no listening socket. The bot is confirmed with getMe against the
/// enrolled bot ID before the first poll and after any credential change. Only a private, unforwarded text message from
/// the enrolled numeric user in the chat with the same ID becomes an event; the event handed to the worker is rebuilt
/// from those verified fields alone. Sends are plain text to the enrolled creator with link previews disabled and
/// content protection on.
/// </summary>
public sealed class TelegramRoomsTransport : RoomsTransport
{
    public const string Endpoint = "https://api.telegram.org";
    internal const int MaxPollBytes = 1 << 20, MaxReplyBytes = 256 * 1024, SendsPerMinute = 20, PollsPerMinute = 20;
    static readonly Regex Token = new(@"\A([0-9]{5,16}):[A-Za-z0-9_-]{30,64}\z", RegexOptions.CultureInvariant);
    // Message fields that change who or where a message comes from. Any of them makes it ineligible.
    static readonly string[] Indirect = ["forward_origin", "forward_from", "forward_from_chat", "forward_from_message_id", "forward_signature",
        "forward_sender_name", "forward_date", "is_automatic_forward", "sender_chat", "via_bot", "business_connection_id", "sender_business_bot",
        "guest_query_id", "receiver_user", "ephemeral_message_id", "direct_messages_topic", "message_thread_id", "is_topic_message",
        "external_reply", "story", "sender_boost_count"];
    readonly TelegramRoomsOptions options;

    public TelegramRoomsTransport(TelegramRoomsOptions options, IChannelSecretStore secrets, HttpMessageHandler? handler = null,
        TimeProvider? clock = null) : this(options, secrets, handler, clock, null) { }

    internal TelegramRoomsTransport(TelegramRoomsOptions options, IChannelSecretStore secrets, HttpMessageHandler? handler, TimeProvider? clock,
        Func<TimeSpan, CancellationToken, Task>? wait)
        : base(ChatChannel.Telegram, Checked(options).Account, ChannelHttp.Invariant(options.CreatorId), options.Secret, options.CursorPath, secrets,
            handler, options.Proxy, clock, SendsPerMinute, PollsPerMinute, wait) => this.options = options;

    static TelegramRoomsOptions Checked(TelegramRoomsOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.BotId <= 0 || options.CreatorId <= 0 || options.BotId == options.CreatorId) throw new ArgumentException("Invalid Telegram Rooms enrollment");
        return options;
    }

    internal static long? BotIdOf(string token) =>
        Token.Match(token) is { Success: true } m && long.TryParse(m.Groups[1].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;

    private protected override string? ValidCredential(string value) =>
        BotIdOf(value) is not { } bot ? "format" : bot != options.BotId ? "identity" : null;

    Uri Method(string token, string method) => new(Endpoint + "/bot" + token + "/" + method, UriKind.Absolute);

    // Maps a non-success reply. delivery: a send, where only an explicit refusal means "not sent".
    ChannelTransportException Failure(HttpReply reply, string token, bool delivery)
    {
        long? retry = null;
        if (reply.Body.Length > 0)
            try
            {
                using var doc = JsonDocument.Parse(reply.Body, Strict);
                if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("parameters", out var p)) retry = Integer(p, "retry_after");
            }
            catch (JsonException) { }
        return reply.Status switch
        {
            401 or 404 => Reject(token),
            409 => Throttle(TransportFault.PollConflict, ConflictCooldown),
            429 => Throttle(TransportFault.RateLimited, retry is long s ? ChannelHttp.Bound(s) : reply.RetryAfter is { } h ? ChannelHttp.Bound((long)h.TotalSeconds) : TimeSpan.FromSeconds(30)),
            >= 500 => new(delivery ? TransportFault.UncertainDelivery : TransportFault.ProviderUnavailable),
            400 or 403 => new(delivery ? TransportFault.Refused : TransportFault.Malformed),
            _ => new(delivery ? TransportFault.UncertainDelivery : TransportFault.Malformed),
        };
    }

    static JsonElement? Result(JsonDocument doc) =>
        doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True &&
        doc.RootElement.TryGetProperty("result", out var result) ? result : null;

    private protected override async Task<bool> VerifyAsync(string token, CancellationToken cancellation)
    {
        Recheck(token);
        using var request = ChannelHttp.Json(HttpMethod.Post, Method(token, "getMe"), "{}"u8.ToArray());
        var reply = await ChannelHttp.Exchange(http, request, MaxReplyBytes, Deadline(TimeSpan.FromSeconds(15)), cancellation, delivery: false).ConfigureAwait(false);
        if (reply.Status != 200) throw Failure(reply, token, delivery: false);
        using var doc = Parse(reply.Body, delivery: false);
        if (Result(doc) is not { ValueKind: JsonValueKind.Object } bot) throw new ChannelTransportException(TransportFault.Malformed);
        if (Integer(bot, "id") != options.BotId || !bot.TryGetProperty("is_bot", out var isBot) || isBot.ValueKind != JsonValueKind.True)
            throw Throttle(TransportFault.IdentityMismatch, ConflictCooldown);
        return true;
    }

    private protected override async Task<PollResult> PollAsync(string token, long? offset, CancellationToken cancellation)
    {
        var query = new Dictionary<string, object> { ["limit"] = BatchLimit, ["timeout"] = PollSeconds, ["allowed_updates"] = new[] { "message" } };
        if (offset is long from) query["offset"] = from;
        Recheck(token);
        using var request = ChannelHttp.Json(HttpMethod.Post, Method(token, "getUpdates"), JsonSerializer.SerializeToUtf8Bytes(query));
        var reply = await ChannelHttp.Exchange(http, request, MaxPollBytes, Deadline(TimeSpan.FromSeconds(PollSeconds + 15)), cancellation, delivery: false).ConfigureAwait(false);
        if (reply.Status != 200) throw Failure(reply, token, delivery: false);
        using var doc = Parse(reply.Body, delivery: false);
        if (Result(doc) is not { ValueKind: JsonValueKind.Array } updates || updates.GetArrayLength() > BatchLimit)
            throw new ChannelTransportException(TransportFault.Malformed);
        var events = new List<InboundEvent>();
        long? last = null;
        bool reset = false;
        foreach (var update in updates.EnumerateArray())
        {
            // Every update has an ID; they strictly increase. Anything else is not the Bot API and moves nothing.
            if (Integer(update, "update_id") is not long id || id <= 0 || last is long prior && id <= prior)
                throw new ChannelTransportException(TransportFault.Malformed);
            last = id;
            // Below the committed position. Confirmed updates are deleted by the Bot API, so this is a restarted sequence
            // (random IDs after a week without updates) or the queue head served for an offset "in the future". The
            // update is delivered, the worker's durable per-message claims and freshness window refuse anything already
            // handled, and the cursor is re-seated to this batch so the transport never wedges.
            if (offset is long committed && id < committed) reset = true;
            if (Event(update) is { } built) events.Add(built);
        }
        return new(events, last is long top ? top + 1 : offset, false, reset);
    }

    // A direct, unforwarded private text from a human user, with its IDs; null for anything else. No creator check here.
    internal static (long Update, long Message, long Sender, long Date, string Text)? Direct(JsonElement update)
    {
        try { return Checked(update); }
        catch (InvalidOperationException) { return null; }
    }

    static (long Update, long Message, long Sender, long Date, string Text)? Checked(JsonElement update)
    {
        if (update.ValueKind != JsonValueKind.Object || Integer(update, "update_id") is not long updateId || update.GetRawText().Length > MaxEventBytes ||
            update.EnumerateObject().Count() != 2 || !update.TryGetProperty("message", out var m) ||
            m.ValueKind != JsonValueKind.Object || Indirect.Any(name => m.TryGetProperty(name, out _)) ||
            Integer(m, "message_id") is not long messageId || messageId <= 0 || Integer(m, "date") is not long date ||
            !m.TryGetProperty("from", out var from) || from.ValueKind != JsonValueKind.Object || !m.TryGetProperty("chat", out var chat) ||
            chat.ValueKind != JsonValueKind.Object || Text(chat, "type") != "private" ||
            chat.TryGetProperty("is_direct_messages", out _) || chat.TryGetProperty("is_forum", out _) ||
            !from.TryGetProperty("is_bot", out var bot) || bot.ValueKind != JsonValueKind.False ||
            Integer(from, "id") is not long sender || sender <= 0 || Integer(chat, "id") is not long chatId || chatId != sender ||
            Text(m, "text") is not { Length: >= 1 and <= MaxText } text) return null;
        return (updateId, messageId, sender, date, text);
    }

    // The verified event, rebuilt from checked fields; or null (counted) when the update is not one.
    InboundEvent? Event(JsonElement update)
    {
        if (Direct(update) is not { } d) { CountSkipped(); return null; }
        if (d.Sender != options.CreatorId) { CountForeign(); return null; }
        if (!Fresh(d.Date)) { CountSkipped(); return null; }
        byte[] canonical = JsonSerializer.SerializeToUtf8Bytes(new
        {
            update_id = d.Update,
            message = new { message_id = d.Message, from = new { id = d.Sender, is_bot = false }, chat = new { id = d.Sender, type = "private" }, date = d.Date,
                text = d.Text }
        });
        return new(canonical, Verified: true);
    }

    private protected override async Task DeliverAsync(string token, string text, CancellationToken cancellation)
    {
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(new
        {
            chat_id = options.CreatorId, text, link_preview_options = new { is_disabled = true }, protect_content = true
        });
        for (int attempt = 0; ; attempt++)
        {
            Recheck(token);
            using var request = ChannelHttp.Json(HttpMethod.Post, Method(token, "sendMessage"), body);
            var reply = await ChannelHttp.Exchange(http, request, MaxReplyBytes, Deadline(TimeSpan.FromSeconds(30)), cancellation, delivery: true).ConfigureAwait(false);
            if (reply.Status == 200)
            {
                using var doc = Parse(reply.Body, delivery: true);
                if (Result(doc) is { ValueKind: JsonValueKind.Object } message && Integer(message, "message_id") is > 0 &&
                    message.TryGetProperty("chat", out var chat) && Integer(chat, "id") == options.CreatorId) return;
                throw new ChannelTransportException(TransportFault.UncertainDelivery);
            }
            // 429 is flood control: Telegram did not accept the message. Wait as told, once, if that is short.
            if (reply.Status == 429 && attempt == 0 && RetryDelay(reply) is { } delay && await RetryAllowed(delay, cancellation).ConfigureAwait(false))
                continue;
            throw Failure(reply, token, delivery: true);
        }
    }

    static TimeSpan? RetryDelay(HttpReply reply)
    {
        try
        {
            using var doc = JsonDocument.Parse(reply.Body, Strict);
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("parameters", out var p) &&
                Integer(p, "retry_after") is long s) return ChannelHttp.Bound(s);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { }
        return reply.RetryAfter is { } header && header > TimeSpan.Zero ? header : null;
    }
}
