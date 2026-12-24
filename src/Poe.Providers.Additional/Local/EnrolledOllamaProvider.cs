using System.Net;
using Poe.Contracts;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Poe.Providers.Additional.Tests")]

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
        catch (Exception e) when (e is not OutOfMemoryException)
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
        OllamaChat? chat = null;
        TurnResult Withhold() => chat?.MayHaveSubmitted == true ? Stop(TurnStatus.Unknown, "turn.unknown-no-retry") : Denied();
        try
        {
            var pin = Current();
            if (pin == null) return Denied();
            var requestDigest = OllamaPermit.Digest(turn);
            var permit = authority!.Inspect(pin.EnrollmentId, pin.Revision, turn.TurnId, requestDigest);
            if (permit == null || permit.EnrollmentId != pin.EnrollmentId || permit.Revision != pin.Revision ||
                permit.RoomId != turn.RoomId || permit.TurnId != turn.TurnId || permit.AgentId != agent.AgentId ||
                permit.ProviderId != agent.ProviderId || permit.Classification != Classification.NonSensitive ||
                permit.OutputTokens is < 1 or > LocalProvider.MaxOutputTokens || permit.ExpiresUtc.Offset != TimeSpan.Zero ||
                permit.RequestSha256 != requestDigest) return Denied();

            var end = new[] { turn.DeadlineUtc, permit.ExpiresUtc, now.AddSeconds(RoomLimits.Pilot.TurnTimeoutSeconds) }.Min();
            var remaining = end - clock.GetUtcNow();
            if (remaining <= TimeSpan.Zero) return Stop(TurnStatus.TimedOut, "turn.timed-out");
            var refusal = OllamaChat.Prepare(turn, pin.ContextTokens, pin.TemplateReserve, permit.OutputTokens,
                render, screen, out var prompt);
            if (refusal != null) return refusal;
            if (cancellation.IsCancellationRequested) return Stop(TurnStatus.Cancelled, "turn.cancelled");
            if (clock.GetUtcNow() >= end) return Stop(TurnStatus.TimedOut, "turn.timed-out");
            using var lease = authority.TryReserve(pin.EnrollmentId, pin.Revision, turn.TurnId, requestDigest);
            // DateTimeOffset record equality compares the instant, even if the reserved value is no longer UTC.
            if (lease?.Permit is not {} reserved || reserved != permit || reserved.ExpiresUtc.Offset != TimeSpan.Zero)
                return Denied();
            remaining = end - clock.GetUtcNow();
            if (remaining <= TimeSpan.Zero) return Stop(TurnStatus.TimedOut, "turn.timed-out");
            using var deadline = new CancellationTokenSource(remaining, clock);
            var revoked = lease.Revoked;
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation, deadline.Token, revoked);
            TurnResult? Refusal()
            {
                // Resolve before checking signals: the host may revoke the claim or advance time during the lookup.
                var latest = Current();
                if (cancellation.IsCancellationRequested) return Stop(TurnStatus.Cancelled, "turn.cancelled");
                if (deadline.IsCancellationRequested || clock.GetUtcNow() >= end) return Stop(TurnStatus.TimedOut, "turn.timed-out");
                if (revoked.IsCancellationRequested || latest == null || latest with { Agent = pin.Agent } != pin)
                    return Withhold();
                return null;
            }
            if (Refusal() is {} beforeOpen) return beforeOpen;
            var opening = lease.OpenAsync(stop.Token);
            OllamaConnection connection;
            try { connection = await opening.WaitAsync(stop.Token); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                _ = DisposeLateAsync(opening);
                return Refusal() ?? Withhold();
            }
            using (connection)
            {
                if (connection == null || !connection.Matches(pin)) return Denied();
                if (Refusal() is {} afterOpen) return afterOpen;
                using var transport = SingleConnection(connection.Stream);
                chat = new OllamaChat(transport, agent.ModelId, pin.ModelSha256, pin.ContextTokens,
                    screen, () => Refusal() == null, clock);
                var result = await chat.InvokeAsync(turn, permit.OutputTokens, prompt, stop.Token);
                return Refusal() is {} late ? late with { Usage = chat.WithheldUsage } : result;
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // Native broker, renderer and stream failures never expose diagnostics or release an unverified answer.
            return (cancellation.IsCancellationRequested ? Stop(TurnStatus.Cancelled, "turn.cancelled") : Withhold())
                with { Usage = chat?.WithheldUsage };
        }
    }

    internal static SocketsHttpHandler SingleConnection(Stream stream)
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
