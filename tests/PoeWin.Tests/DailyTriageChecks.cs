using System.Net;
using System.Text.Json;
using PoeWin;

internal static class DailyTriageChecks
{
    sealed class CiService : HttpMessageHandler
    {
        public readonly List<string> Paths=[];
        protected override HttpResponseMessage Send(HttpRequestMessage request,CancellationToken token)
        {
            var uri=request.RequestUri!;
            if(request.Method!=HttpMethod.Get || uri.Scheme!="https" || uri.Host!="api.github.com" ||
               request.Headers.Authorization?.ToString()!="Bearer synthetic-read-token" || request.Content!=null)
                throw new Exception("CI attempted an unexpected request");
            Paths.Add(uri.PathAndQuery);
            string repo=uri.AbsolutePath.Split('/')[3];
            if(repo=="denied") return new(HttpStatusCode.Forbidden){Content=new StringContent("secret-server-body")};
            if(uri.AbsolutePath=="/repos/sample/"+repo)
                return Json(new {full_name="sample/"+repo,default_branch="release/r&d"});
            if (uri.PathAndQuery!=$"/repos/sample/{repo}/actions/runs?per_page=1&branch=release%2Fr%26d")
                throw new Exception("CI did not use the API default branch");
            object[] rows=repo switch
            {
                "red" or "cancelled" or "timedout" or "startup"=>[new {
                    conclusion=repo switch {"red"=>"failure","cancelled"=>"cancelled","timedout"=>"timed_out",_=>"startup_failure"},
                    id=273,html_url="https://example.invalid/private-canary"}],
                "pending"=>[new {conclusion=(string?)null}],
                "ok"=>[new {conclusion="success"}],
                _=>[]
            };
            return Json(new {workflow_runs=rows});
        }
        static HttpResponseMessage Json(object data)=>new(HttpStatusCode.OK){Content=new StringContent(JsonSerializer.Serialize(data))};
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r,CancellationToken t)=>Task.FromResult(Send(r,t));
    }

    internal static void Run(string directory,Action<bool,string> check)
    {
        string state=Directory.CreateDirectory(Path.Combine(directory,"triage-cases","state")).FullName;
        string targets=Directory.CreateDirectory(Path.Combine(state,"targets")).FullName;
        foreach(string repo in new[]{"red","denied","noruns","pending","ok","cancelled","timedout","startup"})
            File.WriteAllText(Path.Combine(targets,repo+".json"),JsonSerializer.Serialize(new Target("sample/"+repo,"staging",["src"],@"C:\Tools\test.exe",[])));
        DateTimeOffset now=new(2026,12,1,12,0,0,TimeSpan.Zero);
        string ledger=Path.Combine(state,"ledger.jsonl");
        string Row(string job,string status,string? mode=null,string? verdict=null,DateTimeOffset? at=null,int prNumber=1) =>
            JsonSerializer.Serialize(new {job,status,mode,pr=new {number=prNumber},verdict,started=at??now,summary="secret-agent-text"});
        File.WriteAllText(ledger,string.Join('\n',new[]{
            Row("build","ok","new",at:now.AddHours(-24)),Row("build","ok","revise"),Row("build","ok","fix"),Row("build","ok","new",prNumber:0),Row("build","fail","new"),
            Row("build","ok","new",at:now.AddHours(-24).AddTicks(-1)),Row("build","ok","new",at:now.AddSeconds(1)),
            Row("review","ok",verdict:"approve"),Row("review","ok",verdict:"changes"),Row("review","ok",verdict:"block"),
            "{torn",Row("build","ok","new")}));
        var options=new JsonSerializerOptions {PropertyNamingPolicy=JsonNamingPolicy.SnakeCaseLower};
        var health=new HealthReport(now,true,"secret-health-message",new(7),new(){["github"]=false,["secret-host"]=false},
            [],new(false,50),new(now.AddHours(2).ToString("O"),null),new("unknown","unknown"),new("test","test"));
        File.WriteAllText(Path.Combine(state,"health.json"),JsonSerializer.Serialize(health,options));
        var sha=new string('a',40);
        QueueEntry Entry(string spec,string status,DateTimeOffset updated)=>new("red","sample","specs/"+spec+".md",sha,now.AddDays(-20)){
            State=status,Branch="poe/"+spec,Updated=updated,PublishedHead=sha,PublishedRun="build-red-20261201-1000-abcd",Pr=new(1,"https://github.com/sample/red/pull/1")};
        var entries=new[]{Entry("withdrawn","withdrawn",now),Entry("aging","awaiting_human",now.AddDays(-7)),
            Entry("young","awaiting_human",now.AddDays(-7).AddTicks(1)),Entry("closed","closed",now.AddDays(-30)),Entry("done","done",now.AddDays(-30))};
        File.WriteAllText(Path.Combine(state,"queue.json"),JsonSerializer.Serialize(entries.ToDictionary(e=>e.Repo+":"+e.Spec),options));
        var service=new CiService();
        using var http=GitHubRepository.Client("synthetic-read-token",service);
        string report=new OperatorReports(state).Triage(http,now);
        check(report.Contains("Last 24h: builds ok=4 fail=1, reviews approve=1 changes=1 block=1, PRs opened=2"),
            "daily triage counts UTC boundaries, new PRs and verdicts while skipping torn or future ledger rows");
        check(report.Contains("paused, network github, AC lost, disk 7 GB, claude limited until") &&
            report.Contains("additional issue in the health report") && !report.Contains("secret-") && !report.Contains("private-canary"),
            "triage reports health faults without forwarding hostnames, agent text, raw health fields or server bodies");
        check(report.Contains("Withdrawn\nsample/red specs/withdrawn.md https://github.com/sample/red/pull/1") &&
            report.Contains("Stale branches\nsample/red poe/aging") && !report.Contains("poe/young") && !report.Contains("poe/closed") &&
            !report.Contains("poe/done") && report.Contains("awaiting_human specs/young.md"),"withdrawn work and stale active branches appear separately from operator actions");
        check(report.Contains("sample/red RED failure https://github.com/sample/red/actions/runs/273") &&
            report.Contains("sample/pending pending") && report.Contains("sample/ok success") && report.Contains("sample/noruns none") &&
            report.Contains("sample/cancelled RED cancelled") && report.Contains("sample/timedout RED timed_out") &&
            report.Contains("sample/startup RED startup_failure") && report.Contains("sample/denied unavailable") && service.Paths.Count==15 && !report.Contains("synthetic-read-token"),
            "default-branch CI uses authenticated reads, a canonical red-run link and per-repo failure isolation");
        File.WriteAllText(Path.Combine(state,"health.json"),"{broken");
        string degraded=new OperatorReports(state).Triage(null,now);
        check(degraded.Contains("Health unreadable") && degraded.Contains("sample/red unavailable") &&
            degraded.Contains("Last 24h: builds ok=4") && File.ReadAllText(Path.Combine(state,"triage.txt")).Contains("Health unreadable"),
            "triage retains local results and writes its file when health or publisher access is unavailable");
    }
}
