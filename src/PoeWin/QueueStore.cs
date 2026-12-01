using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Text.Json.Serialization;

namespace PoeWin;

internal sealed class QueueOwnerConflict(string message) : InvalidOperationException(message);

public sealed record Pull(int Number, string Url);
public sealed record PublishIntent(string Branch, string Head, string RunId);
public sealed record QueueEntry(string Repo, string Owner, string Spec, string SpecSha, DateTimeOffset Created)
{
    [JsonRequired] public string State { get; init; } = "ready";
    public string? PrevState { get; init; }
    public string? Branch { get; init; }
    public int Attempts { get; init; }
    public int AutoRevisions { get; init; }
    public string? RunId { get; init; }
    public DateTimeOffset? Started { get; init; }
    public DateTimeOffset Updated { get; init; } = Created;
    [JsonRequired] public PublishIntent? PublishIntent { get; init; }
    public Pull? Pr { get; init; }
    // First coordinator observation of an actual merge. Keep this across spec revisions.
    public Dictionary<int, DateTimeOffset>? MergedPulls { get; init; }
    [JsonIgnore] internal IReadOnlyDictionary<int, DateTimeOffset> ObservedMerges =>
        MergedPulls ?? (State == "done" && Pr != null ? new() { [Pr.Number] = Updated } : []);
    public string? PublishedRun { get; init; }
    public string? PublishedHead { get; init; }
    public string? LastReviewedSha { get; init; }
    public string? LastVerdict { get; init; }
    // Opt-in plan approval (poe-plan: required). PlanSha pins the exact plan the operator saw.
    public bool PlanRequired { get; init; }
    public string? PlanSha { get; init; }
    public bool PlanApproved { get; init; }
    // An open PR from an earlier version of this spec, closed once the new version is published.
    public Pull[]? Supersedes { get; init; }
    public int ReviewFailures { get; init; }
    public int PlanFailures { get; init; }
    public int PlanRevisions { get; init; }
}

// The trusted coordinator owns this file. Each operation reads the latest durable
// state under the writer lock. External publication is reconciled by branch + head.
public sealed class QueueStore(string directory)
{
    static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, RespectRequiredConstructorParameters = true, AllowDuplicateProperties = false };
    public const int MaxAttempts = 3;
    public const int MaxAutoRevisions = 2;
    public const int MaxReviewFailures = 2;
    public const int MaxPlanFailures = 2; // Linux POE_MAX_PLAN_FAILURES; build attempts are separate
    public const int MaxPlanRevisions = 10; // a backstop against forged or runaway change requests
    string QueuePath => Path.Combine(directory, "queue.json");

    public Dictionary<string, QueueEntry> Read()
    {
        try
        {
            using var stream = new FileStream(QueuePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var saved = JsonSerializer.Deserialize<Dictionary<string, QueueEntry?>>(stream, Json)
                ?? throw new InvalidDataException("Queue contains null");
            var entries = new Dictionary<string, QueueEntry>();
            foreach (var (key, entry) in saved)
            {
                if (entry == null || !Valid(entry) || key != entry.Repo + ":" + entry.Spec)
                    throw new InvalidDataException("Invalid queue entry");
                var normalized = entry with { Repo = entry.Repo.ToLowerInvariant(), Owner = entry.Owner.ToLowerInvariant() };
                if (!entries.TryAdd(normalized.Repo + ":" + entry.Spec, normalized))
                    throw new InvalidDataException("Duplicate repository/spec identity");
            }
            if (entries.Values.Where(e => e.State == "building").GroupBy(e => e.Repo).Any(g => g.Count() > 1))
                throw new InvalidDataException("Queue has concurrent build claims");
            return entries;
        }
        catch (FileNotFoundException) { return []; }
    }

    internal void CheckRepositoryOwner(string repository)
    {
        var parts=repository.Split('/');
        var conflict=Read().Values.FirstOrDefault(e=>e.Repo.Equals(parts[1],StringComparison.OrdinalIgnoreCase) &&
            !e.Owner.Equals(parts[0],StringComparison.OrdinalIgnoreCase));
        if (conflict!=null)
            throw new QueueOwnerConflict($"Queue history belongs to {conflict.Owner}/{conflict.Repo}. Restore that target or choose a unique repository name for {repository}.");
    }

    static bool Name(string? s) => s != null && Regex.IsMatch(s, @"\A[A-Za-z0-9][A-Za-z0-9_-]{0,99}\z");
    static bool Spec(string? s) => s != null && Regex.IsMatch(s, @"\Aspecs/(?:[A-Za-z0-9_-]+/)*[A-Za-z0-9_-]+\.md\z");
    internal static bool IsPoeBranch(string? s) => s != null && Regex.IsMatch(s, @"\Apoe/[A-Za-z0-9][A-Za-z0-9_-]{0,100}\z");
    static bool BuildId(string? s) => s != null && Regex.IsMatch(s, @"\Abuild-[a-z0-9-]+-[0-9]{8}-[0-9]{4}-[a-f0-9]{4}\z");

    static bool Valid(QueueEntry e)
    {
        if (!Name(e.Repo) || !Name(e.Owner) || !Spec(e.Spec) || !IsSha(e.SpecSha) ||
            e.Created == default || e.Attempts < 0 || e.AutoRevisions < 0 ||
            e.State is not ("ready" or "building" or "failed" or "review" or "revise" or "awaiting_human" or "held" or "done" or "closed" or "withdrawn" or "awaiting_plan"))
            return false;
        if (e.PlanSha != null && (!e.PlanRequired || !IsPlanSha(e.PlanSha))) return false;
        if (e.PlanApproved && e.PlanSha == null) return false;
        if (e.State == "awaiting_plan" && (e.PlanSha == null || e.PlanApproved)) return false;
        if (e.PlanRequired && !e.PlanApproved && (e.Pr != null || e.State is "building" or "review" or "revise")) return false;
        if (e.State == "building")
        {
            if (!BuildId(e.RunId) || e.Started == null || e.PrevState is not ("ready" or "revise")) return false;
        }
        else if (e.Started != null || e.RunId != null || e.PublishIntent != null) return false;
        if (e.State == "held" && e.PrevState is not ("ready" or "revise" or "review" or "awaiting_human" or "awaiting_plan")) return false;
        if (e.State=="withdrawn" && e.PrevState is not (null or "ready" or "review" or "revise" or "awaiting_human" or "awaiting_plan")) return false;
        if (e.State is not ("building" or "held" or "withdrawn") && e.PrevState != null) return false;
        if (e.PublishIntent is {} intent && (intent.RunId != e.RunId || !IsPoeBranch(intent.Branch) ||
            intent.Branch != e.Branch || !IsSha(intent.Head))) return false;
        if (e.Supersedes is {} olds && (olds.Length is 0 or > 16 || olds.Any(old => old.Number < 1 || (e.Pr != null && old.Number == e.Pr.Number) ||
            !string.Equals(old.Url, $"https://github.com/{e.Owner}/{e.Repo}/pull/{old.Number}", StringComparison.OrdinalIgnoreCase)))) return false;
        if (e.MergedPulls?.Any(m => m.Key < 1 || m.Value == default) == true) return false;
        if (e.ReviewFailures < 0 || e.PlanFailures < 0 || e.PlanRevisions < 0) return false;
        if (e.Pr is {} pr && (pr.Number < 1 || !IsSha(e.PublishedHead) || !BuildId(e.PublishedRun) ||
            !string.Equals(pr.Url, $"https://github.com/{e.Owner}/{e.Repo}/pull/{pr.Number}", StringComparison.OrdinalIgnoreCase))) return false;
        if (e.State is "review" or "revise" or "awaiting_human" or "done" or "closed") return e.Pr != null && IsPoeBranch(e.Branch);
        return true;
    }

    public QueueEntry Apply(string repository, string spec, params string[] action)
    {
        string[] parts = repository.ToLowerInvariant().Split('/');
        Require(parts.Length == 2 && parts.All(Name), "Expected owner/repo");
        Require(Spec(spec), "Expected a relative specs/*.md path");
        string key = parts[1] + ":" + spec;
        using var writer = TakeLock();
        var entries = Read();
        entries.TryGetValue(key, out var e);
        var now = DateTimeOffset.UtcNow;
        if (e != null) Require(string.Equals(e.Owner, parts[0], StringComparison.OrdinalIgnoreCase), "Repository owner differs");
        // Upgrade old committed "done" receipts before any update changes their timestamp or PR.
        if (e is { State: "done", Pr: not null, MergedPulls: null })
            e = e with { MergedPulls = new(e.ObservedMerges) };
        if (action is ["ready", _] or ["ready", _, "plan"])
        {
            string sha = action[1];
            bool plan = action.Length == 3;
            Require(IsSha(sha), "Invalid spec SHA");
            if (e?.SpecSha == sha)
            {
                if (e.State != "withdrawn") return e;
                e=Idle(e,e.PrevState ?? (e.Pr==null?"ready":"review"));
                entries[key]=e with { Updated=now };
                RunStore.Atomic(QueuePath,JsonSerializer.Serialize(entries,Json));
                return entries[key];
            }
            Require(e?.State != "building", "Reconcile the active build before replacing its spec");
            // Every earlier version's PR that may still be open, including from failed or withdrawn entries
            // and any close still pending from a previous edit; closing an already closed PR is a no-op.
            var pending = (e?.Supersedes ?? []).ToList();
            if (e?.Pr != null && e.State is not ("done" or "closed") && !pending.Any(p => p.Number == e.Pr.Number)) pending.Add(e.Pr);
            Pull[]? superseded = pending.Count == 0 ? null : pending.TakeLast(16).ToArray();
            e = new QueueEntry(parts[1], parts[0], spec, sha, e?.Created ?? now) { PlanRequired = plan, Supersedes = superseded, MergedPulls = e?.MergedPulls };
        }
        else
        {
            if (e == null) throw new InvalidOperationException("Unknown queue entry");
            if (action is ["claim", _])
            {
                Require(!new OperatorReports(directory).Paused, "Jobs are paused");
                Require(!entries.Values.Any(item => item.State == "building" && item.Repo == e.Repo), "Another build is active");
            }
            e = Transition(e, action, now);
        }
        if (e.State == "done" && e.Pr != null) e = RecordMerge(e, e.Pr.Number, now);
        entries[key] = e with { Updated = now };
        RunStore.Atomic(QueuePath, JsonSerializer.Serialize(entries, Json));
        return entries[key];
    }

    static QueueEntry Transition(QueueEntry e, string[] action, DateTimeOffset now)
    {
        switch (action)
        {
            case ["claim", var run] when e.State is "ready" or "revise" && (!e.PlanRequired || e.PlanApproved):
                Require(BuildId(run), "Invalid build run ID");
                return e with { State = "building", PrevState = e.State, RunId = run, Started = now };
            case ["failed", var run] when Active(e, run) && e.PublishIntent == null:
                int attempts = e.Attempts + 1;
                return Idle(e, attempts >= MaxAttempts ? "failed" : e.PrevState!) with { Attempts = attempts };
            case ["abandon", var run, var destination] when Active(e,run) && e.PublishIntent!=null &&
                (destination=="withdrawn" || (e.Pr!=null && destination is "closed" or "done")):
                return Idle(e,destination) with { PublishIntent=null, PrevState=destination=="withdrawn"?e.PrevState:null };
            case ["recover", var run] when Active(e, run) && e.PublishIntent == null:
                return Idle(e, e.PrevState!);
            case ["tested", var run, var branch, var head] when Active(e, run):
                Require(IsPoeBranch(branch) && IsSha(head), "Invalid tested branch or head");
                var pending = new PublishIntent(branch, head, run);
                Require(e.PublishIntent == null || e.PublishIntent == pending, "A different publication needs reconciliation");
                return e with { PublishIntent = pending, Branch = branch };
            case ["published", var run, var branch, var head, var number]:
                Require(int.TryParse(number, System.Globalization.NumberStyles.None, null, out int pr) && pr > 0, "Invalid PR number");
                if (e.State == "review" && e.Pr?.Number == pr && e.PublishedHead == head && e.PublishedRun == run && e.Branch == branch) return e;
                Require(Active(e, run) && e.PublishIntent?.Head == head && e.PublishIntent.Branch == branch, "Result does not match pending publication");
                // Attempts count failures only (Linux Poe H7): reaching review restores the full retry budget.
                return Idle(e, "review") with { PublishedHead = head, PublishedRun = run, PublishIntent = null, Attempts = 0, ReviewFailures = 0,
                    Pr = new Pull(pr, $"https://github.com/{e.Owner}/{e.Repo}/pull/{pr}") };
            case ["superseded-merged", var oldNumber] when int.TryParse(oldNumber, out int old) && e.Supersedes?.Any(p => p.Number == old) == true:
                return RecordMerge(e, old, now);
            case ["superseded"] when e.Supersedes != null && e.State != "building": return e with { Supersedes = null };
            case ["review-failed"] when e.State == "review":
                return e with { ReviewFailures = e.ReviewFailures + 1,
                    State = e.ReviewFailures + 1 >= MaxReviewFailures ? "awaiting_human" : "review" };
            case ["verdict", var head, var verdict] when e.State == "review":
                Require(head == e.PublishedHead && verdict is "approve" or "changes" or "block", "Invalid verdict or stale review head");
                bool revise = verdict == "changes" && e.AutoRevisions < MaxAutoRevisions;
                return e with { LastReviewedSha = head, LastVerdict = verdict, State = revise ? "revise" : "awaiting_human", ReviewFailures = 0,
                    AutoRevisions = e.AutoRevisions + (revise ? 1 : 0) };
            case ["revise"] when e.State == "awaiting_human": return e with { State = "revise" };
            case ["planned", var plan] when e.State == "ready" && e.PlanRequired && !e.PlanApproved && e.PlanSha == null:
                Require(IsPlanSha(plan), "Invalid plan digest");
                return e with { State = "awaiting_plan", PlanSha = plan };
            case ["plan-failed"] when e.State == "ready" && e.PlanRequired && !e.PlanApproved && e.PlanSha == null:
                return e with { State = e.PlanFailures + 1 >= MaxPlanFailures ? "failed" : "ready", PlanFailures = e.PlanFailures + 1 };
            case ["approve-plan", var plan] when e.State == "awaiting_plan":
                Require(plan == e.PlanSha, "Stale plan approval");
                return e with { State = "ready", PlanApproved = true };
            // A rejection is the operator steering the plan, so it is not a failure (Linux "request changes").
            case ["reject-plan", var plan] when e.State == "awaiting_plan":
                Require(plan == e.PlanSha, "Stale plan rejection");
                return e with { State = e.PlanRevisions + 1 >= MaxPlanRevisions ? "failed" : "ready", PlanSha = null, PlanRevisions = e.PlanRevisions + 1 };
            case ["hold"] when e.State is "ready" or "revise" or "review" or "awaiting_human" or "awaiting_plan":
                return e with { State = "held", PrevState = e.State };
            case ["resume"] when e.State == "held": return Idle(e, e.PrevState!);
            case ["merged"] when e.Pr != null && e.State != "building": return Idle(e,"done");
            case ["closed"] when e.Pr != null && e.State != "building": return Idle(e,"closed");
            case ["withdraw"] when e.State != "building": return Idle(e,"withdrawn") with { PrevState=e.State=="held"?e.PrevState:e.State is "ready" or "review" or "revise" or "awaiting_human" or "awaiting_plan"?e.State:null };
            default: throw new InvalidOperationException("Queue transition refused from " + e.State);
        }
    }

    static QueueEntry RecordMerge(QueueEntry entry, int pr, DateTimeOffset observed)
    {
        var history = entry.MergedPulls ?? [];
        if (history.ContainsKey(pr)) return entry;
        return entry with { MergedPulls = new(history) { [pr] = observed } };
    }

    static QueueEntry Idle(QueueEntry e, string state) => e with { State = state, PrevState = null, RunId = null, Started = null };
    static bool Active(QueueEntry e, string run) => e.State == "building" && e.RunId == run;
    public static bool IsPlanSha(string? value) => value != null && Regex.IsMatch(value, @"\A[0-9a-f]{64}\z");
    static bool IsSha(string? value) => value != null && Regex.IsMatch(value, @"\A[0-9a-f]{40}\z");
    static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }

    FileStream TakeLock()
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            try { return new(Path.Combine(directory, "queue.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (clock.Elapsed < TimeSpan.FromSeconds(10)) { Thread.Sleep(50); }
        }
    }
}
