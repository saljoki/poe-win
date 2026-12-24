using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Poe.Collaboration.Engine;
using Poe.Alpha.Onboarding;
using Poe.Contracts;
using PoeWin;

internal static class HostFeatureChecks
{
    static void Config(string basic, Func<string, bool> host, Action<bool, string> check)
    {
        string[] names = [.. typeof(RoomsPilot.FeatureOptions).GetProperties(BindingFlags.Instance | BindingFlags.Public).Select(p => p.Name)];
        string Seat(string family, string account, Guid? agent = null, Guid? provider = null) => JsonSerializer.Serialize(new RoomsPilot.SeatOptions(family,
            agent ?? Guid.NewGuid(), provider ?? Guid.NewGuid(), "fixture-model", "S-1-5-21-100-200-300-" + account, @"C:\Fixture\node.exe", new string('a', 64),
            new string('b', 64), DateTimeOffset.UnixEpoch, family == "codex" ? ["codex.apply_patch_reads"] : null)).Replace("+00:00", "Z", StringComparison.Ordinal);
        string claude = Seat("claude", "1001"), codex = Seat("codex", "1002");
        var seats = new Dictionary<string, string>
        {
            ["no seats"] = "", ["null seats"] = ",\"Seats\":null", ["an empty seat list"] = ",\"Seats\":[]"
        };
        var fixtures = ((Guid Agent, Guid Provider)[])typeof(AlphaRooms).GetField("FixtureIds", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        (string, string[])[] lists =
        [
            ("a claude seat", [claude]), ("a codex seat", [codex]), ("both seats", [claude, codex]), ("both seats the other way round", [codex, claude]),
            ("two seats of one account", [claude, Seat("codex", "1001")]),
            .. fixtures.SelectMany((f, i) => new (string, string[])[]
            {
                ("fixture agent " + i, [Seat("claude", "1001", agent: f.Agent), codex]), ("fixture provider " + i, [claude, Seat("codex", "1002", provider: f.Provider)])
            })
        ];
        foreach (var (name, list) in lists) seats.Add(name, ",\"Seats\":[" + string.Join(',', list) + "]");
        static string Object(IEnumerable<string> on, string other = "") => "{" + string.Join(',', on.Select(n => $"\"{n}\":true").Append(other).Where(m => m != "")) + "}";

        // Every pair of switches, every set of those that the host accepts beside the synthetic room, that whole set with each
        // other switch, and every form that is not a plain set.
        string[] beside = [.. names.Where(n => host("{" + basic + ",\"ConfigVersion\":2,\"Features\":" + Object(new[] { "SyntheticRoom", n }.Distinct()) + "}"))];
        var sets = names.SelectMany(a => names.Select(b => new[] { a, b }.Distinct()))
            .Concat(Enumerable.Range(0, 1 << beside.Length).Select(bits => beside.Where((_, i) => (bits >> i & 1) != 0)))
            .Concat(names.Except(beside).Select(n => beside.Append(n))).Select(on => Object(on)).ToHashSet();
        string[] odd = ["null", "[]", "true", "\"\"", .. names.SelectMany(n => new[] { $"{{\"{n}\":false}}", $"{{\"{n}\":null}}", $"{{\"{n}\":1}}", $"{{\"{n}\":\"true\"}}",
            $"{{\"{n.ToLowerInvariant()}\":true}}", Object([n], $"\"{n}\":true"), Object([n], "\"Other\":false"),
            Object([n], string.Join(',', names.Where(m => m != n).Select(m => $"\"{m}\":false"))) })];
        var files = new List<(string Name, string File)>();
        void Add(string name, string members)
        {
            files.Add((name, "{" + basic + members + "}"));
            files.Add((name + ", switched off", "{" + basic.Replace("\"Enabled\":true", "\"Enabled\":false", StringComparison.Ordinal) + members + "}"));
        }
        foreach (string features in sets.Concat(odd)) Add(features, ",\"ConfigVersion\":2,\"Features\":" + features);
        foreach (string features in names.Select(n => Object([n])).Concat(["{}", "null", Object(["AlphaRoom", "SyntheticRoom"]), Object(["SyntheticRoom", "Artifacts"])]))
            foreach (var (name, members) in seats) Add(features + " with " + name, ",\"ConfigVersion\":2,\"Features\":" + features + members);
        foreach (string version in new[] { "", ",\"ConfigVersion\":0", ",\"ConfigVersion\":1", ",\"ConfigVersion\":2", ",\"ConfigVersion\":3", ",\"ConfigVersion\":\"2\"", ",\"ConfigVersion\":null" })
            foreach (string features in new[] { "", ",\"Features\":null", ",\"Features\":{}", ",\"Features\":" + Object(["SyntheticRoom"]) }) Add("version " + version + features, version + features);

        var answers = files.Select(f => (f.Name, Host: host(f.File), Preflight: PilotConfigReport.Read(Encoding.UTF8.GetBytes(f.File), DateTimeOffset.UtcNow))).ToArray();
        var apart = answers.Where(a => a.Host != a.Preflight.Valid).Select(a => $"{a.Name}: the host {(a.Host ? "accepts" : "refuses")} it, preflight says {a.Preflight.Code}").ToArray();
        check(apart.Length == 0, $"the onboarding preflight answers as the host does. {apart.Length} of {files.Count} files differ. {string.Join("; ", apart.Take(12))}".TrimEnd());
        check(answers.Count(a => a.Host) > 128 && answers.Count(a => !a.Host) > 128 && answers.Any(a => a.Host && a.Name.EndsWith("with both seats")), "the compared files include many that are accepted and many that are refused");
    }

    // What the host refuses in Seats once it is on, the preflight must report while it is still off. The preflight misses a few refusals,
    // whether Rooms is on or off, and they are left out here: the host's own account, which the file does not show, the IDs of the
    // synthetic participants, a consent time of year one, and a client path that Windows would read as a different one.
    static void Seats(string basic, Func<string, RoomsPilot.Options> read, Action<bool, string> check)
    {
        static string Text(RoomsPilot.SeatOptions? seat) => JsonSerializer.Serialize(seat).Replace("+00:00", "Z", StringComparison.Ordinal);
        var claude = SeatHostChecks.Entry("claude");
        var codex = SeatHostChecks.Entry("codex");
        string risk = codex.AcceptedRisks!.Single();
        (string Name, bool Good, string Seats)[] files =
        [
            ("no seats", true, "[]"), ("null", true, "null"), ("a claude seat", true, $"[{Text(claude)}]"), ("a codex seat", true, $"[{Text(codex)}]"), ("both seats", true, $"[{Text(codex)},{Text(claude)}]"),
            ("something that is not a list", false, "{}"), ("a null seat", false, "[null]"), ("an unknown member", false, $"[{Text(claude).Replace("\"Family\"", "\"Password\":\"x\",\"Family\"")}]"),
            ("a consent without Z", false, $"[{JsonSerializer.Serialize(claude)}]"),
            .. new (string, RoomsPilot.SeatOptions[])[]
            {
                ("two claude seats", [claude, SeatHostChecks.Entry("claude")]), ("three seats", [claude, codex, SeatHostChecks.Entry("claude")]), ("an unknown family", [claude with { Family = "gemini" }]),
                ("a family in other case", [claude with { Family = "Claude" }]), ("no consent", [claude with { OperatorConsentUtc = null }]), ("a consent in the future", [claude with { OperatorConsentUtc = DateTimeOffset.UtcNow.AddHours(1) }]),
                ("one ID twice", [claude with { ProviderId = claude.AgentId }]), ("an ID of the other seat", [claude, codex with { AgentId = claude.ProviderId }]), ("an empty ID", [claude with { AgentId = Guid.Empty }]),
                ("no accepted risk", [codex with { AcceptedRisks = null }]), ("an unknown risk", [codex with { AcceptedRisks = [risk, "codex.unknown"] }]), ("another family's risk", [claude with { AcceptedRisks = [risk] }]),
                ("a script for a client", [claude with { Executable = @"C:\tools\claude.cmd" }]), ("a system account", [claude with { AccountSid = "S-1-5-18" }]), ("a damaged hash", [claude with { ExecutableSha256 = "a" }])
            }.Select(f => (f.Item1, false, "[" + string.Join(',', f.Item2.Select(Text)) + "]"))
        ];
        foreach (var (name, good, seats) in files)
        {
            bool host;
            try { SeatHostChecks.Plan(read(",\"Seats\":" + seats)); host = true; }
            catch (Exception e) when (e is InvalidDataException or JsonException) { host = false; }
            string on = "{" + basic + ",\"Seats\":" + seats + "}";
            bool Preflight(string file) => PilotConfigReport.Read(Encoding.UTF8.GetBytes(file), DateTimeOffset.UtcNow).Valid;
            check(host == good && Preflight(on) == good && Preflight(on.Replace("\"Enabled\":true", "\"Enabled\":false", StringComparison.Ordinal)) == good,
                $"Seats with {name}: the host {(good ? "accepts" : "refuses")} them once it is on, and the preflight says so while it is off");
        }
    }

    internal static async Task Run(X509Certificate2 server, X509Certificate2 peer, bool loopback)
    {
        string data = Integration.PrivateDirectory();
        string config = Path.Combine(data, "pilot.json");
        var cert = server.GetCertHashString(HashAlgorithmName.SHA256);
        var client = peer.GetCertHashString(HashAlgorithmName.SHA256);
        // Hold the actual endpoint throughout the refusal. Even a bind immediately followed
        // by close now fails with an address-in-use error before the expected refusal.
        using var reservation = loopback ? new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) : null;
        if (reservation is not null)
        {
            reservation.ExclusiveAddressUse = true;
            reservation.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            reservation.Listen(1);
        }
        int port = reservation is null ? 18741 : ((IPEndPoint)reservation.LocalEndPoint!).Port;
        string basic = $"\"Enabled\":true,\"Port\":{port},\"ServerCertificate\":\"{cert}\",\"OperatorCertificate\":\"{client}\"";
        RoomsPilot.Options Read(string members)
        {
            File.WriteAllText(config, "{" + basic + members + "}");
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(config, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            return RoomsPilot.ReadOptions(new FileInfo(config));
        }
        static void Check(bool ok, string name)
        {
            if (!ok) throw new InvalidOperationException(name);
            Console.WriteLine("PASS " + name);
        }
        void Refuse<T>(string members, Func<T, bool> reason, string name) where T : Exception
        {
            try { Read(members); }
            catch (T error) when (reason(error)) { Check(true, name); return; }
            throw new InvalidOperationException("Unexpectedly accepted " + name);
        }
        const string unavailable = "Unsupported Rooms feature combination. Enable SyntheticRoom with optional Artifacts, Tools, LiveSessions, SavedSessions, Connectors, Engineering and PersonalMemory, or Channels or project memory maintenance alone.";
        try
        {
            Check(Read("").ConfigVersion == 1, "legacy pilot configuration defaults to version 1");
            Refuse<InvalidDataException>(",\"ConfigVersion\":3", e => e.Message.StartsWith("Unsupported Rooms ConfigVersion.", StringComparison.Ordinal), "unknown local host configuration version refused");
            Refuse<InvalidDataException>(",\"ConfigVersion\":1,\"Features\":{}", e => e.Message == "Rooms Features requires ConfigVersion 2.", "requesting the feature section in v1 refused");
            foreach (var version in new[] { 1, 2 })
                Check(Read($",\"ConfigVersion\":{version},\"Features\":null").Features == null, "null features are equivalent to omission in version " + version);
            Refuse<JsonException>(",\"ConfigVersion\":2,\"Features\":{\"unknown\":false}", e => e.Path == "$.Features.unknown", "unknown feature name refused even when false");
            Refuse<JsonException>(",\"ConfigVersion\":2,\"Features\":{\"Tools\":true,\"Tools\":false}", e => e.Message.Contains("duplicate", StringComparison.OrdinalIgnoreCase) && e.Message.Contains("Tools", StringComparison.Ordinal), "duplicate feature switch refused");
            Refuse<JsonException>(",\"ConfigVersion\":2,\"Features\":{\"Tools\":\"true\"}", e => e.Path == "$.Features.Tools" && e.InnerException is InvalidOperationException, "string in place of boolean switch refused");
            Refuse<InvalidDataException>(",\"ConfigVersion\":2,\"Features\":{\"ProjectMemory\":true,\"SyntheticRoom\":true}",
                e => e.Message == unavailable, "project memory and the synthetic exercise cannot be enabled together");
            Refuse<InvalidDataException>(",\"ConfigVersion\":2,\"Features\":{\"ProjectMemory\":true,\"Artifacts\":true}",
                e => e.Message == unavailable, "project memory cannot mount the workspace report");
            Refuse<InvalidDataException>(",\"ConfigVersion\":2,\"Features\":{\"ProjectMemory\":true,\"SyntheticRoom\":true,\"Artifacts\":true}",
                e => e.Message == unavailable, "synthetic reports cannot be combined with memory maintenance");
            foreach (var feature in new[] { "AgentRegistry", "Tools", "AdditionalProviders",
                         "LiveSessions", "Engineering", "Artifacts", "SavedSessions", "Connectors", "PersonalMemory" })
                Refuse<InvalidDataException>(",\"ConfigVersion\":2,\"Features\":{\"" + feature + "\":true}", e => e.Message == unavailable, "unmounted " + feature + " refused");

            // The onboarding preflight must read Features as this host does. The switches come from the host's own record,
            // so a new one is compared at once.
            Config(basic, file =>
            {
                File.WriteAllText(config, file);
                try { RoomsPilot.ReadOptions(new FileInfo(config)); return true; }
                catch (Exception e) when (e is InvalidDataException or JsonException) { return false; }
            }, Check);
            Seats(basic, Read, Check);
            Refuse<InvalidDataException>(",\"ConfigVersion\":2,\"Features\":{\"PersonalMemory\":true}", e => e.Message == unavailable, "a switch that needs the synthetic room is refused alone");

            // The preceding refusal left an enabled pilot with a true extension switch on disk.
            try
            {
                await RoomsPilot.ServeAsync(data).WaitAsync(TimeSpan.FromSeconds(10));
                throw new InvalidOperationException("Startup accepted an unmounted feature.");
            }
            catch (InvalidDataException ex) when (ex.Message == unavailable)
            {
                Check(!Directory.Exists(Path.Combine(data, "data")), "real startup refuses the extension before creating the store");
                if (reservation is not null) Check(reservation.IsBound, "real startup refuses before even a transient bind on the reserved endpoint");
            }

            Check(Read(",\"ConfigVersion\":2,\"Features\":{}").Features == new RoomsPilot.FeatureOptions(), "an empty v2 feature object requests no extensions");
            Check(Read(",\"ConfigVersion\":2,\"Features\":{\"SyntheticRoom\":true}").Features?.SyntheticRoom == true,
                "the protected v2 configuration opts into the synthetic workspace");
            Check(Read(",\"ConfigVersion\":2,\"Features\":{\"SyntheticRoom\":true,\"Tools\":true,\"LiveSessions\":true}").Features is
                { SyntheticRoom: true, Tools: true, LiveSessions: true }, "the protected synthetic workspace can opt into both fixture extensions");
            Check(Read(",\"ConfigVersion\":2,\"Features\":{\"SyntheticRoom\":true,\"SavedSessions\":true}").Features ==
                new RoomsPilot.FeatureOptions(SyntheticRoom: true, SavedSessions: true), "the protected synthetic workspace can opt into saved sessions");
            Check(Read(",\"ConfigVersion\":2,\"Features\":{\"SyntheticRoom\":true,\"Connectors\":true}").Features ==
                new RoomsPilot.FeatureOptions(SyntheticRoom: true, Connectors: true), "the protected synthetic workspace can opt into the synthetic connector");
            Check(Read(",\"ConfigVersion\":2,\"Features\":{\"SyntheticRoom\":true,\"Engineering\":true}").Features ==
                new RoomsPilot.FeatureOptions(SyntheticRoom: true, Engineering: true), "the protected synthetic workspace can opt into the simulated engineering plan");
            Check(Read(",\"ConfigVersion\":2,\"Features\":{\"SyntheticRoom\":true,\"PersonalMemory\":true}").Features ==
                new RoomsPilot.FeatureOptions(SyntheticRoom: true, PersonalMemory: true), "the protected synthetic workspace can opt into personal memory");
            foreach (var feature in new[] { "SavedSessions", "Connectors", "Engineering", "PersonalMemory" })
                foreach (var other in new[] { "ProjectMemory", "Channels" })
                    Refuse<InvalidDataException>(",\"ConfigVersion\":2,\"Features\":{\"" + feature + "\":true,\"" + other + "\":true}",
                        e => e.Message == unavailable, feature + " cannot be combined with " + other);
            Refuse<InvalidDataException>(",\"ConfigVersion\":2,\"Features\":{\"PersonalMemory\":true,\"AlphaRoom\":true}",
                e => e.Message == "Unsupported Rooms feature combination. AlphaRoom must be enabled alone.", "personal memory cannot be enabled in Alpha Rooms");
            Refuse<InvalidDataException>(",\"ConfigVersion\":2,\"Features\":{\"AlphaRoom\":true,\"Tools\":true,\"LiveSessions\":true}",
                e => e.Message == "Unsupported Rooms feature combination. AlphaRoom must be enabled alone.",
                "synthetic extensions cannot be enabled in Alpha Rooms");
            Check(Read(",\"ConfigVersion\":2,\"Features\":{\"Channels\":true}").Features == new RoomsPilot.FeatureOptions(Channels: true),
                "the protected configuration can turn on chat channels alone");
            foreach (var other in new[] { "SyntheticRoom", "ProjectMemory", "Tools", "Artifacts" })
                Refuse<InvalidDataException>(",\"ConfigVersion\":2,\"Features\":{\"Channels\":true,\"" + other + "\":true}",
                    e => e.Message == unavailable, "chat channels cannot be combined with " + other);
            Refuse<InvalidDataException>(",\"ConfigVersion\":2,\"Features\":{\"Channels\":true,\"AlphaRoom\":true}",
                e => e.Message == "Unsupported Rooms feature combination. AlphaRoom must be enabled alone.", "chat channels cannot be enabled in Alpha Rooms");
            var seat = new RoomsPilot.SeatOptions("codex", Guid.NewGuid(), Guid.NewGuid(), "fixture-model",
                "S-1-5-21-100-200-300-1001", @"C:\Fixture\codex.exe", new string('a', 64));
            Refuse<InvalidDataException>(",\"ConfigVersion\":2,\"Features\":{\"SyntheticRoom\":true},\"Seats\":[" + JsonSerializer.Serialize(seat) + "]",
                e => e.Message == "The synthetic room requires a configuration without live seats.",
                "the protected configuration refuses a synthetic room combined with a live seat");
            Refuse<InvalidDataException>(",\"ConfigVersion\":2,\"Features\":{\"SyntheticRoom\":true,\"Tools\":true,\"LiveSessions\":true},\"Seats\":[" + JsonSerializer.Serialize(seat) + "]",
                e => e.Message == "The synthetic room requires a configuration without live seats.",
                "the protected configuration refuses either synthetic extension with a live seat");
            Refuse<InvalidDataException>(",\"ConfigVersion\":2,\"Features\":{\"Channels\":true},\"Seats\":[" + JsonSerializer.Serialize(seat) + "]",
                e => e.Message == "Rooms chat channels require a configuration without live seats.",
                "the protected configuration refuses a chat channel combined with a live seat");
            Refuse<InvalidDataException>(",\"ConfigVersion\":2,\"Features\":{\"ProjectMemory\":true},\"Seats\":[" + JsonSerializer.Serialize(seat) + "]",
                e => e.Message == "Project memory maintenance requires a configuration without live seats.",
                "the protected configuration refuses project memory combined with a live seat");
            Refuse<InvalidDataException>(",\"ConfigVersion\":2,\"Features\":{\"SyntheticRoom\":true,\"AdditionalProviders\":true}",
                e => e.Message == unavailable, "the synthetic host refuses additional provider activation");
            var off = Read(",\"ConfigVersion\":2,\"Features\":{\"ProjectMemory\":false,\"AdditionalProviders\":false}");
            try
            {
                await using var invalid = await RoomsPilot.BuildAsync(off with { Features = new(Tools: true) }, server, data);
                throw new InvalidOperationException("Direct composition accepted an unmounted feature.");
            }
            catch (InvalidDataException ex) when (ex.Message == unavailable)
            {
                Check(Directory.GetFiles(data).Length == 1, "direct composition refuses a feature before creating the store");
            }
            string absentParent = Path.Combine(data, "absent");
            try
            {
                await using var invalid = await RoomsPilot.BuildAsync(off, server, Path.Combine(absentParent, "data"));
                throw new InvalidOperationException("Composition created an unverified ancestor.");
            }
            catch (UnauthorizedAccessException ex) when (ex.Message.Contains("existing private parent", StringComparison.Ordinal))
            {
                Check(!Directory.Exists(absentParent), "missing store parent refuses without creating ancestors");
            }
            async Task DenyPath(string path, Func<UnauthorizedAccessException, bool> expected)
            {
                try { await using var invalid = await RoomsPilot.BuildAsync(off, server, path); }
                catch (UnauthorizedAccessException ex) when (expected(ex)) { return; }
                throw new InvalidOperationException("Expected a storage refusal for the unsafe fixture.");
            }

            var shared = new DirectoryInfo(Integration.PrivateDirectory());
            try
            {
                string Permissions()
                {
                    if (OperatingSystem.IsWindows()) return shared.GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access);
                    return File.GetUnixFileMode(shared.FullName).ToString();
                }
                if (OperatingSystem.IsWindows())
                {
                    var acl = shared.GetAccessControl();
                    acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
                        FileSystemRights.Read, AccessControlType.Allow));
                    shared.SetAccessControl(acl);
                }
                else File.SetUnixFileMode(shared.FullName, File.GetUnixFileMode(shared.FullName) | UnixFileMode.GroupRead);
                var permissions = Permissions();
                await DenyPath(Path.Combine(shared.FullName, "child"), _ => true);
                Check(!Directory.Exists(Path.Combine(shared.FullName, "child")), "shared parent refused before creating a private child");
                await DenyPath(shared.FullName, _ => true);
                Check(!shared.EnumerateFileSystemInfos().Any() && permissions == Permissions(), "existing shared data directory stays untouched after refusal");
            }
            finally { shared.Delete(true); }

            string link = Path.Combine(data, "link"), target = Path.Combine(data, "missing-target");
            try
            {
                Directory.CreateSymbolicLink(link, target);
                await DenyPath(link, ex => ex.Message is "Rooms data requires an existing private parent." or "Linked Rooms directory");
                Check(new DirectoryInfo(link).LinkTarget != null && !Directory.Exists(target), "dangling data link and its missing target are left untouched");
            }
            catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows() && new DirectoryInfo(link).LinkTarget == null &&
                Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true")
            { Console.WriteLine("SKIP dangling directory symlink requires Windows symlink privilege"); }
            finally
            {
                if (new DirectoryInfo(link).LinkTarget != null)
                {
                    if (OperatingSystem.IsWindows()) Directory.Delete(link); else File.Delete(link);
                }
            }

            var occupiedPath = Path.Combine(data, "occupied-file");
            File.WriteAllText(occupiedPath, "fixture");
            await DenyPath(occupiedPath, ex => ex.Message == "Rooms data requires a directory.");
            Check(File.ReadAllText(occupiedPath) == "fixture", "an existing regular file is preserved on storage refusal");

            if (OperatingSystem.IsWindows())
            {
                using var identity = WindowsIdentity.GetCurrent();
                if (new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                {
                    var foreign = new DirectoryInfo(Integration.PrivateDirectory());
                    try
                    {
                        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "icacls.exe")) { UseShellExecute = false };
                        info.ArgumentList.Add(foreign.FullName);
                        info.ArgumentList.Add("/setowner");
                        info.ArgumentList.Add("*S-1-5-19"); // Local Service, outside the Rooms trust list
                        using var setOwner = Process.Start(info) ?? throw new InvalidOperationException("Could not start icacls.");
                        await setOwner.WaitForExitAsync();
                        Check(setOwner.ExitCode == 0 && foreign.GetAccessControl().GetOwner(typeof(SecurityIdentifier))?.Value == "S-1-5-19",
                            "fixture data directory has a foreign Windows owner");
                        await DenyPath(foreign.FullName, _ => true);
                        Check(!foreign.EnumerateFileSystemInfos().Any(), "Windows refuses an existing data directory owned by another account");
                    }
                    finally { foreign.Delete(true); }
                }
                else if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true")
                    throw new InvalidOperationException("Windows CI requires the foreign-owner ACL case.");
                else Console.WriteLine("SKIP changing directory owner requires an elevated Windows fixture");
            }
            var storeDirectory = Path.Combine(data, "data");
            await using var host = await RoomsPilot.BuildAsync(off, server, storeDirectory);
            Check(File.Exists(Path.Combine(storeDirectory, "rooms.sqlite")), "first composition creates a private data directory and opens its store");
            if (OperatingSystem.IsWindows())
            {
                using var current = WindowsIdentity.GetCurrent();
                var acl = new DirectoryInfo(storeDirectory).GetAccessControl();
                var rules = acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();
                Check(acl.AreAccessRulesProtected && rules.Length == 1 && rules[0].IdentityReference.Equals(current.User) &&
                    rules[0].AccessControlType == AccessControlType.Allow && rules[0].FileSystemRights == FileSystemRights.FullControl &&
                    rules[0].InheritanceFlags == (InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit),
                    "first composition protects the Windows DACL and grants only the host account full control");
            }
            else Check(File.GetUnixFileMode(storeDirectory) == (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute),
                "first composition creates the data directory with exact mode 0700");
            Check(host.Services.GetService<Poe.Collaboration.Web.IWorkspaceProvider>() is null, "the opt-out host has no synthetic workspace");
            var actor = host.Services.GetRequiredService<Caller>();
            var agents = (await host.Services.GetRequiredService<RoomService>().ListAgentsAsync(actor, null, 10, default)).Items;
            Check(agents.Length == 2 && agents.All(a => a.ExecutionProfile == "fixture.synthetic") &&
                agents.Select(a => a.AgentId).ToHashSet().SetEquals(RoomsPilot.SyntheticIds.Select(s => s.Agent)),
                "explicitly disabled extensions preserve both original pilot agents");
        }
        finally { Directory.Delete(data, true); }
    }
}
