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
public sealed record ReviewIntent(string Head,Assessment Assessment,string? Provider = null,bool? Independent = null);
public sealed record RemotePull(int Number, string Head, string State, bool Merged, bool Held = false, bool RevisionRequested = false);
public interface IRepository
{
    void VerifyAccess();
    Snapshot Snapshot(string revision);
    string Stage(Snapshot parent, Edit[] edits, string spec);
    RemotePull Publish(QueueEntry entry,Action beforeWrite);
    RemotePull? Observe(QueueEntry entry);
    bool SpecCurrent(QueueEntry entry);
    RemotePull Inspect(QueueEntry entry);
    Snapshot ReviewBase(QueueEntry entry);
    void SubmitReview(QueueEntry entry,Assessment assessment,Action beforeWrite,string provider = "claude",bool independent = true);
    string Feedback(QueueEntry entry);
    void ConsumeRevisionRequest(QueueEntry entry);
    void AddLabel(QueueEntry entry, string label);
    bool CloseSuperseded(QueueEntry entry, Pull old); // true if the old PR was already merged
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
    string AuthorProvider => "codex";
    string ReviewerProvider => "claude";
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
    // A setup alert carries the fixed description only. The refused profile entry stays in the local ledger.
    void Alert(ProviderStop stop) => notify.Send(stop.Status switch {
        "auth" => $"{stop.Provider} sign-in needed. Sign in as that account, then run PoeWin.exe login-restored {stop.Provider}.",
        "setup" => $"{stop.Provider} setup check failed: {ProviderStop.Describe(stop.Reason?.Split(':')[0])}. Its work is deferred for {ProviderStop.SetupDeferral.TotalHours:0} hours and no attempt was used. Fix the role account, then run PoeWin.exe provider-check Author or Reviewer.",
        _ => $"{stop.Provider} usage limit reached; its work is deferred for an hour." });
    readonly QueueStore queue = new(state);
    readonly RunStore runs = new(state);
    readonly OperatorReports reports = new(state);
    public const int MaxPlan = 16000;
    string PlanFeedbackPath(QueueEntry e) => FeedbackPath(e) + ".plan.txt";
    string PlanNotePath(QueueEntry e) => FeedbackPath(e) + ".note.txt";
    string Controls => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(state))!,"operator-controls");
    // Refuse text the console would show as blank or reorder: controls other than tab and
    // newline, format/bidi/tag characters (including U+FEFF), line and paragraph separators,
    // private-use and invalid UTF-16, and characters that show nothing.
    public static bool PlanTextSafe(string plan)
    {
        if (plan.Contains('\uFFFD')) return false;
        Rune before = default;
        int next = 0;
        foreach (var rune in plan.EnumerateRunes())
        {
            next += rune.Utf16SequenceLength;
            if (rune.Value is '\n' or '\t') { before = rune; continue; }
            if (rune.Value == 0xFFFD) return false;
            var c = Rune.GetUnicodeCategory(rune);
            if (c is System.Globalization.UnicodeCategory.Control or System.Globalization.UnicodeCategory.Format or
                System.Globalization.UnicodeCategory.PrivateUse or System.Globalization.UnicodeCategory.Surrogate or
                System.Globalization.UnicodeCategory.LineSeparator or System.Globalization.UnicodeCategory.ParagraphSeparator or
                System.Globalization.UnicodeCategory.OtherNotAssigned) return false;
            if (ShowsNothing(rune) && !(rune.Value is 0xFE0E or 0xFE0F && TakesSelector(before, next < plan.Length ? plan[next] : '\0'))) return false;
            before = rune;
        }
        return true;
    }
    // Takes no space or is blank, although Unicode files it under letters, marks or symbols: the fillers of Hangul, Braille,
    // Khitan, hieroglyphs and music, two Khmer vowels, a joiner, and the selectors that pick a form of the character before.
    internal static bool ShowsNothing(Rune rune) => rune.Value is 0x034F or 0x115F or 0x1160 or 0x17B4 or 0x17B5 or (>= 0x180B and <= 0x180D) or 0x180F or
        0x2800 or 0x3164 or (>= 0xFE00 and <= 0xFE0F) or 0xFFA0 or 0x13441 or 0x13442 or 0x16FE4 or 0x1D159 or (>= 0xE0100 and <= 0xE01EF);
    // U+FE0F shows the symbol before it as an emoji and U+FE0E shows it as text, and ordinary plans hold both. Unicode does not
    // file the five characters named here as symbols. A digit, # or * takes a selector only as part of a keycap.
    static bool TakesSelector(Rune before, char after) =>
        !before.IsAscii ? Rune.IsSymbol(before) || before.Value is 0x203C or 0x2049 or 0x2139 or 0x3030 or 0x303D
            : after == '\u20E3' && (Rune.IsDigit(before) || before.Value is '#' or '*');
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

    // The provider that built the branch under review, from the ledger. The author may have been
    // re-enrolled since. Without a ledger row, the current enrollment is the best answer.
    string BuiltBy(QueueEntry e)
    {
        string? agent=null;
        static string? Text(JsonElement row,string name) =>
            row.TryGetProperty(name,out var value) && value.ValueKind==JsonValueKind.String ? value.GetString() : null;
        // An entry reaches review only after its latest authored build produced the published head. That run
        // is recorded as failed when publication was interrupted, and the publisher's recovery run authored
        // nothing. A provider stop built nothing either.
        foreach (var row in runs.Rows())
            if (Text(row,"job")=="build" && Text(row,"repo")==e.Repo && Text(row,"spec")==e.Spec &&
                Text(row,"status") is "ok" or "deferred" or "fail" && Text(row,"agent") is "codex" or "antigravity")
                agent=Text(row,"agent");
        return agent ?? jobs.AuthorProvider;
    }

    internal string Repository => target.Repository;
    internal bool AuthorAvailable => ProviderStop.Blocked(state,jobs.AuthorProvider)==null;
    internal bool ReviewerAvailable => ProviderStop.Blocked(state,jobs.ReviewerProvider)==null;
    internal void CheckQueueOwner() => queue.CheckRepositoryOwner(target.Repository);
    internal void VerifyAccess() => remote.VerifyAccess();

    // The single-target entry point shares the same scheduler used by overnight.
    public bool Tick()
    {
        using var guard = runs.Lock();
        return new Coordinator(state, [this]).Tick([this]);
    }

    internal QueueEntry? Active => Entries().SingleOrDefault(e => e.State == "building");

    internal bool Reconcile(QueueEntry active)
    {
        var r = runs.Begin("build",active.Repo,active.Spec,"publisher","fix");
        try
        {
            r = runs.Checkpoint(r, RunPhase.Publishing);
            var pull=Publish(active,r);
            if (pull.State=="review") pull=CloseSuperseded(pull);
            runs.Finish(r with { Branch=active.Branch, Pr=pull.Pr, PrOpened=active.Pr==null && pull.Pr!=null },pull.State=="review"?"ok":"deferred","Publication state: "+pull.State);
            return pull.State!="building";
        }
        catch { runs.Finish(r,"fail","Publication reconciliation requires retry"); throw; }
    }

    internal IEnumerable<Work> Discover()
    {
        if (Active is {} interrupted) Act(interrupted,"recover",interrupted.RunId!);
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
        foreach (var entry in Entries().Where(e => e.State is "review" or "revise" or "ready"))
            yield return new Work(this, entry, ready.GetValueOrDefault(entry.Spec,5), tip);
    }

    internal void Execute(Work work)
    {
        var entry=work.Entry;
        if (entry.State=="review") Review(entry);
        else if (entry.PlanRequired && !entry.PlanApproved) Plan(entry,work.Tip);
        else Build(entry,work.Tip);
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
        foreach (var old in olds)
            if (remote.CloseSuperseded(e,old)) e = Act(e,"superseded-merged",old.Number.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return Act(e,"superseded");
    }

    // The console identity can only create marker files (holding at most a note) named for the exact
    // plan digest it was shown; the coordinator applies them under the queue lock.
    internal void ConsumePlanDecisions(HashSet<string> markers)
    {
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
    }

    // The marker is operator-written: refuse links and oversize files, and use the note only if it is valid text.
    internal static string? MarkerNote(string path)
    {
        try
        {
            // One handle for every check and the read, so the file cannot be swapped or grown in between.
            using var stream = OperatorFile.OpenRead(path);
            var buffer = new byte[OperatorConsole.MaxNoteBytes + 1];
            int read = 0, n;
            while (read < buffer.Length && (n = stream.Read(buffer, read, buffer.Length - read)) > 0) read += n;
            if (read is 0 or > OperatorConsole.MaxNoteBytes) return null;
            string note = ProjectFiles.Utf8.GetString(buffer, 0, read);
            return OperatorConsole.ValidNote(note) ? note.Replace("\r\n","\n").Trim() : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException) { return null; }
    }
    void Plan(QueueEntry e, Snapshot tip)
    {
        var run = runs.Begin("plan",e.Repo,e.Spec,jobs.AuthorProvider,"plan");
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
        catch (Exception ex)
        {
            var current = Entries().Single(x => x.Spec == e.Spec);
            if (ex is not (RepositoryUnavailable or GitHubRateLimit) && !reports.Paused && !runs.Cancelled(run.Id) && current.State == "ready" && current.PlanRequired && current.PlanSha == null)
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
        var run = runs.Begin("build",e.Repo,e.Spec,jobs.AuthorProvider,e.State == "revise" ? "revise" : e.Attempts > 0 ? "fix" : "new");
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
            runs.Finish(run with { Branch=branch, Pr=result.Pr, PrOpened=e.Pr==null && result.Pr!=null, Diff=diff },result.State=="review"?"ok":"deferred","Tests passed; publication state: "+result.State);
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
                if (Act(current,ex is RepositoryUnavailable or GitHubRateLimit || reports.Paused || runs.Cancelled(run.Id) ? "recover" : "failed",run.Id).State=="failed" && ex is not CredentialRefused)
                    notify.Send("Build failed "+QueueStore.MaxAttempts+" times: "+Name(e)+". Edit the spec to retry.");
            runs.Finish(run,"fail","Build stopped; inspect supervisor diagnostics");
            throw;
        }
    }

    void Review(QueueEntry e)
    {
        var run = runs.Begin("review",e.Repo,e.Spec,jobs.ReviewerProvider,null) with { Pr=e.Pr, Branch=e.Branch };
        try
        {
            var pr = remote.Inspect(e);
            if (pr.Head != e.PublishedHead || pr.State != "open" || pr.Held) throw new StaleReview("Review head changed");
            string draft=FeedbackPath(e)+".review.json";
            var intent=File.Exists(draft)?JsonSerializer.Deserialize<ReviewIntent>(File.ReadAllText(draft)):null;
            bool replay=intent?.Head==pr.Head;
            if (replay) run=run with { Agent=AgentRole.ProviderFor("Reviewer",intent!.Provider) };
            run = runs.Checkpoint(run, RunPhase.Reviewing);
            Assessment assessment=replay ? intent!.Assessment : jobs.Review(e,remote.ReviewBase(e),remote.Snapshot(pr.Head));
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
            // A reviewer on the author's provider is not an independent check, and the published review says so.
            // The answer is stored with the verdict, so a replay after re-enrollment publishes the same text.
            bool independent=replay ? intent!.Independent ?? true : BuiltBy(e)!=run.Agent;
            RunStore.Atomic(draft,JsonSerializer.Serialize(new ReviewIntent(pr.Head,assessment,run.Agent,independent)));
            remote.SubmitReview(e,assessment,Verify,run.Agent,independent);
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
