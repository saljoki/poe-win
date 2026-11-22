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
        return DateTimeOffset.Parse(File.ReadAllText(path),System.Globalization.CultureInfo.InvariantCulture)>DateTimeOffset.UtcNow?"limit":null;
    }
    public void Record(string state)
    {
        if (Status=="auth") RunStore.Atomic(Path.Combine(state,"auth-"+Provider),"Native subscription login required");
        if (Status=="limit") RunStore.Atomic(Path.Combine(state,"limit-"+Provider),DateTimeOffset.UtcNow.AddHours(1).ToString("O"));
    }
}
