using System.Diagnostics;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Poe.Artifacts;
using Poe.Collaboration.Web;
using Poe.Contracts;
using Poe.Policy;
using PoeWin;

// The one export of the synthetic report (#123): a live C28 approval of its exact digest writes one private copy, once.
internal static class SyntheticExportChecks
{
    const string Text = "Synthetic synthesis — three assessments agree.";
    const string Partial = "synthetic-report.partial";
    const string CrashLine = "export-crash ";

    static void Check(bool condition, string text)
    {
        if (!condition) throw new InvalidOperationException("FAIL " + text);
        Console.WriteLine("PASS " + text);
    }

    internal static SyntheticReportSource Source() => new(
        new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), ArtifactKind.Report),
        new(Guid.NewGuid(), Guid.NewGuid(), "fixture-model", [Capability.StructuredResponse], "fixture.synthetic", true, Entitlement.Permitted), 1, 9);

    static WorkspaceDecisionRequest Request(string action) => new(Guid.NewGuid(), action);
    static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    static string[] Exports(string directory) => [.. new DirectoryInfo(directory).EnumerateFileSystemInfos("synthetic-report*")
        .Select(f => f.Name).Where(n => !n.StartsWith("synthetic-reports.sqlite", StringComparison.Ordinal))];

    sealed class ExportClock : TimeProvider
    {
        internal DateTimeOffset Now = DateTimeOffset.UtcNow;
        internal Action? Reading;
        public override DateTimeOffset GetUtcNow() { Reading?.Invoke(); return Now; }
    }

    sealed class Fixture : IDisposable
    {
        internal readonly string Directory = Integration.PrivateDirectory();
        internal readonly Caller Owner = new(Guid.NewGuid());
        internal readonly ExportClock Clock = new();
        internal readonly SyntheticReportSource Origin = Source();
        internal readonly PolicyDecisionChecks.Fixture Decisions = new();
        internal Action? BeforeCompletes;
        internal readonly SyntheticReport Report;

        internal Fixture() => Report = Publish(Text);
        internal SyntheticReport Publish(string text) =>
            SyntheticReport.Publish(Directory, Owner, Origin, text, Decisions.Log, Clock, NullLogger.Instance, () => BeforeCompletes?.Invoke());
        internal string Target => Path.Combine(Directory, Report.ExportFile);
        internal WorkspaceDecisionSummary Decision => Report.Read(Owner)!.Value.Decision;
        internal WorkspaceDecisionResult Decide(string action) => Report.Decide(Owner, Decision.DecisionId, Request(action));

        internal void Refuses(Action export, string text) => Refuses<UnauthorizedAccessException>(export, text);
        internal void Refuses<T>(Action export, string text, params string[] present) where T : Exception
        {
            bool refused = false;
            try { export(); }
            catch (T) { refused = true; }
            Check(refused && Exports(Directory).SequenceEqual(present), text);
        }

        internal void Sql(string command)
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(Directory, "synthetic-reports.sqlite"), Pooling = false
            }.ToString());
            db.Open();
            using var change = db.CreateCommand();
            change.CommandText = command;
            if (change.ExecuteNonQuery() != 1) throw new InvalidOperationException("Missing stored report.");
        }

        public void Dispose() { Decisions.Dispose(); System.IO.Directory.Delete(Directory, true); }
    }

    internal static async Task Run(RoomsPilot.Options config, X509Certificate2 server, X509Certificate2 peer, bool loopback)
    {
        await CheckHost(config, server, peer, loopback);
        CheckApprovals();
        CheckRejection();
        CheckStoredContent();
        CheckDestination();
        CheckInterruption();
        CheckNameRace();
        await CheckFailureLog(config, server);
        CheckConcurrentUse();
        await CheckCrash(config, server);
    }

    static async Task CheckHost(RoomsPilot.Options config, X509Certificate2 server, X509Certificate2 peer, bool loopback)
    {
        var path = Integration.PrivateDirectory();
        try
        {
            await using var host = await RoomsPilot.BuildAsync(config, server, path);
            var workspace = host.Services.GetRequiredService<IWorkspaceProvider>();
            var actor = host.Services.GetRequiredService<Caller>();
            using var client = loopback ? Integration.Client(new Uri($"https://127.0.0.1:{config.Port}/"), server, peer) : null;
            if (loopback) await host.StartAsync();
            var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            async Task<EngineeringSummary> Read() => client is null ? (await workspace.GetOverviewAsync(actor, default)).Engineering :
                (await client.GetFromJsonAsync<WorkspaceEnvelope<WorkspaceOverview>>(WorkspaceEndpoints.WorkspacePath, json))!.Data.Engineering;
            // The status a client sees: over HTTP with a listener, otherwise from the same provider.
            async Task<(int Status, string Result)> Decide(Guid id, WorkspaceDecisionRequest request)
            {
                if (client is null)
                {
                    try { return (200, (await workspace.DecideAsync(actor, id, request, default)).Status); }
                    catch (ContractException e) { return (RoomApi.HttpStatus(e.Code), ""); }
                }
                using var response = await client.PostAsJsonAsync(WorkspaceEndpoints.WorkspacePath + "/decisions/" + id.ToString("D"),
                    new { schemaVersion = 1, data = request }, json);
                return ((int)response.StatusCode, response.IsSuccessStatusCode
                    ? (await response.Content.ReadFromJsonAsync<WorkspaceEnvelope<WorkspaceDecisionResult>>(json))!.Data.Status : "");
            }

            var before = await Read();
            var artifact = before.Artifacts.Single();
            Check(before.Decisions is [{ ActionAllowed: true, Status: "pending" }] && before.Decisions[0].Digest == artifact.ContentDigest &&
                !artifact.ExportApproved && Exports(path).Length == 0, "the report offers one pending export decision with its exact digest and exports nothing");
            var id = before.Decisions[0].DecisionId;
            try
            {
                await workspace.DecideAsync(new(Guid.NewGuid()), id, Request("approve"), default);
                throw new InvalidOperationException("A foreign caller approved the export.");
            }
            catch (ContractException e) when (e.Code == ErrorCode.Unauthorized) { }
            Check((await Decide(Guid.NewGuid(), Request("approve"))).Status == 404 && Exports(path).Length == 0,
                "another person or another decision exports nothing");

            var approve = Request("approve");
            Check(await Decide(id, approve) == (200, "approved"), "the operator's approval is accepted");
            var file = new FileInfo(Path.Combine(path, $"synthetic-report-{Guid.Parse(artifact.ArtifactId):N}.txt"));
            var bytes = File.ReadAllBytes(file.FullName);
            Check(bytes.AsSpan().SequenceEqual(Encoding.UTF8.GetBytes(artifact.Title)) && Sha(bytes) == artifact.ContentDigest &&
                Exports(path).SequenceEqual([file.Name]), "one approval writes exactly the approved bytes to the one named file");
            RoomsPilot.CheckPrivate(file);
            SyntheticReport.RequireSingleLink(file.FullName);
            Check(OperatingSystem.IsWindows() || File.GetUnixFileMode(file.FullName) == (UnixFileMode.UserRead | UnixFileMode.UserWrite),
                "the exported file is private to the host account");
            var after = await Read();
            Check(after.Artifacts.Single().ExportApproved && after.Decisions is [{ Status: "approved", ActionAllowed: false }],
                "the workspace shows the export as approved and offers no further action");

            file.Delete();
            Check(await Decide(id, approve) == (200, "approved") && Exports(path).Length == 0, "repeating the same request returns its answer without a second export");
            Check((await Decide(id, approve with { Action = "reject" })).Status == 409 && (await Decide(id, Request("approve"))).Status == 409 &&
                Exports(path).Length == 0, "any other request for a settled decision is refused without a second export");
            if (loopback) await host.StopAsync();
        }
        finally { Directory.Delete(path, true); }
    }

    static void CheckApprovals()
    {
        using var fixture = new Fixture();
        using var other = new Fixture();
        var (report, owner) = (fixture.Report, fixture.Owner);
        var exact = report.Approve(owner);
        var subject = report.Subject;
        var artifact = report.Read(owner)!.Value.Artifact;
        var origin = fixture.Origin.Origin;
        var scope = new ExportOrigin(origin.ProjectId, origin.RoomId, origin.TurnId, Guid.Parse(artifact.ArtifactId), artifact.ContentDigest, Classification.NonSensitive);
        ApprovalRecord For(ApprovalSubject changed) => exact with { SubjectDigest = changed.ComputeDigest() };
        ApprovalRecord Of(ExportOrigin changed, string destination = SyntheticReport.Destination) => For(subject with
        {
            RoomId = changed.RoomId, TurnId = changed.TurnId, RequestDigest = changed.ComputeRequestDigest(destination)
        });
        // So each approval below differs from the exact one only as its name says.
        Check(Of(scope) == exact, "an approval binds the project, room, turn, artifact, digest and destination");
        foreach (var (name, approval) in new (string, ApprovalRecord?)[]
        {
            ("no approval", null),
            ("an approval for another project", Of(scope with { ProjectId = Guid.NewGuid() })),
            ("an approval for another room", Of(scope with { RoomId = Guid.NewGuid() })),
            ("an approval for another turn", Of(scope with { TurnId = Guid.NewGuid() })),
            ("an approval for another artifact", Of(scope with { ArtifactId = Guid.NewGuid() })),
            ("an approval for another digest", Of(scope with { Sha256 = Sha("other"u8.ToArray()) })),
            ("an approval for another classification", Of(scope with { Classification = Classification.Private })),
            ("an approval for another destination", Of(scope, "export.elsewhere")),
            ("an approval for another agent's text", For(subject with { AgentIdentityDigest = Sha("agent"u8.ToArray()) })),
            ("an approval for an earlier grant", For(subject with { GrantRevision = subject.GrantRevision - 1 })),
            ("an approval for another room version", For(subject with { ExpectedRoomVersion = subject.ExpectedRoomVersion + 1 })),
            ("an approval by another person", exact with { DecidedBy = Guid.NewGuid() }),
            ("a refused decision", exact with { Decision = PolicyDecision.Denied }),
            ("an approval that lasts more than a day", exact with { ExpiresUtc = fixture.Clock.Now.AddHours(25) }),
            ("a live approval of another room's report", other.Report.Approve(owner))
        }) fixture.Refuses(() => report.Export(owner, approval), name + " exports nothing");
        fixture.Refuses(() => report.Export(new(Guid.NewGuid()), exact), "another caller cannot use the operator's approval");
        Check(fixture.Decisions.Log.Read() is { Count: 16 } refused && refused.All(r => r.Kind == PolicyDecisionKind.Export && r.Outcome != PolicyOutcome.Permitted),
            "the decision log has every one of these refusals");
        fixture.Clock.Now += SyntheticReport.ApprovalLifetime;
        fixture.Refuses(() => report.Export(owner, exact), "an expired approval exports nothing");
        Check(fixture.Decision.Status == "pending", "a refused export leaves the decision open");

        exact = report.Approve(owner);
        fixture.Clock.Now += SyntheticReport.ApprovalLifetime - TimeSpan.FromMilliseconds(1);
        report.Export(owner, exact);
        Check(File.ReadAllText(fixture.Target) == Text, "the exact approval exports in its last millisecond");
        File.Delete(fixture.Target);
        fixture.Refuses(() => report.Export(owner, exact), "a spent approval exports nothing");
        fixture.Refuses(() => report.Export(owner, report.Approve(owner)), "a fresh approval of an exported report exports nothing");

        other.Clock.Now += TimeSpan.FromDays(1);
        other.Refuses(() => other.Report.Export(other.Owner, other.Report.Approve(other.Owner)), "a report past its day cannot be exported");
    }

    static void CheckRejection()
    {
        using var fixture = new Fixture();
        var native = Source();
        native = native with { Author = native.Author with { ExecutionProfile = "native.claude" } };
        string empty = Integration.PrivateDirectory();
        try
        {
            SyntheticReport.Publish(empty, new(Guid.NewGuid()), native, Text, fixture.Decisions.Log, TimeProvider.System, NullLogger.Instance);
            throw new InvalidOperationException("A provider's report took the synthetic agent's policy pin.");
        }
        catch (ContractException e) when (e.Code == ErrorCode.Denied)
        {
            Check(!Directory.EnumerateFileSystemEntries(empty).Any(), "only a synthetic agent's report can be published and exported");
        }
        finally { Directory.Delete(empty, true); }
        var approval = fixture.Report.Approve(fixture.Owner);
        fixture.Refuses<ContractException>(() => fixture.Decide("export"), "an unknown action exports nothing");
        var id = fixture.Decision.DecisionId;
        fixture.Refuses<ContractException>(() => fixture.Report.Decide(new(Guid.NewGuid()), id, Request("reject")), "another person cannot reject the export");
        Check(fixture.Decide("reject").Status == "rejected" && fixture.Decision is { Status: "rejected", ActionAllowed: false },
            "the operator can reject the export");
        Check(fixture.Decisions.Last == 0, "rejecting the export asks policy nothing, so the decision log has no row for it");
        fixture.Refuses(() => fixture.Report.Export(fixture.Owner, approval), "rejecting revokes an approval given before");
        fixture.Refuses<ContractException>(() => fixture.Decide("approve"), "a rejected export cannot be approved afterwards");
    }

    static void CheckStoredContent()
    {
        using (var fixture = new Fixture())
        {
            var approval = fixture.Report.Approve(fixture.Owner);
            var id = fixture.Decision.DecisionId;
            void Approve() => fixture.Report.Decide(fixture.Owner, id, Request("approve"));
            fixture.Sql("UPDATE artifacts SET content=X'41'");
            fixture.Refuses<InvalidDataException>(() => fixture.Report.Export(fixture.Owner, approval), "a tampered report is not exported");
            fixture.Refuses<InvalidDataException>(Approve, "approving a tampered report writes nothing");
            fixture.Sql($"UPDATE artifacts SET digest='{Sha("A"u8.ToArray())}'");
            fixture.Refuses(() => fixture.Report.Export(fixture.Owner, approval), "a report replaced together with its digest is not exported");
            fixture.Sql($"UPDATE artifacts SET digest='{Sha(Encoding.UTF8.GetBytes(Text))}', content=CAST('{Text}' AS BLOB)");
            Check(fixture.Decide("approve").Status == "approved" && File.ReadAllText(fixture.Target) == Text,
                "the same decision exports the report once its approved bytes are back");
        }
        using (var fixture = new Fixture())
        {
            var approval = fixture.Report.Approve(fixture.Owner);
            var id = fixture.Decision.DecisionId;
            var changed = fixture.Publish(Text + " Changed.");
            fixture.Refuses(() => changed.Export(fixture.Owner, approval), "an approval given before the content changed does not export the new content");
            fixture.Refuses<ContractException>(() => changed.Decide(fixture.Owner, id, Request("approve")), "a decision shown before the content changed is refused");
        }
    }

    static void CheckDestination()
    {
        using var fixture = new Fixture();
        string target = fixture.Target, kept = Path.Combine(fixture.Directory, "kept");
        var file = Path.GetFileName(target);
        File.WriteAllText(kept, "kept");
        void Refused(string name, Action create, Action<string> remove, bool entry = true)
        {
            create();
            try
            {
                bool refused = false;
                try { fixture.Report.Export(fixture.Owner, fixture.Report.Approve(fixture.Owner)); }
                catch (Exception e) when (e is UnauthorizedAccessException or ContractException { Code: ErrorCode.Denied }) { refused = true; }
                Check(refused && File.ReadAllText(kept) == "kept" && Exports(fixture.Directory).SequenceEqual(entry ? [file] : []), name + " is refused and left alone");
            }
            finally { remove(target); }
            Check(fixture.Decision.Status == "pending", name + " leaves the approval unspent");
        }
        Refused("an existing file", () => File.Copy(kept, target), File.Delete);
        Refused("an existing folder", () => Directory.CreateDirectory(target), Directory.Delete);
        Refused("a hard link", () => SyntheticWorkspaceChecks.CreateHardLink(target, kept), File.Delete);
        if (!OperatingSystem.IsWindows())
        {
            Refused("a symbolic link", () => File.CreateSymbolicLink(target, kept), File.Delete);
            Refused("a dangling symbolic link", () => File.CreateSymbolicLink(target, kept + ".missing"), File.Delete);
            Check(!File.Exists(kept + ".missing"), "a dangling link's target is not created");
            var mode = File.GetUnixFileMode(fixture.Directory);
            Refused("a shared folder", () => File.SetUnixFileMode(fixture.Directory, mode | UnixFileMode.GroupRead),
                _ => File.SetUnixFileMode(fixture.Directory, mode), entry: false);
            var moved = fixture.Directory + "-moved";
            Refused("a linked folder", () => { Directory.Move(fixture.Directory, moved); Directory.CreateSymbolicLink(fixture.Directory, moved); },
                _ => { Directory.Delete(fixture.Directory); Directory.Move(moved, fixture.Directory); }, entry: false);
        }
        Check(fixture.Decisions.Log.Read() is { Count: > 0 } asked && asked.All(r => r.Outcome == PolicyOutcome.Permitted),
            "the decision log says what policy answered and not that a file was written");
        Check(fixture.Decide("approve").Status == "approved" && File.ReadAllText(target) == Text, "the export works once its destination is free and private");
    }

    // The export's last step, with the approval spent and the text on disk under its unfinished name.
    static void CheckInterruption()
    {
        using (var fixture = new Fixture())
        {
            var approval = fixture.Report.Approve(fixture.Owner);
            string[] unfinished = [];
            bool spent = false;
            fixture.BeforeCompletes = () =>
            {
                unfinished = Exports(fixture.Directory);
                try { fixture.Report.Export(fixture.Owner, approval); }
                catch (UnauthorizedAccessException) { spent = true; }
                throw new IOException("fixture");
            };
            Check(fixture.Decide("approve") is { Status: "cancelled", Reason: "exportIncomplete" } && unfinished.SequenceEqual([Partial]) &&
                Exports(fixture.Directory).Length == 0, "an export that fails before its last step leaves no file and reports itself cancelled");
            Check(spent, "the approval is spent before the export has its name");
            fixture.BeforeCompletes = null;
            fixture.Refuses(() => fixture.Report.Export(fixture.Owner, approval), "the approval of an interrupted export is not usable again");
            fixture.Refuses<ContractException>(() => fixture.Decide("approve"), "an interrupted export cannot be approved again");
            Check(fixture.Decision is { Status: "cancelled", ActionAllowed: false } && !fixture.Report.Read(fixture.Owner)!.Value.Artifact.ExportApproved,
                "the workspace shows an interrupted export as cancelled");
        }
        using (var fixture = new Fixture())
        {
            fixture.BeforeCompletes = () => File.WriteAllText(fixture.Target, "kept");
            Check(fixture.Decide("approve").Status == "cancelled" && File.ReadAllText(fixture.Target) == "kept" &&
                Exports(fixture.Directory).SequenceEqual([fixture.Report.ExportFile]), "a file that appears during the export is not replaced");
        }
        if (!OperatingSystem.IsWindows())
        {
            using var fixture = new Fixture();
            // The check in Linux's File.Move lets another name of the same file pass, so only the rename itself can refuse it.
            fixture.BeforeCompletes = () => SyntheticWorkspaceChecks.CreateHardLink(fixture.Target, Path.Combine(fixture.Directory, Partial));
            Check(fixture.Decide("approve").Status == "cancelled" && Exports(fixture.Directory).SequenceEqual([fixture.Report.ExportFile]),
                "a taken name is refused by the rename and not only by a check before it");
        }
        using (var fixture = new Fixture())
        {
            string kept = Path.Combine(fixture.Directory, "kept");
            File.WriteAllText(kept, "kept");
            SyntheticWorkspaceChecks.CreateHardLink(Path.Combine(fixture.Directory, Partial), kept);
            Check(fixture.Decide("approve").Status == "cancelled" && File.ReadAllText(kept) == "kept" && Exports(fixture.Directory).Length == 0,
                "a link in the partial file's place is not written through");
        }
    }

    // Another file takes the export's name while the export itself is taking it. Exactly one of them may have it, whatever
    // the timing, so this never fails by chance. A move that checks the name first loses the other file in some rounds.
    static void CheckNameRace()
    {
        using var fixture = new Fixture();
        using var start = new Barrier(2);
        // The first meeting wakes the other thread and the second releases both within a moment.
        void Meet()
        {
            for (int i = 0; i < 2; i++)
                if (!start.SignalAndWait(TimeSpan.FromSeconds(60))) throw new TimeoutException("An export did not reach its last step.");
        }
        fixture.BeforeCompletes = Meet;
        for (int round = 0; round < 200; round++)
        {
            var report = fixture.Publish(Text);
            var target = Path.Combine(fixture.Directory, report.ExportFile);
            bool taken = false;
            var other = new Thread(() =>
            {
                Meet();
                Thread.SpinWait(round % 50);
                try { using var file = new FileStream(target, FileMode.CreateNew); taken = true; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }) { IsBackground = true };
            other.Start();
            var status = report.Decide(fixture.Owner, report.Read(fixture.Owner)!.Value.Decision.DecisionId, Request("approve")).Status;
            other.Join();
            var (expected, text) = taken ? ("cancelled", "") : ("approved", Text);
            if (status != expected || File.ReadAllText(target) != text)
                throw new InvalidOperationException($"FAIL round {round}: the export reads {status} and the other file {(taken ? "had" : "did not have")} its name");
        }
        Check(true, "a file that takes the name during the move itself is not replaced");
    }

    sealed class ExportLog : ILoggerProvider, ILogger
    {
        internal readonly List<string> Lines = [];
        public ILogger CreateLogger(string category) => this;
        public IDisposable? BeginScope<T>(T state) where T : notnull => null;
        public bool IsEnabled(LogLevel level) => level >= LogLevel.Warning;
        public void Log<T>(LogLevel level, EventId id, T state, Exception? e, Func<T, Exception?, string> format)
        {
            lock (Lines) Lines.Add($"{level} {id.Id} {id.Name}: {format(state, e)}{e}");
        }
        public void Dispose() { }
    }

    static async Task CheckFailureLog(RoomsPilot.Options config, X509Certificate2 server)
    {
        var path = Integration.PrivateDirectory();
        try
        {
            await using var host = await RoomsPilot.BuildAsync(config, server, path,
                syntheticHooks: new(BeforeExportCompletes: () => throw new IOException("private detail in " + path)));
            using var log = new ExportLog();
            host.Services.GetRequiredService<ILoggerFactory>().AddProvider(log);
            var workspace = host.Services.GetRequiredService<IWorkspaceProvider>();
            var actor = host.Services.GetRequiredService<Caller>();
            var id = (await workspace.GetOverviewAsync(actor, default)).Engineering.Decisions.Single().DecisionId;
            var approve = Request("approve");
            for (int i = 0; i < 2; i++)
                Check((await workspace.DecideAsync(actor, id, approve, default)).Status == "cancelled" && log.Lines is
                    ["Warning 5140 SyntheticExportIncomplete: The synthetic report export did not finish (IOException)."],
                    i == 0 ? "the host logs a failed export once, with the type of error and nothing else" : "repeating the request logs nothing more");
        }
        finally { Directory.Delete(path, true); }
    }

    static void CheckConcurrentUse()
    {
        using var fixture = new Fixture();
        var approval = fixture.Report.Approve(fixture.Owner);
        using var approved = new ManualResetEventSlim();
        using var finished = new ManualResetEventSlim();
        Exception? refusal = null;
        int firstReads = 0, secondReads = 0;
        Thread? second = null;
        // The fourth reading of an export is the store's, after policy has accepted the approval and the log has its row. The
        // first caller stops there until the second has got as far or waits its turn.
        fixture.Clock.Reading = () =>
        {
            if (Thread.CurrentThread == second)
            {
                if (++secondReads == 4) { approved.Set(); finished.Wait(); }
            }
            else if (++firstReads == 4)
            {
                second = new(() =>
                {
                    try { fixture.Report.Export(fixture.Owner, approval); }
                    catch (Exception e) { refusal = e; }
                });
                second.Start();
                SpinWait.SpinUntil(() => approved.IsSet || second.ThreadState.HasFlag(System.Threading.ThreadState.WaitSleepJoin), TimeSpan.FromSeconds(10));
            }
        };
        fixture.Report.Export(fixture.Owner, approval);
        finished.Set();
        second!.Join();
        fixture.Clock.Reading = null;
        Check(refusal is UnauthorizedAccessException && File.ReadAllText(fixture.Target) == Text &&
            Exports(fixture.Directory).SequenceEqual([fixture.Report.ExportFile]), "of two exports at once, one spends the approval and the other is refused");
    }

    // A real process that dies with the approval spent and the text on disk, and the next host on the same folder.
    static async Task CheckCrash(RoomsPilot.Options config, X509Certificate2 server)
    {
        var path = Integration.PrivateDirectory();
        try
        {
            var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, RedirectStandardOutput = true };
            if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                start.ArgumentList.Add(typeof(Integration).Assembly.Location);
            start.ArgumentList.Add("--export-child");
            start.ArgumentList.Add(Path.GetFileName(path)["poe-rooms-integration-".Length..]);
            using var child = Process.Start(start)!;
            string output;
            try { output = await child.StandardOutput.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(60)); }
            finally
            {
                if (!child.HasExited) child.Kill();
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
            var line = output.Split('\n').Single(l => l.StartsWith(CrashLine, StringComparison.Ordinal)).Trim();
            var decision = Guid.Parse(line[CrashLine.Length..]);
            Check(child.ExitCode != 0 && Exports(path).SequenceEqual([Partial]), "a host that dies during the export leaves only the file marked partial");
            await using var host = await RoomsPilot.BuildAsync(config, server, path);
            var workspace = host.Services.GetRequiredService<IWorkspaceProvider>();
            var actor = host.Services.GetRequiredService<Caller>();
            Check(Exports(path).Length == 0, "the next host removes the partial file");
            try
            {
                await workspace.DecideAsync(actor, decision, Request("approve"), default);
                throw new InvalidOperationException("A decision survived its host.");
            }
            catch (ContractException e) when (e.Code == ErrorCode.NotFound) { }
            Check(Exports(path).Length == 0, "the next host has no use for the earlier approval");
            var engineering = (await workspace.GetOverviewAsync(actor, default)).Engineering;
            await workspace.DecideAsync(actor, engineering.Decisions.Single().DecisionId, Request("approve"), default);
            Check(Exports(path).SequenceEqual([$"synthetic-report-{Guid.Parse(engineering.Artifacts.Single().ArtifactId):N}.txt"]),
                "the next host can export only its own report");
        }
        finally { Directory.Delete(path, true); }
    }

    internal static async Task ExportChildAsync(Guid id, X509Certificate2 server, X509Certificate2 peer)
    {
        var path = Path.Combine(Path.GetTempPath(), "poe-rooms-integration-" + id.ToString("N"));
        var config = new RoomsPilot.Options(true, 18741, server.GetCertHashString(HashAlgorithmName.SHA256),
            peer.GetCertHashString(HashAlgorithmName.SHA256), ConfigVersion: 2, Features: new(SyntheticRoom: true, Artifacts: true));
        await using var host = await RoomsPilot.BuildAsync(config, server, path, syntheticHooks: new(BeforeExportCompletes: () =>
        {
            using var self = Process.GetCurrentProcess();
            self.Kill();
            Thread.Sleep(Timeout.Infinite);
        }));
        var workspace = host.Services.GetRequiredService<IWorkspaceProvider>();
        var actor = host.Services.GetRequiredService<Caller>();
        var decision = (await workspace.GetOverviewAsync(actor, default)).Engineering.Decisions.Single().DecisionId;
        Console.WriteLine(CrashLine + decision.ToString("D"));
        Console.Out.Flush();
        await workspace.DecideAsync(actor, decision, Request("approve"), default);
        throw new InvalidOperationException("The export outlived its host.");
    }
}
