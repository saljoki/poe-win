using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Security.Cryptography;
using Poe.Contracts;
using Poe.Tools.Mcp;

namespace Poe.Tools.Host;

// The credential a provider receives for exactly one turn: an unguessable token for the turn's MCP endpoint. The host
// keeps only its SHA-256, so neither a log nor the session table holds a usable token.
public sealed record TurnToken(string Value)
{
    // Never printed: a log line or exception message must not carry a usable token.
    public override string ToString() => "TurnToken { Value = <redacted> }";
}

/// <summary>
/// C16 shared tool broker. The authenticated host opens a session per turn with an immutable TurnBinding; the provider's
/// MCP client presents only the turn token. Everything about who is calling comes from the session, never from MCP.
/// Reads go through ReadGateway (canonical keys, budgets, bounding, revocation withholding) and, underneath it, through
/// durable receipts: a read is claimed before it runs and completed after, so a restart replays a completed read without
/// running it again and reports an unfinished one as Unknown. The Rooms host mounts it only with the Tools flag, for the
/// synthetic Planner and, once the owner approves it, for the live seats of the pilot rooms.
/// </summary>
public sealed class ToolHost
{
    // Closing is revocation for the whole life of the gateway: its grant callback reads this flag, so an outstanding read,
    // an earlier McpPeer reference or a callback still finishing after a reopen all withhold their result.
    sealed class Session(TurnBinding binding)
    {
        public TurnBinding Binding { get; } = binding;
        public volatile bool Closed;
        public ReadGateway Gateway = null!;
        public McpPeer Peer = null!;
        // Streamable HTTP sessions (McpHttpEndpoint): one McpPeer per initialize, all over this turn's gateway, so
        // receipts, budgets and revocation are shared. A session id means nothing without this turn's token.
        public readonly Dictionary<string, McpPeer> Http = new(StringComparer.Ordinal);
    }

    /// <summary>At most this many HTTP MCP sessions per turn (a client reconnecting, or Claude Code's probe and its client).</summary>
    public const int MaxHttpSessionsPerTurn = 4;

    readonly SqliteReceiptStore store;
    readonly Func<TurnBinding, ReadGrant?> grants;
    readonly Func<TurnBinding, ToolRequest, CancellationToken, Task<string?>> reader;
    readonly TimeProvider clock;
    readonly ConcurrentDictionary<string, Session> sessions = new(StringComparer.Ordinal);
    readonly ConcurrentDictionary<Guid, string> turns = new();

    public ToolHost(SqliteReceiptStore store, Func<TurnBinding, ReadGrant?> grants,
        Func<TurnBinding, ToolRequest, CancellationToken, Task<string?>> reader, TimeProvider? clock = null)
    {
        this.store = store ?? throw new ArgumentNullException(nameof(store));
        this.grants = grants ?? throw new ArgumentNullException(nameof(grants));
        this.reader = reader ?? throw new ArgumentNullException(nameof(reader));
        this.clock = clock ?? TimeProvider.System;
    }

    static string Hash(string token) => Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token)));

    void Audit(TurnBinding? binding, string tool, string code) =>
        store.Audit(binding?.Caller.ActorId, binding?.RoomId, binding?.TurnId, tool, code, clock.GetUtcNow());

    /// <summary>Opens the single session for this turn. Called by the host only, with a binding it has authenticated.</summary>
    public TurnToken OpenTurn(TurnBinding binding)
    {
        if (binding is null) throw new ContractException(ErrorCode.InvalidInput);
        var session = new Session(binding);
        session.Gateway = new ReadGateway(binding, () => session.Closed ? null : grants(binding), Durable,
            audit => store.Audit(audit.ActorId, audit.RoomId, binding.TurnId, audit.ToolId, audit.Code, clock.GetUtcNow()), clock,
            () => store.Deliver(binding.TurnId, ReadGateway.MaxDeliveriesPerTurn));
        session.Peer = new McpPeer(session.Gateway);
        // A turn resumes only under the identical authoritative binding that first opened it.
        if (!store.BindTurn(binding)) { Audit(binding, "session", "session.binding-mismatch"); throw new ContractException(ErrorCode.Conflict); }
        string token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        string hash = Hash(token);
        if (!turns.TryAdd(binding.TurnId, hash)) throw new ContractException(ErrorCode.Conflict);
        sessions[hash] = session;
        Audit(binding, "session", "session.opened");
        return new(token);
    }

    /// <summary>Ends the turn: the token stops working at once. Receipts stay, so a reopened turn cannot rerun a read.</summary>
    public void CloseTurn(TurnBinding binding)
    {
        if (turns.TryRemove(binding.TurnId, out var hash) && sessions.TryRemove(hash, out var session))
        {
            session.Closed = true;
            Audit(session.Binding, "session", "session.closed");
        }
    }

    Session? Authenticate(string? token)
    {
        if (token is { Length: > 0 and <= 128 } && sessions.TryGetValue(Hash(token), out var session)) return session;
        Audit(null, "session", "session.denied");
        return null;
    }

    /// <summary>The turn a token is live for, or null, without an audit row: the listener chooses a request allowance with
    /// it before the endpoint authenticates (and audits) the request. It grants nothing.</summary>
    public Guid? LiveTurn(string? token) =>
        token is { Length: > 0 and <= 128 } && sessions.TryGetValue(Hash(token), out var session) ? session.Binding.TurnId : null;

    /// <summary>The MCP endpoint for a turn, or null for any token that is not a live session.</summary>
    public McpPeer? Peer(string? token) => Authenticate(token)?.Peer;

    public string[] ListTools(string? token) => Authenticate(token)?.Gateway.List() ?? [];

    /// <summary>True when the token names a live turn session. Used by the HTTP binding before it reads a session id.</summary>
    internal bool Authenticated(string? token) => Authenticate(token) is not null;

    // A new HTTP session for the token's turn, or null when the token is not live or the turn already holds its limit.
    internal (string Id, McpPeer Peer)? OpenHttpSession(string? token)
    {
        if (Authenticate(token) is not { } session) return null;
        lock (session.Http)
        {
            if (session.Http.Count >= MaxHttpSessionsPerTurn)
            {
                Audit(session.Binding, "session", "mcp.session-limit");
                return null;
            }
            string id = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            var peer = new McpPeer(session.Gateway);
            session.Http.Add(id, peer);
            return (id, peer);
        }
    }

    // Drops a session: one whose initialize failed, so a refused handshake holds no slot, or one the client ends with an
    // HTTP DELETE. Only the token's own session can be dropped.
    internal bool DropHttpSession(string? token, string id)
    {
        if (Authenticate(token) is not { } session) return false;
        lock (session.Http) return session.Http.Remove(id);
    }

    // An HTTP binding event for the token's turn (codes only, never the token, session id or body).
    internal void AuditHttp(string? token, string code)
    {
        if (Authenticate(token) is { } session) Audit(session.Binding, "session", code);
    }

    // The peer of one of this token's own sessions; another turn's session id, or any id after close, is null.
    internal McpPeer? HttpSession(string? token, string? id)
    {
        if (id is null || Authenticate(token) is not { } session) return null;
        lock (session.Http) return session.Http.GetValueOrDefault(id);
    }

    /// <summary>A direct call on behalf of the turn's own agent. The tool name and argument are the only caller input.</summary>
    public async Task<ToolResult> CallAsync(string? token, string tool, string value, CancellationToken cancellation)
    {
        if (Authenticate(token) is not { } session) return new(ToolStatus.Denied, null, "session.denied");
        if (tool is null || !ReadGateway.Parameters.TryGetValue(tool, out var parameter) || value is null)
        {
            Audit(session.Binding, "unregistered", "read.denied");
            return new(ToolStatus.Denied, null, "read.denied");
        }
        return await session.Gateway.ExecuteAsync(session.Binding.Caller, session.Gateway.Bind(tool, parameter, value), cancellation);
    }

    // Underneath the gateway: the durable receipt decides whether the reader may run at all.
    async Task<string?> Durable(TurnBinding binding, ToolRequest request, CancellationToken cancellation)
    {
        string digest = request.ComputeDigest();
        var (prior, budgetSpent) = store.Claim(binding, request, digest, clock.GetUtcNow());
        if (budgetSpent) throw new ReadBudgetException();
        if (prior is not null)
        {
            if (!string.Equals(prior.Digest, digest, StringComparison.Ordinal)) throw new ReadReceiptConflictException();
            if (prior.State == ReceiptState.Claimed) throw new ReadOutcomeUnknownException();
            return prior.Ending switch {
                ReadEnding.Content => prior.Content,
                ReadEnding.Unavailable => null,
                ReadEnding.TimedOut => throw new OperationCanceledException(),
                _ => throw new InvalidOperationException("The stored read failed.") };
        }
        try
        {
            var content = await reader(binding, request, cancellation);
            // A reader that ignores the gateway's deadline cannot replace the timeout the caller already received.
            cancellation.ThrowIfCancellationRequested();
            store.Complete(binding.TurnId, request.IdempotencyKey, content is null ? ReadEnding.Unavailable : ReadEnding.Content, content, clock.GetUtcNow());
            return content;
        }
        catch (OperationCanceledException)
        {
            store.Complete(binding.TurnId, request.IdempotencyKey, ReadEnding.TimedOut, null, clock.GetUtcNow());
            throw;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            store.Complete(binding.TurnId, request.IdempotencyKey, ReadEnding.Failed, null, clock.GetUtcNow());
            throw;
        }
    }
}
