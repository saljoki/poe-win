using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Poe.Contracts;

namespace Poe.Collaboration.Web;

/// <summary>
/// Loopback-only authenticated HTTP endpoints for the C24 unified workspace overview and authorized decisions.
/// Enforces the same fail-closed origin, loopback peer, operator authentication, CSRF header, strict CSP,
/// and streaming size limits as v1 <see cref="RoomsEndpoints"/>. No public listener is created or permitted.
/// </summary>
public static class WorkspaceEndpoints
{
    public const string WorkspacePath = RoomApi.Prefix + "/workspace";

    static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static void MapWorkspace(
        this IEndpointRouteBuilder endpoints,
        Uri origin,
        IWorkspaceProvider provider,
        Func<HttpContext, ValueTask<Caller?>> authenticate)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(authenticate);
        ValidateLoopbackOrigin(origin);

        var group = endpoints.MapGroup("");
        group.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            var request = http.Request;
            ApplySecurityHeaders(http);
            try
            {
                if (http.Connection.RemoteIpAddress is not { } peer || !IPAddress.IsLoopback(peer) ||
                    !string.Equals(request.Host.Value, origin.Authority, StringComparison.OrdinalIgnoreCase) ||
                    request.Scheme != origin.Scheme)
                    throw new ContractException(ErrorCode.Denied);

                if (await authenticate(http) is not { } caller || caller.ActorId == Guid.Empty || caller.ActorId == Message.SystemSenderId)
                    throw new ContractException(ErrorCode.Unauthorized);

                if (HttpMethods.IsPost(request.Method) && (request.Headers.Origin.Count != 1 ||
                    request.Headers.Origin[0] != origin.GetLeftPart(UriPartial.Authority) ||
                    request.Headers["X-Poe-Operator"].Count != 1 || request.Headers["X-Poe-Operator"][0] != "1"))
                    throw new ContractException(ErrorCode.Denied);

                http.Items[typeof(Caller)] = caller;
                return await next(context);
            }
            catch (ContractException error) { return Error(error.Code); }
            catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested) { throw; }
            catch (Exception) { return Error(ErrorCode.Unavailable); }
        });

        group.MapGet(WorkspacePath, async (HttpContext h) =>
        {
            var overview = await provider.GetOverviewAsync(Actor(h), h.RequestAborted);
            return Envelope(overview);
        });

        group.MapPost(WorkspacePath + "/decisions/{id}", async (HttpContext h, string id) =>
        {
            var decisionId = ParseId(id);
            var payload = await ReadDecisionAsync(h);
            var result = await provider.DecideAsync(Actor(h), decisionId, payload, h.RequestAborted);
            return Envelope(result);
        });
    }

    public static void ValidateLoopbackOrigin(Uri origin)
    {
        if (!origin.IsAbsoluteUri || origin.Scheme is not ("http" or "https") ||
            !IPAddress.TryParse(origin.DnsSafeHost, out var host) || !IPAddress.IsLoopback(host) ||
            origin.AbsolutePath != "/" || origin.UserInfo.Length + origin.Fragment.Length + origin.Query.Length != 0)
            throw new ArgumentException("Workspace requires a numeric loopback origin.", nameof(origin));
    }

    internal static void ApplySecurityHeaders(HttpContext http)
    {
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers["Referrer-Policy"] = "no-referrer";
        http.Response.Headers["X-Frame-Options"] = "DENY";
        http.Response.Headers.XContentTypeOptions = "nosniff";
        http.Response.Headers.ContentSecurityPolicy =
            "default-src 'none'; script-src 'self'; style-src 'self'; connect-src 'self'; base-uri 'none'; frame-ancestors 'none'; form-action 'self'";
    }

    static Caller Actor(HttpContext h) => (Caller)h.Items[typeof(Caller)]!;

    static Guid ParseId(string value) =>
        Guid.TryParseExact(value, "D", out var id) && id != Guid.Empty
            ? id
            : throw new ContractException(ErrorCode.InvalidInput);

    static IResult Error(ErrorCode code)
    {
        string camel = char.ToLowerInvariant(code.ToString()[0]) + code.ToString()[1..];
        return Envelope(new WorkspaceError(camel, code.ToString()), RoomApi.HttpStatus(code));
    }

    static IResult Envelope<T>(T data, int status = 200)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new WorkspaceEnvelope<T>(1, data), JsonOptions);
        return new RawJsonResult(bytes, status);
    }

    sealed record RawJsonResult(byte[] Bytes, int Status) : IResult
    {
        public async Task ExecuteAsync(HttpContext h)
        {
            h.Response.StatusCode = Status;
            h.Response.ContentType = "application/json; charset=utf-8";
            await h.Response.Body.WriteAsync(Bytes, h.RequestAborted);
        }
    }

    static async Task<WorkspaceDecisionRequest> ReadDecisionAsync(HttpContext h)
    {
        if (!h.Request.HasJsonContentType()) throw new ContractException(ErrorCode.InvalidInput);
        if (h.Request.ContentLength > 65536) throw new ContractException(ErrorCode.TooLarge);
        using var content = new MemoryStream();
        var buffer = new byte[4096];
        int read;
        while ((read = await h.Request.Body.ReadAsync(buffer, h.RequestAborted)) > 0)
        {
            if (content.Length + read > 65536) throw new ContractException(ErrorCode.TooLarge);
            content.Write(buffer, 0, read);
        }
        try
        {
            using var doc = JsonDocument.Parse(content.ToArray());
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("schemaVersion", out var ver) || ver.ValueKind != JsonValueKind.Number || !ver.TryGetInt32(out int sv))
                throw new ContractException(ErrorCode.InvalidInput);
            if (sv != 1) throw new ContractException(ErrorCode.UnsupportedVersion);
            if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
                throw new ContractException(ErrorCode.InvalidInput);
            if (!data.TryGetProperty("idempotencyKey", out var keyEl) || keyEl.ValueKind != JsonValueKind.String ||
                !Guid.TryParseExact(keyEl.GetString(), "D", out var idempotencyKey) || idempotencyKey == Guid.Empty)
                throw new ContractException(ErrorCode.InvalidInput);
            if (!data.TryGetProperty("action", out var actEl) || actEl.ValueKind != JsonValueKind.String)
                throw new ContractException(ErrorCode.InvalidInput);
            string action = actEl.GetString()!;
            if (action is not ("approve" or "reject"))
                throw new ContractException(ErrorCode.InvalidInput);
            return new WorkspaceDecisionRequest(idempotencyKey, action);
        }
        catch (JsonException)
        {
            throw new ContractException(ErrorCode.InvalidInput);
        }
    }
}
