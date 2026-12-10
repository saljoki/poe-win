using System.Text;

namespace Poe.Providers.Grok;

// The dedicated seat profile and the turn directory, checked before every launch. Deny by default: an entry the check does
// not know is refused and named, so a harmless file a CLI update starts writing is added here deliberately, in review.
// Nothing here reads a credential: auth.json is checked to be a regular file and never opened.
// Sources (2026-12-08): https://docs.grok.com/build/settings/reference (GROK_HOME, config.toml, project .grok/config.toml,
// compatibility scanners), https://docs.grok.com/build/enterprise (managed_config.toml, requirements.toml) and the official
// Windows installer https://x.ai/cli/unified/install.ps1 (installs to %USERPROFILE%\.grok\bin, writes config.toml).
internal static class GrokProfile
{
    // Files Grok reads besides its own: the Claude and Cursor compatibility scanners (skills, rules, agents, MCP servers,
    // hooks) and project instructions. None may exist in the seat profile or above the turn directory.
    static readonly string[] Foreign = [".claude", ".claude.json", ".cursor", ".agents", ".mcp.json", "AGENTS.md", "CLAUDE.md", "GROK.md"];
    static readonly string[] Discovery = [".git", ".hg", ".svn", ".jj", ".grok", .. Foreign];

    internal sealed class Refusal(string code) : Exception(code) { public string Code { get; } = code; }

    // Returns null, or a fixed code naming only a fixed entry.
    internal static string? Check(string home, string workspace)
    {
        try
        {
            CheckHome(home);
            CheckWorkspace(workspace, home);
            return null;
        }
        catch (Refusal r) { return r.Code; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return "grok.profile.unreadable"; }
    }

    internal static void CheckHome(string home)
    {
        Absolute(home, "grok.profile.path");
        for (var dir = new DirectoryInfo(home); dir != null; dir = dir.Parent)
            if (!PlainDirectory(dir.FullName)) throw new Refusal("grok.profile.linked");
        foreach (string name in Foreign)
            if (Exists(Path.Combine(home, name))) throw new Refusal("grok.profile." + name);
        string grok = Path.Combine(home, ".grok");
        if (!Exists(grok)) return;
        if (!PlainDirectory(grok)) throw new Refusal("grok.profile..grok");
        // Bounded before anything is examined.
        if (Directory.EnumerateFileSystemEntries(grok).Take(129).Count() > 128) throw new Refusal("grok.profile.too-many");
        foreach (string entry in Directory.EnumerateFileSystemEntries(grok))
        {
            string name = Path.GetFileName(entry);
            switch (name)
            {
                // The installer's binaries; the executable that runs is held and hash-checked against the reviewed pin.
                // `downloads` is where xAI's installer keeps the fetched build before installing it.
                case "bin" or "downloads" or "sessions" or "logs" or "log" or "cache":
                    if (!PlainDirectory(entry)) throw new Refusal("grok.profile." + name);
                    break;
                // Customisation directories: allowed only empty.
                case "skills" or "plugins" or "agents" or "rules" or "commands" or "hooks":
                    if (!PlainDirectory(entry) || Directory.EnumerateFileSystemEntries(entry).Any()) throw new Refusal("grok.profile." + name);
                    break;
                // The `grok login` session (never read); the installer's and updater's channel record, the stock build it kept
                // for `grok update --legacy-stable` (never launched: only the pinned file is) and their lock files; the
                // CLI's version.json. Each a regular file, none read here.
                case "auth.json" or "channel-switch.json" or "channel-switch-public.exe" or "channel-switch.lock" or ".config-init.lock" or "version.json":
                    if (!RegularFile(entry)) throw new Refusal("grok.profile." + name);
                    break;
                case "config.toml":
                    CheckConfig(entry);
                    break;
                // Everything else, in particular managed_config.toml, requirements.toml and mcp_credentials.json (MCP OAuth).
                default:
                    throw new Refusal("grok.profile." + (Plain(name) ? name : "entry"));
            }
        }
    }

    // A strict subset of TOML: blank lines, whole-line comments, and exactly what xAI's official Windows installer writes
    // (https://x.ai/cli/unified/install.ps1, $channelTable and the `[cli]` lines it records):
    //   [cli]                                channel = "unified" (or "" / "stable"), installer = "internal"
    //   [cli.channels.unified]               binary = "agent-host", sources = [ the two official feed entries ]
    // plus `auto_update = false` under [cli]. Anything else (another channel or feed, an artifact mirror, a model with an
    // API key or base URL, MCP servers, permission rules, remembered approvals, hooks) is refused without being interpreted.
    static readonly string[] OfficialSources = [
        "{ url = \"https://x.ai/cli/unified\", auth = \"anonymous\" },",
        "{ url = \"https://storage.googleapis.com/grok-build-public-artifacts/cli/unified\", auth = \"anonymous\" },"];

    internal static void CheckConfig(string path)
    {
        if (!RegularFile(path)) throw new Refusal("grok.profile.config.toml");
        using var stream = Reused.OperatorFile.OpenRead(path);
        if (stream.Length > 65536) throw new Refusal("grok.profile.config.toml");
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        string text;
        try { text = new UTF8Encoding(false, true).GetString(bytes); }
        catch (DecoderFallbackException) { throw new Refusal("grok.profile.config.toml"); }
        string? table = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var sources = new HashSet<string>(StringComparer.Ordinal);
        bool inSources = false;
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.TrimEnd('\r').Trim(' ', '\t');
            if (inSources)
            {
                if (line == "]") { inSources = false; continue; }
                if (!OfficialSources.Contains(line, StringComparer.Ordinal) || !sources.Add(line)) throw new Refusal("grok.profile.config.toml");
                continue;
            }
            if (line.Length == 0 || line[0] == '#') continue;
            if (line is "[cli]" or "[cli.channels.unified]")
            {
                if (!seen.Add(line)) throw new Refusal("grok.profile.config.toml");
                table = line;
                continue;
            }
            int equals = line.IndexOf('=');
            if (table is null || equals < 0) throw new Refusal("grok.profile.config.toml");
            string key = line[..equals].Trim(' ', '\t'), value = line[(equals + 1)..].Trim(' ', '\t');
            bool allowed = (table, key) switch {
                ("[cli]", "auto_update") => value == "false",
                ("[cli]", "channel") => value is "\"\"" or "\"stable\"" or "\"unified\"",
                ("[cli]", "installer") => value == "\"internal\"",
                ("[cli.channels.unified]", "binary") => value == "\"agent-host\"",
                ("[cli.channels.unified]", "sources") => value == "[",
                _ => false };
            if (!allowed || !seen.Add(table + key)) throw new Refusal("grok.profile.config.toml");
            if (key == "sources") inSources = true;
        }
        if (inSources) throw new Refusal("grok.profile.config.toml");
    }

    // A fresh, empty turn directory with nothing above it that Grok or its compatibility scanners would load, except the
    // seat profile's own .grok, which CheckHome inspects.
    internal static void CheckWorkspace(string workspace, string home)
    {
        Absolute(workspace, "grok.workspace.path");
        string fullHome = Path.TrimEndingDirectorySeparator(Path.GetFullPath(home));
        for (var dir = new DirectoryInfo(workspace); dir != null; dir = dir.Parent)
        {
            if (!PlainDirectory(dir.FullName)) throw new Refusal("grok.workspace.linked");
            bool isHome = string.Equals(Path.TrimEndingDirectorySeparator(dir.FullName), fullHome,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
            foreach (string name in Discovery)
                if (!(isHome && name == ".grok") && Exists(Path.Combine(dir.FullName, name))) throw new Refusal("grok.workspace." + name);
        }
        if (Directory.EnumerateFileSystemEntries(workspace).Any()) throw new Refusal("grok.workspace.not-empty");
    }

    static void Absolute(string path, string code)
    {
        if (!Path.IsPathFullyQualified(path) || Path.TrimEndingDirectorySeparator(path) != Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)) ||
            OperatingSystem.IsWindows() && (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\'))
            throw new Refusal(code);
    }

    static bool Plain(string name) => name.Length is > 0 and <= 64 && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_');

    static FileAttributes? Attributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    static bool Exists(string path) => Attributes(path) is not null;
    static bool PlainDirectory(string path) =>
        Attributes(path) is { } a && (a & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) == FileAttributes.Directory;
    static bool RegularFile(string path) =>
        Attributes(path) is { } a && (a & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) == 0;
}

// Everything a seat launcher needs for one Grok turn, produced only after the per-launch checks pass. It holds the checked
// executable open (write and delete sharing denied, which Windows enforces) until it is disposed, so `grok update` or the
// installer cannot replace the file between the check and process creation. Dispose it after the child starts.
public sealed class GrokLaunchPlan : IDisposable
{
    readonly FileStream held;
    readonly GrokClientPin pin;
    bool disposed;
    public string Executable { get; }
    public string Home { get; }
    public string WorkingDirectory { get; }
    public IReadOnlyList<string> Arguments { get; }
    // The reviewed pin's model: pass it to GrokAcp.RunAsync, which selects and verifies it before the prompt.
    public string Model => pin.Model;

    internal GrokLaunchPlan(FileStream held, GrokClientPin pin, string executable, string home, string workingDirectory)
    {
        this.held = held; this.pin = pin;
        Executable = executable; Home = home; WorkingDirectory = workingDirectory; Arguments = GrokAcp.Arguments();
    }

    // The child's environment: GrokAcp's allow-list (no XAI_API_KEY, GROK_HOME, endpoint or proxy), the profile variables
    // set to the home that passed the check, and the auto-updater suppressed for this process as well as by the flag.
    public void ApplyEnvironment(IDictionary<string, string?> environment)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        GrokAcp.FilterEnvironment(environment);
        environment["USERPROFILE"] = Home;
        environment["HOME"] = Home;
        environment["APPDATA"] = Path.Combine(Home, "AppData", "Roaming");
        environment["LOCALAPPDATA"] = Path.Combine(Home, "AppData", "Local");
        environment["GROK_DISABLE_AUTOUPDATER"] = "1";
    }

    // Immediately before process creation: the file is still the pinned build, the profile is still clean and the turn
    // directory still empty. A disposed plan never confirms. Returns null, or a refusal code.
    public string? Confirm()
    {
        if (disposed) return "grok.plan-disposed";
        using var again = GrokClientPin.Hold(Executable, pin, out var refusal);
        return refusal ?? GrokProfile.Check(Home, WorkingDirectory);
    }

    public void Dispose() { disposed = true; held.Dispose(); }
}

// The single call C27's seat runtime makes immediately before each Grok launch: the executable against the reviewed pin,
// then the dedicated profile, then a fresh empty turn directory. Any refusal is a fixed code; nothing is launched.
public static class GrokLaunch
{
    // Always against the compiled-in pin (GrokClientPin.Pinned), never one supplied at runtime.
    public static GrokLaunchPlan? Prepare(string executable, string home, string turnDirectory, out string? refusal) =>
        Prepare(executable, home, turnDirectory, GrokClientPin.Pinned, out refusal);

    // Offline checks only, against a synthetic pin.
    internal static GrokLaunchPlan? Prepare(string executable, string home, string turnDirectory, GrokClientPin? pin, out string? refusal)
    {
        var held = GrokClientPin.Hold(executable, pin, out refusal);
        if (held is null) return null;
        refusal = GrokProfile.Check(home, turnDirectory);
        if (refusal is not null) { held.Dispose(); return null; }
        return new(held, pin!, executable, Path.GetFullPath(home), turnDirectory);
    }
}
