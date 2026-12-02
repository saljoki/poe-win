using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PoeWin;

internal static class DailyTriage
{
    static HttpClient? PublisherClient(string state)
    {
        try
        {
            var http=GitHubRepository.Publisher(state);
            http.Timeout=TimeSpan.FromSeconds(8);
            return http;
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or CryptographicException or FormatException)
        { return null; }
    }

    internal static string[] Ci(string state,Func<HttpClient?>? openPublisher)
    {
        IReadOnlyDictionary<string,Target> targets;
        HttpClient? publisher;
        try
        {
            // Keep the client and target names from one committed enrollment.
            // The installer can replace them again while the HTTP calls run.
            using var snapshot=File.Open(Path.Combine(state,"enrollment.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
            targets=TargetCatalog.Load(state,allowUnconfigured:true);
            if(targets.Count==0) return ["No repositories configured"];
            publisher=openPublisher==null ? PublisherClient(state) : openPublisher();
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        { return ["CI enrollment unavailable"]; }

        using var github=publisher;
        return targets.Values.Select(target=>
        {
            string status="unavailable";
            if(github!=null)
            {
                try {status=new GitHubRepository(github,target).DefaultHeadCi();}
                catch(Exception ex) when(ex is HttpRequestException or OperationCanceledException or IOException or JsonException or
                    InvalidDataException or InvalidOperationException or KeyNotFoundException or FormatException)
                { /* One denied or unavailable repo does not suppress the local digest or later repositories. */ }
            }
            return $"{target.Repository} {status}";
        }).ToArray();
    }

    internal static string Health(HealthReport? report,bool exists)
    {
        if(report==null) return exists?"Health unreadable":"No health data yet";
        if(report.Net==null || report.Disk==null || report.Limits==null) return "Health unreadable";
        var flags=new List<string>();
        if(report.Paused) flags.Add("paused");
        foreach(var (name,_) in OperatorReports.Targets)
            if(report.Net.TryGetValue(name,out bool ok) && !ok) flags.Add("network "+name);
        if(report.Power?.AcOnline==false) flags.Add("AC lost");
        if(report.Disk.FreeGb<10) flags.Add($"disk {report.Disk.FreeGb} GB");
        foreach(var (provider,until) in new[]{("claude",report.Limits.ClaudeUntil),("codex",report.Limits.CodexUntil),("antigravity",report.Limits.AntigravityUntil)})
            if(until!=null) flags.Add(DateTimeOffset.TryParse(until,CultureInfo.InvariantCulture,DateTimeStyles.None,out var end)?
                $"{provider} limited until {end:u}":provider+" limit unreadable");
        if (report.Live!=null)
            foreach (string state in new[]{"needs_setup","backoff","stopped"})
            {
                int affected=report.Live.Values.Count(repo => repo?.State==state);
                if (affected>0) flags.Add($"Live {state} ({affected})");
            }
        if (report.Issue!=null)
        {
            foreach (string issue in report.Issue.Split("; ",StringSplitOptions.RemoveEmptyEntries))
            {
                string label = issue switch
                {
                    "Queue unreadable" or "Pause state unreadable" or "Limit file unreadable" or "Target access report unreadable" or
                    "Agent role configuration unreadable" or "Overnight enrollment incomplete" or "Overnight enrollment unreadable" or "WhatsApp chat restart limit reached" or
                    "WhatsApp poll stale" or "WhatsApp key rejected" or "WhatsApp poll conflict" or "Live configuration unreadable" => issue,
                    _ when issue.StartsWith("Inaccessible repositories: ",StringComparison.Ordinal) => "Inaccessible repositories",
                    _ when issue.StartsWith("Queue owner conflicts: ",StringComparison.Ordinal) => "Queue owner conflicts",
                    _ => "additional issue in the health report"
                };
                if (!flags.Contains(label)) flags.Add(label);
            }
        }
        return flags.Count==0?"Health OK":"Health: "+string.Join(", ",flags);
    }

    internal static string Notification(string report)
    {
        if(report.Length<=Notifier.MaxText) return report;
        const string remainder="More entries in state/triage.txt";
        int end=report.LastIndexOf('\n',Notifier.MaxText-remainder.Length-1);
        return end < 0 ? remainder : report[..end]+"\n"+remainder;
    }

    internal static string RecentRuns(RunStore store,DateTimeOffset now)
    {
        int buildsOk=0, buildsFailed=0, opened=0, approve=0, changes=0, block=0;
        var cutoff=now.AddHours(-24);
        var publications=new PublicationHistory();
        try
        {
            foreach(var row in store.Rows(completeOnly:true))
            {
                string? Field(string name)
                {
                    if(!row.TryGetProperty(name,out var value) || value.ValueKind!=JsonValueKind.String) return null;
                    // System.Text.Json can parse a row containing an escaped lone
                    // surrogate but throws while decoding that field.
                    try { return value.GetString(); }
                    catch(InvalidOperationException) { return null; }
                }
                if(!DateTimeOffset.TryParse(Field("started"),CultureInfo.InvariantCulture,DateTimeStyles.None,out var started) ||
                    started>now) continue;
                string? job=Field("job"), status=Field("status");
                bool firstReceipt=job=="build" && status=="ok" && publications.FirstReceipt(row,Field("repo"));
                if (started<cutoff) continue;
                if(job=="build")
                {
                    if(status=="ok")
                    {
                        buildsOk++;
                        if (firstReceipt && Field("mode") is ("new" or "fix")) opened++;
                    }
                    else if(status=="fail") buildsFailed++;
                }
                else if(job=="review")
                {
                    switch(Field("verdict")) {case "approve":approve++;break;case "changes":changes++;break;case "block":block++;break;}
                }
            }
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException)
        { return "Last 24h: ledger unreadable"; }
        return $"Last 24h: builds ok={buildsOk} fail={buildsFailed}, reviews approve={approve} changes={changes} block={block}, PRs opened={opened}";
    }
}
