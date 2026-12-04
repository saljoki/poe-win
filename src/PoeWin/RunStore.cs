using System.Net;
using System.Text;
using System.Text.Json;

namespace PoeWin;

public sealed record Run(string Id, DateTimeOffset Started, DateTimeOffset? Ended, string Status, string Summary)
{
    public RunEvent[] Events { get; init; } = [];
    public string Job { get; init; } = "build";
    public string Repo { get; init; } = "fixture";
    public string Spec { get; init; } = "fixture";
    public string Agent { get; init; } = "fixture";
    public string? Mode { get; init; } = "new";
    public string? Branch { get; init; }
    public Pull? Pr { get; init; }
    public bool? PrOpened { get; init; }
    public string? Verdict { get; init; }
    public DiffStat? Diff { get; init; }
}

// Reconciliation used to record mode=fix for both new and existing PRs. Consume ledger
// rows in append order, including those before the report window, to recognize an existing PR.
internal sealed class PublicationHistory
{
    readonly HashSet<(string Repo,int Number)> seen = [];

    internal bool FirstReceipt(JsonElement row,string? repo)
    {
        if (!row.TryGetProperty("pr",out var pr) || pr.ValueKind!=JsonValueKind.Object ||
            !pr.TryGetProperty("number",out var number) || number.ValueKind!=JsonValueKind.Number ||
            !number.TryGetInt32(out int n) || n<=0) return false;
        bool first = seen.Add((repo?.ToUpperInvariant() ?? "",n));
        return first && (!row.TryGetProperty("pr_opened",out var opened) || opened.ValueKind!=JsonValueKind.False);
    }
}

public sealed class RunStore(string state)
{
    static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    string Journal => Path.Combine(state, "current.json");
    string Ledger => Path.Combine(state, "ledger.jsonl");
    public string Dashboard => Path.Combine(state, "dashboard.html");
    public string CancelPath(string id) => Path.Combine(state, "cancel-" + id);
    string Home => Path.GetDirectoryName(Path.GetFullPath(state))!;
    public bool Cancelled(string id) => OperatorConsole.Present(CancelPath(id)) ||
        OperatorConsole.Present(Path.Combine(Home,"operator-controls","cancel-"+id));
    public FileStream Lock() => new(Path.Combine(state, "supervisor.lock"), FileMode.OpenOrCreate,
        FileAccess.ReadWrite, FileShare.None);

    public Run? Current()
    {
        try
        {
            using var stream = new FileStream(Journal, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return JsonSerializer.Deserialize<Run>(stream, Json) ?? throw new InvalidDataException("Empty run journal");
        }
        catch (FileNotFoundException) { return null; }
    }

    internal static void Atomic(string path, string value, Action<int>? waitForRetry = null)
    {
        string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        bool created = false;
        try
        {
            using (var output = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                output.Write(Encoding.UTF8.GetBytes(value));
                output.Flush(true);
            }
            // Readers without FILE_SHARE_DELETE can temporarily prevent an NTFS rename.
            // Retry only the replacement, using the same flushed file for every attempt.
            for (int retries = 0; ; retries++)
            {
                try { File.Move(tmp, path, true); return; }
                catch (Exception ex) when (retries < 20 && OperatingSystem.IsWindows() &&
                    ex is IOException or UnauthorizedAccessException &&
                    (uint)ex.HResult is 0x80070005 or 0x80070020 or 0x80070021)
                {
                    waitForRetry ??= Thread.Sleep;
                    waitForRetry(100);
                }
            }
        }
        catch
        {
            if (created)
            {
                // A cleanup failure must not hide the original write or rename error.
                try { File.Delete(tmp); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            throw;
        }
    }

    public Run Begin(string job = "build", string repo = "fixture", string spec = "fixture", string agent = "fixture", string? mode = "new")
    {
        if (Current() != null) throw new InvalidOperationException("Recover the current run first");
        var now = DateTimeOffset.UtcNow;
        string id;
        do { id = $"{job}-{repo.ToLowerInvariant().Replace('_','-')}-{now.ToLocalTime():yyyyMMdd-HHmm}-{Guid.NewGuid().ToString("N")[..4]}"; }
        while (Rows().Any(row => Id(row) == id));
        var run = new Run(id, now, null, "running", "Started") { Job=job, Repo=repo, Spec=spec, Agent=agent, Mode=mode };
        run = Checkpoint(run, RunPhase.Started);
        ExportOverview();
        return run;
    }

    internal Run Checkpoint(Run run, RunPhase phase)
    {
        run = RunDiagnostics.Append(run, phase);
        Atomic(Journal, JsonSerializer.Serialize(run, Json));
        return run;
    }

    static string? Id(JsonElement row) =>
        row.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() : null;

    internal IEnumerable<JsonElement> Rows(bool completeOnly=false)
    {
        FileStream opened;
        try { opened = new FileStream(Ledger, FileMode.Open, FileAccess.Read, FileShare.ReadWrite); }
        catch (FileNotFoundException) { yield break; }
        using var input = opened;
        using var reader = new StreamReader(input);
        while (reader.ReadLine() is string line)
        {
            if(completeOnly && reader.EndOfStream)
            {
                byte[] last=new byte[1];
                if(input.Position==0 || RandomAccess.Read(input.SafeFileHandle,last,input.Position-1)!=1 || last[0]!=(byte)'\n') yield break;
            }
            JsonDocument doc;
            try { doc = JsonDocument.Parse(line); }
            catch (JsonException) { continue; }
            using (doc)
                if (doc.RootElement.ValueKind == JsonValueKind.Object) yield return doc.RootElement.Clone();
        }
    }

    public void Recover()
    {
        var run = Current();
        if (run != null)
            Finish(run.Ended == null ? RunDiagnostics.Append(run, RunPhase.Interrupted) : run, "fail", "Supervisor interrupted before completion");
    }

    public void Finish(Run run, string status, string summary)
    {
        if (run.Ended == null)
        {
            run = RunDiagnostics.Append(run, status switch {
                "ok" => RunPhase.Completed, "deferred" or "skipped" => RunPhase.Deferred, "paused" => RunPhase.Paused,
                "auth" => RunPhase.Auth, "limit" => RunPhase.Limit, "setup" => RunPhase.Setup, _ => RunPhase.Failed
            });
            run = run with { Ended = DateTimeOffset.UtcNow, Status = status, Summary = summary };
            Atomic(Journal, JsonSerializer.Serialize(run, Json));
        }
        bool recorded = Rows().Any(r => Id(r) == run.Id);
        using (var output = new FileStream(Ledger, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read))
        {
            if (output.Length > 0)
            {
                output.Seek(-1, SeekOrigin.End);
                if (output.ReadByte() != '\n') output.WriteByte((byte)'\n');
            }
            if (!recorded)
            {
                var record = new {
                    run.Id, run.Job, run.Repo, run.Spec, key = run.Repo + ":" + run.Spec,
                    run.Agent, run.Mode, run.Started, run.Ended,
                    duration_s = Math.Max(0, (long)(run.Ended.Value - run.Started).TotalSeconds),
                    run.Status, run.Branch, run.Pr, run.PrOpened,
                    tests = run.Job is "review" or "plan" ? "none" : run.Status switch { "ok" => "pass", "paused" => "none", _ => "fail" }, diff = run.Diff, run.Verdict,
                    run.Summary, run.Events, log_dir = run.Id
                };
                output.Write(JsonSerializer.SerializeToUtf8Bytes(record, Json));
                output.WriteByte((byte)'\n');
            }
            output.Flush(true);
        }
        Render();
        File.Delete(CancelPath(run.Id));
        File.Delete(Journal);
        ExportOverview();
    }

    public void ExportOverview()
    {
        string view=Path.Combine(Home,"operator-view");
        if (!Directory.Exists(view)) return;
        // The exported directory is admin-written. The web identity never has
        // access to raw state or credential files.
        try { WriteOverview(view); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        { Console.Error.WriteLine("Operator snapshot update failed: " + ex.GetType().Name); }
    }
    void WriteOverview(string view)
    {
        static string? S(JsonElement r,string key) => r.TryGetProperty(key,out var v) && v.ValueKind==JsonValueKind.String ? v.GetString() : null;
        static string? PrUrl(JsonElement r) => r.TryGetProperty("pr",out var pr) && pr.ValueKind==JsonValueKind.Object ? S(pr,"url") : null;
        // A bad row (e.g. an invalid escape) is skipped on its own, so one row can never freeze the snapshot.
        static T? Safe<T>(Func<T?> f) where T : class { try { return f(); } catch (Exception ex) when (ex is InvalidOperationException or FormatException or ArgumentException) { return null; } }
        static string Short(string s) => s.Length <= 240 ? s : s[..240] + "…";
        Dictionary<string,QueueEntry> entries;
        bool queueOk=true;
        try { entries=new QueueStore(state).Read(); }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException or UnauthorizedAccessException) { entries=[]; queueOk=false; }
        var queue=entries.Values.OrderBy(e=>e.Spec).Select(e=>new {repo=e.Owner+"/"+e.Repo,spec=e.Spec,state=e.State,
            pr=e.Pr?.Url,attempts=e.Attempts,verdict=e.LastVerdict,updated=e.Updated,
            plan=e.State=="awaiting_plan" && File.Exists(Pipeline.PlanPath(state,e.PlanSha!)) ?
                new {id=e.PlanSha,text=File.ReadAllText(Pipeline.PlanPath(state,e.PlanSha!))} : null});
        JsonElement? health=null;
        try { using var h=JsonDocument.Parse(File.ReadAllText(Path.Combine(state,"health.json"))); health=h.RootElement.Clone(); }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
        var last = new Queue<JsonElement>(50);
        IEnumerable<JsonElement> DashboardRows()
        {
            foreach (var row in Rows())
            {
                if (Safe(() => Id(row)) == null) continue;
                if (last.Count == 50) last.Dequeue();
                last.Enqueue(row);
                yield return row;
            }
        }
        var history = Scorecard.Build(DashboardRows(), queueOk ? entries.Values : null, DateOnly.FromDateTime(DateTime.Today));
        var recent=last.Reverse().Select(r=>Safe(()=>(object)new {
            id=Id(r),job=S(r,"job"),repo=S(r,"repo"),spec=S(r,"spec"),status=r.TryGetProperty("status",out var st)?st.ToString():"",
            summary=Short(r.TryGetProperty("summary",out var msg)?msg.ToString():""),started=S(r,"started"),ended=S(r,"ended"),
            pr=PrUrl(r),verdict=S(r,"verdict"),events=RunDiagnostics.Export(r).ToArray(),
            diff=r.TryGetProperty("diff",out var d) && d.ValueKind==JsonValueKind.Object ? d.Clone() : (JsonElement?)null })).Where(x=>x!=null).ToArray();
        var scorecard = history.Window(Scorecard.DefaultDays);
        Atomic(Path.Combine(view,"scorecard.json"),JsonSerializer.Serialize(history,Scorecard.Json));
        var pause=new OperatorReports(state).PauseDetails();
        Atomic(Path.Combine(view,"overview.json"),JsonSerializer.Serialize(new {
            updated=DateTimeOffset.UtcNow,systemPaused=pause.Paused,hardPauseReason=pause.Reason,current=Current()?.Id,queue,runs=recent,
            scorecard=JsonSerializer.SerializeToElement(scorecard.Nights,Scorecard.Json),
            scorecard_totals=JsonSerializer.SerializeToElement(scorecard.Totals,Scorecard.Json),health,queueOk }));
    }

    public void Render()
    {
        static string Cell(JsonElement r, string key) => r.TryGetProperty(key, out var val)
            ? WebUtility.HtmlEncode(val.ToString()) : "";
        var rows = Rows().TakeLast(50).Reverse().Select(r =>
            $"<tr><td>{Cell(r,"id")}</td><td>{Cell(r,"repo")}</td><td>{Cell(r,"status")}</td><td>{Cell(r,"summary")}</td></tr>");
        Atomic(Dashboard, "<!doctype html><html lang=en><meta charset=utf-8><title>Poe runs</title>" +
            "<h1>Recent Poe runs</h1><table><thead><tr><th>Run</th><th>Repository</th><th>Status</th><th>Result</th></tr></thead>" +
            "<tbody>" + string.Join("\n", rows) + "</tbody></table></html>");
    }
}
