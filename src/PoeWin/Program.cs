using System.Net;
using System.Security.Authentication;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Runtime.ExceptionServices;
using System.Runtime.Versioning;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Poe.Contracts;
using Poe.Collaboration.Engine;
using Poe.Collaboration.Store;
using Poe.Collaboration.Web;
using Poe.Collaboration.Web.Features.Memory;
using Poe.Policy;
using Poe.Providers;
using Poe.Runtime.Windows.Collaboration;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using PoeWin;

static class Program
{
    static string Home => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PoeWin");
    static string State => Path.Combine(Home, "state");
    static string WorkerHome()
    {
        // The launcher verifies the package token, package workspace and assigned
        // Job Object before resuming this versioned executable.
        string app = Environment.ProcessPath ?? throw new InvalidDataException("Missing worker executable");
        string version = Path.GetDirectoryName(app) ?? throw new InvalidDataException("Missing worker installation");
        string home = Path.GetDirectoryName(version) ?? throw new InvalidDataException("Missing installation root");
        if (!Path.IsPathFullyQualified(home) || !Regex.IsMatch(Path.GetFileName(version), @"\A[A-Fa-f0-9]{64}\z") ||
            !Path.GetFileName(home).Equals("PoeWin",StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Unexpected worker installation");
        return home;
    }

    static int Main(string[] args)
    {
        try
        {
            if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
                throw new PlatformNotSupportedException("Poe requires native Windows x64.");
            if (args is ["restore-worker-registry"]) { WorkerProfile.RestoreAsSystem(State); return 0; }
            if (args is ["worker-package", var operation] && operation is "provision" or "prepare-retire" or "retire")
                return WorkerProfile.Setup(State, operation);
            if (args is ["fixture-child"]) { Thread.Sleep(TimeSpan.FromMinutes(10)); return 0; }
            if (args is ["fixture", var fixtureId, var duration] &&
                Regex.IsMatch(fixtureId, @"\Abuild-fixture-[0-9]{8}-[0-9]{4}-[a-f0-9]{4}\z"))
                return Fixture(WorkerHome(), fixtureId, int.Parse(duration, CultureInfo.InvariantCulture));
            if (args is ["test-worker", var testId, var writerHandle])
                return NativeJobs.RunTests(WorkerHome(), testId, writerHandle);
            // Chat has no access to supervisor state. Handle its two narrowly scoped
            // subprocess operations before constructing the state store.
            if (args is ["whatsapp-chat"])
            {
                string dir = Path.Combine(Home,"whatsapp");
                string cli = File.ReadAllText(Path.Combine(dir,"claude.path"));
                string flags = $"--strict-mcp-config --mcp-config \"{Path.Combine(dir,"mcp.json")}\" --setting-sources \"\" --disable-slash-commands --tools mcp__whatsapp__send --allowedTools mcp__whatsapp__send --dangerously-load-development-channels server:whatsapp";
                WhatsApp.SetRestartLimit(dir,false);
                var clock=Stopwatch.StartNew();
                return WhatsApp.Supervise(() => {
                    using var chat=WindowsJob.StartConsole(cli,dir,flags);
                    chat.Exited(-1);
                    return chat.ExitCode();
                },()=>clock.Elapsed,Thread.Sleep,()=>WhatsApp.SetRestartLimit(dir,true));
            }
            if (args is ["whatsapp-key"])
            {
                Console.WriteLine(WhatsApp.Key(Path.Combine(Home,"whatsapp")));
                return 0;
            }
            if (args is ["whatsapp-lease"])
                return WhatsApp.Lease(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"PoeWinWhatsApp"));
            if (args is ["rooms-memory", ..])
            {
                if (args is not ["rooms-memory", "provision"])
                { Console.Error.WriteLine("Usage: PoeWin rooms-memory provision"); return 2; }
                return RoomsPilot.ProvisionProjectMemoryAsync(Path.Combine(Home, "rooms")).GetAwaiter().GetResult();
            }
            if (args is ["rooms-channel", ..])
                return ChannelCommands.RunAsync(Home, args[1..]).GetAwaiter().GetResult();
            // Read-only, and often run as a seat account, which has no access to supervisor or Rooms state.
            if (args is ["rooms-provider", ..])
                return ProviderCommands.Run(args[1..], Console.Out, Console.Error);
            if (args is ["rooms"])
                return RoomsPilot.ServeAsync(Path.Combine(Home, "rooms")).GetAwaiter().GetResult();
            // Started by the seat's on-demand task as the seat account. It never opens supervisor state.
            if (args is ["rooms-seat", var seatFamily] && seatFamily is "claude" or "codex")
                return SeatWorker.ServeAsync(WorkerHome(), seatFamily, new RoomPrompt(SecretScan.Matches)).GetAwaiter().GetResult();
            if (args is ["rooms-seat-hold", var holdFamily, var holdSeat, var holdHost] && holdFamily is "claude" or "codex")
                return SeatHoldEnrollment.Run(State, holdFamily, holdSeat, holdHost);
            if (args is ["rooms-seat-hold-move", var oldHost, var newHost, var holdStage])
                return SeatHoldEnrollment.RunMove(State, oldHost, newHost, holdStage);
            var store = new RunStore(State);
            switch (args)
            {
                case ["live"]:
                    LiveLane.Serve(Home);
                    return 0;
                case ["live-setup"]:
                    LiveSetup.Prepare(Home).GetAwaiter().GetResult();
                    return 0;
                case ["console"]:
                    OperatorConsole.Serve(Home);
                    return 0;
                case ["login-restored", var provider] when provider is "codex" or "claude" or "antigravity":
                    File.Delete(Path.Combine(State,"auth-"+provider));
                    return 0;
                case ["provider-check", var checkedRole] when checkedRole is "Author" or "Reviewer":
                    // Under the supervisor lock: an overnight activation uses the same role task and ticket.
                    FileStream busy;
                    try { busy=store.Lock(); }
                    catch (IOException) { Console.Error.WriteLine("Poe is running a job. Try again when it has finished."); return 1; }
                    using (busy)
                        return ProviderCheck.Run(Home,State,checkedRole,AgentBroker.Request,Console.Out).GetAwaiter().GetResult();
                case ["agent", var role]:
                    AgentBroker.Serve(role).GetAwaiter().GetResult();
                    return 0;
                case ["validate-targets", var stage] when Regex.IsMatch(stage,@"\Atargets-stage-[a-f0-9]{32}\z"):
                    foreach (var candidate in TargetCatalog.Load(Path.Combine(State,stage)).Values)
                        new QueueStore(State).CheckRepositoryOwner(candidate.Repository);
                    TargetCatalog.MaxUnits(Path.Combine(State,stage));
                    return 0;
                case ["overnight"]:
                    string workerPassword = Console.ReadLine() ?? throw new InvalidDataException("Missing worker credential");
                    using (store.Lock())
                    {
                        var targets=TargetCatalog.Load(State);
                        using var http = GitHubRepository.Publisher(State);
                        var pipelines=new List<Pipeline>();
                        foreach (var target in targets.Values)
                            pipelines.Add(new Pipeline(State,target,new GitHubRepository(http,target),
                                new NativeJobs(Home,workerPassword,target)));
                        new Coordinator(State,pipelines).Run(TargetCatalog.MaxUnits(State));
                    }
                    return 0;
                case ["health"]:
                    new OperatorReports(State).Health();
                    store.ExportOverview();
                    return 0;
                case ["notify-test"]:
                    return new Notifier(State).Send("Test alert. Alerts are working.") ? 0 : 1;
                case ["triage"]:
                    string triage;
                    try
                    {
                        triage=new OperatorReports(State).Triage();
                    }
                    catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or InvalidDataException or UnauthorizedAccessException)
                    {
                        new Notifier(State).Send("Triage could not read its local state. Inspect the administrator console.");
                        throw;
                    }
                    new Notifier(State).Send(DailyTriage.Notification(triage));
                    return 0;
                case ["queue", _, _, "approve-plan" or "reject-plan", var digest, .. var noteWords] when (args[3]=="approve-plan") == (noteWords.Length==0):
                    // Applied by the coordinator with the console decisions, so rejection feedback is kept.
                    Directory.CreateDirectory(Path.Combine(Home,"operator-controls"));
                    OperatorConsole.Control(Home,"/"+args[3],digest,noteWords.Length==0 ? null : string.Join(' ',noteWords));
                    Console.WriteLine("recorded; applied on the next activation");
                    return 0;
                case ["queue", var repository, var spec, .. var action]:
                    var entry = new QueueStore(State).Apply(repository, spec, action);
                    Console.WriteLine(entry.State);
                    return 0;
                case ["supervise"]:
                    using (store.Lock())
                    {
                        var diagnostic = Path.Combine(State,"fixture-error.json");
                        try
                        {
                            store.Recover();
                            int result=0;
                            if (new OperatorReports(State).Paused)
                                store.Finish(store.Begin(), "paused", "Jobs paused by operator");
                            else
                            {
                                string password = Console.ReadLine() ?? throw new InvalidDataException("Missing worker credential");
                                int seconds = int.Parse(File.ReadAllText(Path.Combine(State, "duration")), CultureInfo.InvariantCulture);
                                if (seconds is < 1 or > 300) throw new InvalidDataException("Fixture duration must be 1..300 seconds");
                                result=Supervise(store,password,seconds);
                            }
                            if (result==0) File.Delete(diagnostic);
                            return result;
                        }
                        catch (Exception ex)
                        {
                            // Export only runtime metadata, under the same lock as successful cleanup.
                            try { RunStore.Atomic(diagnostic,System.Text.Json.JsonSerializer.Serialize(new {
                                method=ex.TargetSite?.Name, code=ex.HResult })); }
                            catch (Exception io) when (io is IOException or UnauthorizedAccessException) { }
                            throw;
                        }
                    }
                case ["recover"]:
                    using (store.Lock()) { store.Recover(); store.Render(); }
                    return 0;
                case ["cancel"]:
                    var run = store.Current();
                    if (run?.Ended != null || run == null) return 1;
                    File.WriteAllText(store.CancelPath(run.Id), "");
                    return 0;
                default: Console.Error.WriteLine("Usage: PoeWin recover | cancel"); return 2;
            }
        }
        catch (Exception ex)
        {
            if (args.FirstOrDefault() is "fixture" or "fixture-child" or "test-worker")
            {
                var cause=ex.GetBaseException();
                int code=cause is System.ComponentModel.Win32Exception native ? native.NativeErrorCode : cause.HResult;
                return 0x47000000 | (code & 0xffff);
            }
            Console.Error.WriteLine(ex.Message); return 1;
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    static int Supervise(RunStore store, string password, int seconds)
    {
        var run = store.Begin();
        string summary;
        bool ok = false;
        try
        {
            run = store.Checkpoint(run, RunPhase.Fixture);
            using var job = WindowsJob.Launch(password, Environment.ProcessPath!, State, run.Id, seconds);
            var elapsed = Stopwatch.StartNew();
            while (!job.Exited(150))
            {
                if (store.Cancelled(run.Id)) break;
                if (elapsed.Elapsed > TimeSpan.FromSeconds(seconds + 30)) break;
            }
            if (store.Cancelled(run.Id)) summary = "Cancelled by operator";
            else if (!job.Exited(0)) summary = "Fixture timed out";
            else
            {
                uint code = job.ExitCode();
                ok = code == 0;
                summary = ok ? "Fixture passed access checks and completed" : FixtureFailure.Describe(code);
            }
        }
        catch (Exception ex) { summary = "Fixture launch or supervision failed: " + ex.Message; }
        store.Finish(run, ok ? "ok" : "fail", summary);
        return ok ? 0 : 1;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    static int Fixture(string home, string id, int seconds)
    {
        if (seconds is < 1 or > 300) return 2;
        var stage = FixtureStage.Paths;
        try
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            string worker = identity.User?.Value ?? throw new InvalidDataException("Missing worker identity");
            var checks = new[] {
                (FixtureStage.Credential, Path.Combine(home,"state","worker.dpapi"), FileAccess.Read),
                (FixtureStage.Ledger, Path.Combine(home,"state","ledger.jsonl"), FileAccess.Write),
                // The backing user can write this canary. Its package has no grant.
                (FixtureStage.Canary, Path.Combine(home,"write-probe-"+worker+".dat"), FileAccess.Write)
            };
            foreach (var (check, path, access) in checks)
            {
                stage = check;
                try
                {
                    using var probe = new FileStream(path,FileMode.Open,access,FileShare.ReadWrite);
                    return FixtureFailure.Code(stage);
                }
                catch (UnauthorizedAccessException) { }
            }
            stage = FixtureStage.Readiness;
            using (var marker = new FileStream(Path.Combine(Path.GetTempPath(),id+".ready"),
                FileMode.CreateNew, FileAccess.Write, FileShare.Read))
                marker.Write("workspace write verified"u8);
            stage = FixtureStage.Child;
            using var child = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "fixture-child")
                { UseShellExecute = false }) ?? throw new IOException("No process handle");
            Thread.Sleep(TimeSpan.FromSeconds(seconds));
            return 0;
        }
        catch (Exception ex) { return FixtureFailure.Code(stage,ex); }

    }
}

// Rooms is a separate opt-in process. The existing scheduled jobs never open its configuration or state.
internal static class RoomsPilot
{
    // A Rooms seat as the operator adds it to pilot.json (decisions 17 and 21). Script paths come
    // from the enrolment record; the configuration pins their hash.
    internal sealed record SeatOptions(string Family, Guid AgentId, Guid ProviderId, string ModelId, string AccountSid,
        string Executable, string ExecutableSha256, string? ScriptSha256 = null, DateTimeOffset? OperatorConsentUtc = null,
        string[]? AcceptedRisks = null);
    // These are requests in the local host configuration. Admission and per-turn grants
    // remain the responsibility of the reviewed component and policy implementation.
    internal sealed record FeatureOptions(bool AgentRegistry = false, bool ProjectMemory = false,
        bool Tools = false, bool AdditionalProviders = false, bool LiveSessions = false,
        bool Engineering = false, bool Channels = false, bool Artifacts = false, bool SyntheticRoom = false,
        bool AlphaRoom = false, bool SavedSessions = false, bool Connectors = false, bool PersonalMemory = false);

    internal sealed record Options(bool Enabled, int Port, string ServerCertificate, string OperatorCertificate,
        SeatOptions[]? Seats = null, int ConfigVersion = 1, FeatureOptions? Features = null);
    internal const string PolicyVersion = "pilot.readonly.v1";
    internal const int MaxConfigurationBytes = 8192;
    private static readonly (Guid Agent, Guid Provider)[] Ids = [
        (new("6df29415-ff36-40ee-8897-e3e732a704d8"), new("452aaa0d-0c76-4d7f-9e87-c23c00471731")),
        (new("910029a6-8b56-4935-b9ed-6320945fdba3"), new("62aa0723-f3bc-49d7-b41b-eb45b5d66179"))
    ];
    internal static IReadOnlyList<(Guid Agent, Guid Provider)> SyntheticIds => Ids;

    internal static async Task<int> ServeAsync(string root)
    {
        string config = Path.Combine(root, "pilot.json");
        if (!File.Exists(config)) return Disabled();
        var options = ReadPrivateOptions(root);
        if (!options.Enabled) return Disabled();
        Validate(options);
        IReadOnlyList<SeatActivation> seats = [];
        if (options.Seats is { Length: > 0 })
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Rooms seats require Windows.");
            using var self = WindowsIdentity.GetCurrent();
            string install = Path.GetDirectoryName(Path.GetFullPath(root)) ?? throw new InvalidDataException("Missing Rooms installation.");
            seats = PlanSeats(options, self.User?.Value ?? throw new UnauthorizedAccessException("Missing Rooms account SID."),
                Environment.ProcessPath, install, ReadEnrollment, TimeProvider.System, HostToken.Read);
        }
        using var certificates = new X509Store(StoreName.My, StoreLocation.CurrentUser);
        certificates.Open(OpenFlags.ReadOnly);
        using var server = FindServerCertificate(certificates.Certificates, options.ServerCertificate);
        await using var host = await BuildForServiceAsync(options, server, Path.Combine(root, "data"), seats);
        BackgroundService pump = (BackgroundService?)host.Services.GetService<AlphaRoomsPump>() ?? host.Services.GetRequiredService<PilotPump>();
        return await RunMonitoredAsync(host, pump);
    }

    static Options ReadPrivateOptions(string root)
    {
        CheckPrivate(new DirectoryInfo(root));
        var file = new FileInfo(Path.Combine(root, "pilot.json"));
        CheckPrivate(file);
        return ReadOptions(file);
    }

    internal static async Task<int> ProvisionProjectMemoryAsync(string roomsRoot, ProjectMemoryOperations? operations = null,
        CancellationToken ct = default)
    {
        var options = ReadPrivateOptions(roomsRoot);
        Validate(options);
        if (options.Features?.ProjectMemory != true)
            throw new InvalidDataException("Provisioning requires the protected ProjectMemory opt-in.");
        using var mount = await (operations ?? ProjectMemoryOperations.AzureVm).OpenAsync(
            roomsRoot, Poe.Memory.Host.MemoryOpenMode.ProvisionNew, ct);
        Console.WriteLine("Project memory provisioned. Start Rooms to reopen it for retention.");
        return 0;
    }

    static async Task<WebApplication> BuildForServiceAsync(Options options, X509Certificate2 server, string data,
        IReadOnlyList<SeatActivation> seats)
    {
        if (options.Features?.SyntheticRoom != true) return await BuildAsync(options, server, data, seats);
        // Before the web host starts, forward a console stop to the active synthetic claim.
        using var stop = new CancellationTokenSource();
        void OnStop(object? sender, ConsoleCancelEventArgs args)
        {
            args.Cancel = true;
            stop.Cancel();
        }
        Console.CancelKeyPress += OnStop;
        try { return await BuildAsync(options, server, data, seats, syntheticCancellation: stop.Token); }
        finally { Console.CancelKeyPress -= OnStop; }
    }

    internal static Options ReadOptions(FileInfo file)
    {
        byte[] bytes;
        using (var input = file.Open(FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            if (input.Length > MaxConfigurationBytes) throw new InvalidDataException($"Rooms configuration exceeds {MaxConfigurationBytes} bytes.");
            bytes = new byte[input.Length];
            input.ReadExactly(bytes);
        }
        CheckConsentForm(bytes);
        var options = JsonSerializer.Deserialize<Options>(bytes, new JsonSerializerOptions {
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false });
        if (options == null) throw new InvalidDataException("Invalid Rooms configuration.");
        ValidateFeatures(options);
        return options;
    }

    // A consent time without Z would be read with this machine's offset, so the same file would be
    // accepted on one machine and refused on another. Only a UTC instant ending in Z is accepted.
    static readonly Regex UtcInstant = new(@"\A[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(?:\.[0-9]{1,7})?Z\z", RegexOptions.CultureInvariant);

    static void CheckConsentForm(byte[] bytes)
    {
        using var document = JsonDocument.Parse(bytes);
        if (!document.RootElement.TryGetProperty("Seats", out var seats) || seats.ValueKind != JsonValueKind.Array) return;
        foreach (var seat in seats.EnumerateArray())
        {
            if (seat.ValueKind != JsonValueKind.Object) continue;
            string family = seat.TryGetProperty("Family", out var name) && name.ValueKind == JsonValueKind.String ? name.GetString()! : "with no family";
            foreach (var member in seat.EnumerateObject())
                if (member.NameEquals("OperatorConsentUtc") && member.Value.ValueKind != JsonValueKind.Null &&
                    (member.Value.ValueKind != JsonValueKind.String || !UtcInstant.IsMatch(member.Value.GetString()!)))
                    throw new InvalidDataException($"Rooms seat {family} has an OperatorConsentUtc that is not a UTC time. " +
                        "Write it as \"OperatorConsentUtc\": \"2026-12-04T10:00:00Z\"; the trailing Z is required.");
        }
    }

    static SeatEnrollment ReadEnrollment(string directory)
    {
        var path = Path.Combine(directory, SeatEnrollment.FileName);
        if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw new UnauthorizedAccessException("Linked seat enrolment record.");
        if (OperatingSystem.IsWindows()) SeatWorker.RequireProtectedRecord(path);
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length > SeatEnrollment.MaxBytes) throw new InvalidDataException("Seat enrolment record exceeds 4096 bytes.");
        var bytes = new byte[input.Length];
        input.ReadExactly(bytes);
        return SeatEnrollment.Parse(bytes);
    }

    // Startup refusals for Seats (decisions 14, 17, 20 and 21). Every refusal stops the host before it
    // opens its store or listener. enrolment reads the record that Enable-RoomSeats.ps1 wrote.
    // hostToken reads every group and privilege in the host's own token, whatever their attributes (decision 26).
    internal static IReadOnlyList<SeatActivation> PlanSeats(Options options, string hostSid, string? image, string install,
        Func<string, SeatEnrollment> enrolment, TimeProvider clock, Func<HostTokenFacts> hostToken)
    {
        var entries = options.Seats ?? [];
        if (entries.Length == 0) return [];
        string? refusal;
        try { refusal = HostTokenRule.Refusal(hostToken()); }
        catch (Exception e) when (e is not OutOfMemoryException) { throw new InvalidDataException("The Rooms host could not read the groups and privileges of its own token, so Seats stay off.", e); }
        if (refusal != null)
            throw new InvalidDataException($"The Rooms host's token {refusal}. With Seats configured the host must run as an ordinary account.");
        if (entries.Length > 2) throw new InvalidDataException("Rooms allows at most two seats.");
        var now = clock.GetUtcNow();
        var families = new List<NativeFamily>();
        var ids = new HashSet<Guid>(Ids.SelectMany(pair => new[] { pair.Agent, pair.Provider }));
        foreach (var entry in entries)
        {
            if (entry is null) throw new InvalidDataException("Invalid Rooms seat record.");
            var family = entry.Family switch {
                "claude" => NativeFamily.Claude, "codex" => NativeFamily.Codex,
                _ => throw new InvalidDataException("Rooms seat family must be claude or codex.")
            };
            if (families.Contains(family)) throw new InvalidDataException($"Rooms allows one seat per family; {entry.Family} appears twice.");
            families.Add(family);
            if (entry.OperatorConsentUtc is not { } consent || consent == default)
                throw new InvalidDataException($"Rooms seat {entry.Family} has no OperatorConsentUtc.");
            if (consent > now) throw new InvalidDataException($"Rooms seat {entry.Family} has an OperatorConsentUtc in the future.");
            if (string.Equals(entry.AccountSid, hostSid, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Rooms seat {entry.Family} uses the Rooms host's own account.");
            if (!ids.Add(entry.AgentId) || !ids.Add(entry.ProviderId))
                throw new InvalidDataException($"Rooms seat {entry.Family} identifiers must differ from each other, from the other seat and from the synthetic participants.");
            SeatRisks.Check(family, entry.AcceptedRisks);
        }
        var activations = new List<SeatActivation>();
        foreach (var entry in entries)
        {
            string directory = install.TrimEnd('\\') + @"\rooms-seat-" + entry.Family;
            var record = enrolment(directory);
            if (record.Family != entry.Family || record.AgentId != entry.AgentId || record.ProviderId != entry.ProviderId ||
                record.ModelId != entry.ModelId || !string.Equals(record.AccountSid, entry.AccountSid, StringComparison.OrdinalIgnoreCase) ||
                record.Executable != entry.Executable ||
                !string.Equals(record.ExecutableSha256, entry.ExecutableSha256, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(record.ScriptSha256, entry.ScriptSha256, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(record.HostSid, hostSid, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(record.Image, image, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Rooms seat {entry.Family} does not match its enrolment record or this host. Re-run Enable-RoomSeats.ps1.");
            var seat = new WindowsSeat(record.NativeFamily, entry.AgentId, entry.ProviderId, entry.ModelId, entry.AccountSid, entry.Executable,
                entry.ExecutableSha256, entry.OperatorConsentUtc!.Value, new SeatLimits(), record.Script, entry.ScriptSha256);
            try
            {
                activations.Add(SeatActivation.Create(seat, entry.AcceptedRisks, new SeatActivationSettings(
                    "PoeRooms-Seat-" + (seat.Family == NativeFamily.Claude ? "Claude" : "Codex"), directory, image!, hostSid), clock));
            }
            catch (ArgumentException e) { throw new InvalidDataException($"Invalid Rooms seat record for {entry.Family}: {e.Message}"); }
        }
        return activations;
    }

    internal static X509Certificate2 FindServerCertificate(X509Certificate2Collection certificates, string pin) =>
        certificates.FirstOrDefault(c => c.HasPrivateKey &&
            c.GetCertHashString(HashAlgorithmName.SHA256).Equals(pin, StringComparison.OrdinalIgnoreCase)) ??
        throw new InvalidDataException($"Rooms server certificate with SHA-256 pin {pin} and a private key was not found in CurrentUser/My.");

    // Amendment 4 point 5: after an unsuccessful stop the host keeps its store until a turn still settling has a durable
    // outcome. The engine cancels a provider call at its turn deadline (at most 720 s); the grace covers its cleanup.
    internal static readonly TimeSpan SettleBound = TimeSpan.FromSeconds(720 + 60);

    // Kestrel stops before the scheduler and waits for its connections. One still open after this is dropped, so that a slow
    // or silent client leaves the rest of the shutdown budget to the scheduler.
    internal static readonly TimeSpan DrainLimit = TimeSpan.FromSeconds(5);

    // This owner is the only caller of StopAsync. A pump that completes before we stop it,
    // including one whose exception triggered StopApplication, is an unsuccessful service run.
    internal static async Task<int> RunMonitoredAsync(IHost host, BackgroundService pump, TimeSpan? settleBound = null)
    {
        var shutdown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopping = host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
        using var registration = stopping.Register(() => shutdown.TrySetResult());
        var maintenance = host.Services.GetService<ProjectMemoryRetention>()?.Completion;
        // A stop can arrive while the host is still starting. It cancels the startup, and with it a scheduler that has already
        // started. That is a requested stop: what has started is stopped below as usual.
        try { await host.StartAsync(); }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            // The .NET host logs the cancelled startup as an error of its own.
            Console.WriteLine("The Rooms host was stopped while it was starting. The error \"Hosting failed to start\" belongs to that stop.");
        }
        bool stoppedWhileStarting = stopping.IsCancellationRequested;
        bool unexpectedMaintenanceStop;
        int exitCode = 0;
        try
        {
            var execution = pump.ExecuteTask ?? (stoppedWhileStarting ? shutdown.Task
                : throw new InvalidOperationException("Rooms scheduler did not start."));
            if (maintenance == null) await Task.WhenAny(execution, shutdown.Task);
            else await Task.WhenAny(execution, maintenance, shutdown.Task);
            unexpectedMaintenanceStop = maintenance?.IsCompleted == true;
            if (execution.IsCompleted && (execution.IsFaulted || !stoppedWhileStarting))
            {
                Console.Error.WriteLine("Rooms scheduler ended unexpectedly.");
                exitCode = 1;
            }
        }
        finally
        {
            try
            {
                await host.StopAsync();
                if (pump is RoomsPump { StopRan: false } missed)
                {
                    using var budget = new CancellationTokenSource(host.Services.GetRequiredService<IOptions<HostOptions>>().Value.ShutdownTimeout);
                    await missed.StopAsync(budget.Token);
                }
            }
            catch when (pump is RoomsPump rooms)
            {
                // The stop already failed and was logged at the deadline. The caller disposes the host, and with it the
                // store, as soon as this returns: wait first until the provider's eventual result, its usage and any pause
                // that belongs to it are recorded, also when the database refuses them for a while. Startup recovery handles
                // a turn that outlasts the bound.
                using var bound = new CancellationTokenSource(settleBound ?? SettleBound);
                if (!await rooms.FinishSettlingAsync(bound.Token))
                    Console.Error.WriteLine("Rooms scheduler did not settle its turn before exit.");
                throw;
            }
        }
        // A stop may spend time settling a Rooms claim. Observe any concurrent memory failure through release.
        if (unexpectedMaintenanceStop || maintenance?.IsFaulted == true)
        {
            _ = maintenance?.Exception;
            Console.Error.WriteLine("Project memory maintenance ended unexpectedly. Verify the independent witness before restarting Rooms.");
            return 1;
        }
        return exitCode;
    }

    static int Disabled()
    {
        Console.WriteLine("Rooms pilot disabled.");
        return 0;
    }

    // standIn: the offline checks answer for the seats themselves.
    static void ValidateFeatures(Options options, bool standIn = false)
    {
        if (options.ConfigVersion is not (1 or 2))
            throw new InvalidDataException("Unsupported Rooms ConfigVersion. This host supports 1 and 2.");
        if (options.Features is null) return;
        if (options.ConfigVersion == 1)
            throw new InvalidDataException("Rooms Features requires ConfigVersion 2.");
        if (options.Features.ProjectMemory && options.Seats is { Length: > 0 })
            throw new InvalidDataException("Project memory maintenance requires a configuration without live seats.");
        // A chat reply becomes room content. It reaches no real provider until that is reviewed separately.
        if (options.Features.Channels && options.Seats is { Length: > 0 })
            throw new InvalidDataException("Rooms chat channels require a configuration without live seats.");
        if (options.Features.SyntheticRoom && options.Seats is { Length: > 0 })
            throw new InvalidDataException("The synthetic room requires a configuration without live seats.");
        if (options.Features.AlphaRoom && options.Seats is { Length: > 0 } seats &&
            (seats.Length != 2 || !seats.Any(s => s?.Family == "claude") || !seats.Any(s => s?.Family == "codex") ||
                string.Equals(seats[0].AccountSid, seats[1].AccountSid, StringComparison.OrdinalIgnoreCase) ||
                seats.Any(s => AlphaRooms.IsFixtureId(s.AgentId) || AlphaRooms.IsFixtureId(s.ProviderId))))
            throw new InvalidDataException("Alpha native Rooms requires a Claude and a Codex seat with distinct local accounts and native identifiers.");
        var supported = options.Features.ProjectMemory
            ? new FeatureOptions(ProjectMemory: true)
            : options.Features.AlphaRoom ? new FeatureOptions(AlphaRoom: true)
                : options.Features.Channels ? new FeatureOptions(Channels: true)
                : new FeatureOptions(SyntheticRoom: options.Features.SyntheticRoom,
                    Artifacts: options.Features.SyntheticRoom && options.Features.Artifacts,
                    // The owner has not approved room tools for a live seat, so a host with seats refuses the switch.
                    Tools: options.Features.Tools && (options.Features.SyntheticRoom || options.Seats is { Length: > 0 } && SeatTools.Allowed(standIn)),
                    LiveSessions: options.Features.SyntheticRoom && options.Features.LiveSessions,
                    SavedSessions: options.Features.SyntheticRoom && options.Features.SavedSessions,
                    Connectors: options.Features.SyntheticRoom && options.Features.Connectors,
                    Engineering: options.Features.SyntheticRoom && options.Features.Engineering,
                    PersonalMemory: options.Features.SyntheticRoom && options.Features.PersonalMemory);
        if (options.Features != supported)
            throw new InvalidDataException(options.Features.AlphaRoom
                ? "Unsupported Rooms feature combination. AlphaRoom must be enabled alone."
                : "Unsupported Rooms feature combination. Enable SyntheticRoom with optional Artifacts, Tools, LiveSessions, SavedSessions, Connectors, Engineering and PersonalMemory, or Channels or project memory maintenance alone.");
    }

    static void Validate(Options options, bool standIn = false)
    {
        ValidateFeatures(options, standIn);
        static bool Pin(string? value) => value is not null && Regex.IsMatch(value, @"\A[0-9a-fA-F]{64}\z");
        if (!options.Enabled || options.Port is < 1024 or > 65535 || !Pin(options.ServerCertificate) ||
            !Pin(options.OperatorCertificate) || string.Equals(options.ServerCertificate, options.OperatorCertificate, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Rooms requires a loopback port and two distinct SHA-256 certificate pins.");
    }

    // host names the Rooms host account when an administrator checks the host's files.
    internal static void CheckPrivate(FileSystemInfo item, string? host = null)
    {
        for (var dir = item as DirectoryInfo ?? ((FileInfo)item).Directory; dir != null; dir = dir.Parent)
            if ((dir.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new UnauthorizedAccessException("Linked Rooms configuration directory.");
        if ((item.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw new UnauthorizedAccessException("Linked Rooms configuration.");
        if (OperatingSystem.IsWindows()) CheckWindowsAcl(item, host);
        else if ((File.GetUnixFileMode(item.FullName) & (UnixFileMode)0x3f) != 0)
            throw new UnauthorizedAccessException("Shared Rooms configuration.");
    }

    [SupportedOSPlatform("windows")]
    static void CheckWindowsAcl(FileSystemInfo entry, string? host)
    {
        FileSystemSecurity acl = entry is DirectoryInfo dir ? dir.GetAccessControl() : ((FileInfo)entry).GetAccessControl();
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new UnauthorizedAccessException("Missing Rooms account SID.");
        bool Trusted(SecurityIdentifier sid) => sid.Equals(user) || sid.IsWellKnown(WellKnownSidType.LocalSystemSid) ||
            sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) || sid.Value == host;
        if ((entry is DirectoryInfo && !acl.AreAccessRulesProtected) ||
            new RawSecurityDescriptor(acl.GetSecurityDescriptorBinaryForm(), 0).DiscretionaryAcl is null ||
            acl.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner || !Trusted(owner) ||
            acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
                .Any(rule => rule.AccessControlType == AccessControlType.Allow && !Trusted((SecurityIdentifier)rule.IdentityReference)))
            throw new UnauthorizedAccessException("Rooms configuration requires a private owner and DACL.");
    }

    private static readonly Lazy<bool> WindowsSqlite = new(() => {
        NativeLibrary.SetDllImportResolver(typeof(SQLitePCL.SQLite3Provider_winsqlite3).Assembly,
            (name, assembly, _) => name == "winsqlite3" ? NativeLibrary.Load("winsqlite3.dll", assembly, DllImportSearchPath.System32) : IntPtr.Zero);
        SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_winsqlite3());
        SQLitePCL.raw.FreezeProvider();
        return true;
    });

    internal static void SelectHostSqlite()
    {
        if (OperatingSystem.IsWindows()) _ = WindowsSqlite.Value;
    }

    internal static Version CheckSqliteVersion(string? value, bool personalMemory = false)
    {
        if (!Version.TryParse(value, out var version) || version < new Version(3, 37, 0))
            throw new InvalidDataException("Rooms requires SQLite 3.37.0 or later for STRICT tables.");
        if (personalMemory && version < new Version(3, 42, 0))
            throw new InvalidDataException("Personal memory requires SQLite 3.42.0 or later, which can wipe deleted words from its search index.");
        return version;
    }

    static SqliteRoomStore OpenRoomStore(string path)
    {
        if (!Path.IsPathFullyQualified(path)) throw new ArgumentException("An absolute Rooms directory is required");
        CreatePrivateDirectory(new DirectoryInfo(path));
        return new SqliteRoomStore(path);
    }

    // Only create the final child of an existing protected directory. Existing store
    // directories keep their ACLs and pass the store's usual ownership and link checks.
    internal static void CreatePrivateDirectory(DirectoryInfo dir)
    {
        if (dir.Exists) return;
        var parent = dir.Parent;
        if (parent == null || !parent.Exists || dir.LinkTarget != null)
            throw new UnauthorizedAccessException("Rooms data requires an existing private parent.");
        if (File.Exists(dir.FullName)) throw new UnauthorizedAccessException("Rooms data requires a directory.");
        CheckPrivate(parent);
        if (OperatingSystem.IsWindows())
        {
            using var identity = WindowsIdentity.GetCurrent();
            var owner = identity.User ?? throw new UnauthorizedAccessException("Missing Rooms account SID.");
            var acl = new DirectorySecurity();
            acl.SetAccessRuleProtection(true, false);
            acl.AddAccessRule(new FileSystemAccessRule(owner, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            dir.Create(acl);
        }
        else Directory.CreateDirectory(dir.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    static string Installation(string data) => Path.GetDirectoryName(Path.GetFullPath(data)) ??
        throw new InvalidDataException("Missing Rooms installation.");

    internal static async Task<WebApplication> BuildAsync(Options options, X509Certificate2 server, string data,
        IReadOnlyList<SeatActivation>? seats = null, SyntheticWorkspaceHooks? syntheticHooks = null,
        CancellationToken syntheticCancellation = default, ProjectMemoryOperations? memoryOperations = null,
        IServer? listenerOverride = null, AlphaHostHooks? alphaHooks = null, ChannelHooks? channelHooks = null, PilotSeatHooks? seatHooks = null)
    {
        Validate(options, seatHooks?.StandIn is not null);
        seats ??= [];
        if ((options.Seats?.Length ?? 0) != seats.Count) throw new InvalidDataException("Rooms seats were configured but not activated.");
        bool alphaEnabled = options.Features?.AlphaRoom == true, personalMemory = options.Features?.PersonalMemory == true;
        if (!server.HasPrivateKey || !server.MatchesHostname("127.0.0.1", allowWildcards: false, allowCommonName: false) ||
            !server.Extensions.OfType<X509EnhancedKeyUsageExtension>().Any(ext => ext.EnhancedKeyUsages.Cast<Oid>().Any(oid => oid.Value == "1.3.6.1.5.5.7.3.1")) ||
            server.NotBefore.ToUniversalTime() > DateTime.UtcNow ||
            server.NotAfter.ToUniversalTime() <= DateTime.UtcNow ||
            !server.GetCertHashString(HashAlgorithmName.SHA256).Equals(options.ServerCertificate, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Rooms requires a valid pinned server-auth certificate for 127.0.0.1.");
        var alphaNative = alphaEnabled
            ? AlphaNativeSeat.Compose(seats, data, alphaHooks?.Clock ?? TimeProvider.System, alphaHooks?.NativeFixture)
            : [];
        // A damaged or exposed channel file stops the host before it opens a store or listener.
        if (options.Features?.Channels == true) _ = ChannelFiles.ForHost(Installation(data)).Load();
        SelectHostSqlite();
        // Read the version from the same provider as the store, before schema initialization.
        using (var probe = new SqliteConnection("Data Source=:memory:;Pooling=False"))
        {
            probe.Open();
            using var command = probe.CreateCommand();
            command.CommandText = "SELECT sqlite_version()";
            Console.WriteLine($"Rooms SQLite version {CheckSqliteVersion(command.ExecuteScalar() as string, personalMemory)}");
        }
        var origin = new Uri($"https://127.0.0.1:{options.Port}/");
        var actor = new Caller(new Guid(Convert.FromHexString(options.OperatorCertificate).AsSpan(0, 16)));
        var prompt = new RoomPrompt(SecretScan.Matches);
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
            k.Listen(IPAddress.Loopback, options.Port, listener => {
                listener.Use(next => async connection => {
                    using var drop = drained.Token.Register(connection.Abort);
                    await next(connection);
                });
                listener.UseHttps(new HttpsConnectionAdapterOptions {
                    ServerCertificate = server, ClientCertificateMode = ClientCertificateMode.RequireCertificate,
                    SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    ClientCertificateValidation = (peer, _, _) => OperatorConsole.Authorized(peer, options.OperatorCertificate)
                });
            });
        });
        if (listenerOverride is not null) builder.Services.AddSingleton(listenerOverride);
        builder.Services.AddSingleton<IRoomStore>(_ => OpenRoomStore(data));
        // With one legacy seat the second participant is the first synthetic one (decision 21).
        // The read-only v1 routes in Alpha use the existing fixture registrations.
        var legacySeats = alphaEnabled ? [] : seats;
        var synthetic = Ids.Take(2 - legacySeats.Count).ToArray();
        // Validate accepts Tools beside seats only once they are approved for them.
        bool seatTools = options.Features?.Tools == true && legacySeats.Count > 0;
        builder.Services.AddSingleton<IRoomPolicy>(new PilotPolicy(actor,
            legacySeats.Select(a => (a.Seat.AgentId, a.Seat.ProviderId, "native." + SeatRisks.Name(a.Seat.Family))), synthetic, seatTools));
        builder.Services.AddSingleton<Func<Caller, bool>>(c => c == actor);
        builder.Services.AddSingleton<Func<string, bool>>(prompt.ContainsCredential);
        builder.Services.AddSingleton(actor);
        var registrations = new List<(AgentRegistration, IProviderAdapter)>();
        PilotRoomTools? roomTools = null;
        if (seatTools) builder.Services.AddSingleton(_ => roomTools ?? throw new InvalidOperationException("The room tools did not start."));
        foreach (var activation in legacySeats)
        {
            var seat = activation.Seat;
            var registration = new AgentRegistration(seat.AgentId, seat.ProviderId, seat.ModelId,
                [Capability.StructuredResponse], "native." + SeatRisks.Name(seat.Family), true, Entitlement.Permitted);
            IProviderAdapter adapter = seatTools
                ? WindowsTurnLauncher.CreateActivatedAdapter(activation, registration with { Capabilities = [.. registration.Capabilities, Capability.ReadOnlyTools] },
                    (turn, run, ct) => roomTools!.Open(turn, run, ct), standIn: seatHooks?.StandIn is { } standIn ? (turn, tools, ct) => standIn(seat, turn, tools, ct) : null)
                : WindowsTurnLauncher.CreateActivatedAdapter(activation, registration);
            adapter = seatHooks?.Decorate?.Invoke(adapter) ?? adapter;
            registrations.Add((await adapter.DiscoverAsync(default), adapter));
        }
        foreach (var (agent, provider) in synthetic)
        {
            var adapter = NativeAdapter.CreateSynthetic(agent, provider);
            registrations.Add((await adapter.DiscoverAsync(default), adapter));
        }
        builder.Services.AddSingleton<RoomService>(sp => ActivatorUtilities.CreateInstance<RoomService>(sp, registrations, PolicyVersion));
        // Opened only by the features that ask policy anything. The two-seat pilot does not.
        builder.Services.AddSingleton(_ =>
        {
            CreatePrivateDirectory(new DirectoryInfo(data));
            return HostPolicy.OpenLog(data);
        });
        if (alphaEnabled)
        {
            builder.Services.AddSingleton(sp => new AlphaRooms(actor, origin, data,
                (SqliteRoomStore)sp.GetRequiredService<IRoomStore>(), sp.GetRequiredService<SqlitePolicyDecisionLog>(), alphaHooks, alphaNative));
            builder.Services.AddSingleton<AlphaRoomsPump>();
            builder.Services.AddHostedService(sp => sp.GetRequiredService<AlphaRoomsPump>());
        }
        else
        {
            builder.Services.AddSingleton<PilotPump>();
            builder.Services.AddHostedService(sp => sp.GetRequiredService<PilotPump>());
        }
        if (options.Features?.Channels == true)
        {
            // Registered after the scheduler, so on a stop no command is accepted while rooms are being paused.
            builder.Services.AddSingleton(sp => new RoomsChannels(ChannelFiles.ForHost(Installation(data)), sp.GetRequiredService<RoomService>(), actor,
                sp.GetRequiredService<ILogger<RoomsChannels>>(), channelHooks));
            builder.Services.AddHostedService(sp => sp.GetRequiredService<RoomsChannels>());
        }
        if (options.Features?.ProjectMemory == true)
        {
            builder.Services.AddSingleton(sp => new ProjectMemoryRetention(memoryOperations ?? ProjectMemoryOperations.AzureVm,
                sp.GetRequiredService<ILogger<ProjectMemoryRetention>>(), TimeProvider.System));
            builder.Services.AddHostedService(sp => sp.GetRequiredService<ProjectMemoryRetention>());
        }
        if (personalMemory)
        {
            builder.Services.AddSingleton(sp => new RoomsMemory(Installation(data), sp.GetRequiredService<ILogger<RoomsMemory>>(),
                syntheticHooks?.Clock ?? TimeProvider.System, sp.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping));
            builder.Services.AddHostedService(sp => sp.GetRequiredService<RoomsMemory>());
        }
        SyntheticWorkspace? workspace = null;
        if (options.Features?.SyntheticRoom == true)
            builder.Services.AddSingleton<IWorkspaceProvider>(_ => workspace ?? throw new InvalidOperationException("Synthetic workspace did not start."));
        var app = builder.Build();
        try
        {
            if (options.Features is { SyntheticRoom: true } syntheticFeatures)
            {
                // The Rooms store creates and checks the data folder.
                string OpenDataDirectory()
                {
                    _ = app.Services.GetRequiredService<IRoomStore>();
                    return data;
                }
                workspace = await SyntheticWorkspace.StartAsync(actor, origin, app.Services.GetRequiredService<SqlitePolicyDecisionLog>(),
                    syntheticCancellation, syntheticHooks,
                    openToolDirectory: syntheticFeatures.Tools ? OpenDataDirectory : null,
                    liveDirectory: syntheticFeatures.LiveSessions ? data : null,
                    openSessionDirectory: syntheticFeatures.SavedSessions ? OpenDataDirectory : null,
                    connectors: syntheticFeatures.Connectors, engineering: syntheticFeatures.Engineering, personalMemory: personalMemory);
                // Resolve the factory registration now so the application owns disposal even before serving any request.
                _ = app.Services.GetRequiredService<IWorkspaceProvider>();
            }
            if (app.Services.GetService<ProjectMemoryRetention>() is { } retention)
            {
                await retention.ReopenAsync(Installation(data), CancellationToken.None);
            }
            // Open the channel routes now, so the application owns their disposal even before it starts.
            if (options.Features?.Channels == true) _ = app.Services.GetRequiredService<RoomsChannels>();
            var engine = app.Services.GetRequiredService<RoomService>();
            if (seatTools)
            {
                roomTools = await PilotRoomTools.StartAsync(data, actor, legacySeats, (SqliteRoomStore)app.Services.GetRequiredService<IRoomStore>(), engine);
                // Resolved now, after the store, so that the application closes the tools first.
                _ = app.Services.GetRequiredService<PilotRoomTools>();
            }
            ValueTask<Caller?> Authenticate(Microsoft.AspNetCore.Http.HttpContext ctx) =>
                ValueTask.FromResult(OperatorConsole.Authorized(ctx.Connection.ClientCertificate, options.OperatorCertificate) ? actor : null);
            if (app.Services.GetService<AlphaRooms>() is { } alpha)
            {
                await alpha.InitializeAsync(CancellationToken.None);
                app.MapRooms(origin, new AlphaLegacyRooms(engine), Authenticate);
                app.MapWorkspace(origin, alpha, Authenticate);
                app.MapAlphaRooms(origin, alpha, Authenticate);
            }
            else app.MapRooms(origin, engine, Authenticate, memory: personalMemory);
            // Opened only now, after the synthetic room's last turn.
            if (personalMemory)
                app.MapMemoryFeature(origin, app.Services.GetRequiredService<RoomsMemory>().Service, Authenticate, new(Enabled: true));
            if (workspace is not null)
            {
                syntheticCancellation.ThrowIfCancellationRequested();
                // Publication completes before RunMonitoredAsync can start the listener.
                if (options.Features!.Artifacts) workspace.PublishReport(data, app.Services.GetRequiredService<ILogger<SyntheticReport>>());
                syntheticCancellation.ThrowIfCancellationRequested();
                app.MapWorkspace(origin, workspace, Authenticate);
                if (workspace.Live is { } live) app.MapSyntheticLive(origin, live, Authenticate);
                Console.WriteLine(workspace.ReadSynthesis(actor));
                if (workspace.Engineering is { } plan) Console.WriteLine(plan.Describe(actor));
            }
            return app;
        }
        catch { await app.DisposeAsync(); throw; }
    }

    // A seat's own agent and provider may use only native.<family>; the synthetic identifiers in
    // use may use only fixture.synthetic. Both need a non-sensitive Roundtable and StructuredResponse only.
    // With seatTools a seat may also have the read-only room tools, if its agent offers them.
    internal sealed class PilotPolicy(Caller actor, IEnumerable<(Guid Agent, Guid Provider, string Profile)> seats,
        IEnumerable<(Guid Agent, Guid Provider)> synthetic, bool seatTools = false) : IRoomPolicy
    {
        public PilotPolicy(Caller actor) : this(actor, [], Ids) { }
        readonly (Guid Agent, Guid Provider, string Profile)[] permitted =
            [.. seats, .. synthetic.Select(pair => (pair.Agent, pair.Provider, "fixture.synthetic"))];

        public Task<PolicyDecision> AuthorizeTurnAsync(Caller caller, Room room, AgentRegistration agent, TurnRequest request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            bool Allowed(Capability c) => c == Capability.StructuredResponse || c == Capability.ReadOnlyTools && seatTools &&
                agent.ExecutionProfile != "fixture.synthetic" && agent.Capabilities.Contains(c);
            bool permitted = caller == actor && room.PolicyVersion == PolicyVersion && room.Mode == RoomMode.Roundtable &&
                room.Classification == Classification.NonSensitive && room.RoomId == request.RoomId && agent.AgentId == request.AgentId &&
                this.permitted.Contains((agent.AgentId, agent.ProviderId, agent.ExecutionProfile)) && room.AllowedProviderIds.Contains(agent.ProviderId) &&
                (agent.ExecutionProfile == "fixture.synthetic" || agent.Capabilities.All(Allowed)) &&
                agent.Enabled && agent.PolicyStatus == Entitlement.Permitted &&
                request.AllowedCapabilities.All(Allowed);
            return Task.FromResult(permitted ? PolicyDecision.Permitted : PolicyDecision.Denied);
        }
        public Task<PolicyDecision> AuthorizeToolAsync(Caller caller, ToolRequest request, CancellationToken ct) =>
            Task.FromResult(PolicyDecision.Denied);
    }

    // sqlite is given only when store is a wrapper around it.
    internal sealed class PilotPump(IRoomStore store, RoomService engine, Caller actor, ILogger<PilotPump> logger, SqliteRoomStore? sqlite = null) : RoomsPump(logger)
    {
        readonly SqliteRoomStore turns = sqlite ?? (SqliteRoomStore)store;
        bool recovered;

        public override async Task StartAsync(CancellationToken ct)
        {
            await RecoverAsync(ct);
            await base.StartAsync(ct);
        }

        // Once per host, before the first dispatch: later, it would settle this host's own turns as Unknown.
        async Task RecoverAsync(CancellationToken ct)
        {
            if (recovered) return;
            await store.RecoverIncompleteAsync(ct);
            recovered = true;
        }

        protected override Task SettlePendingAsync(CancellationToken ct) => engine.SettlePendingAsync(actor, ct);

        // The host's downtime uses none of a paused room's budget. Written with no cancellation, so that a pause already in
        // progress at the deadline still lands. One refused room does not keep the others from being paused.
        protected override async Task PauseRunningRoomsAsync(CancellationToken budget)
        {
            Exception? refused = null;
            async Task Try(Func<Task> write)
            {
                // A refusal that can pass is worth another attempt, whatever else was refused.
                try { await write(); }
                catch (Exception e) when (e is not OutOfMemoryException) { if (refused is null || Final(refused)) refused = e; }
            }
            // A stop during startup can cancel the recovery, so it is made up for here.
            await Try(async () => { await SettlePendingAsync(CancellationToken.None); await RecoverAsync(CancellationToken.None); });
            Guid? after = null;
            while (true)
            {
                var page = await store.ListAsync(after, RoomApi.MaxPageSize, CancellationToken.None);
                foreach (var room in page.Items.Where(r => r.State == RoomState.Running))
                    await Try(() => engine.PauseForHostStopAsync(actor, room.RoomId, CancellationToken.None));
                if (page.Items.Length < RoomApi.MaxPageSize) break;
                after = page.Items[^1].RoomId;
            }
            // A claim that nobody runs is left to the next startup recovery, whatever its room's state. The engine does not pause
            // a Running room that has one.
            await Try(async () => { if (await turns.HasOpenTurnAsync(CancellationToken.None)) throw new ContractException(ErrorCode.InvalidState); });
            if (refused is not null) ExceptionDispatchInfo.Throw(refused);
        }

        protected override async Task ExecuteAsync(CancellationToken ct)
        {
            int failures = 0;
            while (!ct.IsCancellationRequested)
            {
                int delaySeconds = 1;
                try
                {
                    await StepRunningRoomsAsync(ct);
                    failures = 0;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception e)
                {
                    // Preserve the engine's pending settlement. A retry steps the same coordinator.
                    // Keep prompts, raw store/provider diagnostics and private paths out of the log.
                    failures = Math.Min(failures + 1, 5);
                    delaySeconds = 1 << (failures - 1);
                    Logger.LogWarning(new EventId(5101, "RoomsPumpRetry"),
                        "Rooms scheduler pass failed ({Reason}). Retrying in {DelaySeconds}s.",
                        e is ContractException contract ? contract.Code.ToString() : "Unexpected", delaySeconds);
                }
                await Task.Delay(TimeSpan.FromSeconds(delaySeconds), ct);
            }
        }

        async Task StepRunningRoomsAsync(CancellationToken ct)
        {
            Guid? after = null;
            while (true)
            {
                var page = await store.ListAsync(after, RoomApi.MaxPageSize, ct);
                foreach (var room in page.Items.Where(r => r.State == RoomState.Running))
                    while (await engine.StepAsync(actor, room.RoomId, ct)) ct.ThrowIfCancellationRequested();
                if (page.Items.Length < RoomApi.MaxPageSize) return;
                after = page.Items[^1].RoomId;
            }
        }
    }
}
