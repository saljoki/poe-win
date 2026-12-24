using System.Text.Json;
using PoeWin;

if (OperatingSystem.IsWindows() && args is ["--native-schedule-report"])
{
    string state=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"PoeWin","state");
    Console.WriteLine(JsonSerializer.Serialize(TaskSchedule.Read(state) ?? throw new IOException("Task Scheduler is unavailable")));
    return;
}
if (OperatingSystem.IsWindows() && args.FirstOrDefault()=="--strict-mcp-config")
{
    // Fixed stage codes keep account/profile details and exceptions out of the task log.
    Environment.ExitCode = Console.IsInputRedirected ? 61 : Console.IsOutputRedirected ? 62 :
        !args.Contains("server:whatsapp") ? 63 : 0;
    if (Environment.ExitCode != 0) return;
    try { File.ReadAllBytes(Path.Combine(Environment.CurrentDirectory,"..","state","worker.dpapi")); Environment.ExitCode=64; return; }
    catch (UnauthorizedAccessException) { }
    catch (IOException) { Environment.ExitCode=65; return; }
    // The foreground supervisor must replace a clean exit. Keep the second
    // instance alive so the native drill can observe its status and then stop it.
    bool first;
    try
    {
        using var status = new FileStream("status.json",FileMode.Open,FileAccess.ReadWrite,FileShare.ReadWrite);
        using var reader = new StreamReader(status,leaveOpen:true);
        string previous=reader.ReadToEnd();
        first=previous=="{}";
        if (!first && previous!="offline first chat exited") { Environment.ExitCode=68; return; }
        status.Position=0;
        status.SetLength(0);
        status.Write(first?"offline first chat exited"u8:"offline second chat is running"u8);
    }
    catch (UnauthorizedAccessException) { Environment.ExitCode=66; return; }
    catch (IOException) { Environment.ExitCode=67; return; }
    if (!first) Thread.Sleep(Timeout.Infinite);
    return;
}
if (args is ["--native-worker-profile"] && OperatingSystem.IsWindows()) { WorkerProfileChecks.NativeLifecycle(); return; }
if (args is ["--lease", var leaseDir]) { WhatsApp.Lease(leaseDir); return; }
if (args is ["--native-antigravity-roles"] && OperatingSystem.IsWindows()) { await OvernightChecks.NativeAntigravityRoles(); return; }
if (args is ["--native-codex-policy"] && OperatingSystem.IsWindows()) { await OvernightChecks.NativeCodexPolicyRefusal(); return; }
if (args is ["--native-overnight"] && OperatingSystem.IsWindows()) { OvernightChecks.NativeScheduledDrill(); return; }
if (args is ["--native-setup"] && OperatingSystem.IsWindows())
{
    OvernightChecks.DeniedCredential();
    string temp = Path.GetFullPath(Path.GetTempPath());
    if (temp.StartsWith(Path.GetFullPath(Environment.CurrentDirectory), StringComparison.OrdinalIgnoreCase) || !temp.Contains("PoeWin-scratch-"))
        throw new Exception("Setup TEMP is not redirected to the scratch tree");
    File.WriteAllText("setup-ran","ok"); return;
}
if (args is ["--native-test"] && OperatingSystem.IsWindows())
{
    if (!File.Exists("setup-ran")) throw new Exception("Setup did not run in the test snapshot");
    OvernightChecks.DeniedCredential();
    if (File.ReadAllText(Path.Combine("src","result.txt"))!="new") throw new Exception("Wrong materialized test snapshot");
    File.WriteAllText("test-workspace-write","ok"); return;
}
if (NativeLiveStub.Run(args)) return;
if (AntigravityChecks.Stub(args) || OvernightChecks.CliStub(args)) return;
var dir = Directory.CreateTempSubdirectory().FullName;
try
{
    AtomicFileChecks.Run(dir, Check);
    GitHubResponseChecks.Run(Check);
    WorkerProfileChecks.Run(dir, Check);
    if (OperatingSystem.IsWindows())
    {
        DiagnosticPipeChecks.Run(Check);
        var abandoned = new TestOutput();
        var unpassed = abandoned.Writer;
        abandoned.Dispose();
        Check(unpassed.IsClosed, "an aborted worker launch closes its inheritable pipe handle");
    }
    RunLogChecks.Run();
    ScorecardChecks.Run(Check);
    ScorecardChecks.MergeReceipts(dir, Check);
    WhatsAppChecks.Run(Check);
    LiveChecks.Run(dir);
    DailyTriageChecks.Run(dir,Check);
    var store = new RunStore(dir);
    using (store.Lock())
    {
        try { using var second = store.Lock(); throw new Exception("Concurrent supervisor acquired the lock"); }
        catch (IOException) { }
    }
    string ledger = Path.Combine(dir, "ledger.jsonl");
    File.WriteAllText(ledger, "{torn");
    var run = store.Begin();
    store.Finish(run, "ok", "<fixture passed>");
    var lines = File.ReadAllLines(ledger);
    Check(lines.Length == 2 && lines[0] == "{torn", "torn row isolated");
    using var record = JsonDocument.Parse(lines[1]);
    Check(record.RootElement.GetProperty("id").GetString() == run.Id &&
        record.RootElement.GetProperty("tests").GetString() == "pass", "compatible ledger row");
    Check(File.ReadAllText(store.Dashboard).Contains("&lt;fixture passed&gt;"), "dashboard escapes ledger text");

    var interrupted = store.Begin();
    store.Recover();
    Check(File.ReadAllLines(ledger).Last().Contains("Supervisor interrupted"), "interrupted run recorded");
    using (var tail = File.OpenWrite(ledger)) tail.SetLength(tail.Length - 1);
    var replay = interrupted with { Ended = DateTimeOffset.UtcNow, Status = "fail", Summary = "interrupted" };
    File.WriteAllText(Path.Combine(dir, "current.json"), JsonSerializer.Serialize(replay,
        new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower }));
    store.Recover();
    Check(File.ReadAllLines(ledger).Length == 3 && store.Current() == null, "journal replay deduplicates by run ID");

    Check(File.ReadAllBytes(ledger)[^1] == (byte)'\n', "replay durably terminates complete JSON");

    var finalized = store.Begin() with { Ended = DateTimeOffset.UtcNow, Status = "ok", Summary = "finished before crash" };
    File.WriteAllText(Path.Combine(dir, "current.json"), JsonSerializer.Serialize(finalized,
        new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower }));
    store.Recover();
    Check(File.ReadAllLines(ledger).Last().Contains("finished before crash"), "preserve durable outcome before append");
    var queue = new QueueStore(dir);
    var reports = new OperatorReports(dir);
    var hard=Path.Combine(dir,"hard-pause");
    File.WriteAllText(hard,"Inspect the overnight worker\r\n");
    Check(reports.PauseDetails()==(true,"Inspect the overnight worker"),"administrator pause exports its separate reason");
    File.WriteAllText(hard,new string('x',201));
    Check(reports.PauseDetails()==(true,"Administrator pause: reason unavailable"),"long marker leaves dashboard paused");
    File.WriteAllText(hard,new string('x',200)+"\r\nextra");
    Check(reports.PauseDetails()==(true,"Administrator pause: reason unavailable"),"extra line after the maximum-length reason is withheld");
    File.WriteAllText(hard,new string('x',200)+"\r\n");
    Check(reports.PauseDetails().Reason==new string('x',200),"one terminator fits after a 200-character pause reason");
    File.Delete(hard);
    Directory.CreateDirectory(hard);
    Check(reports.PauseDetails().Paused && reports.PauseDetails().Reason!=null,"unreadable hard pause fails closed");
    Directory.Delete(hard);
    Check(reports.PauseDetails()==(false,null),"removed hard pause clears its reason");
    var local=new DateTime(2026,12,2,8,15,0);
    Check(TaskSchedule.Time(DateTime.FromOADate(0))==null && TaskSchedule.Time(local)==local.ToUniversalTime(),
        "scheduler times convert local to UTC and omit never-run dates");
    const string sha = "0123456789abcdef0123456789abcdef01234567";
    const string build = "build-fixture-20261122-0100-1abc";
    QueueEntry Do(params string[] action) => queue.Apply("saljoki/fixture", "specs/pilot.md", action);
    Do("ready", sha);
    File.WriteAllText(Path.Combine(dir, "PAUSE"), "");
    Refuses(() => Do("claim", build), "paused queue blocks new builds");
    reports.Health(new FakeNet(), null, (true, 90));
    using (var health = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir,"health.json"))))
        Check(health.RootElement.GetProperty("paused").GetBoolean(), "health still runs while paused");
    File.Delete(Path.Combine(dir, "PAUSE"));
    Do("claim", build);
    Check(Do("recover", build).State == "ready", "interruption before publish restores queue");
    Do("claim", build);
    Check(Do("failed", build).Attempts == 1, "failed build counts an attempt");
    Do("claim", build);
    Do("tested", build, "poe/pilot", sha);
    Refuses(() => Do("recover", build), "pending external publication survives retry");
    reports.Triage();
    Check(File.ReadAllText(Path.Combine(dir,"triage.txt")).Contains("Reconcile"), "triage identifies pending publication");
    var queuePath = Path.Combine(dir, "queue.json");
    File.WriteAllText(queuePath, File.ReadAllText(queuePath).Replace("fixture:specs/", "Fixture:specs/").Replace("\"repo\":\"fixture\"", "\"repo\":\"Fixture\""));
    Check(queue.Apply("SALJOKI/FIXTURE", "specs/pilot.md", "ready", sha).PublishIntent?.Head == sha &&
        queue.Read().Count == 1, "case aliases preserve pending publication");
    Refuses(() => Do("published", build, "poe/other", sha, "12"), "publication checks observed branch");
    var reloaded = new QueueStore(dir);
    Check(reloaded.Read().Single().Value.PublishIntent?.Head == sha, "publish intent survives restart");
    Do("published", build, "poe/pilot", sha, "12");
    Check(Do("published", build, "poe/pilot", sha, "12").State == "review", "publication receipt replays once");
    Check(queue.Read().Single().Value.Attempts == 0, "a build that reaches review resets failed attempts");
    Refuses(() => Do("published", build, "poe/other", sha, "12"), "receipt replay checks branch");
    Refuses(() => Do("verdict", new string('0', 40), "approve"), "stale independent review refused");
    Do("verdict", sha, "changes");
    Check(Do("hold").PrevState == "revise" && Do("resume").State == "revise", "operator hold restores revision state");
    Do("claim", build);
    Do("tested", build, "poe/pilot", sha);
    Do("published", build, "poe/pilot", sha, "12");
    Check(Do("verdict", sha, "approve").State == "awaiting_human" && Do("merged").State == "done", "review through operator merge");
    Do("ready", new string('1', 40));
    for (int n = 1; n <= QueueStore.MaxAttempts; n++) { Do("claim", build); Do("failed", build); }
    Check(queue.Read().Single().Value.State == "failed", "failed builds stop at attempt limit");
    QueueEntry Plan(params string[] action) => queue.Apply("saljoki/fixture", "specs/planned.md", action);
    string digest = new string('a', 64);
    Check(Plan("ready", sha, "plan").PlanRequired, "plan opt-in recorded from the spec");
    Refuses(() => Plan("claim", build), "build refused before plan approval");
    Check(Plan("planned", digest).State == "awaiting_plan", "plan awaits operator approval");
    Refuses(() => Plan("approve-plan", new string('b', 64)), "stale plan approval refused");
    Check(Plan("hold").PrevState == "awaiting_plan" && Plan("resume").State == "awaiting_plan", "hold preserves the pending plan");
    Check(Plan("approve-plan", digest).PlanApproved && Plan("claim", build).State == "building", "approved plan permits the build");
    Plan("recover", build);
    var replaced = Plan("ready", new string('2', 40), "plan");
    Check(!replaced.PlanApproved && replaced.PlanSha == null && replaced.State == "ready", "spec change resets plan approval");
    for (int n = 1; n <= QueueStore.MaxPlanFailures; n++) Plan("plan-failed");
    Check(queue.Read()["fixture:specs/planned.md"].State == "failed", "failed planning stops at the plan-failure limit");
    Plan("ready", new string('3', 40), "plan");
    for (int n = 1; n <= QueueStore.MaxAttempts + 1; n++) { Plan("planned", new string((char)('a' + n), 64)); Plan("reject-plan", new string((char)('a' + n), 64)); }
    Check(queue.Read()["fixture:specs/planned.md"] is { State: "ready", Attempts: 0, PlanFailures: 0 }, "requesting plan changes never fails the entry or spends build attempts");
    Check(ProjectFiles.FrontMatter("---\npoe: ready\npoe-plan: Required\n---\n") == null &&
        ProjectFiles.FrontMatter("---\npoe: ready\npoe-plan: approve\n---\n") == null &&
        ProjectFiles.FrontMatter("---\npoe: ready\npoe-plan: none\n---\n") is (3, false) &&
        ProjectFiles.FrontMatter("---\npoe: ready\npoe-plan: yes\n---\n") == null &&
        ProjectFiles.FrontMatter("---\npoe: ready\npoe-plan: required\n---\n") is (3, true), "unknown poe-plan value keeps the spec out of the queue");
    string ghp = "gh" + "p_" + new string('a', 30), skAnt = "sk-" + "ant-" + new string('b', 30);
    Check(SecretScan.Matches("x=" + ghp) && SecretScan.Matches(skAnt) && SecretScan.Matches("MY_" + ghp) && SecretScan.Matches("\\n" + ghp) &&
        SecretScan.Matches("-----BEGIN OPENSSH PRIVATE KEY-----") && SecretScan.Matches("{\"refresh_token\": \"" + new string('c', 24) + "\"}") &&
        SecretScan.Matches("%3D" + ghp), "credential patterns match Linux Poe §8");
    // GitHub's own format since 2026 for app installation tokens and the Actions GITHUB_TOKEN: ghs_APPID_JWT.
    Check(SecretScan.Matches("x=gh" + "s_1234567_eyJhbGciOiJSUzI1NiJ9.eyJpc3MiOiJmaXh0dXJlIn0.c2lnbmF0dXJl"), "a GitHub installation token with its app id and JWT is a credential");
    Check(!SecretScan.Matches("task-list-" + new string('d', 30)) && !SecretScan.Matches("risk-" + new string('e', 30)) &&
        !SecretScan.Matches("xgh" + "p_" + new string('a', 30)) && !SecretScan.Matches("ghp_short"), "kebab-case and short tokens are not credentials");
    var parent = new Snapshot(new string('0', 40), new string('1', 40),
        new() { ["src/old.txt"] = new("100644", ProjectFiles.Utf8.GetBytes("keep " + ghp + "\nline")) });
    foreach (var (label, key) in new[] {
        ("xAI", "xai-" + new string('q', 18) + "_-"),
        ("Google", "AIza" + new string('z', 33) + "-_")
    })
    {
        Check(SecretScan.Matches(key) && SecretScan.Matches("key%3D" + key),
            label + " key detected at the start of text and after an escaped delimiter");
        Check(!SecretScan.Matches(key[..^1]) && !SecretScan.Matches("example" + key),
            label + " short key and alphanumeric lookalike stay clean");
        RefusesCredential(() => SecretScan.Check(parent, [new("src/new.txt", "key=" + key)]),
            label + " key in added content refused", key);
        RefusesCredential(() => SecretScan.Check(parent, [new("src/" + key + ".txt", "text")]),
            label + " key in an edit path refused", key);
        Check(SecretScan.Withhold("before \"" + key + "\" after", "block") ==
            "Review text withheld because it contained credential-like text. Verdict: block.",
            label + " key embedded in a review withholds the whole review");
    }
    SecretScan.Check(parent, [new("src/old.txt", "keep " + ghp + "\nline\nnew line")]);
    RefusesCredential(() => SecretScan.Check(parent, [new("src/new.txt", "secret " + skAnt)]), "new credential-like content refused");
    RefusesCredential(() => SecretScan.Check(parent, [new("src/" + ghp + ".txt", "x")]), "credential-like path name refused");
    string pemReview = "found key:\n-----BEGIN RSA PRIVATE KEY-----\nMIIEow" + new string('Q', 60) + "\n-----END RSA PRIVATE KEY-----";
    Check(!SecretScan.Withhold(pemReview, "block").Contains("MIIEow") && SecretScan.Withhold("fine", "approve") == "fine" &&
        SecretScan.Withhold(new string('r', 4090) + " " + ghp, "changes").Length < 200, "credential-like review text is withheld whole");
    Check(SecretScan.Matches("github_pat_" + new string('f', 22)) && SecretScan.Matches("\\x3d" + ghp) &&
        SecretScan.Matches("-----BEGIN PGP PRIVATE KEY BLOCK-----") && SecretScan.Matches("{\\\"id_token\\\": \\\"" + new string('g', 24)) &&
        SecretScan.Matches("a\r\nb " + ghp), "PAT, hex escape, PGP, escaped JSON and CRLF variants match");
    Check(!SecretScan.Matches("\"id_token\":\n\"" + new string('h', 24) + "\""), "a match never spans lines");
    Check(SecretScan.Scan(new string('x', 3 * 1024 * 1024)) == SecretScan.Result.Clean, "a large benign file finishes scanning");
    var opts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true };
    var plain = JsonSerializer.Deserialize<Target>("{\"Repository\":\"a/b\",\"Base\":\"main\",\"EditRoots\":[\"src\"],\"TestExe\":\"C:\\\\t.exe\",\"TestArgs\":[]}", opts)!;
    var setup = JsonSerializer.Deserialize<Target>("{\"Repository\":\"a/b\",\"Base\":\"main\",\"EditRoots\":[\"src\"],\"TestExe\":\"C:\\\\t.exe\",\"TestArgs\":[],\"SetupExe\":\"C:\\\\n.exe\",\"SetupArgs\":[\"ci\"]}", opts)!;
    Check(plain.SetupExe == null && setup.SetupExe == "C:\\n.exe" && setup.SetupArgs is ["ci"], "target setup step is optional and parsed");
    var sink = new OvernightChecks.TelegramSink();
    var good = new TelegramConfig("123456:" + new string('T', 35), "@poe_alerts");
    Check(new Notifier(dir, sink, good).Send(new string('m', 5000)) && sink.Paths.Single() == "/bot" + good.Token + "/sendMessage" &&
        sink.Texts.Single().Length < Notifier.MaxText + 40, "Telegram alert posts a bounded message to the bot API");
    Check(!new Notifier(dir, sink, good with { Chat = "x; rm" }).Send("t") && sink.Texts.Count == 1, "invalid Telegram config sends nothing");
    sink.Fail = true;
    Check(!new Notifier(dir, sink, good).Send("t"), "a failed alert never throws");
    Check(!new Notifier(dir).Send("t"), "no configuration means no alert");
    var saved = Console.Error; var err = new StringWriter(); Console.SetError(err);
    try { new Notifier(dir, sink, good).Send("t"); } finally { Console.SetError(saved); }
    Check(err.ToString().Length > 0 && !err.ToString().Contains(good.Token) && !good.ToString().Contains(good.Token), "a failed alert never logs or prints the token");
    var fromPowerShell = JsonSerializer.Deserialize<TelegramConfig>("{\"Chat\":\"-1001\",\"Token\":\"" + good.Token + "\"}")!;
    Check(fromPowerShell == good with { Chat = "-1001" }, "the installer's JSON shape round-trips");
    var diffParent = new Snapshot(new string('0', 40), new string('1', 40), new() { ["src/a.txt"] = new("100644", ProjectFiles.Utf8.GetBytes("a\nb\nc\n")) });
    Check(DiffStat.Of(diffParent, [new("src/a.txt", "a\nB\nc\nd\n"), new("src/new.txt", "x\ny")]) == new DiffStat(2, 4, 1), "diff stat counts inserted and deleted lines");
    QueueEntry Sup(params string[] action) => queue.Apply("saljoki/fixture", "specs/sup.md", action);
    Sup("ready", sha); Sup("claim", build); Sup("tested", build, "poe/sup", sha); Sup("published", build, "poe/sup", sha, "21");
    Check(Sup("ready", new string('5', 40)).Supersedes?.Single().Number == 21, "an edited spec remembers the open PR it supersedes");
    Sup("claim", build); Sup("tested", build, "poe/sup2", sha); Sup("published", build, "poe/sup2", sha, "22");
    Check(Sup("ready", new string('6', 40)).Supersedes!.Select(p => p.Number).SequenceEqual([21, 22]), "a second edit keeps the pending close");
    Sup("claim", build); Sup("tested", build, "poe/sup3", sha); Sup("published", build, "poe/sup3", sha, "23");
    Check(Sup("superseded").Supersedes == null, "superseded PRs are cleared once closed");
    Sup("verdict", sha, "changes"); for (int n = 0; n < QueueStore.MaxAttempts; n++) { Sup("claim", build); Sup("failed", build); }
    Check(Sup("ready", new string('7', 40)).Supersedes?.Single().Number == 23, "an edit after a failed revision still supersedes its open PR");
    Sup("claim", build); Sup("tested", build, "poe/sup4", sha); Sup("published", build, "poe/sup4", sha, "24");
    Check(Sup("review-failed").State == "review" && Sup("review-failed").State == "awaiting_human", "review failures stop at the limit");
    Sup("revise"); Sup("claim", build); Sup("tested", build, "poe/sup4", sha);
    Check(Sup("published", build, "poe/sup4", sha, "24").ReviewFailures == 0, "a new revision resets review failures");
    string mdir = Directory.CreateTempSubdirectory().FullName, mfile = Path.Combine(mdir, "m");
    string? Note(byte[] bytes) { File.WriteAllBytes(mfile, bytes); return Pipeline.MarkerNote(mfile); }
    Check(Note(ProjectFiles.Utf8.GetBytes("  Split it.\r\nThen test. ")) == "Split it.\nThen test." && Note([]) == null &&
        Note(new byte[OperatorConsole.MaxNoteBytes + 1]) == null && Note([0xC3, 0x28]) == null &&
        Note(ProjectFiles.Utf8.GetBytes("a\u202Eb")) == null && Pipeline.MarkerNote(Path.Combine(mdir, "absent")) == null,
        "marker notes are bounded, valid UTF-8 and visible text only");
    Check(OperatorConsole.ValidNote(new string('n', 4000)) && !OperatorConsole.ValidNote(new string('n', 4001)) &&
        !OperatorConsole.ValidNote("a\ud800b") && OperatorConsole.ValidNote("ok 🙂") && !OperatorConsole.ValidNote("   "), "note length and encoding limits");
    var failures = Enum.GetValues<FixtureStage>().Select(stage =>
        FixtureFailure.Describe((uint)FixtureFailure.Code(stage,new System.ComponentModel.Win32Exception(5,"fixture canary")))).ToArray();
    Check(failures.Distinct().Count()==failures.Length && failures.All(f=>f.EndsWith("(error 0x0005)") && !f.Contains("fixture canary")) &&
        FixtureFailure.Describe((uint)FixtureFailure.Code(FixtureStage.Credential))=="Fixture could read the worker credential" &&
        FixtureFailure.Describe(0xc0000135).Contains("0xC0000135"),
        "fixture failures retain stage and native codes without exporting exception text");
    Check(new RepositoryTestFailure("private child output",0xc0000142).WorkerResult=="worker exit 0xC0000142, output pipe unconnected" &&
        new RepositoryTestFailure("private child output",1,true).WorkerResult=="worker exit 0x00000001, output pipe connected",
        "native repository-test status retains OS evidence independently of child output");
    OperatorFileChecks.Run(mdir, Check);
    Directory.Delete(mdir, true);
    Plan("ready", new string('8', 40), "plan");
    for (int n = 1; n <= QueueStore.MaxPlanRevisions; n++) { Plan("planned", new string((char)('a' + n % 6), 64)); Plan("reject-plan", new string((char)('a' + n % 6), 64)); }
    Check(queue.Read()["fixture:specs/planned.md"].State == "failed", "change requests stop at a high backstop");
    var hdir = Directory.CreateTempSubdirectory().FullName;
    var hsink = new OvernightChecks.TelegramSink();
    var hnote = new Notifier(hdir, hsink, new("123456:" + new string('T', 35), "-1"));
    var hreports = new OperatorReports(hdir); var net = new FakeNet();
    hreports.Health(net, hnote, (true, 80));
    using (var h = JsonDocument.Parse(File.ReadAllText(Path.Combine(hdir, "health.json"))))
        Check(h.RootElement.GetProperty("net").GetProperty("github").GetBoolean() && h.RootElement.GetProperty("power").GetProperty("ac_online").GetBoolean() &&
            h.RootElement.GetProperty("versions").GetProperty("codex").GetString() == "not configured" && hsink.Texts.Count == 0,
            "health records network, power and versions without alerting when nothing changed");
    net.Down.Add("api.github.com");
    hreports.Health(net, hnote, (false, 40));
    Check(hsink.Texts.Count == 1 && hsink.Texts[0].Contains("power lost") && hsink.Texts[0].Contains("40%"), "losing mains power alerts once");
    hreports.Health(net, hnote, (false, 39));
    Check(hsink.Texts.Count == 2 && hsink.Texts[1].Contains("failing twice in a row: github"), "a network target alerts after two failed checks");
    hreports.Health(net, hnote, (false, 38));
    Check(hsink.Texts.Count == 2, "a continuing outage does not repeat alerts");
    net.Down.Clear();
    hreports.Health(net, hnote, (true, 38));
    Check(hsink.Texts.Count == 4 && hsink.Texts.Any(t => t.Contains("power restored")) && hsink.Texts.Any(t => t.Contains("recovered: github")), "recovery alerts once");
    File.WriteAllText(Path.Combine(hdir, "limit-codex"), "garbage");
    hreports.Health(net, hnote, (true, 38));
    using (var h = JsonDocument.Parse(File.ReadAllText(Path.Combine(hdir, "health.json"))))
        Check(h.RootElement.GetProperty("issue").GetString() == "Limit file unreadable" && ProviderStop.Blocked(hdir, "codex") == "limit" &&
            h.RootElement.GetProperty("auth").GetProperty("claude").GetString() == "unknown", "a corrupt limit file is reported and defers the provider instead of crashing");
    foreach (string marker in new[]{"overnight-roles-pending","overnight-rollback"})
    {
        string path=Path.Combine(hdir,marker);
        if (marker=="overnight-rollback") Directory.CreateDirectory(path); else File.WriteAllText(path,"");
        int alerts=hsink.Texts.Count;
        hreports.Health(net,hnote,(true,38));
        hreports.Health(net,hnote,(true,38));
        using var reported=JsonDocument.Parse(File.ReadAllText(Path.Combine(hdir,"health.json")));
        Check(reported.RootElement.GetProperty("issue").GetString()=="Overnight enrollment incomplete" &&
            hsink.Texts.Skip(alerts).Count(t=>t.Contains("Overnight enrollment incomplete",StringComparison.Ordinal))==1,
            marker+" records an incomplete enrollment and alerts once");
        if (Directory.Exists(path)) Directory.Delete(path); else File.Delete(path);
        hreports.Health(net,hnote,(true,38));
        using var recovered=JsonDocument.Parse(File.ReadAllText(Path.Combine(hdir,"health.json")));
        Check(recovered.RootElement.GetProperty("issue").GetString()=="Limit file unreadable",
            "clearing "+marker+" restores the underlying health report");
    }
    File.WriteAllText(Path.Combine(hdir, "health.json"), "{}");
    var before = hsink.Texts.Count;
    new OperatorReports(hdir).Health(net, hnote, (true, 38));
    Check(hsink.Texts.Count >= before, "an old-shape previous report does not crash health");
    using (new FileStream(Path.Combine(hdir, "health.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
    {
        var stamp = File.GetLastWriteTimeUtc(Path.Combine(hdir, "health.json"));
        new OperatorReports(hdir).Health(net, hnote, (true, 38));
        Check(File.GetLastWriteTimeUtc(Path.Combine(hdir, "health.json")) == stamp, "a second concurrent health check skips");
    }
    Directory.Delete(hdir, true);
    Check(Pipeline.PlanTextSafe("Plan: edit src/a.cs\n\t- test it 🙂") &&
        !Pipeline.PlanTextSafe("\uFEFFplan") && !Pipeline.PlanTextSafe("ok\u202Eevil") && !Pipeline.PlanTextSafe("ok\U000E0041") &&
        !Pipeline.PlanTextSafe("a\u200Bb") && !Pipeline.PlanTextSafe("a\rb") && !Pipeline.PlanTextSafe("a\uE000") && !Pipeline.PlanTextSafe("a\uD800"),
        "plans with hidden, bidi or control characters are refused");
    VisibleTextChecks.Run(Check);
    const string nullEntry = "{\"fixture:specs/pilot.md\":null}";
    File.WriteAllText(queuePath, nullEntry);
    try { Do("ready", sha); throw new Exception("Accepted null queue entry"); } catch (InvalidDataException) { }
    reports.Health(new FakeNet(), null, (true, 90));
    Check(File.ReadAllText(queuePath) == nullEntry && File.ReadAllText(Path.Combine(dir,"health.json")).Contains("Queue unreadable"),
        "structural queue corruption is preserved and reported");
    File.WriteAllText(Path.Combine(dir,"queue.json"), "{torn");
    try { Do("ready",sha); throw new Exception("Replaced corrupt queue"); } catch (JsonException) { }
    reports.Health(new FakeNet(), null, (true, 90));
    Check(File.ReadAllText(Path.Combine(dir,"queue.json")) == "{torn" &&
        File.ReadAllText(Path.Combine(dir,"health.json")).Contains("Queue unreadable"), "corrupt queue is preserved and reported");
    Console.WriteLine("PASS exclusive supervisor lock");
    AntigravityProfileChecks.Run(dir, Check);
    AntigravityChecks.Run(dir, Check);
    OvernightChecks.Run(Path.Combine(dir,"overnight"));
    ConsoleChecks.Run(Path.Combine(dir,"console"));
}
finally { Directory.Delete(dir, true); }

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
    Console.WriteLine("PASS " + message);
}

static void RefusesCredential(Action action, string message, string? secret = null)
{
    try { action(); }
    catch (CredentialRefused e)
    {
        Check(!e.Message.Contains("gh" + "p_") && !e.Message.Contains("sk-" + "ant") &&
            (secret == null || !e.Message.Contains(secret)), message);
        return;
    }
    throw new Exception(message);
}

static void Refuses(Action action, string message)
{
    try { action(); }
    catch (InvalidOperationException) { Console.WriteLine("PASS " + message); return; }
    throw new Exception(message);
}

sealed class FakeNet : HttpMessageHandler
{
    public readonly HashSet<string> Down = [];
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken cancel) =>
        Down.Contains(req.RequestUri!.Host) ? throw new HttpRequestException("down")
            : Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.Unauthorized));
}
