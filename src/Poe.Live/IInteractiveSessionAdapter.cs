using Poe.Contracts;

namespace Poe.Live;

public sealed record AdapterLaunchContext(
    Guid SessionId,
    InteractiveSessionBinding Binding,
    DateTimeOffset ExpiresUtc);

public sealed record AdapterLaunchResult(
    bool Succeeded,
    string? NativeHandle,
    InteractiveEndpointKind EndpointKind,
    string Diagnostic)
{
    public override string ToString() => $"AdapterLaunchResult {{ Succeeded = {Succeeded}, EndpointKind = {EndpointKind} }}";
}

public sealed record AdapterProbeResult(
    bool Alive,
    bool Unverified,
    string Diagnostic);

public sealed record AdapterReconnectResult(
    bool Succeeded,
    string? NewNativeHandle,
    InteractiveEndpointKind EndpointKind,
    string Diagnostic)
{
    public override string ToString() => $"AdapterReconnectResult {{ Succeeded = {Succeeded}, EndpointKind = {EndpointKind} }}";
}

public sealed record AdapterStopResult(
    bool CleanupVerified,
    string Diagnostic);

/// <summary>
/// Provider-independent official interactive session transport seam.
/// Implementations must use official local stdio or authenticated loopback interfaces only;
/// browser scraping, credential sharing, and unauthenticated public listeners are refused.
/// <para>
/// Contract: <see cref="LaunchAsync"/> may throw <see cref="ContractException"/> ONLY before starting
/// any underlying process or remote session (the manager treats it as an unstarted <c>Faulted</c> launch
/// and releases reservations). Once a launch has begun, adapters must return a result or throw a non-contract
/// exception so the manager settles <c>Unknown</c> and retains reservations. <see cref="AdapterLaunchResult.EndpointKind"/>
/// and <see cref="AdapterReconnectResult.EndpointKind"/> are adapter-reported and must be enforced by each
/// real adapter's transport code.
/// </para>
/// </summary>
public interface IInteractiveSessionAdapter
{
    InteractiveProtocolKind Protocol { get; }
    bool IsRealProvider { get; }
    bool SupportsOfficialInteractiveSession { get; }

    /// <summary>Launch must complete after cancellation. Report any handle created so the host can stop it.</summary>
    Task<AdapterLaunchResult> LaunchAsync(AdapterLaunchContext context, CancellationToken cancellation);
    Task<AdapterProbeResult> ProbeAsync(Guid sessionId, string nativeHandle, CancellationToken cancellation);
    Task<AdapterReconnectResult> ReconnectAsync(Guid sessionId, string nativeHandle, InteractiveSessionBinding binding, CancellationToken cancellation);
    Task<AdapterStopResult> StopAsync(Guid sessionId, string nativeHandle, string reason, CancellationToken cancellation);
}

/// <summary>
/// Deterministic offline synthetic adapter for testing launch, probe, reconnect, stop,
/// cancellation, blocked cleanup, and fault injection with zero external network or model calls.
/// </summary>
public sealed class SyntheticInteractiveAdapter : IInteractiveSessionAdapter
{
    readonly Lock gate = new();
    readonly Dictionary<string, (Guid SessionId, InteractiveSessionBinding Binding, bool Alive)> handles = [];
    int launchCalls;
    int reconnectCalls;
    int stopCalls;
    int probeCalls;

    public InteractiveProtocolKind Protocol { get; }
    public bool IsRealProvider { get; }
    public bool SupportsOfficialInteractiveSession { get; }

    public InteractiveEndpointKind EndpointKindToReturn { get; set; } = InteractiveEndpointKind.LoopbackAuthenticated;
    public Func<AdapterLaunchContext, CancellationToken, Task<AdapterLaunchResult>>? OnLaunch { get; set; }
    public Func<Guid, string, CancellationToken, Task<AdapterProbeResult>>? OnProbe { get; set; }
    public Func<Guid, string, InteractiveSessionBinding, CancellationToken, Task<AdapterReconnectResult>>? OnReconnect { get; set; }
    public Func<Guid, string, string, CancellationToken, Task<AdapterStopResult>>? OnStop { get; set; }

    public int LaunchCalls => Volatile.Read(ref launchCalls);
    public int ReconnectCalls => Volatile.Read(ref reconnectCalls);
    public int StopCalls => Volatile.Read(ref stopCalls);
    public int ProbeCalls => Volatile.Read(ref probeCalls);

    public int AliveHandleCount
    {
        get
        {
            lock (gate) return handles.Values.Count(h => h.Alive);
        }
    }

    public SyntheticInteractiveAdapter(
        InteractiveProtocolKind protocol = InteractiveProtocolKind.SyntheticFixture,
        bool isRealProvider = false,
        bool supportsOfficialInteractiveSession = true)
    {
        if (!Enum.IsDefined(protocol)) throw new ContractException(ErrorCode.InvalidInput);
        Protocol = protocol;
        IsRealProvider = isRealProvider;
        SupportsOfficialInteractiveSession = supportsOfficialInteractiveSession;
    }

    public async Task<AdapterLaunchResult> LaunchAsync(AdapterLaunchContext context, CancellationToken cancellation)
    {
        Interlocked.Increment(ref launchCalls);
        if (OnLaunch is not null)
            return await OnLaunch(context, cancellation);

        cancellation.ThrowIfCancellationRequested();
        string handle = $"syn-handle-{Guid.NewGuid():N}";
        lock (gate)
        {
            handles[handle] = (context.SessionId, context.Binding, true);
        }
        return new AdapterLaunchResult(true, handle, EndpointKindToReturn, "synthetic.launched");
    }

    public async Task<AdapterProbeResult> ProbeAsync(Guid sessionId, string nativeHandle, CancellationToken cancellation)
    {
        Interlocked.Increment(ref probeCalls);
        if (OnProbe is not null)
            return await OnProbe(sessionId, nativeHandle, cancellation);

        cancellation.ThrowIfCancellationRequested();
        lock (gate)
        {
            return handles.TryGetValue(nativeHandle, out var entry) && entry.SessionId == sessionId && entry.Alive
                ? new AdapterProbeResult(true, false, "synthetic.alive")
                : new AdapterProbeResult(false, false, "synthetic.exited");
        }
    }

    public async Task<AdapterReconnectResult> ReconnectAsync(Guid sessionId, string nativeHandle, InteractiveSessionBinding binding, CancellationToken cancellation)
    {
        Interlocked.Increment(ref reconnectCalls);
        if (OnReconnect is not null)
            return await OnReconnect(sessionId, nativeHandle, binding, cancellation);

        cancellation.ThrowIfCancellationRequested();
        lock (gate)
        {
            if (!handles.TryGetValue(nativeHandle, out var entry) || entry.SessionId != sessionId || !entry.Alive)
                return new AdapterReconnectResult(false, null, EndpointKindToReturn, "synthetic.session_gone");
            string rotated = $"syn-handle-{Guid.NewGuid():N}";
            handles.Remove(nativeHandle);
            handles[rotated] = (sessionId, binding, true);
            return new AdapterReconnectResult(true, rotated, EndpointKindToReturn, "synthetic.reconnected");
        }
    }

    public async Task<AdapterStopResult> StopAsync(Guid sessionId, string nativeHandle, string reason, CancellationToken cancellation)
    {
        Interlocked.Increment(ref stopCalls);
        if (OnStop is not null)
            return await OnStop(sessionId, nativeHandle, reason, cancellation);

        cancellation.ThrowIfCancellationRequested();
        lock (gate)
        {
            if (handles.TryGetValue(nativeHandle, out var entry) && entry.SessionId == sessionId)
            {
                handles[nativeHandle] = (entry.SessionId, entry.Binding, false);
                return new AdapterStopResult(true, "synthetic.stopped");
            }
            return new AdapterStopResult(false, "synthetic.handle_unknown");
        }
    }
}

/// <summary>
/// Fail-closed descriptor stub for official real provider adapters (e.g. Claude Remote Control, Codex App Server)
/// whose actual transport remains disabled until provider support, terms, containment, and owner opt-in are verified.
/// </summary>
public sealed class UnenrolledOfficialAdapter : IInteractiveSessionAdapter
{
    public InteractiveProtocolKind Protocol { get; }
    public bool IsRealProvider => true;
    public bool SupportsOfficialInteractiveSession { get; }

    public UnenrolledOfficialAdapter(InteractiveProtocolKind protocol, bool supportsOfficialInteractiveSession = false)
    {
        if (protocol == InteractiveProtocolKind.SyntheticFixture || !Enum.IsDefined(protocol))
            throw new ContractException(ErrorCode.InvalidInput);
        Protocol = protocol;
        SupportsOfficialInteractiveSession = supportsOfficialInteractiveSession;
    }

    public Task<AdapterLaunchResult> LaunchAsync(AdapterLaunchContext context, CancellationToken cancellation) =>
        throw new ContractException(ErrorCode.Denied);

    public Task<AdapterProbeResult> ProbeAsync(Guid sessionId, string nativeHandle, CancellationToken cancellation) =>
        throw new ContractException(ErrorCode.Denied);

    public Task<AdapterReconnectResult> ReconnectAsync(Guid sessionId, string nativeHandle, InteractiveSessionBinding binding, CancellationToken cancellation) =>
        throw new ContractException(ErrorCode.Denied);

    public Task<AdapterStopResult> StopAsync(Guid sessionId, string nativeHandle, string reason, CancellationToken cancellation) =>
        throw new ContractException(ErrorCode.Denied);
}
