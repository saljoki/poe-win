using System.Text.Json;

namespace Poe.Collaboration.Channels;

// Reset: the provider restarted its sequence below the committed position. Next then re-seats the cursor.
internal readonly record struct PollResult(IReadOnlyList<InboundEvent> Events, long? Next, bool IdentityConfirmed, bool Reset = false);

/// <summary>
/// The shared discipline of the two authenticated Rooms transports. One poll at a time; the polling position is
/// committed only when the worker asks for the next batch, so a batch interrupted by a crash is fetched again and the
/// worker's durable claims refuse anything already handled. The credential is read from the host's secret store on every
/// request (a deleted credential stops the transport at once) and a credential the provider rejected is not presented
/// again until it changes. Every outbound send is serialised, locally rate limited, refused before any request during a
/// provider cooldown and attempted at most twice, the second time only after the provider stated that the first was not
/// accepted. Nothing here logs; health carries counters and fixed codes only.
/// </summary>
public abstract class RoomsTransport : IChannelTransport, IDisposable
{
    internal const int BatchLimit = 16, PollSeconds = 20, MaxEventBytes = 32768, MaxText = 4096;
    internal static readonly TimeSpan InlineRetry = TimeSpan.FromSeconds(2), ConflictCooldown = TimeSpan.FromSeconds(60);
    internal static readonly JsonDocumentOptions Strict = new() { MaxDepth = 64, AllowDuplicateProperties = false };

    private protected readonly TimeProvider clock;
    private protected readonly ChannelSender http;
    readonly IChannelSecretStore secrets;
    readonly ChannelSecretName secretName;
    readonly TransportCursor cursor;
    readonly SemaphoreSlim receiveGate = new(1), sendGate = new(1);
    readonly RateWindow sends, polls;
    private protected readonly Func<TimeSpan, CancellationToken, Task> wait;
    readonly object state = new();
    long? pending;
    bool pendingReset;
    string? verified;
    // Every credential the provider rejected during this enrollment. Only a new enrollment (a new transport) clears it.
    readonly HashSet<string> rejected = new(StringComparer.Ordinal);
    DateTimeOffset cooldownUntil;
    TransportFault cooldownFault, lastFault;
    DateTimeOffset? lastPoll;
    long pollCount, eventCount, foreign, skipped, sent, sendFailures, resets;
    volatile bool disposed;

    private protected RoomsTransport(ChatChannel channel, string account, string creator, ChannelSecretName secret, string cursorPath,
        IChannelSecretStore secrets, HttpMessageHandler? handler, Uri? proxy, TimeProvider? clock, int sendsPerMinute, int pollsPerMinute,
        Func<TimeSpan, CancellationToken, Task>? wait)
    {
        ArgumentNullException.ThrowIfNull(secret);
        this.secrets = secrets ?? throw new ArgumentNullException(nameof(secrets));
        if (!secret.Valid() || secret.Channel != channel || secret.Account != account) throw new ArgumentException("The credential name is not this enrollment's");
        if (creator is not { Length: >= 1 and <= 19 } || creator[0] == '0' || !creator.All(char.IsAsciiDigit)) throw new ArgumentException("Invalid enrolled creator");
        Channel = channel; Account = account; Creator = creator; secretName = secret;
        this.clock = clock ?? TimeProvider.System;
        this.wait = wait ?? ((delay, token) => Task.Delay(delay, this.clock, token));
        sends = new(sendsPerMinute, TimeSpan.FromMinutes(1), this.clock);
        polls = new(pollsPerMinute, TimeSpan.FromMinutes(1), this.clock);
        // An injected handler (offline fakes) is left to its owner; the production handler is owned and locked down.
        http = handler is null ? new ChannelSender(ChannelHttp.CreateHandler(proxy), owned: true) : new ChannelSender(handler, owned: false);
        try { cursor = TransportCursor.Open(cursorPath, channel, account); }
        catch { http.Dispose(); throw; }
    }

    public ChatChannel Channel { get; }
    public string Account { get; }
    // The enrolled creator's numeric ID: the Destination.Creator for this route. Nonsecret, but never logged.
    public string Creator { get; }
    // Anything that can reach a provider is live and runs only behind channels.live.
    public bool Live => true;
    // The route destination this transport serves: ChannelRoute.Destination must be exactly this.
    public Destination Destination => new(Channel, Account, Creator);
    public long? Offset => cursor.Offset;
    // Offline checks shorten request deadlines; production uses the fixed values.
    internal TimeSpan? RequestTimeout { get; set; }
    private protected TimeSpan Deadline(TimeSpan normal) => RequestTimeout ?? normal;

    public TransportHealth Health
    {
        get
        {
            lock (state)
                return new(Channel, lastFault, lastPoll, cooldownUntil > clock.GetUtcNow() ? cooldownUntil : null, pollCount, eventCount, foreign,
                    skipped, sent, sendFailures, resets);
        }
    }

    private protected abstract string? ValidCredential(string value);
    private protected abstract Task<bool> VerifyAsync(string credential, CancellationToken cancellation);
    private protected abstract Task<PollResult> PollAsync(string credential, long? offset, CancellationToken cancellation);
    private protected abstract Task DeliverAsync(string credential, string text, CancellationToken cancellation);

    private protected void CountForeign() { lock (state) foreign++; }
    private protected void CountSkipped() { lock (state) skipped++; }

    // Records a provider instruction to stay away, and the exception to throw now.
    private protected ChannelTransportException Throttle(TransportFault fault, TimeSpan delay)
    {
        lock (state)
        {
            var until = clock.GetUtcNow() + delay;
            if (until > cooldownUntil) { cooldownUntil = until; cooldownFault = fault; }
        }
        return new(fault);
    }

    // The provider rejected this credential: never present it again. A different credential clears this.
    private protected ChannelTransportException Reject(string credential)
    {
        lock (state) rejected.Add(Digest(credential));
        return new(TransportFault.CredentialRejected);
    }

    static string Digest(string credential)
    {
        using var secret = new ChannelSecret(credential);
        return secret.Digest();
    }

    void Gate()
    {
        if (disposed) throw new ChannelTransportException(TransportFault.Closed);
        lock (state)
            if (clock.GetUtcNow() < cooldownUntil) throw new ChannelTransportException(cooldownFault);
    }

    // The current credential, validated locally. Never cached, so revocation is immediate.
    (string Value, string Digest) Credential()
    {
        ChannelSecret? secret;
        try { secret = secrets.Read(secretName); }
        catch (Exception e) when (e is not OutOfMemoryException) { throw new ChannelTransportException(TransportFault.CredentialUnavailable); }
        if (secret is null) throw new ChannelTransportException(TransportFault.CredentialUnavailable);
        using (secret)
        {
            string value;
            try { value = secret.Reveal(); }
            catch (ObjectDisposedException) { throw new ChannelTransportException(TransportFault.CredentialUnavailable); }
            if (ValidCredential(value) is { } refused)
                throw new ChannelTransportException(refused == "identity" ? TransportFault.IdentityMismatch : TransportFault.CredentialUnavailable);
            string digest = secret.Digest();
            lock (state)
                if (rejected.Contains(digest)) throw new ChannelTransportException(TransportFault.CredentialRejected);
            return (value, digest);
        }
    }

    // Immediately before every outbound request, including a retry: the transport is open, no cooldown is running, this
    // credential was never rejected and the store still holds exactly it. Otherwise the operation ends without a request
    // under either the old or the new credential.
    private protected void Recheck(string credential)
    {
        Gate();
        string digest = Digest(credential);
        lock (state)
            if (rejected.Contains(digest)) throw new ChannelTransportException(TransportFault.CredentialRejected);
        if (!Current(digest)) throw new ChannelTransportException(TransportFault.CredentialUnavailable);
    }

    // True while the store still holds exactly this credential.
    bool Current(string digest)
    {
        try
        {
            using var secret = secrets.Read(secretName);
            return secret is not null && secret.Digest() == digest;
        }
        catch (Exception e) when (e is not OutOfMemoryException) { return false; }
    }

    void Note(TransportFault fault) { lock (state) lastFault = fault; }

    public async Task<IReadOnlyList<InboundEvent>> ReceiveAsync(CancellationToken cancellation)
    {
        // A second concurrent poll would make the provider drop one of them (Telegram and WhatsApp answer 409).
        if (!receiveGate.Wait(0)) throw new ChannelTransportException(TransportFault.PollConflict);
        try
        {
            Gate();
            if (!polls.TryAcquire()) throw new ChannelTransportException(TransportFault.RateLimited);
            var (credential, digest) = Credential();
            // The worker asks again only after handling the previous batch: that batch is now safe to confirm.
            if (pending is long next)
            {
                try
                {
                    if (pendingReset) cursor.Reseat(next);
                    else cursor.Advance(next);
                }
                catch (Exception e) when (e is not OutOfMemoryException) { throw new ChannelTransportException(TransportFault.StateUnavailable); }
                pending = null; pendingReset = false;
            }
            bool confirmed = verified == digest || await VerifyAsync(credential, cancellation).ConfigureAwait(false);
            lock (state) pollCount++;
            PollResult result;
            // A provider body the parser did not anticipate is a malformed response, never a raw exception.
            try { result = await PollAsync(credential, cursor.Offset, cancellation).ConfigureAwait(false); }
            catch (InvalidOperationException) { throw new ChannelTransportException(TransportFault.Malformed); }
            // Revoked or rotated while the poll was in flight: nothing from it is delivered or confirmed.
            if (!Current(digest)) throw new ChannelTransportException(TransportFault.CredentialUnavailable);
            if (result.Reset) { pendingReset = true; lock (state) resets++; }
            if (result.Next is long position && position != cursor.Offset) pending = position;
            if (confirmed || result.IdentityConfirmed) verified = digest;
            lock (state) { eventCount += result.Events.Count; lastPoll = clock.GetUtcNow(); lastFault = TransportFault.None; }
            return result.Events;
        }
        catch (ChannelTransportException e) { Note(e.Fault); throw; }
        finally { receiveGate.Release(); }
    }

    public async Task SendAsync(string creator, string text, CancellationToken cancellation)
    {
        await sendGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            Gate();
            // Only the enrolled creator, only plain text within the provider's limit.
            if (creator != Creator || string.IsNullOrWhiteSpace(text) || text.Length > MaxText) throw new ChannelTransportException(TransportFault.Refused);
            var (credential, digest) = Credential();
            // Only through an account whose identity a poll has confirmed for this exact credential.
            if (verified != digest) throw new ChannelTransportException(TransportFault.IdentityMismatch);
            if (!sends.TryAcquire()) throw new ChannelTransportException(TransportFault.RateLimited);
            try { await DeliverAsync(credential, text, cancellation).ConfigureAwait(false); }
            catch (InvalidOperationException) { throw new ChannelTransportException(TransportFault.UncertainDelivery); }
            lock (state) { sent++; lastFault = TransportFault.None; }
        }
        catch (ChannelTransportException e) { lock (state) sendFailures++; Note(e.Fault); throw; }
        catch (OperationCanceledException) { lock (state) sendFailures++; throw; }
        finally { sendGate.Release(); }
    }

    // The single inline retry: only when the provider stated the first attempt was not accepted, the wait it asked for is
    // short, and the local budget still allows a request.
    private protected async Task<bool> RetryAllowed(TimeSpan delay, CancellationToken cancellation)
    {
        if (delay > InlineRetry || !sends.TryAcquire()) return false;
        await wait(delay, cancellation).ConfigureAwait(false);
        return true;
    }

    private protected bool Fresh(long unixSeconds)
    {
        long now = clock.GetUtcNow().ToUnixTimeSeconds();
        return unixSeconds >= now - RoomChannel.MaxAgeSeconds && unixSeconds <= now + RoomChannel.MaxSkewSeconds;
    }

    internal static JsonDocument Parse(byte[] body, bool delivery)
    {
        try { return JsonDocument.Parse(body, Strict); }
        catch (JsonException) { throw new ChannelTransportException(delivery ? TransportFault.UncertainDelivery : TransportFault.Malformed); }
    }

    internal static string? Text(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    internal static long? Integer(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt64(out var number) ? number : null;

    // Stop RunAsync first. The handler and cursor are released; later calls fail closed.
    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        http.Dispose();
        cursor.Dispose();
    }
}
