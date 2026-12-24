using System.Collections.Concurrent;
using System.Net;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Poe.Collaboration.Web;
using Poe.Contracts;
using Poe.Memory;
using Poe.Memory.Host;
using PoeWin;

internal static partial class MemoryWitnessChecks
{
    // Run the real retention service and scheduler from the composed host without starting its HTTP listener.
    enum StopCause { Operator, MaintenanceFault, MaintenanceFaultDuringStop }

    sealed class MemoryServiceHarness(IServiceProvider services, Action? whileStopping) : IHost
    {
        public IServiceProvider Services => services;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly List<IHostedService> started = [];

        public async Task StartAsync(CancellationToken token)
        {
            foreach (var service in Services.GetServices<IHostedService>().Where(s => s is RoomsPilot.PilotPump or ProjectMemoryRetention))
            {
                await service.StartAsync(token);
                started.Add(service);
            }
            Started.SetResult();
        }

        public async Task StopAsync(CancellationToken token)
        {
            whileStopping?.Invoke();
            foreach (var service in started.AsEnumerable().Reverse()) await service.StopAsync(token);
        }

        public void Dispose() { } // The test owns the original app and disposes its actual service provider.
    }

    sealed class RetentionClock : TimeProvider
    {
        DateTimeOffset now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        RetentionTimer? timer;
        public override DateTimeOffset GetUtcNow() => now;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (timer is { Disposed: false }) throw new InvalidOperationException("Overlapping memory retention timers");
            return timer = new(callback, state);
        }
        public void NextDay()
        {
            now = now.AddDays(1);
            if (timer is not { Disposed: false }) throw new InvalidOperationException("No active memory retention timer");
            timer.Fire();
        }

        sealed class RetentionTimer(TimerCallback callback, object? state) : ITimer
        {
            internal bool Disposed { get; private set; }
            internal void Fire() => callback(state);
            public bool Change(TimeSpan dueTime, TimeSpan period) => !Disposed;
            public void Dispose() => Disposed = true;
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    sealed class WipeReports : ILoggerProvider, ILogger<ProjectMemoryRetention>
    {
        internal readonly Channel<string> Seen = Channel.CreateUnbounded<string>();
        internal async Task<string> Next() => await Seen.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        public ILogger CreateLogger(string category) => this;
        public IDisposable? BeginScope<T>(T state) where T : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<T>(LogLevel level, EventId id, T state, Exception? exception, Func<T, Exception?, string> format)
        {
            if (level == LogLevel.Error && id.Id == 5131) Seen.Writer.TryWrite(format(state, exception));
        }
        public void Dispose() { }
    }

    // An hour passes when the check says so.
    sealed class ReportHours : TimeProvider
    {
        readonly Channel<Action> waits = Channel.CreateUnbounded<Action>();
        internal async Task Waiting() => await waits.Reader.WaitToReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        internal async Task Pass() => (await waits.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)))();
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime != ProjectMemoryRetention.ReportInterval) throw new InvalidOperationException("Unexpected report interval");
            waits.Writer.TryWrite(() => callback(state));
            return new Wait();
        }
        sealed class Wait : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    static void WritePrivateJson(string path, object document)
    {
        var options = new FileStreamOptions { Access = FileAccess.Write, Mode = FileMode.Create, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var file = new FileStream(path, options);
        JsonSerializer.Serialize(file, document);
    }

    static void MakePrivateDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            var dir = Directory.CreateDirectory(path);
            var acl = dir.GetAccessControl();
            acl.SetAccessRuleProtection(true, true);
            dir.SetAccessControl(acl);
        }
        else Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    static async Task RefuseMemoryOperation<T>(Func<Task> operation, string name, string? expected = null) where T : Exception
    {
        try { await operation(); }
        catch (T ex) when (expected is null || ex.Message == expected)
        {
            Check(true, name);
            return;
        }
        throw new InvalidOperationException("FAIL accepted " + name);
    }

    internal static async Task RunMemoryOperationsAsync(X509Certificate2 server, X509Certificate2 peer)
    {
        var root = Integration.PrivateDirectory();
        var backup = Integration.PrivateDirectory();
        var content = Path.Combine(root, "project-memory-content");
        var control = Path.Combine(root, "project-memory-control");
        var enrollment = Path.Combine(root, "project-memory-enrollment.json");
        var pilot = Path.Combine(root, "pilot.json");
        var vm = Guid.NewGuid();
        var principal = Guid.NewGuid();
        var otherPrincipal = Guid.NewGuid();
        var clock = new RetentionClock();
        var blob = new Store();
        using var storage = new HttpMessageInvoker(blob);
        const string storageTokenUri = "http://169.254.169.254/metadata/identity/oauth2/token?api-version=2018-02-01&resource=https%3A%2F%2Fstorage.azure.com%2F";
        string TokenFor(Guid id) => storageTokenUri + "&object_id=" + id.ToString("D");
        var tokenRequests = new ConcurrentQueue<string>();
        int verified = 0;
        using var metadata = new HttpClient(new CallbackHandler((request, _) =>
        {
            if (request.Method != HttpMethod.Get || request.Headers.GetValues("Metadata").Single() != "true")
                throw new InvalidOperationException("Unexpected synthetic IMDS request");
            var uri = request.RequestUri!.AbsoluteUri;
            tokenRequests.Enqueue(uri);
            // The fixture's default identity can read this blob. An omitted selector would wrongly succeed.
            if (uri != storageTokenUri && uri != TokenFor(principal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest));
            var expires = clock.GetUtcNow().AddHours(1).ToUnixTimeSeconds();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($$"""{"resource":"https://storage.azure.com/","token_type":"Bearer","access_token":"fixture","expires_on":"{{expires}}"}""")
            });
        }));
        using var vmMetadata = new CallbackHandler((request, _) =>
        {
            if (request.Method != HttpMethod.Get || request.Headers.GetValues("Metadata").Single() != "true" ||
                request.RequestUri!.AbsoluteUri != "http://169.254.169.254/metadata/instance/compute/vmId?api-version=2021-02-01&format=text")
                throw new InvalidOperationException("Unexpected synthetic VM identity request");
            verified++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(vm.ToString("D")) });
        });
        AzureBlobMemoryWitness OpenWitness(ProjectMemoryDeployment deployment)
        {
            var credential = new AzureBlobMemoryWitness.VmStorageCredential(metadata, clock, deployment.SystemAssignedPrincipalId);
            return new AzureBlobMemoryWitness(deployment.Account, deployment.Container, deployment.Slot, credential.GetAsync,
                new CallbackHandler((request, token) => storage.SendAsync(request, token)), TimeSpan.FromSeconds(2));
        }
        var operations = new ProjectMemoryOperations((deployment, token) =>
            deployment.VerifyVmAsync(vmMetadata, TimeSpan.FromSeconds(2), token), OpenWitness, clock);
        var config = new RoomsPilot.Options(true, 18742, server.GetCertHashString(HashAlgorithmName.SHA256),
            peer.GetCertHashString(HashAlgorithmName.SHA256), ConfigVersion: 2, Features: new(ProjectMemory: true));
        void WriteEnrollment(Guid? vmId = null, Guid? principalId = null, Guid? lineage = null, Guid? slot = null, bool writersFenced = true) =>
            WritePrivateJson(enrollment, new
            {
                version = 1, deployment = "azure-vm-system-assigned", vmId = vmId ?? vm, systemAssignedPrincipalId = principalId ?? principal,
                lineage = lineage ?? Lineage,
                account = "poefixture", container = "witness-check", slot = slot ?? Slot,
                supervisedUtc = true, writersFenced, controlsOutsideContentRestore = true
            });
        async Task Reopen()
        {
            await using var app = await RoomsPilot.BuildAsync(config, server, Path.Combine(root, "data"), memoryOperations: operations);
            _ = app.Services.GetRequiredService<ProjectMemoryRetention>();
        }
        async Task RefuseOtherPrincipal(Func<Task> mount, string name)
        {
            WriteEnrollment(principalId: otherPrincipal);
            int vmBefore = verified, tokensBefore = tokenRequests.Count, storageBefore = blob.Requests;
            await RefuseMemoryOperation<InvalidOperationException>(mount, name + " refuses the unavailable enrolled principal");
            Check(verified == vmBefore + 1 && tokenRequests.Skip(tokensBefore).SequenceEqual([TokenFor(otherPrincipal)]) &&
                blob.Requests == storageBefore, name + " verifies the correct VM, requests only the enrolled principal and never reaches Storage");
        }
        async Task<int> Supervise(StopCause cause)
        {
            await using var app = await RoomsPilot.BuildAsync(config, server, Path.Combine(root, "data"), memoryOperations: operations);
            var completion = app.Services.GetRequiredService<ProjectMemoryRetention>().Completion;
            Check(!completion.IsCompleted && app.Services.GetService<ProjectMemoryHost>() is null &&
                app.Services.GetService<IMemoryAuthority>() is null && app.Services.GetService<IWorkspaceProvider>() is null &&
                !((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints).OfType<RouteEndpoint>()
                    .Any(endpoint => endpoint.RoutePattern.RawText?.Contains("memory", StringComparison.OrdinalIgnoreCase) == true),
                "retention is active without an agent memory service, workspace or memory data route");
            void FailMaintenance()
            {
                blob.GetStatus = HttpStatusCode.ServiceUnavailable;
                clock.NextDay();
            }
            void FaultDuringStop()
            {
                Check(!completion.IsCompleted, "retention is still active after operator shutdown begins");
                FailMaintenance();
            }
            using var host = new MemoryServiceHarness(app.Services, cause == StopCause.MaintenanceFaultDuringStop ? FaultDuringStop : null);
            var running = RoomsPilot.RunMonitoredAsync(host, app.Services.GetRequiredService<RoomsPilot.PilotPump>());
            await host.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            if (cause == StopCause.MaintenanceFault) FailMaintenance();
            else app.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
            var result = await running.WaitAsync(TimeSpan.FromSeconds(10));
            if (cause == StopCause.Operator) Check(completion.IsCompletedSuccessfully, "cooperative stop completes the existing mount");
            else Check(completion.IsFaulted, "scheduled witness failure faults the existing mount");
            return result;
        }
        // SQLite cannot rewrite the content file here, because of an index that it cannot sort.
        async Task ReportOwedWipe(string contentDb)
        {
            // A start opens the file for itself alone, so no connection of this check stays open.
            object? Raw(string sql)
            {
                using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = contentDb, Pooling = false }.ToString());
                db.Open();
                db.CreateCollation("ELSEWHERE", string.CompareOrdinal);
                using var command = db.CreateCommand();
                command.CommandText = sql;
                return command.ExecuteScalar();
            }
            Raw("UPDATE wipe SET owed=1; CREATE TABLE blocker(text TEXT); CREATE INDEX blocker_text ON blocker(text COLLATE ELSEWHERE)");
            var reports = new WipeReports();
            await using (var app = await RoomsPilot.BuildAsync(config, server, Path.Combine(root, "data"), memoryOperations: operations))
            {
                app.Services.GetRequiredService<ILoggerFactory>().AddProvider(reports);
                var composed = app.Services.GetRequiredService<ProjectMemoryRetention>();
                await composed.StartAsync(default);
                Check((await reports.Next()).Contains("has not erased the text of removed notes", StringComparison.Ordinal) && !composed.Completion.IsCompleted,
                    "the Rooms host keeps running and reports text that it could not erase yet");
                await composed.StopAsync(default);
            }
            var hours = new ReportHours();
            using var retention = new ProjectMemoryRetention(operations, reports, hours);
            await retention.ReopenAsync(root, default);
            await retention.StartAsync(default);
            _ = await reports.Next();
            await hours.Pass();
            _ = await reports.Next();
            Check(!retention.Completion.IsCompleted, "it reports that again each hour");
            Raw("DROP TABLE blocker");
            clock.NextDay();
            await hours.Pass();
            await hours.Waiting();
            Check(!reports.Seen.Reader.TryRead(out _) && Equals(Raw("SELECT owed FROM wipe"), 0L), "it stops reporting once the timer has erased the text");
            await retention.StopAsync(default);
            Check(retention.Completion.IsCompletedSuccessfully, "retention still stops cleanly after a refused wipe");
        }
        try
        {
            MakePrivateDirectory(content);
            MakePrivateDirectory(control);
            var seat = new RoomsPilot.SeatOptions("codex", Guid.NewGuid(), Guid.NewGuid(), "fixture-model",
                "S-1-5-21-100-200-300-1001", @"C:\Fixture\codex.exe", new string('a', 64));
            WritePrivateJson(pilot, config with { Seats = [seat] });
            await RefuseMemoryOperation<InvalidDataException>(() => RoomsPilot.ProvisionProjectMemoryAsync(root, operations),
                "provision refuses project memory with a live seat before enrollment",
                "Project memory maintenance requires a configuration without live seats.");
            Check(!Directory.EnumerateFileSystemEntries(content).Any() && !Directory.EnumerateFileSystemEntries(control).Any()
                && !Directory.Exists(Path.Combine(root, "data")), "seat refusal opens no store");
            WritePrivateJson(pilot, config with { Features = null });
            foreach (FileSystemInfo item in new FileSystemInfo[] { new DirectoryInfo(root), new FileInfo(pilot) })
                MemoryDeploymentChecks.ShareForCheck(item, () =>
                    RefuseMemoryOperation<UnauthorizedAccessException>(() => RoomsPilot.ProvisionProjectMemoryAsync(root, operations),
                        $"provision refuses shared {item.Name} before feature validation").GetAwaiter().GetResult());
            WriteEnrollment();
            await RefuseMemoryOperation<InvalidDataException>(() => RoomsPilot.ProvisionProjectMemoryAsync(root, operations), "explicit provision requires the protected ProjectMemory switch");
            WritePrivateJson(pilot, config with { Features = new(ProjectMemory: true, Tools: true) });
            await RefuseMemoryOperation<InvalidDataException>(() => RoomsPilot.ProvisionProjectMemoryAsync(root, operations), "unsupported tool access refuses provision");
            Check(verified == 0 && tokenRequests.IsEmpty && blob.Requests == 0, "disabled provision performs no VM, credential or blob operation");
            WritePrivateJson(pilot, config);
            WriteEnrollment(writersFenced: false);
            await RefuseMemoryOperation<InvalidDataException>(() => RoomsPilot.ProvisionProjectMemoryAsync(root, operations), "an unconfirmed writer fence refuses first use");
            WriteEnrollment(vmId: Guid.NewGuid());
            await RefuseMemoryOperation<InvalidOperationException>(() => RoomsPilot.ProvisionProjectMemoryAsync(root, operations), "an enrollment for another VM refuses first use");
            Check(tokenRequests.IsEmpty && blob.Requests == 0, "unverified deployments cannot request a Storage credential");
            var contentDb = Path.Combine(content, "project-memory.sqlite");
            var controlDb = Path.Combine(control, "project-memory-control.sqlite");
            WriteEnrollment();
            Check(!Directory.EnumerateFileSystemEntries(content).Any() && !Directory.EnumerateFileSystemEntries(control).Any(),
                "both protected memory directories are empty before normal startup");
            await RefuseMemoryOperation<InvalidOperationException>(Reopen, "normal startup refuses unused protected memory directories",
                "Reopening project memory requires both enrolled databases");
            Check(!File.Exists(contentDb) && !File.Exists(controlDb) && blob.Bytes == Initial && blob.Writes == 0,
                "normal startup leaves both databases absent and the independent genesis untouched");
            await RefuseOtherPrincipal(() => RoomsPilot.ProvisionProjectMemoryAsync(root, operations), "first provision");
            Check(!File.Exists(contentDb) && !File.Exists(controlDb), "a refused principal cannot provision either database");
            WriteEnrollment();
            int initialTokenCount = tokenRequests.Count;
            Check(await RoomsPilot.ProvisionProjectMemoryAsync(root, operations) == 0, "the explicit provision command reports success");
            Check(tokenRequests.Skip(initialTokenCount).SequenceEqual([TokenFor(principal)]),
                "successful provision explicitly requests the independently enrolled system-assigned principal");
            Check(File.Exists(contentDb) && File.Exists(controlDb) && blob.Writes == 2,
                "explicit provision creates both local stores and consumes the independently enrolled genesis through IMDS and conditional Azure writes");
            await RefuseMemoryOperation<InvalidOperationException>(() => RoomsPilot.ProvisionProjectMemoryAsync(root, operations), "a second explicit provision refuses the enrolled stores");
            Check(blob.Writes == 2, "repeated provision cannot advance the independently enrolled witness");
            foreach (var file in Directory.GetFiles(content)) File.Copy(file, Path.Combine(backup, Path.GetFileName(file)));
            await Reopen();
            Check(blob.Writes == 2, "ordinary supervised reopen reuses both enrolled stores without provisioning again");
            await RefuseOtherPrincipal(Reopen, "ordinary reopen");
            WriteEnrollment(lineage: Guid.NewGuid());
            await RefuseMemoryOperation<InvalidOperationException>(Reopen, "a changed lineage pin refuses reopen");
            WriteEnrollment(slot: Guid.NewGuid());
            await RefuseMemoryOperation<InvalidOperationException>(Reopen, "a changed blob slot refuses reopen");
            WriteEnrollment();
            var checkpoint = blob.Bytes;
            blob.Bytes = null;
            await RefuseMemoryOperation<InvalidOperationException>(Reopen, "normal startup refuses an absent enrolled blob");
            blob.Bytes = checkpoint;
            foreach (var database in new[] { contentDb, controlDb })
            {
                var saved = database + ".fixture-backup";
                File.Move(database, saved);
                try
                {
                    await RefuseMemoryOperation<InvalidOperationException>(Reopen, "normal startup refuses a missing " + Path.GetFileName(database));
                    Check(!File.Exists(database), "normal startup never recreates the missing " + Path.GetFileName(database));
                }
                finally { File.Move(saved, database); }
            }
            Check(blob.Writes == 2, "failed reopen attempts made no independent checkpoint writes");
            var authority = new ExportAuthority();
            var room = authority.ResolveOperator(authority.Session, OperatorAction.Export)!.Room;
            var message = new Message(Guid.NewGuid(), room.RoomId, 1, SenderKind.Agent, room.Participants[0].AgentId, [],
                MessageKind.Evidence, null, null, clock.GetUtcNow(), "synthetic survey", [], "provider", Visibility.Room);
            var until = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime).AddDays(2);
            var proposal = new Candidate(Guid.NewGuid(), NoteKind.Evidence, message.MessageId, 1, 0, message.Content,
                room.AllowedProviderIds[0], false, until, until);
            using (var mounted = await operations.OpenAsync(root, MemoryOpenMode.Reopen, default))
            {
                var session = authority.Session;
                foreach (var (name, call) in new (string, Action)[] {
                    ("recall", () => mounted.Host.Recall(session, "survey")), ("export", () => mounted.Host.Export(session)),
                    ("approve", () => mounted.Host.Approve(session, proposal)),
                    ("promote", () => mounted.Host.Promote(session, Guid.NewGuid(), proposal)),
                    ("delete", () => mounted.Host.Delete(session, proposal.Note, 1)) })
                {
                    try { call(); }
                    catch (UnauthorizedAccessException ex) when (ex.Message == "Project memory grant refused")
                    { Check(true, "the operational maintenance authority denies " + name); continue; }
                    throw new InvalidOperationException("Accepted maintenance-only operation " + name);
                }
            }
            var deployment = ProjectMemoryDeployment.Read(root);
            using (var seeded = WitnessedProjectMemory.Start(true, content, control, () => [], authority,
                () => OpenWitness(deployment), clock, Lineage, MemoryOpenMode.Reopen)!)
                seeded.Host.Observe(new MemoryRevision.Observed(room, message, 1, SourceChannel.Visible));
            await RefuseMemoryOperation<InvalidOperationException>(Reopen, "normal Rooms startup rejects source history without an authoritative replay",
                "Incomplete project memory source replay");
            Directory.Delete(content, true);
            MakePrivateDirectory(content);
            foreach (var file in Directory.GetFiles(backup)) File.Copy(file, Path.Combine(content, Path.GetFileName(file)));
            Check(await Supervise(StopCause.Operator) == 0, "a stopped content-only restore reopens against the existing control and witness and stops cooperatively");
            Check(await Supervise(StopCause.MaintenanceFault) == 1, "an independent witness failure during scheduled maintenance produces an unsuccessful host exit");
            blob.GetStatus = null;
            Check(await Supervise(StopCause.MaintenanceFaultDuringStop) == 1,
                "a retention fault after operator shutdown begins still produces an unsuccessful host exit");
            blob.GetStatus = null;
            await Reopen();
            Check(verified > 1 && tokenRequests.Last() == TokenFor(principal),
                "a fresh supervised reopen reacquires the enrolled principal after the failed run releases its resources");
            await ReportOwedWipe(contentDb);
        }
        finally
        {
            Directory.Delete(root, true);
            Directory.Delete(backup, true);
        }
    }
}
