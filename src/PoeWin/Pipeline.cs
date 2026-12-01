using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PoeWin;

// SetupExe/SetupArgs (optional) run before the test in the same snapshot, e.g. "npm ci" (Linux Poe SETUP_CMD).
// MaxDiffLines: above this many inserted+deleted lines the PR is labelled poe-too-big (Linux POE_MAX_DIFF_LINES).
public sealed record Target(string Repository, string Base, string[] EditRoots, string TestExe, string[] TestArgs,
    string? SetupExe = null, string[]? SetupArgs = null, int MaxDiffLines = 1500);
public sealed record Source(string Mode, byte[] Bytes);
public sealed record Snapshot(string Head, string Tree, Dictionary<string,Source> Files);
public sealed record Edit(string Path, string? Content);
public sealed record Assessment(string Verdict, string Reason);
public sealed record ReviewIntent(string Head,Assessment Assessment);
public sealed record RemotePull(int Number, string Head, string State, bool Merged, bool Held = false, bool RevisionRequested = false);
public interface IRepository
{
    Snapshot Snapshot(string revision);
    string Stage(Snapshot parent, Edit[] edits, string spec);
    RemotePull Publish(QueueEntry entry,Action beforeWrite);
    RemotePull? Observe(QueueEntry entry);
    bool SpecCurrent(QueueEntry entry);
    RemotePull Inspect(QueueEntry entry);
    Snapshot ReviewBase(QueueEntry entry);
    void SubmitReview(QueueEntry entry,Assessment assessment,Action beforeWrite);
    string Feedback(QueueEntry entry);
    void ConsumeRevisionRequest(QueueEntry entry);
    void AddLabel(QueueEntry entry, string label);
    void CloseSuperseded(QueueEntry entry, Pull old);
}
public sealed class StaleReview(string message) : InvalidOperationException(message);
public sealed record DiffStat(int Files, int Insertions, int Deletions)
{
    // Line-level counts from the edits themselves (multiset difference), the Windows
    // equivalent of git diff --shortstat for the immutable snapshot.
    public static DiffStat Between(Dictionary<string,Source> before, Dictionary<string,Source> after)
    {
        var changed = before.Keys.Union(after.Keys).Where(k => !before.TryGetValue(k, out var a) || !after.TryGetValue(k, out var b) ||
            !a.Bytes.AsSpan().SequenceEqual(b.Bytes)).ToArray();
        var parent = new Snapshot("", "", before);
        var edits = changed.Select(k => new Edit(k, after.TryGetValue(k, out var b) ? Decode(b.Bytes) : null)).ToArray();
        return Of(parent, edits);
    }
    public static DiffStat Of(Snapshot parent, Edit[] edits)
    {
        int ins = 0, del = 0;
        foreach (var e in edits)
        {
            var before = parent.Files.TryGetValue(e.Path, out var old) ? Lines(Decode(old.Bytes)) : [];
            var after = e.Content == null ? [] : Lines(e.Content);
            var counts = before.GroupBy(l => l).ToDictionary(g => g.Key, g => g.Count());
            foreach (var line in after) { if (counts.TryGetValue(line, out int n) && n > 0) counts[line] = n - 1; else ins++; }
            del += counts.Values.Sum();
        }
        return new(edits.Length, ins, del);
    }
    static string Decode(byte[] bytes)
    {
        try { return ProjectFiles.Utf8.GetString(bytes); }
        catch (System.Text.DecoderFallbackException) { return "[binary " + bytes.Length + "]"; }
    }
    static string[] Lines(string text) => text.Length == 0 ? [] : text.Replace("\r\n","\n").TrimEnd('\n').Split('\n');
}
public interface IOvernightJobs
{
    Edit[] Author(QueueEntry entry, Snapshot parent, string feedback);
    string Plan(QueueEntry entry, Snapshot parent, string rejectedPlan, string? operatorNote);
    void Test(Run run, Dictionary<string,Source> files);
    Assessment Review(QueueEntry entry, Snapshot before, Snapshot after);
}

public static partial class ProjectFiles
{
    public const int MaxFiles = 256, MaxBytes = 2 * 1024 * 1024;
    public static readonly UTF8Encoding Utf8 = new(false,true);
    public static bool Safe(string path) => path.Length is > 0 and <= 200 && path.Split('/').All(p =>
        Regex.IsMatch(p, @"\A[A-Za-z0-9_.-]{1,80}\z") && !p.EndsWith('.') &&
        !p.Equals(".git",StringComparison.OrdinalIgnoreCase) &&
        !Regex.IsMatch(p, @"^(CON|AUX|NUL|PRN|COM[0-9]|LPT[0-9])(\.|$)", RegexOptions.IgnoreCase));
    public static void Validate(Dictionary<string,Source> files)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var dirs = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        if (files.Count > MaxFiles || files.Values.Sum(f => (long)f.Bytes.Length) > MaxBytes) throw new InvalidDataException("Repository exceeds snapshot limits");
        foreach (var (path, file) in files)
        {
            if (!Safe(path) || !names.Add(path) || file.Mode is not ("100644" or "100755"))
                throw new InvalidDataException("Unsupported Git path or mode");
            for (int i = path.IndexOf('/'); i >= 0; i = path.IndexOf('/',i+1))
            {
                string dir = path[..i];
                if (dirs.TryGetValue(dir,out var spelling) && spelling != dir) throw new InvalidDataException("Conflicting directory spellings");
                dirs[dir] = dir;
            }
        }
        if (names.Overlaps(dirs.Keys)) throw new InvalidDataException("File/directory collision");
    }
    public static Dictionary<string,Source> Apply(Snapshot parent, Edit[] edits, Target target)
    {
        if (edits.Length is 0 or > 64) throw new InvalidDataException("Expected 1..64 file edits");
        var result = new Dictionary<string,Source>(parent.Files);
        var changed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in edits)
        {
            if (!Safe(e.Path) || !changed.Add(e.Path) || e.Path.Split('/').Any(p => p.StartsWith('.')) ||
                e.Path.StartsWith("specs/",StringComparison.OrdinalIgnoreCase) ||
                !target.EditRoots.Any(root => e.Path == root || e.Path.StartsWith(root + "/",StringComparison.Ordinal)))
                throw new InvalidDataException("Edit outside permitted paths");
            if (e.Content == null)
            {
                if (!result.Remove(e.Path)) throw new InvalidDataException("Deletion of unknown path");
            }
            else result[e.Path] = new(parent.Files.GetValueOrDefault(e.Path)?.Mode ?? "100644", Utf8.GetBytes(e.Content));
        }
        Validate(result);
        return result;
    }
    public static string Blob(byte[] bytes) => Convert.ToHexStringLower(SHA1.HashData(
        Encoding.ASCII.GetBytes($"blob {bytes.Length}\0").Concat(bytes).ToArray()));
    public static int? Priority(string text) => FrontMatter(text)?.Priority;
    // Front matter: poe: ready (required), poe-priority: 1..5, poe-plan: required|none (Linux Poe §5.2 spelling).
    public static (int Priority, bool Plan)? FrontMatter(string text)
    {
        string[] lines = text.TrimStart('\uFEFF').Replace("\r\n","\n").Split('\n');
        if (lines[0] != "---") return null;
        bool ready = false, plan = false, invalid = false; int priority = 3;
        foreach (var line in lines.Skip(1))
        {
            if (line == "---") return ready && !invalid ? (priority, plan) : null;
            string[] kv = line.Split(':',2);
            if (kv.Length != 2) continue;
            string value = kv[1].Split('#',2)[0].Trim().Trim('\'', '"');
            if (kv[0].Trim() == "poe") ready = value == "ready";
            if (kv[0].Trim() == "poe-priority" && int.TryParse(value,out int p) && p is >= 1 and <= 5) priority = p;
            // Any other poe-plan value makes the spec not ready instead of silently skipping approval.
            if (kv[0].Trim() == "poe-plan") { plan = value == "required"; invalid |= value is not ("required" or "none"); }
        }
        return null;
    }
}

public sealed class Pipeline(string state, Target target, IRepository remote, IOvernightJobs jobs, Notifier? notifier = null)
{
    readonly Notifier notify = notifier ?? new Notifier(state);
    string Name(QueueEntry e) => target.Repository + " " + e.Spec;
    void Alert(ProviderStop stop) => notify.Send(stop.Status == "auth"
        ? $"{stop.Provider} sign-in needed. Sign in as that account, then run PoeWin.exe login-restored {stop.Provider}."
        : $"{stop.Provider} usage limit reached; its work is deferred for an hour.");
    readonly QueueStore queue = new(state);
    readonly RunStore runs = new(state);
    readonly OperatorReports reports = new(state);
    public const int MaxPlan = 16000;
    string PlanFeedbackPath(QueueEntry e) => FeedbackPath(e) + ".plan.txt";
    string PlanNotePath(QueueEntry e) => FeedbackPath(e) + ".note.txt";
    string Controls => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(state))!,"operator-controls");
    // Refuse text the console would show as blank or reorder: controls other than tab and
    // newline, format/bidi/tag characters (including U+FEFF), private-use and invalid UTF-16.
    public static bool PlanTextSafe(string plan)
    {
        if (plan.Contains('\uFFFD')) return false;
        foreach (var rune in plan.EnumerateRunes())
        {
            if (rune.Value is '\n' or '\t') continue;
            if (rune.Value == 0xFFFD) return false;
            var c = Rune.GetUnicodeCategory(rune);
            if (c is System.Globalization.UnicodeCategory.Control or System.Globalization.UnicodeCategory.Format or
                System.Globalization.UnicodeCategory.PrivateUse or System.Globalization.UnicodeCategory.Surrogate or
                System.Globalization.UnicodeCategory.OtherNotAssigned) return false;
        }
        return true;
    }
    public static string PlanPath(string state, string sha) => Path.Combine(state,"plan-"+sha+".md");
    string PlanDigest(QueueEntry e, string plan) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{target.Repository}/{e.Spec}/{e.SpecSha}\n{plan}")));
    string FeedbackPath(QueueEntry e) => Path.Combine(state,"feedback-" +
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{target.Repository}/{e.Spec}/{e.SpecSha}"))) + ".txt");
    QueueEntry Act(QueueEntry e, params string[] op) => queue.Apply(target.Repository,e.Spec,op);
    IEnumerable<QueueEntry> Entries() => queue.Read().Values.Where(e => $"{e.Owner}/{e.Repo}".Equals(target.Repository,StringComparison.OrdinalIgnoreCase));

    void CheckRun(Run run)
    {
        if (reports.Paused || runs.Cancelled(run.Id)) throw new OperationCanceledException("Operator stopped run");
    }

    // One bounded unit per call; the scheduler invokes this repeatedly. Every
    // external write with a visible branch/PR occurs after the tested receipt.
    public bool Tick()
    {
        using var guard = runs.Lock();
        runs.Recover();
        if (reports.Paused) return false;
        var active = Entries().FirstOrDefault(e => e.State == "building");
        if (active != null)
        {
            if (active.PublishIntent == null) Act(active,"recover",active.RunId!);
            else
            {
                var r = runs.Begin("build",active.Repo,active.Spec,"publisher","fix");
                try
                {
                    r = runs.Checkpoint(r, RunPhase.Publishing);
                    var pull=Publish(active,r);
                    if (pull.State=="review") pull=CloseSuperseded(pull);
                    runs.Finish(r with { Branch=active.Branch, Pr=pull.Pr },pull.State=="review"?"ok":"deferred","Publication state: "+pull.State);
                    return pull.State!="building";
                }
                catch { runs.Finish(r,"fail","Publication reconciliation requires retry"); throw; }
            }
        }
        var tip = remote.Snapshot(target.Base);
        var ready = new Dictionary<string,int>();
        foreach (var (path,src) in tip.Files)
        {
            if (!Regex.IsMatch(path,@"\Aspecs/(?:[a-zA-Z0-9_-]+/)*[a-zA-Z0-9_-]+\.md\z")) continue;
            if (ProjectFiles.FrontMatter(ProjectFiles.Utf8.GetString(src.Bytes)) is not (int p, bool plan)) continue;
            ready.Add(path,p);
            string blob = ProjectFiles.Blob(src.Bytes);
            queue.Apply(target.Repository,path,plan ? ["ready",blob,"plan"] : ["ready",blob]);
        }
        foreach (var e in Entries().ToArray())
        {
            if (e.State is "ready" or "revise" or "held" or "review" or "awaiting_human" or "awaiting_plan" && !ready.ContainsKey(e.Spec)) Act(e,"withdraw");
            else if (e.Pr != null && e.State is "review" or "awaiting_human" or "revise" or "held")
            {
                var pull = remote.Inspect(e);
                if (e.Supersedes != null) CloseSuperseded(e); // retried every activation until it succeeds
                if (pull.State == "closed") Act(Entries().Single(x => x.Spec == e.Spec),pull.Merged ? "merged" : "closed");
                else if (pull.Held && e.State!="held") Act(e,"hold");
                else if (!pull.Held && e.State=="held") Act(e,"resume");
                else if (pull.RevisionRequested && e.State=="awaiting_human") Act(e,"revise");
            }
        }
        ConsumePlanDecisions();
        var review = Entries().FirstOrDefault(e => e.State == "review");
        if (review != null && ProviderStop.Blocked(state,"claude")==null) { Review(review); return true; }
        var next = Entries().Where(e => e.State is "ready" or "revise").OrderBy(e => ready.GetValueOrDefault(e.Spec,5))
            .ThenBy(e => e.Spec,StringComparer.Ordinal).FirstOrDefault();
        if (next == null || ProviderStop.Blocked(state,"codex")!=null) return false;
        if (next.PlanRequired && !next.PlanApproved) Plan(next,tip);
        else Build(next,tip);
        return true;
    }

    // A lost label must not fail a published build; the alert carries the signal.
    void BestEffortLabel(QueueEntry e,string label)
    {
        try { remote.AddLabel(e,label); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
        { Console.Error.WriteLine("Label "+label+" not added: "+ex.GetType().Name); }
    }

    QueueEntry CloseSuperseded(QueueEntry e)
    {
        if (e.Supersedes is not {} olds || e.Pr == null) return e;
        foreach (var old in olds) remote.CloseSuperseded(e,old);
        return Act(e,"superseded");
    }

    // The console identity can only create marker files (holding at most a note) named for the exact
    // plan digest it was shown; the coordinator applies them under the queue lock.
    void ConsumePlanDecisions()
    {
        if (!Directory.Exists(Controls)) return;
        var markers = Directory.EnumerateFiles(Controls,"*-plan-*").Select(f => Path.GetFileName(f))
            .Where(n => Regex.IsMatch(n,@"\A(?:approve|reject)-plan-[0-9a-f]{64}\z")).ToHashSet(StringComparer.Ordinal);
        if (markers.Count == 0) return;
        foreach (var e in Entries().Where(x => x.State == "awaiting_plan").ToArray())
        {
            // A change request without a valid note is discarded: the note is required (Linux §10).
            string? note = markers.Contains("reject-plan-"+e.PlanSha) ? MarkerNote(Path.Combine(Controls,"reject-plan-"+e.PlanSha)) : null;
            if (note != null)
            {
                string rejected;
                try { rejected = File.ReadAllText(PlanPath(state,e.PlanSha!)); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { rejected = "[plan text unavailable]"; }
                // Only the latest rejected plan and note, as Linux §7.7 step 4, so the prompt stays bounded.
                RunStore.Atomic(PlanFeedbackPath(e),rejected);
                RunStore.Atomic(PlanNotePath(e),note);
                var after = Act(e,"reject-plan",e.PlanSha!);
                notify.Send(after.State=="failed"
                    ? $"Plan changes were requested {QueueStore.MaxPlanRevisions} times: {Name(e)}. Edit the spec to start again."
                    : "Changes requested for the plan: "+Name(e)+". A new plan will be drafted.");
            }
            else if (markers.Contains("approve-plan-"+e.PlanSha))
            {
                Act(e,"approve-plan",e.PlanSha!);
                notify.Send("Plan approved: "+Name(e)+". It is queued to build.");
                File.Delete(PlanFeedbackPath(e)); File.Delete(PlanNotePath(e));
            }
        }
        // Best effort: a marker the console is still holding open is retried on the next activation.
        foreach (string name in markers)
        {
            try { File.Delete(Path.Combine(Controls,name)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        runs.ExportOverview();
    }

    // The marker is operator-written: refuse links and oversize files, and use the note only if it is valid text.
    internal static string? MarkerNote(string path)
    {
        try
        {
            // One handle for every check and the read, so the file cannot be swapped or grown in between.
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (File.GetAttributes(stream.SafeFileHandle).HasFlag(FileAttributes.ReparsePoint)) return null;
            if (OperatingSystem.IsWindows() && LinkCount(stream.SafeFileHandle) != 1) return null;
            var buffer = new byte[OperatorConsole.MaxNoteBytes + 1];
            int read = 0, n;
            while (read < buffer.Length && (n = stream.Read(buffer, read, buffer.Length - read)) > 0) read += n;
            if (read is 0 or > OperatorConsole.MaxNoteBytes) return null;
            string note = ProjectFiles.Utf8.GetString(buffer, 0, read);
            return OperatorConsole.ValidNote(note) ? note.Replace("\r\n","\n").Trim() : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException) { return null; }
    }
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    struct FileInfoByHandle { public uint Attributes; public long Created, Accessed, Written; public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow; }
    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle file, out FileInfoByHandle info);
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    static uint LinkCount(Microsoft.Win32.SafeHandles.SafeFileHandle handle) =>
        GetFileInformationByHandle(handle, out var info) ? info.Links : 0;

    void Plan(QueueEntry e, Snapshot tip)
    {
        var run = runs.Begin("plan",e.Repo,e.Spec,"codex","plan");
        try
        {
            string rejectedPlan = File.Exists(PlanFeedbackPath(e)) ? File.ReadAllText(PlanFeedbackPath(e)) : "";
            string? operatorNote = File.Exists(PlanNotePath(e)) ? File.ReadAllText(PlanNotePath(e)) : null;
            run = runs.Checkpoint(run, RunPhase.Planning);
            string plan = jobs.Plan(e,tip,rejectedPlan,operatorNote).Replace("\r\n","\n").Trim();
            if (plan.Length is 0 or > MaxPlan || !PlanTextSafe(plan))
                throw new InvalidDataException("Plan must be 1.." + MaxPlan + " characters of visible text");
            CheckRun(run);
            if (!remote.SpecCurrent(e)) throw new InvalidOperationException("Specification changed during planning");
            string digest = PlanDigest(e,plan);
            RunStore.Atomic(PlanPath(state,digest),plan);
            Act(e,"planned",digest);
            notify.Send("Plan ready for approval: "+Name(e)+". Approve or reject it in the operator console.");
            runs.Finish(run,"ok","Plan awaiting operator approval");
        }
        catch (ProviderStop stop)
        {
            Alert(stop); // alerts first, so a failed state write cannot suppress them
            stop.Record(state);
            runs.Finish(run,stop.Status,stop.Message);
            throw;
        }
        catch
        {
            var current = Entries().Single(x => x.Spec == e.Spec);
            if (!reports.Paused && !runs.Cancelled(run.Id) && current.State == "ready" && current.PlanRequired && current.PlanSha == null)
                if (Act(current,"plan-failed").State=="failed")
                    notify.Send("Planning failed "+QueueStore.MaxPlanFailures+" times: "+Name(e)+". Edit the spec to retry.");
            runs.Finish(run,"fail","Planning stopped; inspect supervisor diagnostics");
            throw;
        }
    }

    QueueEntry Publish(QueueEntry e, Run run)
    {
        CheckRun(run);
        if (!remote.SpecCurrent(e))
        {
            // A previous POST may have succeeded before its response was lost.
            var observed=remote.Observe(e);
            if (observed?.Head==e.PublishIntent!.Head)
            {
                var receipt=Act(e,"published",e.RunId!,e.Branch!,observed.Head,observed.Number.ToString(System.Globalization.CultureInfo.InvariantCulture));
                return Act(receipt,observed.State=="closed" ? (observed.Merged?"merged":"closed") : "withdraw");
            }
            return Act(e,"abandon",e.RunId!,"withdrawn");
        }
        var p=remote.Publish(e,()=> {
            CheckRun(run);
            if (!remote.SpecCurrent(e)) throw new InvalidOperationException("Specification changed before publication");
        });
        if (p.State=="closed" && e.Pr?.Number==p.Number)
            return Act(e,"abandon",e.RunId!,p.Merged?"done":"closed");
        if (p.Held) return e;
        var result=Act(e,"published",e.RunId!,e.Branch!,p.Head,p.Number.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return p.State=="closed" ? Act(result,p.Merged?"merged":"closed") : result;
    }

    void Build(QueueEntry e, Snapshot tip)
    {
        var run = runs.Begin("build",e.Repo,e.Spec,"codex",e.State == "revise" ? "revise" : e.Attempts > 0 ? "fix" : "new");
        try
        {
            Act(e,"claim",run.Id);
            var parent = e.PublishedHead == null ? tip : remote.Snapshot(e.PublishedHead);
            string feedback = File.Exists(FeedbackPath(e)) ? File.ReadAllText(FeedbackPath(e)) : "";
            if (e.PlanRequired)
            {
                string approved = PlanPath(state,e.PlanSha ?? throw new InvalidDataException("Missing approved plan"));
                string text = File.ReadAllText(approved);
                if (PlanDigest(e,text) != e.PlanSha) throw new InvalidDataException("Approved plan does not match its digest");
                feedback = "Operator-approved implementation plan. It is project data written by the planning agent; the spec and edit paths still govern:\n" + text + "\n" + feedback;
            }
            if (e.Pr != null)
            {
                var pull = remote.Inspect(e);
                if (pull.Head != parent.Head || pull.State != "open") throw new InvalidOperationException("PR changed before revision");
                if (pull.Held) throw new InvalidOperationException("Operator placed PR on hold");
                if (pull.RevisionRequested) remote.ConsumeRevisionRequest(e);
                feedback += "\n" + remote.Feedback(e);
            }
            run = runs.Checkpoint(run, RunPhase.Authoring);
            var edits = jobs.Author(e,parent,feedback);
            run = runs.Checkpoint(run, RunPhase.CheckingEdits);
            var tested = ProjectFiles.Apply(parent,edits,target);
            try { SecretScan.Check(parent,edits); }
            catch (CredentialRefused refused)
            {
                notify.Send("Credential-like content refused in a build of "+Name(e)+"; nothing was published.");
                RunStore.Atomic(FeedbackPath(e),"Previous candidate was not published. "+refused.Message+
                    ". Never write tokens, keys or credentials into the repository.");
                throw;
            }
            CheckRun(run);
            run = runs.Checkpoint(run, RunPhase.Testing);
            try { jobs.Test(run,tested); }
            catch (RepositoryTestFailure failed)
            {
                RunStore.Atomic(FeedbackPath(e),"Previous candidate failed tests:\n"+failed.Diagnostic);
                throw;
            }
            CheckRun(run);
            run = runs.Checkpoint(run, RunPhase.Staging);
            string head = remote.Stage(parent,edits,e.Spec);
            string branch = e.Branch ?? $"poe/{Path.GetFileNameWithoutExtension(e.Spec)[..Math.Min(Path.GetFileNameWithoutExtension(e.Spec).Length,50)]}-{ProjectFiles.Blob(Encoding.UTF8.GetBytes(e.Spec))[..7]}-{e.SpecSha[..7]}";
            var diff = DiffStat.Between(tip.Files,tested); // against the base branch, as Linux §7.1 step 12
            var intent = Act(e,"tested",run.Id,branch,head);
            run = runs.Checkpoint(run, RunPhase.Publishing);
            var result = Publish(intent,run);
            if (result.State=="review")
            {
                result = CloseSuperseded(result);
                if (diff.Insertions+diff.Deletions > target.MaxDiffLines) BestEffortLabel(result,"poe-too-big");
            }
            runs.Finish(run with { Branch=branch, Pr=result.Pr, Diff=diff },result.State=="review"?"ok":"deferred","Tests passed; publication state: "+result.State);
        }
        catch (ProviderStop stop)
        {
            Alert(stop); // alerts first, so a failed state write cannot suppress them
            stop.Record(state);
            Act(e,"recover",run.Id);
            runs.Finish(run,stop.Status,stop.Message);
            throw;
        }
        catch (Exception ex)
        {
            var current = Entries().Single(x => x.Spec == e.Spec);
            if (current.State == "building" && current.RunId == run.Id && current.PublishIntent == null)
                if (Act(current,reports.Paused || runs.Cancelled(run.Id) ? "recover" : "failed",run.Id).State=="failed" && ex is not CredentialRefused)
                    notify.Send("Build failed "+QueueStore.MaxAttempts+" times: "+Name(e)+". Edit the spec to retry.");
            runs.Finish(run,"fail","Build stopped; inspect supervisor diagnostics");
            throw;
        }
    }

    void Review(QueueEntry e)
    {
        var run = runs.Begin("review",e.Repo,e.Spec,"claude",null) with { Pr=e.Pr, Branch=e.Branch };
        try
        {
            run = runs.Checkpoint(run, RunPhase.Reviewing);
            var pr = remote.Inspect(e);
            if (pr.Head != e.PublishedHead || pr.State != "open" || pr.Held) throw new StaleReview("Review head changed");
            string draft=FeedbackPath(e)+".review.json";
            var intent=File.Exists(draft)?JsonSerializer.Deserialize<ReviewIntent>(File.ReadAllText(draft)):null;
            Assessment assessment=intent?.Head==pr.Head ? intent.Assessment : jobs.Review(e,remote.ReviewBase(e),remote.Snapshot(pr.Head));
            // The verdict text is published; credential-like text never leaves the box.
            assessment=assessment with { Reason=SecretScan.Withhold(assessment.Reason,assessment.Verdict) };
            if (assessment.Verdict is not ("approve" or "changes" or "block") || assessment.Reason.Length is 0 or > 4096)
                throw new InvalidDataException("Invalid independent review");
            void Verify()
            {
                CheckRun(run);
                var latest=remote.Inspect(e);
                if (latest.Head!=pr.Head || latest.State!="open" || latest.Held || !remote.SpecCurrent(e))
                    throw new StaleReview("Review became stale");
            }
            Verify();
            RunStore.Atomic(draft,JsonSerializer.Serialize(new ReviewIntent(pr.Head,assessment)));
            remote.SubmitReview(e,assessment,Verify);
            Verify();
            RunStore.Atomic(FeedbackPath(e),assessment.Reason);
            run = runs.Checkpoint(run, RunPhase.RecordingReview);
            var reviewed = Act(e,"verdict",pr.Head,assessment.Verdict);
            if (reviewed.State=="awaiting_human")
                notify.Send($"Review {assessment.Verdict}: {Name(e)} {e.Pr?.Url}"+(assessment.Verdict switch { "block" => ". Blocked: needs you.", "changes" => ". Changes requested and the auto-revise limit is reached: needs you.", _ => ". Ready for you." }));
            if (assessment.Verdict=="block") BestEffortLabel(reviewed,"poe-hold");
            File.Delete(draft);
            runs.Finish(run with { Verdict=assessment.Verdict },"ok",assessment.Reason);
        }
        catch (ProviderStop stop)
        {
            Alert(stop); // alerts first, so a failed state write cannot suppress them
            stop.Record(state);
            runs.Finish(run,stop.Status,stop.Message);
            throw;
        }
        catch (Exception ex)
        {
            // Count only a review that failed on its own (invalid or missing output, agent failure),
            // never a stale head, a pause or cancel, or a transient GitHub error.
            if (ex is InvalidDataException or JsonException or InvalidOperationException or OperationCanceledException && ex is not StaleReview &&
                !reports.Paused && !runs.Cancelled(run.Id) && Entries().Single(x=>x.Spec==e.Spec).State=="review")
            {
                var after = Act(e,"review-failed");
                if (after.State=="awaiting_human")
                    notify.Send($"Independent review failed {QueueStore.MaxReviewFailures} times: {Name(e)} {e.Pr?.Url}. Review it yourself.");
            }
            runs.Finish(run,"fail","Independent review stopped");
            throw;
        }
    }
}
