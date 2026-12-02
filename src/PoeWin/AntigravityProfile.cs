using System.Text.Json;
using System.Text.RegularExpressions;

namespace PoeWin;

// The dedicated Windows account and its administrator are trusted. Check the
// native profile immediately before launch, without reading Credential Manager,
// conversation content, or credentials. The CLI performs its own authentication.
internal static class AntigravityProfile
{
    static readonly string[] DiscoveryNames =
        [".git", ".hg", ".svn", ".jj", ".antigravitycli", ".agents", ".agent", "_agents", "_agent", "AGENTS.md", "GEMINI.md"];

    internal static void CheckWorkspace(string cwd)
    {
        CheckAncestors(cwd, workspace:true);
        if (Directory.EnumerateFileSystemEntries(cwd).Any())
            throw new InvalidDataException("Antigravity requires an empty working directory.");
    }

    internal static void Check(string home)
    {
        CheckAncestors(home, workspace:false);
        string gemini = Path.Combine(home, ".gemini");
        if (Attributes(gemini) == null) return; // The native keyring can exist without file-based preferences.
        CheckDirectory(gemini, "home");
    }

    static void CheckAncestors(string path, bool workspace)
    {
        if (!Path.IsPathFullyQualified(path) || (OperatingSystem.IsWindows() &&
            (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\')) ||
            Path.TrimEndingDirectorySeparator(path) != Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)))
            throw new InvalidDataException("Antigravity requires an absolute local profile and working directory.");
        for (var dir = new DirectoryInfo(path); dir != null; dir = dir.Parent)
        {
            if (!PlainDirectory(File.GetAttributes(dir.FullName))) throw Unsafe();
            if (!workspace) continue;
            foreach (string name in DiscoveryNames)
                if (Attributes(Path.Combine(dir.FullName, name)) != null)
                    throw new InvalidDataException("Antigravity requires a temporary directory outside repository and workspace customizations.");
            // A shared repo can redirect personal customization discovery using
            // .gemini/config.json. A normal login profile has .gemini/config/ instead.
            string dotGemini = Path.Combine(dir.FullName, ".gemini");
            if (Attributes(dotGemini) is { } attributes &&
                (!PlainDirectory(attributes) || Attributes(Path.Combine(dotGemini, "config.json")) != null))
                throw new InvalidDataException("Antigravity workspace customization directory is unsafe.");
        }
    }

    static FileAttributes? Attributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    static bool PlainDirectory(FileAttributes attributes) =>
        (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) == FileAttributes.Directory;

    static InvalidDataException Unsafe() => new("Antigravity requires a dedicated subscription profile without startup customizations, provider overrides or linked configuration.");

    static void CheckDirectory(string path, string scope)
    {
        if (!PlainDirectory(File.GetAttributes(path))) throw Unsafe();
        int count = 0;
        foreach (string entry in Directory.EnumerateFileSystemEntries(path))
        {
            if (++count > 128) throw Unsafe();
            string name = Path.GetFileName(entry);
            var attributes = File.GetAttributes(entry);
            switch (scope, name)
            {
                case ("home", "config"): CheckDirectory(entry, "shared"); break;
                case ("home", "antigravity-cli"): CheckDirectory(entry, "cli"); break;
                case ("shared", "config.json"): CheckSettings(entry, shared:true); break;
                case ("cli", "settings.json"): CheckSettings(entry, shared:false); break;

                // Discovery includes both shared configuration and CLI-specific skills.
                case ("home" or "shared" or "cli", "skills"):
                case ("shared", "agents" or "plugins" or "rules" or "sidecars"):
                    if (!PlainDirectory(attributes) || Directory.EnumerateFileSystemEntries(entry).Any()) throw Unsafe();
                    break;

                // These are data stores in the native CLI. The adapter never
                // resumes a prior conversation or launches a project from cache.
                case ("cli", "cache" or "log" or "crashes" or "conversations" or "brain"):
                    if (!PlainDirectory(attributes)) throw Unsafe();
                    break;
                case ("cli", "installation_id" or "history.json" or "conversation_summaries.db" or
                    "conversation_summaries.db-wal" or "conversation_summaries.db-shm"):
                    if ((attributes & (FileAttributes.Directory | FileAttributes.Device | FileAttributes.ReparsePoint)) != 0)
                        throw Unsafe();
                    break;
                case ("cli", "cli.log"):
                    if ((attributes & (FileAttributes.Directory | FileAttributes.Device)) != 0) throw Unsafe();
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        // Official 1.5.21 uses this relative pointer to the current timestamped log.
                        string? target = new FileInfo(entry).LinkTarget;
                        if (target == null || !Regex.IsMatch(target, @"\Alog[/\\]cli-[0-9]{8}_[0-9]{6}\.log\z") ||
                            !PlainDirectory(File.GetAttributes(Path.Combine(path, "log"))) ||
                            (File.GetAttributes(Path.Combine(path, target)) &
                             (FileAttributes.Directory | FileAttributes.Device | FileAttributes.ReparsePoint)) != 0) throw Unsafe();
                    }
                    break;
                default: throw Unsafe();
            }
        }
    }

    static void CheckSettings(string path, bool shared)
    {
        using var file = OperatorFile.OpenRead(path);
        if (file.Length is 0 or > 65536) throw Unsafe();
        byte[] bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        if (file.ReadByte() != -1) throw Unsafe();
        using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties=false, MaxDepth=8 });
        if (doc.RootElement.ValueKind != JsonValueKind.Object) throw Unsafe();
        foreach (var item in doc.RootElement.EnumerateObject())
        {
            var value = item.Value;
            bool valid = shared
                ? item.Name == "enableAdc" && value.ValueKind == JsonValueKind.False
                : item.Name switch
                {
                    "$schema" => value.ValueKind == JsonValueKind.String && value.GetString() == "https://antigravity.google/schemas/v1/settings.json",
                    "colorScheme" or "verbosity" or "model" => value.ValueKind == JsonValueKind.String &&
                        Regex.IsMatch(value.GetString()!, @"\A[a-zA-Z0-9 _().-]{0,80}\z"),
                    "notifications" or "showTips" or "showFeedbackSurvey" or "copyOnSelect" =>
                        value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                    "toolPermission" => value.ValueKind == JsonValueKind.String && value.GetString() == "strict",
                    "allowNonWorkspaceAccess" or "useG1Credits" => value.ValueKind == JsonValueKind.False,
                    "historySize" => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int size) && size >= 0,
                    // These are paths acknowledged at interactive sign-in, not additional
                    // workspace roots. The adapter always uses a fresh, checked directory.
                    "trustedWorkspaces" => value.ValueKind == JsonValueKind.Array && value.GetArrayLength() <= 64 &&
                        value.EnumerateArray().All(LocalTrustPath),
                    _ => false
                };
            if (!valid) throw Unsafe();
        }
    }

    static bool LocalTrustPath(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.String || item.GetString() is not { Length: > 0 and <= 512 } path ||
            path.Any(c => char.IsControl(c) || c is '*' or '?' or '"' or '<' or '>' or '|')) return false;
        // Check the string only. In particular, never resolve a network path.
        if (OperatingSystem.IsWindows() && (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' ||
            path[2] != '\\' || path.AsSpan(2).Contains(':'))) return false;
        return Path.IsPathFullyQualified(path) && Path.GetFullPath(path) == path;
    }
}
