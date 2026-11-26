namespace PoeWin;

public sealed class ProviderStop(string provider,string status) : Exception(provider+" subscription "+status)
{
    public string Provider { get; }=provider;
    public string Status { get; }=status;

    public static string Classify(string diagnostics)
    {
        if (new[]{"rate limit","usage limit","quota exceeded","too many requests"}.Any(x=>diagnostics.Contains(x,StringComparison.OrdinalIgnoreCase))) return "limit";
        if (new[]{"not logged in","please log in","please run /login","codex login","authentication failed","unauthorized"}.Any(x=>diagnostics.Contains(x,StringComparison.OrdinalIgnoreCase))) return "auth";
        return "fail";
    }

    public static string? Blocked(string state,string provider)
    {
        if (File.Exists(Path.Combine(state,"auth-"+provider))) return "auth";
        var path=Path.Combine(state,"limit-"+provider);
        if (!File.Exists(path)) return null;
        string text;
        try { text=File.ReadAllText(path); } catch (IOException) { return "limit"; }
        // An unreadable limit file defers the provider (fail safe) rather than crashing health or the pipeline.
        if (!DateTimeOffset.TryParse(text,System.Globalization.CultureInfo.InvariantCulture,System.Globalization.DateTimeStyles.None,out var until)) return "limit";
        return until>DateTimeOffset.UtcNow?"limit":null;
    }
    public void Record(string state)
    {
        if (Status=="auth") RunStore.Atomic(Path.Combine(state,"auth-"+Provider),"Native subscription login required");
        if (Status=="limit") RunStore.Atomic(Path.Combine(state,"limit-"+Provider),DateTimeOffset.UtcNow.AddHours(1).ToString("O"));
    }
}
