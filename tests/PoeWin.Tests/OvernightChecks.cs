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
    const string ExtraText = "---\npoe: ready\npoe-plan: required\npoe-priority: 5\n---\nExtra spec";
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
        Check(handler.ReviewBody?.Contains("\nIndependent Claude review of ")==true && !handler.ReviewBody.Contains("same provider"),
            "a Claude verdict on Codex work is published as an independent review");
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
        MultiTarget(state,Check);
        FailedTargetIsolation(state,Check);
        RateLimitedAttempts(state,Check);
        PlanApproval(state,Check);
        PlanText(state,Check);
        ProviderEnrollment(state,Check);
        CodexAuthorStopInPipeline(state,Check);
        AntigravityMalformedStartup(state,Check);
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
        // #72: an API key, a Codex home or an endpoint set for the host never reaches the author's CLI.
        string[] inherited=["CODEX_HOME","OPENAI_BASE_URL","CODEX_API_KEY","OPENAI_API_KEY","OPENAI_ORG_ID"];
        foreach (string name in inherited) Environment.SetEnvironmentVariable(name,name=="CODEX_HOME" ? Path.Combine(Path.GetTempPath(),"poe-codex-home-elsewhere") : "fixture-"+name);
        try
        {
            foreach (string role in new[]{"Author","Reviewer"})
            {
                using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(15));
                string output=SubscriptionCli.Invoke(role,Environment.ProcessPath!,"fixture prompt",timeout.Token).GetAwaiter().GetResult();
                Check(output=="fixture result",role+" native CLI adapter with an offline executable");
            }
            using (var captured=System.Text.Json.JsonDocument.Parse(typeof(OvernightChecks).Assembly.GetManifestResourceStream("codex-author-evidence")!))
                Check(captured.RootElement.GetProperty("version").GetString()==SubscriptionCli.AuditedCodexVersion &&
                    captured.RootElement.GetProperty("arguments").EnumerateArray().Select(a=>a.GetString()).SequenceEqual(SubscriptionCli.CodexAuthorArguments("<output>")),
                    "Codex author runs the build and the exact argument list that the offline Windows capture ran");
            Check(true,"Codex author runs the audited 0.174.0 vector with no CODEX_ or OPENAI_ variable, CODEX_API_KEY included (the stub refuses anything else)");
            // The installed build is checked before the turn: a different or unreadable version stops before exec starts.
            string launches=Path.Combine(Path.GetTempPath(),"poe-stub-launches-"+Guid.NewGuid().ToString("N"));
            Environment.SetEnvironmentVariable("POE_STUB_LAUNCHES",launches);
            foreach (var (printed,expected) in new[]{("codex-cli 0.173.0","version:0.173.0"),("codex-cli 0.175.0-alpha.1","version:0.175.0-alpha.1"),("not a version","version"),("","version")})
            {
                Environment.SetEnvironmentVariable("POE_STUB_CODEX_VERSION",printed=="" ? "<exit 1>" : printed);
                using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(15));
                try { SubscriptionCli.Invoke("Author",Environment.ProcessPath!,"fixture prompt",timeout.Token).GetAwaiter().GetResult(); throw new Exception("Unaudited Codex ran: "+printed); }
                catch (ProviderStop refused) { Check(refused is {Provider:"codex",Status:"setup"} && refused.Reason==expected && !File.Exists(launches),
                    $"Codex author stops before exec when the installed build reports '{printed}' ({expected})"); }
            }
            Environment.SetEnvironmentVariable("POE_STUB_CODEX_VERSION",null);
            using (var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(15)))
                Check(SubscriptionCli.Invoke("Author",Environment.ProcessPath!,"fixture prompt",timeout.Token).GetAwaiter().GetResult()=="fixture result" && File.Exists(launches),
                    "Codex author runs exec once the installed build reports 0.174.0");
            File.Delete(launches);
        }
        finally { foreach (string name in inherited.Append("POE_STUB_LAUNCHES").Append("POE_STUB_CODEX_VERSION")) Environment.SetEnvironmentVariable(name,null); }
        CodexAuthorPolicyChecks(Check);
    }

    static void MultiTarget(string home,Action<bool,string> Check)
    {
        var state=Directory.CreateDirectory(Path.Combine(home,"multi","state")).FullName;
        var targets=new[]{Target with {Repository="sample/alpha"},Target with {Repository="sample/beta"}};
        using var alpha=new RepoService(targets[0].Repository,false) {SpecBody=SpecText.Replace("priority: 1","priority: 3"), ExtraSpec=true};
        using var beta=new RepoService(targets[1].Repository,false);
        using var first=new HttpClient(alpha); using var second=new HttpClient(beta);
        var pipelines=new[]{new Pipeline(state,targets[0],new GitHubRepository(first,targets[0]),new Jobs()),
            new Pipeline(state,targets[1],new GitHubRepository(second,targets[1]),new Jobs())};
        var sink=new TelegramSink();
        var notifier=new Notifier(state,sink,new("123456:"+new string('T',35),"-1001"));
        var queue=new QueueStore(state);
        Check(new Coordinator(state,pipelines,notifier).Run(TargetCatalog.MaxUnits(state))==4,"four units per activation across all targets");
        string[] jobs=File.ReadLines(Path.Combine(state,"ledger.jsonl")).Select(line=>{
            using var row=JsonDocument.Parse(line);
            return row.RootElement.GetProperty("repo").GetString()+"/"+row.RootElement.GetProperty("job").GetString();
        }).ToArray();
        Check(jobs.SequenceEqual(["beta/build","beta/review","alpha/build","alpha/review"]) &&
            queue.Read().Values.Any(e=>e.Spec=="specs/extra.md" && e.State=="ready"),"higher priority builds first, review beats build, and remaining work waits");
        string replay=Directory.CreateDirectory(Path.Combine(home,"multi-replay","state")).FullName;
        TwoTargetReplay(replay,targets,_ => new Jobs());
        Check(true,"the two-target overnight drill reconciles lost draft and review replies without duplicates");
        Check(new RunStore(replay).Rows().Any(row=>row.GetProperty("agent").GetString()=="publisher" &&
            row.GetProperty("pr_opened").ValueKind==JsonValueKind.True),"first publication reconciliation records an opened PR");
        var report=new OperatorReports(state).Triage();
        Check(report.Contains("sample/alpha") && report.Contains("sample/beta"),"triage groups multiple repository names");

        const string digest="cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc";
        queue.Apply("sample/alpha","specs/extra.md","planned",digest);
        var betaEntry=queue.Read()["beta:"+Spec];
        const string run="build-beta-20261201-0900-1234";
        queue.Apply("sample/beta",Spec,"revise");
        queue.Apply("sample/beta",Spec,"claim",run);
        queue.Apply("sample/beta",Spec,"tested",run,betaEntry.Branch!,Built);
        string controls=Directory.CreateDirectory(Path.Combine(home,"multi","operator-controls")).FullName;
        File.WriteAllText(Path.Combine(controls,"approve-plan-"+digest),"");
        Check(new Coordinator(state,pipelines.Reverse().ToArray(),notifier).Run(1)==1 &&
            queue.Read()["alpha:specs/extra.md"].PlanApproved && queue.Read()["beta:"+Spec].State=="review",
            "plan click applies to another target even when reconciliation consumes the only unit");
        Check(new RunStore(state).Rows().Any(row=>row.GetProperty("agent").GetString()=="publisher" &&
            row.GetProperty("repo").GetString()=="beta" && row.GetProperty("pr_opened").ValueKind==JsonValueKind.False),
            "reconciling a revision records that the PR already existed");
        // Both targets now have work, but a review takes precedence over any pending build.
        var alphaEntry=queue.Read()["alpha:"+Spec];
        const string secondRun="build-alpha-20261201-0900-1235";
        queue.Apply("sample/alpha",Spec,"revise");
        queue.Apply("sample/alpha",Spec,"claim",secondRun);
        queue.Apply("sample/alpha",Spec,"tested",secondRun,alphaEntry.Branch!,Built);
        queue.Apply("sample/alpha",Spec,"published",secondRun,alphaEntry.Branch!,Built,"7");
        Check(new Coordinator(state,pipelines,notifier).Run(1)==1 && queue.Read()["beta:"+Spec].State=="awaiting_human" &&
            queue.Read()["alpha:"+Spec].State=="review","oldest cross-repo review is selected");

        var failState=Directory.CreateDirectory(Path.Combine(home,"skip","state")).FullName;
        alpha.Inaccessible=true;
        var remaining=new[]{new Pipeline(failState,targets[0],new GitHubRepository(first,targets[0]),new Jobs()),
            new Pipeline(failState,targets[1],new GitHubRepository(second,targets[1]),new Jobs())};
        // A pending claim in the now-inaccessible repository may survive an outage.
        var recover=new QueueStore(failState);
        recover.Apply("sample/alpha",Spec,"ready",Base);
        recover.Apply("sample/alpha",Spec,"claim","build-alpha-20261122-0100-abcd");
        recover.Apply("sample/alpha",Spec,"tested","build-alpha-20261122-0100-abcd","poe/pending",Built);
        int before=alpha.Calls;
        Check(new Coordinator(failState,remaining,notifier).Run(1)==1 && alpha.Calls==before+1 &&
            recover.Read().Values.Any(e=>e.Repo=="beta" && e.State=="review") &&
            sink.Texts.Any(t=>t.Contains("sample/alpha")), "inaccessible target is probed once and alerted; other target builds");
        new OperatorReports(failState).Health(new FakeNet(),notifier,(true,90));
        Check(File.ReadAllText(Path.Combine(failState,"health.json")).Contains("Inaccessible repositories: sample/alpha"),"health records unavailable target");

        var limitedState=Directory.CreateDirectory(Path.Combine(home,"limited","state")).FullName;
        alpha.Inaccessible=false; alpha.ContentsDenied=true;
        var limited=new[]{new Pipeline(limitedState,targets[0],new GitHubRepository(first,targets[0]),new Jobs()),
            new Pipeline(limitedState,targets[1],new GitHubRepository(second,targets[1]),new Jobs())};
        Check(new Coordinator(limitedState,limited,notifier).Run(2)==2 &&
            new QueueStore(limitedState).Read().Single().Value.State=="awaiting_human",
            "metadata-only access does not block another repository");
        alpha.ContentsDenied=false;

        var ownerState=Directory.CreateDirectory(Path.Combine(home,"owners","state")).FullName;
        var ownerQueue=new QueueStore(ownerState);
        ownerQueue.Apply("previous/alpha",Spec,"ready",Base);
        try { ownerQueue.CheckRepositoryOwner("sample/alpha"); throw new Exception("Accepted reused short repository name"); }
        catch (QueueOwnerConflict) { }
        var renamed=new[]{new Pipeline(ownerState,targets[0],new GitHubRepository(first,targets[0]),new Jobs()),
            new Pipeline(ownerState,targets[1],new GitHubRepository(second,targets[1]),new Jobs())};
        before=alpha.Calls;
        Check(new Coordinator(ownerState,renamed,notifier).Run(1)==1 && alpha.Calls==before &&
            ownerQueue.Read()["alpha:"+Spec].Owner=="previous" && ownerQueue.Read()["beta:"+Spec].State=="review" &&
            sink.Texts.Any(t=>t.Contains("Restore that target")),"replacing an owner preserves queue history and other targets still work");

        File.WriteAllText(Path.Combine(failState,"target-access.json"),JsonSerializer.Serialize(new[]{"sample/legacy"}));
        new OperatorReports(failState).Health(new FakeNet(),notifier,(true,90));
        Check(File.ReadAllText(Path.Combine(failState,"health.json")).Contains("Inaccessible repositories: sample/legacy"),
            "health retains access diagnostics from the previous array format");
        new OperatorReports(ownerState).Health(new FakeNet(),notifier,(true,90));
        using (var health=JsonDocument.Parse(File.ReadAllText(Path.Combine(ownerState,"health.json"))))
            Check(health.RootElement.GetProperty("issue").GetString()=="Queue owner conflicts: sample/alpha",
                "queue ownership conflicts are reported separately from repository access");

        beta.Inaccessible=true;
        new Coordinator(ownerState,renamed,notifier).Run(1);
        new OperatorReports(ownerState).Health(new FakeNet(),notifier,(true,90));
        using (var combined=JsonDocument.Parse(File.ReadAllText(Path.Combine(ownerState,"health.json"))))
            Check(combined.RootElement.GetProperty("issue").GetString()=="Inaccessible repositories: sample/beta; Queue owner conflicts: sample/alpha",
                "publisher access and ownership faults coexist with their own repository names");
        beta.Inaccessible=false;

        Directory.CreateDirectory(Path.Combine(home,"multi","operator-view"));
        new RunStore(state).ExportOverview();
        using (var overview=JsonDocument.Parse(File.ReadAllText(Path.Combine(home,"multi","operator-view","overview.json"))))
            Check(overview.RootElement.GetProperty("runs").EnumerateArray().All(r=>r.GetProperty("repo").GetString() is "alpha" or "beta"),
                "every exported run carries its repository");
        string old=Path.Combine(state,"target.json"), dir=Path.Combine(state,"targets");
        File.WriteAllText(old,JsonSerializer.Serialize(targets[0]));
        Check(TargetCatalog.Load(state).Single().Key=="default" && File.Exists(old),"legacy target loads as default without rewriting");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir,"one.json"),JsonSerializer.Serialize(targets[0]));
        File.WriteAllText(Path.Combine(dir,"two.json"),JsonSerializer.Serialize(targets[1] with {Repository="another/ALPHA"}));
        try { TargetCatalog.Load(state); throw new Exception("Accepted ambiguous repo keys"); } catch (InvalidDataException) { }
        Check(true,"same repo name under two owners is refused");
        File.WriteAllText(Path.Combine(dir,"two.json"),JsonSerializer.Serialize(targets[1]));
        Check(TargetCatalog.Load(state).Count==2,"configured generation supersedes legacy file");
        Directory.Move(dir,dir+".previous");
        Check(TargetCatalog.Load(state).Single().Key=="default","a stray targets.previous cannot replace the documented legacy target");
        File.Delete(old);
        try { TargetCatalog.Load(state); throw new Exception("Selected unregistered targets.previous"); }
        catch (FileNotFoundException) { }
        Check(true,"a stray targets.previous is never trusted as the only configuration");
        Directory.Move(dir+".previous",dir);
        for (int n=2;n<9;n++)
            File.WriteAllText(Path.Combine(dir,$"target-{n}.json"),JsonSerializer.Serialize(targets[0] with {Repository=$"sample/test-{n}"}));
        try { TargetCatalog.Load(state); throw new Exception("Accepted nine targets"); } catch (InvalidDataException) { }
        var pending=Directory.CreateDirectory(Path.Combine(state,"overnight-rollback"));
        try { TargetCatalog.Load(state); throw new Exception("Accepted partially activated enrollment"); }
        catch (InvalidDataException ex) when(ex.Message.Contains("Incomplete overnight enrollment",StringComparison.Ordinal)) { }
        Check(true,"coordinator refuses an interrupted target and publisher activation");
        pending.Delete();
        var roles=Path.Combine(state,"overnight-roles-pending");
        File.WriteAllText(roles,"");
        try { TargetCatalog.Load(state); throw new Exception("Accepted partially registered role tasks"); }
        catch (InvalidDataException ex) when(ex.Message.Contains("Incomplete overnight enrollment",StringComparison.Ordinal)) { }
        File.Delete(roles);
        Check(true,"overnight remains held after a partial role registration");
        var config=Path.Combine(state,"overnight.json");
        File.WriteAllText(config,"{\"MaxUnitsPerRun\":16}");
        Check(TargetCatalog.MaxUnits(state)==16,"configured cap loads");
        File.WriteAllText(config,"{\"MaxUnitsPerRun\":17}");
        try { TargetCatalog.MaxUnits(state); throw new Exception("Accepted excessive cap"); } catch (InvalidDataException) { }
    }

    static void FailedTargetIsolation(string home, Action<bool,string> check)
    {
        var alpha = Target with { Repository="sample/alpha" };
        var beta = Target with { Repository="sample/beta" };
        foreach (string fault in new[]{"test","tree","reconcile","cancel","cancel-after-failure"})
        {
            string state = Directory.CreateDirectory(Path.Combine(home,"target-"+fault,"state")).FullName;
            var queue = new QueueStore(state);
            using var a = new RepoService(alpha.Repository,false) { UnsupportedEntry=fault is "tree" or "cancel-after-failure", ForeignRef=fault=="reconcile" };
            using var b = new RepoService(beta.Repository,false) { SpecBody=SpecText.Replace("priority: 1","priority: 3") };
            using var httpA = new HttpClient(a);
            using var httpB = new HttpClient(b);
            var jobsA = new Jobs { FailTest=fault=="test" };
            var jobsB = new Jobs();
            using var sink = new TelegramSink();
            var notify = new Notifier(state,sink,new("123456:"+new string('T',35),"-1001"));
            var night = new Coordinator(state,[
                new Pipeline(state,alpha,new GitHubRepository(httpA,alpha),jobsA),
                new Pipeline(state,beta,new GitHubRepository(httpB,beta),jobsB)],notify);
            if (fault is "cancel" or "cancel-after-failure")
            {
                var store = new RunStore(state);
                (fault=="cancel" ? jobsA : jobsB).ReviewAction = () => File.WriteAllText(store.CancelPath(store.Current()!.Id),"");
                try { night.Run(4); throw new Exception("Operator cancellation was swallowed"); }
                catch (OperationCanceledException) { }
                if (fault=="cancel") check(b.PrCreated==0 && sink.Texts.Count==0,"operator cancellation stops the entire activation");
                else check(b.PrCreated==1 && sink.Texts.Count==1 && sink.Texts[0].Contains(alpha.Repository),
                    "operator cancellation preserves the earlier failed-target alert and original cancellation");
                continue;
            }
            if (fault=="reconcile")
            {
                const string run = "build-alpha-20261122-0100-abcd";
                queue.Apply(alpha.Repository,Spec,"ready",ProjectFiles.Blob(Encoding.UTF8.GetBytes(SpecText)));
                queue.Apply(alpha.Repository,Spec,"claim",run);
                queue.Apply(alpha.Repository,Spec,"tested",run,"poe/pending",Built);
            }
            try { night.Run(2); throw new Exception("Activation succeeded with a failed target: "+fault); }
            catch (ActivationFailure ex) when (ex.Message.Contains(alpha.Repository,StringComparison.Ordinal)) { }
            check(queue.Read()["beta:"+Spec].State=="review" && b.PrCreated==1 && b.ReviewPosts==0 &&
                sink.Texts.Count==1 && sink.Texts[0].Contains(alpha.Repository),
                fault+" failure counts one unit, alerts once for alpha, and beta builds in the same activation");
            if (fault=="test") check(queue.Read()["alpha:"+Spec].Attempts==1,"failed target retains its build attempt");
            if (fault=="reconcile") check(queue.Read()["alpha:"+Spec].PublishIntent?.Head==Built,
                "foreign branch head leaves the original tested intent pending");
        }
    }

    static void RateLimitedAttempts(string home,Action<bool,string> check)
    {
        foreach (bool plan in new[]{false,true})
        {
            string state=Directory.CreateDirectory(Path.Combine(home,plan ? "throttled-plan" : "throttled-build")).FullName;
            using var github=new RepoService(loseReplies:false) { RateLimitedPath=plan ? "contents/"+Spec : "git/trees" };
            if (plan) github.SpecBody=SpecText.Replace("poe-priority: 1","poe-plan: required");
            using var client=new HttpClient(github);
            var queue=new QueueStore(state);
            var pipe=new Pipeline(state,Target,new GitHubRepository(client,Target),new Jobs());
            for (int night=0;night<QueueStore.MaxAttempts;night++)
            {
                try {pipe.Tick();throw new Exception("Expected GitHub rate limit");}
                catch (GitHubRateLimit) { }
            }
            var entry=queue.Read().Single().Value;
            check(entry.State=="ready" && entry.Attempts==0 && entry.PlanFailures==0,
                (plan ? "planning" : "building")+" retains every attempt across repeated GitHub throttling");
            github.RateLimitedPath=null;
            check(pipe.Tick() && queue.Read().Single().Value.State==(plan ? "awaiting_plan" : "review"),
                (plan ? "planning" : "building")+" resumes after GitHub throttling clears");
        }
    }

    // The same malformed stream line from the real Antigravity adapter, through a real build. Before a valid init the CLI
    // does not speak the protocol: the provider is deferred and the job keeps its attempt. After a valid init the prompt is
    // in play: the turn fails and the attempt is used.
    static void AntigravityMalformedStartup(string root,Action<bool,string> check)
    {
        var home=Directory.CreateDirectory(Path.Combine(root,"antigravity-malformed")).FullName;
        string executable=AntigravityChecks.StubExecutable(home);
        // Each case: the stub's output, then the provider stop it must produce (null: the turn fails and uses the attempt).
        foreach (var (prompt,stopStatus) in new (string,string?)[]{("malformed-early","setup"),("malformed",null),
            ("bad-utf8-early","setup"),("bad-utf8-early-signin","auth"),("bad-utf8",null),("oversized","setup"),("oversized-late",null),
            ("error-then-malformed","setup"),("error-then-malformed-signin","auth"),("error-then-malformed-quota","limit"),
            ("flag-error","setup"),("flag-error-trailing","setup"),("error-then-oversized-signin","auth"),("error-then-oversized-quota","limit")})
        {
            bool beforeInit=stopStatus!=null;
            string state=Directory.CreateDirectory(Path.Combine(home,prompt)).FullName;
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(40));
            var jobs=new Jobs { AuthorProvider="antigravity", AuthorCall=() =>
            {
                SubscriptionCli.Invoke("Author",executable,prompt,timeout.Token,"antigravity").GetAwaiter().GetResult();
                throw new Exception("The malformed stream produced an answer");
            } };
            using var handler=new RepoService();
            using var http=new HttpClient(handler);
            var pipe=new Pipeline(state,Target,new GitHubRepository(http,Target),jobs);
            Exception? stopped=null;
            try { pipe.Tick(); } catch (Exception e) { stopped=e; }
            var entry=new QueueStore(state).Read().Single().Value;
            var ledger=new RunStore(state).Rows().Last();
            string status=ledger.GetProperty("status").GetString()!;
            string seen=$"{stopped?.GetType().Name}{(stopped is ProviderStop p ? "/"+p.Status : "")}, attempts {entry.Attempts}, {entry.State}, ledger {status}";
            if (beforeInit)
            {
                check(stopped is ProviderStop { Provider:"antigravity" } stop && stop.Status==stopStatus && (stopStatus!="setup" || stop.Reason=="protocol") &&
                    entry.Attempts==0 && entry.State=="ready" && ProviderStop.Blocked(state,"antigravity")==stopStatus && status==stopStatus &&
                    !pipe.Tick() && jobs.Authors==1,
                    prompt=="malformed-early" ? "malformed line before init defers Antigravity and the job keeps its attempt ("+seen+")"
                        : $"Antigravity {prompt}: {stopStatus} stop, the job keeps its attempt ({seen})");
            }
            else
            {
                check(stopped is InvalidDataException && stopped is not ProviderStop && entry.Attempts==1 &&
                    ProviderStop.Blocked(state,"antigravity")==null && status=="fail",
                    prompt=="malformed" ? "the same malformed line after init fails the turn and uses the attempt ("+seen+")"
                        : $"Antigravity {prompt}: the turn fails and uses the attempt ({seen})");
            }
        }
    }

    // #72: a Codex author refusal relayed by the coordinator defers Codex and keeps the spec's attempts.
    static void CodexAuthorStopInPipeline(string root,Action<bool,string> check)
    {
        string state=Directory.CreateDirectory(Path.Combine(root,"codex-author-stop","state")).FullName;
        var jobs=new Jobs();
        using var handler=new RepoService();
        using var http=new HttpClient(handler);
        var pipe=new Pipeline(state,Target,new GitHubRepository(http,Target),jobs);
        foreach (string reason in new[]{"policy:codex.home_env_file","version:0.173.0"})
        {
            jobs.AuthorStop=AgentRole.RelayedStop("Author","codex",new AgentAnswer(false,"setup",reason));
            int authored=jobs.Authors;
            try { pipe.Tick(); throw new Exception("Codex author refusal was lost"); } catch (ProviderStop stop) when (stop is {Provider:"codex",Status:"setup"}) { }
            check(jobs.Authors==authored+1 && new QueueStore(state).Read().Single().Value.Attempts==0 && ProviderStop.Blocked(state,"codex")=="setup" &&
                !pipe.Tick() && jobs.Authors==authored+1 && File.ReadAllText(Path.Combine(state,"setup-codex")).Split('\n')[1]==reason,
                $"a relayed Codex author {reason.Split(':')[0]} refusal defers Codex, records {reason} and uses no build attempt");
            File.Delete(Path.Combine(state,"setup-codex"));
        }
    }

    static void ProviderEnrollment(string root,Action<bool,string> check)
    {
        var home=Directory.CreateDirectory(Path.Combine(root,"provider-enrollment")).FullName;
        string state=Directory.CreateDirectory(Path.Combine(home,"state")).FullName;
        string Role(string role) => Path.Combine(Directory.CreateDirectory(Path.Combine(home,"agent-"+role)).FullName,"role.json");
        File.WriteAllText(Role("Author"),"""{ "Sid":"user-a", "Executable":"missing.exe" }""");
        File.WriteAllText(Role("Reviewer"),"""{ "Sid":"user-b", "Executable":"missing.exe" }""");
        check(AgentRole.Read(home,"Author").Provider=="codex" && AgentRole.Read(home,"Reviewer").Provider=="claude",
            "legacy role enrollment selects Codex and Claude");
        foreach (var (role,provider) in new[]{("Author","claude"),("Reviewer","codex"),("Author","typo"),("../Author","antigravity")})
        {
            try { AgentRole.ProviderFor(role,provider); throw new Exception("Accepted invalid role/provider"); }
            catch (InvalidDataException) { }
        }
        foreach (string role in new[]{"Author","Reviewer"})
            File.WriteAllText(Role(role),JsonSerializer.Serialize(new AgentRole(role,"missing.exe","antigravity")));
        var jobs=new Jobs { AuthorProvider=AgentRole.Read(home,"Author").Provider!, ReviewerProvider=AgentRole.Read(home,"Reviewer").Provider! };
        using var handler=new RepoService();
        using var http=new HttpClient(handler);
        var pipe=new Pipeline(state,Target,new GitHubRepository(http,Target),jobs);
        new ProviderStop("codex","auth").Record(state);
        new ProviderStop("claude","auth").Record(state);
        jobs.AuthorStop=new ProviderStop("antigravity","auth");
        try { pipe.Tick(); throw new Exception("Author login stop was lost"); } catch (ProviderStop stop) when (stop.Provider=="antigravity") { }
        check(jobs.Authors==1 && !pipe.Tick() && File.Exists(Path.Combine(state,"auth-antigravity")),
            "Antigravity signs in under its own hold and other subscriptions do not block it");
        var reports=new OperatorReports(state);
        new ProviderStop("antigravity","limit").Record(state);
        reports.Health(new FakeNet(),power:(true,100));
        using(var report=JsonDocument.Parse(File.ReadAllText(Path.Combine(state,"health.json"))))
        {
            var health=report.RootElement;
            check(health.GetProperty("role_providers").GetProperty("author").GetString()=="antigravity" &&
                health.GetProperty("role_providers").GetProperty("reviewer").GetString()=="antigravity" &&
                health.GetProperty("auth").GetProperty("antigravity").GetString()=="auth" &&
                health.GetProperty("limits").GetProperty("antigravity_until").GetString()!=null &&
                health.GetProperty("versions").GetProperty("antigravity").GetString()=="missing" &&
                health.GetProperty("versions").GetProperty("claude").GetString()=="not configured" &&
                reports.Triage().Contains("antigravity limited until") && reports.Triage().Contains("antigravity subscription: auth"),
                "health and triage attribute the agent versions, limit and authentication to Antigravity");
        }
        File.Delete(Path.Combine(state,"auth-antigravity")); File.Delete(Path.Combine(state,"limit-antigravity"));

        // A CLI, profile or protocol mismatch defers the provider. The spec keeps its attempts.
        var sink=new TelegramSink();
        var alerted=new Pipeline(state,Target,new GitHubRepository(http,Target),jobs,new Notifier(state,sink,new("123456:"+new string('T',35),"-1001")));
        jobs.AuthorStop=new ProviderStop("antigravity","setup","profile:.gemini/config/hooks.json");
        int authored=jobs.Authors;
        try { alerted.Tick(); throw new Exception("Setup stop was lost"); } catch (ProviderStop stop) when (stop.Status=="setup") { }
        check(jobs.Authors==authored+1 && new QueueStore(state).Read().Single().Value.Attempts==0 && !alerted.Tick() && jobs.Authors==authored+1 &&
            ProviderStop.Blocked(state,"antigravity")=="setup","an Antigravity setup stop defers the provider without using a build attempt");
        check(sink.Texts.Count==1 && sink.Texts[0].Contains("antigravity setup check failed") && sink.Texts[0].Contains("provider-check") &&
            !sink.Texts[0].Contains("hooks"),"the setup alert carries fixed text and never the profile entry");
        string setupFile=Path.Combine(state,"setup-antigravity");
        check(File.ReadAllText(setupFile).Split('\n') is [_,"profile:.gemini/config/hooks.json"] &&
            new RunStore(state).Rows().Any(row=>row.GetProperty("status").GetString()=="setup" &&
                row.GetProperty("summary").GetString()!.Contains(".gemini/config/hooks.json")),
            "the local ledger and deferral record name the refused profile entry");
        reports.Health(new FakeNet(),power:(true,100));
        using(var report=JsonDocument.Parse(File.ReadAllText(Path.Combine(state,"health.json"))))
            check(report.RootElement.GetProperty("auth").GetProperty("antigravity").GetString()=="setup" &&
                reports.Triage().Contains("antigravity setup check failed"),"health and triage report the setup deferral");
        File.WriteAllText(setupFile,DateTimeOffset.UtcNow.AddMinutes(-1).ToString("O")+"\nprofile");
        bool expired=ProviderStop.Blocked(state,"antigravity")==null;
        File.WriteAllText(setupFile,"not a time");
        check(expired && ProviderStop.Blocked(state,"antigravity")=="setup","a setup deferral expires on its own and an unreadable one still defers");
        check(ProviderStop.SafeReason("profile:../../secret")=="profile" && ProviderStop.SafeReason("profile:a b")=="profile" &&
            ProviderStop.SafeReason("profile:"+new string('a',121))=="profile" && ProviderStop.SafeReason("profile:.gemini//x")=="profile" &&
            ProviderStop.SafeReason("init-model:extra")=="init-model" && ProviderStop.SafeReason("<b>urgent</b>")=="unknown" &&
            ProviderStop.SafeReason(null)=="unknown" && new ProviderStop("antigravity","setup","made up").Reason=="unknown" &&
            new ProviderStop("codex","auth","profile:x").Reason==null && new ProviderStop("codex","auth").Message=="codex subscription auth",
            "a setup reason from the agent account is reduced to a known code and a plain entry name");

        // The operator's check sends one turn through the role, records a stop and clears the deferral on success.
        var said=new StringWriter();
        int Probe(Func<string,string,CancellationToken,Task<string>> request) => ProviderCheck.Run(home,state,"Reviewer",request,said).GetAwaiter().GetResult();
        File.Delete(setupFile);
        bool refusedCheck=Probe((_,_,_)=>throw new ProviderStop("antigravity","setup","init-permissions"))==1 &&
            ProviderStop.Blocked(state,"antigravity")=="setup" && said.ToString().Contains("strict permissions");
        bool brokenCheck=Probe((_,_,_)=>throw new InvalidOperationException("Reviewer CLI did not complete"))==1 &&
            Probe((_,_,_)=>Task.FromResult(" "))==1 && ProviderStop.Blocked(state,"antigravity")=="setup";
        // Both roles use Antigravity here, so both must complete a turn before the deferral clears.
        var asked=new List<string>();
        bool oneRole=Probe((role,_,_)=>{ asked.Add(role); return Task.FromResult(role=="Reviewer" ? "READY" : ""); })==1 &&
            asked is ["Reviewer","Author"] && ProviderStop.Blocked(state,"antigravity")=="setup";
        asked.Clear();
        bool passedCheck=oneRole && Probe((role,prompt,_)=>{ asked.Add(role); return Task.FromResult(prompt==ProviderCheck.Prompt ? "READY" : ""); })==0 &&
            asked is ["Reviewer","Author"] && ProviderStop.Blocked(state,"antigravity")==null;
        bool signIn=Probe((_,_,_)=>throw new ProviderStop("antigravity","auth"))==1 && ProviderStop.Blocked(state,"antigravity")=="auth" &&
            said.ToString().Contains("login-restored antigravity");
        File.Delete(Path.Combine(state,"auth-antigravity"));
        check(refusedCheck && brokenCheck && passedCheck && signIn,
            "provider-check records a stop, leaves a deferral in place on failure and clears it once every role on the provider completes a turn");

        jobs.AuthorStop=null;
        try { pipe.Tick(); throw new Exception("Expected lost draft response"); } catch (HttpRequestException) { }
        check(pipe.Tick(),"Antigravity draft recovers while Codex and Claude are held");
        new ProviderStop("antigravity","limit").Record(state);
        check(!pipe.Tick() && jobs.Reviews==0,"Antigravity review respects its own subscription limit");
        File.Delete(Path.Combine(state,"limit-antigravity"));
        // A setup stop in review defers the reviewer's provider and uses no review attempt.
        jobs.ReviewAction=()=>throw new ProviderStop("antigravity","setup","init-permissions");
        try { pipe.Tick(); throw new Exception("Review setup stop was lost"); } catch (ProviderStop stop) when (stop.Status=="setup") { }
        var waiting=new QueueStore(state).Read().Single().Value;
        check(waiting.State=="review" && waiting.ReviewFailures==0 && handler.ReviewPosts==0 && !pipe.Tick() &&
            ProviderStop.Blocked(state,"antigravity")=="setup","an Antigravity setup stop in review uses no review attempt and publishes nothing");
        File.Delete(Path.Combine(state,"setup-antigravity")); jobs.ReviewAction=null; jobs.Reviews=0;
        File.WriteAllText(Path.Combine(state,"limit-antigravity"),DateTimeOffset.UtcNow.AddMinutes(-1).ToString("O")+"\nextra");
        check(ProviderStop.Blocked(state,"antigravity")=="limit","a limit file with unexpected content still defers the provider");
        File.Delete(Path.Combine(state,"limit-antigravity"));
        // The author is re-enrolled before the review. The ledger still says Antigravity built this branch.
        jobs.AuthorProvider="codex";
        try { pipe.Tick(); throw new Exception("Expected lost review response"); } catch (HttpRequestException) { }
        check(jobs.Reviews==1 && handler.ReviewBody?.Contains("\nAntigravity review of ")==true &&
            handler.ReviewBody.Contains("not an independent review") && !handler.ReviewBody.Contains("Independent"),
            "a verdict from the provider that built the branch names the reviewer and is not published as independent");
        File.Delete(Path.Combine(state,"auth-claude")); jobs.ReviewerProvider="claude";
        check(pipe.Tick() && handler.ReviewPosts==1 && jobs.Reviews==1,"re-enrollment preserves the original reviewer and wording for durable verdict replay");
        jobs.AuthorProvider="antigravity";
        bool Attributed(string job) => new RunStore(state).Rows().Any(row=>row.GetProperty("job").GetString()==job &&
            row.GetProperty("agent").GetString()=="antigravity");
        check(Attributed("build") && Attributed("review"),"build and review ledger retain the actual provider after recovery");

        handler.SpecBody="""
            ---
            poe: ready
            poe-plan: required
            ---
            Replace old with new.
            """;
        check(pipe.Tick() && Attributed("plan"),"planning uses the configured author provider");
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

    static void PlanText(string home,Action<bool,string> Check)
    {
        using var handler=new RepoService { SpecBody="---\npoe: ready\npoe-plan: required\n---\nReplace old with new." };
        using var http=new HttpClient(handler);
        foreach (var (name,text,shown) in new[] { ("hidden","Replace old\u3164with new",false), ("emoji","\u26A0\uFE0F 1\uFE0F\u20E3 Replace old with new",true) })
        {
            string state=Directory.CreateDirectory(Path.Combine(home,"plan-text-"+name)).FullName;
            var pipeline=new Pipeline(state,Target,new GitHubRepository(http,Target),new Jobs { PlanReply=text });
            string? refusal=null;
            try { pipeline.Tick(); } catch (InvalidDataException e) { refusal=e.Message; }
            var entry=new QueueStore(state).Read().Single().Value;
            Check(shown ? refusal==null && entry.State=="awaiting_plan" && File.ReadAllText(Pipeline.PlanPath(state,entry.PlanSha!))==text
                : refusal?.EndsWith("characters of visible text")==true && entry.State=="ready" && entry.PlanFailures==1 && entry.PlanSha==null,
                shown ? "a plan with ordinary emoji reaches the operator" : "a plan with a character that shows nothing never reaches the operator");
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public static void NativeScheduledDrill()
    {
        string home=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"PoeWin");
        string state=Path.Combine(home,"state");
        string password=WorkerPassword.Read(Console.OpenStandardInput());
        var configured=TargetCatalog.Load(state).Values.ToArray();
        string phase=Path.Combine(state,"drill-phase");
        File.WriteAllText(phase,"coordinator entered");
        try { TwoTargetReplay(state,configured,t => new NativeJobs(home,password,t)); }
        catch (Exception ex)
        {
            string result=(ex as RepositoryTestFailure)?.WorkerResult ?? $"0x{ex.HResult:X8}";
            File.WriteAllText(phase,$"coordinator failed {ex.GetType().Name}: {result}");
            throw;
        }
        File.WriteAllText(phase,"verified both repositories and publication replay");
    }

    static void TwoTargetReplay(string state,Target[] configured,Func<Target,IOvernightJobs> jobs)
    {
        if (configured.Length!=2) throw new Exception("Expected two offline target configs");
        using var first=new RepoService(configured[0].Repository,true);
        using var second=new RepoService(configured[1].Repository,false);
        using var http1=new HttpClient(first);
        using var http2=new HttpClient(second);
        Pipeline Pipe(Target t,HttpClient http) => new(state,t,new GitHubRepository(http,t),
            jobs(t));
        var coordinator=new Coordinator(state,[Pipe(configured[0],http1),Pipe(configured[1],http2)]);
        using var guard=new RunStore(state).Lock();
        // The first fixture repository loses the reply after its draft and
        // review are each recorded remotely. New activations must reconcile
        // both receipts and still process the second target exactly once.
        void RunWithLostReply()
        {
            try { coordinator.Run(TargetCatalog.MaxUnits(state)); throw new Exception("Expected a failed activation"); }
            catch (ActivationFailure ex) when (ex.Message.Contains(configured[0].Repository + " (HttpRequestException)")) { }
        }
        RunWithLostReply();
        if (second.PrCreated!=1 || second.ReviewPosts!=1 || first.PrCreated!=1 || first.ReviewPosts!=0 ||
            !new QueueStore(state).Read().Values.Any(e=>e.Owner+"/"+e.Repo==configured[1].Repository && e.State=="awaiting_human"))
            throw new Exception("The second target must complete in the first activation despite the lost draft reply");
        RunWithLostReply();
        coordinator.Run(TargetCatalog.MaxUnits(state));
        if (new QueueStore(state).Read().Values.Count(e=>e.State=="awaiting_human")!=2 ||
            first.PrCreated!=1 || second.PrCreated!=1 || first.ReviewPosts!=1 || second.ReviewPosts!=1)
            throw new Exception("Two-target overnight replay drill failed");
    }
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public static async Task NativeAntigravityRoles()
    {
        using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(2));
        string author=await AgentBroker.Request("Author","Implement the ready spec (offline provider enrollment fixture).",timeout.Token);
        string reviewer=await AgentBroker.Request("Reviewer","Independently review the edit (offline provider enrollment fixture).",timeout.Token);
        var edits=JsonSerializer.Deserialize<Edit[]>(author,new JsonSerializerOptions {PropertyNameCaseInsensitive=true});
        var assessment=JsonSerializer.Deserialize<Assessment>(reviewer,new JsonSerializerOptions {PropertyNameCaseInsensitive=true});
        if (edits is not [{Path:"src/result.txt",Content:"new"}] || assessment is not {Verdict:"approve",Reason:"fixture review"})
            throw new InvalidDataException("Unexpected provider fixture response");
    }

    // #72, on Windows: with a .env planted in the enrolled Codex author's home, the real broker refuses the turn in the
    // author account and the coordinator receives a Codex setup stop naming the source. WindowsOvernight.ps1 checks
    // that the CLI stub recorded no launch.
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public static async Task NativeCodexPolicyRefusal()
    {
        using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try { await AgentBroker.Request("Author","Implement the ready spec (offline managed policy fixture).",timeout.Token); }
        catch (ProviderStop stop) when (stop is {Provider:"codex",Status:"setup",Reason:"policy:codex.home_env_file"}) { return; }
        throw new InvalidDataException("The Codex author answered despite a .env in its home");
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

    // #72: the author refuses to start Codex while any source it reads despite --ignore-user-config exists.
    sealed class PolicyProbe(string? present, Poe.Runtime.Windows.Collaboration.ManagedSourceState state) : Poe.Runtime.Windows.Collaboration.IManagedPolicyProbe
    {
        internal readonly List<string> Seen=[];
        public Poe.Runtime.Windows.Collaboration.ManagedSourceState Observe(Poe.Runtime.Windows.Collaboration.ManagedPolicySource source)
        {
            Seen.Add(source.Reason);
            return source.Reason==present ? state : Poe.Runtime.Windows.Collaboration.ManagedSourceState.Absent;
        }
    }
    static void CodexAuthorPolicyChecks(Action<bool,string> check)
    {
        var clean=new PolicyProbe(null,default);
        CodexAuthorPolicy.Check(clean);
        string[] codex=["codex.system_config_parent","codex.system_config_directory","codex.machine_policy_key_64","codex.machine_policy_key_32","codex.home_env_file"];
        check(codex.All(clean.Seen.Contains) && clean.Seen.All(r=>r.StartsWith("codex.",StringComparison.Ordinal)),
            "Codex author inspects the system config folder and its guard, both policy keys and the home .env, and nothing of Claude's");
        foreach (string reason in codex)
            foreach (var state in new[]{Poe.Runtime.Windows.Collaboration.ManagedSourceState.Present,Poe.Runtime.Windows.Collaboration.ManagedSourceState.Unreadable})
            {
                try { CodexAuthorPolicy.Check(new PolicyProbe(reason,state)); throw new Exception("Codex author started despite "+reason); }
                catch (ProviderStop stop)
                {
                    check(stop is {Provider:"codex",Status:"setup"} && stop.Reason=="policy:"+reason && stop.Message.Contains("cannot switch off"),
                        $"Codex author defers the provider when {reason} is {state.ToString().ToLowerInvariant()}");
                }
            }
        // The stop has to survive the relay from the agent account to the coordinator as a setup stop, or it costs
        // an attempt instead of deferring the provider.
        foreach (string? configured in new string?[]{"codex",null})
        {
            var relayed=AgentRole.RelayedStop("Author",configured,new AgentAnswer(false,"setup","policy:codex.home_env_file"));
            check(relayed is {Provider:"codex",Status:"setup",Reason:"policy:codex.home_env_file"},
                $"the coordinator turns the Codex author's policy answer into a setup stop (provider {configured ?? "default"})");
        }
        check(AgentRole.RelayedStop("Author","codex",new AgentAnswer(false,"setup","version:0.173.0")) is {Provider:"codex",Status:"setup",Reason:"version:0.173.0"}
            && AgentRole.RelayedStop("Author","codex",new AgentAnswer(false,"setup","version")) is {Reason:"version"},
            "the coordinator turns the Codex author's version answer into a setup stop");
        check(AgentRole.RelayedStop("Author","codex",new AgentAnswer(false,"setup","profile:x"))==null
            && AgentRole.RelayedStop("Author","codex",new AgentAnswer(false,"setup",null))==null
            && AgentRole.RelayedStop("Reviewer","claude",new AgentAnswer(false,"setup","policy:codex.home_env_file"))==null,
            "only the Codex author's policy reason becomes a Codex setup stop; other Codex setup answers stay failures");
        check(AgentRole.RelayedStop("Reviewer","antigravity",new AgentAnswer(false,"setup","start")) is {Provider:"antigravity",Status:"setup"}
            && AgentRole.RelayedStop("Author","codex",new AgentAnswer(false,"limit")) is {Status:"limit"}
            && AgentRole.RelayedStop("Author","codex",new AgentAnswer(true,"text"))==null,
            "Antigravity setup, usage-limit and success answers relay as before");
        try { CodexAuthorPolicy.Check(new PolicyProbe("claude.machine_policy_key_64",Poe.Runtime.Windows.Collaboration.ManagedSourceState.Present)); check(true,"a Claude policy source does not stop the Codex author"); }
        catch (ProviderStop) { check(false,"a Claude policy source does not stop the Codex author"); }
    }

    public static bool CliStub(string[] args)
    {
        if (args is ["--version"])
        {
            string? printed=Environment.GetEnvironmentVariable("POE_STUB_CODEX_VERSION");
            if (printed=="<exit 1>") Environment.Exit(1);
            Console.WriteLine(printed ?? "codex-cli 0.174.0");
            return true;
        }
        if (args.Length==0 || args[0] is not ("exec" or "-p")) return false;
        string prompt=Console.In.ReadToEnd();
        bool native=prompt!="fixture prompt";
        if (native) DeniedCredential();
        if (args[0]=="exec")
        {
            // #72: the exact vector audited against Codex rust-v0.174.0. This list is kept here independently of the
            // adapter, so a change to the author's flags needs a deliberate change to the fixture too.
            string[] audited=["exec","--strict-config","--skip-git-repo-check","--sandbox","read-only","--ephemeral","--ignore-user-config","--ignore-rules",
                "--disable","apps","--disable","plugins","--disable","multi_agent","--disable","multi_agent_v2","--disable","unified_exec",
                "--disable","shell_tool","--disable","view_image","--disable","goals","--disable","image_generation","--disable","hooks",
                "--disable","sleep_tool","--disable","code_mode_host","--disable","skill_mcp_dependency_install",
                "-c","web_search=\"disabled\"","-c","tools.experimental_request_user_input.enabled=false","-c","tools.update_plan.enabled=false",
                "-c","cloud.skills.enabled=false","-c","agents.enabled=false","-c","analytics.enabled=false","--output-last-message","OUTPUT","-"];
            int at=Array.IndexOf(args,"--output-last-message");
            if (at<0 || at+1>=args.Length || !args.Select((a,i)=>i==at+1?"OUTPUT":a).SequenceEqual(audited)) throw new Exception("Bad Codex flags");
            foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
                if (entry.Key is string name && (name.StartsWith("CODEX_",StringComparison.OrdinalIgnoreCase) || name.StartsWith("OPENAI_",StringComparison.OrdinalIgnoreCase)))
                    throw new Exception("Codex inherited "+name);
            string launches=Environment.GetEnvironmentVariable("POE_STUB_LAUNCHES") ??
                (native ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"poe-stub-codex-launches.txt") : "");
            // Best effort in the native drill: a missing record fails WindowsOvernight.ps1's refusal check, never the drill itself.
            if (launches!="") { try { File.AppendAllText(launches,"exec\n"); } catch (IOException) when (native) { } catch (UnauthorizedAccessException) when (native) { } }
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
        public string AuthorProvider {get;set;}="codex";
        public string ReviewerProvider {get;set;}="claude";
        public int Tests, Reviews, Plans, Authors; public Action? ReviewAction; public string? PlanReply; public ProviderStop? AuthorStop; public Func<Edit[]>? AuthorCall; public bool FailTest; public string Feedback="", PlanFeedback=""; public Edit[]? AuthorEdits; public bool BadVerdict;
        public string Plan(QueueEntry e,Snapshot s,string rejectedPlan,string? operatorNote)
        {
            PlanFeedback=rejectedPlan+"|"+operatorNote;
            if (s.Head!=Base || e.Spec!=Spec) throw new Exception("Wrong planner inputs");
            return PlanReply ?? "Plan v"+(++Plans)+": replace old with new in src/result.txt";
        }
        public Edit[] Author(QueueEntry e,Snapshot s,string feedback)
        {
            Feedback=feedback; Authors++;
            if (AuthorStop!=null) throw AuthorStop;
            if (AuthorCall!=null) return AuthorCall();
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

    sealed class RepoService(string repository="sample/demo",bool loseReplies=true) : HttpMessageHandler
    {
        public bool Inaccessible,ContentsDenied,ExtraSpec,UnsupportedEntry,ForeignRef; public int Calls,PrCreated,ReviewPosts; public string? ReviewBody; public bool Drift,Merged,Held; string? branch;
        public string SpecBody=SpecText;
        public string? RateLimitedPath;
        protected override HttpResponseMessage Send(HttpRequestMessage req,CancellationToken cancel)
        {
            Calls++;
            if (req.RequestUri!.Host!="api.github.com") throw new Exception("Unexpected host");
            if (req.RequestUri.AbsolutePath=="/user") return new(HttpStatusCode.OK){Content=new StringContent("{\"id\":42}")};
            string prefix="/repos/"+repository;
            if (req.RequestUri.AbsolutePath==prefix)
                return Inaccessible ? new(HttpStatusCode.Forbidden) : new(HttpStatusCode.OK){Content=new StringContent(JsonSerializer.Serialize(new {full_name=repository}))};
            if (!req.RequestUri.AbsolutePath.StartsWith(prefix+"/",StringComparison.Ordinal)) throw new Exception("Wrong repository");
            string path=req.RequestUri.AbsolutePath[(prefix.Length+1)..];
            if (path==RateLimitedPath)
            {
                var throttled=new HttpResponseMessage(HttpStatusCode.Forbidden);
                throttled.Headers.Add("Retry-After","1");
                return throttled;
            }
            var body=req.Content==null?default:JsonSerializer.Deserialize<JsonElement>(req.Content.ReadAsStringAsync(cancel).Result);
            var method=req.Method.Method;
            static object Ref(string head) => new { @object=new {sha=head} };
            object Pr()=>new { number=7,head=new {@ref=branch,sha=Drift?Other:Built,repo=new {full_name=repository}},
                @base=new {@ref="main",repo=new {full_name=repository}},labels=Held?new[]{new {name="poe-hold"}}:[],state=Merged?"closed":"open",merged_at=Merged?"today":null };
            object output;
            if (ContentsDenied && path=="git/ref/heads/main") return new(HttpStatusCode.Forbidden);
            if (path=="git/ref/heads/main") output=Ref(Base);
            else if (path=="contents/"+Spec) output=new {type="file",sha=ProjectFiles.Blob(Encoding.UTF8.GetBytes(SpecBody))};
            else if (path=="git/commits/"+Base || path=="git/commits/"+Built) output=new {tree=new {sha=path.EndsWith(Base)?Tree1:Tree2}};
            else if (path=="git/trees/"+Tree1 || path=="git/trees/"+Tree2)
            {
                var files=new Dictionary<string,string>{{Spec,SpecBody},{"src/result.txt",path.EndsWith(Tree1)?"old":"new"}};
                if (UnsupportedEntry) files.Add("docs/read me.txt","old");
                if (ExtraSpec) files.Add("specs/extra.md",ExtraText);
                output=new {truncated=false,tree=files.Select(x=>new {path=x.Key,type="blob",mode="100644",sha=ProjectFiles.Blob(Encoding.UTF8.GetBytes(x.Value)),size=Encoding.UTF8.GetByteCount(x.Value)})};
            }
            else if (path.StartsWith("git/blobs/"))
            {
                string content=new[]{SpecBody,"old","new",ExtraText}.Distinct().Single(x=>path.EndsWith(ProjectFiles.Blob(Encoding.UTF8.GetBytes(x))));
                output=new {encoding="base64",content=Convert.ToBase64String(Encoding.UTF8.GetBytes(content))};
            }
            else if (method=="POST" && path=="git/trees" && body.GetProperty("tree")[0].GetProperty("content").GetString()=="new") output=new {sha=Tree2};
            else if (method=="POST" && path=="git/commits" && body.GetProperty("parents")[0].GetString()==Base) output=new {sha=Built};
            else if (path.StartsWith("git/ref/heads/poe/"))
            {
                if (branch==null && !ForeignRef) return new(HttpStatusCode.NotFound);
                output=Ref(ForeignRef?Other:Built);
            }
            else if (method=="POST" && path=="git/refs" && body.GetProperty("sha").GetString()==Built)
            {
                branch=body.GetProperty("ref").GetString()!["refs/heads/".Length..];
                if (!branch.StartsWith("poe/")) throw new Exception("Unexpected publication destination");
                output=Ref(Built);
            }
            else if (path=="pulls" && method=="GET") output=PrCreated==0?Array.Empty<object>():new[]{Pr()};
            else if (path=="pulls" && method=="POST" && body.GetProperty("draft").GetBoolean() && body.GetProperty("head").GetString()==branch)
            { PrCreated++; if (loseReplies) throw new HttpRequestException("Simulated response loss after creation"); output=Pr(); }
            else if (path=="pulls/7/reviews" && method=="POST" && body.GetProperty("commit_id").GetString()==Built)
            {
                ReviewPosts++; ReviewBody=body.GetProperty("body").GetString();
                if (loseReplies) throw new HttpRequestException("Simulated loss after review submission");
                output=new {id=42};
            }
            else if (path=="pulls/7/reviews") output=ReviewPosts==0 ? Array.Empty<object>() :
                new[]{new {user=new {id=42},commit_id=Built,body=ReviewBody}};
            else if (path=="pulls/7") output=Pr();
            else if (path=="compare/main..."+Built) output=new {merge_base_commit=new {sha=Base}};
            else throw new Exception("Unexpected fixture request "+method+" "+path);
            return new(HttpStatusCode.OK){Content=new StringContent(JsonSerializer.Serialize(output))};
        }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken cancel) =>
            Task.FromResult(Send(req,cancel));
    }
}
