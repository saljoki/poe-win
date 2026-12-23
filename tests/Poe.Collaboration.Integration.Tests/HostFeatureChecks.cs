using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Poe.Collaboration.Engine;
using Poe.Contracts;

internal static class HostFeatureChecks
{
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
