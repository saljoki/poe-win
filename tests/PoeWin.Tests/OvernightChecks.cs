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
        Check(Tick() && handler.PrCreated==1 && jobs.Tests==1 && queue.Read().Single().Value.State=="review","restart reconciles one tested draft without rerunning build");
        handler.Drift=true;
        try { Tick(); throw new Exception("Accepted stale review"); } catch (InvalidOperationException) { }
        Check(jobs.Reviews==0 && queue.Read().Single().Value.State=="review","moved PR head refuses independent review");
        handler.Drift=false;
        Check(Tick() && jobs.Reviews==1 && queue.Read().Single().Value.State=="awaiting_human","independent reviewer receives tested source and spec");
        handler.Merged=true;
        Check(!Tick() && queue.Read().Single().Value.State=="done","operator merge closes full build/review cycle");
        string[] ledger=File.ReadAllLines(Path.Combine(state,"ledger.jsonl"));
        Check(ledger.Any(l=>l.Contains("\"job\":\"review\"")&&l.Contains("\"verdict\":\"approve\"")) &&
            ledger.Any(l=>l.Contains("\"pr\":{\"number\":7") && l.Contains("\"repo\":\"demo\"")),"ledger records repository PR and reviewed verdict");

        foreach (string illegal in new[]{"../test","src/CON.txt","src/a:b",".git/config","src/a/.secret","specs/change.md"})
        {
            try { ProjectFiles.Apply(github.Snapshot("main"),[new(illegal,"x")],Target); throw new Exception("Accepted "+illegal); }
            catch (InvalidDataException) { }
        }
        Check(true,"rejects invalid Windows paths and protected edits");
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

    public static bool CliStub(string[] args)
    {
        if (args.Length==0 || args[0] is not ("exec" or "-p")) return false;
        if (Console.In.ReadToEnd()!="fixture prompt") throw new Exception("Bad CLI stdin");
        if (args[0]=="exec")
        {
            if (!args.Contains("read-only") || !args.Contains("shell_tool") || args[^1]!="-") throw new Exception("Bad Codex flags");
            File.WriteAllText(args[Array.IndexOf(args,"--output-last-message")+1],"fixture result");
        }
        else
        {
            if (!args.Contains("--no-session-persistence") || args[Array.IndexOf(args,"--tools")+1]!="") throw new Exception("Bad Claude flags");
            Console.Write("fixture result");
        }
        return true;
    }

    sealed class Jobs : IOvernightJobs
    {
        public int Tests, Reviews;
        public Edit[] Author(QueueEntry e,Snapshot s,string feedback)
        {
            if (s.Head!=Base || e.Spec!=Spec) throw new Exception("Wrong author inputs");
            return [new("src/result.txt","new")];
        }
        public void Test(Run run,Dictionary<string,Source> files)
        {
            if (Encoding.UTF8.GetString(files["src/result.txt"].Bytes)!="new") throw new Exception("Wrong test snapshot");
            Tests++;
        }
        public Assessment Review(QueueEntry e,Snapshot before,Snapshot after)
        {
            if (before.Head!=Base || after.Head!=Built) throw new Exception("Wrong review inputs");
            Reviews++; return new("approve","Changed the requested line");
        }
    }

    sealed class RepoService : HttpMessageHandler
    {
        public int Calls,PrCreated; public bool Drift,Merged; string? branch;
        protected override HttpResponseMessage Send(HttpRequestMessage req,CancellationToken cancel)
        {
            Calls++;
            if (req.RequestUri!.Host!="api.github.com") throw new Exception("Unexpected host");
            string path=req.RequestUri.AbsolutePath["/repos/sample/demo/".Length..];
            var body=req.Content==null?default:JsonSerializer.Deserialize<JsonElement>(req.Content.ReadAsStringAsync(cancel).Result);
            var method=req.Method.Method;
            static object Ref(string head) => new { @object=new {sha=head} };
            object Pr()=>new { number=7,head=new {@ref=branch,sha=Drift?Other:Built,repo=new {full_name="sample/demo"}},
                @base=new {@ref="main",repo=new {full_name="sample/demo"}},state=Merged?"closed":"open",merged_at=Merged?"today":null };
            object output;
            if (path=="git/ref/heads/main") output=Ref(Base);
            else if (path=="git/commits/"+Base || path=="git/commits/"+Built) output=new {tree=new {sha=path.EndsWith(Base)?Tree1:Tree2}};
            else if (path=="git/trees/"+Tree1 || path=="git/trees/"+Tree2)
            {
                var files=new Dictionary<string,string>{{Spec,SpecText},{"src/result.txt",path.EndsWith(Tree1)?"old":"new"}};
                output=new {truncated=false,tree=files.Select(x=>new {path=x.Key,type="blob",mode="100644",sha=ProjectFiles.Blob(Encoding.UTF8.GetBytes(x.Value)),size=Encoding.UTF8.GetByteCount(x.Value)})};
            }
            else if (path.StartsWith("git/blobs/"))
            {
                string content=new[]{SpecText,"old","new"}.Single(x=>path.EndsWith(ProjectFiles.Blob(Encoding.UTF8.GetBytes(x))));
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
            else if (path=="pulls/7") output=Pr();
            else if (path=="compare/main..."+Built) output=new {merge_base_commit=new {sha=Base}};
            else throw new Exception("Unexpected fixture request "+method+" "+path);
            return new(HttpStatusCode.OK){Content=new StringContent(JsonSerializer.Serialize(output))};
        }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken cancel) =>
            Task.FromResult(Send(req,cancel));
    }
}
