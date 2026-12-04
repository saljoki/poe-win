using System.Text.Json;
using System.Text.Json.Serialization;

namespace PoeWin;

internal sealed record TargetAccessReport(
    [property: JsonPropertyName("inaccessible")] string[] Inaccessible,
    [property: JsonPropertyName("owner_conflicts")] string[] OwnerConflicts)
{
    internal static TargetAccessReport Read(Stream input)
    {
        using var document=JsonDocument.Parse(input);
        var root=document.RootElement;
        // The earlier report stored only inaccessible repositories as an array.
        var report=root.ValueKind==JsonValueKind.Array
            ? new TargetAccessReport(root.Deserialize<string[]>()!,[])
            : root.Deserialize<TargetAccessReport>();
        return report is { Inaccessible: not null, OwnerConflicts: not null }
            ? report : throw new JsonException("Incomplete target access report");
    }
}

public sealed record HealthDisk(long FreeGb);
public sealed record HealthPower(bool AcOnline, int? BatteryPct);
public sealed record HealthLimits(string? ClaudeUntil, string? CodexUntil, string? AntigravityUntil=null);
public sealed record HealthAuth(string Claude, string Codex, [property: JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] string? Antigravity=null);
public sealed record HealthVersions(string Claude, string Codex, [property: JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] string? Antigravity=null);
public sealed record HealthReport(DateTimeOffset Updated, bool Paused, string? Issue, HealthDisk Disk, Dictionary<string,bool> Net,
    Dictionary<string,int> NetFailures, HealthPower? Power, HealthLimits Limits, HealthAuth Auth, HealthVersions Versions, Dictionary<string, LiveRepoStatus>? Live = null)
{
    public Dictionary<string,string>? RoleProviders { get; init; }
    public IReadOnlyList<TaskTime>? Schedule {get;init;}
}

public sealed class OperatorReports(string state)
{
    internal string LiveStatusPath { get; init; } = LiveStatus.FilePath;
    public bool SystemPaused => Present("PAUSE") || Present("hard-pause");

    internal (bool Paused,string? Reason) PauseDetails()
    {
        const string unavailable="Administrator pause: reason unavailable";
        try
        {
            if(!Present("hard-pause")) return (Present("PAUSE"),null);
            using var file=OperatorFile.OpenRead(Path.Combine(state,"hard-pause"),FileShare.ReadWrite|FileShare.Delete);
            if(file.Length>1024) return (true,unavailable);
            using var reader=new StreamReader(file,new System.Text.UTF8Encoding(false,true),detectEncodingFromByteOrderMarks:false);
            char[] bounded=new char[202];
            int count=reader.ReadBlock(bounded,0,bounded.Length);
            if (reader.Peek()!=-1) return (true,unavailable);
            string reason=new string(bounded,0,count);
            if(reason.EndsWith("\r\n",StringComparison.Ordinal)) reason=reason[..^2];
            else if(reason.EndsWith('\n')) reason=reason[..^1];
            if(reason.Length is 0 or >200 || reason.Any(char.IsControl) || !OperatorConsole.ValidNote(reason))
                return (true,unavailable);
            return (true,reason);
        }
        catch(Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.DecoderFallbackException)
        {return (true,unavailable);}
    }
    public bool Paused => SystemPaused ||
        OperatorConsole.Present(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(state))!,"operator-controls","PAUSE"));

    bool Present(string name)
    {
        try { _ = File.GetAttributes(Path.Combine(state, name)); return true; }
        catch (FileNotFoundException) { return false; }
    }

    public static readonly (string Name, string Url)[] Targets =
        [("github","https://api.github.com"),("anthropic","https://api.anthropic.com"),("openai","https://chatgpt.com"),("telegram","https://api.telegram.org"),("whatsapp","https://api.whatsapp.com")];

    // Linux Poe §7.4. Health never takes the build lock and remains available during a pause.
    // network: injectable for tests; power: null where the platform reports none.
    public void Health(HttpMessageHandler? network = null, Notifier? notify = null, (bool Ac, int? Battery)? power = null)
    {
        FileStream guard;
        try { guard = new FileStream(Path.Combine(state, "health.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { return; } // another health check is running (Linux: flock -n .lock-health)
        using (guard) HealthLocked(network, notify, power);
    }

    void HealthLocked(HttpMessageHandler? network, Notifier? notify, (bool Ac, int? Battery)? power)
    {
        string? issue = null;
        bool paused = true;
        try { paused = Paused; } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { issue = "Pause state unreadable"; }
        try { _ = new QueueStore(state).Read(); }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException or InvalidDataException)
        { issue = "Queue unreadable"; }
        string? enrollmentIssue=null;
        try { if (TargetCatalog.EnrollmentIncomplete(state)) enrollmentIssue="Overnight enrollment incomplete"; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { enrollmentIssue="Overnight enrollment unreadable"; }
        if (enrollmentIssue!=null) issue=issue==null ? enrollmentIssue : issue+"; "+enrollmentIssue;
        try
        {
            using var access=new FileStream(Path.Combine(state,"target-access.json"),FileMode.Open,FileAccess.Read,FileShare.Read | FileShare.Delete);
            var accessReport=TargetAccessReport.Read(access);
            if (accessReport.Inaccessible.Length>0)
                issue=string.Join("; ",new[]{issue,"Inaccessible repositories: "+string.Join(", ",accessReport.Inaccessible)}.OfType<string>());
            if (accessReport.OwnerConflicts.Length>0)
                issue=string.Join("; ",new[]{issue,"Queue owner conflicts: "+string.Join(", ",accessReport.OwnerConflicts)}.OfType<string>());
        }
        catch (FileNotFoundException) { }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { issue ??= "Target access report unreadable"; }
        var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(state))!);
        long freeGb = drive.AvailableFreeSpace / 1073741824;
        var previous = Previous();
        var net = Probe(network);
        var failures = new Dictionary<string,int>();
        foreach (var (name, ok) in net)
            failures[name] = ok ? 0 : (previous?.NetFailures?.GetValueOrDefault(name) ?? 0) + 1;
        power ??= OperatingSystem.IsWindows() ? WindowsPower() : null;
        if (issue == null && (Unreadable("claude") || Unreadable("codex") || Unreadable("antigravity"))) issue = "Limit file unreadable";
        if (File.Exists(Path.Combine(state,"chat.sid")))
        {
            string directory=Path.Combine(Path.GetDirectoryName(Path.GetFullPath(state))!, "whatsapp");
            var chat=WhatsApp.Status(directory);
            if (issue==null) issue = WhatsApp.Health(chat, DateTimeOffset.UtcNow.ToUnixTimeSeconds(),WhatsApp.RestartLimited(directory));
        }
        Dictionary<string, LiveRepoStatus>? live = null;
        string home = Path.GetDirectoryName(Path.GetFullPath(state))!;
        if (File.Exists(Path.Combine(home, "live", "config.json")))
        {
            try { live = LiveStatus.Read(LiveStatusPath, LiveConfig.Read(home).Repos.Keys, DateTimeOffset.UtcNow); }
            catch (Exception e) when (e is JsonException or IOException or InvalidDataException or UnauthorizedAccessException)
            { issue ??= "Live configuration unreadable"; }
        }
        var roles=new Dictionary<string,(string Provider,string Version)>();
        foreach (string role in new[]{"Author","Reviewer"})
        {
            try
            {
                var config=AgentRole.Read(home,role);
                roles[role]=(config.Provider!,Version(config.Executable));
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
            { issue ??= "Agent role configuration unreadable"; }
        }
        string? ProviderVersion(string provider)
        {
            var matching=roles.Where(x=>x.Value.Provider==provider).ToArray();
            var versions=matching.Select(x=>x.Value.Version).Distinct().ToArray();
            return versions.Length switch
            {
                0 => null,
                1 => versions[0],
                _ => string.Join(", ",matching.Select(x=>x.Key+" "+x.Value.Version))
            };
        }
        string? agyStatus=ProviderStop.Blocked(state,"antigravity"), agyVersion=ProviderVersion("antigravity");
        var report = new HealthReport(DateTimeOffset.UtcNow, paused, issue, new(freeGb), net, failures,
            power == null ? null : new(power.Value.Ac, power.Value.Battery),
            new(Until("claude"), Until("codex"), Until("antigravity")),
            new(ProviderStop.Blocked(state,"claude") ?? "unknown", ProviderStop.Blocked(state,"codex") ?? "unknown", agyStatus ?? (agyVersion==null?null:"unknown")),
            new(ProviderVersion("claude") ?? "not configured", ProviderVersion("codex") ?? "not configured", agyVersion), live)
            {RoleProviders=roles.ToDictionary(r=>r.Key.ToLowerInvariant(),r=>r.Value.Provider),Schedule=OperatingSystem.IsWindows()?TaskSchedule.Read(state):null};
        // Alerts go out before the state write (Linux §6.1), and only on change.
        notify ??= new Notifier(state);
        foreach (string change in Changes(previous, report)) notify.Send(change);
        RunStore.Atomic(Path.Combine(state, "health.json"), JsonSerializer.Serialize(report, HealthJson));
    }

    public static IEnumerable<string> Changes(HealthReport? before, HealthReport now)
    {
        if (before?.Power is { } p && now.Power is { } q && p.AcOnline != q.AcOnline)
            yield return q.AcOnline ? "Mains power restored." : "Mains power lost; running on battery" + (q.BatteryPct is int b ? $" ({b}%)." : ".");
        foreach (var (name, row) in now.Live ?? [])
        {
            string? priorState = before?.Live?.GetValueOrDefault(name)?.State;
            if (priorState == row.State) continue;
            if (row.State == "needs_setup" || priorState == "running") yield return $"Live repo {name}: {row.State}.";
            else if (priorState != null && row.State == "running") yield return $"Live repo {name}: recovered.";
        }
        foreach (var (name, n) in now.NetFailures)
        {
            if (n == 2) yield return $"Network check failing twice in a row: {name}.";
            if (n == 0 && (before?.NetFailures?.GetValueOrDefault(name) ?? 0) >= 2) yield return $"Network check recovered: {name}.";
        }
        if (now.Disk.FreeGb < 10 && (before?.Disk == null || before.Disk.FreeGb >= 10)) yield return $"Low disk space: {now.Disk.FreeGb} GB free.";
        if (now.Issue != null && before?.Issue != now.Issue) yield return "Health issue: " + now.Issue + ".";
    }

    static readonly JsonSerializerOptions HealthJson = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    HealthReport? Previous()
    {
        try { return JsonSerializer.Deserialize<HealthReport>(File.ReadAllText(Path.Combine(state, "health.json")), HealthJson); }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException or NotSupportedException) { return null; }
    }

    // Any HTTP response counts as reachable, as on Linux.
    Dictionary<string,bool> Probe(HttpMessageHandler? network)
    {
        // No redirects, as Linux curl: the named host's own answer decides.
        using var http = network == null ? new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }) : new HttpClient(network, false);
        http.Timeout = TimeSpan.FromSeconds(6);
        var checks = Targets.Where(t => t.Name switch { "whatsapp" => File.Exists(Path.Combine(state,"chat.sid")), "telegram" => File.Exists(Path.Combine(state,"telegram.dpapi")), _ => true }).Select(t => (t.Name, Task: Reachable(http, t.Url))).ToArray();
        return checks.ToDictionary(c => c.Name, c => c.Task.GetAwaiter().GetResult());
    }
    static async Task<bool> Reachable(HttpClient http, string url)
    {
        try { using var r = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead); return true; }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { return false; }
    }

    string? Until(string provider)
    {
        var path = Path.Combine(state, "limit-" + provider);
        if (!File.Exists(path)) return null;
        try
        {
            if (!DateTimeOffset.TryParse(File.ReadAllText(path), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var until)) return null;
            return until > DateTimeOffset.UtcNow ? until.ToString("O") : null;
        }
        catch (IOException) { return null; }
    }
    bool Unreadable(string provider)
    {
        var path = Path.Combine(state, "limit-" + provider);
        try { return File.Exists(path) && !DateTimeOffset.TryParse(File.ReadAllText(path), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out _); }
        catch (IOException) { return true; }
    }

    // Read from the installed binary's version resource; the CLI is never executed as SYSTEM.
    static string Version(string exe)
    {
        try
        {
            if (!File.Exists(exe)) return "missing";
            var info = System.Diagnostics.FileVersionInfo.GetVersionInfo(exe);
            return info.ProductVersion ?? info.FileVersion ?? "unknown";
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException or KeyNotFoundException or InvalidOperationException) { return "unknown"; }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    static (bool, int?)? WindowsPower()
    {
        if (!GetSystemPowerStatus(out var s) || s.ACLineStatus == 255) return null;
        return (s.ACLineStatus == 1, s.BatteryLifePercent is 255 || (s.BatteryFlag & 128) != 0 ? null : s.BatteryLifePercent);
    }
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    struct PowerStatus { public byte ACLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag; public int BatteryLifeTime, BatteryFullLifeTime; }
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern bool GetSystemPowerStatus(out PowerStatus status);

    public string Triage(Func<HttpClient?>? openPublisher=null,DateTimeOffset? at=null)
    {
        var now=at ?? DateTimeOffset.UtcNow;
        var entries = new QueueStore(state).Read();
        var text = new List<string> { $"Poe triage {now:u}", Paused ? "Jobs paused" : "Jobs enabled",
            DailyTriage.Health(Previous(),File.Exists(Path.Combine(state,"health.json"))),DailyTriage.RecentRuns(new RunStore(state),now) };
        foreach (string provider in new[]{"codex","claude","antigravity"})
            if (ProviderStop.Blocked(state,provider) is string why)
                text.Add(why=="setup" ? provider+" setup check failed; its work is deferred. Run PoeWin.exe provider-check Author or Reviewer."
                    : provider+" subscription: "+why);
        var groups=entries.Values.Where(e=>e.PublishIntent!=null || e.State is "failed" or "awaiting_human" or "held" or "awaiting_plan")
            .GroupBy(e=>e.Owner+"/"+e.Repo).OrderBy(g=>g.Key,StringComparer.Ordinal).ToArray();
        var withdrawn=entries.Values.Where(e=>e.State=="withdrawn").OrderBy(e=>e.Owner+"/"+e.Repo+"/"+e.Spec,StringComparer.Ordinal).ToArray();
        var stale=entries.Values.Where(e=>e.State is not ("done" or "closed") && QueueStore.IsPoeBranch(e.Branch) && e.Updated<=now.AddDays(-7))
            .OrderBy(e=>e.Owner+"/"+e.Repo+"/"+e.Branch,StringComparer.Ordinal).ToArray();
        var ci=DailyTriage.Ci(state,openPublisher);
        // Preserve every section's count before any potentially long spec list.
        text.Add($"Needs you: {groups.Sum(g=>g.Count())} · withdrawn: {withdrawn.Length} · stale branches: {stale.Length} · red CI: {ci.Count(line=>line.Contains(" RED ",StringComparison.Ordinal))}");
        text.Add("Default-branch CI");
        text.AddRange(ci.OrderByDescending(line=>line.Contains(" RED ",StringComparison.Ordinal)));
        text.Add("Needs you");
        foreach (var group in groups)
        {
            text.Add(group.Key);
            foreach (var entry in group.OrderBy(e=>e.Spec,StringComparer.Ordinal))
                text.Add(entry.PublishIntent is {} pending ? $"Reconcile {entry.Spec} at {pending.Head}" :
                    $"{entry.State} {entry.Spec} {entry.Pr?.Url}".TrimEnd());
        }
        if (groups.Length==0) text.Add("No queue entries need attention");
        text.Add("Withdrawn");
        text.AddRange(withdrawn.Select(e=>$"{e.Owner}/{e.Repo} {e.Spec} {e.Pr?.Url ?? "(no PR)"}").DefaultIfEmpty("None"));
        text.Add("Stale branches");
        text.AddRange(stale.Select(e=>$"{e.Owner}/{e.Repo} {e.Branch} updated {e.Updated:u} ({e.State})").DefaultIfEmpty("None"));
        RunStore.Atomic(Path.Combine(state, "triage.txt"), string.Join(Environment.NewLine, text) + Environment.NewLine);
        return string.Join("\n", text);
    }
}
