using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Poe.Collaboration.Web;
using Poe.Contracts;
using PoeWin;

internal static class SyntheticWorkspaceChecks
{
    const string ReportFile = "synthetic-reports.sqlite";

    static void Check(bool condition, string text)
    {
        if (!condition) throw new InvalidOperationException("FAIL " + text);
        Console.WriteLine("PASS " + text);
    }

    internal static async Task Run(X509Certificate2 server, X509Certificate2 peer, X509Certificate2 stranger, bool loopback)
    {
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
            var reports = config with { Features = new(SyntheticRoom: true, Artifacts: true) };
            await CheckRefusedPublication(reports, server);
            await CheckReport(reports, server, peer, loopback);
            await SyntheticExportChecks.Run(reports, server, peer, loopback);
            await CheckReportDirectoryLink(new Uri($"https://127.0.0.1:{port}/"));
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
            Check(!File.Exists(Path.Combine(path, ReportFile)), "artifact opt-out never creates a report database");
            Check(snapshot.Engineering.Decisions.IsEmpty && !Directory.EnumerateFiles(path, "synthetic-*").Any(),
                "artifact opt-out offers no export and refuses an approval without writing anything");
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

    sealed class ReportClock : TimeProvider
    {
        internal DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    static async Task CheckSharedPath(FileSystemInfo item, Func<string, Task> withheld)
    {
        var reason = "a shared " + item.Name + " withholds the report";
        if (!OperatingSystem.IsWindows())
        {
            var original = File.GetUnixFileMode(item.FullName);
            File.SetUnixFileMode(item.FullName, original | UnixFileMode.GroupRead);
            try { await withheld(reason); }
            finally { File.SetUnixFileMode(item.FullName, original); }
            return;
        }

        FileSystemSecurity Access() => item is DirectoryInfo dir
            ? dir.GetAccessControl(AccessControlSections.Access)
            : ((FileInfo)item).GetAccessControl(AccessControlSections.Access);
        void Apply(FileSystemSecurity acl)
        {
            if (item is DirectoryInfo dir) dir.SetAccessControl((DirectorySecurity)acl);
            else ((FileInfo)item).SetAccessControl((FileSecurity)acl);
        }
        var widened = Access();
        var originalAcl = widened.GetSecurityDescriptorBinaryForm();
        widened.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
            FileSystemRights.Read, AccessControlType.Allow));
        Apply(widened);
        try { await withheld(reason); }
        finally
        {
            var restore = Access();
            restore.SetSecurityDescriptorBinaryForm(originalAcl, AccessControlSections.Access);
            Apply(restore);
        }
    }

    static void CheckDirectPublication(string path, ReportClock clock)
    {
        var actor = new Caller(Guid.NewGuid());
        var source = SyntheticExportChecks.Source();
        using var decisions = new PolicyDecisionChecks.Fixture();
        foreach (var answer in new[] { "   ", "-----BEGIN PRIVATE KEY-----" })
        {
            try
            {
                SyntheticReport.Publish(path, actor, source, answer, decisions.Log, clock, NullLogger.Instance);
                throw new InvalidOperationException("An invalid report reached storage.");
            }
            catch (ContractException ex) when (ex.Code == ErrorCode.Denied)
            {
                Check(!File.Exists(Path.Combine(path, ReportFile)), "direct publication refuses " +
                    (string.IsNullOrWhiteSpace(answer) ? "blank" : "credential-shaped") + " text before storage");
            }
        }
    }

    static async Task CheckReport(RoomsPilot.Options config, X509Certificate2 server, X509Certificate2 peer, bool loopback)
    {
        var path = Integration.PrivateDirectory();
        try
        {
            var dbPath = Path.Combine(path, ReportFile);
            var clock = new ReportClock();
            CheckDirectPublication(path, clock);
            Exception? readError = null;
            Guid settledTurn = Guid.Empty;
            var hooks = new SyntheticWorkspaceHooks(
                AfterSettlement: (state, _, _) => settledTurn = state.Items[^1].Item.ItemId,
                Clock: clock, BeforeReportRead: () => { if (readError is not null) throw readError; });
            await using var host = await RoomsPilot.BuildAsync(config, server, path, syntheticHooks: hooks);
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
                Check(!next.Engineering.Enabled && !next.Surfaces.Single(s => s.Id == WorkspaceSurfaces.Engineering).Enabled &&
                    next.Engineering.Artifacts.IsEmpty && next.Rooms.Single().ArtifactCount == 0 &&
                    next.Engineering.DisabledReason == "The local report is unavailable or could not be verified.", description);
            }
            var snapshot = await Read();
            var room = snapshot.Rooms.Single();
            var report = snapshot.Engineering.Artifacts.Single();
            if (report.Title != ((PoeWin.SyntheticWorkspace)workspace).ReadSynthesis(actor) || report.ExportApproved || room.ArtifactCount != 1 ||
                report.Scope != "Room " + room.RoomId.ToString("D") ||
                report.ContentDigest != Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(report.Title))))
                throw new InvalidOperationException("The workspace did not show the scoped, verified synthesis.");
            Console.WriteLine("PASS scoped artifact contains the actual digest-verified synthetic synthesis");

            readError = new ArgumentException("private-report-read-detail");
            await Withheld("an unexpected report read error clears the card and count with a fixed reason");
            try
            {
                await workspace.GetOverviewAsync(new(Guid.NewGuid()), default);
                throw new InvalidOperationException("Foreign caller read the report.");
            }
            catch (ContractException e) when (e.Code == ErrorCode.Unauthorized) { }
            readError = new OperationCanceledException();
            try
            {
                await workspace.GetOverviewAsync(actor, default);
                throw new InvalidOperationException("Report verification swallowed cancellation.");
            }
            catch (OperationCanceledException) { Console.WriteLine("PASS report verification preserves cancellation"); }
            readError = null;
            Check((await Read()).Engineering.Artifacts.Single().ContentDigest == report.ContentDigest,
                "report verification resumes after a transient read error");

            var alias = Path.Combine(path, "report-hard-link");
            CreateHardLink(alias, dbPath);
            await Withheld("a valid report database with an extra hard link is withheld");
            File.Delete(alias);
            Check((await Read()).Engineering.Artifacts.Single().ContentDigest == report.ContentDigest,
                "the same report verifies once its extra hard link is removed");

            async Task Restored(string name) =>
                Check((await Read()).Engineering.Artifacts.Single().ContentDigest == report.ContentDigest,
                    "the original digest returns after restoring " + name);

            await CheckSharedPath(new DirectoryInfo(path), Withheld);
            await Restored("directory privacy");
            await CheckSharedPath(new FileInfo(dbPath), Withheld);
            await Restored("database privacy");
            foreach (string suffix in new[] { "-journal", "-wal", "-shm" })
            {
                string side = dbPath + suffix;
                string target = Path.Combine(path, "sidecar-target");
                // SQLite itself rejects a non-empty rollback journal on read-only open.
                // Use an empty journal so only the sidecar guard can withhold the report.
                var content = suffix == "-journal" ? string.Empty : "sentinel";
                File.WriteAllText(target, content);
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(target, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                CreateHardLink(side, target);
                try { await Withheld("a hard-linked " + suffix + " side file withholds the card"); }
                finally { File.Delete(side); }
                await Restored(suffix);
                if (!OperatingSystem.IsWindows())
                {
                    File.CreateSymbolicLink(side, target);
                    try { await Withheld("a symbolic link at " + suffix + " withholds the card"); }
                    finally { File.Delete(side); }
                    await Restored(suffix);
                }
                Check(File.ReadAllText(target) == content, suffix + " target remains untouched");
                File.Delete(target);
            }
            // A hash alone cannot distinguish ReadOnly from an idle ReadWrite connection.
            var open = typeof(SyntheticReport).GetMethod("Open",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
            using (var read = (SqliteConnection)open.Invoke(null, [path, false])!)
            {
                using var probe = read.CreateCommand();
                probe.CommandText = "CREATE TABLE must_be_read_only (id INTEGER)";
                bool refused = false;
                try { probe.ExecuteNonQuery(); }
                catch (SqliteException ex) when (ex.SqliteErrorCode == 8) { refused = true; }
                Check(refused, "report read connection refuses writes with SQLITE_READONLY");
            }
            var initialHash = SHA256.HashData(File.ReadAllBytes(dbPath));
            clock.Now = clock.Now.AddDays(1).AddMilliseconds(-1);
            await Restored("the last millisecond before expiry");
            clock.Now = clock.Now.AddMilliseconds(1);
            await Withheld("the one-day boundary hides the expired report");
            Check(initialHash.SequenceEqual(SHA256.HashData(File.ReadAllBytes(dbPath))), "overview and expiry reads leave storage unchanged");
            ((PoeWin.SyntheticWorkspace)workspace).PublishReport(path, NullLogger.Instance);
            await Restored("publication of a fresh report");

            using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString());
            db.Open();
            using var change = db.CreateCommand();
            change.CommandText = "SELECT COUNT(*) FROM artifacts WHERE content IS NULL";
            Check((long)change.ExecuteScalar()! == 1, "publishing again sweeps the expired payload");
            change.CommandText = "SELECT turn FROM artifacts WHERE content IS NOT NULL";
            Check(settledTurn != Guid.Empty && change.ExecuteScalar() as string == settledTurn.ToString("D"),
                "the persisted report origin is the settled C15 synthesis turn");
            change.CommandText = "UPDATE artifacts SET content=X'41' WHERE content IS NOT NULL";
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
                var target = Path.Combine(path, "foreign-report");
                File.WriteAllText(target, "sentinel");
                File.CreateSymbolicLink(dbPath, target);
                await Withheld("a linked report database produces a withheld overview");
                if (File.ReadAllText(target) != "sentinel") throw new InvalidOperationException("Linked report target changed.");
            }
            if (loopback) await host.StopAsync();
        }
        finally { Directory.Delete(path, true); }
    }

    static async Task CheckRefusedPublication(RoomsPilot.Options config, X509Certificate2 server)
    {
        var path = Integration.PrivateDirectory();
        try
        {
            var listener = new ListenerProbe();
            bool settled = false;
            var hooks = new SyntheticWorkspaceHooks(
                Decorate: adapter => new OversizedReportAdapter(adapter),
                AfterSettlement: (state, _, _) => settled = state.Items.Count == 4 && state.Items[^1].Status == TurnStatus.Success);
            using var output = new StringWriter();
            var stdout = Console.Out;
            bool denied = false;
            try
            {
                Console.SetOut(output);
                await using var host = await RoomsPilot.BuildAsync(config, server, path, syntheticHooks: hooks,
                    listenerOverride: listener);
            }
            catch (ContractException error) when (error.Code == ErrorCode.Denied) { denied = true; }
            finally { Console.SetOut(stdout); }
            Check(settled && denied && !listener.Started && !File.Exists(Path.Combine(path, ReportFile)) &&
                !output.ToString().Contains(new string('λ', 32), StringComparison.Ordinal),
                "publication refuses a settled oversized synthesis before starting the listener or storing the report");
        }
        finally { Directory.Delete(path, true); }
    }

    // Observe the same server-start boundary as Kestrel without binding an actual socket.
    sealed class ListenerProbe : IServer
    {
        public bool Started { get; private set; }
        public IFeatureCollection Features { get; } = new FeatureCollection();

        public Task StartAsync<TContext>(IHttpApplication<TContext> application, CancellationToken cancellationToken) where TContext : notnull
        {
            Started = true;
            throw new InvalidOperationException("The listener started before report publication.");
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public void Dispose() { }
    }

    sealed class OversizedReportAdapter(IProviderAdapter inner) : IProviderAdapter
    {
        public Task<AgentRegistration> DiscoverAsync(CancellationToken ct) => inner.DiscoverAsync(ct);
        public Task<ProviderHealth> HealthAsync(CancellationToken ct) => inner.HealthAsync(ct);

        public Task<TurnResult> InvokeAsync(TurnRequest request, CancellationToken ct) => request.Purpose == TurnPurpose.Synthesis
            ? Task.FromResult(new TurnResult(TurnStatus.Success, new string('λ', 2049), null, null, []))
            : inner.InvokeAsync(request, ct);
    }

    static async Task CheckReportDirectoryLink(Uri origin)
    {
        var root = Integration.PrivateDirectory();
        var data = Integration.PrivateDirectory();
        try
        {
            var alias = Path.Combine(root, "alias");
            Directory.CreateDirectory(alias);
            var reportData = Path.Combine(alias, "data");
            Directory.Move(data, reportData);
            var actor = new Caller(Guid.NewGuid());
            using var decisions = new PolicyDecisionChecks.Fixture();
            var workspace = await SyntheticWorkspace.StartAsync(actor, origin, decisions.Log, default);
            workspace.PublishReport(reportData, NullLogger.Instance);
            var digest = (await workspace.GetOverviewAsync(actor, default)).Engineering.Artifacts.Single().ContentDigest;
            var target = Path.Combine(root, "target");
            Directory.Move(alias, target);
            if (OperatingSystem.IsWindows())
            {
                var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
                {
                    WorkingDirectory = root, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
                };
                foreach (var arg in new[] { "/d", "/c", "mklink", "/J", "alias", "target" }) start.ArgumentList.Add(arg);
                using var command = Process.Start(start) ?? throw new IOException("Could not launch the junction fixture.");
                await command.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                if (command.ExitCode != 0) throw new IOException("Could not create the report directory junction.");
            }
            else Directory.CreateSymbolicLink(alias, target);
            try
            {
                if (!File.GetAttributes(alias).HasFlag(FileAttributes.ReparsePoint) ||
                    !File.Exists(Path.Combine(reportData, ReportFile)))
                    throw new InvalidOperationException("The linked report directory fixture is invalid.");
                var withheld = await workspace.GetOverviewAsync(actor, default);
                Check(!withheld.Engineering.Enabled && withheld.Engineering.Artifacts.IsEmpty && withheld.Rooms.Single().ArtifactCount == 0,
                    OperatingSystem.IsWindows() ? "a Windows junction in the report database's parent path withholds its card"
                        : "a symlink in the report database's parent path withholds its card");
            }
            finally { Directory.Delete(alias); }
            Directory.Move(target, alias);
            Check((await workspace.GetOverviewAsync(actor, default)).Engineering.Artifacts.Single().ContentDigest == digest,
                "the original report verifies after restoring its actual directory");
        }
        finally
        {
            if (Directory.Exists(data)) Directory.Delete(data, true);
            Directory.Delete(root, true);
        }
    }

    internal static void CreateHardLink(string link, string target)
    {
        bool created = OperatingSystem.IsWindows() ? CreateHardLinkW(link, target, IntPtr.Zero) : Link(target, link) == 0;
        if (!created) throw new IOException("Could not create the report hard link.");
    }

    [DllImport("kernel32", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern bool CreateHardLinkW(string link, string target, IntPtr security);

    [DllImport("libc", EntryPoint = "link")]
    static extern int Link([MarshalAs(UnmanagedType.LPUTF8Str)] string target, [MarshalAs(UnmanagedType.LPUTF8Str)] string link);
}
