using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Poe.Contracts;
using Poe.Host.Linux;
using Poe.Runtime.Linux;

internal static partial class HostChecks
{
    static int FreeLoopbackPort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    static async Task<byte[]> Post<T>(HttpClient http, string path, T data, HttpStatusCode expected) where T : IContract
    {
        using var body = new ByteArrayContent(Wire.Encode(data));
        body.Headers.ContentType = new("application/json");
        using var response = await http.PostAsync(path, body);
        if (response.StatusCode != expected) throw new InvalidOperationException($"FAIL {path}: wanted {expected}, got {response.StatusCode}");
        return await response.Content.ReadAsByteArrayAsync();
    }

    // Offline synthetic room through the composed Linux host: loopback mTLS API, protected SQLite store, the
    // host's launcher client and the launcher protocol over a real Unix socket. Only the sandboxed worker is
    // replaced by its documented answers; the native drills run the real worker.
    static async Task EndToEnd()
    {
        using var server = Certificate(ServerAuth);
        using var operatorCert = Certificate(ClientAuth);
        using var stranger = Certificate(ClientAuth);
        var options = new HostOptions(1, true, FreeLoopbackPort(), Pin(server), Pin(operatorCert));
        var origin = new Uri($"https://127.0.0.1:{options.Port}/");
        string root = TempDirectory();
        await using var launcher = new LauncherFixture();
        try
        {
            string data = new ProtectedStore(root, Posix.geteuid()).PrepareData();
            const string rooms = RoomApi.Prefix + "/rooms";
            Room room;
            await using (var host = await LinuxRoomsHost.BuildAsync(options, server, data, new LauncherClient(launcher.Path)))
            {
                await host.StartAsync();
                var addresses = host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses;
                Check(addresses.SequenceEqual([origin.GetLeftPart(UriPartial.Authority)]), "Kestrel binds only 127.0.0.1 on the configured port");
                foreach (var (peer, label) in new[] { ((System.Security.Cryptography.X509Certificates.X509Certificate2?)null, "without a certificate"), (stranger, "with an unpinned certificate") })
                {
                    using var anonymous = Client(origin, server, peer);
                    try { using var res = await anonymous.GetAsync(rooms); Check(false, "client " + label + " reached HTTP (" + res.StatusCode + ")"); }
                    catch (HttpRequestException) { Check(true, "client " + label + " refused during the TLS handshake"); }
                }
                using var http = Client(origin, server, operatorCert);
                using (var renamed = Client(origin, server, operatorCert, anyName: true))
                using (var wrongHost = new HttpRequestMessage(HttpMethod.Get, rooms))
                {
                    wrongHost.Headers.Host = "localhost:" + options.Port;
                    using var res = await renamed.SendAsync(wrongHost);
                    Check(res.StatusCode == HttpStatusCode.Forbidden, "request naming another host is refused");
                }
                var agents = Wire.Decode<Inventory<AgentRegistration>>(await http.GetByteArrayAsync(RoomApi.Prefix + "/agents")).Items;
                Check(agents.Length == 2 && agents.Count(a => a.ExecutionProfile == "fixture.linux" && a.AgentId == LauncherProtocol.Registration.AgentId) == 1 &&
                    agents.Count(a => a.ExecutionProfile == "fixture.synthetic") == 1, "host enrols exactly the Linux fixture and one synthetic participant");
                var create = new CreateRoom(Guid.NewGuid(), null, "Linux offline room", RoomMode.Roundtable,
                    [new(LauncherProtocol.Registration.AgentId, "Author"), new(LinuxRoomsHost.Synthetic.Agent, "Reviewer")], RoomLimits.Pilot, Classification.NonSensitive);
                await Post(http, rooms, create with { Title = "ghp_" + new string('g', 30) }, HttpStatusCode.Forbidden);
                await Post(http, rooms, create with { Classification = Classification.Private }, HttpStatusCode.Forbidden);
                room = Wire.Decode<Room>(await Post(http, rooms, create, HttpStatusCode.Created));
                string path = rooms + "/" + room.RoomId;
                room = Wire.Decode<Room>(await Post(http, path + "/messages",
                    new PostMessage(room.Version, Guid.NewGuid(), [], MessageKind.Question, null, "Compare two approaches."), HttpStatusCode.OK));
                await Post(http, path + "/start", new RoomCommand(room.Version, Guid.NewGuid()), HttpStatusCode.OK);
                using var bounded = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                do
                {
                    room = Wire.Decode<Room>(await http.GetByteArrayAsync(path, bounded.Token));
                    if (room.State == RoomState.Running) await Task.Delay(50, bounded.Token);
                } while (room.State == RoomState.Running);
                var messages = Wire.Decode<Page<Message>>(await http.GetByteArrayAsync(path + "/messages")).Items;
                Check(room.State == RoomState.Completed && launcher.Dispatched >= 2 &&
                    messages.Any(m => m.SenderId == LauncherProtocol.Registration.AgentId && m.Content == "Synthetic Linux assessment.") &&
                    messages.Any(m => m.Content == "Synthetic initial assessment.") && messages.Any(m => m.Kind == MessageKind.Synthesis),
                    "offline synthetic room completes through the host, launcher socket and both participants");
                await host.StopAsync();
            }
            var mode = File.GetUnixFileMode(Path.Combine(data, "rooms.sqlite"));
            Check((mode & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.OtherRead | UnixFileMode.OtherWrite)) == 0,
                "Rooms database is private to the host account");
            new ProtectedStore(root, Posix.geteuid()).PrepareData();
            Check(true, "store passes its own protection checks after use");
            await using (var restarted = await LinuxRoomsHost.BuildAsync(options, server, data, new LauncherClient(launcher.Path)))
            {
                await restarted.StartAsync();
                using var http = Client(origin, server, operatorCert);
                var after = Wire.Decode<Room>(await http.GetByteArrayAsync(rooms + "/" + room.RoomId));
                Check(after.State == RoomState.Completed && after.Version == room.Version, "restarted host reads the completed room unchanged");
                await restarted.StopAsync();
            }
        }
        finally { Directory.Delete(root, true); }
        await ExpiringOperator(server, launcher.Path);
    }

    // The request layer re-checks the operator certificate on every request, independently of the handshake:
    // a certificate that expires on an open connection loses access on its next request.
    static async Task ExpiringOperator(System.Security.Cryptography.X509Certificates.X509Certificate2 server, string launcherPath)
    {
        using var brief = BriefCertificate(TimeSpan.FromSeconds(4));
        var options = new HostOptions(1, true, FreeLoopbackPort(), Pin(server), Pin(brief));
        var origin = new Uri($"https://127.0.0.1:{options.Port}/");
        string root = TempDirectory();
        try
        {
            string data = new ProtectedStore(root, Posix.geteuid()).PrepareData();
            await using var host = await LinuxRoomsHost.BuildAsync(options, server, data, new LauncherClient(launcherPath));
            await host.StartAsync();
            using var http = Client(origin, server, brief);
            using (var first = await http.GetAsync(RoomApi.Prefix + "/agents"))
                Check(first.IsSuccessStatusCode, "operator certificate works while it is current");
            var wait = brief.NotAfter.ToUniversalTime() - DateTime.UtcNow + TimeSpan.FromMilliseconds(500);
            if (wait > TimeSpan.Zero) await Task.Delay(wait);
            using (var second = await http.GetAsync(RoomApi.Prefix + "/agents"))
                Check(second.StatusCode == HttpStatusCode.Unauthorized, "expired operator certificate is refused on the same connection");
            await host.StopAsync();
        }
        finally { Directory.Delete(root, true); }
    }

    static System.Security.Cryptography.X509Certificates.X509Certificate2 BriefCertificate(TimeSpan lifetime)
    {
        using var key = System.Security.Cryptography.RSA.Create(2048);
        var request = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=Poe brief operator", key,
            System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new System.Security.Cryptography.X509Certificates.X509EnhancedKeyUsageExtension(
            new System.Security.Cryptography.OidCollection { new(ClientAuth) }, true));
        var now = DateTimeOffset.UtcNow;
        using var made = request.CreateSelfSigned(now.AddMinutes(-5), now + lifetime);
        return System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadPkcs12(
            made.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Pfx), null,
            System.Security.Cryptography.X509Certificates.X509KeyStorageFlags.EphemeralKeySet);
    }
}
