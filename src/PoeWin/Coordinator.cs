using System.Text.Json;
using System.Text.RegularExpressions;

namespace PoeWin;

internal sealed record Work(Pipeline Pipeline, QueueEntry Entry, int Priority, Snapshot Tip);

internal sealed class ActivationFailure(string message) : Exception(message);

internal sealed class Coordinator(string state, IReadOnlyList<Pipeline> targets, Notifier? notifier = null)
{
    readonly RunStore runs = new(state);
    readonly OperatorReports reports = new(state);
    readonly HashSet<Pipeline> deferred = [];

    readonly HashSet<string> inaccessible = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> ownerConflicts = new(StringComparer.OrdinalIgnoreCase);
    void RecordAccess() => RunStore.Atomic(Path.Combine(state,"target-access.json"),
        JsonSerializer.Serialize(new TargetAccessReport(inaccessible.Order(StringComparer.Ordinal).ToArray(),
            ownerConflicts.Order(StringComparer.Ordinal).ToArray())));

    void Skip(Pipeline target, QueueOwnerConflict? conflict=null)
    {
        deferred.Add(target);
        if ((conflict==null ? inaccessible : ownerConflicts).Add(target.Repository))
            (notifier ?? new Notifier(state)).Send(conflict?.Message ?? "Publisher cannot access repository " + target.Repository + ". Skipped for this activation.");
        RecordAccess();
    }

    // Called with the supervisor lock, so installer swaps and local claims cannot race an activation.
    internal int Run(int maxUnits)
    {
        if (maxUnits is < 1 or > 16) throw new ArgumentOutOfRangeException(nameof(maxUnits));
        runs.Recover();
        if (reports.Paused) return 0;
        var available = new List<Pipeline>();
        inaccessible.Clear();
        ownerConflicts.Clear();
        deferred.Clear();
        var failures = new List<string>();
        void DeferFailed(Pipeline target, Exception error)
        {
            deferred.Add(target);
            // Repository content, external error messages and credentials must not enter alerts.
            string cause = error is GitHubRateLimit ? "GitHub API rate limit" : error.GetType().Name;
            failures.Add(target.Repository + " (" + cause + ")");
        }

        int units=0;
        string? summary=null;
        try
        {
            foreach (var target in targets)
            {
                try { target.CheckQueueOwner(); }
                catch (QueueOwnerConflict ex)
                {
                    Skip(target,ex);
                    continue;
                }
                try { target.VerifyAccess(); available.Add(target); }
                catch (RepositoryUnavailable) { Skip(target); }
                catch (Exception ex) when (IsTargetFailure(ex)) { DeferFailed(target,ex); }
            }
            RecordAccess();
            while (units < maxUnits)
            {
                Pipeline? current = null;
                try { if (!Tick(available,out current)) break; }
                catch (ProviderStop) { /* Pipeline recorded this provider's stop for every target. */ }
                catch (Exception ex) when (current != null && IsTargetFailure(ex)) { DeferFailed(current,ex); }
                units++;
            }
        }
        finally
        {
            if (failures.Count!=0)
            {
                summary="Overnight work failed for "+string.Join(", ",failures)+".";
                (notifier ?? new Notifier(state)).Send(summary);
            }
        }
        if (summary!=null) throw new ActivationFailure(summary);
        return units;
    }

    // An HTTP deadline is local to this target. Operator pause and cancellation stop the activation.
    static bool IsTargetFailure(Exception ex) => ex is not (ProviderStop or OperationCanceledException) ||
        ex is TaskCanceledException { InnerException: TimeoutException };

    internal bool Tick(IReadOnlyList<Pipeline> available) => Tick(available,out _);

    bool Tick(IReadOnlyList<Pipeline> available, out Pipeline? current)
    {
        current = null;
        runs.Recover();
        if (reports.Paused) return false;
        ApplyDecisions();
        var eligible=available.Where(p => !deferred.Contains(p)).ToArray();
        foreach (var pipeline in eligible)
        {
            current = pipeline;
            if (pipeline.Active is not { PublishIntent: not null } active) continue;
            try { if (!pipeline.Reconcile(active)) deferred.Add(pipeline); }
            catch (RepositoryUnavailable) { Skip(pipeline); }
            return true;
        }

        var all=new List<Work>();
        foreach (var pipeline in eligible)
        {
            current = pipeline;
            try { all.AddRange(pipeline.Discover().ToArray()); }
            catch (RepositoryUnavailable) { Skip(pipeline); }
        }
        current = null;
        var next=ProviderStop.Blocked(state,"claude")==null
            ? all.Where(w=>w.Entry.State=="review").OrderBy(w=>w.Entry.Updated).ThenBy(w=>w.Entry.Repo,StringComparer.Ordinal)
                .ThenBy(w=>w.Entry.Spec,StringComparer.Ordinal).FirstOrDefault()
            : null;
        if (next==null && ProviderStop.Blocked(state,"codex")==null)
            next=all.Where(w=>w.Entry.State is "revise" or "ready").OrderBy(w=>w.Entry.State=="revise"?0:1)
                .ThenBy(w=>w.Priority).ThenBy(w=>w.Entry.Created).ThenBy(w=>w.Entry.Repo,StringComparer.Ordinal)
                .ThenBy(w=>w.Entry.Spec,StringComparer.Ordinal).FirstOrDefault();
        if (next==null) return false;
        current = next.Pipeline;
        try { next.Pipeline.Execute(next); }
        catch (RepositoryUnavailable) { Skip(next.Pipeline); }
        return true;
    }

    void ApplyDecisions()
    {
        string controls=Path.Combine(Path.GetDirectoryName(Path.GetFullPath(state))!,"operator-controls");
        if (!Directory.Exists(controls)) return;
        var markers=Directory.EnumerateFiles(controls,"*-plan-*").Select(Path.GetFileName).OfType<string>()
            .Where(n=>Regex.IsMatch(n,@"\A(?:approve|reject)-plan-[0-9a-f]{64}\z")).ToHashSet(StringComparer.Ordinal);
        if (markers.Count==0) return;
        foreach (var target in targets) target.ConsumePlanDecisions(markers);
        foreach (string name in markers)
        {
            try { File.Delete(Path.Combine(controls,name)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        runs.ExportOverview();
    }
}
