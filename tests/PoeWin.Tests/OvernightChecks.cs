using System.Net;
using System.Text;
using System.Text.Json;
using PoeWin;

static class OvernightChecks
{
    const string Base = "1111111111111111111111111111111111111111";
    const string Built = "2222222222222222222222222222222222222222";
    const string Other = "3333333333333333333333333333333333333333";
    const string Tree1 = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    const string Tree2 = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    const string Spec = "specs/change.md";
    const string SpecText = "---\npoe: 'ready' # operator\npoe-priority: 1\n---\nReplace old with new.";
    static readonly Target Target = new("sample/demo","main",["src"],"C:\\Tools\\test.exe",[]);

    public static void Run(string state)
    {
        Directory.CreateDirectory(state);
        using var handler=new RepoService();
        using var http=new HttpClient(handler);
        var github=new GitHubRepository(http,Target);
        var jobs=new Jobs();
        var pipeline=new Pipeline(state,Target,github,jobs);
        bool Tick()=>pipeline.Tick();
        var queue=new QueueStore(state);
        void Check(bool ok,string label) { if (!ok) throw new Exception(label); Console.WriteLine("PASS "+label); }

        try { Tick(); throw new Exception("Missing simulated response loss"); } catch (HttpRequestException) { }
        Check(queue.Read().Single().Value.PublishIntent?.Head==Built && handler.PrCreated==1,"crash after draft creation retains tested intent");
        handler.Held=true;
        Tick();
        Check(queue.Read().Single().Value.PublishIntent?.Head==Built && handler.PrCreated==1,"held publication preserves intent on retry");
        handler.Held=false;
        Check(Tick() && handler.PrCreated==1 && jobs.Tests==1 && queue.Read().Single().Value.State=="review","restart reconciles one tested draft without rerunning build");
        handler.Drift=true;
        try { Tick(); throw new Exception("Accepted stale review"); } catch (InvalidOperationException) { }
        Check(jobs.Reviews==0 && queue.Read().Single().Value.State=="review","moved PR head refuses independent review");
        handler.Drift=false;
        jobs.ReviewAction=()=>File.WriteAllText(new RunStore(state).CancelPath(new RunStore(state).Current()!.Id),"");
        try { Tick(); throw new Exception("Accepted cancelled review"); } catch (OperationCanceledException) { }
        Check(queue.Read().Single().Value.State=="review","cancelled assessment cannot record verdict");
        jobs.ReviewAction=()=>handler.Held=true;
        try { Tick(); throw new Exception("Accepted held review"); } catch (InvalidOperationException) { }
        Check(queue.Read().Single().Value.State=="review","operator hold during assessment prevents verdict");
        jobs.ReviewAction=null; handler.Held=false;
        jobs.BadVerdict=true;
        try { Tick(); throw new Exception("Accepted invalid verdict"); } catch (InvalidDataException) { }
        Check(queue.Read().Single().Value is { State: "review", ReviewFailures: 1 },"invalid review output counts a review failure");
        jobs.BadVerdict=false;
        try { Tick(); throw new Exception("Expected review response loss"); } catch (HttpRequestException) { }
        Check(handler.ReviewPosts==1 && queue.Read().Single().Value.State=="review","interrupted review submission keeps durable intent");
        Check(Tick() && handler.ReviewPosts==1 && jobs.Reviews==3 && queue.Read().Single().Value.State=="awaiting_human","independent reviewer receives tested source and spec");
        handler.Merged=true;
        Check(!Tick() && queue.Read().Single().Value.State=="done","operator merge closes full build/review cycle");
        string[] ledger=File.ReadAllLines(Path.Combine(state,"ledger.jsonl"));
        Check(ledger.Any(l=>l.Contains("\"job\":\"review\"")&&l.Contains("\"verdict\":\"approve\"")) &&
            ledger.Any(l=>l.Contains("\"pr\":{\"number\":7") && l.Contains("\"repo\":\"demo\"")),"ledger records repository PR and reviewed verdict");

        var previous=queue.Read().Single().Value;
        var revision=previous with {State="building",RunId="build-demo-20260101-0100-abcd",PublishIntent=new(previous.Branch!,Other,"build-demo-20260101-0100-abcd")};
        var stop=github.Publish(revision,()=>throw new Exception("Attempted mutation after PR closed"));
        Check(stop.Merged && stop.State=="closed","closed PR blocks revision ref update");
        handler.Merged=false; handler.Held=true;
        Check(github.Publish(revision,()=>throw new Exception("Wrote a held ref")).Held,"held PR blocks revision ref update");
        handler.Held=false;

        var pausedState=Directory.CreateDirectory(Path.Combine(state,"provider-case")).FullName;
        string providerPath=Path.Combine(pausedState,"auth-codex");
        var blockedJobs=new Jobs { AuthorStop=new ProviderStop("codex","auth") };
        var blockedPipe=new Pipeline(pausedState,Target,github,blockedJobs);
        try { blockedPipe.Tick(); throw new Exception("Missing auth failure"); } catch (ProviderStop) { }
        Check(File.Exists(providerPath) && new QueueStore(pausedState).Read().Single().Value.Attempts==0 && !blockedPipe.Tick(),
            "missing login preserves attempts and prevents another author call");
        Check(ProviderStop.Classify("usage limit reached")=="limit" && ProviderStop.Classify("unauthorized")=="auth","native subscription stop classifications");

        var failState=Directory.CreateDirectory(Path.Combine(state,"failed-test")).FullName;
        var testing=new Jobs { FailTest=true };
        var failing=new Pipeline(failState,Target,github,testing);
        int oldPosts=handler.PrCreated;
        for (int i=0;i<2;i++)
        {
            try { failing.Tick(); throw new Exception("Accepted failed tests"); } catch (RepositoryTestFailure) { }
        }
        Check(testing.Feedback.Contains("expected 3") && new QueueStore(failState).Read().Single().Value.Attempts==2 &&
            handler.PrCreated==oldPosts,"failed test feedback reaches the next attempt without publication");
        queue.Apply("sample/demo",Spec,"withdraw");
        Check(queue.Apply("sample/demo",Spec,"ready",previous.SpecSha).State=="review","reappearing ready spec recovers prior publication");
        foreach (string illegal in new[]{"../test","src/CON.txt","src/a:b",".git/config","src/a/.secret","specs/change.md"})
        {
            try { ProjectFiles.Apply(github.Snapshot("main"),[new(illegal,"x")],Target); throw new Exception("Accepted "+illegal); }
            catch (InvalidDataException) { }
        }
        Check(true,"rejects invalid Windows paths and protected edits");
        PlanApproval(state,Check);
        Lifecycle(Check);
        var leakState=Directory.CreateDirectory(Path.Combine(state,"credential-case")).FullName;
        string token="gh"+"p_"+new string('A',36);
        var leaking=new Jobs { AuthorEdits=[new("src/result.txt","new\nconst t = \""+token+"\";")] };
        int before=handler.PrCreated;
        try { new Pipeline(leakState,Target,github,leaking).Tick(); throw new Exception("Published a credential"); } catch (CredentialRefused) { }
        var leaked=new QueueStore(leakState).Read().Single().Value;
        Check(leaked.Attempts==1 && leaked.State=="ready" && handler.PrCreated==before && leaking.Tests==0,"credential in an edit is refused before tests or publication");
        try { new Pipeline(leakState,Target,github,leaking).Tick(); } catch (CredentialRefused) { }
        Check(leaking.Feedback.Contains("src/result.txt") && !leaking.Feedback.Contains(token),"refusal feedback names the file, never the match");
        File.WriteAllText(Path.Combine(state,"PAUSE"),"operator");
        int calls=handler.Calls;
        Check(!Tick() && calls==handler.Calls,"paused scheduler makes zero provider requests");
        foreach (string role in new[]{"Author","Reviewer"})
        {
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(15));
            string output=SubscriptionCli.Invoke(role,Environment.ProcessPath!,"fixture prompt",timeout.Token).GetAwaiter().GetResult();
            Check(output=="fixture result",role+" native CLI adapter with an offline executable");
        }
    }

    static void PlanApproval(string home,Action<bool,string> Check)
    {
        string state=Directory.CreateDirectory(Path.Combine(home,"plan-case")).FullName;
        string controls=Directory.CreateDirectory(Path.Combine(home,"operator-controls")).FullName;
        Directory.CreateDirectory(Path.Combine(home,"operator-view"));
        using var handler=new RepoService { SpecBody="---\npoe: ready\npoe-plan: required\n---\nReplace old with new." };
        using var http=new HttpClient(handler);
        var jobs=new Jobs();
        var telegram=new TelegramSink();
        var pipeline=new Pipeline(state,Target,new GitHubRepository(http,Target),jobs,
            new Notifier(state,telegram,new("123456:"+new string('T',35),"-1001")));
        var queue=new QueueStore(state);
        QueueEntry Entry()=>queue.Read().Single().Value;

        Check(pipeline.Tick() && Entry().State=="awaiting_plan" && jobs.Plans==1 && jobs.Authors==0 && handler.PrCreated==0,
            "opt-in spec is planned before any build");
        Check(!pipeline.Tick() && jobs.Plans==1 && jobs.Authors==0,"unapproved plan blocks the build");
        string first=Entry().PlanSha!;
        Check(File.ReadAllText(Path.Combine(home,"operator-view","overview.json")).Contains(first) &&
            File.ReadAllText(Path.Combine(home,"operator-view","overview.json")).Contains("Plan v1"),"dashboard snapshot shows the pending plan");
        using (var view=JsonDocument.Parse(File.ReadAllText(Path.Combine(home,"operator-view","overview.json"))))
            Check(view.RootElement.GetProperty("scorecard").GetArrayLength()==14 &&
                view.RootElement.GetProperty("scorecard")[13].GetProperty("plans").GetInt32()==1 &&
                view.RootElement.GetProperty("runs")[0].GetProperty("job").GetString()=="plan" &&
                view.RootElement.GetProperty("queue")[0].GetProperty("attempts").GetInt32()==0,"dashboard snapshot carries runs, queue details and a 14-day scorecard");
        File.WriteAllText(Path.Combine(controls,"approve-plan-"+new string('e',64)),"");
        pipeline.Tick();
        Check(Entry().State=="awaiting_plan" && !Entry().PlanApproved && !Directory.EnumerateFiles(controls,"*-plan-*").Any(),
            "approval for an unseen plan is discarded");
        File.WriteAllText(Path.Combine(controls,"reject-plan-"+first),"");
        pipeline.Tick();
        Check(Entry().State=="awaiting_plan" && Entry().PlanSha==first && jobs.Plans==1,"a change request without a note is discarded");
        File.WriteAllText(Path.Combine(controls,"reject-plan-"+first),"Use a feature flag instead.");
        Check(pipeline.Tick() && jobs.Plans==2 && jobs.PlanFeedback.Contains("Plan v1") &&
            jobs.PlanFeedback.Contains("Use a feature flag instead.") &&
            Entry().State=="awaiting_plan" && Entry().PlanSha!=first && Entry().Attempts==0 && Entry().PlanFailures==0,"requested changes and the operator's note reach the redraft");
        File.WriteAllText(Path.Combine(controls,"approve-plan-"+first),"");
        pipeline.Tick();
        Check(Entry().State=="awaiting_plan" && jobs.Authors==0,"approving a superseded plan has no effect");
        File.WriteAllText(Path.Combine(controls,"approve-plan-"+Entry().PlanSha),"");
        try { pipeline.Tick(); throw new Exception("Missing simulated response loss"); } catch (HttpRequestException) { }
        Check(jobs.Authors==1 && jobs.Feedback.Contains("Operator-approved implementation plan") && jobs.Feedback.Contains("Plan v2") &&
            !jobs.Feedback.Contains("feature flag") && Entry().PlanApproved && Entry().PublishIntent?.Head==Built,"approved plan reaches the author and the build proceeds");
        Check(telegram.Texts.Count(t=>t.Contains("Plan ready for approval"))==2 && telegram.Texts.Any(t=>t.Contains("Changes requested for the plan")) &&
            telegram.Texts.Any(t=>t.Contains("Plan approved: sample/demo specs/change.md")) && !telegram.Texts.Any(t=>t.Contains("Plan v")),
            "plan events are sent to Telegram without plan text");
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public static void NativeScheduledDrill()
    {
        string home=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"PoeWin");
        string state=Path.Combine(home,"state");
        string sid=File.ReadAllText(Path.Combine(state,"worker.sid"));
        var target=Target with {TestExe=Environment.ProcessPath!,TestArgs=["--native-test"],SetupExe=Environment.ProcessPath!,SetupArgs=["--native-setup"]};
        using var handler=new RepoService(); using var http=new HttpClient(handler);
        var jobs=new NativeJobs(home,Path.Combine(home,"work-"+sid),Console.ReadLine()!,target);
        var pipeline=new Pipeline(state,target,new GitHubRepository(http,target),jobs);
        try { pipeline.Tick(); throw new Exception("Expected simulated response loss"); } catch (HttpRequestException) { }
        if (!pipeline.Tick()) throw new Exception("Expected draft recovery");
        try { pipeline.Tick(); throw new Exception("Expected lost review response"); } catch (HttpRequestException) { }
        if (!pipeline.Tick() || handler.ReviewPosts!=1 || new QueueStore(state).Read().Single().Value.State!="awaiting_human" || handler.PrCreated!=1)
            throw new Exception("Windows native overnight drill failed");
    }
    public static void DeniedCredential()
    {
        string state=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"PoeWin","state");
        foreach (var name in new[]{"worker.dpapi","publisher.dpapi"})
        {
            try { using var f=File.OpenRead(Path.Combine(state,name)); throw new Exception("Credential accessible to child"); }
            catch (UnauthorizedAccessException) { }
        }
    }

    public static bool CliStub(string[] args)
    {
        if (args.Length==0 || args[0] is not ("exec" or "-p")) return false;
        string prompt=Console.In.ReadToEnd();
        bool native=prompt!="fixture prompt";
        if (native) DeniedCredential();
        if (args[0]=="exec")
        {
            if (!args.Contains("read-only") || !args.Contains("shell_tool") || args[^1]!="-") throw new Exception("Bad Codex flags");
            if (native && !prompt.Contains("Replace old with new.")) throw new Exception("Missing fixture spec");
            File.WriteAllText(args[Array.IndexOf(args,"--output-last-message")+1],native?"[{\"path\":\"src/result.txt\",\"content\":\"new\"}]":"fixture result");
        }
        else
        {
            if (!args.Contains("--no-session-persistence") || args[Array.IndexOf(args,"--tools")+1]!="") throw new Exception("Bad Claude flags");
            Console.Write(native?"{\"verdict\":\"approve\",\"reason\":\"fixture review\"}":"fixture result");
        }
        return true;
    }

    sealed class Jobs : IOvernightJobs
    {
        public int Tests, Reviews, Plans, Authors; public Action? ReviewAction; public ProviderStop? AuthorStop; public bool FailTest; public string Feedback="", PlanFeedback=""; public Edit[]? AuthorEdits; public bool BadVerdict;
        public string Plan(QueueEntry e,Snapshot s,string rejectedPlan,string? operatorNote)
        {
            PlanFeedback=rejectedPlan+"|"+operatorNote;
            if (s.Head!=Base || e.Spec!=Spec) throw new Exception("Wrong planner inputs");
            return "Plan v"+(++Plans)+": replace old with new in src/result.txt";
        }
        public Edit[] Author(QueueEntry e,Snapshot s,string feedback)
        {
            Feedback=feedback; Authors++;
            if (AuthorStop!=null) throw AuthorStop;
            if (s.Head!=Base || e.Spec!=Spec) throw new Exception("Wrong author inputs");
            return AuthorEdits ?? [new("src/result.txt","new")];
        }
        public void Test(Run run,Dictionary<string,Source> files)
        {
            if (Encoding.UTF8.GetString(files["src/result.txt"].Bytes)!="new") throw new Exception("Wrong test snapshot");
            Tests++;
            if (FailTest) throw new RepositoryTestFailure("expected 3");
        }
        public Assessment Review(QueueEntry e,Snapshot before,Snapshot after)
        {
            if (before.Head!=Base || after.Head!=Built) throw new Exception("Wrong review inputs");
            if (BadVerdict) return new("maybe","unsure");
            Reviews++; ReviewAction?.Invoke(); return new("approve","Changed the requested line");
        }
    }

    public static void Lifecycle(Action<bool,string> Check)
    {
        using var gh=new LifecycleService(); using var http=new HttpClient(gh);
        var repo=new GitHubRepository(http,Target);
        var entry=new QueueEntry("demo","sample",Spec,Base,DateTimeOffset.UtcNow) { State="review",Branch="poe/x",Pr=new(8,"https://github.com/sample/demo/pull/8"),
            PublishedHead=Built,PublishedRun="build-demo-20260101-0100-abcd" };
        var old=new Pull(5,"https://github.com/sample/demo/pull/5");
        repo.CloseSuperseded(entry,old); repo.CloseSuperseded(entry,old);
        Check(gh.Comments.Count==1 && gh.Comments[0].Contains("Superseded by #8") && gh.Closes==2,"superseded PR gets one comment and is closed idempotently");
        gh.OldState="closed"; int calls=gh.Comments.Count+gh.Closes;
        Check(!repo.CloseSuperseded(entry,old),"unmerged closed predecessor is not counted as merged");
        gh.OldMerged = true;
        Check(repo.CloseSuperseded(entry,old),"previously merged predecessor is reported to the queue");
        Check(gh.Comments.Count+gh.Closes==calls,"an already closed PR is left alone");
        repo.AddLabel(entry,"poe-too-big"); repo.AddLabel(entry,"poe-hold");
        Check(gh.Labels.SequenceEqual(["poe-too-big","poe-hold"]),"labels go to the published PR");
        try { repo.AddLabel(entry,"poe-revise"); throw new Exception("Added an operator-only label"); } catch (ArgumentException) { }
        Check(true,"Poe cannot add operator-only labels");
    }

    sealed class LifecycleService : HttpMessageHandler
    {
        public readonly List<string> Comments=[], Labels=[]; public int Closes; public string OldState="open"; public bool OldMerged;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken cancel) => Task.FromResult(Send(req,cancel));
        protected override HttpResponseMessage Send(HttpRequestMessage req,CancellationToken cancel)
        {
            string path=req.RequestUri!.AbsolutePath["/repos/sample/demo/".Length..], method=req.Method.Method;
            var body=req.Content==null?default:JsonSerializer.Deserialize<JsonElement>(req.Content.ReadAsStringAsync(cancel).Result);
            object output;
            if (method=="GET" && path=="pulls/5") output=new { state=OldState,merged_at=OldMerged ? "2026-11-20T00:00:00Z" : null,head=new { @ref="poe/old" } };
            else if (method=="GET" && path=="issues/5/comments") output=Comments.Select(c=>new { body=c }).ToArray();
            else if (method=="POST" && path=="issues/5/comments") { Comments.Add(body.GetProperty("body").GetString()!); output=new { id=1 }; }
            else if (method=="PATCH" && path=="pulls/5" && body.GetProperty("state").GetString()=="closed") { Closes++; output=new { number=5 }; }
            else if (method=="POST" && path=="issues/8/labels") { Labels.Add(body.GetProperty("labels")[0].GetString()!); output=Array.Empty<object>(); }
            else throw new Exception("Unexpected lifecycle request "+method+" "+path);
            return new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(JsonSerializer.Serialize(output))};
        }
    }

    public sealed class TelegramSink : HttpMessageHandler
    {
        public readonly List<string> Texts=[]; public readonly List<string> Paths=[]; public bool Fail;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken cancel)
        {
            if (req.RequestUri!.Host!="api.telegram.org") throw new Exception("Unexpected alert host");
            if (Fail) throw new HttpRequestException("offline");
            Paths.Add(req.RequestUri.AbsolutePath);
            using var body=JsonDocument.Parse(req.Content!.ReadAsStringAsync(cancel).Result);
            Texts.Add(body.RootElement.GetProperty("text").GetString()!);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent("{\"ok\":true}")});
        }
    }

    sealed class RepoService : HttpMessageHandler
    {
        public int Calls,PrCreated,ReviewPosts; string? reviewBody; public bool Drift,Merged,Held; string? branch;
        public string SpecBody=SpecText;
        protected override HttpResponseMessage Send(HttpRequestMessage req,CancellationToken cancel)
        {
            Calls++;
            if (req.RequestUri!.Host!="api.github.com") throw new Exception("Unexpected host");
            if (req.RequestUri.AbsolutePath=="/user") return new(HttpStatusCode.OK){Content=new StringContent("{\"id\":42}")};
            string path=req.RequestUri.AbsolutePath["/repos/sample/demo/".Length..];
            var body=req.Content==null?default:JsonSerializer.Deserialize<JsonElement>(req.Content.ReadAsStringAsync(cancel).Result);
            var method=req.Method.Method;
            static object Ref(string head) => new { @object=new {sha=head} };
            object Pr()=>new { number=7,head=new {@ref=branch,sha=Drift?Other:Built,repo=new {full_name="sample/demo"}},
                @base=new {@ref="main",repo=new {full_name="sample/demo"}},labels=Held?new[]{new {name="poe-hold"}}:[],state=Merged?"closed":"open",merged_at=Merged?"today":null };
            object output;
            if (path=="git/ref/heads/main") output=Ref(Base);
            else if (path=="contents/"+Spec) output=new {type="file",sha=ProjectFiles.Blob(Encoding.UTF8.GetBytes(SpecBody))};
            else if (path=="git/commits/"+Base || path=="git/commits/"+Built) output=new {tree=new {sha=path.EndsWith(Base)?Tree1:Tree2}};
            else if (path=="git/trees/"+Tree1 || path=="git/trees/"+Tree2)
            {
                var files=new Dictionary<string,string>{{Spec,SpecBody},{"src/result.txt",path.EndsWith(Tree1)?"old":"new"}};
                output=new {truncated=false,tree=files.Select(x=>new {path=x.Key,type="blob",mode="100644",sha=ProjectFiles.Blob(Encoding.UTF8.GetBytes(x.Value)),size=Encoding.UTF8.GetByteCount(x.Value)})};
            }
            else if (path.StartsWith("git/blobs/"))
            {
                string content=new[]{SpecBody,"old","new"}.Single(x=>path.EndsWith(ProjectFiles.Blob(Encoding.UTF8.GetBytes(x))));
                output=new {encoding="base64",content=Convert.ToBase64String(Encoding.UTF8.GetBytes(content))};
            }
            else if (method=="POST" && path=="git/trees" && body.GetProperty("tree")[0].GetProperty("content").GetString()=="new") output=new {sha=Tree2};
            else if (method=="POST" && path=="git/commits" && body.GetProperty("parents")[0].GetString()==Base) output=new {sha=Built};
            else if (path.StartsWith("git/ref/heads/poe/"))
            {
                if (branch==null) return new(HttpStatusCode.NotFound);
                output=Ref(Built);
            }
            else if (method=="POST" && path=="git/refs" && body.GetProperty("sha").GetString()==Built)
            {
                branch=body.GetProperty("ref").GetString()!["refs/heads/".Length..];
                if (!branch.StartsWith("poe/")) throw new Exception("Unexpected publication destination");
                output=Ref(Built);
            }
            else if (path=="pulls" && method=="GET") output=PrCreated==0?Array.Empty<object>():new[]{Pr()};
            else if (path=="pulls" && method=="POST" && body.GetProperty("draft").GetBoolean() && body.GetProperty("head").GetString()==branch)
            { PrCreated++; throw new HttpRequestException("Simulated response loss after creation"); }
            else if (path=="pulls/7/reviews" && method=="POST" && body.GetProperty("commit_id").GetString()==Built)
            {
                ReviewPosts++; reviewBody=body.GetProperty("body").GetString();
                throw new HttpRequestException("Simulated loss after review submission");
            }
            else if (path=="pulls/7/reviews") output=ReviewPosts==0 ? Array.Empty<object>() :
                new[]{new {user=new {id=42},commit_id=Built,body=reviewBody}};
            else if (path=="pulls/7") output=Pr();
            else if (path=="compare/main..."+Built) output=new {merge_base_commit=new {sha=Base}};
            else throw new Exception("Unexpected fixture request "+method+" "+path);
            return new(HttpStatusCode.OK){Content=new StringContent(JsonSerializer.Serialize(output))};
        }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken cancel) =>
            Task.FromResult(Send(req,cancel));
    }
}
