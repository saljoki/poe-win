using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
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
            await CheckReport(config, server, peer, loopback);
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
            Check(!File.Exists(Path.Combine(path, "synthetic-reports.sqlite")), "artifact opt-out never creates a report database");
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

    static async Task CheckReport(RoomsPilot.Options config, X509Certificate2 server, X509Certificate2 peer, bool loopback)
    {
        var path = Integration.PrivateDirectory();
        try
        {
            var dbPath = Path.Combine(path, "synthetic-reports.sqlite");
            await using var host = await RoomsPilot.BuildAsync(config with { Features = new(SyntheticRoom: true, Artifacts: true) }, server, path);
            var workspace = host.Services.GetRequiredService<IWorkspaceProvider>();
            var actor = host.Services.GetRequiredService<Caller>();
            using var client = loopback ? Integration.Client(new Uri($"https://127.0.0.1:{config.Port}/"), server, peer) : null;
            if (loopback) await host.StartAsync();
            async Task<WorkspaceOverview> Read()
            {
                if (client == null) return await workspace.GetOverviewAsync(actor, default);
                var bytes = await client.GetByteArrayAsync(WorkspaceEndpoints.WorkspacePath);
                return JsonSerializer.Deserialize<WorkspaceEnvelope<WorkspaceOverview>>(bytes, new JsonSerializerOptions(JsonSerializerDefaults.Web))!.Data;
            }
            async Task Withheld(string description)
            {
                var next = await Read();
                if (next.Engineering.Enabled || !next.Engineering.Artifacts.IsEmpty || next.Rooms.Single().ArtifactCount != 0 ||
                    !next.Engineering.DisabledReason.Contains("could not be verified", StringComparison.Ordinal))
                    throw new InvalidOperationException("The workspace retained unverified report data.");
                Console.WriteLine("PASS " + description);
            }
            var snapshot = await Read();
            var room = snapshot.Rooms.Single();
            var report = snapshot.Engineering.Artifacts.Single();
            if (report.Title != ((PoeWin.SyntheticWorkspace)workspace).ReadSynthesis(actor) || report.ExportApproved || room.ArtifactCount != 1 ||
                report.Scope != "Room " + room.RoomId.ToString("D") ||
                report.ContentDigest != Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(report.Title))))
                throw new InvalidOperationException("The workspace did not show the scoped, verified synthesis.");
            Console.WriteLine("PASS scoped artifact contains the actual digest-verified synthetic synthesis");
            try
            {
                await workspace.GetOverviewAsync(new(Guid.NewGuid()), default);
                throw new InvalidOperationException("Foreign caller read the report.");
            }
            catch (ContractException e) when (e.Code == ErrorCode.Unauthorized) { }

            using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString());
            db.Open();
            using var change = db.CreateCommand();
            change.CommandText = "UPDATE artifacts SET content=X'41'";
            if (change.ExecuteNonQuery() != 1) throw new InvalidOperationException("Missing persisted report.");
            await Withheld("the next successful overview clears a report with corrupt bytes");
            change.CommandText = "UPDATE artifacts SET content=NULL";
            change.ExecuteNonQuery();
            await Withheld("retirement clears previously visible report bytes and counts");
            db.Close();
            File.Delete(dbPath);
            await Withheld("a missing report database produces a withheld overview");
            if (File.Exists(dbPath)) throw new InvalidOperationException("Reading a missing report created an empty database.");
            if (!OperatingSystem.IsWindows())
            {
                var outside = Path.Combine(path, "foreign-report");
                File.WriteAllText(outside, "sentinel");
                File.CreateSymbolicLink(dbPath, outside);
                await Withheld("a linked report database produces a withheld overview");
                if (File.ReadAllText(outside) != "sentinel") throw new InvalidOperationException("Linked report target changed.");
            }
            if (loopback) await host.StopAsync();
        }
        finally { Directory.Delete(path, true); }
    }

}
