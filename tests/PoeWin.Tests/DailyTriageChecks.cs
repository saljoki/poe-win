using System.Net;
using System.Text.Json;
using PoeWin;

internal static class DailyTriageChecks
{
    sealed class CiService : HttpMessageHandler
    {
        public readonly List<string> Paths=[];
        internal bool ExerciseLimits;
        internal Action? FirstRequest;
        internal readonly StalledBody Stalled = new();
        protected override HttpResponseMessage Send(HttpRequestMessage request,CancellationToken token)
        {
            var uri=request.RequestUri!;
            if(request.Method!=HttpMethod.Get || uri.Scheme!="https" || uri.Host!="api.github.com" ||
               request.Headers.Authorization?.ToString()!="Bearer synthetic-read-token" || request.Content!=null)
                throw new Exception("CI attempted an unexpected request");
            if(Paths.Count==0) FirstRequest?.Invoke();
            Paths.Add(uri.PathAndQuery);
            string repo=uri.AbsolutePath.Split('/')[3];
            if(ExerciseLimits && repo=="cancelled") return new(HttpStatusCode.OK){Content=Stalled};
            if(ExerciseLimits && repo=="pending") return new(HttpStatusCode.OK){Content=new ByteArrayContent(new byte[512*1024+1])};
            if(repo=="denied") return new(HttpStatusCode.Forbidden){Content=new StringContent("secret-server-body")};
            if(uri.AbsolutePath=="/repos/sample/"+repo)
                return Json(new {full_name="sample/"+repo,default_branch="release/r&d"});
            string head = new('a',40);
            if (uri.PathAndQuery==$"/repos/sample/{repo}/git/ref/heads/release/r%26d")
                return Json(new { @ref="refs/heads/release/r&d", @object=new {sha=head,type="commit"} });
            string query = $"/repos/sample/{repo}/actions/runs?head_sha={head}&per_page=10&page=";
            if (uri.PathAndQuery!=query+"1" && uri.PathAndQuery!=query+"2")
                throw new Exception("CI did not query the resolved default branch head");
            object Run(string? conclusion,long id=1,long workflow=1,long number=1) => new { head_sha=head,workflow_id=workflow,run_number=number,run_attempt=1,status=conclusion==null?"in_progress":"completed",
                conclusion,id,metadata=repo=="red"?new string('m',20*1024):"",html_url="https://example.invalid/private-canary" };
            object[] rows=repo switch
            {
                "red" when uri.PathAndQuery==query+"1" => Enumerable.Range(1,10).Select(i=>Run("success",i,1,i)).ToArray(),
                "red" => [Run("failure",273,2)],
                "cancelled" => [Run("cancelled")],
                "timedout" => [Run("timed_out",273)],
                "startup" => [Run("startup_failure",273)],
                "pending" => [Run("success"),Run("failure",2,2,1),Run(null,3,2,2)],
                "ok" => [Run("failure",11,1,2),Run("success",15,1,4),Run("failure",10,1,1)],
                _ => []
            };
            return Json(new {workflow_runs=rows,total_count=repo=="red"?11:rows.Length});
        }
        static HttpResponseMessage Json(object data)=>new(HttpStatusCode.OK){Content=new StringContent(JsonSerializer.Serialize(data))};
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r,CancellationToken t)=>Task.FromResult(Send(r,t));
    }

    sealed class StalledBody : HttpContent
    {
        internal bool Cancelled;
        protected override bool TryComputeLength(out long length) {length=0;return false;}
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            throw new InvalidOperationException("CI body read omitted cancellation");
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken token)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(2), token); }
            catch(OperationCanceledException) when(token.IsCancellationRequested) { Cancelled=true;throw; }
        }
    }

    static void GenerationPaths(string home,Action<bool,string> check)
    {
        string state=Directory.CreateDirectory(Path.Combine(home,"triage-generation-paths")).FullName;
        string active=Path.Combine(state,"targets"), previous=active+".previous";
        string legacy=Path.Combine(state,"target.json");
        string target=JsonSerializer.Serialize(new Target("sample/stale","main",["src"],@"C:\Tools\fixture.exe",[]));
        string Result() => DailyTriage.Ci(state,()=>throw new Exception("Opened the publisher for an invalid target generation")).Single();

        check(Result()=="No repositories configured","a genuinely missing target catalog is reported as unconfigured");
        File.WriteAllText(active,"damaged");
        check(Result()=="CI enrollment unavailable","a regular file at the active directory is reported as unavailable");
        Directory.CreateDirectory(previous);
        File.WriteAllText(Path.Combine(previous,"old.json"),target);
        check(Result()=="CI enrollment unavailable","an invalid active generation cannot select a stale previous repository");
        File.Delete(active);
        check(Result()=="No repositories configured","an orphan targets.previous directory cannot select a repository or publisher");
        Directory.Delete(previous,true);
        File.WriteAllText(previous,"damaged");
        File.WriteAllText(legacy,target);
        check(TargetCatalog.Load(state).Single().Value.Repository=="sample/stale","an unrelated previous path cannot block the single-target migration");

        if (!OperatingSystem.IsWindows() && Environment.UserName!="root")
        {
            Directory.CreateDirectory(active);
            var mode=File.GetUnixFileMode(active);
            try
            {
                File.SetUnixFileMode(active,UnixFileMode.None);
                check(Result()=="CI enrollment unavailable","an unreadable active directory cannot select the legacy repository");
            }
            finally {File.SetUnixFileMode(active,mode); Directory.Delete(active);}
        }
        string linked=Directory.CreateDirectory(Path.Combine(state,"other")).FullName;
        File.WriteAllText(Path.Combine(linked,"old.json"),target);
        try {Directory.CreateSymbolicLink(active,linked);}
        catch(UnauthorizedAccessException) when(OperatingSystem.IsWindows())
        {
            Console.WriteLine("SKIP target directory symbolic-link fixture requires Windows symlink privileges");
            return;
        }
        check(Result()=="CI enrollment unavailable","a linked active directory is refused");
        Directory.Delete(active);
    }

    internal static void Run(string directory,Action<bool,string> check)
    {
        GenerationPaths(directory,check);
        string state=Directory.CreateDirectory(Path.Combine(directory,"triage-cases","state")).FullName;
        string targets=Directory.CreateDirectory(Path.Combine(state,"targets")).FullName;
        foreach(string repo in new[]{"red","denied","noruns","pending","ok","cancelled","timedout","startup"})
            File.WriteAllText(Path.Combine(targets,repo+".json"),JsonSerializer.Serialize(new Target("sample/"+repo,"staging",["src"],@"C:\Tools\test.exe",[])));
        DateTimeOffset now=new(2026,12,1,12,0,0,TimeSpan.Zero);
        string ledger=Path.Combine(state,"ledger.jsonl");
        string Row(string job,string status,string? mode=null,string? verdict=null,DateTimeOffset? at=null,int prNumber=1,string? repo="red",bool? prOpened=null) =>
            JsonSerializer.Serialize(new {repo,job,status,mode,pr_opened=prOpened,pr=new {number=prNumber},verdict,started=at??now,summary="secret-agent-text"});
        File.WriteAllText(ledger,string.Join('\n',new[]{
            Row("build","ok","new",at:now.AddHours(-24)),Row("build","ok","revise"),Row("build","ok","fix",prNumber:2),Row("build","ok","new",prNumber:0),Row("build","fail","new"),
            Row("build","ok","new",at:now.AddHours(-24).AddTicks(-1),prNumber:3),Row("build","ok","new",at:now.AddSeconds(1)),
            Row("review","ok",verdict:"approve"),Row("review","ok",verdict:"changes"),Row("review","ok",verdict:"block"),
            """{"job":"\uD800","started":"2026-12-01T12:00:00Z"}""", "{torn",Row("build","ok","new")}));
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
        HttpClient Open() => GitHubRepository.Client("synthetic-read-token",new CiService());
        string report=new OperatorReports(state).Triage(()=>GitHubRepository.Client("synthetic-read-token",service),now);
        check(report.Contains("Last 24h: builds ok=4 fail=1, reviews approve=1 changes=1 block=1, PRs opened=2"),
            "daily triage counts UTC boundaries, new PRs and verdicts while skipping undecodable, torn or future ledger rows");
        check(report.Contains("paused, network github, AC lost, disk 7 GB, claude limited until") &&
            report.Contains("additional issue in the health report") && !report.Contains("secret-") && !report.Contains("private-canary"),
            "triage reports health faults without forwarding hostnames, agent text, raw health fields or server bodies");
        check(report.Contains("Withdrawn\nsample/red specs/withdrawn.md https://github.com/sample/red/pull/1") &&
            report.Contains("Stale branches\nsample/red poe/aging") && !report.Contains("poe/young") && !report.Contains("poe/closed") &&
            !report.Contains("poe/done") && report.Contains("awaiting_human specs/young.md"),"withdrawn work and stale active branches appear separately from operator actions");
        check(report.Contains("sample/red RED failure https://github.com/sample/red/actions/runs/273") &&
            report.Contains("sample/pending pending") && report.Contains("sample/ok success") && report.Contains("sample/noruns none") &&
            report.Contains("sample/cancelled cancelled") && report.Contains("sample/timedout RED timed_out") &&
            report.Contains("sample/startup RED startup_failure") && report.Contains("sample/denied unavailable") && service.Paths.Count==23 && !report.Contains("synthetic-read-token"),
            "default-branch CI uses authenticated reads, a canonical red-run link and per-repo failure isolation");
        check(report.Contains("sample/red RED failure https://github.com/sample/red/actions/runs/273") &&
            !report.Contains("sample/red success"),"a later green workflow cannot hide a failed run on the same head, even across pages");
        check(report.Contains("sample/pending pending"),"a new in-progress run supersedes the same workflow’s failure alongside a separate green workflow");
        check(report.Contains("sample/cancelled cancelled") && !report.Contains("sample/cancelled RED"),
            "a cancelled-only head is reported separately");
        check(report.Contains("sample/ok success"),"the latest passing run of the same workflow clears an earlier red, regardless of response order");
        var liveHealth = DailyTriage.Health(health with {Live=new() {
            ["private-a"]=new("needs_setup",0,null),["private-b"]=new("backoff",1,1),
            ["private-c"]=new("stopped",0,null),["private-d"]=new("running",1,0)}},true);
        check(liveHealth.Contains("Live needs_setup (1)") && liveHealth.Contains("Live backoff (1)") &&
            liveHealth.Contains("Live stopped (1)") && !liveHealth.Contains("private-") && !liveHealth.Contains("running"),
            "daily health summarizes non-running Live sessions without forwarding arbitrary names");
        string issues=DailyTriage.Health(health with {Issue="Queue unreadable; Inaccessible repositories: sample/private; Queue owner conflicts: sample/private; secret-health-message"},true);
        check(issues.Contains("Queue unreadable, Inaccessible repositories, Queue owner conflicts") && !issues.Contains("private") && !issues.Contains("secret-"),
            "combined health issues retain the queue fault without forwarding raw text");
        string legacy=Directory.CreateDirectory(Path.Combine(directory,"prior-pr-receipts")).FullName;
        File.WriteAllLines(Path.Combine(legacy,"ledger.jsonl"),[
            Row("build","ok","new",at:now.AddDays(-3)),Row("build","ok","fix"), // historical reconciliation of PR 1
            Row("build","ok","fix",prNumber:9,prOpened:false), // revision of an existing PR, even without earlier rows
            Row("review","ok",prNumber:1,repo:"another"),Row("build","fail",prNumber:1,repo:"another"),
            Row("build","ok","fix",prNumber:1,repo:"another",prOpened:true),
            Row("build","ok","new",repo:null),Row("build","ok","fix",repo:null)]);
        check(DailyTriage.RecentRuns(new RunStore(legacy),now).EndsWith("PRs opened=2"),
            "a publisher retry counts a first publication, and excludes existing PRs across days and repositories");
        var history=Scorecard.Build(new RunStore(legacy).Rows(),[],DateOnly.FromDateTime(now.LocalDateTime));
        check(history.Window(1).Nights.Single().PrsOpened==2,
            "scorecard and daily triage agree on historical publisher retries and repository-local PR numbers");
        string gate=Path.Combine(state,"enrollment.lock");
        using(var writer=File.Open(gate,FileMode.Open,FileAccess.ReadWrite,FileShare.None))
        {
            string concurrent=new OperatorReports(state).Triage(()=>throw new Exception("Read publisher during enrollment"),now);
            check(concurrent.Contains("CI enrollment unavailable") && concurrent.Contains("Last 24h: builds ok=4"),
                "daily triage writes the local report without opening a publisher during an enrollment update");
        }
        var switching=new CiService();
        string targetFile=Path.Combine(targets,"red.json");
        string original=File.ReadAllText(targetFile);
        switching.FirstRequest=()=>
        {
            using var writer=File.Open(gate,FileMode.Open,FileAccess.ReadWrite,FileShare.None);
            File.WriteAllText(targetFile,original.Replace("sample/red","sample/replacement",StringComparison.Ordinal));
        };
        try
        {
            using var overnight=new RunStore(state).Lock();
            bool credentialProtected=false;
            HttpClient OpenDuringSnapshot()
            {
                try { using var writer=File.Open(gate,FileMode.Open,FileAccess.ReadWrite,FileShare.None); }
                catch(IOException) { credentialProtected=true; }
                return GitHubRepository.Client("synthetic-read-token",switching);
            }
            var snapshot=DailyTriage.Ci(state,OpenDuringSnapshot);
            check(credentialProtected && snapshot.Any(row=>row.StartsWith("sample/red RED",StringComparison.Ordinal)) &&
                switching.Paths.All(path=>!path.Contains("replacement")) && File.ReadAllText(targetFile)!=original,
                "CI pairs the publisher with one target generation, releases enrollment before HTTP, and runs during an overnight job");
        }
        finally {File.WriteAllText(targetFile,original);}
        var limitedService = new CiService { ExerciseLimits = true };
        using var limited = GitHubRepository.Client("synthetic-read-token",limitedService);
        limited.Timeout = TimeSpan.FromMilliseconds(150);
        string limitsReport = new OperatorReports(state).Triage(()=>limited,now);
        check(limitedService.Stalled.Cancelled && limitsReport.Contains("sample/cancelled unavailable") &&
            limitsReport.Contains("sample/pending unavailable") && limitsReport.Contains("sample/red RED failure") &&
            limitsReport.Contains("Last 24h: builds ok=4"), "stalled and oversized CI bodies leave later repos and local triage available");

        var backlog = Enumerable.Range(0,160).Select(n=>Entry("pending-"+n,"awaiting_human",now));
        File.WriteAllText(Path.Combine(state,"queue.json"),JsonSerializer.Serialize(entries.Concat(backlog).ToDictionary(e=>e.Repo+":"+e.Spec),options));
        string full = new OperatorReports(state).Triage(Open,now);
        string chat = DailyTriage.Notification(full);
        check(full.Length>Notifier.MaxText && chat.Length<=Notifier.MaxText && chat.Contains("Needs you: 162") &&
            chat.Contains("withdrawn: 1") && chat.Contains("stale branches: 1") && chat.Contains("red CI: 3") &&
            chat.Contains("sample/red RED failure https://github.com/sample/red/actions/runs/273") &&
            chat.EndsWith("More entries in state/triage.txt",StringComparison.Ordinal) &&
            File.ReadAllText(Path.Combine(state,"triage.txt")).Contains("Stale branches"),
            "long triage notification keeps section counts and red links with a complete local report");
        check(DailyTriage.Notification(report)==report, "short triage notifications retain the full report");
        File.WriteAllText(Path.Combine(state,"health.json"),"{broken");
        string degraded=new OperatorReports(state).Triage(null,now);
        check(degraded.Contains("Health unreadable") && degraded.Contains("sample/red unavailable") &&
            degraded.Contains("Last 24h: builds ok=4") && File.ReadAllText(Path.Combine(state,"triage.txt")).Contains("Health unreadable"),
            "triage retains local results and writes its file when health or publisher access is unavailable");
        File.Delete(ledger);
        check(DailyTriage.RecentRuns(new RunStore(state),now).Contains("builds ok=0"),"missing first-run ledger has no daily activity");
        Directory.CreateDirectory(ledger);
        string unreadable=new OperatorReports(state).Triage(Open,now);
        check(unreadable.Contains("Last 24h: ledger unreadable") && unreadable.Contains("sample/red RED failure"),
            "a non-file ledger is reported unavailable without suppressing CI");
    }
}
