using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PoeWin;

public sealed record Pull(int Number, string Url);
public sealed record PublishIntent(string Branch, string Head, string RunId);
public sealed record QueueEntry(string Repo, string Owner, string Spec, string SpecSha, DateTimeOffset Created)
{
    public string State { get; init; } = "ready";
    public string? PrevState { get; init; }
    public string? Branch { get; init; }
    public int Attempts { get; init; }
    public int AutoRevisions { get; init; }
    public string? RunId { get; init; }
    public DateTimeOffset? Started { get; init; }
    public DateTimeOffset Updated { get; init; } = Created;
    public PublishIntent? PublishIntent { get; init; }
    public Pull? Pr { get; init; }
    public string? PublishedRun { get; init; }
    public string? PublishedHead { get; init; }
    public string? LastReviewedSha { get; init; }
    public string? LastVerdict { get; init; }
}

// The trusted coordinator owns this file. Each operation reads the latest durable
// state under the writer lock. External publication is reconciled by branch + head.
public sealed class QueueStore(string directory)
{
    static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    public const int MaxAttempts = 3;
    public const int MaxAutoRevisions = 2;
    string QueuePath => Path.Combine(directory, "queue.json");

    public Dictionary<string, QueueEntry> Read()
    {
        try
        {
            using var stream = new FileStream(QueuePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return JsonSerializer.Deserialize<Dictionary<string, QueueEntry>>(stream, Json)
                ?? throw new InvalidDataException("Queue contains null");
        }
        catch (FileNotFoundException) { return []; }
    }

    public QueueEntry Apply(string repository, string spec, params string[] action)
    {
        string[] parts = repository.Split('/');
        Require(parts.Length == 2 && parts.All(s => Regex.IsMatch(s, @"\A[A-Za-z0-9][A-Za-z0-9_-]{0,99}\z")), "Expected owner/repo");
        Require(Regex.IsMatch(spec, @"\Aspecs/(?:[A-Za-z0-9_-]+/)*[A-Za-z0-9_-]+\.md\z"), "Expected a relative specs/*.md path");
        string key = parts[1] + ":" + spec;
        using var writer = TakeLock();
        var entries = Read();
        entries.TryGetValue(key, out var e);
        var now = DateTimeOffset.UtcNow;
        if (e != null) Require(string.Equals(e.Owner, parts[0], StringComparison.OrdinalIgnoreCase), "Repository owner differs");
        if (action is ["ready", var sha])
        {
            Require(IsSha(sha), "Invalid spec SHA");
            if (e?.SpecSha == sha) return e;
            Require(e?.State != "building", "Reconcile the active build before replacing its spec");
            e = new QueueEntry(parts[1], parts[0], spec, sha, e?.Created ?? now);
        }
        else
        {
            if (e == null) throw new InvalidOperationException("Unknown queue entry");
            if (action is ["claim", _])
            {
                Require(!new OperatorReports(directory).Paused, "Jobs are paused");
                Require(!entries.Values.Any(item => item.State == "building"), "Another build is active");
            }
            e = Transition(e, action, now);
        }
        entries[key] = e with { Updated = now };
        RunStore.Atomic(QueuePath, JsonSerializer.Serialize(entries, Json));
        return entries[key];
    }

    static QueueEntry Transition(QueueEntry e, string[] action, DateTimeOffset now)
    {
        switch (action)
        {
            case ["claim", var run] when e.State is "ready" or "revise":
                Require(Regex.IsMatch(run, @"\Abuild-[a-z0-9-]+-[0-9]{8}-[0-9]{4}-[a-f0-9]{4}\z"), "Invalid build run ID");
                return e with { State = "building", PrevState = e.State, RunId = run, Started = now };
            case ["failed", var run] when Active(e, run) && e.PublishIntent == null:
                int attempts = e.Attempts + 1;
                return Idle(e, attempts >= MaxAttempts ? "failed" : e.PrevState!) with { Attempts = attempts };
            case ["recover", var run] when Active(e, run) && e.PublishIntent == null:
                return Idle(e, e.PrevState!);
            case ["tested", var run, var branch, var head] when Active(e, run):
                Require(Regex.IsMatch(branch, @"\Apoe/[A-Za-z0-9][A-Za-z0-9_-]{0,100}\z") && IsSha(head), "Invalid tested branch or head");
                var pending = new PublishIntent(branch, head, run);
                Require(e.PublishIntent == null || e.PublishIntent == pending, "A different publication needs reconciliation");
                return e with { PublishIntent = pending, Branch = branch };
            case ["published", var run, var head, var number]:
                Require(int.TryParse(number, System.Globalization.NumberStyles.None, null, out int pr) && pr > 0, "Invalid PR number");
                if (e.State == "review" && e.Pr?.Number == pr && e.PublishedHead == head && e.PublishedRun == run) return e;
                Require(Active(e, run) && e.PublishIntent?.Head == head, "Result does not match pending publication");
                return Idle(e, "review") with { PublishedHead = head, PublishedRun = run, PublishIntent = null,
                    Pr = new Pull(pr, $"https://github.com/{e.Owner}/{e.Repo}/pull/{pr}") };
            case ["verdict", var head, var verdict] when e.State == "review":
                Require(head == e.PublishedHead && verdict is "approve" or "changes" or "block", "Invalid verdict or stale review head");
                bool revise = verdict == "changes" && e.AutoRevisions < MaxAutoRevisions;
                return e with { LastReviewedSha = head, LastVerdict = verdict, State = revise ? "revise" : "awaiting_human",
                    AutoRevisions = e.AutoRevisions + (revise ? 1 : 0) };
            case ["revise"] when e.State == "awaiting_human": return e with { State = "revise" };
            case ["hold"] when e.State is "ready" or "revise" or "review" or "awaiting_human":
                return e with { State = "held", PrevState = e.State };
            case ["resume"] when e.State == "held": return Idle(e, e.PrevState!);
            case ["merged"] when e.Pr != null && e.State != "building": return Idle(e,"done");
            case ["closed"] when e.Pr != null && e.State != "building": return Idle(e,"closed");
            case ["withdraw"] when e.State != "building": return Idle(e,"withdrawn");
            default: throw new InvalidOperationException("Queue transition refused from " + e.State);
        }
    }

    static QueueEntry Idle(QueueEntry e, string state) => e with { State = state, PrevState = null, RunId = null, Started = null };
    static bool Active(QueueEntry e, string run) => e.State == "building" && e.RunId == run;
    static bool IsSha(string value) => Regex.IsMatch(value, @"\A[0-9a-f]{40}\z");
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
