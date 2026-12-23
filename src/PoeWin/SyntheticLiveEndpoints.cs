using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Poe.Collaboration.Web;
using Poe.Contracts;

namespace PoeWin;

internal static class SyntheticLiveEndpoints
{
    internal const string Path = WorkspaceEndpoints.WorkspacePath + "/live";
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    internal static void MapSyntheticLive(this IEndpointRouteBuilder endpoints, Uri origin, SyntheticLiveSessions live,
        Func<HttpContext, ValueTask<Caller?>> authenticate)
    {
        var group = endpoints.MapGroup(Path);
        group.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            var request = http.Request;
            http.Response.Headers.CacheControl = "no-store";
            http.Response.Headers.XContentTypeOptions = "nosniff";
            http.Response.Headers["Referrer-Policy"] = "no-referrer";
            http.Response.Headers.ContentSecurityPolicy = "default-src 'none'; frame-ancestors 'none'; form-action 'none'";
            try
            {
                if (http.Connection.RemoteIpAddress is not { } peer || !IPAddress.IsLoopback(peer) ||
                    !string.Equals(request.Host.Value, origin.Authority, StringComparison.OrdinalIgnoreCase) ||
                    request.Scheme != origin.Scheme)
                    throw new ContractException(ErrorCode.Denied);
                if (await authenticate(http) is not { } caller) throw new ContractException(ErrorCode.Unauthorized);
                if (HttpMethods.IsPost(request.Method) && (request.Headers.Origin.Count != 1 ||
                    request.Headers.Origin[0] != origin.GetLeftPart(UriPartial.Authority) ||
                    request.Headers["X-Poe-Operator"].Count != 1 || request.Headers["X-Poe-Operator"][0] != "1"))
                    throw new ContractException(ErrorCode.Denied);
                if (request.QueryString.HasValue || request.ContentLength > 0 || request.Headers.ContainsKey("Transfer-Encoding"))
                    throw new ContractException(ErrorCode.InvalidInput);
                http.Items[typeof(Caller)] = caller;
                return await next(context);
            }
            catch (ContractException error)
            {
                int status = error.Code == ErrorCode.StaleRevision ? 409 : RoomApi.HttpStatus(error.Code);
                return Results.Json(new { code = error.Code.ToString() }, statusCode: status);
            }
            catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested) { throw; }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                return Results.Json(new { code = nameof(ErrorCode.Unavailable) }, statusCode: 503);
            }
        });

        group.MapGet("", (HttpContext h) => Reply(live.Overview(Actor(h))));
        group.MapPost("/confirm/{digest}", (HttpContext h, string digest) => Reply(live.Confirm(Actor(h), digest)));
        group.MapPost("/launch/{approvalId}", async (HttpContext h, string approvalId) =>
            Reply(await live.LaunchAsync(Actor(h), ParseId(approvalId), h.RequestAborted)));
        group.MapPost("/{id}/probe", async (HttpContext h, string id) =>
            Reply(await live.ProbeAsync(Actor(h), ParseId(id), h.RequestAborted)));
        group.MapPost("/{id}/reconnect/{revision}", async (HttpContext h, string id, string revision) =>
            Reply(await live.ReconnectAsync(Actor(h), ParseId(id), ParseRevision(revision), h.RequestAborted)));
        group.MapPost("/{id}/stop/{revision}", async (HttpContext h, string id, string revision) =>
            Reply(await live.StopAsync(Actor(h), ParseId(id), ParseRevision(revision), h.RequestAborted)));
    }

    static IResult Reply<T>(T data) => Results.Json(new WorkspaceEnvelope<T>(1, data), Json);

    static Caller Actor(HttpContext context) => (Caller)context.Items[typeof(Caller)]!;

    static Guid ParseId(string value) => Guid.TryParseExact(value, "D", out var id) && id != Guid.Empty
        ? id : throw new ContractException(ErrorCode.InvalidInput);

    static long ParseRevision(string value) => long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var version) &&
        version is > 0 and <= Wire.MaxExactInteger ? version : throw new ContractException(ErrorCode.InvalidInput);
}
