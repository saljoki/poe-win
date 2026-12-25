using System.Net;
using System.Net.Sockets;
using System.Net.Security;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using Microsoft.Data.Sqlite;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Poe.Contracts;
using Poe.Collaboration.Engine;
using Poe.Collaboration.Store;
using Poe.Providers;
using PoeWin;

internal static class Integration
{
    static void Check(bool value, string name)
    {
        if (!value) throw new InvalidOperationException("FAIL " + name);
        Console.WriteLine("PASS " + name);
    }

    internal static string PrivateDirectory()
    {
        var dir = new DirectoryInfo(Path.Combine(Path.GetTempPath(), "poe-rooms-integration-" + Guid.NewGuid().ToString("N")));
        if (OperatingSystem.IsWindows())
        {
            using var id = WindowsIdentity.GetCurrent();
            var acl = new DirectorySecurity();
            acl.SetAccessRuleProtection(true, false);
            acl.AddAccessRule(new FileSystemAccessRule(id.User!, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            dir.Create(acl);
        }
        else Directory.CreateDirectory(dir.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return dir.FullName;
    }

    static X509Certificate2 Certificate(bool server, bool dnsOnly = false)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Rooms offline fixture", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection {
            new(server ? "1.3.6.1.5.5.7.3.1" : "1.3.6.1.5.5.7.3.2") }, true));
        var san = new SubjectAlternativeNameBuilder();
        if (dnsOnly) san.AddDnsName("localhost");
        else san.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(san.Build());
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(2));
        // Windows refuses to export a key loaded without Exportable, and --alpha-serve writes the operator's for a browser.
        return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pfx), null,
            OperatingSystem.IsWindows() ? X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.Exportable : X509KeyStorageFlags.EphemeralKeySet);
    }

    internal static HttpClient Client(Uri origin, X509Certificate2 server, X509Certificate2? peer)
    {
        var handler = new HttpClientHandler { UseProxy = false, ClientCertificateOptions = ClientCertificateOption.Manual,
            ServerCertificateCustomValidationCallback = (_, cert, _, errors) =>
                (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) == 0 && cert?.GetCertHashString(HashAlgorithmName.SHA256) == server.GetCertHashString(HashAlgorithmName.SHA256) };
        if (peer != null) handler.ClientCertificates.Add(peer);
        var client = new HttpClient(handler) { BaseAddress = origin, Timeout = TimeSpan.FromSeconds(12) };
        client.DefaultRequestHeaders.Add("Origin", origin.GetLeftPart(UriPartial.Authority));
        client.DefaultRequestHeaders.Add("X-Poe-Operator", "1");
        return client;
    }

    static async Task<byte[]> Post<T>(HttpClient http, string path, T data, HttpStatusCode expected = HttpStatusCode.OK) where T : IContract
    {
        using var body = new ByteArrayContent(Wire.Encode(data));
        body.Headers.ContentType = new("application/json");
        using var response = await http.PostAsync(path, body);
        if (response.StatusCode != expected) throw new Exception($"Wanted {expected} from {path}, got {response.StatusCode}: " + await response.Content.ReadAsStringAsync());
        return await response.Content.ReadAsByteArrayAsync();
    }

    internal static async Task Main(string[] args)
    {
        if (args is ["--enrollment-crash"])
        {
            using var server = Certificate(true);
            using var peer = Certificate(false);
            await MemoryWitnessChecks.EnrollmentCrashAsync(server, peer);
            return;
        }
        if (args is ["--enrollment-child", var id, var stop])
        {
            await MemoryWitnessChecks.EnrollmentChildAsync(Guid.ParseExact(id, "N"), stop);
            return;
        }
        if (args is ["--export-child", var export])
        {
            using var server = Certificate(true);
            using var peer = Certificate(false);
            await SyntheticExportChecks.ExportChildAsync(Guid.ParseExact(export, "N"), server, peer);
            return;
        }
        if (args is ["--ollama-admission"])
        {
            RoomsPilot.SelectHostSqlite();
            OllamaAdmissionChecks.Run();
            await OllamaTurnChecks.RunAsync();
            return;
        }
        if (args is ["--provider-commands"])
        {
            ProviderCommandChecks.Run();
            return;
        }
        if (args is ["--synthetic-workspace"])
        {
            using var server = Certificate(true);
            using var peer = Certificate(false);
            using var stranger = Certificate(false);
            await HostFeatureChecks.Run(server, peer, false);
            await SyntheticWorkspaceChecks.Run(server, peer, stranger, false);
            return;
        }
        if (args is ["--tool-listener"])
        {
            RoomsPilot.SelectHostSqlite();
            await ToolListenerChecks.Run();
            return;
        }
        if (args is ["--seat-tools"])
        {
            RoomsPilot.SelectHostSqlite();
            using var server = Certificate(true);
            using var peer = Certificate(false);
            await SeatToolChecks.Run(server, peer);
            return;
        }
        if (args is ["--saved-sessions"])
        {
            using var server = Certificate(true);
            using var peer = Certificate(false);
            await SavedSessionChecks.Run(server, peer);
            return;
        }
        if (args is ["--policy-decisions"])
        {
            using var server = Certificate(true);
            using var peer = Certificate(false);
            await PolicyDecisionChecks.Run(server, peer);
            return;
        }
        if (args is ["--personal-memory"])
        {
            using var server = Certificate(true);
            using var peer = Certificate(false);
            using var stranger = Certificate(false);
            await PersonalMemoryChecks.Run(server, peer, stranger);
            return;
        }
        if (args is ["--engineering"])
        {
            using var server = Certificate(true);
            using var peer = Certificate(false);
            using var stranger = Certificate(false);
            await EngineeringHostChecks.Run(server, peer, stranger);
            return;
        }
        if (args is ["--connectors"])
        {
            using var server = Certificate(true);
            using var peer = Certificate(false);
            await ConnectorHostChecks.Run(server, peer);
            return;
        }
        if (args is ["--channel-host"])
        {
            using var server = Certificate(true);
            using var peer = Certificate(false);
            await ChannelHostChecks.Run(server, peer, true);
            return;
        }
        if (args is ["--synthetic-extensions"])
        {
            using var server = Certificate(true);
            using var peer = Certificate(false);
            using var stranger = Certificate(false);
            await SyntheticExtensionChecks.Run(server, peer, stranger);
            return;
        }
        if (args is ["--desktop-git", var checkout])
        {
            await DesktopRoundtableChecks.GitJourneyAsync(checkout);
            return;
        }
        if (args is ["--desktop-roundtable"])
        {
            await DesktopRoundtableChecks.RunAsync();
            return;
        }
        if (args is ["--alpha-host"])
        {
            using var server = Certificate(true);
            using var peer = Certificate(false);
            using var stranger = Certificate(false);
            await AlphaHostChecks.Run(server, peer, stranger, false);
            return;
        }
        // The host process that tests/PackageDrillAlphaChecks.ps1 kills and restarts. A fault is SQL that damages one row first.
        if (args is ["--alpha-drill-host", var root, .. var fault])
        {
            if (fault is [var sql])
            {
                using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(root, "data", "rooms.sqlite"), Pooling = false }.ToString());
                db.Open();
                using var command = db.CreateCommand();
                command.CommandText = sql;
                if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("A drill fault must change exactly one row.");
            }
            using var server = X509CertificateLoader.LoadPkcs12FromFile(Path.Combine(root, "server.pfx"), null, X509KeyStorageFlags.EphemeralKeySet);
            var options = RoomsPilot.ReadOptions(new(Path.Combine(root, "pilot.json")));
            await using var host = await RoomsPilot.BuildAsync(options, server, Path.Combine(root, "data"));
            Environment.ExitCode = await RoomsPilot.RunMonitoredAsync(host, host.Services.GetRequiredService<AlphaRoomsPump>());
            return;
        }
        if (args is ["--alpha-serve"] or ["--alpha-serve", _])
        {
            using var server = Certificate(true);
            using var peer = Certificate(false);
            await AlphaHostChecks.ServeAsync(server, peer, args.ElementAtOrDefault(1));
            return;
        }
        if (args is ["--alpha-holds"])
        {
            using var server = Certificate(true);
            using var peer = Certificate(false);
            using var stranger = Certificate(false);
            await AlphaHostHoldChecks.Run(server, peer, stranger, false);
            return;
        }
        if (args.Length != 0 && !args.SequenceEqual(["--offline-scheduler"])) throw new ArgumentException("Unknown integration test option.");
        string data = PrivateDirectory();
        try { await Run(data,args.Length!=0); }
        finally { Directory.Delete(data, true); }
    }

    sealed class Observer(IProviderAdapter adapter, List<TurnRequest> turns, TurnStatus? stop) : IProviderAdapter
    {
        public Task<AgentRegistration> DiscoverAsync(CancellationToken ct) => adapter.DiscoverAsync(ct);
        public Task<ProviderHealth> HealthAsync(CancellationToken ct) => adapter.HealthAsync(ct);
        public Task<TurnResult> InvokeAsync(TurnRequest request, CancellationToken ct)
        {
            turns.Add(request);
            return stop.HasValue ? Task.FromResult(new TurnResult(stop.Value, null, null, null, [])) : adapter.InvokeAsync(request, ct);
        }
    }

    sealed class RetryLog : ILoggerProvider, ILogger
    {
        internal TaskCompletionSource SawBusy { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ILogger CreateLogger(string category) => this;
        public IDisposable? BeginScope<T>(T state) where T : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<T>(LogLevel level, EventId id, T state, Exception? exception, Func<T, Exception?, string> format)
        {
            if (id.Name == "RoomsPumpRetry" && state is IEnumerable<KeyValuePair<string,object?>> fields &&
                fields.Any(x => x.Key == "Reason" && Equals(x.Value, nameof(ErrorCode.Unavailable)))) SawBusy.TrySetResult();
        }
        public void Dispose() { }
    }

    sealed class ControlledPump(Func<CancellationToken,Task> execute) : BackgroundService
    {
        protected override Task ExecuteAsync(CancellationToken stoppingToken) => execute(stoppingToken);
    }

    static async Task CheckExit(bool fault, bool requested, bool whileStarting = false)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pump = new ControlledPump(async ct => {
            started.SetResult();
            if (requested) await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            if (fault) throw new InvalidOperationException("fixed fixture");
        });
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Services.AddSingleton<IHostLifetime, ConsoleLifetimeFixture>();
        builder.Services.AddSingleton<IHostedService>(pump);
        // The scheduler's failure stops the host before its last service has started.
        if (whileStarting) builder.Services.AddSingleton<IHostedService>(sp => new DeadlineChecks.Neighbour(async _ => {
            var stopping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            sp.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.Register(() => stopping.TrySetResult());
            await stopping.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }, _ => Task.CompletedTask));
        using var host = builder.Build();
        var run = RoomsPilot.RunMonitoredAsync(host, pump);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        if (requested) host.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
        var status = await run.WaitAsync(TimeSpan.FromSeconds(10));
        Check(status == (requested ? 0 : 1), requested ? "operator shutdown exits successfully" :
            fault ? "faulted scheduler exits nonzero" + (whileStarting ? " while the host is still starting" : "") : "unexpected successful scheduler completion exits nonzero");
    }

    sealed class ConsoleLifetimeFixture : IHostLifetime
    {
        public Task WaitForStartAsync(CancellationToken ct) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
    }

    static async Task CheckPilotPolicy(RoomsPilot.PilotPolicy policy, Caller actor, Room room, AgentRegistration agent)
    {
        var request = new TurnRequest(room.RoomId, Guid.NewGuid(), agent.AgentId, 1, TurnPurpose.InitialAssessment,
            RoomMode.Roundtable, "Author", new([], false, null), DateTimeOffset.UtcNow.AddMinutes(1), [Capability.StructuredResponse]);
        async Task Decision(PolicyDecision expected, string label, Caller? c=null, Room? r=null, AgentRegistration? a=null, TurnRequest? t=null) =>
            Check(await policy.AuthorizeTurnAsync(c ?? actor, r ?? room, a ?? agent, t ?? request, default) == expected, label);
        await Decision(PolicyDecision.Permitted, "pilot policy permits the enrolled non-sensitive synthetic turn");
        await Decision(PolicyDecision.Denied, "pilot policy requires authenticated operator", c:new(Guid.NewGuid()));
        await Decision(PolicyDecision.Denied, "pilot policy requires its policy version", r:room with {PolicyVersion="unknown"});
        await Decision(PolicyDecision.Denied, "pilot policy requires Roundtable", r:room with {Mode=RoomMode.Debate});
        await Decision(PolicyDecision.Denied, "pilot policy refuses private classification", r:room with {Classification=Classification.Private});
        await Decision(PolicyDecision.Denied, "pilot policy binds room identity", t:request with {RoomId=Guid.NewGuid()});
        await Decision(PolicyDecision.Denied, "pilot policy binds requesting agent", t:request with {AgentId=Guid.NewGuid()});
        var unknown = Guid.NewGuid();
        await Decision(PolicyDecision.Denied, "pilot policy checks enrolled agent and provider pair",
            a:agent with {AgentId=unknown}, t:request with {AgentId=unknown});
        await Decision(PolicyDecision.Denied, "pilot policy checks room provider allowlist", r:room with {AllowedProviderIds=[unknown]});
        await Decision(PolicyDecision.Denied, "pilot policy requires fixture.synthetic profile", a:agent with {ExecutionProfile="another.profile"});
        await Decision(PolicyDecision.Denied, "pilot policy requires enabled registration", a:agent with {Enabled=false});
        await Decision(PolicyDecision.Denied, "pilot policy requires permitted entitlement", a:agent with {PolicyStatus=Entitlement.Unknown});
        await Decision(PolicyDecision.Denied, "pilot policy allows only StructuredResponse", t:request with {AllowedCapabilities=[Capability.StructuredResponse,Capability.ReadOnlyTools]});
    }

    static async Task CheckStoreRecovery(X509Certificate2 server, X509Certificate2 peer)
    {
        string data = PrivateDirectory();
        try
        {
            var options = new RoomsPilot.Options(true, 8741, server.GetCertHashString(HashAlgorithmName.SHA256), peer.GetCertHashString(HashAlgorithmName.SHA256));
            await using var host = await RoomsPilot.BuildAsync(options, server, data);
            var services = host.Services;
            var pump = services.GetRequiredService<RoomsPilot.PilotPump>();
            var actor = services.GetRequiredService<Caller>();
            var engine = services.GetRequiredService<RoomService>();
            var retry = new RetryLog();
            services.GetRequiredService<ILoggerFactory>().AddProvider(retry);
            // Start the actual production pump, independently of whether this machine can open a listener.
            await pump.StartAsync(default);
            try
            {
                using (var locker = new SqliteConnection(new SqliteConnectionStringBuilder {
                    DataSource=Path.Combine(data, "rooms.sqlite"), Pooling=false, DefaultTimeout=5 }.ToString()))
                {
                    locker.Open();
                    using var hold = locker.CreateCommand();
                    hold.CommandText = "PRAGMA locking_mode=EXCLUSIVE; BEGIN EXCLUSIVE;";
                    hold.ExecuteNonQuery();
                    // Release only after the real store's timeout has surfaced as Unavailable to the real pump.
                    var outcome = await Task.WhenAny(pump.ExecuteTask!, retry.SawBusy.Task).WaitAsync(TimeSpan.FromSeconds(30));
                    Check(outcome == retry.SawBusy.Task, "scheduler reports real SQLite BUSY and schedules a retry");
                }
                Check(!pump.ExecuteTask!.IsCompleted, "real SQLite BUSY leaves the scheduler running for retry");
                var agents = (await engine.ListAgentsAsync(actor, null, 2, default)).Items;
                var create = new CreateRoom(Guid.NewGuid(), null, "Busy recovery", RoomMode.Roundtable,
                    [new(agents[0].AgentId,"Author"),new(agents[1].AgentId,"Reviewer")], RoomLimits.Pilot, Classification.NonSensitive);
                var room = await engine.CreateRoomAsync(actor, create, default);
                await CheckPilotPolicy((RoomsPilot.PilotPolicy)services.GetRequiredService<IRoomPolicy>(), actor, room, agents[0]);
                room = await engine.PostMessageAsync(actor,room.RoomId,new(room.Version,Guid.NewGuid(),[],MessageKind.Question,null,"Summarize the fixture."),default);
                room = await engine.CommandAsync(actor, room.RoomId, RoomAction.Start, new(room.Version, Guid.NewGuid()), default);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                while (room.State == RoomState.Running)
                {
                    await Task.Delay(30, timeout.Token);
                    room = await engine.GetRoomAsync(actor, room.RoomId, timeout.Token);
                }
                var events = await engine.EventsAsync(actor, room.RoomId, 0, 100, default);
                Check(room.State==RoomState.Completed && events.Items.Count(e=>e.Kind==EventKind.TurnClaimed)==7 &&
                    events.Items.Count(e=>e.Kind==EventKind.TurnCompleted)==7, "after the lock is released the same pump completes a new room exactly once");
            }
            finally { await pump.StopAsync(default); }
        }
        finally { Directory.Delete(data,true); }
    }

    // With unknown set, the seat stands in for a launcher that cannot confirm its process tree is gone.
    sealed class BlockingSeat(IProviderAdapter adapter,TaskCompletionSource<TurnRequest> entered,bool unknown) : IProviderAdapter
    {
        public Task<AgentRegistration> DiscoverAsync(CancellationToken ct) => adapter.DiscoverAsync(ct);
        public Task<ProviderHealth> HealthAsync(CancellationToken ct) => adapter.HealthAsync(ct);
        public async Task<TurnResult> InvokeAsync(TurnRequest request,CancellationToken ct)
        {
            entered.SetResult(request);
            try { await Task.Delay(Timeout.InfiniteTimeSpan,ct); }
            catch (OperationCanceledException) when (unknown && ct.IsCancellationRequested)
            { return new(TurnStatus.Unknown,null,new(3,1),"runtime.cleanup_unverified",[]); }
            throw new InvalidOperationException("Blocking fixture unexpectedly resumed.");
        }
    }

    static async Task CheckHostShutdown(X509Certificate2 server,X509Certificate2 peer,bool unknown)
    {
        string data=PrivateDirectory();
        var options=new RoomsPilot.Options(true,8741,server.GetCertHashString(HashAlgorithmName.SHA256),peer.GetCertHashString(HashAlgorithmName.SHA256));
        try
        {
            Guid roomId;
            long stoppedVersion;
            await using (var composition=await RoomsPilot.BuildAsync(options,server,data))
            {
                var services=composition.Services;
                var actor=services.GetRequiredService<Caller>();
                var db=services.GetRequiredService<IRoomStore>();
                var inventory=await services.GetRequiredService<RoomService>().ListAgentsAsync(actor,null,2,default);
                var seats=inventory.Items;
                var entered=new TaskCompletionSource<TurnRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
                var pairs=seats.Select(a=>(a,(IProviderAdapter)new BlockingSeat(NativeAdapter.CreateSynthetic(a.AgentId,a.ProviderId),entered,unknown)));
                var engine=ActivatorUtilities.CreateInstance<RoomService>(services,pairs,RoomsPilot.PolicyVersion);
                var builder=Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
                builder.Services.AddSingleton<IHostLifetime,ConsoleLifetimeFixture>();
                builder.Services.AddSingleton(db);
                builder.Services.AddSingleton(actor);
                builder.Services.AddSingleton(engine);
                builder.Services.AddHostedService<RoomsPilot.PilotPump>();
                using var host=builder.Build();
                var draft=await engine.CreateRoomAsync(actor,new(Guid.NewGuid(),null,"Shutdown fixture",RoomMode.Roundtable,
                    [new(seats[0].AgentId,"Author"),new(seats[1].AgentId,"Reviewer")],RoomLimits.Pilot,Classification.NonSensitive),default);
                roomId=draft.RoomId;
                var brief=await engine.PostMessageAsync(actor,roomId,new(draft.Version,Guid.NewGuid(),[],MessageKind.Question,null,"Wait for shutdown."),default);
                await engine.CommandAsync(actor,roomId,RoomAction.Start,new(brief.Version,Guid.NewGuid()),default);
                await host.StartAsync();
                var inFlight=await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
                using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(15));
                await host.StopAsync(timeout.Token);
                var events=await db.ReadAsync(roomId,0,100,default);
                if (unknown)
                    Check(events.Items[^1] is {State:RoomState.Paused,Reason:"turnUnknown"} &&
                        events.Items[^2].Turn is {Status:TurnStatus.Unknown,DiagnosticCode:"runtime.cleanup_unverified"} unsure &&
                        unsure.TurnId==inFlight.TurnId && unsure.Usage==new TokenUsage(3,1) && events.Items.All(e=>e.Message?.TurnId!=inFlight.TurnId),
                        "stopping the hosted scheduler while the seat reports Unknown pauses turnUnknown and settles Unknown");
                else
                    Check(events.Items[^1] is {State:RoomState.Paused,Reason:"hostStopped"} &&
                        events.Items[^2].Turn is {Status:TurnStatus.Cancelled} settled && settled.TurnId==inFlight.TurnId,
                        "stopping the hosted scheduler during a provider turn durably pauses hostStopped and settles Cancelled");
                stoppedVersion=events.NextCursor;
            }
            await using var next=await RoomsPilot.BuildAsync(options,server,data);
            var recovery=next.Services.GetRequiredService<RoomsPilot.PilotPump>();
            await recovery.StartAsync(default);
            try
            {
                var db=next.Services.GetRequiredService<IRoomStore>();
                var room=await db.GetAsync(roomId,default);
                var events=await db.ReadAsync(roomId,0,100,default);
                Check(room.State==RoomState.Paused && room.Version==stoppedVersion &&
                    events.Items[^1].Reason==(unknown?RoomReasons.TurnUnknown:RoomReasons.HostStopped) &&
                    events.Items.Count(e=>e.Kind==EventKind.TurnClaimed)==1,
                    unknown?"host restart keeps turnUnknown and the Unknown turn without recovery redispatch":
                        "host restart preserves settled shutdown reason and claim count without recovery redispatch");
            }
            finally { await recovery.StopAsync(default); }
        }
        finally { Directory.Delete(data,true); }
    }

    static async Task Run(string data,bool offlineOnly)
    {
        await CheckExit(false, true);
        await CheckExit(false, false);
        await CheckExit(true, false);
        await CheckExit(true, false, whileStarting: true);
        foreach (var version in new[] { "3.36.99", "not-a-version" })
        {
            try { RoomsPilot.CheckSqliteVersion(version); throw new Exception("Unsupported SQLite accepted"); }
            catch (InvalidDataException ex) { Check(ex.Message.Contains("3.37.0", StringComparison.Ordinal), "unsupported SQLite names minimum version"); }
        }
        Check(RoomsPilot.CheckSqliteVersion("3.37.0") == new Version(3,37,0), "minimum STRICT-capable SQLite version accepted");
        Check(await RoomsPilot.ServeAsync(data) == 0 && !Directory.EnumerateFileSystemEntries(data).Any(), "default-off entry creates no Rooms state");
        using var server = Certificate(true);
        using var peer = Certificate(false);
        using var stranger = Certificate(false);
        var missingPin = stranger.GetCertHashString(HashAlgorithmName.SHA256);
        try { RoomsPilot.FindServerCertificate(new X509Certificate2Collection(server), missingPin); throw new Exception("Absent certificate accepted"); }
        catch (InvalidDataException ex) { Check(ex.Message.Contains(missingPin, StringComparison.Ordinal), "absent pinned server certificate identifies the requested SHA-256"); }
        await CheckStoreRecovery(server,peer);
        OllamaAdmissionChecks.Run();
        await OllamaTurnChecks.RunAsync();
        MemoryWitnessChecks.Run();
        ProviderCommandChecks.Run();
        await MemoryDeploymentChecks.Run();
        await MemoryWitnessChecks.RunMemoryOperationsAsync(server, peer);
        await MemoryWitnessDeadlineChecks.Run();
        await CheckHostShutdown(server,peer,false);
        await CheckHostShutdown(server,peer,true);
        await SettlementChecks.Run();
        await DeadlineChecks.Run();
        await SeatHostChecks.Run(server,peer);
        await HostFeatureChecks.Run(server,peer,!offlineOnly);
        await AlphaHostChecks.Run(server, peer, stranger, !offlineOnly);
        await AlphaHostHoldChecks.Run(server, peer, stranger, !offlineOnly);
        await DesktopRoundtableChecks.RunAsync();
        await SyntheticWorkspaceChecks.Run(server, peer, stranger, !offlineOnly);
        await SyntheticExtensionChecks.Run(server, peer, stranger);
        await ChannelHostChecks.Run(server, peer, !offlineOnly);
        await ToolListenerChecks.Run();
        await SeatToolChecks.Run(server, peer);
        await SavedSessionChecks.Run(server, peer);
        await PolicyDecisionChecks.Run(server, peer);
        await ConnectorHostChecks.Run(server, peer);
        await EngineeringHostChecks.Run(server, peer, stranger);
        await PersonalMemoryChecks.Run(server, peer, stranger);
        if (offlineOnly) return;
        using var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        int port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        reservation.Stop();
        var origin = new Uri($"https://127.0.0.1:{port}/");
        var config = new RoomsPilot.Options(true, port, server.GetCertHashString(HashAlgorithmName.SHA256), peer.GetCertHashString(HashAlgorithmName.SHA256));
        var actor = new Caller(new Guid(Convert.FromHexString(config.OperatorCertificate).AsSpan(0, 16)));
        using var wrongName = Certificate(true, dnsOnly: true);
        foreach (var bad in new[] { wrongName, stranger })
        {
            try
            {
                await using var invalid = await RoomsPilot.BuildAsync(config with { ServerCertificate = bad.GetCertHashString(HashAlgorithmName.SHA256) }, bad, data);
                throw new Exception("Unusable loopback server certificate accepted");
            }
            catch (InvalidDataException) { Check(true, "server certificate requires IP SAN and server-auth EKU"); }
        }
        using var http = Client(origin, server, peer);
        const string rooms = RoomApi.Prefix + "/rooms";
        Room room;
        AgentRegistration[] agents;
        CreateRoom create;
        await using (var host = await RoomsPilot.BuildAsync(config, server, data))
        {
            await host.StartAsync();
            var addresses = host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses;
            Check(addresses.SequenceEqual([origin.GetLeftPart(UriPartial.Authority)]), "Kestrel binds only the configured IPv4 loopback address");
            foreach (var denied in new X509Certificate2?[] { null, stranger })
            {
                using var anonymous = Client(origin, server, denied);
                try { using var res = await anonymous.GetAsync(rooms); Check(!res.IsSuccessStatusCode, "unauthenticated peer denied"); }
                catch (HttpRequestException) { Check(true, "unauthenticated peer refused during TLS handshake"); }
            }
            agents = Wire.Decode<Inventory<AgentRegistration>>(await http.GetByteArrayAsync(RoomApi.Prefix + "/agents")).Items.ToArray();
            Check(agents.Length == 2 && agents.All(a => a.ExecutionProfile == "fixture.synthetic"), "only two synthetic provider identities enrolled");
            create = new CreateRoom(Guid.NewGuid(), null, "Pilot fixture", RoomMode.Roundtable,
                [new(agents[0].AgentId, "Author"), new(agents[1].AgentId, "Reviewer")], RoomLimits.Pilot, Classification.NonSensitive);
            string credential = "ghp_" + new string('g', 30);
            await Post(http, rooms, create with { Title = credential }, HttpStatusCode.Forbidden);
            await Post(http, rooms, create with { Classification = Classification.Private }, HttpStatusCode.Forbidden);
            Check(Wire.Decode<Inventory<Room>>(await http.GetByteArrayAsync(rooms)).Items.IsEmpty, "private and credential-shaped inputs never become rooms");
            room = Wire.Decode<Room>(await Post(http, rooms, create, HttpStatusCode.Created));
            string path = rooms + "/" + room.RoomId;
            var text = new PostMessage(room.Version, Guid.NewGuid(), [], MessageKind.Question, null, "Compare the proposals.");
            await Post(http, path + "/messages", text with { Content = credential }, HttpStatusCode.Forbidden);
            room = Wire.Decode<Room>(await Post(http, path + "/messages", text));
            Check(Wire.Decode<Room>(await Post(http, path + "/messages", text)).Version == room.Version, "retry does not duplicate the brief");
            await Post(http, path + "/start", new RoomCommand(room.Version, Guid.NewGuid()));
            using var bounded = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            do {
                room = Wire.Decode<Room>(await http.GetByteArrayAsync(path, bounded.Token));
                if (room.State == RoomState.Running) await Task.Delay(25, bounded.Token);
            } while (room.State == RoomState.Running);
            var messages = Wire.Decode<Page<Message>>(await http.GetByteArrayAsync(path + "/messages"));
            Check(room.State == RoomState.Completed && messages.Items.Count(m => m.Content == "Synthetic initial assessment.") == 2 &&
                messages.Items.Any(m => m.Content == "Synthetic peer reply.") && messages.Items.Any(m => m.Kind == MessageKind.Synthesis) &&
                messages.Items.First().SenderId == actor.ActorId, "mTLS operator to SQLite, independent assessments, peer debate and synthesis");
            await host.StopAsync();
        }

        var prompt = new RoomPrompt(SecretScan.Matches);
        var policy = new RoomsPilot.PilotPolicy(actor);
        var seen = new List<TurnRequest>();
        Guid interrupted;
        using (var db = new SqliteRoomStore(data))
        {
            RoomService Service(TurnStatus? stop)
            {
                var pairs = agents.Select(a => (a, (IProviderAdapter)new Observer(NativeAdapter.CreateSynthetic(a.AgentId, a.ProviderId), seen, stop)));
                // Mirror the host DI so this drill also exercises the shared write-time screen once #54 lands.
                var services = new ServiceCollection().AddSingleton<Func<string, bool>>(prompt.ContainsCredential).BuildServiceProvider();
                using (services) return ActivatorUtilities.CreateInstance<RoomService>(services, db, policy, pairs, RoomsPilot.PolicyVersion, (Func<Caller,bool>)(c => c == actor));
            }
            async Task<Room> Start(RoomService engine)
            {
                var r = await engine.CreateRoomAsync(actor, create with { IdempotencyKey = Guid.NewGuid() }, default);
                r = await engine.PostMessageAsync(actor, r.RoomId, new(r.Version, Guid.NewGuid(), [], MessageKind.Question, null, "Independent brief"), default);
                return await engine.CommandAsync(actor, r.RoomId, RoomAction.Start, new(r.Version, Guid.NewGuid()), default);
            }
            var engine = Service(null);
            var complete = await Start(engine);
            while (await engine.StepAsync(actor, complete.RoomId, default)) { }
            Check(seen.Count == 7 && seen.Take(2).All(t => t.Purpose == TurnPurpose.InitialAssessment &&
                t.Context.Messages.All(m => m.SenderKind != SenderKind.Agent)) &&
                seen[2].Context.Messages.Any(m => m.SenderKind == SenderKind.Agent && m.SenderId != seen[2].AgentId),
                "first assessments are isolated and peer turns receive the debate");
            foreach (var reason in new[] { TurnStatus.AuthRequired, TurnStatus.UsageLimited })
            {
                var stopped = Service(reason);
                var r = await Start(stopped);
                int before = seen.Count;
                while (await stopped.StepAsync(actor, r.RoomId, default)) { }
                var events = await db.ReadAsync(r.RoomId, 0, 100, default);
                Check(events.Items.Any(e => e.Turn?.Status == reason) && events.Items.Last().State == RoomState.Paused &&
                    seen.Count == before + 1, reason + " pauses after one provider call");
            }
            var incomplete = await Start(engine);
            interrupted = incomplete.RoomId;
            var request = new TurnRequest(interrupted, Guid.NewGuid(), agents[0].AgentId, 1, TurnPurpose.InitialAssessment,
                RoomMode.Roundtable, "Author", new([], false, null), DateTimeOffset.UtcNow.AddMinutes(1), []);
            await db.ClaimAsync(request, incomplete.Version, default);
        }
        await using (var restart = await RoomsPilot.BuildAsync(config, server, data))
        {
            await restart.StartAsync();
            var history = Wire.Decode<Page<RoomEvent>>(await http.GetByteArrayAsync(rooms + "/" + interrupted + "/events"));
            Check(history.Items.Last().State == RoomState.Paused && history.Items.Count(e => e.Turn?.Status == TurnStatus.Unknown) == 1 &&
                history.Items.Count(e => e.Kind == EventKind.TurnClaimed) == 1, "restart pauses the abandoned claim before traffic and never replays it");
            await restart.StopAsync();
        }
    }
}
