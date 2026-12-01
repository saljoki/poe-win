using System.Text.Json;
using PoeWin;

internal static class LiveChecks
{
    static void Check(bool result, string label)
    {
        if (!result) throw new Exception(label);
        Console.WriteLine("PASS " + label);
    }
    internal static void Run(string dir)
    {
        var retry = new LiveRetry();
        TimeSpan t = TimeSpan.Zero;
        for (int i = 0; i < 6; i++)
        {
            Check(retry.Next == t, "live retry delay " + i);
            retry.Starting(t);
            Check(retry.Status.Restarts == i, "live actual restart count " + i);
            retry.Exited(t, 1);
            t += TimeSpan.FromSeconds(2 << i);
        }
        var firstSlot = TimeSpan.FromSeconds(602);
        Check(retry.Status.State == "backoff" && retry.Next == firstSlot, "five actual restarts defer until the oldest leaves the ten-minute window");
        retry.Starting(firstSlot);
        retry.Exited(firstSlot, 1);
        Check(retry.Status.Restarts == 6 && retry.Next == TimeSpan.FromSeconds(606), "a continuing outage recovers one restart slot at a time");
        retry.Starting(retry.Next!.Value);
        retry.Exited(TimeSpan.FromSeconds(606), LiveLane.NeedsSetup);
        Check(retry.Status.State == "needs_setup" && retry.Next == null, "a setup prompt overrides even a full restart window");
        var later = new LiveRetry();
        later.Starting(TimeSpan.Zero);
        later.Exited(TimeSpan.Zero, 2);
        later.Starting(TimeSpan.FromSeconds(2));
        later.Exited(TimeSpan.FromMinutes(11), 2);
        Check(later.Next == TimeSpan.FromMinutes(11) + TimeSpan.FromSeconds(2), "restart window expires");
        later.Starting(later.Next!.Value);
        later.Exited(TimeSpan.FromMinutes(12), LiveLane.NeedsSetup);
        Check(later.Status.State == "needs_setup" && later.Next == null, "setup refusal stops retrying");
        const string consent = "Enable Remote Control?";
        Check(LiveLane.SetupPrompt(new StringReader(consent), () => TimeSpan.FromSeconds(59)).Result &&
            !LiveLane.SetupPrompt(new StringReader(consent), () => TimeSpan.FromMinutes(1)).Result,
            "only startup output before the one-minute cutoff can request setup");
        foreach (var prompt in new[]{"Workspace not trusted","Enable Remote Control?"})
            Check(LiveLane.SetupPrompt(new StringReader(new string('x',1018) + prompt)).Result, "streaming recognition across chunks: " + prompt);
        Check(!LiveLane.SetupPrompt(new StringReader("Claude ready")).Result, "regular CLI output does not signal setup");

        Check(LiveLane.SetupPrompt(new StringReader(new string('x',1018)+"Enable\x1b[1m remote\x1b[0m control?")).Result,
            "ConPTY formatting across boundaries preserves setup prompts");
        Check(LiveLane.SetupPrompt(new StringReader(new string('x',1016)+"Enable\x1b[2CRemote\x1b[CControl?")).Result,
            "ConPTY cursor-forward separators split across reads preserve the consent prompt");
        Check(!LiveLane.SetupPrompt(new StringReader("\x1b]0;Workspace not trusted\x07ready")).Result, "terminal window title is not a prompt");

        var now = DateTimeOffset.UtcNow;
        string path = Path.Combine(dir, "live-test.json");
        Dictionary<string,LiveRepoStatus> Expect() => LiveStatus.Read(path, ["alpha"], now);
        var running = new LiveRepoStatus("running", 2, 1);
        string Good(DateTimeOffset when) => JsonSerializer.Serialize(new LiveStatus(when,new() {["alpha"]=running}), LiveStatus.Json);
        Check(Expect()["alpha"].State == "stopped", "missing live heartbeat is stopped");
        File.WriteAllText(path, Good(now.AddMinutes(-5)));
        Check(Expect()["alpha"] == running, "exact five minute heartbeat still valid");
        File.WriteAllText(path, Good(now.AddSeconds(5)));
        Check(Expect()["alpha"] == running, "five seconds of future heartbeat skew is allowed");
        foreach (var (label,text) in new[]{
            ("stale", Good(now.AddMinutes(-5).AddTicks(-1))), ("future", Good(now.AddMinutes(1))), ("excess skew",Good(now.AddSeconds(5).AddTicks(1))),
            ("malformed", "{"), ("oversize", Good(now).PadRight(4097)), ("unknown repo", Good(now).Replace("alpha","other")),
            ("invalid state", Good(now).Replace("running","unknown")), ("extra field", Good(now).Replace("\"running\"","\"running\",\"code\":0")),
            ("null repo", Good(now).Replace(JsonSerializer.Serialize(running,LiveStatus.Json),"null")),
            ("negative restarts",Good(now).Replace("\"restarts\":2","\"restarts\":-1")),
            ("missing last exit",Good(now).Replace(",\"last_exit\":1","")), ("duplicate key",Good(now).Replace("\"restarts\":2","\"restarts\":1,\"restarts\":2"))})
        {
            File.WriteAllText(path, text);
            Check(Expect()["alpha"].State == "stopped", label + " live heartbeat fails closed");
        }
        HealthReport Report(string state) => new(now,false,null,new(100),new(),new(),null,new(null,null),new("",""),new("",""),
            new(){["alpha"]=running with {State=state}});
        Check(OperatorReports.Changes(null,Report("needs_setup")).Single() == "Live repo alpha: needs_setup." &&
            OperatorReports.Changes(Report("backoff"),Report("needs_setup")).Single() == "Live repo alpha: needs_setup." &&
            !OperatorReports.Changes(null,Report("running")).Any(), "alert once when setup is first observed or follows backoff");
        foreach (string state in new[]{"backoff","needs_setup","stopped"})
        {
            Check(OperatorReports.Changes(Report("running"), Report(state)).Single() == $"Live repo alpha: {state}.", "alert on " + state);
            Check(!OperatorReports.Changes(Report(state),Report(state)).Any(), "no duplicate alert for " + state);
            Check(OperatorReports.Changes(Report(state), Report("running")).Single() == "Live repo alpha: recovered.", "recovery from " + state);
        }
        string home = Path.Combine(dir,"live-health");
        string stateDir = Directory.CreateDirectory(Path.Combine(home,"state")).FullName;
        Directory.CreateDirectory(Path.Combine(home,"live"));
        File.WriteAllText(Path.Combine(home,"live","config.json"),
            JsonSerializer.Serialize(new LiveConfig("fixture",null,null,new(){["alpha"]="example/demo"})));
        var reports = new OperatorReports(stateDir) { LiveStatusPath=path };
        var sink = new OvernightChecks.TelegramSink();
        var notifier = new Notifier(stateDir, sink, new("123456:" + new string('T',35),"-1"));
        void Health() => reports.Health(new FakeNet(),notifier,(true,100));
        File.WriteAllText(path,Good(now));
        Health();
        File.WriteAllText(path,"incomplete status");
        Health();
        Health();
        File.WriteAllText(path,Good(now));
        Health();
        string report = File.ReadAllText(Path.Combine(stateDir,"health.json"));
        using (var document = JsonDocument.Parse(report))
            Check(document.RootElement.GetProperty("live").GetProperty("alpha").GetProperty("state").GetString()=="running" &&
                sink.Texts.Count(x=>x.Contains("Live repo alpha: stopped."))==1 && sink.Texts.Count(x=>x.Contains("Live repo alpha: recovered."))==1,
                "health polls the live status, sends one failure and recovery, and exports the current repo state");

        Check(LiveSetup.NoCredential(0,"","") && LiveSetup.NoCredential(1,"","fatal: Cannot prompt because user interactivity has been disabled") &&
            !LiveSetup.NoCredential(1,"","credential-manager not found") && !LiveSetup.NoCredential(0,"password=fixture",""),
            "GCM accepts an empty store and refuses credentials or unknown failures");
        string noisyOutput = new string('x', 65536);
        Check(LiveSetup.ReadOutput(new StringReader(noisyOutput), discard:true).Result == "", "noisy clone output is drained and discarded");
        using (var strictOutput = new StringReader(noisyOutput))
        {
            bool overflow = false;
            try { LiveSetup.ReadOutput(strictOutput, discard:false).GetAwaiter().GetResult(); }
            catch (InvalidDataException) { overflow = true; }
            Check(overflow && strictOutput.Peek() == -1, "oversized verification and GCM output is drained then refused");
        }
        var queries = new List<string>();
        bool refused = false;
        try
        {
            LiveSetup.CheckCredentials(["example/one","example/two"], input => {
                queries.Add(input);
                return Task.FromResult((0, input.Contains("path=example/two.git\n") ? "password=fixture-canary" : "", ""));
            }).GetAwaiter().GetResult();
        }
        catch (InvalidDataException e) { refused = !e.Message.Contains("fixture-canary"); }
        Check(refused && queries.Count==5 && !queries[0].Contains("path="), "empty host plus per-repository GCM credential refuses enrollment without disclosing output");
        string profile = Path.Combine(dir, "claude.json");
        File.WriteAllText(profile,"{\"theme\":\"dark\",\"projects\":{\"C:/clone\":{\"other\":42}}}");
        LiveSetup.Trust(profile, [@"C:\clone"]);
        using var trusted = JsonDocument.Parse(File.ReadAllText(profile));
        var settings = trusted.RootElement.GetProperty("projects").GetProperty("C:/clone");
        Check(settings.GetProperty("hasTrustDialogAccepted").GetBoolean() && settings.GetProperty("other").GetInt32()==42 &&
            trusted.RootElement.GetProperty("theme").GetString()=="dark","pretrust preserves unrelated project and profile preferences");
    }
}
