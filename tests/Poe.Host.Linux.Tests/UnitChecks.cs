using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Poe.Contracts;
using Poe.Host.Linux;
using Poe.Runtime.Linux;

internal static partial class HostChecks
{
    const string PinA = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    const string PinB = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    static string Json(string body) => "{" + body + "}";
    static string Valid(string? replace = null, string? with = null)
    {
        string text = $"\"ConfigVersion\":1,\"Enabled\":true,\"Port\":8743,\"ServerCertificateSha256\":\"{PinA}\",\"OperatorCertificateSha256\":\"{PinB}\"";
        return Json(replace == null ? text : text.Replace(replace, with));
    }

    static void Options()
    {
        var options = HostOptions.Parse(Encoding.UTF8.GetBytes(Valid()));
        Check(options.Port == 8743 && options.Enabled, "valid host configuration is accepted");
        foreach (var (bad, label) in new[] {
            (Valid("\"ConfigVersion\":1", "\"ConfigVersion\":2"), "unknown ConfigVersion"),
            (Valid("8743", "80"), "privileged port"),
            (Valid("8743", "70000"), "port above 65535"),
            (Valid(PinA, PinA.ToUpperInvariant()), "upper-case pin"),
            (Valid(PinA, PinA[..63]), "short pin"),
            (Valid(PinB, PinA), "identical server and operator pins"),
            (Valid("\"Enabled\":true", "\"Enabled\":true,\"Address\":\"0.0.0.0\""), "a listener address field"),
            (Valid("\"Enabled\":true", "\"Enabled\":true,\"Port\":9000"), "duplicate property"),
            (Valid($",\"OperatorCertificateSha256\":\"{PinB}\"", ""), "missing operator pin"),
            (Valid($"\"{PinB}\"", "null"), "null operator pin"),
            ("[]", "non-object document"),
            ("not json", "malformed JSON"),
            (Valid("\"Enabled\":true", "\"Enabled\":true,\"Pad\":\"" + new string('x', HostOptions.MaxBytes) + "\""), "oversized configuration") })
            Refuses<InvalidDataException>(() => HostOptions.Parse(Encoding.UTF8.GetBytes(bad)), "host configuration refuses " + label);
    }

    static void LoopbackPeers()
    {
        foreach (var address in new[] { "127.0.0.1", "127.8.9.10", "::1", "::ffff:127.0.0.1" })
            Check(Loopback.Accept(new IPEndPoint(IPAddress.Parse(address), 40000)), "loopback peer " + address + " accepted");
        foreach (var address in new[] { "10.0.0.1", "0.0.0.0", "::", "192.0.2.1", "::ffff:10.1.2.3", "fe80::1", "169.254.0.1" })
            Check(!Loopback.Accept(new IPEndPoint(IPAddress.Parse(address), 40000)), "non-loopback peer " + address + " refused");
        Check(!Loopback.Accept(null), "connection without a peer address refused");
        Check(!Loopback.Accept(new UnixDomainSocketEndPoint("/tmp/x.sock")), "Unix socket peer refused on the TCP listener");
        Check(!Loopback.Accept(new DnsEndPoint("localhost", 1)), "unresolved peer refused");
    }

    static string[] Status(string uid = "990\t990\t990\t990", string capEff = "0000000000000000", string noNew = "1",
        string capPrm = "0000000000000000", string capInh = "0000000000000000", string capAmb = "0000000000000000") =>
        ["Name:\thost", "Uid:\t" + uid, "Gid:\t990\t990\t990\t990", "CapInh:\t" + capInh, "CapPrm:\t" + capPrm,
         "CapEff:\t" + capEff, "CapBnd:\t0000000000000000", "CapAmb:\t" + capAmb, "NoNewPrivs:\t" + noNew];

    static void Identity()
    {
        HostIdentity.Require(990, Status());
        Check(true, "unprivileged host identity with no capabilities and no_new_privs accepted");
        foreach (var (euid, status, label) in new (uint, string[], string)[] {
            (0, Status(), "effective root"),
            (990, Status(uid: "990\t990\t0\t990"), "saved root UID"),
            (990, Status(uid: "0\t990\t990\t990"), "real root UID"),
            (990, Status(uid: "990\t990\t990"), "malformed UID line"),
            (990, Status(capEff: "0000000000200000"), "an effective capability"),
            (990, Status(capPrm: "0000000000000001"), "a permitted capability"),
            (990, Status(capInh: "0000000000000400"), "an inheritable capability"),
            (990, Status(capAmb: "0000000000000400"), "an ambient capability"),
            (990, Status(noNew: "0"), "missing no_new_privs"),
            (990, Status().Where(l => !l.StartsWith("CapEff")).ToArray(), "unreadable capability set"),
            (990, [.. Status(), "CapEff:\t0000000000000000"], "duplicated status field") })
            Refuses<UnauthorizedAccessException>(() => HostIdentity.Require(euid, status), "host refuses " + label);
    }

    static void EgressProbe()
    {
        foreach (var error in new[] { SocketError.AccessDenied, SocketError.NetworkUnreachable, SocketError.HostUnreachable })
        {
            Egress.Require(_ => error);
            Check(true, "egress probe refused with " + error + " lets the host start");
        }
        foreach (var error in new[] { SocketError.Success, SocketError.ConnectionRefused, SocketError.TimedOut, SocketError.MessageSize })
            Refuses<UnauthorizedAccessException>(() => Egress.Require(_ => error), "host stops when non-loopback send reports " + error);
        var targets = new List<IPEndPoint>();
        Egress.Require(t => { targets.Add(t); return SocketError.AccessDenied; });
        Check(targets.Select(t => t.Address.ToString()).SequenceEqual(["192.0.2.1", "2001:db8::1"]) && targets.All(t => !IPAddress.IsLoopback(t.Address)),
            "egress probes target reserved non-loopback IPv4 and IPv6 addresses");
        Egress.Require(t => t.AddressFamily == AddressFamily.InterNetworkV6 ? SocketError.AddressFamilyNotSupported : SocketError.AccessDenied);
        Check(true, "a kernel without IPv6 passes the IPv6 probe");
        Refuses<UnauthorizedAccessException>(() => Egress.Require(t => t.AddressFamily == AddressFamily.InterNetwork ? SocketError.AddressFamilyNotSupported : SocketError.AccessDenied),
            "host stops when the IPv4 probe cannot run at all");
        foreach (var error in new[] { SocketError.Success, SocketError.ConnectionRefused, SocketError.TimedOut })
            Refuses<UnauthorizedAccessException>(() => Egress.Require(t => t.AddressFamily == AddressFamily.InterNetworkV6 ? error : SocketError.AccessDenied),
                "host stops when the IPv6 probe reports " + error);
        var v6 = Egress.Send(new IPEndPoint(IPAddress.Parse("2001:db8::1"), 9));
        Check(Enum.IsDefined(v6), "real IPv6 probe returns an outcome instead of throwing (" + v6 + ")");
    }

    sealed class FakeTree : Dictionary<string, Entry>
    {
        internal Entry Lookup(string path) => TryGetValue(path, out var e) ? e : new(EntryKind.Missing, 0, 0, 0);
    }

    const uint Me = 990;
    static FakeTree Tree()
    {
        var tree = new FakeTree {
            ["/"] = new(EntryKind.Directory, 0, 0x41ed, 2),
            ["/var"] = new(EntryKind.Directory, 0, 0x41ed, 2),
            ["/var/lib"] = new(EntryKind.Directory, 0, 0x41ed, 2),
            ["/var/lib/poe-rooms"] = new(EntryKind.Directory, Me, 0x41c0, 2),
            ["/var/lib/poe-rooms/host.json"] = new(EntryKind.Regular, Me, 0x8180, 1),
            ["/var/lib/poe-rooms/server.pem"] = new(EntryKind.Regular, Me, 0x8180, 1),
        };
        return tree;
    }

    static void StoreRules()
    {
        ProtectedStore Store(FakeTree t) => new("/var/lib/poe-rooms", Me, t.Lookup);
        Check(Store(Tree()).CheckConfigured(), "private root, configuration and key accepted");
        var unconfigured = Tree(); unconfigured.Remove("/var/lib/poe-rooms/host.json");
        Check(!Store(unconfigured).CheckConfigured(), "missing configuration means not configured, not a weaker mode");
        void Bad(string label, Action<FakeTree> change)
        {
            var t = Tree(); change(t);
            Refuses<UnauthorizedAccessException>(() => Store(t).CheckConfigured(), "store refuses " + label);
        }
        Bad("a group-readable root", t => t["/var/lib/poe-rooms"] = t["/var/lib/poe-rooms"] with { Mode = 0x41e8 });
        Bad("a root with setgid", t => t["/var/lib/poe-rooms"] = t["/var/lib/poe-rooms"] with { Mode = 0x45c0 });
        Bad("a foreign-owned root", t => t["/var/lib/poe-rooms"] = t["/var/lib/poe-rooms"] with { Uid = 1000 });
        Bad("a root-owned root", t => t["/var/lib/poe-rooms"] = t["/var/lib/poe-rooms"] with { Uid = 0 });
        Bad("a symbolic-link root", t => t["/var/lib/poe-rooms"] = new(EntryKind.Link, Me, 0xa1ff, 1));
        Bad("a missing root", t => t.Remove("/var/lib/poe-rooms"));
        Bad("a regular file in place of the root", t => t["/var/lib/poe-rooms"] = new(EntryKind.Regular, Me, 0x81c0, 1));
        Bad("an ancestor owned by another account", t => t["/var/lib"] = t["/var/lib"] with { Uid = 1000 });
        Bad("a group-writable ancestor", t => t["/var/lib"] = t["/var/lib"] with { Mode = 0x41fd });
        Bad("a world-writable ancestor without sticky", t => t["/var"] = t["/var"] with { Mode = 0x41ff });
        Bad("a symbolic-link ancestor", t => t["/var/lib"] = new(EntryKind.Link, 0, 0xa1ff, 1));
        foreach (var file in new[] { "host.json", "server.pem" })
        {
            string path = "/var/lib/poe-rooms/" + file;
            Bad(file + " readable by its group", t => t[path] = t[path] with { Mode = 0x81a0 });
            Bad(file + " readable by others", t => t[path] = t[path] with { Mode = 0x81a4 });
            Bad(file + " that is executable", t => t[path] = t[path] with { Mode = 0x81c0 });
            Bad(file + " that is read-only for its owner", t => t[path] = t[path] with { Mode = 0x8100 });
            Bad(file + " owned by another account", t => t[path] = t[path] with { Uid = 1000 });
            Bad(file + " owned by root", t => t[path] = t[path] with { Uid = 0 });
            Bad(file + " as a symbolic link", t => t[path] = new(EntryKind.Link, Me, 0xa1ff, 1));
            Bad(file + " with a second hard link", t => t[path] = t[path] with { Links = 2 });
            Bad(file + " as a directory", t => t[path] = new(EntryKind.Directory, Me, 0x41c0, 2));
            Bad(file + " as a device or FIFO", t => t[path] = new(EntryKind.Other, Me, 0x1180, 1));
        }
        var missingKey = Tree(); missingKey.Remove("/var/lib/poe-rooms/server.pem");
        Refuses<UnauthorizedAccessException>(() => Store(missingKey).CheckConfigured(), "store refuses a configuration without its server key");
        var sticky = Tree();
        sticky["/var/lib"] = sticky["/var/lib"] with { Mode = 0x43ff };
        Check(Store(sticky).CheckConfigured(), "sticky world-writable ancestor accepted when the next component is root's");
        var stickyForeign = new FakeTree {
            ["/"] = new(EntryKind.Directory, 0, 0x41ed, 2), ["/tmp"] = new(EntryKind.Directory, 0, 0x43ff, 2),
            ["/tmp/other"] = new(EntryKind.Directory, 1000, 0x41ed, 2), ["/tmp/other/state"] = new(EntryKind.Directory, Me, 0x41c0, 2) };
        Refuses<UnauthorizedAccessException>(() => new ProtectedStore("/tmp/other/state", Me, stickyForeign.Lookup).CheckAncestors(),
            "store refuses a foreign-owned directory below a sticky ancestor");
        var stickyChildForeign = new FakeTree {
            ["/"] = new(EntryKind.Directory, 0, 0x41ed, 2), ["/tmp"] = new(EntryKind.Directory, 0, 0x43ff, 2),
            ["/tmp/state"] = new(EntryKind.Directory, 1000, 0x41c0, 2) };
        Refuses<UnauthorizedAccessException>(() => new ProtectedStore("/tmp/state", Me, stickyChildForeign.Lookup).CheckAncestors(),
            "store refuses a sticky ancestor whose child belongs to another account");
        foreach (var root in new[] { "var/lib/poe-rooms", "/var/lib/../lib/poe-rooms", "/var/lib/poe-rooms/", "/" })
            Refuses<UnauthorizedAccessException>(() => new ProtectedStore(root, Me, Tree().Lookup), "store refuses non-canonical root " + root);

        var data = Tree();
        string created = "";
        string dir = new ProtectedStore("/var/lib/poe-rooms", Me, data.Lookup).PrepareData(p => { created = p; data[p] = new(EntryKind.Directory, Me, 0x41c0, 2); });
        Check(created == "/var/lib/poe-rooms/rooms" && dir == created, "missing Rooms data directory is created as the root's only new child");
        void BadData(string label, Action<FakeTree> change)
        {
            var t = Tree(); t["/var/lib/poe-rooms/rooms"] = new(EntryKind.Directory, Me, 0x41c0, 2); change(t);
            Refuses<UnauthorizedAccessException>(() => new ProtectedStore("/var/lib/poe-rooms", Me, t.Lookup).PrepareData(_ => throw new InvalidOperationException()),
                "store refuses " + label);
        }
        BadData("a shared Rooms data directory", t => t["/var/lib/poe-rooms/rooms"] = t["/var/lib/poe-rooms/rooms"] with { Mode = 0x41f8 });
        BadData("a linked Rooms data directory", t => t["/var/lib/poe-rooms/rooms"] = new(EntryKind.Link, Me, 0xa1ff, 1));
        BadData("a regular file in place of the Rooms data directory", t => t["/var/lib/poe-rooms/rooms"] = new(EntryKind.Regular, Me, 0x81c0, 1));
        BadData("a foreign Rooms data directory", t => t["/var/lib/poe-rooms/rooms"] = t["/var/lib/poe-rooms/rooms"] with { Uid = 0 });
        foreach (var name in new[] { "rooms.sqlite", "rooms.sqlite-wal", "rooms.sqlite-shm", "rooms.sqlite-journal", "rooms.lock" })
        {
            BadData("a linked " + name, t => t["/var/lib/poe-rooms/rooms/" + name] = new(EntryKind.Link, Me, 0xa1ff, 1));
            BadData("a shared " + name, t => t["/var/lib/poe-rooms/rooms/" + name] = new(EntryKind.Regular, Me, 0x81a4, 1));
            BadData("a hard-linked " + name, t => t["/var/lib/poe-rooms/rooms/" + name] = new(EntryKind.Regular, Me, 0x8180, 2));
        }
        var good = Tree();
        good["/var/lib/poe-rooms/rooms"] = new(EntryKind.Directory, Me, 0x41c0, 2);
        good["/var/lib/poe-rooms/rooms/rooms.sqlite"] = new(EntryKind.Regular, Me, 0x8180, 1);
        Check(new ProtectedStore("/var/lib/poe-rooms", Me, good.Lookup).PrepareData(_ => throw new InvalidOperationException()) == "/var/lib/poe-rooms/rooms",
            "existing private Rooms store accepted without changes");
    }

    [DllImport("libc", SetLastError = true)] static extern int link(string from, string to);
    [DllImport("libc", SetLastError = true)] static extern int chown(string path, uint owner, uint group);

    // The same rules against the real filesystem through lstat and O_NOFOLLOW.
    static void RealStore()
    {
        string root = TempDirectory();
        try
        {
            uint me = Posix.geteuid();
            var store = new ProtectedStore(root, me);
            Check(!store.CheckConfigured(), "real private directory without configuration is not configured");
            File.WriteAllText(store.Config, Valid());
            File.WriteAllText(store.ServerKey, "fixture");
            File.SetUnixFileMode(store.Config, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.SetUnixFileMode(store.ServerKey, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            Check(store.CheckConfigured(), "real 0700 directory with 0600 files accepted");
            Check(Encoding.UTF8.GetString(store.ReadPrivate(store.Config, HostOptions.MaxBytes)) == Valid(), "configuration read without following links");
            File.SetUnixFileMode(store.ServerKey, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
            Refuses<UnauthorizedAccessException>(() => store.CheckConfigured(), "real group-readable server key refused");
            File.SetUnixFileMode(store.ServerKey, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            string elsewhere = Path.Combine(root, "elsewhere.pem");
            File.Move(store.ServerKey, elsewhere);
            File.CreateSymbolicLink(store.ServerKey, elsewhere);
            Refuses<UnauthorizedAccessException>(() => store.CheckConfigured(), "real symbolic-link server key refused");
            Refuses<UnauthorizedAccessException>(() => store.ReadPrivate(store.ServerKey, 100), "reading a linked key refuses");
            Refuses<UnauthorizedAccessException>(() => Posix.OpenNoFollow(store.ServerKey).Dispose(), "opening state never follows a link that appears after the checks");
            File.Delete(store.ServerKey);
            Check(link(elsewhere, store.ServerKey) == 0, "fixture hard link created");
            Refuses<UnauthorizedAccessException>(() => store.CheckConfigured(), "real hard-linked server key refused");
            File.Delete(elsewhere);
            Check(store.CheckConfigured(), "single remaining link accepted again");
            File.SetUnixFileMode(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.OtherExecute);
            Refuses<UnauthorizedAccessException>(() => store.CheckConfigured(), "real traversable-by-others root refused");
            File.SetUnixFileMode(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            string data = store.PrepareData();
            Check(File.GetUnixFileMode(data) == (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute), "real Rooms data directory created 0700");
            Refuses<UnauthorizedAccessException>(() => new ProtectedStore(root, me + 1).CheckConfigured(), "real directory owned by another account refused");
        }
        finally { Directory.Delete(root, true); }
        if (Posix.geteuid() == 0)
        {
            string foreign = TempDirectory();
            try
            {
                var store = new ProtectedStore(foreign, 0);
                File.WriteAllText(store.Config, Valid());
                File.WriteAllText(store.ServerKey, "fixture");
                File.SetUnixFileMode(store.Config, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                File.SetUnixFileMode(store.ServerKey, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                Check(chown(store.ServerKey, 65534, 65534) == 0, "fixture key given to nobody");
                Refuses<UnauthorizedAccessException>(() => store.CheckConfigured(), "real server key with a foreign owner refused");
            }
            finally { Directory.Delete(foreign, true); }
        }
        else Console.WriteLine("NOTE real foreign-owner chown check needs root; covered by the injected owner checks above");
    }

    static void CertificatePins()
    {
        using var server = Certificate(ServerAuth);
        Check(Certificates.RequireServer(server, Pin(server)) == server, "pinned 127.0.0.1 server certificate accepted");
        using var other = Certificate(ServerAuth);
        Refuses<InvalidDataException>(() => Certificates.RequireServer(server, Pin(other)), "server certificate with another pin refused");
        using var dns = Certificate(ServerAuth, loopbackSan: false);
        Refuses<InvalidDataException>(() => Certificates.RequireServer(dns, Pin(dns)), "server certificate without the 127.0.0.1 address refused");
        using var client = Certificate(ClientAuth);
        Refuses<InvalidDataException>(() => Certificates.RequireServer(client, Pin(client)), "server certificate without server-auth usage refused");
        using var expired = Certificate(ServerAuth, expiresMinutes: -5);
        Refuses<InvalidDataException>(() => Certificates.RequireServer(expired, Pin(expired)), "expired server certificate refused");
        using var publicOnly = X509CertificateLoader.LoadCertificate(server.RawData);
        Refuses<InvalidDataException>(() => Certificates.RequireServer(publicOnly, Pin(publicOnly)), "server certificate without its key refused");
        Check(Certificates.Operator(client, Pin(client)), "pinned operator client certificate accepted");
        using var stranger = Certificate(ClientAuth);
        Check(!Certificates.Operator(stranger, Pin(client)), "another client certificate refused");
        Check(!Certificates.Operator(server, Pin(server)), "server-auth certificate refused as an operator");
        using var oldClient = Certificate(ClientAuth, expiresMinutes: -5);
        Check(!Certificates.Operator(oldClient, Pin(oldClient)), "expired operator certificate refused");
        Check(!Certificates.Operator(null, Pin(client)), "missing operator certificate refused");
        using var key = System.Security.Cryptography.RSA.Create(2048);
        string serverPem = server.ExportCertificatePem() + "\n" + server.GetRSAPrivateKey()!.ExportPkcs8PrivateKeyPem();
        using (var loaded = Certificates.LoadServer(serverPem))
            Check(Pin(loaded) == Pin(server) && loaded.HasPrivateKey, "server.pem with certificate and key loads");
        foreach (var (pem, label) in new[] {
            ("", "an empty server.pem"), ("not a pem", "text that is not PEM"), ("\0\0\0", "binary bytes"),
            (server.ExportCertificatePem(), "a certificate without its key"), (key.ExportPkcs8PrivateKeyPem(), "a key without its certificate"),
            (server.ExportCertificatePem() + "\n-----BEGIN PRIVATE KEY-----\n!!!!\n-----END PRIVATE KEY-----\n", "a key that is not base64"),
            (server.ExportCertificatePem() + "\n-----BEGIN PRIVATE KEY-----\nAAAA\n-----END PRIVATE KEY-----\n", "a truncated key"),
            (server.ExportCertificatePem() + "\n" + key.ExportEncryptedPkcs8PrivateKeyPem("pw",
                new System.Security.Cryptography.PbeParameters(System.Security.Cryptography.PbeEncryptionAlgorithm.Aes256Cbc,
                System.Security.Cryptography.HashAlgorithmName.SHA256, 1000)), "an encrypted key"),
            (server.ExportCertificatePem() + "\n" + key.ExportPkcs8PrivateKeyPem(), "a key for another certificate") })
            Refuses<InvalidDataException>(() => Certificates.LoadServer(pem).Dispose(), "server.pem refused cleanly: " + label);
    }

    static async Task Policy()
    {
        var actor = new Caller(Guid.NewGuid());
        var policy = new LinuxRoomsHost.LinuxPolicy(actor);
        var agent = LauncherProtocol.Registration;
        var room = new Room(Guid.NewGuid(), null, "policy", RoomMode.Roundtable, RoomState.Running, 3, DateTimeOffset.UtcNow,
            [new(agent.AgentId, "A"), new(LinuxRoomsHost.Synthetic.Agent, "B")], RoomLimits.Pilot, Classification.NonSensitive,
            LinuxRoomsHost.PolicyVersion, Visibility.Room, [agent.ProviderId, LinuxRoomsHost.Synthetic.Provider]);
        var request = Request(room.RoomId);
        async Task Decide(PolicyDecision expected, string label, Caller? c = null, Room? r = null, AgentRegistration? a = null, TurnRequest? t = null) =>
            Check(await policy.AuthorizeTurnAsync(c ?? actor, r ?? room, a ?? agent, t ?? request, default) == expected, label);
        await Decide(PolicyDecision.Permitted, "policy permits the enrolled Linux fixture turn");
        await Decide(PolicyDecision.Denied, "policy requires the authenticated operator", c: new(Guid.NewGuid()));
        await Decide(PolicyDecision.Denied, "policy requires its policy version", r: room with { PolicyVersion = "pilot.readonly.v1" });
        await Decide(PolicyDecision.Denied, "policy requires Roundtable", r: room with { Mode = RoomMode.Debate });
        await Decide(PolicyDecision.Denied, "policy refuses private classification", r: room with { Classification = Classification.Private });
        await Decide(PolicyDecision.Denied, "policy binds the room", t: request with { RoomId = Guid.NewGuid() });
        await Decide(PolicyDecision.Denied, "policy binds the agent", t: request with { AgentId = Guid.NewGuid() });
        await Decide(PolicyDecision.Denied, "policy requires the fixture.linux profile", a: agent with { ExecutionProfile = "native.codex" });
        await Decide(PolicyDecision.Denied, "policy refuses a provider outside the room", r: room with { AllowedProviderIds = [LinuxRoomsHost.Synthetic.Provider] });
        await Decide(PolicyDecision.Denied, "policy requires an enabled registration", a: agent with { Enabled = false });
        await Decide(PolicyDecision.Denied, "policy requires permitted entitlement", a: agent with { PolicyStatus = Entitlement.Unknown });
        await Decide(PolicyDecision.Denied, "policy allows StructuredResponse only", t: request with { AllowedCapabilities = [Capability.ReadOnlyTools] });
        await Decide(PolicyDecision.Denied, "policy refuses an enrolled tool capability", a: agent with { Capabilities = [Capability.StructuredResponse, Capability.ReadOnlyTools] });
        Check(await policy.AuthorizeToolAsync(actor, null!, default) == PolicyDecision.Denied, "tools are never authorized on the Linux host");
    }

    static void Accounts()
    {
        string[] passwd = ["root:x:0:0:root:/root:/bin/bash", "poe-rooms:x:991:991:Poe Rooms host:/nonexistent:/usr/sbin/nologin",
            "poe-rooms2:x:992:992::/:/usr/sbin/nologin"];
        Check(LauncherService.HostAccount(passwd, "poe-rooms") == 991, "launcher resolves the single host account");
        foreach (var (lines, label) in new (string[], string)[] {
            (["root:x:0:0:root:/root:/bin/bash"], "a missing account"),
            ([.. passwd, "poe-rooms:x:993:993::/:/usr/sbin/nologin"], "a duplicated account"),
            (["poe-rooms:x:0:0::/:/usr/sbin/nologin"], "a root host account"),
            (["poe-rooms:x:-1:991::/:/usr/sbin/nologin"], "a malformed UID"),
            (["poe-rooms:x:99a:991::/:/usr/sbin/nologin"], "a non-numeric UID"),
            (["poe-rooms:x:991:991::/"], "a truncated entry") })
            Refuses<InvalidDataException>(() => LauncherService.HostAccount(lines, "poe-rooms"), "launcher refuses " + label);
        foreach (var (pid, fds, label) in new (string?, string?, string)[] {
            (null, "1", "no LISTEN_PID"), ("1", "1", "another process's socket"), (Environment.ProcessId.ToString(), "2", "two sockets"),
            (Environment.ProcessId.ToString(), null, "no LISTEN_FDS"), (Environment.ProcessId.ToString(), "0", "no socket") })
            Refuses<InvalidDataException>(() => LauncherService.Activated(pid, fds, Environment.ProcessId), "launcher refuses activation with " + label);
    }
}
