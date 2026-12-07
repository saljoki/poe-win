using System.Net;
using Poe.Contracts;

namespace Poe.Providers.Additional;

// A component for trusted host composition. There is no ambient connector, URI option or live host registration.
public sealed class EnrolledOllamaProvider : IProviderAdapter
{
    readonly AgentRegistration agent;
    readonly IOllamaAuthority? authority;
    readonly Func<TurnRequest,string> render;
    readonly Func<string,bool> screen;
    readonly TimeProvider clock;

    public EnrolledOllamaProvider(AgentRegistration agent, IOllamaAuthority? authority, Func<TurnRequest,string> render,
        Func<string,bool> containsCredential, TimeProvider? clock = null)
    {
        agent.Validate();
        this.agent = agent;
        this.authority = authority;
        this.render = render ?? throw new ArgumentNullException(nameof(render));
        this.screen = containsCredential ?? throw new ArgumentNullException(nameof(containsCredential));
        this.clock = clock ?? TimeProvider.System;
    }

    OllamaInstallation? Current()
    {
        try
        {
            var pin = authority?.Resolve(agent.AgentId);
            return pin?.Allows(agent) == true ? pin : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ContractException or InvalidOperationException)
        {
            return null;
        }
    }

    public Task<AgentRegistration> DiscoverAsync(CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var pin = Current();
        return Task.FromResult(agent with { Enabled = pin != null, PolicyStatus = pin == null ? Entitlement.Denied : Entitlement.Permitted });
    }

    public Task<ProviderHealth> HealthAsync(CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        return Task.FromResult(Current() == null ? ProviderHealth.Denied : ProviderHealth.Ready);
    }

    static TurnResult Stop(TurnStatus status, string code) => new(status, null, null, code, []);
    static TurnResult Denied() => Stop(TurnStatus.Denied, "local.authorization-refused");

    public async Task<TurnResult> InvokeAsync(TurnRequest turn, CancellationToken cancellation)
    {
        if (turn == null) throw new ContractException(ErrorCode.InvalidInput);
        turn.Validate();
        if (turn.AgentId != agent.AgentId || !turn.AllowedCapabilities.IsEmpty || turn.Mode != RoomMode.Roundtable)
            return Denied();
        if (cancellation.IsCancellationRequested) return Stop(TurnStatus.Cancelled, "turn.cancelled");
        var now = clock.GetUtcNow();
        if (turn.DeadlineUtc <= now) return Stop(TurnStatus.TimedOut, "turn.timed-out");
        try
        {
            var pin = Current();
            if (pin == null) return Denied();
            var requestDigest = OllamaPermit.Digest(turn);
            using var lease = authority!.TryReserve(pin.EnrollmentId, pin.Revision, turn.TurnId, requestDigest);
            if (lease == null) return Denied();
            var permit = lease.Permit;
            if (permit == null || permit.EnrollmentId != pin.EnrollmentId || permit.Revision != pin.Revision ||
                permit.RoomId != turn.RoomId || permit.TurnId != turn.TurnId || permit.AgentId != agent.AgentId ||
                permit.ProviderId != agent.ProviderId || permit.Classification != Classification.NonSensitive ||
                permit.OutputTokens is < 1 or > LocalProvider.MaxOutputTokens || permit.ExpiresUtc.Offset != TimeSpan.Zero ||
                permit.RequestSha256 != requestDigest) return Denied();

            var end = new[] { turn.DeadlineUtc, permit.ExpiresUtc, now.AddSeconds(RoomLimits.Pilot.TurnTimeoutSeconds) }.Min();
            var remaining = end - clock.GetUtcNow();
            if (remaining <= TimeSpan.Zero) return Stop(TurnStatus.TimedOut, "turn.timed-out");
            using var deadline = new CancellationTokenSource(remaining, clock);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation, deadline.Token, lease.Revoked);
            bool Authorized()
            {
                // Compare the entire pin, including a changed license or listener on the same revision.
                var latest = Current();
                return !stop.IsCancellationRequested && clock.GetUtcNow() < end && latest != null &&
                    latest with { Agent = pin.Agent } == pin;
            }
            if (!Authorized()) return Denied();
            try
            {
                var opening = lease.OpenAsync(stop.Token);
                OllamaConnection connection;
                try { connection = await opening.WaitAsync(stop.Token); }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    _ = DisposeLateAsync(opening);
                    throw;
                }
                using (connection)
                {
                    if (connection == null || !connection.Matches(pin) || !Authorized()) return Denied();
                    using var transport = SingleConnection(connection.Stream);
                    var chat = new OllamaChat(transport, agent.ModelId, pin.ModelSha256, pin.ContextTokens,
                        pin.TemplateReserve, render, screen, Authorized, clock);
                    var result = await chat.InvokeAsync(turn, permit.OutputTokens, stop.Token);
                    if (stop.IsCancellationRequested) stop.Token.ThrowIfCancellationRequested();
                    if (clock.GetUtcNow() >= end) return Stop(TurnStatus.TimedOut, "turn.timed-out");
                    return Authorized() ? result : Denied();
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                if (cancellation.IsCancellationRequested) return Stop(TurnStatus.Cancelled, "turn.cancelled");
                return lease.Revoked.IsCancellationRequested ? Denied() : Stop(TurnStatus.TimedOut, "turn.timed-out");
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or HttpRequestException or ContractException or InvalidOperationException)
        {
            return Denied();
        }
    }

    static SocketsHttpHandler SingleConnection(Stream stream)
    {
        int handedOut = 0;
        return new SocketsHttpHandler
        {
            UseProxy = false, UseCookies = false, AllowAutoRedirect = false, Credentials = null, ActivityHeadersPropagator = null,
            AutomaticDecompression = DecompressionMethods.None, MaxResponseHeadersLength = 16, MaxConnectionsPerServer = 1,
            ConnectCallback = (context, cancellation) =>
            {
                cancellation.ThrowIfCancellationRequested();
                if (context.DnsEndPoint.Host != "127.0.0.1" || context.DnsEndPoint.Port != 11434 ||
                    Interlocked.Exchange(ref handedOut, 1) != 0) throw new IOException("Private Ollama connection unavailable");
                return ValueTask.FromResult(stream);
            }
        };
    }

    static async Task DisposeLateAsync(Task<OllamaConnection> opening)
    {
        try { (await opening).Dispose(); }
        catch (Exception e) when (e is not OutOfMemoryException) { }
    }
}
