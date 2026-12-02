using System.Globalization;
using System.Text.Json;

namespace PoeWin;

internal sealed record ScoreNight(DateOnly Date, int BuildsOk, int BuildsFail, int Reviews, int PrsOpened, int Approvals, int Plans);
internal sealed record ScoreTotals(double? BuildSuccessRate, double? ApproveRateFirstPass, int AutoRevisions, int? PrsMerged, double? MedianBuildMinutes);
internal sealed record ScoreWindow(int Days, ScoreNight[] Nights, ScoreTotals Totals);

// The coordinator exports aggregate counts only. Totals[n-1] covers the latest n calendar nights.
// Keeping the rolling medians here avoids exposing raw runs or a growing list of samples to the web account.
internal sealed record Scorecard(ScoreNight[] Nights, ScoreTotals[] Totals)
{
    internal const int MaxDays = 366, DefaultDays = 14;
    internal static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    internal ScoreWindow Window(int days) => new(days, Nights[^days..], Totals[days - 1]);
    internal static int Days(string? value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var days) && double.IsFinite(days) && days >= 1
            ? (int)Math.Min(MaxDays, days) : DefaultDays;

    sealed class Bucket
    {
        public int Ok, Fail, Reviews, Opened, Approvals, Decisions, Revisions, Merged, Plans;
        public readonly List<double> Seconds = [];
    }

    internal static Scorecard Build(IEnumerable<JsonElement> rows, IEnumerable<QueueEntry>? queue, DateOnly today)
    {
        var buckets = Enumerable.Range(0, MaxDays).Select(_ => new Bucket()).ToArray();
        var start = today.AddDays(1 - MaxDays);
        Bucket? ByDate(DateTimeOffset time)
        {
            int i = DateOnly.FromDateTime(time.LocalDateTime).DayNumber - start.DayNumber;
            return i >= 0 && i < MaxDays ? buckets[i] : null;
        }
        // System.Text.Json can parse an escaped lone surrogate but refuses to decode it.
        static string? Text(JsonElement row, string key)
        {
            if (!row.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.String) return null;
            try { return value.GetString(); }
            catch (InvalidOperationException) { return null; }
        }

        foreach (var row in rows)
        {
            if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("started", out var stamp) ||
                stamp.ValueKind != JsonValueKind.String || !stamp.TryGetDateTimeOffset(out var time) || ByDate(time) is not {} day) continue;
            string? status = Text(row, "status");
            switch (Text(row, "job"))
            {
                case "build":
                    string? mode = Text(row, "mode");
                    if (mode == "revise") day.Revisions++;
                    if (status == "fail") day.Fail++;
                    if (status != "ok") break;
                    day.Ok++;
                    if (mode is "new" or "fix" && row.TryGetProperty("pr", out var pr) && pr.ValueKind == JsonValueKind.Object &&
                        pr.TryGetProperty("number", out var number) && number.ValueKind == JsonValueKind.Number &&
                        number.TryGetInt32(out var n) && n > 0 &&
                        (!row.TryGetProperty("pr_opened",out var receipt) || receipt.ValueKind!=JsonValueKind.False)) day.Opened++;
                    if (row.TryGetProperty("duration_s", out var value) && value.ValueKind == JsonValueKind.Number &&
                        value.TryGetDouble(out var seconds) && double.IsFinite(seconds) && seconds >= 0) day.Seconds.Add(seconds);
                    break;
                case "review":
                    day.Reviews++;
                    string? verdict = Text(row, "verdict");
                    if (verdict is "approve" or "changes" or "block") day.Decisions++;
                    if (verdict == "approve") day.Approvals++;
                    break;
                case "plan" when status == "ok": day.Plans++; break;
            }
        }

        if (queue != null)
        {
            var observed = queue.SelectMany(e => e.ObservedMerges.Select(m => (e.Owner, e.Repo, m.Key, m.Value)));
            foreach (var pr in observed.GroupBy(m => (m.Owner, m.Repo, m.Key)))
                if (ByDate(pr.Min(m => m.Value)) is {} day) day.Merged++;
        }

        var nights = new ScoreNight[MaxDays];
        var totals = new ScoreTotals[MaxDays];
        var lower = new PriorityQueue<double, double>(); // negate priorities for a max-heap
        var upper = new PriorityQueue<double, double>();
        int ok = 0, fail = 0, approvals = 0, decisions = 0, revisions = 0, merged = 0;
        for (int i = MaxDays - 1; i >= 0; i--)
        {
            var d = buckets[i];
            nights[i] = new(start.AddDays(i), d.Ok, d.Fail, d.Reviews, d.Opened, d.Approvals, d.Plans);
            ok += d.Ok; fail += d.Fail; approvals += d.Approvals; decisions += d.Decisions; revisions += d.Revisions; merged += d.Merged;
            foreach (double seconds in d.Seconds)
            {
                upper.Enqueue(seconds, seconds);
                double low = upper.Dequeue();
                lower.Enqueue(low, -low);
                if (lower.Count > upper.Count)
                {
                    double high = lower.Dequeue();
                    upper.Enqueue(high, high);
                }
            }
            double? median = upper.Count == 0 ? null : lower.Count < upper.Count ? upper.Peek() / 60
                : lower.Peek() / 120 + upper.Peek() / 120;
            totals[MaxDays - 1 - i] = new(ok + fail == 0 ? null : (double)ok / (ok + fail),
                decisions == 0 ? null : (double)approvals / decisions, revisions, queue == null ? null : merged, median);
        }
        return new(nights, totals);
    }
}
