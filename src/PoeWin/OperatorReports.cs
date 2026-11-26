using System.Text.Json;

namespace PoeWin;

public sealed class OperatorReports(string state)
{
    public bool SystemPaused => Present("PAUSE") || Present("hard-pause");
    public bool Paused => SystemPaused ||
        OperatorConsole.Present(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(state))!,"operator-controls","PAUSE"));

    bool Present(string name)
    {
        try { _ = File.GetAttributes(Path.Combine(state, name)); return true; }
        catch (FileNotFoundException) { return false; }
    }

    public void Health()
    {
        // Health never takes the build lock and remains available during a pause.
        string? issue = null;
        bool paused = true;
        try { paused = Paused; } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { issue = "Pause state unreadable"; }
        try { _ = new QueueStore(state).Read(); }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException or InvalidDataException)
        { issue = "Queue unreadable"; }
        var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(state))!);
        var report = new { updated = DateTimeOffset.UtcNow, paused, issue,
            disk = new { free_gb = drive.AvailableFreeSpace / 1073741824 },
            auth = new { claude = ProviderStop.Blocked(state,"claude") ?? "unknown", codex = ProviderStop.Blocked(state,"codex") ?? "unknown" } };
        RunStore.Atomic(Path.Combine(state, "health.json"), JsonSerializer.Serialize(report));
    }

    public string Triage()
    {
        var entries = new QueueStore(state).Read();
        var text = new List<string> { $"Poe triage {DateTimeOffset.UtcNow:u}", Paused ? "Jobs paused" : "Jobs enabled" };
        foreach (string provider in new[]{"codex","claude"})
            if (ProviderStop.Blocked(state,provider) is string why) text.Add(provider+" subscription: "+why);
        foreach (var (key, entry) in entries.OrderBy(x => x.Key))
        {
            if (entry.PublishIntent != null) text.Add($"Reconcile {key} at {entry.PublishIntent.Head}");
            else if (entry.State is "failed" or "awaiting_human" or "held" or "awaiting_plan") text.Add($"{entry.State} {key} {entry.Pr?.Url}".TrimEnd());
        }
        if (text.Count == 2) text.Add("No queue entries need attention");
        RunStore.Atomic(Path.Combine(state, "triage.txt"), string.Join(Environment.NewLine, text) + Environment.NewLine);
        return string.Join("\n", text);
    }
}
