using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Poe.Collaboration.Engine;
using Poe.Contracts;

internal static class HostFeatureChecks
{
    internal static async Task Run(X509Certificate2 server, X509Certificate2 peer)
    {
        string data = Integration.PrivateDirectory();
        string config = Path.Combine(data, "pilot.json");
        var cert = server.GetCertHashString(HashAlgorithmName.SHA256);
        var client = peer.GetCertHashString(HashAlgorithmName.SHA256);
        static HashSet<int> ListeningPorts() =>
            IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Select(endpoint => endpoint.Port).ToHashSet();
        var occupied = ListeningPorts();
        int port = Enumerable.Range(20000, 40000).First(candidate => !occupied.Contains(candidate));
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
        const string unavailable = "This Rooms host has no Phase 2 extensions installed. Set all Features to false.";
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
            foreach (var feature in new[] { "AgentRegistry", "ProjectMemory", "Tools", "AdditionalProviders",
                         "LiveSessions", "Engineering", "Channels", "Artifacts" })
                Refuse<InvalidDataException>(",\"ConfigVersion\":2,\"Features\":{\"" + feature + "\":true}", e => e.Message == unavailable, "unmounted " + feature + " refused");

            // The preceding refusal left an enabled pilot with a true extension switch on disk.
            try
            {
                await RoomsPilot.ServeAsync(data).WaitAsync(TimeSpan.FromSeconds(10));
                throw new InvalidOperationException("Startup accepted an unmounted feature.");
            }
            catch (InvalidDataException ex) when (ex.Message == unavailable)
            {
                Check(!ListeningPorts().Contains(port) && !Directory.Exists(Path.Combine(data, "data")), "real startup refuses the extension before binding or creating the store");
            }

            Check(Read(",\"ConfigVersion\":2,\"Features\":{}").Features == new RoomsPilot.FeatureOptions(), "an empty v2 feature object requests no extensions");
            var off = Read(",\"ConfigVersion\":2,\"Features\":{\"ProjectMemory\":false,\"AdditionalProviders\":false}");
            try
            {
                await using var invalid = await RoomsPilot.BuildAsync(off with { Features = new(Tools: true) }, server, data);
                throw new InvalidOperationException("Direct composition accepted an unmounted feature.");
            }
            catch (InvalidDataException ex) when (ex.Message.Contains("extensions installed", StringComparison.Ordinal))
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
            var storeDirectory = Path.Combine(data, "data");
            await using var host = await RoomsPilot.BuildAsync(off, server, storeDirectory);
            Check(File.Exists(Path.Combine(storeDirectory, "rooms.sqlite")), "first composition creates a private data directory and opens its store");
            var actor = host.Services.GetRequiredService<Caller>();
            var agents = (await host.Services.GetRequiredService<RoomService>().ListAgentsAsync(actor, null, 10, default)).Items;
            Check(agents.Length == 2 && agents.All(a => a.ExecutionProfile == "fixture.synthetic") &&
                agents.Select(a => a.AgentId).ToHashSet().SetEquals(RoomsPilot.SyntheticIds.Select(s => s.Agent)),
                "explicitly disabled extensions preserve both original pilot agents");
        }
        finally { Directory.Delete(data, true); }
    }
}
