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


    // home is the role account's profile, which is normally a parent of its temporary directory.
    internal static void CheckWorkspace(string cwd, string? home = null)
    {
        CheckAncestors(cwd, workspace:true, home);
        if (Directory.EnumerateFileSystemEntries(cwd).Any())
            throw new InvalidDataException("Antigravity requires an empty working directory.");
    }

    internal static void Check(string home)
    {
        CheckAncestors(home, workspace:false, home);
        CheckLegacy(home);
        string gemini = Path.Combine(home, ".gemini");
        if (Attributes(gemini) == null) return; // The native keyring can exist without file-based preferences.
        CheckDirectory(home, gemini, "home");
    }

    // Google documents settings under .gemini/antigravity-cli. Other guides place settings and MCP
    // servers under .antigravity. Until a real install settles whether the CLI reads it, the role
    // account may hold at most an empty one.
    static void CheckLegacy(string home)
    {
        string legacy = Path.Combine(home, ".antigravity");
        if (Attributes(legacy) is not { } attributes) return;
        if (!PlainDirectory(attributes)) throw Unsafe(home, legacy);
        if (Directory.EnumerateFileSystemEntries(legacy).FirstOrDefault() is string entry) throw Unsafe(home, entry);
    }

    static bool SamePath(string a, string b) => string.Equals(Path.TrimEndingDirectorySeparator(a), Path.TrimEndingDirectorySeparator(b),
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    // Names a fixed discovery name, never a path, for the operator's diagnosis.
    static InvalidDataException Workspace(string message, string name)
    {
        var refusal = new InvalidDataException(message);
        refusal.Data["entry"] = name;
        return refusal;
    }

    static void CheckAncestors(string path, bool workspace, string? home)
    {
        if (!Path.IsPathFullyQualified(path) || (OperatingSystem.IsWindows() &&
            (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\')) ||
            Path.TrimEndingDirectorySeparator(path) != Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)))
            throw new InvalidDataException("Antigravity requires an absolute local profile and working directory.");
        for (var dir = new DirectoryInfo(path); dir != null; dir = dir.Parent)
        {
            if (!PlainDirectory(File.GetAttributes(dir.FullName))) throw Unsafe(path, dir.FullName);
            if (!workspace) continue;
            foreach (string name in DiscoveryNames)
                if (Attributes(Path.Combine(dir.FullName, name)) != null)
                    throw Workspace("Antigravity requires a temporary directory outside repository and workspace customizations.", name);
            string dotGemini = Path.Combine(dir.FullName, ".gemini");
            if (home != null && SamePath(dir.FullName, home))
            {
                // The role account's own profile. Check(home) inspects it entry by entry before each turn.
                // A shared repo can redirect personal customization discovery using
                // .gemini/config.json. A normal login profile has .gemini/config/ instead.
                if (Attributes(dotGemini) is { } attributes &&
                    (!PlainDirectory(attributes) || Attributes(Path.Combine(dotGemini, "config.json")) != null))
                    throw Workspace("Antigravity workspace customization directory is unsafe.", ".gemini");
                CheckLegacy(home);
                continue;
            }
            // Any other parent, the drive root included, may be writable by other accounts.
            // Nothing there may offer the CLI settings or customizations.
            foreach (string name in new[] { ".gemini", ".antigravity" })
                if (Attributes(Path.Combine(dir.FullName, name)) != null)
                    throw Workspace("Antigravity requires a temporary directory outside repository and workspace customizations.", name);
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

    // The refused item relative to the role account's home, for the operator's diagnosis.
    internal static string? RefusedEntry(Exception e) => e.Data["entry"] as string;

    static InvalidDataException Unsafe(string home, string entry)
    {
        var refusal = new InvalidDataException("Antigravity requires a dedicated subscription profile without startup customizations, provider overrides or linked configuration.");
        // Name only an entry inside the checked tree. Anything else stays unnamed.
        string relative = Path.GetRelativePath(home, entry).Replace('\\', '/');
        if (relative != "." && !relative.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(relative))
            refusal.Data["entry"] = relative;
        return refusal;
    }

    static void CheckDirectory(string home, string path, string scope)
    {
        if (!PlainDirectory(File.GetAttributes(path))) throw Unsafe(home, path);
        int count = 0;
        foreach (string entry in Directory.EnumerateFileSystemEntries(path))
        {
            if (++count > 128) throw Unsafe(home, path);
            string name = Path.GetFileName(entry);
            var attributes = File.GetAttributes(entry);
            switch (scope, name)
            {
                case ("home", "config"): CheckDirectory(home, entry, "shared"); break;
                case ("home", "antigravity-cli"): CheckDirectory(home, entry, "cli"); break;
                case ("shared", "config.json"): CheckSettings(home, entry, shared:true); break;
                case ("cli", "settings.json"): CheckSettings(home, entry, shared:false); break;

                // Discovery includes both shared configuration and CLI-specific skills.
                case ("home" or "shared" or "cli", "skills"):
                case ("shared", "agents" or "plugins" or "rules" or "sidecars"):
                    if (!PlainDirectory(attributes) || Directory.EnumerateFileSystemEntries(entry).Any()) throw Unsafe(home, entry);
                    break;

                // These are data stores in the native CLI. The adapter never
                // resumes a prior conversation or launches a project from cache.
                case ("cli", "cache" or "log" or "crashes" or "conversations" or "brain"):
                    if (!PlainDirectory(attributes)) throw Unsafe(home, entry);
                    break;
                // Key bindings apply to interactive input only. The adapter never opens a terminal session.
                case ("cli", "installation_id" or "history.json" or "keybindings.json" or "conversation_summaries.db" or
                    "conversation_summaries.db-wal" or "conversation_summaries.db-shm"):
                    if ((attributes & (FileAttributes.Directory | FileAttributes.Device | FileAttributes.ReparsePoint)) != 0)
                        throw Unsafe(home, entry);
                    break;
                case ("cli", "cli.log"):
                    if ((attributes & (FileAttributes.Directory | FileAttributes.Device)) != 0) throw Unsafe(home, entry);
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        // Official 1.5.21 uses this relative pointer to the current timestamped log.
                        string? target = new FileInfo(entry).LinkTarget;
                        if (target == null || !Regex.IsMatch(target, @"\Alog[/\\]cli-[0-9]{8}_[0-9]{6}\.log\z") ||
                            !PlainDirectory(File.GetAttributes(Path.Combine(path, "log"))) ||
                            (File.GetAttributes(Path.Combine(path, target)) &
                             (FileAttributes.Directory | FileAttributes.Device | FileAttributes.ReparsePoint)) != 0) throw Unsafe(home, entry);
                    }
                    break;
                // Deny by default. The refusal names the entry, so a harmless file a CLI update
                // starts writing can be added here deliberately.
                default: throw Unsafe(home, entry);
            }
        }
    }

    static void CheckSettings(string home, string path, bool shared)
    {
        try { CheckSettingsFile(home, path, shared); }
        // InvalidOperationException: a string value that is not valid text, such as a lone surrogate.
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException)
        { throw Unsafe(home, path); }
    }

    static bool OneOf(JsonElement value, params string[] allowed) =>
        value.ValueKind == JsonValueKind.String && allowed.Contains(value.GetString(), StringComparer.Ordinal);

    static void CheckSettingsFile(string home, string path, bool shared)
    {
        using var file = OperatorFile.OpenRead(path);
        if (file.Length is 0 or > 65536) throw Unsafe(home, path);
        byte[] bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        if (file.ReadByte() != -1) throw Unsafe(home, path);
        using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties=false, MaxDepth=8 });
        if (doc.RootElement.ValueKind != JsonValueKind.Object) throw Unsafe(home, path);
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
                    "notifications" or "showTips" or "showFeedbackSurvey" or "copyOnSelect" or "vimInsertFirst" or
                        "hideActiveItems" or "clearScrollbackOnResize" or "useTerminalCursor" or
                        "disableSlashCommands" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                    // Commands are denied in any case. Turning the sandbox off would only remove a layer.
                    "enableTerminalSandbox" => value.ValueKind == JsonValueKind.True,
                    // Display and input preferences from Google's settings reference, by their documented values.
                    // "editor" also accepts an arbitrary command, so only its named values pass.
                    "altScreenMode" => OneOf(value, "default", "always", "never"),
                    "editorMode" => OneOf(value, "default", "vim"),
                    "editor" => OneOf(value, "auto", "vim", "emacs"),
                    "runningLightSpeed" => OneOf(value, "fast", "medium", "slow", "off"),
                    "pickerGrouping" => OneOf(value, "none", "grouped"),
                    "queuedMessages" => OneOf(value, "queue", "send-immediately"),
                    "artifactReviewPolicy" => OneOf(value, "asks-for-review"),
                    // Only the default mode. "auto" and "accept-edits" let actions proceed without approval.
                    "agentMode" => OneOf(value, ""),
                    "toolPermission" => value.ValueKind == JsonValueKind.String && value.GetString() == "strict",
                    "allowNonWorkspaceAccess" or "useG1Credits" => value.ValueKind == JsonValueKind.False,
                    "historySize" => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int size) && size >= 0,
                    // These are paths acknowledged at interactive sign-in, not additional
                    // workspace roots. The adapter always uses a fresh, checked directory.
                    "trustedWorkspaces" => value.ValueKind == JsonValueKind.Array && value.GetArrayLength() <= 64 &&
                        value.EnumerateArray().All(LocalTrustPath),
                    _ => false
                };
            if (!valid) throw Unsafe(home, path);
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
