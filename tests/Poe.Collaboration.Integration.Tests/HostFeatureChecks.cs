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
        string basic = $"\"Enabled\":true,\"Port\":8741,\"ServerCertificate\":\"{cert}\",\"OperatorCertificate\":\"{client}\"";
        RoomsPilot.Options Read(string members)
        {
            File.WriteAllText(config, "{" + basic + members + "}");
            return RoomsPilot.ReadOptions(new FileInfo(config));
        }
        static void Check(bool ok, string name)
        {
            if (!ok) throw new InvalidOperationException(name);
            Console.WriteLine("PASS " + name);
        }
        void Refuse(string members, string name)
        {
            try { Read(members); }
            catch (Exception e) when (e is JsonException or InvalidDataException) { Check(true, name); return; }
            throw new InvalidOperationException("Unexpectedly accepted " + name);
        }
        try
        {
            Check(Read("").ConfigVersion == 1, "legacy pilot configuration defaults to version 1");
            Refuse(",\"ConfigVersion\":3", "unknown local host configuration version refused");
            Refuse(",\"ConfigVersion\":1,\"Features\":{}", "requesting the feature section in v1 refused");
            Refuse(",\"ConfigVersion\":2,\"Features\":{\"unknown\":false}", "unknown feature name refused even when false");
            Refuse(",\"ConfigVersion\":2,\"Features\":{\"Tools\":true,\"Tools\":false}", "duplicate feature switch refused");
            Refuse(",\"ConfigVersion\":2,\"Features\":{\"Tools\":\"true\"}", "string in place of boolean switch refused");
            foreach (var feature in new[] { "AgentRegistry", "ProjectMemory", "Tools", "AdditionalProviders",
                         "LiveSessions", "Engineering", "Channels", "Artifacts" })
                Refuse(",\"ConfigVersion\":2,\"Features\":{\"" + feature + "\":true}", "unmounted " + feature + " refused");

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
            await using var host = await RoomsPilot.BuildAsync(off, server, data);
            var actor = host.Services.GetRequiredService<Caller>();
            var agents = (await host.Services.GetRequiredService<RoomService>().ListAgentsAsync(actor, null, 10, default)).Items;
            Check(agents.Length == 2 && agents.All(a => a.ExecutionProfile == "fixture.synthetic") &&
                agents.Select(a => a.AgentId).ToHashSet().SetEquals(RoomsPilot.SyntheticIds.Select(s => s.Agent)),
                "explicitly disabled extensions preserve both original pilot agents");
        }
        finally { Directory.Delete(data, true); }
    }
}
