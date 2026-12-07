using System.Collections.Immutable;
using System.Text.Json;

namespace Poe.Providers.Google;

// The fixed command line, settings and environment for a Rooms turn. They match the merged overnight adapter
// (src/PoeWin/AntigravityCli.cs): one model, the default (approval-required) agent mode with strict tool permission,
// every tool family denied, no non-workspace access, no AI credits and no history. Parity checks compare both.
public static class AntigravityInvocation
{
    public const string Model = "gemini-4-neon-high";
    // The init event reports the slug, or the label when the CLI displays one.
    public static readonly ImmutableArray<string> InitModels = [Model, "Gemini 4 Neon (High)"];

    // useG1Credits=false: the CLI does not spend purchased AI credits when the plan quota runs out. It is also refused
    // in the profile if set to anything but false (AntigravityProfile), so neither the command line nor the profile can
    // turn credits on.
    public static readonly string Settings = JsonSerializer.Serialize(new {
        agentMode = "", toolPermission = "strict", allowNonWorkspaceAccess = false, useG1Credits = false, historySize = 0,
        permissions = new { deny = new[] { "command(*)", "unsandboxed(*)", "read_file(*)", "write_file(*)",
            "read_url(*)", "execute_url(*)", "mcp(*)" } }
    });

    public static IReadOnlyList<string> Arguments() =>
        ["--input-format", "stream-json", "--output-format", "stream-json", "--disable-slash-commands", "--model", Model, "--settings", Settings];

    // The single stdin line of a turn: the rendered room prompt (RoomPrompt.Render, shared with Claude and Codex) as
    // one user event, as the overnight adapter sends it. Stdin is then closed, so the session takes exactly one turn.
    public static string StdinLine(string prompt) => JsonSerializer.Serialize(new { @event = "user", message = new { content = prompt } });

    // Only the native login profile, OS paths and locale reach the CLI. Everything else is dropped, in particular
    // GEMINI_API_KEY and GOOGLE_API_KEY (the API-key model provider), GOOGLE_APPLICATION_CREDENTIALS and
    // GOOGLE_CLOUD_PROJECT (Cloud credentials and pay-as-you-go projects), GEMINI_HOME (which moves the CLI's
    // configuration and credential scope), proxies and any CLI override.
    public static readonly ImmutableArray<string> KeptEnvironment = ["APPDATA","LOCALAPPDATA","USERPROFILE","HOME","USERNAME","USERDOMAIN","HOMEDRIVE",
        "HOMEPATH","SystemRoot","SystemDrive","WINDIR","ComSpec","TEMP","TMP","TMPDIR","PATH","PATHEXT",
        "LANG","LC_ALL","PROGRAMDATA","ProgramFiles","ProgramFiles(x86)","CommonProgramFiles"];

    public static void FilterEnvironment(IDictionary<string, string?> environment)
    {
        foreach (string name in environment.Keys.ToArray())
            if (!KeptEnvironment.Contains(name, StringComparer.OrdinalIgnoreCase)) environment.Remove(name);
    }

    // The overnight profile rules, applied before launch. Returns null, or a refusal code naming only a fixed entry.
    // The profile check refuses any setting outside its allow-list, which keeps out modelProvider (the Gemini API-key
    // route), gcp and customModelsConfig, and requires useG1Credits and allowNonWorkspaceAccess to be false if present.
    public static string? CheckProfile(string home, string workspace)
    {
        try { PoeWin.AntigravityProfile.Check(home); }
        catch (Exception e) when (Refused(e)) { return "antigravity.profile" + Entry(e); }
        try { PoeWin.AntigravityProfile.CheckWorkspace(workspace, home); }
        catch (Exception e) when (Refused(e)) { return "antigravity.workspace" + Entry(e); }
        return null;
    }

    static bool Refused(Exception e) => e is IOException or InvalidDataException or JsonException or UnauthorizedAccessException;

    // The entry the overnight check names, when it is a plain relative name that fits a diagnostic code.
    static string Entry(Exception e) => PoeWin.AntigravityProfile.RefusedEntry(e) is { Length: > 0 and <= 64 } entry &&
        entry.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_') ? "." + entry : "";
}
