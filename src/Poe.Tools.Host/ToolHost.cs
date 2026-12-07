using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Security.Cryptography;
using Poe.Contracts;
using Poe.Tools.Mcp;

namespace Poe.Tools.Host;

// The credential a provider receives for exactly one turn: an unguessable token for the turn's MCP endpoint. The host
// keeps only its SHA-256, so neither a log nor the session table holds a usable token.
public sealed record TurnToken(string Value);

/// <summary>
/// C16 shared tool broker. The authenticated host opens a session per turn with an immutable TurnBinding; the provider's
/// MCP client presents only the turn token. Everything about who is calling comes from the session, never from MCP.
/// Reads go through ReadGateway (canonical keys, budgets, bounding, revocation withholding) and, underneath it, through
/// durable receipts: a read is claimed before it runs and completed after, so a restart replays a completed read without
/// running it again and reports an unfinished one as Unknown. Not routed: C27 mounts it behind a feature gate.
/// </summary>
public sealed class ToolHost
{
    sealed record Session(TurnBinding Binding, ReadGateway Gateway, McpPeer Peer);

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
        var gateway = new ReadGateway(binding, () => grants(binding), Durable,
            audit => store.Audit(audit.ActorId, audit.RoomId, binding.TurnId, audit.ToolId, audit.Code, clock.GetUtcNow()), clock);
        string token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        string hash = Hash(token);
        if (!turns.TryAdd(binding.TurnId, hash)) throw new ContractException(ErrorCode.Conflict);
        sessions[hash] = new(binding, gateway, new McpPeer(gateway));
        Audit(binding, "session", "session.opened");
        return new(token);
    }

    /// <summary>Ends the turn: the token stops working at once. Receipts stay, so a reopened turn cannot rerun a read.</summary>
    public void CloseTurn(TurnBinding binding)
    {
        if (turns.TryRemove(binding.TurnId, out var hash) && sessions.TryRemove(hash, out var session))
            Audit(session.Binding, "session", "session.closed");
    }

    Session? Authenticate(string? token)
    {
        if (token is { Length: > 0 and <= 128 } && sessions.TryGetValue(Hash(token), out var session)) return session;
        Audit(null, "session", "session.denied");
        return null;
    }

    /// <summary>The MCP endpoint for a turn, or null for any token that is not a live session.</summary>
    public McpPeer? Peer(string? token) => Authenticate(token)?.Peer;

    public string[] ListTools(string? token) => Authenticate(token)?.Gateway.List() ?? [];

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
        if (store.Claim(binding, request, digest, clock.GetUtcNow()) is { } prior)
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
