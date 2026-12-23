using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Poe.Collaboration.Web;
using Poe.Contracts;
using Poe.Policy;
using Poe.Tools.Host;
using PoeWin;

internal static class SyntheticExtensionChecks
{
    internal static async Task Run(X509Certificate2 server, X509Certificate2 peer, X509Certificate2 stranger)
    {
        string directory = Integration.PrivateDirectory();
        string data = Path.Combine(directory, "data");
        string receiptFile = Path.Combine(data, SyntheticToolTurn.ReceiptFile);
        var serverPin = server.GetCertHashString(HashAlgorithmName.SHA256);
        var peerPin = peer.GetCertHashString(HashAlgorithmName.SHA256);
        var owner = new Caller(new Guid(Convert.FromHexString(peerPin).AsSpan(0, 16)));
        const int port = 18741;
        var options = new RoomsPilot.Options(true, port, serverPin, peerPin, ConfigVersion: 2,
            Features: new(SyntheticRoom: true, Tools: true, LiveSessions: true));
        SyntheticDispatchContext? synthesis = null;
        try
        {
            await using (var host = await RoomsPilot.BuildAsync(options, server, data,
                syntheticHooks: new(BeforeDispatch: context =>
                {
                    if (context.Purpose == TurnPurpose.Synthesis) synthesis = context;
                })))
            {
                string prefix = SyntheticLiveEndpoints.Path;
                Check(!Routes(host).Any(r => r.RoutePattern.RawText == "/mcp"), "the Rooms API never serves the tool endpoint");
                var provider = host.Services.GetRequiredService<IWorkspaceProvider>();
                var workspace = await provider.GetOverviewAsync(owner, default);
                var room = workspace.Rooms.Single();
                Check(room.CompletedTurns == 4 && workspace.Live is { Enabled: true, ActiveSessions: 0 },
                    "extensions use the three-agent synthetic workspace without automatically starting a session");

                var index = await Request(host, "GET", prefix, peer, port, 200);
                var proposal = index.GetProperty("proposal");
                var digest = proposal.GetProperty("bindingDigest").GetString();
                Check(proposal.GetProperty("roomId").GetGuid() == room.RoomId &&
                    proposal.GetProperty("agentId").GetGuid() == workspace.Agents[0].AgentId &&
                    index.GetProperty("inventory").GetProperty("realOfficialInterfacesAllowed").GetBoolean() == false,
                    "interactive proposal binds the synthetic Planner and forbids official interfaces");

                const string confirm = "/confirm/{digest}";
                var bindingRoute = new RouteValueDictionary { ["digest"] = digest! };
                await Request(host, "GET", prefix, stranger, port, 401);
                await Request(host, "POST", prefix + confirm, stranger, port, 401, bindingRoute);
                await Request(host, "POST", prefix + confirm, peer, port, 403, bindingRoute, origin: "https://example.invalid");
                await Request(host, "POST", prefix + confirm, peer, port, 403, bindingRoute, operatorHeader: null);
                await Request(host, "POST", prefix + confirm, peer, port, 403, bindingRoute, remote: IPAddress.Parse("192.0.2.1"));
                await Request(host, "POST", prefix + confirm, peer, port, 400, bindingRoute, hasBody: true);
                await Request(host, "POST", prefix + confirm, peer, port, 403, new() { ["digest"] = new string('0', 64) });
                const string launch = "/launch/{approvalId}";
                await Request(host, "POST", prefix + launch, peer, port, 403, new() { ["approvalId"] = Guid.NewGuid().ToString("D") });
                Check((await provider.GetOverviewAsync(owner, default)).Live.ActiveSessions == 0,
                    "rejected synthetic interactive requests leave the inventory untouched");

                var approval = await Request(host, "POST", prefix + confirm, peer, port, 200, bindingRoute);
                var approvalId = approval.GetProperty("approvalId").GetGuid();
                Check(approval.GetProperty("bindingDigest").GetString() == digest &&
                    (await provider.GetOverviewAsync(owner, default)).Live.ActiveSessions == 0,
                    "authenticated confirmation is tied to the exact proposal and does not launch");
                var approvalRoute = new RouteValueDictionary { ["approvalId"] = approvalId.ToString("D") };
                var running = await Request(host, "POST", prefix + launch, peer, port, 200, approvalRoute);
                var id = running.GetProperty("sessionId").GetGuid().ToString("D");
                long runningRevision = running.GetProperty("revision").GetInt64();
                Check(running.GetProperty("state").GetString() == "running" && running.GetProperty("protocol").GetString() == "syntheticFixture" &&
                    running.GetProperty("endpointKind").GetString() == "localStdio" &&
                    (await provider.GetOverviewAsync(owner, default)).Live.ActiveSessions == 1 &&
                    !running.GetRawText().Contains("syn-handle-", StringComparison.Ordinal) &&
                    !running.TryGetProperty("workspacePath", out _), "running synthetic session appears without a handle or path");
                await Request(host, "POST", prefix + launch, peer, port, 409, approvalRoute);
                await Request(host, "POST", prefix + "/{id}/probe", peer, port, 200, new() { ["id"] = id });
                const string reconnect = "/{id}/reconnect/{revision}";
                const string stop = "/{id}/stop/{revision}";
                var sessionRoute = new RouteValueDictionary { ["id"] = id, ["revision"] = runningRevision.ToString(System.Globalization.CultureInfo.InvariantCulture) };
                await Request(host, "POST", prefix + reconnect, stranger, port, 401, sessionRoute);
                var reconnected = await Request(host, "POST", prefix + reconnect, peer, port, 200, sessionRoute);
                Check(reconnected.GetProperty("reconnectCount").GetInt32() == 1, "the synthetic session reconnects by exact ID and revision");
                await Request(host, "POST", prefix + stop, peer, port, 409, sessionRoute);
                sessionRoute["revision"] = reconnected.GetProperty("revision").GetInt64().ToString(System.Globalization.CultureInfo.InvariantCulture);
                var stopped = await Request(host, "POST", prefix + stop, peer, port, 200, sessionRoute);
                Check(stopped.GetProperty("state").GetString() == "stopped" &&
                    (await provider.GetOverviewAsync(owner, default)).Live.ActiveSessions == 0,
                    "the current synthetic session stops without leaving an active reservation");

                using var receipts = SqliteReceiptStore.Open(receiptFile);
                var audit = receipts.ReadAudit();
                var read = audit.Single(row => row.Code == "read.ok");
                Check(read.RoomId == room.RoomId && read.ActorId == owner.ActorId && read.Tool == "room_message" &&
                    audit.Single(row => row.Code == "session.closed").Sequence > read.Sequence &&
                    audit.All(row => row.TurnId == read.TurnId), "one read is durably audited under the Planner turn and closed at dispatch");
                using var db = new SqliteConnection(new SqliteConnectionStringBuilder
                {
                    DataSource = receiptFile, Mode = SqliteOpenMode.ReadOnly, Pooling = false
                }.ToString());
                db.Open();
                using var cmd = db.CreateCommand();
                cmd.CommandText = "SELECT content FROM receipts WHERE state = 2 AND ending = 1";
                using var rows = cmd.ExecuteReader();
                Check(rows.Read() && rows.GetString(0) == SyntheticWorkspace.Brief && !rows.Read(),
                    "exactly one completed receipt stores the synthetic brief across broker disposal");
            }
            await RefuseStaleToolTurn(synthesis!, data);
            await KeepUncertainLaunch(synthesis!, data);

            // A later host keeps the existing tool evidence but never opens a new tool turn or interactive route when disabled.
            var old = File.ReadAllBytes(receiptFile);
            await using (var off = await RoomsPilot.BuildAsync(options with { Features = new(SyntheticRoom: true) }, server, data))
            {
                var workspace = await off.Services.GetRequiredService<IWorkspaceProvider>().GetOverviewAsync(owner, default);
                Check(!Routes(off).Any(r => r.RoutePattern.RawText?.StartsWith(SyntheticLiveEndpoints.Path, StringComparison.Ordinal) == true) &&
                    !workspace.Live.Enabled && old.SequenceEqual(File.ReadAllBytes(receiptFile)),
                    "turning both flags off removes the Live mount and leaves the receipt database untouched");
            }
        }
        finally { Directory.Delete(directory, true); }
    }

    static async Task RefuseStaleToolTurn(SyntheticDispatchContext dispatch, string directory)
    {
        var room = dispatch.Spec;
        var planner = room.Seats[0];
        var registration = dispatch.Enrollments[planner.AgentId].Approved;
        var now = DateTimeOffset.UtcNow;
        var brief = new Message(Guid.NewGuid(), room.RoomId, 1, SenderKind.Operator, dispatch.Owner.ActorId, [],
            MessageKind.Question, null, null, now, SyntheticWorkspace.Brief, [], "host.synthetic", Visibility.Room);
        var turn = new TurnRequest(room.RoomId, Guid.NewGuid(), planner.AgentId, 1, TurnPurpose.Synthesis,
            RoomMode.Roundtable, planner.Role, new([brief], false, null), now.AddSeconds(10), [Capability.StructuredResponse]);
        using var decisions = new PolicyDecisionChecks.Fixture();
        var tools = new SyntheticToolTurn(directory, dispatch.Owner, room, registration, planner.ExpectedEnrollmentRevision, decisions.Log, TimeProvider.System);
        try
        {
            await tools.ReadBriefAsync(turn, brief, dispatch.ClaimVersion, () => dispatch.ClaimVersion + 1, default);
            throw new InvalidOperationException("A stale room version authorized the synthetic read.");
        }
        catch (ContractException error) when (error.Code == ErrorCode.Denied) { }
        using var receipts = SqliteReceiptStore.Open(Path.Combine(directory, SyntheticToolTurn.ReceiptFile));
        var events = receipts.ReadAudit().Where(row => row.TurnId == turn.TurnId).Select(row => row.Code).ToArray();
        Check(events.Contains("read.denied") && events.Contains("session.closed") && !events.Contains("read.claimed"),
            "a stale synthetic turn is audited, receives no read receipt and closes its token");
        Check(decisions.Log.Read() is { Count: > 0 } rows && rows.All(r => r is { Kind: PolicyDecisionKind.Tool, Outcome: PolicyOutcome.StaleRevision,
            Reason: "policy.room_version_stale" } && r.TurnId == turn.TurnId && r.RoomId == room.RoomId && r.AgentId == planner.AgentId),
            "the decision log says why the stale turn read nothing");
    }

    // A launch that got as far as a session may have started something, so it keeps the host's one launch.
    static async Task KeepUncertainLaunch(SyntheticDispatchContext dispatch, string directory)
    {
        var planner = dispatch.Spec.Seats[0];
        using var decisions = new PolicyDecisionChecks.Fixture();
        using var stop = new CancellationTokenSource();
        // The first clock reading after the decision is on disk is the one that reserves the session.
        var clock = new StopClock(() => { if (decisions.Last > 0) stop.Cancel(); });
        await using var live = new SyntheticLiveSessions(directory, dispatch.Owner, dispatch.Spec, dispatch.Enrollments[planner.AgentId].Approved,
            planner.ExpectedEnrollmentRevision, decisions.Log, clock);
        string Digest() => JsonSerializer.SerializeToElement(live.Overview(dispatch.Owner)).GetProperty("proposal").GetProperty("bindingDigest").GetString()!;
        string digest = Digest();
        bool stopped = false, conflict = false;
        try { await live.LaunchAsync(dispatch.Owner, live.Confirm(dispatch.Owner, digest).ApprovalId, stop.Token); }
        catch (OperationCanceledException) { stopped = true; }
        try { live.Confirm(dispatch.Owner, digest); }
        catch (ContractException error) { conflict = error.Code == ErrorCode.Conflict; }
        Check(stopped && conflict && live.Inventory(dispatch.Owner) is { UnknownSessions: 1, Sessions.Length: 1 },
            "a launch stopped once its session was reserved keeps the host's one launch");
    }

    sealed class StopClock(Action read) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() { read(); return base.GetUtcNow(); }
    }

    static IEnumerable<RouteEndpoint> Routes(WebApplication host) => ((IEndpointRouteBuilder)host).DataSources
        .SelectMany(source => source.Endpoints).OfType<RouteEndpoint>();

    static async Task<JsonElement> Request(WebApplication host, string method, string route, X509Certificate2 certificate,
        int port, int status, RouteValueDictionary? values = null, string? origin = null, string? operatorHeader = "1",
        IPAddress? remote = null, bool hasBody = false)
    {
        var endpoint = Routes(host).Single(r => r.RoutePattern.RawText?.TrimEnd('/') == route &&
            r.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods.Contains(method) == true);
        var context = new DefaultHttpContext { RequestServices = host.Services };
        context.Connection.RemoteIpAddress = remote ?? IPAddress.Loopback;
        context.Connection.ClientCertificate = certificate;
        context.Request.Method = method;
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("127.0.0.1", port);
        context.Request.RouteValues = values ?? new();
        if (method == "POST") context.Request.Headers.Origin = origin ?? $"https://127.0.0.1:{port}";
        if (operatorHeader is not null) context.Request.Headers["X-Poe-Operator"] = operatorHeader;
        if (hasBody) context.Request.ContentLength = 1;
        using var output = new MemoryStream();
        context.Response.Body = output;
        await endpoint.RequestDelegate!(context);
        Check(context.Response.StatusCode == status, $"synthetic Live {method} {route} returns {status} (actual {context.Response.StatusCode})");
        using var json = JsonDocument.Parse(output.ToArray());
        return status == 200 ? json.RootElement.GetProperty("data").Clone() : json.RootElement.Clone();
    }

    static void Check(bool ok, string name)
    {
        if (!ok) throw new InvalidOperationException(name);
        Console.WriteLine("PASS " + name);
    }
}
