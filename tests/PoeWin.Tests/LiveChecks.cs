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
        Check(retry.Status.State == "stopped" && retry.Next == null, "sixth exit exhausts five restarts");
        var later = new LiveRetry();
        later.Starting(TimeSpan.Zero);
        later.Exited(TimeSpan.Zero, 2);
        later.Starting(TimeSpan.FromSeconds(2));
        later.Exited(TimeSpan.FromMinutes(11), 2);
        Check(later.Next == TimeSpan.FromMinutes(11) + TimeSpan.FromSeconds(2), "restart window expires");
        later.Starting(later.Next!.Value);
        later.Exited(TimeSpan.FromMinutes(12), LiveLane.NeedsSetup);
        Check(later.Status.State == "needs_setup" && later.Next == null, "setup refusal stops retrying");
        foreach (var prompt in new[]{"Workspace not trusted","Enable Remote Control?"})
            Check(LiveLane.SetupPrompt(new StringReader(new string('x',1018) + prompt)).Result, "streaming recognition across chunks: " + prompt);
        Check(!LiveLane.SetupPrompt(new StringReader("Claude ready")).Result, "regular CLI output does not signal setup");

        var now = DateTimeOffset.UtcNow;
        string path = Path.Combine(dir, "live-test.json");
        Dictionary<string,LiveRepoStatus> Expect() => LiveStatus.Read(path, ["alpha"], now);
        var running = new LiveRepoStatus("running", 2, 1);
        string Good(DateTimeOffset when) => JsonSerializer.Serialize(new LiveStatus(when,new() {["alpha"]=running}), LiveStatus.Json);
        Check(Expect()["alpha"].State == "stopped", "missing live heartbeat is stopped");
        File.WriteAllText(path, Good(now.AddMinutes(-5)));
        Check(Expect()["alpha"] == running, "exact five minute heartbeat still valid");
        foreach (var (label,text) in new[]{
            ("stale", Good(now.AddMinutes(-5).AddTicks(-1))), ("future", Good(now.AddMinutes(1))),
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
        foreach (string state in new[]{"backoff","needs_setup","stopped"})
        {
            Check(OperatorReports.Changes(Report("running"), Report(state)).Single() == $"Live repo alpha: {state}.", "alert on " + state);
            Check(!OperatorReports.Changes(Report(state),Report(state)).Any(), "no duplicate alert for " + state);
            Check(OperatorReports.Changes(Report(state), Report("running")).Single() == "Live repo alpha: recovered.", "recovery from " + state);
        }
        Check(LiveSetup.NoCredential(0,"","") && LiveSetup.NoCredential(1,"","fatal: Cannot prompt because user interactivity has been disabled") &&
            !LiveSetup.NoCredential(1,"","credential-manager not found") && !LiveSetup.NoCredential(0,"password=fixture",""),
            "GCM accepts an empty store and refuses credentials or unknown failures");
        string profile = Path.Combine(dir, "claude.json");
        File.WriteAllText(profile,"{\"theme\":\"dark\",\"projects\":{\"C:/clone\":{\"other\":42}}}");
        LiveSetup.Trust(profile, [@"C:\clone"]);
        using var trusted = JsonDocument.Parse(File.ReadAllText(profile));
        var settings = trusted.RootElement.GetProperty("projects").GetProperty("C:/clone");
        Check(settings.GetProperty("hasTrustDialogAccepted").GetBoolean() && settings.GetProperty("other").GetInt32()==42 &&
            trusted.RootElement.GetProperty("theme").GetString()=="dark","pretrust preserves unrelated project and profile preferences");
    }
}
