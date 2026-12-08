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
/// ACP session/new message on the child's stdin (Grok): never on a command line or in a file. Every other MCP source of the
/// client (user, project, plugin and connector servers) stays off by the client's own flags. <see cref="Check(ToolClient, IReadOnlyList{string}, IReadOnlyDictionary{string, string?}, string, TurnToken, IEnumerable{string})"/>
/// is the refusal C27 runs on the final launch, after all composition, immediately before it spawns the provider.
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

    // Flags that would widen what the provider can reach or approve. Refused in any launch that mounts the broker.
    static readonly string[] ClaudeRefused = ["--dangerously-skip-permissions", "--allow-dangerously-skip-permissions", "--permission-mode",
        "--plugin-dir", "--channels", "--dangerously-load-development-channels", "--add-dir", "--disallowedTools", "--disallowed-tools",
        // Inline subagent definitions can declare their own MCP servers.
        "--agents"];
    static readonly string[] CodexRefused = ["--dangerously-bypass-approvals-and-sandbox", "--yolo", "--full-auto", "--add-dir", "--enable"];

    static int Count(IReadOnlyList<string> args, string flag) => args.Count(a => a == flag);

    /// <summary>
    /// Null when the final launch connects the provider to the broker and to no other MCP server, with the token only where
    /// it belongs; otherwise a fixed refusal code, and C27 must not spawn. Run it on exactly the arguments and environment
    /// the process will receive.
    /// </summary>
    public static string? Check(ToolClient client, IReadOnlyList<string> args, IReadOnlyDictionary<string, string?> environment, string url,
        TurnToken token, IEnumerable<string> tools)
    {
        if (args is null || environment is null || token is null || tools is null) return "mount.invalid";
        if (!LoopbackUrl().IsMatch(url ?? "")) return "mount.url";
        ImmutableArray<string> allowed;
        try { allowed = RequireTools(tools); } catch (ArgumentException) { return "mount.tools"; }
        if (args.Any(a => a is null)) return "mount.invalid";
        // The token reaches the process only through its own variable.
        if (args.Any(a => a.Contains(token.Value, StringComparison.Ordinal))) return "mount.token-in-arguments";
        if (!environment.TryGetValue(TokenVariable, out var carried) || carried != token.Value) return "mount.token-missing";
        if (environment.Any(e => e.Key != TokenVariable && (e.Value?.Contains(token.Value, StringComparison.Ordinal) ?? false))) return "mount.token-elsewhere";
        switch (client)
        {
            case ToolClient.Claude:
            {
                if (args.Any(a => ClaudeRefused.Contains(a) || ClaudeRefused.Any(f => a.StartsWith(f + "=", StringComparison.Ordinal)))) return "mount.flag";
                if (args.Any(a => a.StartsWith("--mcp", StringComparison.Ordinal) && a != "--mcp-config") ||
                    args.Any(a => a.StartsWith("--strict-mcp-config=", StringComparison.Ordinal) || a.StartsWith("--mcp-config=", StringComparison.Ordinal)))
                    return "mount.mcp-flag";
                if (Count(args, "--strict-mcp-config") != 1) return "mount.not-strict";
                int config = IndexOf(args, "--mcp-config");
                if (Count(args, "--mcp-config") != 1 || config + 1 >= args.Count || args[config + 1] != ClaudeMcpConfig(url!)) return "mount.server";
                int builtIn = IndexOf(args, "--tools");
                if (Count(args, "--tools") != 1 || builtIn + 1 >= args.Count || args[builtIn + 1] != "") return "mount.built-in-tools";
                if (Count(args, "--allowedTools") + Count(args, "--allowed-tools") != 1) return "mount.allowed-tools";
                int start = Math.Max(IndexOf(args, "--allowedTools"), IndexOf(args, "--allowed-tools")) + 1;
                var approved = args.Skip(start).TakeWhile(a => !a.StartsWith('-')).ToArray();
                if (approved.Length == 0 || approved.Any(a => !allowed.Select(t => "mcp__" + ServerName + "__" + t).Contains(a))) return "mount.allowed-tools";
                if (!environment.TryGetValue("MCP_PROTOCOL_NEGOTIATION", out var negotiation) || negotiation != "legacy") return "mount.negotiation";
                return null;
            }
            case ToolClient.Codex:
            {
                if (args.Any(a => CodexRefused.Contains(a))) return "mount.flag";
                if (Count(args, "--ignore-user-config") != 1) return "mount.user-config";
                if (!Pair(args, "--disable", "plugins") || !Pair(args, "--disable", "apps")) return "mount.plugins";
                var overrides = new List<string>();
                for (int i = 0; i < args.Count; i++)
                {
                    if (args[i].StartsWith("--config=", StringComparison.Ordinal) || (args[i].StartsWith("-c", StringComparison.Ordinal) && args[i] != "-c"))
                        return "mount.config-form";
                    if (args[i] is "-c" or "--config") { if (i + 1 >= args.Count) return "mount.config-form"; overrides.Add(args[++i]); }
                }
                var expected = Codex(url!, token, allowed).Arguments.Where((_, i) => i % 2 == 1).ToHashSet(StringComparer.Ordinal);
                var servers = overrides.Where(o => o.TrimStart().StartsWith("mcp_servers", StringComparison.Ordinal)).ToList();
                if (servers.Count != expected.Count || !servers.ToHashSet(StringComparer.Ordinal).SetEquals(expected)) return "mount.server";
                if (overrides.Any(o => !o.TrimStart().StartsWith("mcp_servers", StringComparison.Ordinal) && o.Contains("mcp", StringComparison.OrdinalIgnoreCase)))
                    return "mount.mcp-override";
                return null;
            }
            default: return "mount.client";
        }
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

    static bool Pair(IReadOnlyList<string> args, string flag, string value)
    {
        for (int i = 0; i + 1 < args.Count; i++) if (args[i] == flag && args[i + 1] == value) return true;
        return false;
    }
}
