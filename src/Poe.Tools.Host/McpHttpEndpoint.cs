using System.Text;
using System.Text.Json;
using Poe.Tools.Mcp;

namespace Poe.Tools.Host;

/// <summary>One HTTP request as the host's listener received it. Header values are the raw single values (null when
/// absent; the host refuses a repeated header before calling). The body is at most <see cref="McpHttpEndpoint.MaxBody"/>.</summary>
public sealed record McpHttpRequest(string Method, string? Host, string? Origin, string? Authorization, string? ContentType,
    string? Accept, string? ProtocolVersion, string? SessionId, ReadOnlyMemory<byte> Body);

/// <summary>The reply to write: status, optional content type, optional Mcp-Session-Id and Allow headers, and the body.</summary>
public sealed record McpHttpResponse(int Status, string? ContentType, string? SessionId, string? Allow, ReadOnlyMemory<byte> Body);

/// <summary>
/// C16 Streamable HTTP binding of the per-turn broker (MCP 2025-11-25 and 2025-06-18 transports), as a pure request
/// handler: it binds no socket. C27 mounts it on a loopback-only listener at <c>http://127.0.0.1:{port}/mcp</c> and passes
/// each request through unchanged. Every refusal happens before any read:
/// <list type="bullet">
/// <item>Host must be exactly <c>127.0.0.1:{port}</c> and any Origin is refused (DNS rebinding; no browser is a client): 403.</item>
/// <item>POST, and DELETE to end one of the token's own sessions (204, freeing its slot); GET (no server-initiated stream)
/// and every other method get 405.</item>
/// <item><c>Authorization: Bearer {turn token}</c> of a live turn, or 401. The token alone decides the caller.</item>
/// <item>JSON content type (415), an Accept that takes JSON (406), at most 8 KiB (413).</item>
/// <item>initialize opens a session (a fresh McpPeer over the turn's gateway) and returns its Mcp-Session-Id. Every other
/// message needs one of this token's sessions (400 without, 404 for an unknown or foreign one) and an MCP-Protocol-Version
/// equal to the version that session negotiated (400 otherwise, including a missing header: stricter than the transport,
/// which lets a server assume the negotiated version).</item>
/// </list>
/// A request without a session, such as the 2026-07-28 server/discover probe, gets 400 with a plain JSON-RPC error, so a
/// dual-era client falls back to initialize.
/// </summary>
public sealed class McpHttpEndpoint
{
    public const int MaxBody = 8192;
    readonly ToolHost host;
    readonly string authority;

    public McpHttpEndpoint(ToolHost host, int port)
    {
        if (port is < 1024 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        this.host = host ?? throw new ArgumentNullException(nameof(host));
        authority = "127.0.0.1:" + port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        Url = "http://" + authority + "/mcp";
    }

    /// <summary>The only URL a provider is given: loopback, port fixed by the host, path /mcp.</summary>
    public string Url { get; }

    static McpHttpResponse Status(int status, string? allow = null) => new(status, null, null, allow, ReadOnlyMemory<byte>.Empty);

    static McpHttpResponse RpcError(int status, JsonElement? id, int code, string message) =>
        new(status, "application/json", null, null, JsonSerializer.SerializeToUtf8Bytes(new { jsonrpc = "2.0", id, error = new { code, message } }));

    static string? Bearer(string? header) =>
        header is { Length: > 7 } && header.StartsWith("Bearer ", StringComparison.Ordinal) ? header[7..] : null;

    static bool Json(string? contentType)
    {
        if (contentType is null) return false;
        string media = contentType.Split(';')[0].Trim();
        return string.Equals(media, "application/json", StringComparison.OrdinalIgnoreCase);
    }

    // RFC 9110 §12.5.1, matched against the representation actually sent: bare application/json, with no media
    // parameters. A range with a media parameter (profile, charset, ...) names another representation and does not match.
    // Among matching ranges the most specific decides (application/json, then application/*, then */*); a quality of 0
    // declines. A malformed or repeated quality makes the whole header unacceptable (fail closed). Parameters after q are
    // accept extensions and are ignored. Commas and semicolons inside quoted parameter values do not separate anything.
    // Splits on a separator outside quoted strings (RFC 9110 §5.6.4, with backslash quoted pairs inside them). Null for an
    // unterminated quoted string, which makes the header malformed.
    static List<string>? SplitOutsideQuotes(string text, char separator)
    {
        var parts = new List<string>();
        var current = new System.Text.StringBuilder();
        bool quoted = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (quoted && c == '\\' && i + 1 < text.Length) { current.Append(c).Append(text[++i]); continue; }
            if (c == '"') quoted = !quoted;
            if (c == separator && !quoted) { parts.Add(current.ToString()); current.Clear(); continue; }
            current.Append(c);
        }
        if (quoted) return null;
        parts.Add(current.ToString());
        return parts;
    }

    static bool AcceptsJson(string? accept)
    {
        if (accept is null || SplitOutsideQuotes(accept, ',') is not { } ranges) return false;
        int best = -1; double quality = 0;
        foreach (var range in ranges)
        {
            if (SplitOutsideQuotes(range, ';') is not { } parts) return false;
            string media = parts[0].Trim().ToLowerInvariant();
            int specificity = media switch { "application/json" => 2, "application/*" => 1, "*/*" => 0, _ => -1 };
            double q = 1;
            bool weighted = false, parameterised = false;
            foreach (var parameter in parts.Skip(1))
            {
                var pair = parameter.Split('=', 2);
                if (!string.Equals(pair[0].Trim(), "q", StringComparison.OrdinalIgnoreCase))
                {
                    if (!weighted) parameterised = true;
                    continue;
                }
                string value = pair.Length == 2 ? pair[1].Trim() : "";
                if (weighted || !System.Text.RegularExpressions.Regex.IsMatch(value, @"\A(0(\.[0-9]{0,3})?|1(\.0{0,3})?)\z")) return false;
                weighted = true;
                q = double.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
            }
            if (specificity < 0 || parameterised) continue;
            // Among equally specific ranges, the highest quality wins.
            if (specificity > best || (specificity == best && q > quality)) { best = specificity; quality = q; }
        }
        return best >= 0 && quality > 0;
    }

    // What kind of JSON-RPC message the body is, read without acting on it: initialize request, other request, notification,
    // or something else (a response, an array, invalid JSON). Unparseable bodies are left to the peer when a session exists.
    enum Kind { Initialize, Request, Notification, Other }

    static (Kind Kind, JsonElement? Id) Classify(ReadOnlyMemory<byte> body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 8, AllowDuplicateProperties = false });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("method", out var method) || method.ValueKind != JsonValueKind.String)
                return (Kind.Other, null);
            if (!root.TryGetProperty("id", out var id)) return (Kind.Notification, null);
            JsonElement? correlation = McpPeer.ValidId(id) ? id.Clone() : null;
            return (method.GetString() == "initialize" ? Kind.Initialize : Kind.Request, correlation);
        }
        // InvalidOperationException: a method or member name with half a surrogate pair, which is no text.
        catch (Exception e) when (e is JsonException or InvalidOperationException) { return (Kind.Other, null); }
    }

    public async Task<McpHttpResponse> HandleAsync(McpHttpRequest request, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        // Transport origin first: nothing about the token is looked at for a request a browser could have sent.
        if (!string.Equals(request.Host, authority, StringComparison.Ordinal) || request.Origin is not null) return Status(403);
        bool delete = string.Equals(request.Method, "DELETE", StringComparison.Ordinal);
        if (!delete && !string.Equals(request.Method, "POST", StringComparison.Ordinal)) return Status(405, "POST, DELETE");
        string? token = Bearer(request.Authorization);
        if (!host.Authenticated(token)) return Status(401);
        if (delete)
        {
            // The transport's explicit session end: frees the slot. Receipts, budgets and the turn are untouched.
            if (request.SessionId is null) return Status(400);
            if (host.HttpSession(token, request.SessionId) is not { } ending) { host.AuditHttp(token, "mcp.unknown-session"); return Status(404); }
            if (!string.Equals(request.ProtocolVersion, ending.NegotiatedVersion, StringComparison.Ordinal)) { host.AuditHttp(token, "mcp.version-header"); return Status(400); }
            host.DropHttpSession(token, request.SessionId);
            host.AuditHttp(token, "mcp.session-closed");
            return Status(204);
        }
        if (!Json(request.ContentType)) return Status(415);
        if (!AcceptsJson(request.Accept)) return Status(406);
        if (request.Body.Length > MaxBody) return Status(413);

        var (kind, id) = Classify(request.Body);
        if (kind == Kind.Initialize)
        {
            if (request.SessionId is not null) { host.AuditHttp(token, "mcp.reinitialize"); return RpcError(400, id, -32600, "Bad Request: initialize inside a session"); }
            if (host.OpenHttpSession(token) is not { } opened) return RpcError(400, id, -32600, "Bad Request: no session available");
            var reply = await opened.Peer.ExchangeAsync(request.Body, cancellation);
            if (reply is { } r && r.TryGetProperty("result", out _))
            {
                host.AuditHttp(token, "mcp.session-opened");
                return new(200, "application/json", opened.Id, null, JsonSerializer.SerializeToUtf8Bytes(r));
            }
            host.DropHttpSession(token, opened.Id);
            return reply is { } failed ? new(200, "application/json", null, null, JsonSerializer.SerializeToUtf8Bytes(failed)) : Status(202);
        }
        if (request.SessionId is null) { host.AuditHttp(token, "mcp.no-session"); return RpcError(400, id, -32600, "Bad Request: no session"); }
        if (host.HttpSession(token, request.SessionId) is not { } peer) { host.AuditHttp(token, "mcp.unknown-session"); return Status(404); }
        if (peer.NegotiatedVersion is not { } version || !string.Equals(request.ProtocolVersion, version, StringComparison.Ordinal))
        {
            host.AuditHttp(token, "mcp.version-header");
            return RpcError(400, id, -32600, "Bad Request: MCP-Protocol-Version");
        }
        var answer = await peer.ExchangeAsync(request.Body, cancellation);
        if (kind is Kind.Notification) return Status(202);
        // A body that is not a request (invalid JSON, an array, a response to a request this server never sends) is not
        // accepted: 400 with the peer's JSON-RPC error.
        if (kind is Kind.Other) return answer is { } e ? new(400, "application/json", null, null, JsonSerializer.SerializeToUtf8Bytes(e)) : Status(400);
        // A request whose waiter was cancelled has no reply (cancellation); the client has already abandoned it.
        return answer is { } a ? new(200, "application/json", null, null, JsonSerializer.SerializeToUtf8Bytes(a)) : Status(202);
    }
}
