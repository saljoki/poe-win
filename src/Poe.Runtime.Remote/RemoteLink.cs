using System.Buffers.Binary;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

namespace Poe.Runtime.Remote;

internal sealed class RemoteFault(string code) : Exception(code)
{
    internal string Code { get; } = code;
}

// One authenticated connection over a stream the caller supplies. The host is always the TLS server and the worker always
// the TLS client, so a certificate cannot be played back in the other role. Any fault closes the connection for good: after
// a partial read or write the two sides no longer agree on where a frame starts.
internal sealed class RemoteLink : IDisposable
{
    internal const byte ProtocolVersion = 1;
    // Version, kind, then the body length as a big-endian 32-bit number.
    internal const int HeaderBytes = 6;

    readonly Stream transport;
    readonly SslStream tls;
    readonly RemoteLimits limits;
    readonly TimeProvider clock;
    readonly DateTimeOffset peerEnds;
    readonly SemaphoreSlim writing = new(1, 1);
    readonly CancellationTokenSource closed = new();
    string? reason;

    RemoteLink(Stream transport, SslStream tls, RemoteLimits limits, TimeProvider clock, DateTimeOffset peerEnds)
    {
        this.peerEnds = peerEnds;
        this.transport = transport;
        this.tls = tls;
        this.limits = limits;
        this.clock = clock;
        Closed = closed.Token;
    }

    // Cancelled once the connection has ended. Reason is set first.
    internal CancellationToken Closed { get; }
    internal string Reason => Volatile.Read(ref reason) ?? RemoteCodes.LinkClosed;

    // bound limits the whole handshake. pinned answers whether the peer's exact leaf certificate is the enrolled one.
    internal static async Task<RemoteLink> AuthenticateAsync(Stream transport, X509Certificate2 own, bool asHost, Func<string, bool> pinned,
        RemoteLimits limits, TimeProvider clock, CancellationToken bound)
    {
        bool? verified = null;
        DateTimeOffset ends = default;
        // The pin is the identity. Names and issuers are not consulted, so a self-signed certificate is expected here and a
        // publicly trusted one that is not pinned is refused.
        bool Verify(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
        {
            try
            {
                verified = certificate is X509Certificate2 leaf && InDate(leaf, clock.GetUtcNow()) && pinned(RemoteIdentity.Pin(leaf));
                if (verified == true) ends = ((X509Certificate2)certificate!).NotAfter.ToUniversalTime();
            }
            catch (Exception e) when (e is not OutOfMemoryException) { verified = false; }
            return verified == true;
        }

        var tls = new SslStream(transport, leaveInnerStreamOpen: false);
        try
        {
            // offline and DisableCertificateDownloads: building a chain must not fetch an address named in a certificate.
            var context = SslStreamCertificateContext.Create(own, additionalCertificates: null, offline: true);
            var chain = new X509ChainPolicy { DisableCertificateDownloads = true, RevocationMode = X509RevocationMode.NoCheck };
            // No resumption: every connection must show its certificate again, so a revoked one is seen.
            var handshake = asHost
                ? tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificateContext = context, ClientCertificateRequired = true, EnabledSslProtocols = SslProtocols.Tls13,
                    CertificateChainPolicy = chain, RemoteCertificateValidationCallback = Verify, AllowTlsResume = false, AllowRenegotiation = false
                }, bound)
                : tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    ClientCertificateContext = context, EnabledSslProtocols = SslProtocols.Tls13,
                    CertificateChainPolicy = chain, RemoteCertificateValidationCallback = Verify, AllowTlsResume = false, AllowRenegotiation = false
                }, bound);
            await handshake.WaitAsync(bound);
            // verified is asked for again because it proves the callback ran. Whether its certificate was used is for the host to say.
            if (tls.SslProtocol != SslProtocols.Tls13 || verified != true || (asHost && !tls.IsMutuallyAuthenticated))
                throw new AuthenticationException();
            return new(transport, tls, limits, clock, ends);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Quietly(transport.Dispose);
            Quietly(tls.Dispose);
            throw new RemoteFault(verified == false ? RemoteCodes.PeerUnverified
                : bound.IsCancellationRequested ? RemoteCodes.HandshakeTimeout : RemoteCodes.HandshakeFailed);
        }
    }

    static bool InDate(X509Certificate2 certificate, DateTimeOffset now) =>
        certificate.NotBefore.ToUniversalTime() <= now.UtcDateTime && now.UtcDateTime < certificate.NotAfter.ToUniversalTime();

    // One frame within the idle limit. The limit covers the whole frame, so a peer that trickles bytes gains nothing.
    internal async Task<(FrameKind Kind, byte[] Body)> ReadAsync(Func<FrameKind, int> limit)
    {
        using var idle = new CancellationTokenSource(limits.Idle, clock);
        return await ReadAsync(limit, idle.Token, RemoteCodes.PeerTimeout);
    }

    internal async Task<(FrameKind Kind, byte[] Body)> ReadAsync(Func<FrameKind, int> limit, CancellationToken bound, string late)
    {
        using var either = CancellationTokenSource.CreateLinkedTokenSource(bound, Closed);
        try
        {
            var header = await ExactlyAsync(HeaderBytes, either.Token);
            if (header[0] != ProtocolVersion) throw new RemoteFault(RemoteCodes.VersionUnsupported);
            var kind = (FrameKind)header[1];
            int most = limit(kind);
            uint length = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(2));
            if (most < 0) throw new RemoteFault(RemoteCodes.FrameInvalid);
            // Decided before any memory is set aside for the body.
            if (length > (uint)most) throw new RemoteFault(RemoteCodes.FrameTooLarge);
            return (kind, await ExactlyAsync((int)length, either.Token));
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            throw Fail(e is RemoteFault fault ? fault.Code : bound.IsCancellationRequested ? late : RemoteCodes.LinkClosed);
        }
    }

    async Task<byte[]> ExactlyAsync(int count, CancellationToken token)
    {
        var bytes = new byte[count];
        // WaitAsync as well as the token: the bound must hold for a stream that ignores cancellation.
        if (count > 0) await tls.ReadExactlyAsync(bytes, token).AsTask().WaitAsync(token);
        return bytes;
    }

    // One whole frame or a closed connection. The bound includes the wait for an earlier writer.
    internal async Task SendAsync(FrameKind kind, byte[] body)
    {
        var frame = new byte[HeaderBytes + body.Length];
        frame[0] = ProtocolVersion;
        frame[1] = (byte)kind;
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(2), (uint)body.Length);
        body.CopyTo(frame.AsSpan(HeaderBytes));

        using var late = new CancellationTokenSource(limits.Write, clock);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(late.Token, Closed);
        bool entered = false;
        try
        {
            await writing.WaitAsync(either.Token);
            entered = true;
            await tls.WriteAsync(frame, either.Token).AsTask().WaitAsync(either.Token);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // Close before the next writer is let in, so nothing follows half a frame.
            throw Fail(late.IsCancellationRequested ? RemoteCodes.WriteTimeout : RemoteCodes.LinkClosed);
        }
        finally { if (entered) writing.Release(); }
    }

    // Proof of life for the peer's idle limit. It runs whether or not other frames are being sent, and ends the connection when
    // the peer's certificate runs out: a connection may be up for months.
    internal async Task BeatAsync()
    {
        try
        {
            while (peerEnds - clock.GetUtcNow() is var left && left > TimeSpan.Zero)
            {
                await Task.Delay(left < RemoteLimits.Beat ? left : RemoteLimits.Beat, clock, Closed);
                await SendAsync(FrameKind.Beat, []);
            }
            Close(RemoteCodes.PeerUnverified);
        }
        catch (Exception e) when (e is OperationCanceledException or RemoteFault) { }
    }

    RemoteFault Fail(string code) { Close(code); return new(Reason); }

    // The first reason wins. The stream goes first, so once this returns no further byte can be sent. CancelAsync continues
    // whatever waits on Closed on the pool, never inside the caller.
    internal void Close(string code)
    {
        if (Interlocked.CompareExchange(ref reason, code, null) is not null) return;
        Quietly(transport.Dispose);
        _ = closed.CancelAsync();
        Quietly(tls.Dispose);
    }

    static void Quietly(Action dispose)
    {
        try { dispose(); }
        catch (Exception e) when (e is not OutOfMemoryException) { }
    }

    public void Dispose() => Close(RemoteCodes.LinkClosed);
}
