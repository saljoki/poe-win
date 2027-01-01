using System.Collections.Immutable;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Poe.Collaboration.Engine.Peer;
using Poe.Collaboration.Web;
using Poe.Contracts;

namespace PoeWin;

internal static class AlphaRoomsEndpoints
{
    internal const string Prefix = "/api/v2/collaboration";
    const int MaxRequestBytes = 65536;

    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        NumberHandling = JsonNumberHandling.Strict
    };

    internal static void MapAlphaRooms(this IEndpointRouteBuilder endpoints, Uri origin, AlphaRooms host,
        Func<HttpContext, ValueTask<Caller?>> authenticate)
    {
        WorkspaceEndpoints.ValidateLoopbackOrigin(origin);
        var group = endpoints.MapGroup(Prefix);
        group.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            var request = http.Request;
            http.Response.Headers.CacheControl = "no-store";
            http.Response.Headers["Referrer-Policy"] = "no-referrer";
            http.Response.Headers["X-Frame-Options"] = "DENY";
            http.Response.Headers.XContentTypeOptions = "nosniff";
            http.Response.Headers.ContentSecurityPolicy =
                "default-src 'none'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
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
            catch (BadHttpRequestException error) when (error.StatusCode == StatusCodes.Status413PayloadTooLarge)
            { return Error(ErrorCode.TooLarge); }
            catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested) { throw; }
            catch (Exception error) when (error is not OutOfMemoryException) { return Error(ErrorCode.Unavailable); }
        });

        group.MapGet("/availability", () => Envelope(new
        {
            mode = host.Mode,
            native = new
            {
                state = host.NativeEnabled ? "enabled" : "disabled",
                reason = host.NativeEnabled ? null : host.NativeComposed ? "qualificationRequired" : "runtimeNotEnabled"
            },
            modes = new[] { "roundtable" }
        }));
        group.MapGet("/agents", (Delegate)(async (HttpContext h) => Envelope(await host.AgentsAsync(Actor(h), h.RequestAborted))));
        group.MapGet("/rooms", async (HttpContext h) =>
        {
            var rooms = await host.Rooms.ListAsync(Actor(h), h.RequestAborted);
            bool active = rooms.Any(r => r.State.State is PeerRoomState.Running or PeerRoomState.Paused || r.State.OpenClaim.HasValue);
            var views = new List<object>(rooms.Length);
            foreach (var room in rooms) views.Add(await ViewAsync(host, room, h.RequestAborted, active));
            return Envelope(views);
        });
        group.MapGet("/rooms/{id}", async (HttpContext h, string id) =>
            Envelope(await ViewAsync(host, await host.Rooms.GetAsync(Actor(h), ParseId(id), h.RequestAborted), h.RequestAborted)));
        group.MapGet("/rooms/{id}/messages", async (HttpContext h, string id) =>
        {
            long after = Number(h, "after", 0, 0, Wire.MaxExactInteger);
            int limit = (int)Number(h, "limit", RoomApi.MaxPageSize, 1, RoomApi.MaxPageSize);
            var snapshot = await host.Rooms.GetAsync(Actor(h), ParseId(id), h.RequestAborted);
            var page = Messages(snapshot).Where(m => m.Sequence > after).Take(limit + 1).ToArray();
            long? nextAfter = page.Length > limit ? page[limit - 1].Sequence : null;
            return Envelope(new { items = page.Take(limit), nextAfter });
        });
        group.MapPost("/rooms", (Delegate)(async (HttpContext h) =>
        {
            var input = await ReadAsync<CreateRequest>(h);
            if (input.Mode != "roundtable" || input.IdempotencyKey == Guid.Empty)
                throw new ContractException(ErrorCode.InvalidInput);
            var room = await host.CreateAsync(Actor(h), input.IdempotencyKey, input.Title, input.Brief,
                input.Participants, input.DeadlineMinutes, h.RequestAborted);
            return Envelope(await ViewAsync(host, room, h.RequestAborted), StatusCodes.Status201Created);
        }));
        foreach (var (action, command) in new[]
        {
            ("edit-brief", AlphaRoomCommand.EditBrief), ("start", AlphaRoomCommand.Start),
            ("steer", AlphaRoomCommand.Steer), ("pause", AlphaRoomCommand.Pause),
            ("resume", AlphaRoomCommand.Resume), ("cancel", AlphaRoomCommand.Cancel)
        })
        {
            group.MapPost("/rooms/{id}/" + action, async (HttpContext h, string id) =>
            {
                var roomId = ParseId(id);
                var input = await ReadAsync<CommandRequest>(h);
                bool acceptsText = command is AlphaRoomCommand.EditBrief or AlphaRoomCommand.Steer;
                if (input.IdempotencyKey == Guid.Empty || input.ExpectedRevision is < 1 or > Wire.MaxExactInteger ||
                    (acceptsText ? string.IsNullOrWhiteSpace(input.Text) : input.Text != null))
                    throw new ContractException(ErrorCode.InvalidInput);
                if (input.Text is { } text) AlphaRooms.ValidateOperatorText(input.IdempotencyKey, input.ExpectedRevision, text);
                var room = await host.Rooms.CommandAsync(Actor(h), roomId, input.ExpectedRevision, input.IdempotencyKey,
                    command, input.Text, h.RequestAborted);
                return Envelope(await ViewAsync(host, room, h.RequestAborted));
            });
        }
        MapAccountHolds(group, host);
    }

    // #176: the owner's verified release of one hold. Only in this group, so it has the same loopback,
    // Host, operator-certificate, Origin and X-Poe-Operator checks as every other Alpha command. The body carries the
    // owner's attestation; the host supplies the seat key, the clearance, the evidence and every check.
    static void MapAccountHolds(RouteGroupBuilder group, AlphaRooms host)
    {
        group.MapGet("/account-holds", (Delegate)(async (HttpContext h) =>
            Envelope(new { accounts = await host.Holds.ListAsync(Actor(h), h.RequestAborted) })));
        group.MapPost("/account-holds/release", (Delegate)(async (HttpContext h) =>
        {
            var input = await ReadAsync<ReleaseRequest>(h);
            var reason = input.Reason switch
            {
                "usageLimited" => AlphaHoldReason.UsageLimited,
                "authRequired" => AlphaHoldReason.AuthRequired,
                "unknown" => AlphaHoldReason.Unknown,
                _ => throw new ContractException(ErrorCode.InvalidInput)
            };
            // A hold that only the seat's record has is named by no room and sequence 0.
            if (input.IdempotencyKey == Guid.Empty || input.RoomId == Guid.Empty != (input.Sequence == 0) || input.Sequence is < 0 or > Wire.MaxExactInteger ||
                reason != AlphaHoldReason.AuthRequired && input.SignInConfirmed is not null ||
                reason != AlphaHoldReason.UsageLimited && input.LimitResetObservedUtc is not null)
                throw new ContractException(ErrorCode.InvalidInput);
            var (release, account) = await host.Holds.ReleaseAsync(Actor(h), input.IdempotencyKey,
                new(input.AccountKey, input.RoomId, input.Sequence, reason, input.LimitResetObservedUtc, input.SignInConfirmed ?? false),
                h.RequestAborted);
            return Envelope(new
            {
                release = release is null ? null : new
                {
                    release.Sequence, roomId = release.Request.RoomId, holdSequence = release.Request.Sequence,
                    reason = Code(release.Request.Reason), release.AgentId, release.HeldUtc, release.ReleasedUtc
                },
                account
            });
        }));
    }

    static Caller Actor(HttpContext h) => (Caller)h.Items[typeof(Caller)]!;

    static Guid ParseId(string value) => Guid.TryParseExact(value, "D", out var id) && id != Guid.Empty
        ? id : throw new ContractException(ErrorCode.InvalidInput);

    static long Number(HttpContext h, string key, long fallback, long min, long max)
    {
        if (!h.Request.Query.TryGetValue(key, out var values)) return fallback;
        return values.Count == 1 && long.TryParse(values[0], NumberStyles.None, CultureInfo.InvariantCulture, out long value) &&
            value >= min && value <= max ? value : throw new ContractException(ErrorCode.InvalidInput);
    }

    static async Task<T> ReadAsync<T>(HttpContext h)
    {
        if (!h.Request.HasJsonContentType()) throw new ContractException(ErrorCode.InvalidInput);
        if (h.Request.ContentLength > MaxRequestBytes) throw new ContractException(ErrorCode.TooLarge);
        using var buffer = new MemoryStream();
        byte[] chunk = new byte[4096];
        int read;
        while ((read = await h.Request.Body.ReadAsync(chunk, h.RequestAborted)) > 0)
        {
            if (buffer.Length + read > MaxRequestBytes) throw new ContractException(ErrorCode.TooLarge);
            buffer.Write(chunk, 0, read);
        }
        try
        {
            var request = JsonSerializer.Deserialize<RequestEnvelope<T>>(buffer.GetBuffer().AsSpan(0, (int)buffer.Length), Json);
            if (request is null || request.Data is null) throw new ContractException(ErrorCode.InvalidInput);
            if (request.SchemaVersion != 1) throw new ContractException(ErrorCode.UnsupportedVersion);
            return request.Data;
        }
        catch (JsonException) { throw new ContractException(ErrorCode.InvalidInput); }
    }

    internal static string Code<T>(T value) where T : struct, Enum => JsonNamingPolicy.CamelCase.ConvertName(value.ToString());

    static IResult Error(ErrorCode code)
    {
        // The public alpha surface uses the existing Rooms HTTP error set.
        if (code > ErrorCode.HostBusy) code = ErrorCode.Denied;
        return Envelope(new { code = Code(code), message = code.ToString() }, RoomApi.HttpStatus(code));
    }

    static IResult Envelope<T>(T data, int status = 200) =>
        Results.Json(new WorkspaceEnvelope<T>(1, data), Json, statusCode: status);

    static async Task<object> ViewAsync(AlphaRooms host, AlphaRoomSnapshot snapshot, CancellationToken ct, bool? active = null)
    {
        var (room, state) = (snapshot.Room, snapshot.State);
        var answers = state.Items.Where(i => i.Item.Visibility == PeerVisibility.Room && i.Status == TurnStatus.Success);
        return new
        {
            id = room.RoomId,
            room.Title,
            room.Mode,
            execution = AlphaRooms.Execution(room),
            state = Code(state.State),
            reason = state.StateReason,
            // Why the last refused turn was refused: policy's reason code, or that of the host check that stopped it.
            refusal = snapshot.Events.LastOrDefault(e => e is { Kind: PeerEventKind.Settled, Status: TurnStatus.Denied })?.Reason,
            // Why the last failed or timed-out turn ended: the code of its provider, or that of the host or engine check that failed it.
            // A turn that ended Cancelled failed too, unless the operator or a host stop interrupted it.
            failure = snapshot.Events.LastOrDefault(e => e is { Kind: PeerEventKind.Settled, Status: TurnStatus.Failed or TurnStatus.TimedOut or TurnStatus.Cancelled } &&
                e.Reason is not (PeerReasons.Interrupted or PeerReasons.InterruptedLate or PeerReasons.Operator))?.Reason,
            allowedActions = await host.AllowedActionsAsync(snapshot, ct, active),
            room.Brief,
            deadlineUtc = state.Room.Budget.DeadlineUtc == DateTimeOffset.UnixEpoch ? (DateTimeOffset?)null : state.Room.Budget.DeadlineUtc,
            revision = state.Version,
            room.Participants,
            synthesis = answers.SingleOrDefault(i => i.Item.Kind == PeerWorkKind.Synthesis)?.Answer,
            disagreements = answers.SelectMany(i => i.Disagreements.Select(d => new { agentId = i.Item.To, text = d }))
                .Distinct().ToArray(),
            turns = Turns(snapshot).ToArray(),
            updatedAtUtc = snapshot.Events[^1].AtUtc
        };
    }

    // The room's plan with what its history says of each turn. Kind and agent name one turn of the plan. Stored work that
    // is outside the plan is not listed.
    static IEnumerable<RoomTurn> Turns(AlphaRoomSnapshot snapshot)
    {
        var items = snapshot.State.Items;
        int number = 0;
        foreach (var turn in AlphaRooms.Plan(snapshot.Room))
        {
            var work = items.LastOrDefault(i => i.Item.Kind == turn.Kind && i.Item.To == turn.To);
            var state = work switch
            {
                { State: PeerItemState.Settled, Status: TurnStatus.Success } => "done",
                { State: PeerItemState.Claimed } when snapshot.State.State == PeerRoomState.Running => "running",
                { State: PeerItemState.Claimed or PeerItemState.Settled } => "stopped",
                _ => "waiting"
            };
            // A confirmed stop returned a waiting turn to the queue, so its earlier claim no longer counts.
            var claim = state == "waiting" ? null
                : snapshot.Events.LastOrDefault(e => e.Kind == PeerEventKind.Claimed && e.ItemId == work!.Item.ItemId);
            yield return new(++number, Kind(turn.Kind), turn.To, turn.Reviewed, state, claim?.AtUtc);
        }
    }

    static string Kind(PeerWorkKind kind) => kind switch
    {
        PeerWorkKind.Assessment => "assessment",
        PeerWorkKind.Synthesis => "synthesis",
        _ => "peerReply"
    };

    static IEnumerable<TranscriptMessage> Messages(AlphaRoomSnapshot snapshot)
    {
        var items = snapshot.State.Items.ToDictionary(i => i.Item.ItemId);
        foreach (var e in snapshot.Events)
        {
            if (e.Kind == PeerEventKind.Steered && e.Text is { } steer)
                yield return new(e.Sequence, "steer", null, null, steer, e.AtUtc);
            if (e.Kind == PeerEventKind.Enqueued && e.Item is { Kind: PeerWorkKind.Question, Visibility: PeerVisibility.Room } request)
                yield return new(e.Sequence, "peerRequest", request.From == Guid.Empty ? null : request.From, request.To, request.Content, e.AtUtc);
            if (e is not { Kind: PeerEventKind.Settled, Status: TurnStatus.Success, ItemId: { } id, Answer: { } answer } ||
                !items.TryGetValue(id, out var work) || work.Item.Visibility != PeerVisibility.Room)
                continue;
            Guid? recipient = work.Item.Kind == PeerWorkKind.Question && work.Item.ParentId is { } parent && items.TryGetValue(parent, out var reviewed)
                ? reviewed.Item.To : null;
            yield return new(e.Sequence, Kind(work.Item.Kind), work.Item.To, recipient, answer, e.AtUtc);
        }
    }

    sealed record RequestEnvelope<T>([property: JsonRequired] int SchemaVersion, [property: JsonRequired] T Data);
    sealed record CreateRequest([property: JsonRequired] Guid IdempotencyKey, [property: JsonRequired] string Title,
        [property: JsonRequired] string Brief, [property: JsonRequired] string Mode,
        [property: JsonRequired] ImmutableArray<Participant> Participants, [property: JsonRequired] int DeadlineMinutes);
    sealed record CommandRequest([property: JsonRequired] Guid IdempotencyKey, [property: JsonRequired] long ExpectedRevision, string? Text);
    sealed record ReleaseRequest([property: JsonRequired] Guid IdempotencyKey, [property: JsonRequired] string AccountKey,
        [property: JsonRequired] Guid RoomId, [property: JsonRequired] long Sequence, [property: JsonRequired] string Reason,
        DateTimeOffset? LimitResetObservedUtc = null, bool? SignInConfirmed = null);
    sealed record RoomTurn(int Number, string Kind, Guid AgentId, Guid? ToAgentId, string State, DateTimeOffset? StartedUtc);
    sealed record TranscriptMessage(long Sequence, string Kind, Guid? AgentId, Guid? ToAgentId, string Text, DateTimeOffset AtUtc);
}
