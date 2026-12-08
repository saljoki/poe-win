using System.Net.Sockets;
using Poe.Contracts;
using Poe.Runtime.Linux;

namespace Poe.Host.Linux;

// The host's only route to execution: one connection per turn to the root launcher's socket.
// Cancelling the turn closes the connection, which makes the launcher kill the turn's unit.
internal sealed class LauncherClient(string socketPath = LauncherProtocol.SocketPath) : ITurnLauncher
{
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
        bool sent = false;
        try
        {
            await TurnFrame.WriteAsync(stream, request, cancellation);
            sent = true;
            var result = await TurnFrame.ReadAsync<TurnResult>(stream, cancellation);
            if (await stream.ReadAsync(new byte[1], cancellation) != 0) throw new ContractException(ErrorCode.InvalidInput);
            result.Validate();
            return result;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
        catch (Exception e) when (e is IOException or SocketException or ContractException or System.Text.Json.JsonException)
        {
            // Once the request has left, the worker may have run: report Unknown so the room pauses.
            return sent ? Stop(TurnStatus.Unknown, "runtime.launcher_lost") : Stop(TurnStatus.Denied, "runtime.launcher_unavailable");
        }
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
