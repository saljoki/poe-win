using System.Collections.Concurrent;
using System.Collections.Immutable;
using Poe.Contracts;
using Poe.Tools.Host;
using Poe.Tools.Mcp;

namespace PoeWin;

// The exact process arguments and environment of one seat turn with room tools.
internal sealed record ToolSeatLaunch(ImmutableArray<string> Arguments, ImmutableDictionary<string, string?> Environment);

// What one turn may use while it is open. The token is dead once the turn's callback returns.
internal sealed record ToolTurn(string Url, TurnToken Token)
{
    // Null with a fixed refusal code when the final launch is not exactly the seat's own launch plus the room tools.
    // The caller must not start the client then.
    internal (ToolSeatLaunch? Launch, string? Refusal) Seat(ToolClient client, IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string?> environment, IEnumerable<string> tools)
    {
        ImmutableArray<string> final;
        ImmutableDictionary<string, string?> variables;
        string[] granted = [.. tools];
        try
        {
            var mount = client switch
            {
                ToolClient.Claude => ToolMount.Claude(Url, Token, granted),
                ToolClient.Codex => ToolMount.Codex(Url, Token, granted),
                _ => throw new ArgumentException("This client has no command-line mount.", nameof(client))
            };
            final = ToolMount.Compose(client, arguments, mount);
            variables = environment.ToImmutableDictionary(StringComparer.OrdinalIgnoreCase)
                .AddRange(mount.Environment.Select(e => KeyValuePair.Create(e.Key, (string?)e.Value)));
        }
        catch (ArgumentException) { return (null, "mount.refused"); }
        return ToolMount.Check(client, arguments, environment, final, variables, Url, Token, granted) is { } refusal
            ? (null, refusal) : (new(final, variables), null);
    }
}

// One broker, receipt store and listener shared by every room of a host. Each turn brings its own grant and source, and
// both are looked up again on every read. The broker ties them to the binding that opened the turn.
internal sealed class RoomTools : IAsyncDisposable
{
    sealed record Lease(Func<ReadGrant?> Grant, Func<TurnBinding, ToolRequest, CancellationToken, Task<string?>> Read);

    readonly SqliteReceiptStore receipts;
    readonly ToolHost host;
    readonly ConcurrentDictionary<Guid, Lease> leases = new();
    ToolListener? listener;

    internal string Url => (listener ?? throw new ContractException(ErrorCode.Unavailable)).Url;

    RoomTools(SqliteReceiptStore receipts, TimeProvider clock)
    {
        this.receipts = receipts;
        host = new(receipts, binding => leases.GetValueOrDefault(binding.TurnId)?.Grant(), (binding, request, cancellation) =>
            leases.GetValueOrDefault(binding.TurnId)?.Read(binding, request, cancellation) ?? Task.FromResult<string?>(null), clock);
    }

    // The directory must already be private to the host account.
    internal static async Task<RoomTools> StartAsync(string directory, string file, TimeProvider clock, CancellationToken cancellation,
        ToolListenerLimits? limits = null)
    {
        RoomsPilot.CheckPrivate(new DirectoryInfo(directory));
        var tools = new RoomTools(SqliteReceiptStore.Open(RoomHostFiles.PreparePrivateDatabasePath(directory, file)), clock);
        try { tools.listener = await ToolListener.StartAsync(tools.host, clock, cancellation, limits); }
        catch { await tools.DisposeAsync(); throw; }
        return tools;
    }

    // Returns only after the turn is closed, on every path. Its result can be screened and published from then on: a token
    // that the client repeated in its reply no longer opens anything.
    internal async Task<T> TurnAsync<T>(TurnBinding binding, Func<ReadGrant?> grant, IRoomReadSource source, Func<ToolTurn, Task<T>> run)
    {
        string url = Url;
        if (!leases.TryAdd(binding.TurnId, new(grant, PilotTools.Reader(source)))) throw new ContractException(ErrorCode.Conflict);
        try
        {
            var token = host.OpenTurn(binding);
            try { return await run(new(url, token)); }
            finally { host.CloseTurn(binding); }
        }
        finally { leases.TryRemove(binding.TurnId, out _); }
    }

    public async ValueTask DisposeAsync()
    {
        try { if (listener is not null) await listener.DisposeAsync(); }
        finally { receipts.Dispose(); }
    }
}
