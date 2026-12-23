using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Poe.Tools.Host;

/// <summary>The provider clients whose MCP mounting is specified. Antigravity is absent: its MCP handshake is undocumented
/// and no client is pinned, so it is never given the broker.</summary>
public enum ToolClient { Claude, Codex, Grok }

/// <summary>The launch-side pieces that connect one provider turn to the broker, and nothing else.</summary>
public sealed record ToolLaunch(ImmutableArray<string> Arguments, ImmutableDictionary<string, string> Environment);

/// <summary>
/// C16 bypass prevention, launch side. The provider process gets exactly one MCP server, <c>poe</c>, at the broker's
/// loopback URL, with the turn token only in the environment variable <see cref="TokenVariable"/> (Claude, Codex) or in the
/// ACP session/new message on the child's stdin (Grok): never on a command line, in a file or in a log. Every other MCP
/// source of the client (user, project, plugin and connector servers) stays off by the client's own flags, which the
/// pinned seat vector carries. <c>Check</c> is the allowlist C27 runs on the final launch, after all composition,
/// immediately before it spawns the provider: the final vector must be exactly the seat vector with the fragment at its
/// fixed position, and the final environment exactly the seat environment plus the launch variables.
/// </summary>
public static partial class ToolMount
{
    public const string ServerName = "poe";
    public const string TokenVariable = "POE_TOOLS_TOKEN";

    [GeneratedRegex(@"\Ahttp://127\.0\.0\.1:(102[4-9]|10[3-9][0-9]|1[1-9][0-9]{2}|[2-9][0-9]{3}|[1-5][0-9]{4}|6[0-4][0-9]{3}|65[0-4][0-9]{2}|655[0-2][0-9]|6553[0-5])/mcp\z", RegexOptions.CultureInvariant)]
    private static partial Regex LoopbackUrl();

    static string RequireUrl(string url) =>
        url is not null && LoopbackUrl().IsMatch(url) ? url : throw new ArgumentException("The broker URL must be http://127.0.0.1:{port}/mcp.", nameof(url));

    static ImmutableArray<string> RequireTools(IEnumerable<string> tools)
    {
        var list = tools.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToImmutableArray();
        if (list.IsEmpty || list.Any(t => !PilotTools.Allowlist.Contains(t))) throw new ArgumentException("Only pilot tools can be mounted.", nameof(tools));
        return list;
    }

    /// <summary>The single-server map for Claude's <c>--mcp-config</c>. The header names the variable; Claude expands it.</summary>
    public static string ClaudeMcpConfig(string url) => JsonSerializer.Serialize(new { mcpServers = new Dictionary<string, object> {
        [ServerName] = new { type = "http", url = RequireUrl(url), headers = new { Authorization = "Bearer ${" + TokenVariable + "}" } } } });

    /// <summary>
    /// Claude Code: replaces the empty <c>--strict-mcp-config --mcp-config {"mcpServers":{}}</c> of the seat vector. Built-in
    /// tools stay off (<c>--tools ""</c>, unchanged); the allowlisted MCP tools are pre-approved. The environment pins the
    /// legacy handshake (no server/discover probe, no sibling probe process) and carries the token.
    /// </summary>
    public static ToolLaunch Claude(string url, TurnToken token, IEnumerable<string> tools)
    {
        ArgumentNullException.ThrowIfNull(token);
        var allowed = RequireTools(tools);
        return new([ "--strict-mcp-config", "--mcp-config", ClaudeMcpConfig(url), "--allowedTools", .. allowed.Select(t => "mcp__" + ServerName + "__" + t) ],
            ImmutableDictionary.CreateRange<string, string>(StringComparer.Ordinal, [ new(TokenVariable, token.Value), new("MCP_PROTOCOL_NEGOTIATION", "legacy") ]));
    }

    /// <summary>
    /// Codex: <c>-c</c> overrides that add the one Streamable HTTP server, read the bearer token from the environment, expose
    /// only the allowlisted tools and fail the run when the server cannot start. <c>--ignore-user-config</c>,
    /// <c>--disable plugins</c> and <c>--disable apps</c> must already be in the vector.
    /// </summary>
    public static ToolLaunch Codex(string url, TurnToken token, IEnumerable<string> tools)
    {
        ArgumentNullException.ThrowIfNull(token);
        var allowed = RequireTools(tools);
        string prefix = "mcp_servers." + ServerName + ".";
        string[] values = [
            prefix + "url=" + JsonSerializer.Serialize(RequireUrl(url)),
            prefix + "bearer_token_env_var=" + JsonSerializer.Serialize(TokenVariable),
            prefix + "enabled_tools=" + JsonSerializer.Serialize(allowed),
            prefix + "required=true",
            prefix + "startup_timeout_sec=10",
            prefix + "tool_timeout_sec=10" ];
        return new([.. values.SelectMany(v => new[] { "-c", v })],
            ImmutableDictionary.CreateRange<string, string>(StringComparer.Ordinal, [ new(TokenVariable, token.Value) ]));
    }

    /// <summary>
    /// Grok Build over ACP: the <c>mcpServers</c> of session/new, replacing the empty array. ACP has no environment
    /// indirection for HTTP headers, so the token travels in this message on the child's stdin, never on its command line.
    /// Usable only when the agent's initialize reported <c>agentCapabilities.mcpCapabilities.http</c> true.
    /// </summary>
    public static JsonArray GrokMcpServers(string url, TurnToken token)
    {
        ArgumentNullException.ThrowIfNull(token);
        return [ new JsonObject { ["type"] = "http", ["name"] = ServerName, ["url"] = RequireUrl(url),
            ["headers"] = new JsonArray(new JsonObject { ["name"] = "Authorization", ["value"] = "Bearer " + token.Value }) } ];
    }

    // ---- The launch check: an allowlist, not a deny-list ----
    // The seat vector C27 composes without tools (Poe.Providers.NativeInvocation.Arguments, plus an optional model) must
    // parse under this grammar: every flag known, with its arity and value, single-valued flags once, every pinned flag
    // present. The final vector must then equal exactly that seat vector with the broker fragment substituted at the fixed
    // position: nothing extra, missing, reordered, joined (--flag=value), repeated or appended to a variadic flag.
    sealed record Flag(int Arity, Func<string, bool> Value, bool Required = true, bool Repeatable = false);

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9._:\[\]-]{0,63}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ModelId();
    [GeneratedRegex(@"\A[a-z0-9_]{1,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex FeatureName();

    const string EmptyServers = "{\"mcpServers\":{}}";
    static readonly JsonNode SeatSettings = JsonNode.Parse(
        "{\"disableAllHooks\":true,\"disableClaudeAiConnectors\":true,\"syncClaudeAiPlugins\":false,\"syncClaudeAiSkills\":false}")!;

    static bool Settings(string value)
    {
        try { return JsonNode.DeepEquals(JsonNode.Parse(value), SeatSettings); }
        catch (JsonException) { return false; }
    }

    static readonly Dictionary<string, Flag> ClaudeGrammar = new(StringComparer.Ordinal) {
        ["-p"] = new(0, _ => true), ["--restricted"] = new(0, _ => true),
        ["--tools"] = new(1, v => v == ""), ["--setting-sources"] = new(1, v => v == ""), ["--settings"] = new(1, Settings),
        ["--strict-mcp-config"] = new(0, _ => true), ["--mcp-config"] = new(1, v => v == EmptyServers),
        ["--disable-slash-commands"] = new(0, _ => true), ["--no-session-persistence"] = new(0, _ => true),
        ["--output-format"] = new(1, v => v == "stream-json"), ["--verbose"] = new(0, _ => true),
        ["--model"] = new(1, v => ModelId().IsMatch(v), Required: false) };

    // The seat's -c overrides, exactly as pinned; any other key or value (sandbox, MCP, model provider, profile) is refused.
    static readonly HashSet<string> CodexOverrides = new(StringComparer.Ordinal) {
        "web_search=\"disabled\"", "tools.experimental_request_user_input.enabled=false", "cloud.skills.enabled=false", "agents.enabled=false",
        "analytics.enabled=false" };

    // Every feature the pinned NativeInvocation vector disables (Codex 0.173.0); a seat must disable all of them.
    static readonly HashSet<string?> CodexDisables = new(StringComparer.Ordinal) {
        "apps", "multi_agent", "unified_exec", "shell_tool", "view_image", "goals", "image_generation", "hooks", "sleep_tool", "plugins", "code_mode_host" };

    static readonly Dictionary<string, Flag> CodexGrammar = new(StringComparer.Ordinal) {
        ["--strict-config"] = new(0, _ => true), ["--json"] = new(0, _ => true), ["--ephemeral"] = new(0, _ => true),
        ["--skip-git-repo-check"] = new(0, _ => true), ["--sandbox"] = new(1, v => v == "read-only"),
        ["--ignore-user-config"] = new(0, _ => true), ["--ignore-rules"] = new(0, _ => true),
        ["--disable"] = new(1, v => FeatureName().IsMatch(v), Repeatable: true),
        ["-c"] = new(1, CodexOverrides.Contains, Repeatable: true),
        ["-m"] = new(1, v => ModelId().IsMatch(v), Required: false), ["--model"] = new(1, v => ModelId().IsMatch(v), Required: false) };

    // Parses a seat vector between its fixed ends; null when any token is unknown, malformed, missing or repeated.
    static List<(string Flag, string? Value)>? Parse(IReadOnlyList<string> args, int from, int to, Dictionary<string, Flag> grammar)
    {
        var parsed = new List<(string, string?)>();
        for (int i = from; i < to; i++)
        {
            if (!grammar.TryGetValue(args[i], out var flag)) return null;
            string? value = null;
            if (flag.Arity == 1) { if (++i >= to) return null; value = args[i]; if (!flag.Value(value)) return null; }
            parsed.Add((args[i - flag.Arity], value));
        }
        foreach (var (name, flag) in grammar)
        {
            int count = parsed.Count(p => p.Item1 == name);
            if ((flag.Required && count == 0) || (!flag.Repeatable && count > 1)) return null;
        }
        return parsed;
    }

    static bool ClaudeSeat(IReadOnlyList<string> seat)
    {
        if (Parse(seat, 0, seat.Count, ClaudeGrammar) is null) return false;
        int i = IndexOf(seat, "--strict-mcp-config");
        // The empty strict map is the substitution point. The token after it must be a flag, so the fragment's variadic
        // --allowedTools list ends exactly where the fragment ends.
        // (The grammar has already pinned the --mcp-config value to the empty map.)
        return i >= 0 && i + 3 < seat.Count && seat[i + 1] == "--mcp-config" && ClaudeGrammar.ContainsKey(seat[i + 3]);
    }

    static bool CodexSeat(IReadOnlyList<string> seat)
    {
        if (seat.Count < 2 || seat[0] != "exec" || seat[^1] != "-") return false;
        if (Parse(seat, 1, seat.Count - 1, CodexGrammar) is not { } parsed) return false;
        if (parsed.Count(p => p.Flag is "-m" or "--model") > 1) return false;
        var disabled = parsed.Where(p => p.Flag == "--disable").Select(p => p.Value).ToHashSet(StringComparer.Ordinal);
        return CodexDisables.IsSubsetOf(disabled) && parsed.Count(p => p.Flag == "-c") == CodexOverrides.Count &&
            parsed.Where(p => p.Flag == "-c").Select(p => p.Value).Distinct(StringComparer.Ordinal).Count() == CodexOverrides.Count;
    }

    /// <summary>The final vector: the seat vector with the broker fragment at its fixed position. Throws for a seat vector
    /// outside the grammar.</summary>
    public static ImmutableArray<string> Compose(ToolClient client, IReadOnlyList<string> seat, ToolLaunch launch)
    {
        ArgumentNullException.ThrowIfNull(seat); ArgumentNullException.ThrowIfNull(launch);
        if (seat.Any(a => a is null)) throw new ArgumentException("Invalid seat vector.", nameof(seat));
        switch (client)
        {
            case ToolClient.Claude when ClaudeSeat(seat):
            {
                int i = IndexOf(seat, "--strict-mcp-config");
                return [.. seat.Take(i), .. launch.Arguments, .. seat.Skip(i + 3)];
            }
            case ToolClient.Codex when CodexSeat(seat):
                return [.. seat.Take(seat.Count - 1), .. launch.Arguments, "-"];
            default: throw new ArgumentException("The seat vector is not the pinned seat grammar.", nameof(seat));
        }
    }

    // The seat process environment, mirrored from Poe.Runtime.Windows.Collaboration.SeatEnvironment (C27): the base path
    // variables plus each family's fixed values. Names compare case-insensitively, as Windows does.
    static readonly string[] SeatPaths = ["SystemRoot", "WINDIR", "USERPROFILE", "HOME", "APPDATA", "LOCALAPPDATA", "TEMP", "TMP"];
    static IReadOnlyDictionary<string, string> SeatFixed(ToolClient client) => client switch {
        ToolClient.Claude => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) {
            ["CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC"] = "1", ["CLAUDE_CODE_DISABLE_OFFICIAL_MARKETPLACE_AUTOINSTALL"] = "1" },
        _ => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) };

    static bool UniqueNames(IReadOnlyDictionary<string, string?> environment) =>
        environment.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() == environment.Count;

    static bool SeatEnvironment(ToolClient client, IReadOnlyDictionary<string, string?> seat)
    {
        if (!UniqueNames(seat)) return false;
        var fix = SeatFixed(client);
        if (seat.Count != SeatPaths.Length + fix.Count) return false;
        foreach (var (key, value) in seat)
        {
            if (value is null || value.Length == 0 || value.Contains('\0') || key.Contains('\0') || key.Contains('=')) return false;
            if (fix.TryGetValue(key, out var pinned)) { if (value != pinned) return false; }
            else if (!SeatPaths.Contains(key, StringComparer.OrdinalIgnoreCase)) return false;
        }
        return true;
    }

    /// <summary>
    /// Null when the final launch is exactly the seat launch with the broker mounted, and nothing else; otherwise a fixed
    /// refusal code, and C27 must not spawn. <paramref name="seatArguments"/> and <paramref name="seatEnvironment"/> are the
    /// vector and environment C27 would use for this seat without tools; <paramref name="finalArguments"/> and
    /// <paramref name="finalEnvironment"/> are exactly what the process will receive.
    /// </summary>
    public static string? Check(ToolClient client, IReadOnlyList<string> seatArguments, IReadOnlyDictionary<string, string?> seatEnvironment,
        IReadOnlyList<string> finalArguments, IReadOnlyDictionary<string, string?> finalEnvironment, string url, TurnToken token, IEnumerable<string> tools)
    {
        if (seatArguments is null || seatEnvironment is null || finalArguments is null || finalEnvironment is null || token is null || tools is null)
            return "mount.invalid";
        if (client is not (ToolClient.Claude or ToolClient.Codex)) return "mount.client";
        if (!LoopbackUrl().IsMatch(url ?? "")) return "mount.url";
        ImmutableArray<string> allowed;
        try { allowed = RequireTools(tools); } catch (ArgumentException) { return "mount.tools"; }
        if (seatArguments.Any(a => a is null) || finalArguments.Any(a => a is null)) return "mount.invalid";
        if (!(client == ToolClient.Claude ? ClaudeSeat(seatArguments) : CodexSeat(seatArguments))) return "mount.seat";
        if (!SeatEnvironment(client, seatEnvironment) || seatEnvironment.Values.Any(v => v!.Contains(token.Value, StringComparison.Ordinal)))
            return "mount.seat-environment";
        // The token reaches the process only through its own variable.
        if (finalArguments.Any(a => a.Contains(token.Value, StringComparison.Ordinal))) return "mount.token-in-arguments";
        var launch = client == ToolClient.Claude ? Claude(url!, token, allowed) : Codex(url!, token, allowed);
        if (!finalArguments.SequenceEqual(Compose(client, seatArguments, launch), StringComparer.Ordinal)) return "mount.arguments";
        if (!UniqueNames(finalEnvironment)) return "mount.environment-duplicate";
        if (finalEnvironment.Any(e => !string.Equals(e.Key, TokenVariable, StringComparison.OrdinalIgnoreCase) &&
            (e.Value?.Contains(token.Value, StringComparison.Ordinal) ?? false))) return "mount.token-elsewhere";
        var expected = new Dictionary<string, string?>(seatEnvironment, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in launch.Environment) expected[key] = value;
        var actual = new Dictionary<string, string?>(finalEnvironment, StringComparer.OrdinalIgnoreCase);
        if (!actual.TryGetValue(TokenVariable, out var carried) || carried != token.Value) return "mount.token-missing";
        if (actual.Count != expected.Count || expected.Any(e => !actual.TryGetValue(e.Key, out var v) || !string.Equals(v, e.Value, StringComparison.Ordinal)))
            return "mount.environment";
        return null;
    }

    /// <summary>Null when the ACP session/new <c>mcpServers</c> is exactly the broker's one HTTP server for this token and the
    /// agent advertised HTTP MCP support; otherwise a fixed refusal code.</summary>
    public static string? CheckGrok(JsonNode? mcpServers, bool agentSupportsHttp, string url, TurnToken token)
    {
        if (token is null || mcpServers is not JsonArray) return "mount.invalid";
        if (!agentSupportsHttp) return "mount.http-unsupported";
        if (!LoopbackUrl().IsMatch(url ?? "")) return "mount.url";
        return JsonNode.DeepEquals(mcpServers, GrokMcpServers(url!, token)) ? null : "mount.server";
    }

    static int IndexOf(IReadOnlyList<string> args, string flag)
    {
        for (int i = 0; i < args.Count; i++) if (args[i] == flag) return i;
        return -1;
    }

}
