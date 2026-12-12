using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Poe.Contracts;
using Poe.Runtime.Linux;
using static Checks;

// Native checks of the installed host service (install-host.sh) on the disposable two-boot guest.
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
internal static class HostDrill
{
    const string Drill = "/var/lib/poe-rooms-linux-drill";
    const string HostState = "/var/lib/poe-rooms";
    const int Port = 8743;
    static readonly Uri Origin = new($"https://127.0.0.1:{Port}/");

    static string Run(string file, params string[] args)
    {
        var info = new ProcessStartInfo(file) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) info.ArgumentList.Add(a);
        using var p = Process.Start(info)!;
        string output = p.StandardOutput.ReadToEnd();
        p.StandardError.ReadToEnd();
        p.WaitForExit();
        return p.ExitCode + ":" + output.Trim();
    }

    static X509Certificate2 Create(string usage)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Poe Rooms Linux drill", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new(usage) }, true));
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(san.Build());
        using var made = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddDays(7));
        return X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.Exportable);
    }

    static string Pin(X509Certificate2 c) => Convert.ToHexStringLower(c.GetCertHash(HashAlgorithmName.SHA256));

    static void WriteOwned(string path, string text)
    {
        File.WriteAllText(path, text);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        Check(Run("/usr/bin/chown", "poe-rooms:poe-rooms", path).StartsWith("0:", StringComparison.Ordinal), "provisioned " + Path.GetFileName(path) + " for the host account");
    }

    internal static void Provision()
    {
        using var server = Create("1.3.6.1.5.5.7.3.1");
        using var operatorCert = Create("1.3.6.1.5.5.7.3.2");
        using var key = server.GetRSAPrivateKey()!;
        WriteOwned(HostState + "/server.pem", server.ExportCertificatePem() + "\n" + key.ExportPkcs8PrivateKeyPem() + "\n");
        WriteOwned(HostState + "/host.json",
            $"{{\"ConfigVersion\":1,\"Enabled\":true,\"Port\":{Port},\"ServerCertificateSha256\":\"{Pin(server)}\",\"OperatorCertificateSha256\":\"{Pin(operatorCert)}\"}}");
        File.WriteAllBytes(Drill + "/operator.pfx", operatorCert.Export(X509ContentType.Pfx));
        File.WriteAllText(Drill + "/server.pin", Pin(server));
        File.SetUnixFileMode(Drill + "/operator.pfx", UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    static HttpClient Client(X509Certificate2? peer)
    {
        string pin = File.ReadAllText(Drill + "/server.pin").Trim();
        var handler = new HttpClientHandler { UseProxy = false, ClientCertificateOptions = ClientCertificateOption.Manual,
            ServerCertificateCustomValidationCallback = (_, cert, _, errors) =>
                (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) == 0 && cert != null && Pin(cert) == pin };
        if (peer != null) handler.ClientCertificates.Add(peer);
        var client = new HttpClient(handler) { BaseAddress = Origin, Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.Add("Origin", Origin.GetLeftPart(UriPartial.Authority));
        client.DefaultRequestHeaders.Add("X-Poe-Operator", "1");
        return client;
    }

    static X509Certificate2 Operator() => X509CertificateLoader.LoadPkcs12FromFile(Drill + "/operator.pfx", null, X509KeyStorageFlags.EphemeralKeySet);

    static async Task<AgentRegistration[]> WaitForHost(HttpClient http)
    {
        var timer = Stopwatch.StartNew();
        while (true)
        {
            try { return [.. Wire.Decode<Inventory<AgentRegistration>>(await http.GetByteArrayAsync(RoomApi.Prefix + "/agents")).Items]; }
            catch (HttpRequestException) when (timer.Elapsed < TimeSpan.FromSeconds(120)) { await Task.Delay(500); }
        }
    }

    static void HostIdentity()
    {
        string pid = Run("/usr/bin/systemctl", "show", "-p", "MainPID", "--value", "poe-rooms-host.service")[2..];
        var status = File.ReadAllLines("/proc/" + pid + "/status");
        string Field(string name) => status.Single(l => l.StartsWith(name + ":", StringComparison.Ordinal))[(name.Length + 1)..].Trim();
        string uid = Run("/usr/bin/id", "-u", "poe-rooms")[2..];
        Check(Field("Uid").Split('\t').All(u => u == uid) && uid != "0", "host service runs as poe-rooms for every UID");
        Check(new[] { "CapInh", "CapPrm", "CapEff", "CapBnd", "CapAmb" }.All(c => Field(c) == "0000000000000000") && Field("NoNewPrivs") == "1",
            "host service holds no capabilities and has no_new_privs");
        string listening = Run("/usr/bin/ss", "-Hltn");
        var lines = listening[2..].Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(l => l.Contains(":" + Port + " ")).ToArray();
        Check(lines.Length == 1 && lines[0].Contains(" 127.0.0.1:" + Port + " "), "host listens on 127.0.0.1:" + Port + " only");
        string deny = Run("/usr/bin/systemctl", "show", "-p", "IPAddressDeny", "--value", "poe-rooms-host.service");
        Check(deny.Contains("0.0.0.0/0") && deny.Contains("::/0"), "host unit denies every non-loopback IP address");
    }

    static async Task<Room> RunRoom(HttpClient http, AgentRegistration[] agents, string title)
    {
        var linux = agents.Single(a => a.ExecutionProfile == "fixture.linux");
        var synthetic = agents.Single(a => a.ExecutionProfile == "fixture.synthetic");
        const string rooms = RoomApi.Prefix + "/rooms";
        async Task<byte[]> Post<T>(string path, T body) where T : IContract
        {
            using var content = new ByteArrayContent(Wire.Encode(body));
            content.Headers.ContentType = new("application/json");
            using var response = await http.PostAsync(path, content);
            if (!response.IsSuccessStatusCode) throw new InvalidOperationException("FAIL " + path + " " + response.StatusCode);
            return await response.Content.ReadAsByteArrayAsync();
        }
        var room = Wire.Decode<Room>(await Post(rooms, new CreateRoom(Guid.NewGuid(), null, title, RoomMode.Roundtable,
            [new(linux.AgentId, "Author"), new(synthetic.AgentId, "Reviewer")], RoomLimits.Pilot, Classification.NonSensitive)));
        string path = rooms + "/" + room.RoomId;
        room = Wire.Decode<Room>(await Post(path + "/messages", new PostMessage(room.Version, Guid.NewGuid(), [], MessageKind.Question, null, "Offline drill brief.")));
        await Post(path + "/start", new RoomCommand(room.Version, Guid.NewGuid()));
        var timer = Stopwatch.StartNew();
        do
        {
            room = Wire.Decode<Room>(await http.GetByteArrayAsync(path));
            if (room.State == RoomState.Running) await Task.Delay(500);
        } while (room.State == RoomState.Running && timer.Elapsed < TimeSpan.FromMinutes(10));
        var messages = Wire.Decode<Page<Message>>(await http.GetByteArrayAsync(path + "/messages")).Items;
        Check(room.State == RoomState.Completed &&
            messages.Any(m => m.SenderId == linux.AgentId && m.Content == "Synthetic Linux assessment.") &&
            messages.Any(m => m.Kind == MessageKind.Synthesis),
            "offline synthetic room completes through the installed host, root launcher and sandboxed worker");
        return room;
    }

    static async Task<byte[]> Post<T>(HttpClient http, string path, T body) where T : IContract
    {
        using var content = new ByteArrayContent(Wire.Encode(body));
        content.Headers.ContentType = new("application/json");
        using var response = await http.PostAsync(path, content);
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException("FAIL " + path + " " + response.StatusCode);
        return await response.Content.ReadAsByteArrayAsync();
    }

    // End to end through every installed piece: the operator pauses a room over the authenticated API while the
    // Linux participant's turn is held in the launcher's own unit. The host's engine cancels the turn, the host's
    // LauncherClient half-closes, the root launcher kills the turn cgroup and returns the settled outcome, and the
    // room records Cancelled (never Unknown) and pauses.
    static async Task PausedRoom(HttpClient http, AgentRegistration[] agents)
    {
        var linux = agents.Single(a => a.ExecutionProfile == "fixture.linux");
        var synthetic = agents.Single(a => a.ExecutionProfile == "fixture.synthetic");
        const string rooms = RoomApi.Prefix + "/rooms";
        var room = Wire.Decode<Room>(await Post(http, rooms, new CreateRoom(Guid.NewGuid(), null, "Held turn", RoomMode.Roundtable,
            [new(linux.AgentId, "Author"), new(synthetic.AgentId, "Reviewer")], RoomLimits.Pilot, Classification.NonSensitive)));
        string path = rooms + "/" + room.RoomId;
        room = Wire.Decode<Room>(await Post(http, path + "/messages", new PostMessage(room.Version, Guid.NewGuid(), [], MessageKind.Question, null, "Held drill brief.")));
        HeldTurn.Slow(true);
        try
        {
            var before = HeldTurn.Existing();
            var started = Wire.Decode<Room>(await Post(http, path + "/start", new RoomCommand(room.Version, Guid.NewGuid())));
            var held = await HeldTurn.WaitPinnedAndFreeze(before, Task.Delay(Timeout.Infinite), TimeSpan.FromSeconds(240));
            var timer = Stopwatch.StartNew();
            var current = Wire.Decode<Room>(await http.GetByteArrayAsync(path));
            Check(current.State == RoomState.Running, "room is running while its Linux turn is held");
            await Post(http, path + "/pause", new RoomCommand(current.Version, Guid.NewGuid()));
            RoomEvent[] events;
            do
            {
                await Task.Delay(250);
                events = [.. Wire.Decode<Page<RoomEvent>>(await http.GetByteArrayAsync(path + "/events")).Items];
            } while (!events.Any(e => e.Kind == EventKind.TurnCompleted && e.Turn?.AgentId == linux.AgentId) && timer.Elapsed < TimeSpan.FromSeconds(60));
            var completed = events.Where(e => e.Kind == EventKind.TurnCompleted && e.Turn?.AgentId == linux.AgentId).ToArray();
            Check(completed.Length == 1 && completed[0].Turn!.Status == TurnStatus.Cancelled && !events.Any(e => e.Turn?.Status == TurnStatus.Unknown),
                "operator pause over the API settles the held Linux turn as Cancelled through host, launcher and unit (" +
                timer.Elapsed.TotalSeconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " s)");
            Check(Wire.Decode<Room>(await http.GetByteArrayAsync(path)).State == RoomState.Paused, "paused room stays paused after the turn settles");
            await NativeDrill.WaitGone(held.Nonce, held.Members);
            Check(started.State == RoomState.Running, "the held room had started");
        }
        finally { HeldTurn.Slow(false); }
    }

    internal static async Task FirstBoot()
    {
        Check(Run("/usr/bin/systemctl", "start", "poe-rooms-host.service").StartsWith("0:", StringComparison.Ordinal), "host service started");
        using var operatorCert = Operator();
        using var http = Client(operatorCert);
        var agents = await WaitForHost(http);
        Check(agents.Length == 2, "installed host enrols exactly two offline participants");
        HostIdentity();
        using var stranger = Create("1.3.6.1.5.5.7.3.2");
        foreach (var peer in new[] { null, stranger })
        {
            using var other = Client(peer);
            try { using var res = await other.GetAsync(RoomApi.Prefix + "/rooms"); Check(!res.IsSuccessStatusCode, "installed host refuses an unauthenticated client"); }
            catch (HttpRequestException) { Check(true, "installed host refuses an unauthenticated client during TLS"); }
        }
        await PausedRoom(http, agents);
        var room = await RunRoom(http, agents, "First boot");
        File.WriteAllLines(Drill + "/host-room", [room.RoomId.ToString("D"), room.Version.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
    }

    internal static async Task SecondBoot()
    {
        Check(Run("/usr/bin/systemctl", "is-enabled", "poe-rooms-host.service") == "0:enabled", "host service is enabled at boot");
        using var operatorCert = Operator();
        using var http = Client(operatorCert);
        var agents = await WaitForHost(http);
        HostIdentity();
        var saved = File.ReadAllLines(Drill + "/host-room");
        var before = Wire.Decode<Room>(await http.GetByteArrayAsync(RoomApi.Prefix + "/rooms/" + saved[0]));
        Check(before.State == RoomState.Completed && before.Version.ToString(System.Globalization.CultureInfo.InvariantCulture) == saved[1],
            "first-boot room survives the reboot unchanged in the protected store");
        await RunRoom(http, agents, "Second boot");
    }
}
