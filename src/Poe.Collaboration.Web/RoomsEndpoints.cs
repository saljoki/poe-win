using System.Globalization;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Poe.Contracts;

namespace Poe.Collaboration.Web;

public static class RoomsEndpoints
{
    // The host supplies its independently authenticated operator identity. There is no default identity.
    public static void MapRooms(this IEndpointRouteBuilder endpoints, Uri origin, IRoomService service,
        Func<HttpContext, ValueTask<Caller?>> authenticate, bool memory=false)
    {
        ArgumentNullException.ThrowIfNull(service);
        ArgumentNullException.ThrowIfNull(authenticate);
        if (!origin.IsAbsoluteUri || origin.Scheme is not ("http" or "https") ||
            !IPAddress.TryParse(origin.DnsSafeHost,out var host) || !IPAddress.IsLoopback(host) ||
            origin.AbsolutePath != "/" || origin.UserInfo.Length+origin.Fragment.Length+origin.Query.Length != 0)
            throw new ArgumentException("Rooms requires a numeric loopback origin.",nameof(origin));
        var group=endpoints.MapGroup("");
        group.AddEndpointFilter(async (context,next) =>
        {
            var http=context.HttpContext;
            var request=http.Request;
            http.Response.Headers.CacheControl="no-store";
            http.Response.Headers["Referrer-Policy"]="no-referrer";
            http.Response.Headers["X-Frame-Options"]="DENY";
            http.Response.Headers.XContentTypeOptions="nosniff";
            http.Response.Headers.ContentSecurityPolicy="default-src 'none'; script-src 'self'; style-src 'self'; connect-src 'self'; base-uri 'none'; frame-ancestors 'none'; form-action 'self'";
            try
            {
                if (http.Connection.RemoteIpAddress is not { } peer || !IPAddress.IsLoopback(peer) ||
                    !string.Equals(request.Host.Value,origin.Authority,StringComparison.OrdinalIgnoreCase) ||
                    request.Scheme!=origin.Scheme)
                    throw new ContractException(ErrorCode.Denied);
                if (await authenticate(http) is not { } caller || caller.ActorId==Guid.Empty || caller.ActorId==Message.SystemSenderId)
                    throw new ContractException(ErrorCode.Unauthorized);
                if (HttpMethods.IsPost(request.Method) && (request.Headers.Origin.Count!=1 ||
                    request.Headers.Origin[0]!=origin.GetLeftPart(UriPartial.Authority) ||
                    request.Headers["X-Poe-Operator"].Count!=1 || request.Headers["X-Poe-Operator"][0]!="1"))
                    throw new ContractException(ErrorCode.Denied);
                http.Items[typeof(Caller)]=caller;
                return await next(context);
            }
            catch (ContractException error) { return Error(error.Code); }
            catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested) { throw; }
            catch (Exception) { return Error(ErrorCode.Unavailable); }
        });
        (string Path,string File,string Mime)[] assets=[
            ("/collaboration/","index.html","text/html"),("/collaboration/rooms.js","rooms.js","text/javascript"),
            ("/collaboration/api.mjs","api.mjs","text/javascript"),("/collaboration/rooms.css","rooms.css","text/css"),
            ("/collaboration/workspace.mjs","workspace.mjs","text/javascript"),("/collaboration/surfaces.mjs","surfaces.mjs","text/javascript"),
            ("/collaboration/alpha.mjs","alpha.mjs","text/javascript"),("/collaboration/alpha-ui.mjs","alpha-ui.mjs","text/javascript"),
            ("/collaboration/design.js","design.js","text/javascript"),("/collaboration/design-side-by-side.css","design-side-by-side.css","text/css"),
            ("/collaboration/design-native.css","design-native.css","text/css"),("/collaboration/design-ledger.css","design-ledger.css","text/css")];
        // Only a host that mounted the memory feature asks for this. Otherwise the page is served as it stands.
        if (memory)
            assets=[..assets,("/collaboration/features/memory/memory-ui.mjs","memory-ui.mjs","text/javascript"),
                ("/collaboration/features/memory/register.mjs","register.mjs","text/javascript")];
        foreach (var (path,file,mime) in assets)
        {
            group.MapGet(path,() => memory && file=="index.html" ? Results.Text(PageWithMemory(),mime+"; charset=utf-8") : Results.Stream(Asset(file),mime+"; charset=utf-8"));
        }
        var api=group.MapGroup(RoomApi.Prefix);
        api.MapGet("/agents",(Delegate)(async (HttpContext h) => Json(await service.ListAgentsAsync(Actor(h),AfterId(h),Limit(h),h.RequestAborted))));
        api.MapGet("/rooms",(Delegate)(async (HttpContext h) => Json(await service.ListRoomsAsync(Actor(h),AfterId(h),Limit(h),h.RequestAborted))));
        api.MapGet("/rooms/{id}",async (HttpContext h,string id) => Json(await service.GetRoomAsync(Actor(h),Id(id),h.RequestAborted)));
        api.MapGet("/rooms/{id}/messages",async (HttpContext h,string id) => Json(await service.MessagesAsync(Actor(h),Id(id),After(h),Limit(h),h.RequestAborted)));
        api.MapGet("/rooms/{id}/events",async (HttpContext h,string id) => Json(await service.EventsAsync(Actor(h),Id(id),After(h),Limit(h),h.RequestAborted)));
        api.MapPost("/rooms",(Delegate)(async (HttpContext h) => Json(await service.CreateRoomAsync(Actor(h),await Read<CreateRoom>(h),h.RequestAborted),201)));
        api.MapPost("/rooms/{id}/messages",async (HttpContext h,string id) => Json(await service.PostMessageAsync(Actor(h),Id(id),await Read<PostMessage>(h),h.RequestAborted)));
        foreach (var action in Enum.GetValues<RoomAction>())
            api.MapPost("/rooms/{id}/"+action.ToString().ToLowerInvariant(),async (HttpContext h,string id) =>
                Json(await service.CommandAsync(Actor(h),Id(id),action,await Read<RoomCommand>(h),h.RequestAborted)));
    }

    static Stream Asset(string file) => typeof(RoomsEndpoints).Assembly.GetManifestResourceStream("Rooms/"+file)!;
    static string PageWithMemory()
    {
        using var page=new StreamReader(Asset("index.html"));
        return page.ReadToEnd().Replace("</head>","  <script type=\"module\" src=\"./features/memory/register.mjs\"></script>\n</head>");
    }

    static Caller Actor(HttpContext h) => (Caller)h.Items[typeof(Caller)]!;
    static IResult Error(ErrorCode code) => Json(new ApiError(code,code.ToString()),RoomApi.HttpStatus(code));
    static IResult Json<T>(T value,int status=200) where T:IContract =>
        new WireResult(Wire.Encode(value),status);
    sealed record WireResult(byte[] Bytes,int Status) : IResult
    {
        public async Task ExecuteAsync(HttpContext h)
        {
            h.Response.StatusCode=Status;
            h.Response.ContentType="application/json; charset=utf-8";
            await h.Response.Body.WriteAsync(Bytes,h.RequestAborted);
        }
    }
    static Guid Id(string value) => Guid.TryParseExact(value,"D",out var id) && id!=Guid.Empty ? id : throw new ContractException(ErrorCode.InvalidInput);
    static string? Query(HttpContext h,string key)
    {
        if (!h.Request.Query.TryGetValue(key,out var values)) return null;
        return values.Count==1 ? values[0] : throw new ContractException(ErrorCode.InvalidInput);
    }
    static Guid? AfterId(HttpContext h) => Query(h,"afterId") is { } raw ? Id(raw) : null;
    static long Number(HttpContext h,string key,long fallback,long min,long max)
    {
        if (Query(h,key) is not { } raw) return fallback;
        return long.TryParse(raw,NumberStyles.None,CultureInfo.InvariantCulture,out long value) && value>=min && value<=max
            ? value : throw new ContractException(ErrorCode.InvalidInput);
    }
    static int Limit(HttpContext h) => (int)Number(h,"limit",RoomApi.DefaultPageSize,1,RoomApi.MaxPageSize);
    static long After(HttpContext h) => Number(h,"after",0,0,Wire.MaxExactInteger);

    static async Task<T> Read<T>(HttpContext h) where T:IContract
    {
        if (!h.Request.HasJsonContentType()) throw new ContractException(ErrorCode.InvalidInput);
        if (h.Request.ContentLength>Wire.MaxFrameBytes) throw new ContractException(ErrorCode.TooLarge);
        using var content=new MemoryStream();
        var buffer=new byte[8192];
        int read;
        while ((read=await h.Request.Body.ReadAsync(buffer,h.RequestAborted))>0)
        {
            if (content.Length+read>Wire.MaxFrameBytes) throw new ContractException(ErrorCode.TooLarge);
            content.Write(buffer,0,read);
        }
        return Wire.Decode<T>(content.GetBuffer().AsSpan(0,(int)content.Length));
    }
}
