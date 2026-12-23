using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Poe.Host.Linux;

internal sealed record HostOptions(int ConfigVersion, bool Enabled, int Port, string ServerCertificateSha256, string OperatorCertificateSha256)
{
    internal const int MaxBytes = 4096;
    static readonly Regex Pin = new(@"\A[0-9a-f]{64}\z", RegexOptions.CultureInvariant);

    internal static HostOptions Parse(byte[] bytes)
    {
        if (bytes.Length > MaxBytes) throw new InvalidDataException("Host configuration is too large.");
        HostOptions? options;
        try
        {
            options = JsonSerializer.Deserialize<HostOptions>(bytes, new JsonSerializerOptions {
                UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
                AllowDuplicateProperties = false, RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true });
        }
        catch (JsonException e) { throw new InvalidDataException("Invalid host configuration.", e); }
        if (options is null) throw new InvalidDataException("Invalid host configuration.");
        options.Validate();
        return options;
    }

    // The listener address is not configurable: the host binds 127.0.0.1 only.
    internal void Validate()
    {
        if (ConfigVersion != 1) throw new InvalidDataException("Unsupported host ConfigVersion. This host supports 1.");
        if (Port is < 1024 or > 65535) throw new InvalidDataException("Host Port must be 1024-65535.");
        if (ServerCertificateSha256 is null || OperatorCertificateSha256 is null ||
            !Pin.IsMatch(ServerCertificateSha256) || !Pin.IsMatch(OperatorCertificateSha256) || ServerCertificateSha256 == OperatorCertificateSha256)
            throw new InvalidDataException("Host requires two distinct lower-case SHA-256 certificate pins.");
    }
}

internal static class Certificates
{
    // server.pem holds the certificate and its private key. Anything the parser rejects is a configuration
    // refusal, whichever exception the platform uses for it.
    internal static X509Certificate2 LoadServer(string pem)
    {
        try { return X509Certificate2.CreateFromPem(pem, pem); }
        catch (Exception e) when (e is ArgumentException or CryptographicException or FormatException)
        { throw new InvalidDataException("server.pem must hold one PEM certificate and its unencrypted private key.", e); }
    }

    const string ServerAuth = "1.3.6.1.5.5.7.3.1", ClientAuth = "1.3.6.1.5.5.7.3.2";

    static bool HasUsage(X509Certificate2 cert, string oid) =>
        cert.Extensions.OfType<X509EnhancedKeyUsageExtension>().Any(e => e.EnhancedKeyUsages.Cast<System.Security.Cryptography.Oid>().Any(o => o.Value == oid));

    static bool Current(X509Certificate2 cert, DateTime now) =>
        cert.NotBefore.ToUniversalTime() <= now && cert.NotAfter.ToUniversalTime() > now;

    internal static X509Certificate2 RequireServer(X509Certificate2 server, string pin)
    {
        if (!server.HasPrivateKey || !server.MatchesHostname("127.0.0.1", allowWildcards: false, allowCommonName: false) ||
            !HasUsage(server, ServerAuth) || !Current(server, DateTime.UtcNow) ||
            !CryptographicOperations.FixedTimeEquals(server.GetCertHash(HashAlgorithmName.SHA256), Convert.FromHexString(pin)))
            throw new InvalidDataException("Host requires a current pinned server-auth certificate for 127.0.0.1 with its key.");
        return server;
    }

    internal static bool Operator(X509Certificate2? peer, string pin) =>
        peer != null && Current(peer, DateTime.UtcNow) && HasUsage(peer, ClientAuth) &&
        CryptographicOperations.FixedTimeEquals(peer.GetCertHash(HashAlgorithmName.SHA256), Convert.FromHexString(pin));
}

internal static class Loopback
{
    // Every connection is checked before TLS. Only IPv4 or IPv6 loopback peers proceed.
    internal static bool Accept(EndPoint? remote)
    {
        if (remote is not IPEndPoint { Address: var address }) return false;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        return IPAddress.IsLoopback(address);
    }
}

// Privilege separation is checked by the host itself rather than assumed from its unit file.
internal static class HostIdentity
{
    internal static void Require(uint euid, string[] status)
    {
        if (euid == 0) throw new UnauthorizedAccessException("The Rooms host never runs as root.");
        string Field(string name)
        {
            var lines = status.Where(l => l.StartsWith(name + ":", StringComparison.Ordinal)).ToArray();
            if (lines.Length != 1) throw new UnauthorizedAccessException("Cannot read " + name + " for the host process.");
            return lines[0][(name.Length + 1)..].Trim();
        }
        var uids = Field("Uid").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (uids.Length != 4 || uids.Any(u => u == "0"))
            throw new UnauthorizedAccessException("The Rooms host keeps a root user ID.");
        foreach (string set in new[] { "CapInh", "CapPrm", "CapEff", "CapAmb" })
            if (Field(set) != "0000000000000000") throw new UnauthorizedAccessException("The Rooms host holds capabilities (" + set + ").");
        if (Field("NoNewPrivs") != "1") throw new UnauthorizedAccessException("The Rooms host requires no_new_privs.");
    }
}

// Before serving, prove that the host cannot send to a non-loopback address over IPv4 or IPv6. The unit's IP
// filter refuses each send (EPERM); a machine with no route also refuses it. A successful send means traffic
// could leave, so the host stops. Each probe sends one UDP byte to a documentation address (TEST-NET-1 and
// 2001:db8::/32). IPv6 may also be absent from the kernel; IPv4 may not.
internal static class Egress
{
    internal static readonly IPEndPoint[] Probes = [new(IPAddress.Parse("192.0.2.1"), 9), new(IPAddress.Parse("2001:db8::1"), 9)];

    internal static void Require(Func<IPEndPoint, SocketError> send)
    {
        foreach (var probe in Probes)
        {
            var outcome = send(probe);
            bool refused = outcome is SocketError.AccessDenied or SocketError.NetworkUnreachable or SocketError.HostUnreachable ||
                (outcome == SocketError.AddressFamilyNotSupported && probe.AddressFamily == AddressFamily.InterNetworkV6);
            if (!refused)
                throw new UnauthorizedAccessException("The Rooms host can reach a non-loopback " +
                    (probe.AddressFamily == AddressFamily.InterNetworkV6 ? "IPv6" : "IPv4") + " address; its network filter is not in force (" + outcome + ").");
        }
    }

    internal static SocketError Send(IPEndPoint target)
    {
        Socket socket;
        try { socket = new Socket(target.AddressFamily, SocketType.Dgram, ProtocolType.Udp); }
        catch (SocketException e) { return e.SocketErrorCode; }
        using (socket)
        {
            try { socket.SendTo([0], target); return SocketError.Success; }
            catch (SocketException e) { return e.SocketErrorCode; }
        }
    }
}

// Interim screen for the synthetic-only Linux host until C27 moves the shared SecretScan out of PoeWin.
internal static class CredentialScreen
{
    static readonly Regex Shapes = new(
        @"-----BEGIN [A-Z ]*PRIVATE KEY-----|\b(?:gh[pousr]_[A-Za-z0-9_.-]{20,}|github_pat_[A-Za-z0-9_]{20,}|sk-[A-Za-z0-9_-]{20,}|xox[abprs]-[A-Za-z0-9-]{10,}|AKIA[0-9A-Z]{16}|AIza[A-Za-z0-9_-]{35}|xai-[A-Za-z0-9_-]{20,}|glpat-[A-Za-z0-9_-]{20,})",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    // A scan that cannot finish never passes.
    internal static bool Matches(string text)
    {
        try { return Shapes.IsMatch(text); }
        catch (RegexMatchTimeoutException) { return true; }
    }
}
