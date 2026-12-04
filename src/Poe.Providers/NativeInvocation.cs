namespace Poe.Providers;

// These arguments and fixture environment have no account, token, endpoint or
// executable selector. Runtime resolution and containment are owned by C05.
// Each flag is fixed for the pinned client version; providers.md cites its source.
public static class NativeInvocation
{
    public static IReadOnlyList<string> Arguments(NativeFamily family) => family switch
    {
        NativeFamily.Claude =>
            ["-p","--restricted","--tools","","--setting-sources","",
                   "--settings","{\"disableAllHooks\":true,\"disableClaudeAiConnectors\":true,\"syncClaudeAiPlugins\":false,\"syncClaudeAiSkills\":false}","--strict-mcp-config",
                   "--mcp-config","{\"mcpServers\":{}}","--disable-slash-commands","--no-session-persistence","--output-format","json"],
        NativeFamily.Codex =>
            ["exec","--strict-config","--json","--ephemeral","--skip-git-repo-check","--sandbox","read-only","--ignore-user-config","--ignore-rules",
                   "--disable","apps","--disable","multi_agent","--disable","unified_exec","--disable","shell_tool","--disable","view_image",
                   "--disable","goals","--disable","image_generation","--disable","hooks","--disable","sleep_tool","--disable","plugins",
                   "--disable","code_mode_host","-c","web_search=\"disabled\"","-c","tools.experimental_request_user_input.enabled=false",
                   "-c","cloud.skills.enabled=false","-c","agents.enabled=false","-"],
        _ => throw new ArgumentOutOfRangeException(nameof(family))
    };

    public static void SetFixtureEnvironment(IDictionary<string,string?> environment,string fixtureHome,string runtimeRoot)
    {
        foreach (string key in environment.Keys.ToArray())
            if (!new[]{"SystemRoot","WINDIR","SystemDrive"}.Contains(key,StringComparer.OrdinalIgnoreCase))
                environment.Remove(key);
        foreach (var key in new[]{"HOME","USERPROFILE","TMPDIR","TEMP","TMP","DOTNET_CLI_HOME"})
            environment[key]=fixtureHome;
        environment["DOTNET_ROOT"]=runtimeRoot;
    }
}
