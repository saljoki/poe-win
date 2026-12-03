using System.Net;
using System.Net.Sockets;
using System.Net.Security;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using Microsoft.Extensions.DependencyInjection;
using Poe.Contracts;
using Poe.Collaboration.Engine;
using Poe.Collaboration.Store;
using Poe.Providers;
using PoeWin;

internal static class Integration
{
    static void Check(bool value, string name)
    {
        if (!value) throw new InvalidOperationException("FAIL " + name);
        Console.WriteLine("PASS " + name);
    }

    static string PrivateDirectory()
    {
        var dir = new DirectoryInfo(Path.Combine(Path.GetTempPath(), "poe-rooms-integration-" + Guid.NewGuid().ToString("N")));
        if (OperatingSystem.IsWindows())
        {
            using var id = WindowsIdentity.GetCurrent();
            var acl = new DirectorySecurity();
            acl.SetAccessRuleProtection(true, false);
            acl.AddAccessRule(new FileSystemAccessRule(id.User!, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            dir.Create(acl);
        }
        else Directory.CreateDirectory(dir.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return dir.FullName;
    }

    static X509Certificate2 Certificate(bool server, bool dnsOnly = false)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Rooms offline fixture", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection {
            new(server ? "1.3.6.1.5.5.7.3.1" : "1.3.6.1.5.5.7.3.2") }, true));
        var san = new SubjectAlternativeNameBuilder();
        if (dnsOnly) san.AddDnsName("localhost");
        else san.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(san.Build());
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(2));
        return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pfx), null,
            OperatingSystem.IsWindows() ? X509KeyStorageFlags.UserKeySet : X509KeyStorageFlags.EphemeralKeySet);
    }

    static HttpClient Client(Uri origin, X509Certificate2 server, X509Certificate2? peer)
    {
        var handler = new HttpClientHandler { UseProxy = false, ClientCertificateOptions = ClientCertificateOption.Manual,
            ServerCertificateCustomValidationCallback = (_, cert, _, errors) =>
                (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) == 0 && cert?.GetCertHashString(HashAlgorithmName.SHA256) == server.GetCertHashString(HashAlgorithmName.SHA256) };
        if (peer != null) handler.ClientCertificates.Add(peer);
        var client = new HttpClient(handler) { BaseAddress = origin, Timeout = TimeSpan.FromSeconds(12) };
        client.DefaultRequestHeaders.Add("Origin", origin.GetLeftPart(UriPartial.Authority));
        client.DefaultRequestHeaders.Add("X-Poe-Operator", "1");
        return client;
    }

    static async Task<byte[]> Post<T>(HttpClient http, string path, T data, HttpStatusCode expected = HttpStatusCode.OK) where T : IContract
    {
        using var body = new ByteArrayContent(Wire.Encode(data));
        body.Headers.ContentType = new("application/json");
        using var response = await http.PostAsync(path, body);
        if (response.StatusCode != expected) throw new Exception($"Wanted {expected} from {path}, got {response.StatusCode}: " + await response.Content.ReadAsStringAsync());
        return await response.Content.ReadAsByteArrayAsync();
    }

    internal static async Task Main()
    {
        string data = PrivateDirectory();
        try { await Run(data); }
        finally { Directory.Delete(data, true); }
    }

    sealed class Observer(IProviderAdapter adapter, List<TurnRequest> turns, TurnStatus? stop) : IProviderAdapter
    {
        public Task<AgentRegistration> DiscoverAsync(CancellationToken ct) => adapter.DiscoverAsync(ct);
        public Task<ProviderHealth> HealthAsync(CancellationToken ct) => adapter.HealthAsync(ct);
        public Task<TurnResult> InvokeAsync(TurnRequest request, CancellationToken ct)
        {
            turns.Add(request);
            return stop.HasValue ? Task.FromResult(new TurnResult(stop.Value, null, null, null, [])) : adapter.InvokeAsync(request, ct);
        }
    }

    static async Task Run(string data)
    {
        Check(await RoomsPilot.ServeAsync(data) == 0 && !Directory.EnumerateFileSystemEntries(data).Any(), "default-off entry creates no Rooms state");
        using var server = Certificate(true);
        using var peer = Certificate(false);
        using var stranger = Certificate(false);
        using var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        int port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        reservation.Stop();
        var origin = new Uri($"https://127.0.0.1:{port}/");
        var config = new RoomsPilot.Options(true, port, server.GetCertHashString(HashAlgorithmName.SHA256), peer.GetCertHashString(HashAlgorithmName.SHA256));
        var actor = new Caller(new Guid(Convert.FromHexString(config.OperatorCertificate).AsSpan(0, 16)));
        using var wrongName = Certificate(true, dnsOnly: true);
        foreach (var bad in new[] { wrongName, stranger })
        {
            try
            {
                await using var invalid = await RoomsPilot.BuildAsync(config with { ServerCertificate = bad.GetCertHashString(HashAlgorithmName.SHA256) }, bad, data);
                throw new Exception("Unusable loopback server certificate accepted");
            }
            catch (InvalidDataException) { Check(true, "server certificate requires IP SAN and server-auth EKU"); }
        }
        using var http = Client(origin, server, peer);
        const string rooms = RoomApi.Prefix + "/rooms";
        Room room;
        AgentRegistration[] agents;
        CreateRoom create;
        await using (var host = await RoomsPilot.BuildAsync(config, server, data))
        {
            await host.StartAsync();
            foreach (var denied in new X509Certificate2?[] { null, stranger })
            {
                using var anonymous = Client(origin, server, denied);
                try { using var res = await anonymous.GetAsync(rooms); Check(!res.IsSuccessStatusCode, "unauthenticated peer denied"); }
                catch (HttpRequestException) { Check(true, "unauthenticated peer refused during TLS handshake"); }
            }
            agents = Wire.Decode<Inventory<AgentRegistration>>(await http.GetByteArrayAsync(RoomApi.Prefix + "/agents")).Items.ToArray();
            Check(agents.Length == 2 && agents.All(a => a.ExecutionProfile == "fixture.synthetic"), "only two synthetic provider identities enrolled");
            create = new CreateRoom(Guid.NewGuid(), null, "Pilot fixture", RoomMode.Roundtable,
                [new(agents[0].AgentId, "Author"), new(agents[1].AgentId, "Reviewer")], RoomLimits.Pilot, Classification.NonSensitive);
            string credential = "ghp_" + new string('g', 30);
            await Post(http, rooms, create with { Title = credential }, HttpStatusCode.Forbidden);
            await Post(http, rooms, create with { Classification = Classification.Private }, HttpStatusCode.Forbidden);
            Check(Wire.Decode<Inventory<Room>>(await http.GetByteArrayAsync(rooms)).Items.IsEmpty, "private and credential-shaped inputs never become rooms");
            room = Wire.Decode<Room>(await Post(http, rooms, create, HttpStatusCode.Created));
            string path = rooms + "/" + room.RoomId;
            var text = new PostMessage(room.Version, Guid.NewGuid(), [], MessageKind.Question, null, "Compare the proposals.");
            await Post(http, path + "/messages", text with { Content = credential }, HttpStatusCode.Forbidden);
            room = Wire.Decode<Room>(await Post(http, path + "/messages", text));
            Check(Wire.Decode<Room>(await Post(http, path + "/messages", text)).Version == room.Version, "retry does not duplicate the brief");
            await Post(http, path + "/start", new RoomCommand(room.Version, Guid.NewGuid()));
            using var bounded = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            do {
                room = Wire.Decode<Room>(await http.GetByteArrayAsync(path, bounded.Token));
                if (room.State == RoomState.Running) await Task.Delay(25, bounded.Token);
            } while (room.State == RoomState.Running);
            var messages = Wire.Decode<Page<Message>>(await http.GetByteArrayAsync(path + "/messages"));
            Check(room.State == RoomState.Completed && messages.Items.Count(m => m.Content == "Synthetic initial assessment.") == 2 &&
                messages.Items.Any(m => m.Content == "Synthetic peer reply.") && messages.Items.Any(m => m.Kind == MessageKind.Synthesis) &&
                messages.Items.First().SenderId == actor.ActorId, "mTLS operator to SQLite, independent assessments, peer debate and synthesis");
            await host.StopAsync();
        }

        var prompt = new RoomPrompt(SecretScan.Matches);
        var policy = new RoomsPilot.PilotPolicy(actor, prompt);
        var seen = new List<TurnRequest>();
        Guid interrupted;
        using (var db = new SqliteRoomStore(data))
        {
            RoomService Service(TurnStatus? stop)
            {
                var pairs = agents.Select(a => (a, (IProviderAdapter)new Observer(NativeAdapter.CreateSynthetic(a.AgentId, a.ProviderId), seen, stop)));
                // Mirror the host DI so this drill also exercises the shared write-time screen once #54 lands.
                var services = new ServiceCollection().AddSingleton<Func<string, bool>>(prompt.ContainsCredential).BuildServiceProvider();
                using (services) return ActivatorUtilities.CreateInstance<RoomService>(services, db, policy, pairs, RoomsPilot.PolicyVersion, (Func<Caller,bool>)(c => c == actor));
            }
            async Task<Room> Start(RoomService engine)
            {
                var r = await engine.CreateRoomAsync(actor, create with { IdempotencyKey = Guid.NewGuid() }, default);
                r = await engine.PostMessageAsync(actor, r.RoomId, new(r.Version, Guid.NewGuid(), [], MessageKind.Question, null, "Independent brief"), default);
                return await engine.CommandAsync(actor, r.RoomId, RoomAction.Start, new(r.Version, Guid.NewGuid()), default);
            }
            var engine = Service(null);
            var complete = await Start(engine);
            while (await engine.StepAsync(actor, complete.RoomId, default)) { }
            Check(seen.Count == 7 && seen.Take(2).All(t => t.Purpose == TurnPurpose.InitialAssessment &&
                t.Context.Messages.All(m => m.SenderKind != SenderKind.Agent)) &&
                seen[2].Context.Messages.Any(m => m.SenderKind == SenderKind.Agent && m.SenderId != seen[2].AgentId),
                "first assessments are isolated and peer turns receive the debate");
            foreach (var reason in new[] { TurnStatus.AuthRequired, TurnStatus.UsageLimited })
            {
                var stopped = Service(reason);
                var r = await Start(stopped);
                int before = seen.Count;
                while (await stopped.StepAsync(actor, r.RoomId, default)) { }
                var events = await db.ReadAsync(r.RoomId, 0, 100, default);
                Check(events.Items.Any(e => e.Turn?.Status == reason) && events.Items.Last().State == RoomState.Paused &&
                    seen.Count == before + 1, reason + " pauses after one provider call");
            }
            var incomplete = await Start(engine);
            interrupted = incomplete.RoomId;
            var request = new TurnRequest(interrupted, Guid.NewGuid(), agents[0].AgentId, 1, TurnPurpose.InitialAssessment,
                RoomMode.Roundtable, "Author", new([], false, null), DateTimeOffset.UtcNow.AddMinutes(1), []);
            await db.ClaimAsync(request, incomplete.Version, default);
        }
        await using (var restart = await RoomsPilot.BuildAsync(config, server, data))
        {
            await restart.StartAsync();
            var history = Wire.Decode<Page<RoomEvent>>(await http.GetByteArrayAsync(rooms + "/" + interrupted + "/events"));
            Check(history.Items.Last().State == RoomState.Paused && history.Items.Count(e => e.Turn?.Status == TurnStatus.Unknown) == 1 &&
                history.Items.Count(e => e.Kind == EventKind.TurnClaimed) == 1, "restart pauses the abandoned claim before traffic and never replays it");
            await restart.StopAsync();
        }
    }
}
