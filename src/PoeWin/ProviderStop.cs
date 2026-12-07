namespace PoeWin;

public sealed class ProviderStop(string provider,string status,string? reason=null) : Exception(
    status=="setup" ? provider+" setup check failed: "+Describe(reason) : provider+" subscription "+status)
{
    public string Provider { get; }=provider;
    public string Status { get; }=status;
    // Only a setup stop carries a reason, and only one that passed SafeReason.
    public string? Reason { get; }=status=="setup" ? SafeReason(reason) : null;

    // A setup stop means the CLI, its profile or its protocol did not match what the adapter
    // requires. Nothing was authored or reviewed, so the spec keeps its attempts.
    internal static readonly TimeSpan SetupDeferral=TimeSpan.FromHours(12);
    static readonly Dictionary<string,string> SetupReasons=new(StringComparer.Ordinal)
    {
        ["profile"]="the role account's CLI profile holds an entry Poe does not allow",
        ["workspace"]="the turn directory or one of its parents holds workspace customizations",
        ["start"]="the CLI could not be started",
        ["init-model"]="the CLI did not confirm the pinned model",
        ["init-cwd"]="the CLI did not confirm the isolated working directory",
        ["init-permissions"]="the CLI did not confirm strict permissions",
        ["init-tools"]="the CLI reported tools available to the session, or no tool list",
        ["protocol"]="the CLI sent an event the adapter does not know",
        ["no-result"]="the CLI exited without reporting a result",
        ["version"]="the installed Codex is not the build the author's flags were audited against (install @openai/codex 0.174.0 for the author account)",
        ["policy"]="the machine or the role account has CLI configuration its command line cannot switch off, or %ProgramData%\\OpenAI is missing or open to others (run install\\Enable-Overnight.ps1 again)",
    };

    // The reason crosses from the agent account to the coordinator and on into alerts,
    // so accept only a known code and, for a profile entry, a short plain relative path.
    internal static string SafeReason(string? reason)
    {
        if (reason==null) return "unknown";
        int split=reason.IndexOf(':');
        string code=split<0 ? reason : reason[..split];
        if (!SetupReasons.ContainsKey(code)) return "unknown";
        if (split<0) return code;
        string detail=reason[(split+1)..];
        return code is "profile" or "workspace" or "policy" or "version" && detail.Length is > 0 and <= 120 && detail.All(c=>char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or '/')
            && !detail.Split('/').Any(part=>part is "" or "." or "..") ? code+":"+detail : code;
    }

    internal static string Describe(string? reason)
    {
        string safe=SafeReason(reason);
        int split=safe.IndexOf(':');
        string code=split<0 ? safe : safe[..split];
        string text=SetupReasons.GetValueOrDefault(code,"the CLI did not pass its setup check");
        return split<0 ? text : text+" ("+safe[(split+1)..]+")";
    }

    public static string Classify(string diagnostics)
    {
        if (new[]{"rate limit","usage limit","quota exceeded","too many requests"}.Any(x=>diagnostics.Contains(x,StringComparison.OrdinalIgnoreCase))) return "limit";
        if (new[]{"not logged in","please log in","please run /login","codex login","authentication failed","unauthorized"}.Any(x=>diagnostics.Contains(x,StringComparison.OrdinalIgnoreCase))) return "auth";
        return "fail";
    }

    public static string? Blocked(string state,string provider)
    {
        if (File.Exists(Path.Combine(state,"auth-"+provider))) return "auth";
        // A setup file carries its reason on a second line, for the administrator reading the state directory.
        return Deferred(Path.Combine(state,"setup-"+provider),text=>text.Split('\n')[0]) ? "setup"
            : Deferred(Path.Combine(state,"limit-"+provider),text=>text) ? "limit" : null;
    }

    static bool Deferred(string path,Func<string,string> expiry)
    {
        if (!File.Exists(path)) return false;
        string text;
        try { text=File.ReadAllText(path); } catch (IOException) { return true; }
        // An unreadable deferral file defers the provider (fail safe) rather than crashing health or the pipeline.
        if (!DateTimeOffset.TryParse(expiry(text),System.Globalization.CultureInfo.InvariantCulture,System.Globalization.DateTimeStyles.None,out var until)) return true;
        return until>DateTimeOffset.UtcNow;
    }

    public void Record(string state)
    {
        if (Status=="auth") RunStore.Atomic(Path.Combine(state,"auth-"+Provider),"Native subscription login required");
        if (Status=="limit") RunStore.Atomic(Path.Combine(state,"limit-"+Provider),DateTimeOffset.UtcNow.AddHours(1).ToString("O"));
        if (Status=="setup") RunStore.Atomic(Path.Combine(state,"setup-"+Provider),DateTimeOffset.UtcNow.Add(SetupDeferral).ToString("O")+"\n"+Reason);
    }
}

// Sends one small turn through an enrolled role, so a profile, flag or protocol mismatch
// shows when the operator sets the role up instead of during an overnight job.
internal static class ProviderCheck
{
    internal const string Prompt="Reply with the single word READY and nothing else.";

    internal static async Task<int> Run(string home,string state,string role,
        Func<string,string,CancellationToken,Task<string>> request,TextWriter output)
    {
        string provider=AgentRole.Read(home,role).Provider!;
        // A deferral belongs to the provider. When both roles use it, either role may have caused it,
        // so both must complete a turn before it is cleared.
        var roles=new List<string> { role };
        string other=role=="Author" ? "Reviewer" : "Author";
        try { if (AgentRole.Read(home,other).Provider==provider) roles.Add(other); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { }
        using var limit=new CancellationTokenSource(TimeSpan.FromMinutes(5*roles.Count));
        try
        {
            foreach (string each in roles)
            {
                role=each;
                if (string.IsNullOrWhiteSpace(await request(role,Prompt,limit.Token)))
                {
                    output.WriteLine($"{role} ({provider}) returned an empty answer.");
                    return 1;
                }
                output.WriteLine($"{role} ({provider}) completed a turn.");
            }
            File.Delete(Path.Combine(state,"setup-"+provider));
            output.WriteLine($"Any setup deferral for {provider} is cleared.");
            return 0;
        }
        catch (ProviderStop stop)
        {
            stop.Record(state);
            output.WriteLine(stop.Status switch {
                "auth" => $"{provider} sign-in needed. Sign in as that account, then run PoeWin.exe login-restored {provider}.",
                "limit" => $"{provider} usage limit reached; its work is deferred for an hour.",
                _ => stop.Message+"." });
            return 1;
        }
        catch (Exception e) when (e is InvalidOperationException or InvalidDataException or IOException or OperationCanceledException)
        {
            output.WriteLine($"{role} ({provider}) did not complete a turn.");
            return 1;
        }
    }
}
