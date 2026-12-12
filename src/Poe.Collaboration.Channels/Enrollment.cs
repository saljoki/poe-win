using System.Collections.Immutable;
using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace Poe.Collaboration.Channels;

// A one-time code shown only on the host's local console. The creator sends it from their phone to the new Rooms bot or
// agent, which binds that sender. It is never logged and expires.
public sealed record EnrollmentChallenge(string Code, DateTimeOffset IssuedUtc, DateTimeOffset ExpiresUtc)
{
    int spent;
    public override string ToString() => "EnrollmentChallenge(redacted)";
    // Single use: the first successful match spends the code, and a spent code binds nothing again.
    internal bool Spent => Volatile.Read(ref spent) == 1;
    internal bool Spend() => Interlocked.Exchange(ref spent, 1) == 0;
}

// Lanes a Rooms enrollment must never reuse: SHA-256 digests (ChannelSecret.Digest) of the alert bot token and the chat
// agent key, and the numeric IDs of the alert bot and chat agent where the host knows them.
public sealed record ReservedLanes(ImmutableArray<string> CredentialDigests, ImmutableArray<string> AccountIds)
{
    public static readonly ReservedLanes None = new([], []);
    internal bool Holds(string? digest, string? accountId) =>
        (digest is not null && !CredentialDigests.IsDefault && CredentialDigests.Contains(digest, StringComparer.Ordinal)) ||
        (accountId is not null && !AccountIds.IsDefault && AccountIds.Contains(accountId, StringComparer.Ordinal));
}

// What the host keeps (protected configuration, no credential) to build the transport: the bot or agent ID, the bound
// creator and when. The cursor is seeded past the enrollment message.
public sealed record ChannelEnrollmentRecord(ChatChannel Channel, string Account, string AccountId, string CreatorId, DateTimeOffset BoundUtc, long InitialOffset)
{
    public TelegramRoomsOptions Telegram(string cursorPath, Uri? proxy = null) =>
        Channel == ChatChannel.Telegram ? new(Account, long.Parse(AccountId, NumberStyles.None, CultureInfo.InvariantCulture),
            long.Parse(CreatorId, NumberStyles.None, CultureInfo.InvariantCulture), cursorPath, proxy)
        : throw new InvalidOperationException("Not a Telegram enrollment");

    public WhatsAppRoomsOptions WhatsApp(string cursorPath, Uri? proxy = null) =>
        Channel == ChatChannel.WhatsApp ? new(Account, AccountId, CreatorId, cursorPath, proxy) : throw new InvalidOperationException("Not a WhatsApp enrollment");
}

public enum EnrollmentStatus { Stored, Bound, Revoked, Expired, Refused, CredentialRejected, Unavailable }
// Reason is a fixed code. No credential, creator address, provider text or exception detail.
public sealed record EnrollmentOutcome(EnrollmentStatus Status, string Reason, ChannelEnrollmentRecord? Record = null);

/// <summary>
/// Operator tooling for a Rooms channel: store a separate credential, bind the creator with a local one-time code, and
/// revoke. Each step is explicit and run by the local operator (C27 exposes them as commands); nothing here starts a
/// route. Binding talks to the provider and is part of the live pilot only; offline it runs against HTTP fakes.
/// </summary>
public static class ChannelEnrollment
{
    public static readonly TimeSpan ChallengeLifetime = TimeSpan.FromMinutes(10);
    const string Alphabet = "ABCDEFGHJKMNPQRSTVWXYZ23456789";

    public static EnrollmentChallenge Challenge(TimeProvider? clock = null)
    {
        var now = (clock ?? TimeProvider.System).GetUtcNow();
        Span<char> code = stackalloc char[10];
        for (int i = 0; i < code.Length; i++) code[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
        return new("ROOMS-" + new string(code[..5]) + "-" + new string(code[5..]), now, now + ChallengeLifetime);
    }

    // Constant time over the normalised text; a length difference reveals only the length.
    static bool Matches(EnrollmentChallenge challenge, string text) =>
        CryptographicOperations.FixedTimeEquals(System.Text.Encoding.UTF8.GetBytes(text.Trim().ToUpperInvariant()),
            System.Text.Encoding.UTF8.GetBytes(challenge.Code));

    /// <summary>Validates and stores a new Rooms credential. Refuses a reserved lane's credential or bot.</summary>
    public static EnrollmentOutcome StoreCredential(ChannelSecretName name, ChannelSecret credential, IChannelSecretStore store, ReservedLanes reserved)
    {
        ArgumentNullException.ThrowIfNull(name); ArgumentNullException.ThrowIfNull(credential);
        ArgumentNullException.ThrowIfNull(store); ArgumentNullException.ThrowIfNull(reserved);
        if (!name.Valid()) return new(EnrollmentStatus.Refused, "invalid-name");
        string value;
        try { value = credential.Reveal(); } catch (ObjectDisposedException) { return new(EnrollmentStatus.Refused, "credential-format"); }
        string? accountId = null;
        if (name.Channel == ChatChannel.Telegram)
        {
            if (TelegramRoomsTransport.BotIdOf(value) is not long bot) return new(EnrollmentStatus.Refused, "credential-format");
            accountId = ChannelHttp.Invariant(bot);
        }
        else if (!WhatsAppRoomsTransport.ValidKey(value)) return new(EnrollmentStatus.Refused, "credential-format");
        if (reserved.Holds(credential.Digest(), accountId)) return new(EnrollmentStatus.Refused, "reserved-lane");
        try { store.Write(name, credential); }
        catch (Exception e) when (e is not OutOfMemoryException) { return new(EnrollmentStatus.Unavailable, "store-failed"); }
        return new(EnrollmentStatus.Stored, "stored");
    }

    /// <summary>
    /// Removes the credential and the polling cursor. Stop the route first. Provider-side revocation is a separate
    /// operator step (Telegram: BotFather /revoke or /deletebot; WhatsApp: regenerate the agent's API key or delete the agent).
    /// </summary>
    public static EnrollmentOutcome Revoke(ChannelSecretName name, IChannelSecretStore store, string cursorPath)
    {
        ArgumentNullException.ThrowIfNull(name); ArgumentNullException.ThrowIfNull(store);
        bool removed;
        try { removed = store.Delete(name); }
        catch (Exception e) when (e is not OutOfMemoryException) { return new(EnrollmentStatus.Unavailable, "store-failed"); }
        try { TransportCursor.Delete(cursorPath); }
        catch (Exception e) when (e is not OutOfMemoryException) { return new(EnrollmentStatus.Unavailable, "cursor-failed"); }
        return new(EnrollmentStatus.Revoked, removed ? "revoked" : "no-credential");
    }

    sealed class Session : IDisposable
    {
        internal readonly ChannelSender Http;
        internal readonly TimeProvider Clock;
        internal Session(HttpMessageHandler? handler, Uri? proxy, TimeProvider? clock)
        {
            Http = handler is null ? new(ChannelHttp.CreateHandler(proxy), true) : new(handler, false);
            Clock = clock ?? TimeProvider.System;
        }
        public void Dispose() => Http.Dispose();
    }

    // The enrollment credential is pinned at entry: before every later provider request, and again before the challenge is
    // spent and the cursor seeded, the store must still hold exactly that credential. Deletion or rotation ends binding.
    static void Pinned(IChannelSecretStore store, ChannelSecretName name, string? digest)
    {
        bool same;
        try
        {
            using var secret = store.Read(name);
            same = secret is not null && digest is not null && secret.Digest() == digest;
        }
        catch (Exception e) when (e is not OutOfMemoryException) { same = false; }
        if (!same) throw new CredentialChanged();
    }

    sealed class CredentialChanged : Exception;

    static string? Read(IChannelSecretStore store, ChannelSecretName name, out string? digest)
    {
        digest = null;
        try
        {
            using var secret = store.Read(name);
            if (secret is null) return null;
            digest = secret.Digest();
            return secret.Reveal();
        }
        catch (Exception e) when (e is not OutOfMemoryException) { return null; }
    }

    // Seeds a fresh cursor. An enrollment never overwrites an existing position: revoke first.
    static EnrollmentOutcome Seed(string cursorPath, ChatChannel channel, string account, ChannelEnrollmentRecord record)
    {
        try
        {
            using var cursor = TransportCursor.Open(cursorPath, channel, account);
            if (cursor.Offset is not null) return new(EnrollmentStatus.Refused, "cursor-exists");
            cursor.Advance(record.InitialOffset);
        }
        catch (Exception e) when (e is not OutOfMemoryException) { return new(EnrollmentStatus.Unavailable, "cursor-failed"); }
        return new(EnrollmentStatus.Bound, "bound", record);
    }

    static EnrollmentOutcome Fault(ChannelTransportException e) => e.Fault switch
    {
        TransportFault.CredentialRejected => new(EnrollmentStatus.CredentialRejected, "credential-rejected"),
        TransportFault.IdentityMismatch => new(EnrollmentStatus.Refused, "identity-mismatch"),
        TransportFault.PollConflict => new(EnrollmentStatus.Unavailable, "poll-conflict"),
        _ => new(EnrollmentStatus.Unavailable, "provider-unavailable"),
    };

    static TimeSpan Remaining(EnrollmentChallenge challenge, TimeProvider clock) => challenge.ExpiresUtc - clock.GetUtcNow();

    /// <summary>
    /// Confirms the stored token is the Rooms bot (getMe), then long-polls until a private text equal to the code arrives,
    /// and binds its sender. Run with the Rooms route stopped. The cursor is seeded past the code message.
    /// </summary>
    public static async Task<EnrollmentOutcome> BindTelegramAsync(string account, EnrollmentChallenge challenge, string cursorPath, IChannelSecretStore store,
        ReservedLanes reserved, HttpMessageHandler? handler = null, Uri? proxy = null, TimeProvider? clock = null, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(challenge); ArgumentNullException.ThrowIfNull(reserved);
        var name = new ChannelSecretName(ChatChannel.Telegram, account);
        if (!name.Valid()) return new(EnrollmentStatus.Refused, "invalid-name");
        if (challenge.Spent) return new(EnrollmentStatus.Refused, "challenge-used");
        using var session = new Session(handler, proxy, clock);
        if (Read(store, name, out var digest) is not { } token || TelegramRoomsTransport.BotIdOf(token) is not long bot)
            return new(EnrollmentStatus.Refused, "credential-unavailable");
        if (reserved.Holds(digest, ChannelHttp.Invariant(bot))) return new(EnrollmentStatus.Refused, "reserved-lane");
        Uri Method(string method) => new(TelegramRoomsTransport.Endpoint + "/bot" + token + "/" + method);
        async Task<JsonElement> Call(string method, object body, int seconds)
        {
            Pinned(store, name, digest);
            using var request = ChannelHttp.Json(HttpMethod.Post, Method(method), JsonSerializer.SerializeToUtf8Bytes(body));
            var reply = await ChannelHttp.Exchange(session.Http, request, TelegramRoomsTransport.MaxPollBytes, TimeSpan.FromSeconds(seconds + 15), cancellation, false);
            if (reply.Status is 401 or 404) throw new ChannelTransportException(TransportFault.CredentialRejected);
            if (reply.Status == 409) throw new ChannelTransportException(TransportFault.PollConflict);
            if (reply.Status != 200) throw new ChannelTransportException(TransportFault.ProviderUnavailable);
            using var doc = RoomsTransport.Parse(reply.Body, false);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True ||
                !doc.RootElement.TryGetProperty("result", out var result)) throw new ChannelTransportException(TransportFault.Malformed);
            return result.Clone();
        }
        try
        {
            var me = await Call("getMe", new { }, 0);
            if (RoomsTransport.Integer(me, "id") != bot || !me.TryGetProperty("is_bot", out var isBot) || isBot.ValueKind != JsonValueKind.True)
                return new(EnrollmentStatus.Refused, "identity-mismatch");
            long? offset = null;
            while (Remaining(challenge, session.Clock) > TimeSpan.Zero)
            {
                int seconds = (int)Math.Clamp(Remaining(challenge, session.Clock).TotalSeconds, 1, RoomsTransport.PollSeconds);
                var query = new Dictionary<string, object> { ["limit"] = RoomsTransport.BatchLimit, ["timeout"] = seconds, ["allowed_updates"] = new[] { "message" } };
                if (offset is long o) query["offset"] = o;
                var updates = await Call("getUpdates", query, seconds);
                if (updates.ValueKind != JsonValueKind.Array) return new(EnrollmentStatus.Unavailable, "provider-unavailable");
                foreach (var update in updates.EnumerateArray())
                {
                    if (RoomsTransport.Integer(update, "update_id") is not long id) return new(EnrollmentStatus.Unavailable, "provider-unavailable");
                    offset = Math.Max(offset ?? 0, id + 1);
                    if (TelegramRoomsTransport.Direct(update) is not { } d || !Matches(challenge, d.Text) ||
                        d.Date < challenge.IssuedUtc.ToUnixTimeSeconds() - RoomChannel.MaxSkewSeconds || d.Date > challenge.ExpiresUtc.ToUnixTimeSeconds()) continue;
                    if (d.Sender == bot || reserved.Holds(null, ChannelHttp.Invariant(d.Sender))) return new(EnrollmentStatus.Refused, "creator-invalid");
                    // The code may have expired while the response or receipt was outstanding.
                    if (Remaining(challenge, session.Clock) <= TimeSpan.Zero) return new(EnrollmentStatus.Expired, "expired");
                    Pinned(store, name, digest);
                    if (!challenge.Spend()) return new(EnrollmentStatus.Refused, "challenge-used");
                    var record = new ChannelEnrollmentRecord(ChatChannel.Telegram, account, ChannelHttp.Invariant(bot), ChannelHttp.Invariant(d.Sender),
                        session.Clock.GetUtcNow(), id + 1);
                    return Seed(cursorPath, ChatChannel.Telegram, account, record);
                }
            }
            return new(EnrollmentStatus.Expired, "expired");
        }
        catch (ChannelTransportException e) { return Fault(e); }
        catch (CredentialChanged) { return new(EnrollmentStatus.Refused, "credential-changed"); }
        catch (InvalidOperationException) { return new(EnrollmentStatus.Unavailable, "provider-unavailable"); }
    }

    /// <summary>
    /// Long-polls the stored Rooms agent until a text equal to the code arrives, confirms with the provider that its sender
    /// is the agent's creator (a read receipt is refused with 403 for anyone else), and binds that identifier. Every
    /// response must come from one agent, which must not be a reserved lane. Run with the Rooms route stopped.
    /// </summary>
    public static async Task<EnrollmentOutcome> BindWhatsAppAsync(string account, EnrollmentChallenge challenge, string cursorPath, IChannelSecretStore store,
        ReservedLanes reserved, HttpMessageHandler? handler = null, Uri? proxy = null, TimeProvider? clock = null, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(challenge); ArgumentNullException.ThrowIfNull(reserved);
        var name = new ChannelSecretName(ChatChannel.WhatsApp, account);
        if (!name.Valid()) return new(EnrollmentStatus.Refused, "invalid-name");
        if (challenge.Spent) return new(EnrollmentStatus.Refused, "challenge-used");
        using var session = new Session(handler, proxy, clock);
        if (Read(store, name, out var digest) is not { } key || !WhatsAppRoomsTransport.ValidKey(key)) return new(EnrollmentStatus.Refused, "credential-unavailable");
        if (reserved.Holds(digest, null)) return new(EnrollmentStatus.Refused, "reserved-lane");
        string? agent = null;
        try
        {
            long offset = 0;
            while (Remaining(challenge, session.Clock) > TimeSpan.Zero)
            {
                int seconds = (int)Math.Clamp(Remaining(challenge, session.Clock).TotalSeconds, 1, RoomsTransport.PollSeconds);
                Pinned(store, name, digest);
                using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(string.Create(CultureInfo.InvariantCulture,
                    $"{WhatsAppRoomsTransport.Endpoint}/updates?offset={offset}&limit={RoomsTransport.BatchLimit}&timeout={seconds}")));
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
                var reply = await ChannelHttp.Exchange(session.Http, request, WhatsAppRoomsTransport.MaxPollBytes, TimeSpan.FromSeconds(seconds + 15), cancellation, false);
                if (reply.Status == 204) continue;
                if (Rejected(reply)) return new(EnrollmentStatus.CredentialRejected, "credential-rejected");
                if (reply.Status == 409) return new(EnrollmentStatus.Unavailable, "poll-conflict");
                if (reply.Status != 200) return new(EnrollmentStatus.Unavailable, "provider-unavailable");
                using var doc = RoomsTransport.Parse(reply.Body, false);
                var root = doc.RootElement;
                if (RoomsTransport.Text(root, "object") != WhatsAppRoomsTransport.Platform || RoomsTransport.Integer(root, "next_offset") is not long next ||
                    next < offset || !root.TryGetProperty("entry", out var entries) || entries.ValueKind != JsonValueKind.Array || entries.GetArrayLength() != 1 ||
                    RoomsTransport.Text(entries[0], "id") is not { } id || !entries[0].TryGetProperty("changes", out var changes) ||
                    changes.ValueKind != JsonValueKind.Array || changes.GetArrayLength() != 1 || !changes[0].TryGetProperty("value", out var value) ||
                    !value.TryGetProperty("messages", out var messages) || messages.ValueKind != JsonValueKind.Array)
                    return new(EnrollmentStatus.Unavailable, "provider-unavailable");
                if (agent is not null && agent != id || !id.All(char.IsAsciiDigit) || id.Length is 0 or > 19) return new(EnrollmentStatus.Refused, "identity-mismatch");
                agent = id;
                if (reserved.Holds(null, agent)) return new(EnrollmentStatus.Refused, "reserved-lane");
                foreach (var message in messages.EnumerateArray())
                {
                    if (WhatsAppRoomsTransport.Direct(message) is not { } d || !Matches(challenge, d.Text) ||
                        !long.TryParse(d.Stamp, NumberStyles.None, CultureInfo.InvariantCulture, out var at) ||
                        at < challenge.IssuedUtc.ToUnixTimeSeconds() - RoomChannel.MaxSkewSeconds || at > challenge.ExpiresUtc.ToUnixTimeSeconds()) continue;
                    if (WhatsAppRoomsTransport.ParticipantDigits(d.From) is not { } creator) return new(EnrollmentStatus.Refused, "creator-unsupported");
                    // Provider confirmation: a read receipt succeeds only for a message the agent's creator sent.
                    Pinned(store, name, digest);
                    using var receipt = ChannelHttp.Json(HttpMethod.Post, new Uri(WhatsAppRoomsTransport.Endpoint + "/statuses"),
                        JsonSerializer.SerializeToUtf8Bytes(new { messaging_product = WhatsAppRoomsTransport.Product, status = "read", message_id = d.Id }));
                    receipt.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
                    var confirmed = await ChannelHttp.Exchange(session.Http, receipt, WhatsAppRoomsTransport.MaxReplyBytes, TimeSpan.FromSeconds(30), cancellation, false);
                    if (confirmed.Status == 403) continue;
                    if (Rejected(confirmed)) return new(EnrollmentStatus.CredentialRejected, "credential-rejected");
                    if (confirmed.Status != 200 || !Succeeded(confirmed.Body)) return new(EnrollmentStatus.Unavailable, "creator-unconfirmed");
                    // The code may have expired while the response or receipt was outstanding.
                    if (Remaining(challenge, session.Clock) <= TimeSpan.Zero) return new(EnrollmentStatus.Expired, "expired");
                    Pinned(store, name, digest);
                    if (!challenge.Spend()) return new(EnrollmentStatus.Refused, "challenge-used");
                    var record = new ChannelEnrollmentRecord(ChatChannel.WhatsApp, account, agent, creator, session.Clock.GetUtcNow(), next);
                    return Seed(cursorPath, ChatChannel.WhatsApp, account, record);
                }
                offset = next;
            }
            return new(EnrollmentStatus.Expired, "expired");
        }
        catch (ChannelTransportException e) { return Fault(e); }
        catch (CredentialChanged) { return new(EnrollmentStatus.Refused, "credential-changed"); }
        catch (InvalidOperationException) { return new(EnrollmentStatus.Unavailable, "provider-unavailable"); }
    }

    static bool Rejected(HttpReply reply)
    {
        if (reply.Status == 401) return true;
        if (reply.Status != 400 || reply.Body.Length == 0) return false;
        try
        {
            using var doc = JsonDocument.Parse(reply.Body, RoomsTransport.Strict);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("error", out var error) &&
                   RoomsTransport.Integer(error, "code") is 100 or 190;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { return false; }
    }

    static bool Succeeded(byte[] body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body, RoomsTransport.Strict);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("success", out var ok) && ok.ValueKind == JsonValueKind.True;
        }
        catch (JsonException) { return false; }
    }
}
