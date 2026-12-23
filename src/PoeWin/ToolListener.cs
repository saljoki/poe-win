using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Poe.Tools.Host;

namespace PoeWin;

internal sealed record ToolListenerLimits(int Connections = 32, int RequestsPerTurn = 600, int UnknownRequests = 30, int BodySeconds = 5)
{
    internal static readonly TimeSpan Window = TimeSpan.FromMinutes(1);
}

// The only socket room tools are served on: 127.0.0.1, a port Windows chooses, HTTP/1.1 and nothing but /mcp. It is
// separate from the Rooms API and takes no certificate, so the turn token is the whole credential. Nothing is logged:
// a request line, header or body could carry one.
internal sealed class ToolListener : IAsyncDisposable
{
    static readonly string[] SingleHeaders =
        ["Host", "Origin", "Authorization", "Content-Type", "Accept", "Mcp-Session-Id", "MCP-Protocol-Version"];
    readonly WebApplication app;
    readonly ToolHost host;
    readonly ToolListenerLimits limits;
    readonly TimeProvider clock;
    readonly RequestWindow unknown;
    readonly Dictionary<Guid, RequestWindow> turns = [];
    McpHttpEndpoint? endpoint;

    internal string Url => endpoint!.Url;

    ToolListener(ToolHost host, TimeProvider clock, ToolListenerLimits limits)
    {
        this.host = host;
        this.clock = clock;
        this.limits = limits;
        unknown = new(limits.UnknownRequests, clock);
        // An empty builder reads no configuration, environment or command line, and has no log provider.
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { Args = [], ContentRootPath = AppContext.BaseDirectory });
        builder.WebHost.UseKestrelCore().ConfigureKestrel(k =>
        {
            k.AddServerHeader = false;
            k.Limits.MaxRequestBodySize = McpHttpEndpoint.MaxBody;
            k.Limits.MaxConcurrentConnections = limits.Connections;
            k.Limits.MaxConcurrentUpgradedConnections = 0;
            k.Limits.MaxRequestHeadersTotalSize = 16 * 1024;
            k.Limits.MaxRequestHeaderCount = 32;
            k.Limits.MaxRequestLineSize = 1024;
            k.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(limits.BodySeconds);
            k.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(30);
            k.Listen(IPAddress.Loopback, 0, listener => listener.Protocols = HttpProtocols.Http1);
        });
        builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(2));
        // The default lifetime takes over the process's stop signals. Those belong to the host that opened this listener.
        builder.Services.AddSingleton<IHostLifetime, NoLifetime>();
        app = builder.Build();
        app.Run(ServeAsync);
    }

    internal static async Task<ToolListener> StartAsync(ToolHost host, TimeProvider clock, CancellationToken cancellation,
        ToolListenerLimits? limits = null)
    {
        var listener = new ToolListener(host, clock, limits ?? new());
        try
        {
            await listener.app.StartAsync(cancellation);
            var address = new Uri(listener.app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
            if (address.Scheme != "http" || address.Host != "127.0.0.1") throw new InvalidOperationException("The tool listener is not on loopback.");
            Volatile.Write(ref listener.endpoint, new McpHttpEndpoint(host, address.Port));
            return listener;
        }
        catch { await listener.DisposeAsync(); throw; }
    }

    async Task ServeAsync(HttpContext context)
    {
        try
        {
            if (Volatile.Read(ref endpoint) is not { } mounted) { context.Response.StatusCode = 503; return; }
            // The path as sent. Decoding, a query or an absolute target would let another spelling reach the endpoint.
            if (context.Features.Get<IHttpRequestFeature>()?.RawTarget != "/mcp") { context.Response.StatusCode = 404; return; }
            var headers = context.Request.Headers;
            if (SingleHeaders.Any(name => headers[name].Count > 1)) { context.Response.StatusCode = 400; return; }
            string? authorization = Single("Authorization");
            // A caller without a live token has its own allowance, so it cannot use up a turn's.
            if (!Allowance(authorization).Take()) { context.Response.StatusCode = 429; return; }
            var body = await ReadAsync(context);
            var reply = await mounted.HandleAsync(new(context.Request.Method, Single("Host"), Single("Origin"), authorization,
                Single("Content-Type"), Single("Accept"), Single("MCP-Protocol-Version"), Single("Mcp-Session-Id"), body), context.RequestAborted);
            context.Response.StatusCode = reply.Status;
            if (reply.SessionId is not null) context.Response.Headers["Mcp-Session-Id"] = reply.SessionId;
            if (reply.Allow is not null) context.Response.Headers.Allow = reply.Allow;
            if (reply.ContentType is null) return;
            context.Response.ContentType = reply.ContentType;
            context.Response.ContentLength = reply.Body.Length;
            await context.Response.Body.WriteAsync(reply.Body, context.RequestAborted);

            string? Single(string name) => headers[name] is { Count: 1 } value ? value[0] : null;
        }
        catch (Microsoft.AspNetCore.Http.BadHttpRequestException error) when (!context.Response.HasStarted) { context.Response.StatusCode = error.StatusCode; }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { }
        catch (OperationCanceledException) when (!context.Response.HasStarted) { context.Response.StatusCode = 408; }
        catch (Exception error) when (error is not OutOfMemoryException && !context.Response.HasStarted) { context.Response.StatusCode = 500; }
    }

    // Kestrel applies the same cap, with or without a Content-Length. This one also stops a sender that trickles bytes.
    async Task<ReadOnlyMemory<byte>> ReadAsync(HttpContext context)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        deadline.CancelAfter(TimeSpan.FromSeconds(limits.BodySeconds));
        var buffer = new byte[McpHttpEndpoint.MaxBody + 1];
        int length = 0;
        while (length < buffer.Length)
        {
            int read = await context.Request.Body.ReadAsync(buffer.AsMemory(length), deadline.Token);
            if (read == 0) break;
            length += read;
        }
        return buffer.AsMemory(0, length);
    }

    RequestWindow Allowance(string? authorization)
    {
        if (authorization is null || !authorization.StartsWith("Bearer ", StringComparison.Ordinal) ||
            host.LiveTurn(authorization[7..]) is not { } turn) return unknown;
        lock (turns)
        {
            if (turns.TryGetValue(turn, out var window)) return window;
            foreach (var idle in turns.Where(t => t.Value.Idle).Select(t => t.Key).ToArray()) turns.Remove(idle);
            return turns[turn] = new(limits.RequestsPerTurn, clock);
        }
    }

    public async ValueTask DisposeAsync()
    {
        try { await app.StopAsync(); }
        finally { await app.DisposeAsync(); }
    }

    sealed class NoLifetime : IHostLifetime
    {
        public Task WaitForStartAsync(CancellationToken cancellation) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellation) => Task.CompletedTask;
    }

    sealed class RequestWindow(int limit, TimeProvider clock)
    {
        readonly Lock gate = new();
        long start = clock.GetTimestamp();
        int count;

        internal bool Idle { get { lock (gate) return clock.GetElapsedTime(start) >= ToolListenerLimits.Window; } }

        internal bool Take()
        {
            lock (gate)
            {
                if (clock.GetElapsedTime(start) >= ToolListenerLimits.Window) { start = clock.GetTimestamp(); count = 0; }
                if (count >= limit) return false;
                count++;
                return true;
            }
        }
    }
}
