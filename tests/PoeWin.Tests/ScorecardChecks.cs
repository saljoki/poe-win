using System.Text.Json;
using PoeWin;

static class ScorecardChecks
{
    public static void Run(Action<bool, string> check)
    {
        var today = new DateOnly(2026, 11, 20);
        DateTimeOffset Day(int offset) => new(today.AddDays(offset).ToDateTime(new(12, 0), DateTimeKind.Local));
        JsonElement Row(int day, string job, string status, object? seconds = null, string? mode = null, int? pr = null, string? verdict = null) =>
            JsonSerializer.SerializeToElement(new { started = Day(day), job, status, duration_s = seconds, mode, pr = pr.HasValue ? new { number = pr } : null, verdict });

        var rows = new List<JsonElement> {
            Row(-2, "build", "ok", 120, "new", 7),
            Row(-2, "build", "ok", 180, "revise", 7),
            Row(-2, "review", "ok", verdict: "changes"), Row(-2, "review", "fail"),
            Row(-1, "review", "ok", verdict: "approve"), Row(-1, "review", "ok", verdict: "block"),
            Row(0, "build", "ok", 600, "fix", 9), Row(0, "build", "ok", 0, "new"),
            Row(0, "build", "fail", 9000, "revise", 7), Row(0, "build", "deferred", mode: "revise"),
            Row(0, "review", "auth"), Row(0, "plan", "ok", verdict: "approve"),
            Row(1, "build", "ok", 800), Row(-366, "build", "ok", 800)
        };
        QueueEntry Merges(string repo, params (int Pr, int Day)[] receipts) => new(repo, "owner", "specs/a.md", new string('a',40), Day(-4))
            { MergedPulls = receipts.ToDictionary(r => r.Pr, r => Day(r.Day)) };
        var history = Scorecard.Build(rows, [Merges("one", (7, -2), (8, -4)), Merges("two",(7,0)), Merges("one",(7,0))], today);
        var three = history.Window(3);
        check(three.Nights[0] == new ScoreNight(today.AddDays(-2),2,0,2,1,0,0) &&
            three.Nights[2] == new ScoreNight(today,2,1,1,1,0,1), "scorecard buckets reviews without verdicts and distinguishes opened PRs from revisions");
        check(three.Totals.BuildSuccessRate == 4d/5 && three.Totals.ApproveRateFirstPass == 1d/3 &&
            three.Totals.AutoRevisions == 3, "scorecard counts only decided outcomes in rates and every revision attempt");
        check(three.Totals.PrsMerged == 2 && history.Window(2).Totals.PrsMerged == 1 &&
            history.Window(366).Totals.PrsMerged == 3, "scorecard deduplicates merges per repository and uses their first observation");
        check(three.Totals.MedianBuildMinutes == 2.5 && history.Window(1).Totals.MedianBuildMinutes == 5 &&
            history.Window(366).Totals.BuildSuccessRate == 4d/5, "scorecard computes even median across days and excludes failed or out-of-window builds");
        rows.Add(Row(0, "build", "ok", 480)); rows.Add(Row(0, "build", "ok", "300")); rows.Add(Row(0, "build", "ok", -1));
        check(Scorecard.Build(rows, [], today).Window(1).Totals.MedianBuildMinutes == 8, "scorecard odd median excludes missing or malformed duration samples");
        var noDecisions = Scorecard.Build([Row(0,"review","fail"), Row(0,"build","paused")], null, today).Window(14);
        check(noDecisions.Nights.Length == 14 && noDecisions.Nights[0].Date == today.AddDays(-13) &&
            noDecisions.Totals == new ScoreTotals(null, null, 0, null, null), "scorecard preserves unknown rates, median and unreadable merge source");
        var zero = Scorecard.Build([Row(0, "build", "fail"),Row(0, "review","ok",verdict:"block")], [], today).Window(1).Totals;
        check(zero == new ScoreTotals(0, 0, 0, 0, null), "scorecard distinguishes zero from no observations");
        check(Scorecard.Days("2.9") == 2 && Scorecard.Days("500") == 366 &&
            new[] { "", "-1", "0", "Infinity", "x" }.All(s => Scorecard.Days(s) == 14), "scorecard clamps the calendar window and defaults invalid requests");
    }

    public static void MergeReceipts(string root, Action<bool,string> check)
    {
        var directory = Directory.CreateDirectory(Path.Combine(root,"score-queue")).FullName;
        var queue = new QueueStore(directory);
        string spec = "specs/a.md", sha = new('a',40), replacement = new('b',40), id = "build-demo-20261120-0800-1234";
        QueueEntry Act(params string[] steps) => queue.Apply("owner/demo", spec, steps);
        void Publish(int n)
        {
            Act("claim",id); Act("tested", id, "poe/fix", sha); Act("published",id,"poe/fix",sha,n.ToString());
        }
        Act("ready",sha); Publish(3);
        var observed = Act("merged").ObservedMerges[3];
        check(Act("merged").ObservedMerges[3] == observed && Act("ready",replacement).ObservedMerges[3] == observed,
            "merge receipt survives repeated observation and replacement of the spec");
        Publish(4); Act("verdict",sha,"changes"); Act("claim",id); Act("tested",id,"poe/fix",sha);
        check(Act("abandon",id,"done").ObservedMerges.Keys.Order().SequenceEqual([3,4]), "merge during publication recovery also writes a durable receipt");
        Act("ready",sha); Publish(5); Act("closed"); Act("ready",replacement); Publish(6); Act("ready",sha);
        Act("superseded-merged","6"); Act("superseded-merged","6"); Act("superseded");
        check(new QueueStore(directory).Read().Single().Value.ObservedMerges.Keys.Order().SequenceEqual([3,4,6]),
            "superseded merges survive retries and queue restart while closed PRs stay excluded");

        // Before receipts existed, a retained done entry supplies an observed merge with its original timestamp.
        Publish(8); Act("merged");
        string path = Path.Combine(directory,"queue.json");
        var saved = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        var entry = saved.Single().Value!.AsObject();
        entry.Remove("merged_pulls"); DateTimeOffset past = DateTimeOffset.UtcNow.AddDays(-7);
        entry["updated"] = past; File.WriteAllText(path,saved.ToJsonString());
        check(Act("ready",replacement).ObservedMerges.Single().Equals(KeyValuePair.Create(8,past)),
            "legacy terminal receipt preserves its observation time on spec replacement");
    }
}
