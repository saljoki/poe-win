using System.Net.Sockets;
using Poe.Contracts;
using Poe.Runtime.Linux;

namespace Poe.Host.Linux;

// The host's only route to execution: one connection per turn to the root launcher's socket.
// Once a request has been sent, cancellation never abandons it: the client half-closes, which makes the
// launcher cancel the turn and kill its unit, then waits a bounded time for the launcher's settled outcome.
// Unknown (for example runtime.cleanup_unverified) is returned as is; no outcome at all is Unknown too.
internal sealed class LauncherClient(string socketPath = LauncherProtocol.SocketPath, TimeSpan? settleBound = null,
    Func<Stream, TurnRequest, CancellationToken, Task>? writeRequest = null) : ITurnLauncher
{
    readonly TimeSpan settle = settleBound ?? LauncherProtocol.CancelSettleBound;
    // Test seam only: production always writes the frame with TurnFrame.WriteAsync.
    readonly Func<Stream, TurnRequest, CancellationToken, Task> write = writeRequest ?? TurnFrame.WriteAsync;

    public async Task<TurnResult> LaunchAsync(AgentRegistration registration, TurnRequest request, CancellationToken cancellation)
    {
        if (registration is null || request is null) throw new ContractException(ErrorCode.InvalidInput);
        registration.Validate(); request.Validate();
        if (!Same(registration, LauncherProtocol.Registration))
            return Stop(TurnStatus.Denied, "runtime.denied");
        cancellation.ThrowIfCancellationRequested();
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try { await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), cancellation); }
        catch (SocketException) { return Stop(TurnStatus.Denied, "runtime.launcher_unavailable"); }
        await using var stream = new NetworkStream(socket, ownsSocket: false);
        // The write is bounded but not tied to cancellation. A write that fails may still have delivered the
        // whole frame, so the launcher may have dispatched it: that is Unknown, never a denial.
        try
        {
            using var bound = new CancellationTokenSource(LauncherProtocol.RequestReadTimeout);
            await write(stream, request, bound.Token);
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException)
        { return Stop(TurnStatus.Unknown, "runtime.launcher_lost"); }

        var reading = ReadOutcomeAsync(stream);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (cancellation.Register(() => cancelled.TrySetResult()))
            await Task.WhenAny(reading, cancelled.Task);
        if (!reading.IsCompleted)
        {
            try { socket.Shutdown(SocketShutdown.Send); }
            catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
            if (await Task.WhenAny(reading, Task.Delay(settle)) != reading)
            {
                socket.Dispose();
                _ = reading.ContinueWith(t => t.Exception, TaskScheduler.Default);
                return Stop(TurnStatus.Unknown, "runtime.cleanup_unverified");
            }
        }
        try { return await reading; }
        catch (Exception e) when (e is IOException or SocketException or ContractException or System.Text.Json.JsonException or ObjectDisposedException)
        {
            // The request left, so the worker may have run. Without the launcher's outcome the turn is Unknown.
            return Stop(TurnStatus.Unknown, cancellation.IsCancellationRequested ? "runtime.cleanup_unverified" : "runtime.launcher_lost");
        }
    }

    static async Task<TurnResult> ReadOutcomeAsync(Stream stream)
    {
        var result = await TurnFrame.ReadAsync<TurnResult>(stream, CancellationToken.None);
        if (await stream.ReadAsync(new byte[1], CancellationToken.None) != 0) throw new ContractException(ErrorCode.InvalidInput);
        result.Validate();
        return result;
    }

    static bool Same(AgentRegistration a, AgentRegistration b) =>
        a.AgentId == b.AgentId && a.ProviderId == b.ProviderId && a.ModelId == b.ModelId && a.ExecutionProfile == b.ExecutionProfile &&
        a.Enabled == b.Enabled && a.PolicyStatus == b.PolicyStatus && a.Capabilities.SequenceEqual(b.Capabilities);

    static TurnResult Stop(TurnStatus status, string code) => new(status, null, null, code, []);
}

// The single enrolled Linux participant. Its registration is fixed and its launcher is the root launcher.
internal sealed class LinuxFixtureAdapter(ITurnLauncher launcher) : IProviderAdapter
{
    public Task<AgentRegistration> DiscoverAsync(CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        return Task.FromResult(LauncherProtocol.Registration);
    }

    public Task<ProviderHealth> HealthAsync(CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        return Task.FromResult(ProviderHealth.Ready);
    }

    public Task<TurnResult> InvokeAsync(TurnRequest request, CancellationToken cancellation)
    {
        if (request is null) throw new ContractException(ErrorCode.InvalidInput);
        if (request.AgentId != LauncherProtocol.Registration.AgentId) throw new ContractException(ErrorCode.Denied);
        return launcher.LaunchAsync(LauncherProtocol.Registration, request, cancellation);
    }
}
