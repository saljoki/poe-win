using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PoeWin;

public sealed class RepositoryUnavailable(string message) : HttpRequestException(message);
internal sealed class GitHubRateLimit(HttpStatusCode status) : HttpRequestException("GitHub API rate limit",null,status);

// The publisher deals exclusively in Git data. No checkout, hooks, repository
// commands or agent processes run in the credential-bearing coordinator.
public sealed class GitHubRepository : IRepository
{
    readonly HttpClient http;
    readonly Target target;
    readonly string root;
    readonly Dictionary<string,byte[]> blobs = [];
    public GitHubRepository(HttpClient http, Target target)
    {
        this.http = http;
        this.target = target;
        if (!Regex.IsMatch(target.Repository,@"\A[A-Za-z0-9_-]+/[A-Za-z0-9_-]+\z") ||
            !ProjectFiles.Safe(target.Base) || target.Base.StartsWith("poe/",StringComparison.OrdinalIgnoreCase) ||
            target.EditRoots.Length == 0 || target.EditRoots.Any(r => !ProjectFiles.Safe(r)))
            throw new InvalidDataException("Invalid repository configuration");
        root = "https://api.github.com/repos/" + target.Repository + "/";
    }

    internal static HttpClient Publisher(string state)
    {
        byte[] clear=Notifier.Unprotect(File.ReadAllBytes(Path.Combine(state,"publisher.dpapi")));
        try { return Client(System.Text.Encoding.UTF8.GetString(clear)); }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(clear); }
    }

    public static HttpClient Client(string token) => Client(token,new HttpClientHandler { AllowAutoRedirect=false });

    internal static HttpClient Client(string token,HttpMessageHandler transport)
    {
        var http = new HttpClient(transport) { Timeout=TimeSpan.FromMinutes(2) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",token);
        http.DefaultRequestHeaders.UserAgent.ParseAdd("PoeWin/1");
        http.DefaultRequestHeaders.Add("X-GitHub-Api-Version","2022-11-28");
        return http;
    }

    JsonElement Request(HttpMethod method, string path, object? body=null, bool missing=false)
    {
        using var req = new HttpRequestMessage(method,path=="user"?"https://api.github.com/user":path.Length==0?root.TrimEnd('/'):root+path);
        if (body != null) req.Content = new StringContent(JsonSerializer.Serialize(body), System.Text.Encoding.UTF8,"application/json");
        using var response = http.Send(req,HttpCompletionOption.ResponseHeadersRead);
        if (missing && response.StatusCode == HttpStatusCode.NotFound) return default;
        if (response.StatusCode == HttpStatusCode.TooManyRequests ||
            response.StatusCode == HttpStatusCode.Forbidden && (response.Headers.Contains("Retry-After") ||
                response.Headers.TryGetValues("X-RateLimit-Remaining",out var remaining) && remaining.Any(n=>n.Trim()=="0")))
            throw new GitHubRateLimit(response.StatusCode);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden ||
            response.StatusCode == HttpStatusCode.NotFound && path.Length==0)
            throw new RepositoryUnavailable($"GitHub denied {method} {path.Split('?')[0]} ({(int)response.StatusCode})");
        if (!response.IsSuccessStatusCode) throw new HttpRequestException($"GitHub {method} {path.Split('?')[0]} returned {(int)response.StatusCode}",null,response.StatusCode);
        using var input = response.Content.ReadAsStream();
        using var memory = new MemoryStream();
        var buffer = new byte[32*1024];
        int n;
        while ((n=input.Read(buffer))>0)
        {
            if (memory.Length+n > 8*1024*1024) throw new InvalidDataException("Oversized GitHub response");
            memory.Write(buffer,0,n);
        }
        return JsonSerializer.Deserialize<JsonElement>(memory.GetBuffer().AsSpan(0,(int)memory.Length));
    }
    static string Text(JsonElement e,string key) => e.GetProperty(key).GetString() ?? throw new InvalidDataException("Missing GitHub field");
    static string Sha(JsonElement e) => Regex.IsMatch(Text(e,"sha"),@"\A[0-9a-f]{40}\z") ? Text(e,"sha") : throw new InvalidDataException("Invalid Git object ID");
    static string RefPath(string branch) => string.Join('/',branch.Split('/').Select(Uri.EscapeDataString));
    JsonElement Get(string path) => Request(HttpMethod.Get,path);
    JsonElement Post(string path,object value) => Request(HttpMethod.Post,path,value);

    public void VerifyAccess()
    {
        var result = Get("");
        if (!string.Equals(Text(result,"full_name"),target.Repository,StringComparison.OrdinalIgnoreCase))
            throw new RepositoryUnavailable("Unexpected repository identity");
    }

    internal string DefaultHeadCi()
    {
        // The full repository check shares a deadline across metadata, head lookup and run pages.
        using var deadline = new CancellationTokenSource(http.Timeout);
        var repo = CiRead(root.TrimEnd('/'),deadline.Token);
        if (!string.Equals(Text(repo,"full_name"),target.Repository,StringComparison.OrdinalIgnoreCase))
            throw new RepositoryUnavailable("Unexpected repository identity");
        string branch = Text(repo,"default_branch");
        if (!Regex.IsMatch(branch,@"\A[^\p{C}\s]{1,255}\z")) throw new InvalidDataException("Invalid default branch");
        if (branch.Contains('\\') || branch.Split('/').Any(part => part is "" or "." or ".."))
            throw new InvalidDataException("Invalid default branch path");
        var reference = CiRead(root+"git/ref/heads/"+RefPath(branch),deadline.Token);
        var commit = reference.GetProperty("object");
        if (Text(reference,"ref")!="refs/heads/"+branch || Text(commit,"type")!="commit")
            throw new InvalidDataException("Unexpected default branch reference");
        string head = Sha(commit);
        // Filtered Actions searches expose up to 1,000 runs. Small pages fit the bounded reader.
        const int pageSize=10, maxRuns=1000;
        var latest = new Dictionary<long,(long Number,int Attempt,long Id,string Outcome)>();
        var runIds = new HashSet<long>();
        for (int page=1; page<=maxRuns/pageSize; page++)
        {
            var result = CiRead(root+$"actions/runs?head_sha={head}&per_page={pageSize}&page={page}",deadline.Token);
            var runs = result.GetProperty("workflow_runs");
            int total = result.GetProperty("total_count").GetInt32();
            if (total<0 || total>maxRuns || runs.GetArrayLength()>pageSize) break;
            foreach (var run in runs.EnumerateArray())
            {
                if (Text(run,"head_sha")!=head) throw new InvalidDataException("Unexpected workflow head");
                long workflow = run.GetProperty("workflow_id").GetInt64();
                long number = run.GetProperty("run_number").GetInt64();
                int attempt = run.GetProperty("run_attempt").GetInt32();
                long id = run.GetProperty("id").GetInt64();
                if (workflow<=0 || number<=0 || attempt<=0 || id<=0 || !runIds.Add(id))
                    throw new InvalidDataException("Invalid or repeated workflow run");
                if (latest.TryGetValue(workflow,out var prior) && (number,attempt).CompareTo((prior.Number,prior.Attempt))<=0)
                    continue;
                string outcome = Text(run,"status")=="completed" ? Text(run,"conclusion") : "pending";
                latest[workflow] = (number,attempt,id,outcome);
            }
            if (runIds.Count==total)
            {
                var outcomes = new SortedSet<string>(StringComparer.Ordinal);
                foreach (var run in latest.Values)
                {
                    if (run.Outcome is "failure" or "timed_out" or "startup_failure")
                        return $"RED {run.Outcome} https://github.com/{target.Repository}/actions/runs/{run.Id}";
                    outcomes.Add(run.Outcome is "pending" or "success" or "neutral" or "skipped" or "cancelled" or "action_required" or "stale"
                        ? run.Outcome : "unknown");
                }
                if (outcomes.Contains("pending")) return "pending";
                return outcomes.Count switch { 0=>"none", 1=>outcomes.Min!, _=>"mixed ("+string.Join(", ",outcomes)+")" };
            }
            if (runs.GetArrayLength()!=pageSize || runIds.Count>total) break;
        }
        throw new InvalidDataException("Incomplete workflow run list");
    }

    JsonElement CiRead(string url,CancellationToken cancellation)
    {
        using var response = http.GetAsync(url,HttpCompletionOption.ResponseHeadersRead,cancellation).GetAwaiter().GetResult();
        response.EnsureSuccessStatusCode();
        response.Content.LoadIntoBufferAsync(512 * 1024,cancellation).GetAwaiter().GetResult();
        using var content = response.Content.ReadAsStream();
        using var document = JsonDocument.Parse(content);
        return document.RootElement.Clone();
    }

    public Snapshot Snapshot(string revision)
    {
        string head = revision == target.Base ? Sha(Get("git/ref/heads/"+RefPath(target.Base)).GetProperty("object")) : revision;
        if (!Regex.IsMatch(head,@"\A[0-9a-f]{40}\z")) throw new InvalidDataException("Expected immutable commit ID");
        string tree = Sha(Get("git/commits/"+head).GetProperty("tree"));
        var listing = Get("git/trees/"+tree+"?recursive=1");
        if (listing.GetProperty("truncated").GetBoolean()) throw new InvalidDataException("Incomplete Git tree");
        Dictionary<string,Source> files = [];
        long total = 0;
        foreach (var item in listing.GetProperty("tree").EnumerateArray())
        {
            if (Text(item,"type") == "tree") continue;
            string path = Text(item,"path"), mode=Text(item,"mode"), id=Sha(item);
            if (Text(item,"type")!="blob" || mode is not ("100644" or "100755") || !ProjectFiles.Safe(path))
                throw new InvalidDataException("Unsupported repository entry");
            long length=item.GetProperty("size").GetInt64();
            if (length<0 || length>ProjectFiles.MaxBytes || (total+=length)>ProjectFiles.MaxBytes || files.Count>=ProjectFiles.MaxFiles)
                throw new InvalidDataException("Repository exceeds snapshot limits");
            if (!blobs.TryGetValue(id,out var bytes))
            {
                var blob=Get("git/blobs/"+id);
                if (Text(blob,"encoding")!="base64") throw new InvalidDataException("Unexpected blob encoding");
                bytes=Convert.FromBase64String(Text(blob,"content"));
                if (bytes.Length!=length || ProjectFiles.Blob(bytes)!=id) throw new InvalidDataException("Invalid Git blob");
                blobs[id]=bytes;
            }
            files.Add(path,new(mode,bytes));
        }
        ProjectFiles.Validate(files);
        return new(head,tree,files);
    }

    public string Stage(Snapshot parent, Edit[] edits, string spec)
    {
        ProjectFiles.Apply(parent,edits,target);
        SecretScan.Check(parent,edits); // the publication boundary re-checks what Build already scanned
        var entries = new List<object>();
        foreach (var edit in edits)
        {
            string mode = parent.Files.GetValueOrDefault(edit.Path)?.Mode ?? "100644";
            entries.Add(edit.Content == null ? (object)new { path=edit.Path,mode,type="blob",sha=(string?)null }
                : new { path=edit.Path,mode,type="blob",content=edit.Content });
        }
        string tree = Sha(Post("git/trees",new { base_tree=parent.Tree,tree=entries }));
        if (tree==parent.Tree) throw new InvalidDataException("No change to publish");
        return Sha(Post("git/commits",new { message="Implement "+spec,tree,parents=new[]{parent.Head} }));
    }

    RemotePull ParsePull(JsonElement pr, QueueEntry e)
    {
        var head=pr.GetProperty("head"); var b=pr.GetProperty("base");
        if (Text(head,"ref")!=e.Branch || Text(b,"ref")!=target.Base ||
            !Text(head.GetProperty("repo"),"full_name").Equals(target.Repository,StringComparison.OrdinalIgnoreCase) ||
            !Text(b.GetProperty("repo"),"full_name").Equals(target.Repository,StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Remote PR identity changed");
        string[] labels=pr.TryGetProperty("labels",out var list) ? list.EnumerateArray().Select(x=>Text(x,"name")).ToArray() : [];
        return new(pr.GetProperty("number").GetInt32(),Sha(head),Text(pr,"state"),
            pr.TryGetProperty("merged_at",out var merged) && merged.ValueKind==JsonValueKind.String,labels.Contains("poe-hold"),labels.Contains("poe-revise"));
    }

    public bool SpecCurrent(QueueEntry e)
    {
        var file=Request(HttpMethod.Get,"contents/"+RefPath(e.Spec)+"?ref="+Uri.EscapeDataString(target.Base),missing:true);
        return file.ValueKind==JsonValueKind.Object && Text(file,"type")=="file" && Sha(file)==e.SpecSha;
    }

    public RemotePull? Observe(QueueEntry e)
    {
        if (e.Pr!=null) return Inspect(e);
        var rows=Get("pulls?state=all&per_page=100&head="+Uri.EscapeDataString(e.Owner+":"+e.Branch)+"&base="+Uri.EscapeDataString(target.Base));
        return rows.GetArrayLength() switch { 0=>null, 1=>ParsePull(rows[0],e), _=>throw new InvalidDataException("Ambiguous PRs for branch") };
    }

    public RemotePull Publish(QueueEntry e,Action beforeWrite)
    {
        var intent=e.PublishIntent ?? throw new InvalidOperationException("Missing publishing intent");
        if (intent.Branch!=e.Branch || !intent.Branch.StartsWith("poe/",StringComparison.Ordinal) || intent.Branch==target.Base)
            throw new InvalidDataException("Unsafe destination ref");
        var prior=Observe(e);
        if (prior!=null && (prior.Held || prior.State=="closed")) return prior;
        string refPath="heads/"+RefPath(intent.Branch);
        var reference=Request(HttpMethod.Get,"git/ref/"+refPath,missing:true);
        if (reference.ValueKind==JsonValueKind.Undefined)
        {
            if (e.Pr!=null) throw new InvalidOperationException("Published branch was removed");
            beforeWrite();
            Post("git/refs",new { @ref="refs/heads/"+intent.Branch,sha=intent.Head });
        }
        else if (Sha(reference.GetProperty("object"))!=intent.Head)
        {
            if (Sha(reference.GetProperty("object"))!=e.PublishedHead) throw new InvalidOperationException("Branch belongs to a different head");
            beforeWrite();
            var latest=Inspect(e);
            if (latest.Held || latest.State=="closed") return latest;
            if (latest.Head!=e.PublishedHead) throw new InvalidOperationException("PR head moved before update");
            Request(HttpMethod.Patch,"git/refs/"+refPath,new { sha=intent.Head,force=false });
        }
        var result=Observe(e);
        if (result==null)
        {
            beforeWrite();
            result=ParsePull(Post("pulls",new { title="Implement "+e.Spec,head=intent.Branch,@base=target.Base,draft=true,body="Automated build for "+e.Spec+". Independent review pending." }),e);
        }
        if (result.Head!=intent.Head || (e.Pr!=null && e.Pr.Number!=result.Number)) throw new InvalidOperationException("Remote receipt differs from tested commit");
        return result;
    }

    public RemotePull Inspect(QueueEntry e) => ParsePull(Get("pulls/"+e.Pr!.Number),e);
    public void AddLabel(QueueEntry entry,string label)
    {
        if (label is not ("poe-hold" or "poe-too-big")) throw new ArgumentException("Poe only adds poe-hold or poe-too-big");
        Post("issues/"+entry.Pr!.Number+"/labels",new { labels=new[]{label} });
    }

    // Idempotent: a marker comment is posted once, and an already closed PR is left alone.
    public bool CloseSuperseded(QueueEntry entry,Pull old)
    {
        var pr=Get("pulls/"+old.Number);
        static bool Merged(JsonElement row) => row.TryGetProperty("merged_at", out var merged) && merged.ValueKind == JsonValueKind.String;
        if (Text(pr,"state") == "closed") return Merged(pr);
        if (Text(pr,"state")!="open" || !pr.TryGetProperty("head",out var head) || !Text(head,"ref").StartsWith("poe/",StringComparison.Ordinal)) return false;
        string marker=$"<!-- poe-win-superseded {entry.SpecSha} -->";
        var comments=Get("issues/"+old.Number+"/comments?per_page=100");
        if (!comments.EnumerateArray().Any(c=>Text(c,"body").Contains(marker,StringComparison.Ordinal)))
            Post("issues/"+old.Number+"/comments",new { body=$"Superseded by #{entry.Pr!.Number} (the spec changed). {marker}" });
        return Merged(Request(HttpMethod.Patch,"pulls/"+old.Number,new { state="closed" }));
    }

    public void ConsumeRevisionRequest(QueueEntry entry) =>
        Request(HttpMethod.Delete,"issues/"+entry.Pr!.Number+"/labels/poe-revise",missing:true);

    public string Feedback(QueueEntry entry)
    {
        var notes=new List<string>();
        foreach (string route in new[]{"issues/"+entry.Pr!.Number+"/comments","pulls/"+entry.Pr.Number+"/comments"})
        {
            for (int page=1;page<=10;page++)
            {
                var rows=Get(route+"?per_page=100&page="+page);
                foreach (var item in rows.EnumerateArray())
                    if (Text(item,"author_association") is "OWNER" or "MEMBER" or "COLLABORATOR")
                        notes.Add(Text(item,"body"));
                if (rows.GetArrayLength()<100) break;
                if (page==10) throw new InvalidDataException("Comment history exceeds configured bounds");
            }
        }
        string feedback=string.Join("\n",notes.TakeLast(20));
        return feedback.Length<=16384 ? feedback : feedback[^16384..];
    }

    public void SubmitReview(QueueEntry entry,Assessment assessment,Action beforeWrite,string provider = "claude",bool independent = true)
    {
        long self=Get("user").GetProperty("id").GetInt64();
        string marker=$"<!-- poe-win-review {entry.SpecSha} {entry.PublishedHead} -->";
        string reviewer=AgentRole.ProviderFor("Reviewer",provider)=="antigravity" ? "Antigravity" : "Claude";
        string title=independent ? $"Independent {reviewer} review of `{entry.PublishedHead}` **{assessment.Verdict}**"
            : $"{reviewer} review of `{entry.PublishedHead}` **{assessment.Verdict}**. The author used the same provider, so this is not an independent review.";
        string body=$"{marker}\n{title}\n\n<pre>{WebUtility.HtmlEncode(assessment.Reason)}</pre>";
        string route="pulls/"+entry.Pr!.Number+"/reviews";
        for (int page=1;page<=10;page++)
        {
            var reviews=Get(route+"?per_page=100&page="+page);
            foreach (var review in reviews.EnumerateArray())
            {
                if (!review.TryGetProperty("user",out var user) || user.ValueKind!=JsonValueKind.Object ||
                    !user.TryGetProperty("id",out var id) || !id.TryGetInt64(out long author) || author!=self ||
                    !review.TryGetProperty("commit_id",out var commit) || commit.GetString()!=entry.PublishedHead ||
                    !review.TryGetProperty("body",out var comment) || comment.ValueKind!=JsonValueKind.String ||
                    !comment.GetString()!.StartsWith(marker,StringComparison.Ordinal)) continue;
                if (Text(review,"body")!=body) throw new InvalidDataException("Published review differs from durable intent");
                return;
            }
            if (reviews.GetArrayLength()<100) break;
            if (page==10) throw new InvalidDataException("Review history exceeds configured bounds");
        }
        beforeWrite();
        Post(route,new { body,commit_id=entry.PublishedHead,@event="COMMENT" });
    }

    public Snapshot ReviewBase(QueueEntry e)
    {
        var comparison=Get("compare/"+RefPath(target.Base)+"..."+e.PublishedHead);
        return Snapshot(Sha(comparison.GetProperty("merge_base_commit")));
    }
}
