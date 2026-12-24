using System.Collections.Concurrent;
using System.Collections.Immutable;
using Poe.Contracts;
using Poe.Runtime.Windows.Collaboration;
using Poe.Tools.Host;
using Poe.Tools.Mcp;

namespace PoeWin;

// What one turn may use while it is open. The token is dead once the turn's callback returns.
internal sealed record ToolTurn(string Url, TurnToken Token);

// What a seat's turn may read: the turn's own binding, a grant that is looked up again on every read, and the source. The
// grant names the tools, so the client is never given one that the broker would refuse.
internal sealed record SeatToolGrant(TurnBinding Binding, Func<ReadGrant?> Current, IRoomReadSource Source);

// One broker, receipt store and listener shared by every room of a host. Each turn brings its own grant and source, and
// both are looked up again on every read. The broker ties them to the binding that opened the turn.
internal sealed class RoomTools : IAsyncDisposable
{
    sealed record Lease(TurnBinding Binding, Func<ReadGrant?> Grant, Func<TurnBinding, ToolRequest, CancellationToken, Task<string?>> Read);

    readonly SqliteReceiptStore receipts;
    readonly ToolHost host;
    readonly TimeProvider clock;
    readonly ConcurrentDictionary<Guid, Lease> leases = new();
    ToolListener? listener;

    internal string Url => (listener ?? throw new ContractException(ErrorCode.Unavailable)).Url;

    RoomTools(SqliteReceiptStore receipts, TimeProvider clock)
    {
        this.receipts = receipts;
        this.clock = clock;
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
        if (!leases.TryAdd(binding.TurnId, new(binding, grant, PilotTools.Reader(source)))) throw new ContractException(ErrorCode.Conflict);
        try
        {
            var token = host.OpenTurn(binding);
            try { return await run(new(url, token)); }
            finally { host.CloseTurn(binding); }
        }
        finally { leases.TryRemove(binding.TurnId, out _); }
    }

    // For a seat's launcher. Null from grant, or a binding that is not this turn's, gives the turn no tools. A seat can take
    // seconds to stop, so its reads end when the turn is cancelled or out of time, not when the seat has gone.
    internal SeatToolTurn ForSeats(Func<TurnRequest, SeatToolGrant?> grant) => async (turn, run, cancellation) =>
    {
        cancellation.ThrowIfCancellationRequested();
        if (grant(turn) is not { } allowed || allowed.Binding.TurnId != turn.TurnId || allowed.Binding.RoomId != turn.RoomId || allowed.Binding.AgentId != turn.AgentId)
            throw new ContractException(ErrorCode.Denied);
        ReadGrant? Live() => cancellation.IsCancellationRequested || clock.GetUtcNow() >= turn.DeadlineUtc ? null : allowed.Current();
        if (Live() is not { } now || now.Binding != allowed.Binding) throw new ContractException(ErrorCode.Denied);
        await TurnAsync(allowed.Binding, Live, allowed.Source, async open =>
        {
            await run(new(open.Url, open.Token.Value, [.. now.Tools.Order(StringComparer.Ordinal)]));
            return true;
        });
    };

    // A turn that is still open is closed first, while its end can be written down.
    public async ValueTask DisposeAsync()
    {
        foreach (var lease in leases.Values) host.CloseTurn(lease.Binding);
        try { if (listener is not null) await listener.DisposeAsync(); }
        finally { receipts.Dispose(); }
    }
}
