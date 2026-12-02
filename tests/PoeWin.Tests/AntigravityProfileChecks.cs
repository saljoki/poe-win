using System.Text.Json;
using PoeWin;

internal static class AntigravityProfileChecks
{
    internal static void Run(string directory, Action<bool,string> check)
    {
        string home = Directory.CreateDirectory(Path.Combine(directory, "empty-agy-account")).FullName;
        string cwd = Directory.CreateDirectory(Path.Combine(directory, "agy-temp", "fresh-turn")).FullName;
        static bool Refuses(Action action)
        {
            try { action(); return false; }
            catch (Exception e) when (e is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
            { return true; }
        }

        AntigravityProfile.Check(home);
        AntigravityProfile.CheckWorkspace(cwd);
        check(true, "Antigravity accepts native keyring-only login and a plain empty review directory");
        foreach (string source in new[]{".git", ".antigravitycli", ".agents", ".agent", "_agents", "_agent", "AGENTS.md", "GEMINI.md"})
        {
            string marker = Path.Combine(Path.GetDirectoryName(cwd)!, source);
            File.WriteAllText(marker, "fixture");
            check(Refuses(() => AntigravityProfile.CheckWorkspace(cwd)), "Antigravity refuses temporary workspace ancestor " + source);
            File.Delete(marker);
        }
        string parentGemini = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(cwd)!, ".gemini")).FullName;
        Directory.CreateDirectory(Path.Combine(parentGemini,"config"));
        AntigravityProfile.CheckWorkspace(cwd);
        File.WriteAllText(Path.Combine(parentGemini,"config.json"), """{"personal_customization_dir":"people/{user}"}""");
        check(Refuses(() => AntigravityProfile.CheckWorkspace(cwd)), "Antigravity rejects a workspace parent that redirects personal customizations");
        File.Delete(Path.Combine(parentGemini,"config.json"));
        File.WriteAllText(Path.Combine(cwd, "old-content"), "prior turn");
        check(Refuses(() => AntigravityProfile.CheckWorkspace(cwd)), "Antigravity requires an empty turn directory");

        string gemini = Directory.CreateDirectory(Path.Combine(home, ".gemini")).FullName;
        string cli = Directory.CreateDirectory(Path.Combine(gemini, "antigravity-cli")).FullName;
        string shared = Directory.CreateDirectory(Path.Combine(gemini, "config")).FullName;
        string prefs = Path.Combine(cli, "settings.json");
        File.WriteAllText(prefs, JsonSerializer.Serialize(new { trustedWorkspaces=new[]{home}, colorScheme="terminal", toolPermission="strict" }));
        Directory.CreateDirectory(Path.Combine(cli, "log"));
        Directory.CreateDirectory(Path.Combine(cli, "crashes"));
        Directory.CreateDirectory(Path.Combine(cli, "brain"));
        Directory.CreateDirectory(Path.Combine(cli, "conversations"));
        File.WriteAllText(Path.Combine(cli, "installation_id"), Guid.NewGuid().ToString());
        string cache = Directory.CreateDirectory(Path.Combine(cli, "cache")).FullName;
        File.WriteAllText(Path.Combine(cache, "last_conversations.json"), "{}");
        File.WriteAllText(Path.Combine(cli, "cli.log"), "fixture");
        File.WriteAllText(Path.Combine(shared, "config.json"), """{"enableAdc":false}""");
        AntigravityProfile.Check(home);
        check(true, "Antigravity permits normal CLI logs, conversation data, local trust and display settings");

        foreach (var (scope, name) in new[]{(shared,"hooks.json"),(shared,"mcp_config.json"),(shared,"plugins.json"),
            (shared,"sidecars.json"),(gemini,"GEMINI.md"),(gemini,"AGENTS.md"),(cli,"unknown.json"),(cli,"mcp_config.json")})
        {
            string entry = Path.Combine(scope, name);
            File.WriteAllText(entry, "{}");
            check(Refuses(() => AntigravityProfile.Check(home)), "Antigravity rejects profile discovery " + Path.GetFileName(scope) + "/" + name);
            File.Delete(entry);
        }
        foreach (var (scope, name) in new[]{(shared,"plugins"),(shared,"skills"),(shared,"agents"),(shared,"rules"),(cli,"skills"),(gemini,"skills")})
        {
            string entry = Directory.CreateDirectory(Path.Combine(scope, name)).FullName;
            File.WriteAllText(Path.Combine(entry, "fixture.txt"), "fixture");
            check(Refuses(() => AntigravityProfile.Check(home)), "Antigravity rejects nonempty " + Path.GetFileName(scope) + "/" + name);
            Directory.Delete(entry, true);
        }
        File.WriteAllText(Path.Combine(shared,"config.json"), """{"enableAdc":true}""");
        check(Refuses(() => AntigravityProfile.Check(home)), "Antigravity refuses shared ADC configuration");
        File.Delete(Path.Combine(shared,"config.json"));
        foreach (string value in new[]{"""{"modelProvider":"gemini"}""", """{"customModelsConfig":{}}""", """{"gcp":{}}""",
            """{"title":{"command":"fixture"}}""", """{"statusLine":{"command":"fixture"}}""", """{"permissions":{"allow":["command(*)"]}}""",
            """{"toolPermission":"always-proceed"}""", """{"agentMode":"auto"}""", """{"allowNonWorkspaceAccess":true}""",
            """{"useG1Credits":true}""", """{"trustedWorkspaces":["*"]}""", """{"trustedWorkspaces":["relative"]}""",
            """{"verbosity":"low","verbosity":"low"}""", "{", new string(' ',65537)})
        {
            File.WriteAllText(prefs, value);
            check(Refuses(() => AntigravityProfile.Check(home)), "Antigravity rejects unsafe, malformed or oversized settings");
        }
        File.Delete(prefs);
        if (!OperatingSystem.IsWindows())
        {
            File.CreateSymbolicLink(prefs, Path.Combine(cli, "missing"));
            check(Refuses(() => AntigravityProfile.Check(home)), "Antigravity rejects a dangling settings link");
            File.Delete(prefs);
            var link=Directory.CreateSymbolicLink(Path.Combine(shared, "plugins"), Path.Combine(cli,"missing"));
            check(Refuses(() => AntigravityProfile.Check(home)), "Antigravity refuses a dangling global plugins link");
            File.Delete(link.FullName);
            File.Delete(Path.Combine(cwd, "old-content"));
            var cwdAlias = Directory.CreateSymbolicLink(Path.Combine(directory, "agy-link"), Path.GetDirectoryName(cwd)!);
            check(Refuses(() => AntigravityProfile.CheckWorkspace(Path.Combine(cwdAlias.FullName, "fresh-turn"))), "Antigravity rejects a linked working-directory ancestor");
            cwdAlias.Delete();
        }
    }
}
