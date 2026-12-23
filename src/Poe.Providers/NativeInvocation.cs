using System.Collections.Immutable;

namespace Poe.Providers;

// Revision 3, decision 24: a pinned client build, known by the SHA-256 of the official Windows x64
// executable inside the vendor's npm package at the pinned version. providers.md records the source.
public sealed record PinnedBuild(NativeFamily Family, string Version, string Package, string PackageVersion,
    string PathInPackage, string Integrity, string Sha256);

// These arguments and fixture environment have no account, token, endpoint or
// executable selector. Runtime resolution and containment are owned by C05.
// Each flag is fixed for the pinned client version; providers.md cites its source.
public static class NativeInvocation
{
    public static IReadOnlyList<string> Arguments(NativeFamily family) => family switch
    {
        // Revision 3, decision 23: the streamed JSON output of print mode, which begins with the
        // system/init event that lists the registered tools. --verbose accompanies it in every
        // documented print-mode example of stream-json.
        NativeFamily.Claude =>
            ["-p","--restricted","--tools","","--setting-sources","",
                   "--settings","{\"disableAllHooks\":true,\"disableClaudeAiConnectors\":true,\"syncClaudeAiPlugins\":false,\"syncClaudeAiSkills\":false}","--strict-mcp-config",
                   "--mcp-config","{\"mcpServers\":{}}","--disable-slash-commands","--no-session-persistence","--output-format","stream-json","--verbose"],
        NativeFamily.Codex =>
            ["exec","--strict-config","--json","--ephemeral","--skip-git-repo-check","--sandbox","read-only","--ignore-user-config","--ignore-rules",
                   "--disable","apps","--disable","multi_agent","--disable","unified_exec","--disable","shell_tool","--disable","view_image",
                   "--disable","goals","--disable","image_generation","--disable","hooks","--disable","sleep_tool","--disable","plugins",
                   "--disable","code_mode_host","-c","web_search=\"disabled\"","-c","tools.experimental_request_user_input.enabled=false",
                   "-c","cloud.skills.enabled=false","-c","agents.enabled=false","-c","analytics.enabled=false","-"],
        _ => throw new ArgumentOutOfRangeException(nameof(family))
    };

    // Decision 24. Hashes were taken from the registry tarballs, whose integrity matched these values;
    // nothing in them was run.
    public static PinnedBuild Pinned(NativeFamily family) => family switch
    {
        NativeFamily.Claude => new(NativeFamily.Claude, "2.1.335", "@anthropic-ai/claude-code-win32-x64", "2.1.335", "package/claude.exe",
            "sha512-nQ5A0XxYUw3CT4PevwWa1nr4fM43vs18kmfmLXEWJ4GANF5+U0g5+sSw2+a6hqGQb1/CFacukHVuuWEmdwjFKw==",
            "4aae08c238a535bc3671ef0d0745a18dafe5f237c008b33bbb48b7b27bfecd49"),
        NativeFamily.Codex => new(NativeFamily.Codex, "0.173.0", "@openai/codex", "0.173.0-win32-x64",
            "package/vendor/x86_64-pc-windows-msvc/bin/codex.exe",
            "sha512-17keDGye1/cshxAZrRfFaiJObm6WaEjzXw91Knp/l4G2RMQIsFSch35sG2Sz5YXFAkiFDV37KNrsU5rqkQ/w7g==",
            "ca2ad541683b3743e62bc3fb8b4d226bb4b88b555314e902a9851b45dd5fcaf7"),
        _ => throw new ArgumentOutOfRangeException(nameof(family))
    };

    // The pinned build of this family whose executable has this SHA-256, or null for any other file
    // (a stand-in included). Enrolment reports it; it does not refuse.
    public static PinnedBuild? Recognise(NativeFamily family, string? sha256)
    {
        var build = Pinned(family);
        return string.Equals(build.Sha256, sha256, StringComparison.OrdinalIgnoreCase) ? build : null;
    }

    // Decision 23: the registered tools a Claude init event may list. Only tools providers.md records
    // as accepted under decision 6; decision 22 still refuses any call to them.
    internal static readonly ImmutableArray<string> ClaudeAcceptedTools = ["EndConversation"];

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
