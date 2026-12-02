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
