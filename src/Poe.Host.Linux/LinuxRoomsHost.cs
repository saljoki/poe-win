using System.Net;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Poe.Collaboration.Engine;
using Poe.Collaboration.Store;
using Poe.Collaboration.Web;
using Poe.Contracts;
using Poe.Providers;
using Poe.Runtime.Linux;

namespace Poe.Host.Linux;

internal static class LinuxRoomsHost
{
    internal const string PolicyVersion = "linux.fixture.v1";
    // A second deterministic participant, so a room has the two seats Roundtable needs without any provider.
    internal static readonly (Guid Agent, Guid Provider) Synthetic =
        (Guid.Parse("8e4b2d71-3c9a-4f15-b6e0-1d7a9c3f5e24"), Guid.Parse("f1a6c0e3-9b27-4d84-a5f1-6e3b8d2c7a90"));

    // How long a stop may take: longer than the launcher client needs to settle a cancelled turn (at most 5 s to send
    // the request, then 30 s for the outcome). The unit's TimeoutStopSec covers this and the settle bound together.
    internal static readonly TimeSpan StopBudget = TimeSpan.FromSeconds(45);
    // Kestrel stops before the scheduler and waits for its connections. One still open after this is dropped, so that a slow
    // or silent client leaves the rest of the budget to the scheduler.
    internal static readonly TimeSpan DrainLimit = TimeSpan.FromSeconds(5);
    // Amendment 4 point 5: how long a host whose stop failed still waits for a turn to settle. The engine cancels a
    // provider call at its turn deadline (at most 720 s); the minute covers its cleanup.
    internal static readonly TimeSpan SettleBound = TimeSpan.FromSeconds(720 + 60);

    internal const string SystemSqlite = "/usr/lib/x86_64-linux-gnu/libsqlite3.so.0";

    // Load Ubuntu's SQLite by absolute path, once, before the store's first connection. No search path is used.
    static readonly Lazy<Version> Sqlite = new(() => {
        System.Runtime.InteropServices.NativeLibrary.SetDllImportResolver(typeof(SQLitePCL.SQLite3Provider_sqlite3).Assembly,
            (name, _, _) => name == "sqlite3" ? System.Runtime.InteropServices.NativeLibrary.Load(SystemSqlite) : IntPtr.Zero);
        SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_sqlite3());
        SQLitePCL.raw.FreezeProvider();
        return CheckSqliteVersion(SQLitePCL.raw.sqlite3_libversion().utf8_to_string());
    });

    internal static Version EnsureSqlite() => Sqlite.Value;

    internal static Version CheckSqliteVersion(string? value)
    {
        if (!Version.TryParse(value, out var version) || version < new Version(3, 37, 0))
            throw new InvalidDataException("Rooms requires SQLite 3.37.0 or later for STRICT tables.");
        return version;
    }

    internal static Caller OperatorFor(string pin) => new(new Guid(Convert.FromHexString(pin).AsSpan(0, 16)));

    // The host always binds 127.0.0.1. The address is not configurable.
    internal static Task<WebApplication> BuildAsync(HostOptions options, X509Certificate2 server, string data, ITurnLauncher launcher) =>
        BuildOnAsync(IPAddress.Loopback, options, server, data, launcher);

    // Separate only so the offline suite can prove the connection gate by binding a non-loopback address.
    internal static async Task<WebApplication> BuildOnAsync(IPAddress listen, HostOptions options, X509Certificate2 server, string data,
        ITurnLauncher launcher, Action<IServiceCollection>? also = null)
    {
        options.Validate();
        Certificates.RequireServer(server, options.ServerCertificateSha256);
        _ = Sqlite.Value;
        var origin = new Uri($"https://127.0.0.1:{options.Port}/");
        var actor = OperatorFor(options.OperatorCertificateSha256);
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions {
            Args = [], ContentRootPath = AppContext.BaseDirectory, EnvironmentName = Environments.Production });
        builder.Host.UseConsoleLifetime();
        builder.Services.AddRouting();
        builder.Logging.AddSimpleConsole().SetMinimumLevel(LogLevel.Warning);
        builder.WebHost.UseKestrel(k => {
            k.AddServerHeader = false;
            k.Limits.MaxRequestBodySize = Wire.MaxFrameBytes;
            var drained = new CancellationTokenSource();
            k.ApplicationServices.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.Register(() => drained.CancelAfter(DrainLimit));
            k.Listen(listen, options.Port, listener => {
                // Refuse any non-loopback peer before TLS, whatever route or credential it presents.
                listener.Use(next => async connection => {
                    if (!Loopback.Accept(connection.RemoteEndPoint)) { connection.Abort(); return; }
                    using var drop = drained.Token.Register(connection.Abort);
                    await next(connection);
                });
                listener.UseHttps(new HttpsConnectionAdapterOptions {
                    ServerCertificate = server, ClientCertificateMode = ClientCertificateMode.RequireCertificate,
                    SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    ClientCertificateValidation = (peer, _, _) => Certificates.Operator(peer, options.OperatorCertificateSha256)
                });
            });
        });
        builder.Services.Configure<Microsoft.Extensions.Hosting.HostOptions>(o => o.ShutdownTimeout = StopBudget);
        builder.Services.AddSingleton<IRoomStore>(_ => new SqliteRoomStore(data));
        builder.Services.AddSingleton<IRoomPolicy>(new LinuxPolicy(actor));
        builder.Services.AddSingleton(actor);
        var linux = new LinuxFixtureAdapter(launcher);
        var synthetic = NativeAdapter.CreateSynthetic(Synthetic.Agent, Synthetic.Provider);
        var registrations = new List<(AgentRegistration, IProviderAdapter)> {
            (await linux.DiscoverAsync(default), linux), (await synthetic.DiscoverAsync(default), synthetic) };
        var prompt = new RoomPrompt(CredentialScreen.Matches);
        builder.Services.AddSingleton(sp => new RoomService(sp.GetRequiredService<IRoomStore>(), sp.GetRequiredService<IRoomPolicy>(),
            registrations, PolicyVersion, c => c == actor, prompt.ContainsCredential));
        builder.Services.AddSingleton<HostPump>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<HostPump>());
        also?.Invoke(builder.Services);
        var app = builder.Build();
        try
        {
            app.MapRooms(origin, app.Services.GetRequiredService<RoomService>(), ctx =>
                ValueTask.FromResult(Certificates.Operator(ctx.Connection.ClientCertificate, options.OperatorCertificateSha256) ? actor : null));
            return app;
        }
        catch { await app.DisposeAsync(); throw; }
    }

    // Serve until the host is told to stop, and return the process exit code. Only a clean stop is 0.
    internal static async Task<int> RunAsync(WebApplication host, TimeSpan? settleBound = null)
    {
        // A stop can arrive while the host is still starting. The wait below then returns at once and stops what has started.
        try { await host.StartAsync(); }
        catch (OperationCanceledException) when (host.Lifetime.ApplicationStopping.IsCancellationRequested) { }
        try { await host.WaitForShutdownAsync(); return 0; }
        catch (Exception e)
        {
            Console.Error.WriteLine($"Rooms host stop was not clean ({e.GetType().Name}). Treat it as an unclean exit.");
            // The caller disposes the host, and with it the store, as soon as this returns. Wait for the scheduler first,
            // so that a turn still settling gets its outcome, usage and pause.
            var scheduler = host.Services.GetRequiredService<HostPump>().ExecuteTask;
            if (scheduler != null && await Task.WhenAny(scheduler, Task.Delay(settleBound ?? SettleBound)) != scheduler)
                Console.Error.WriteLine("Rooms scheduler did not settle its turn before exit.");
            return 1;
        }
    }

    // Only the authenticated operator, a non-sensitive Roundtable, the two enrolled participants with their exact
    // profiles, and StructuredResponse. Tools are never authorized on this host.
    internal sealed class LinuxPolicy(Caller actor) : IRoomPolicy
    {
        static readonly (Guid Agent, Guid Provider, string Profile)[] Permitted = [
            (LauncherProtocol.Registration.AgentId, LauncherProtocol.Registration.ProviderId, "fixture.linux"),
            (Synthetic.Agent, Synthetic.Provider, "fixture.synthetic")];

        public Task<PolicyDecision> AuthorizeTurnAsync(Caller caller, Room room, AgentRegistration agent, TurnRequest request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            bool permitted = caller == actor && room.PolicyVersion == PolicyVersion && room.Mode == RoomMode.Roundtable &&
                room.Classification == Classification.NonSensitive && room.RoomId == request.RoomId && agent.AgentId == request.AgentId &&
                Permitted.Contains((agent.AgentId, agent.ProviderId, agent.ExecutionProfile)) && room.AllowedProviderIds.Contains(agent.ProviderId) &&
                agent.Capabilities.All(c => c == Capability.StructuredResponse) && agent.Enabled && agent.PolicyStatus == Entitlement.Permitted &&
                request.AllowedCapabilities.All(c => c == Capability.StructuredResponse);
            return Task.FromResult(permitted ? PolicyDecision.Permitted : PolicyDecision.Denied);
        }

        public Task<PolicyDecision> AuthorizeToolAsync(Caller caller, ToolRequest request, CancellationToken ct) => Task.FromResult(PolicyDecision.Denied);
    }

    // The scheduler: recover interrupted turns at start, step running rooms, pause running rooms at stop.
    // This mirrors the Windows pilot pump; C27 owns moving one shared copy into a common host library.
    internal sealed class HostPump(IRoomStore store, RoomService engine, Caller actor, ILogger<HostPump> logger) : BackgroundService, IHostedLifecycleService
    {
        // The host calls this before it stops any service. Dispatch ends and the turn in flight is cancelled now, not after
        // Kestrel's connections have closed. StopAsync comes after them, so its pause also covers a Start they sent.
        public Task StoppingAsync(CancellationToken ct)
        {
            _ = Task.Run(() => base.StopAsync(ct), CancellationToken.None);
            return Task.CompletedTask;
        }

        public Task StartingAsync(CancellationToken ct) => Task.CompletedTask;
        public Task StartedAsync(CancellationToken ct) => Task.CompletedTask;
        public Task StoppedAsync(CancellationToken ct) => Task.CompletedTask;

        public override async Task StartAsync(CancellationToken ct)
        {
            await store.RecoverIncompleteAsync(ct);
            await base.StartAsync(ct);
        }

        // Amendment 4: stop dispatching, then pause every room still Running so the host's downtime uses none of its budget.
        // Report the stop as unsuccessful, by throwing, unless the scheduler finished and every pause is durable within the
        // stop budget, which is ct.
        public override async Task StopAsync(CancellationToken ct)
        {
            bool paused = false;
            int reported = 0;
            void Report()
            {
                if (Interlocked.Exchange(ref reported, 1) != 0) return;
                logger.LogError("Rooms host stop was not clean: stop budget spent {Spent}, scheduler finished {Finished}, pauses written {Paused}.",
                    ct.IsCancellationRequested, Finished, Volatile.Read(ref paused));
            }

            // A store call can block this thread past the deadline, so the deadline reports the failure itself.
            using (ct.Register(Report))
            {
                await base.StopAsync(ct);
                // No attempt starts after the deadline. One already in progress is left to end, because its write must not be torn.
                while (!ct.IsCancellationRequested && !(paused = await PauseRunningRoomsAsync()))
                {
                    try { await Task.Delay(TimeSpan.FromSeconds(1), ct); }
                    catch (OperationCanceledException) { }
                }
            }
            // Read once the callback can no longer run. A pause that landed after the deadline does not make the stop clean, and
            // without the deadline the loop ends only when every pause is written.
            if (Finished && !ct.IsCancellationRequested) return;
            Report();
            throw new InvalidOperationException("The Rooms host stop was not clean.");
        }

        // base.StopAsync also returns when the budget runs out. A turn still settling then has no durable outcome yet.
        bool Finished => ExecuteTask is null or { IsCompleted: true, IsFaulted: false };

        // One attempt, written with no cancellation so that it is never torn. Returns false if the store refused any part of
        // it. Each attempt reads the rooms again, so a pause that landed before an error is not repeated.
        async Task<bool> PauseRunningRoomsAsync()
        {
            try
            {
                Guid? after = null;
                while (true)
                {
                    var page = await store.ListAsync(after, RoomApi.MaxPageSize, CancellationToken.None);
                    foreach (var room in page.Items.Where(r => r.State == RoomState.Running))
                        await engine.PauseForHostStopAsync(actor, room.RoomId, CancellationToken.None);
                    if (page.Items.Length < RoomApi.MaxPageSize) return true;
                    after = page.Items[^1].RoomId;
                }
            }
            catch (Exception e) when (e is IOException or ContractException)
            {
                logger.LogWarning("Rooms host could not pause a running room at stop ({Reason}).",
                    e is ContractException c ? c.Code.ToString() : "IO");
                return false;
            }
        }

        protected override async Task ExecuteAsync(CancellationToken ct)
        {
            int failures = 0;
            while (!ct.IsCancellationRequested)
            {
                int delay = 250;
                try
                {
                    Guid? after = null;
                    while (true)
                    {
                        var page = await store.ListAsync(after, RoomApi.MaxPageSize, ct);
                        foreach (var room in page.Items.Where(r => r.State == RoomState.Running))
                            while (await engine.StepAsync(actor, room.RoomId, ct)) ct.ThrowIfCancellationRequested();
                        if (page.Items.Length < RoomApi.MaxPageSize) break;
                        after = page.Items[^1].RoomId;
                    }
                    failures = 0;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception e)
                {
                    failures = Math.Min(failures + 1, 5);
                    delay = 1000 << (failures - 1);
                    logger.LogWarning("Rooms scheduler pass failed ({Reason}); retrying in {Delay} ms.",
                        e is ContractException c ? c.Code.ToString() : "Unexpected", delay);
                }
                try { await Task.Delay(delay, ct); }
                catch (OperationCanceledException) { break; }
            }
        }
    }
}
