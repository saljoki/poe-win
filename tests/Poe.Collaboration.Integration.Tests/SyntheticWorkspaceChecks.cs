using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Poe.Collaboration.Web;
using Poe.Contracts;

internal static class SyntheticWorkspaceChecks
{
    internal static async Task Run(X509Certificate2 server, X509Certificate2 peer, X509Certificate2 stranger, bool loopback)
    {
        static void Check(bool condition, string text)
        {
            if (!condition) throw new InvalidOperationException(text);
            Console.WriteLine("PASS " + text);
        }

        var path = Integration.PrivateDirectory();
        try
        {
            var port = 18741;
            if (loopback)
            {
                using var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                port = ((IPEndPoint)listener.LocalEndpoint).Port;
            }
            var config = new RoomsPilot.Options(true, port, server.GetCertHashString(HashAlgorithmName.SHA256),
                peer.GetCertHashString(HashAlgorithmName.SHA256), ConfigVersion: 2, Features: new(SyntheticRoom: true));
            await SyntheticFaultChecks.Run(config, server);
            await using var host = await RoomsPilot.BuildAsync(config, server, path);
            var workspace = host.Services.GetRequiredService<IWorkspaceProvider>();
            var actor = host.Services.GetRequiredService<Caller>();
            var synthesis = ((PoeWin.SyntheticWorkspace)workspace).ReadSynthesis(actor);
            Check(synthesis == "Synthetic synthesis. Planner — Synthetic initial assessment. | Reviewer — Synthetic initial assessment. | Observer — Synthetic initial assessment.",
                "the synthesis adapter received all three distinct public assessments in the planned order");
            var snapshot = await workspace.GetOverviewAsync(actor, default);
            var room = snapshot.Rooms.Single();
            Check(snapshot.Agents.Length == 3 && snapshot.Agents.All(a => a.Enabled && a.Provider == "fixture.synthetic") &&
                snapshot.Agents.Select(a => a.AgentId).Distinct().Count() == 3, "three distinct registry-approved synthetic agents");
            Check(room.Mode == "roundtable" && room.State == "completed" && room.CompletedRounds == 1 &&
                room.CompletedTurns == 4 && room.MaxTurns == 4, "three independent assessments and a roundtable synthesis completed");
            Check(snapshot.Usage.State == UsageStates.Unknown && snapshot.Usage.InputTokens is null &&
                snapshot.Usage.OutputTokens is null && snapshot.Usage.Note.StartsWith("4 synthetic turns", StringComparison.Ordinal),
                "all four synthetic usage reservations settled without invented token counts");
            Check(!snapshot.Memory.Enabled && !snapshot.Live.Enabled && !snapshot.Engineering.Enabled &&
                !snapshot.Connect.RemoteAccessEnabled && snapshot.Connect.ConfiguredConnectors.IsEmpty,
                "synthetic composition leaves external services and live providers disabled");
            try
            {
                await workspace.GetOverviewAsync(new Caller(Guid.NewGuid()), default);
                throw new InvalidOperationException("workspace leaked its snapshot");
            }
            catch (ContractException error) when (error.Code == ErrorCode.Unauthorized) { }
            try
            {
                await workspace.DecideAsync(actor, Guid.NewGuid(), new(Guid.NewGuid(), "approve"), default);
                throw new InvalidOperationException("workspace accepted an unsupported approval");
            }
            catch (ContractException error) when (error.Code == ErrorCode.Denied) { }
            if (!loopback) return;
            var origin = new Uri($"https://127.0.0.1:{port}/");
            await host.StartAsync();
            try
            {
                using var client = Integration.Client(origin, server, peer);
                using var result = await client.GetAsync(WorkspaceEndpoints.WorkspacePath);
                result.EnsureSuccessStatusCode();
                using var body = JsonDocument.Parse(await result.Content.ReadAsByteArrayAsync());
                Check(body.RootElement.GetProperty("data").GetProperty("rooms")[0].GetProperty("roomId").GetGuid() == room.RoomId,
                    "authenticated workspace HTTP response identifies the executed three-agent room");
                using var foreign = Integration.Client(origin, server, stranger);
                try
                {
                    using var refusal = await foreign.GetAsync(WorkspaceEndpoints.WorkspacePath);
                    Check(!refusal.IsSuccessStatusCode, "foreign operator denied synthetic workspace");
                }
                catch (HttpRequestException) { Check(true, "foreign operator refused during workspace TLS handshake"); }
            }
            finally { await host.StopAsync(); }
        }
        finally { Directory.Delete(path, true); }
    }
}
