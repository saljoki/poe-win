using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Authentication;

namespace Poe.Collaboration.Channels;

// Fixed transport outcomes. They are the only thing a transport reports: no provider text, URL, header or credential.
public enum TransportFault
{
    None, CredentialUnavailable, CredentialRejected, IdentityMismatch, RateLimited, PollConflict, ProviderUnavailable, Timeout,
    Network, Malformed, Oversized, Refused, UncertainDelivery, Closed, StateUnavailable
}

/// <summary>
/// A transport failure carrying one fixed code. It never has an inner exception and its message is fixed per code, so a
/// credential in a request URL or header cannot reach a log, receipt or exception chain through it.
/// </summary>
public sealed class ChannelTransportException(TransportFault fault) : Exception("Channel transport: " + Describe(fault))
{
    public TransportFault Fault { get; } = fault;
    // True only when the provider certainly did not accept a send (a refusal, rate limit or local check before any request).
    public bool CertainlyNotSent => Fault is not (TransportFault.UncertainDelivery or TransportFault.Timeout or TransportFault.Network or TransportFault.ProviderUnavailable);

    static string Describe(TransportFault fault) => fault switch
    {
        TransportFault.CredentialUnavailable => "credential-unavailable",
        TransportFault.CredentialRejected => "credential-rejected",
        TransportFault.IdentityMismatch => "identity-mismatch",
        TransportFault.RateLimited => "rate-limited",
        TransportFault.PollConflict => "poll-conflict",
        TransportFault.ProviderUnavailable => "provider-unavailable",
        TransportFault.Timeout => "timeout",
        TransportFault.Network => "network",
        TransportFault.Malformed => "malformed-response",
        TransportFault.Oversized => "oversized-response",
        TransportFault.Refused => "refused",
        TransportFault.UncertainDelivery => "uncertain-delivery",
        TransportFault.Closed => "closed",
        TransportFault.StateUnavailable => "state-unavailable",
        _ => "fault"
    };
}

// Operator-visible transport state: counters and fixed codes only.
public sealed record TransportHealth(ChatChannel Channel, TransportFault LastFault, DateTimeOffset? LastPollUtc, DateTimeOffset? CooldownUntilUtc,
    long Polls, long Events, long Foreign, long Skipped, long Sent, long SendFailures, long Resets = 0);

internal readonly record struct HttpReply(int Status, byte[] Body, TimeSpan? RetryAfter);

/// <summary>
/// The locked-down HTTP path both Rooms transports use. No redirects (a credential is never replayed to another origin),
/// no cookies, no ambient credentials, no proxy unless the host configures one explicitly (environment and system proxies
/// are not inherited), no automatic decompression, TLS 1.2 or later with default certificate validation, and bounded
/// connect, request and response sizes. Responses are read up to a cap without trusting Content-Length.
/// </summary>
internal static class ChannelHttp
{
    internal const int MaxHeaderKilobytes = 32;

    // The production handler. A proxy must be an absolute http(s) URI without user information.
    internal static SocketsHttpHandler CreateHandler(Uri? proxy)
    {
        if (proxy is not null && (!proxy.IsAbsoluteUri || proxy.Scheme is not ("http" or "https") || proxy.UserInfo.Length > 0 ||
            proxy.PathAndQuery is not ("/" or "") || proxy.Fragment.Length > 0))
            throw new ArgumentException("The Rooms transport proxy must be an absolute http(s) URI without credentials, path or query");
        return new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = proxy is not null,
            Proxy = proxy is null ? null : new WebProxy(proxy) { UseDefaultCredentials = false, BypassProxyOnLocal = false },
            DefaultProxyCredentials = null,
            Credentials = null,
            PreAuthenticate = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(60),
            MaxConnectionsPerServer = 2,
            MaxResponseHeadersLength = MaxHeaderKilobytes,
            MaxResponseDrainSize = 0,
            SslOptions = new SslClientAuthenticationOptions { EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13 },
            // No trace context (traceparent, tracestate, baggage) is sent to the provider.
            ActivityHeadersPropagator = null,
        };
    }

    // One request under its own deadline. Caller cancellation surfaces as a plain OperationCanceledException; every other
    // failure becomes a ChannelTransportException with no inner exception. sent reports whether the request may have
    // reached the provider (false only when the connection was never established).
    internal static async Task<HttpReply> Exchange(ChannelSender http, HttpRequestMessage request, int maxBytes, TimeSpan timeout,
        CancellationToken cancellation, bool delivery)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(timeout);
        try
        {
            using var response = await http.Forward(request, deadline.Token).ConfigureAwait(false);
            int status = (int)response.StatusCode;
            TimeSpan? retryAfter = response.Headers.RetryAfter?.Delta;
            if (status is >= 300 and < 400) throw new ChannelTransportException(delivery ? TransportFault.UncertainDelivery : TransportFault.Refused);
            if (response.Content.Headers.ContentEncoding.Count > 0)
                throw new ChannelTransportException(delivery ? TransportFault.UncertainDelivery : TransportFault.Malformed);
            if (response.Content.Headers.ContentLength is long length && length > maxBytes)
                throw new ChannelTransportException(delivery ? TransportFault.UncertainDelivery : TransportFault.Oversized);
            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
            byte[] buffer = new byte[Math.Min(maxBytes + 1, 64 * 1024)];
            using var body = new MemoryStream();
            int read;
            while ((read = await stream.ReadAsync(buffer, deadline.Token).ConfigureAwait(false)) > 0)
            {
                body.Write(buffer, 0, read);
                if (body.Length > maxBytes) throw new ChannelTransportException(delivery ? TransportFault.UncertainDelivery : TransportFault.Oversized);
            }
            return new(status, body.ToArray(), retryAfter);
        }
        catch (ChannelTransportException) { throw; }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw new OperationCanceledException(cancellation); }
        catch (OperationCanceledException) { throw new ChannelTransportException(delivery ? TransportFault.UncertainDelivery : TransportFault.Timeout); }
        catch (HttpRequestException e) when (e.HttpRequestError is HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError
                                                 or HttpRequestError.SecureConnectionError or HttpRequestError.ProxyTunnelError)
        { throw new ChannelTransportException(TransportFault.Network); }
        catch (Exception e) when (e is not OutOfMemoryException)
        { throw new ChannelTransportException(delivery ? TransportFault.UncertainDelivery : TransportFault.Network); }
    }

    internal static HttpRequestMessage Json(HttpMethod method, Uri uri, byte[] json)
    {
        var request = new HttpRequestMessage(method, uri) { Version = HttpVersion.Version11, VersionPolicy = HttpVersionPolicy.RequestVersionOrHigher };
        request.Content = new ByteArrayContent(json);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        return request;
    }

    // A bounded retry_after: at least one second and at most one hour.
    internal static TimeSpan Bound(long seconds) => TimeSpan.FromSeconds(Math.Clamp(seconds, 1, 3600));

    internal static string Invariant(long value) => value.ToString(CultureInfo.InvariantCulture);
}

/// <summary>
/// Sends straight to the handler. HttpClient and HttpMessageInvoker emit the System.Net.Http RequestStart event with the
/// request path, and a Telegram request path carries the bot token; this sender skips that layer, so no token reaches
/// an EventListener or EventPipe session through it. The handler's own connection events carry no path.
/// </summary>
internal sealed class ChannelSender(HttpMessageHandler inner, bool owned) : DelegatingHandler(inner)
{
    internal Task<HttpResponseMessage> Forward(HttpRequestMessage request, CancellationToken cancellation) => base.SendAsync(request, cancellation);

    protected override void Dispose(bool disposing)
    {
        // An injected handler (offline fakes) belongs to its caller.
        if (owned) base.Dispose(disposing);
    }
}

// A rolling budget for one method, kept below the provider's published limit. A refusal sends nothing.
internal sealed class RateWindow(int limit, TimeSpan window, TimeProvider clock)
{
    readonly Queue<DateTimeOffset> stamps = new();
    readonly object gate = new();

    internal bool TryAcquire()
    {
        lock (gate)
        {
            var now = clock.GetUtcNow();
            while (stamps.Count > 0 && now - stamps.Peek() >= window) stamps.Dequeue();
            if (stamps.Count >= limit) return false;
            stamps.Enqueue(now);
            return true;
        }
    }
}
