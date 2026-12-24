using System.Collections.Immutable;
using System.Text.Json;
using Poe.Contracts;
using Poe.Contracts.V2;
using Poe.Policy;
using Poe.Tools.Host;
using Poe.Tools.Mcp;

namespace PoeWin;

// The built-in Planner reads its synthetic brief through the same broker and loopback listener as a seat's MCP client.
// This process is the client, the source contains exactly one room message, and the listener exists only for the turn.
internal sealed class SyntheticToolTurn
{
    internal const string ReceiptFile = "synthetic-tool-receipts.sqlite";
    const string Tool = "room_message";
    static readonly ImmutableArray<string> Capabilities = [PolicyCapabilities.ToolsRead];
    readonly Guid project;
    readonly Caller owner;
    readonly RoomSpec room;
    readonly AgentPolicyPin pin;
    readonly TimeProvider clock;
    readonly string directory;

    internal SyntheticToolTurn(string directory, Caller owner, RoomSpec room, AgentRegistration registration,
        long enrollmentRevision, TimeProvider clock)
    {
        this.owner = owner;
        this.room = room;
        this.clock = clock;
        this.directory = directory;
        project = room.ProjectId ?? throw new ContractException(ErrorCode.Denied);
        if (room.Classification != Classification.NonSensitive || registration.ExecutionProfile != "fixture.synthetic" ||
            room.Seats[0].AgentId != registration.AgentId || room.Seats[0].ExpectedEnrollmentRevision != enrollmentRevision)
            throw new ContractException(ErrorCode.Denied);
        // This in-process fixture simulates egress filtering. Never copy this pin to a real adapter.
        pin = new(registration.AgentId, registration.ProviderId, null, registration.ModelId, registration.ExecutionProfile,
            Capabilities, enrollmentRevision, registration.Enabled, registration.PolicyStatus, TermsAttestation.Permitted,
            BillingMode.Fixture, false, IsolationTier.PerPairEgressFiltered, false, []);
    }

    internal async Task<string> ReadBriefAsync(TurnRequest turn, Message brief, long expectedRoomVersion,
        Func<long> currentRoomVersion, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (turn.RoomId != room.RoomId || brief.RoomId != room.RoomId || turn.AgentId != pin.AgentId ||
            turn.Purpose != TurnPurpose.Synthesis || brief.SenderKind != SenderKind.Operator || brief.SenderId != owner.ActorId)
            throw new ContractException(ErrorCode.Denied);

        var grants = new InMemoryGrantAuthority();
        var policy = new CapabilityPolicyEngine(new(PolicyProfile.V2BoundedExtension, room.PolicyVersion, owner.ActorId,
            [new(owner, PrincipalRole.Operator, [project], CanApproveActions: true)], []), grants, clock);
        var binding = new TurnBinding(owner, room.RoomId, project, pin.AgentId, pin.ProviderId, turn.TurnId, room.PolicyVersion);
        string messageId = brief.MessageId.ToString("D");
        var read = new ToolRequest(Tool, room.RoomId, pin.AgentId, turn.TurnId,
            ImmutableDictionary<string, string>.Empty.Add("id", messageId), ToolEffect.Read, turn.TurnId);
        var grant = grants.Issue(new(room.RoomId, turn.TurnId, pin.AgentId), Capabilities,
            [new(Poe.Policy.ResourceKind.Tool, Tool, Poe.Policy.ResourceEffect.Read, project)], room.PolicyVersion, turn.DeadlineUtc);
        string digest = pin.ComputeIdentityDigest();
        ReadGrant? CurrentGrant()
        {
            if (cancellation.IsCancellationRequested) return null;
            var decision = policy.AuthorizeTool(new(owner, project, room.RoomId, turn.TurnId, expectedRoomVersion,
                currentRoomVersion(), room.Classification, room.PolicyVersion, pin, digest, pin.EnrollmentRevision,
                Capabilities, read, 0, SyntheticTurns.MaxToolCalls, SyntheticTurns.MaxToolCalls, InitiatedByUntrustedText: false));
            return decision.IsPermitted && decision.GrantRevision == grant.Revision
                ? PilotTools.Grant(binding, room.Classification, [Capability.ReadOnlyTools], [Tool]) : null;
        }

        try
        {
            await using var tools = await RoomTools.StartAsync(directory, ReceiptFile, clock, cancellation);
            return await tools.TurnAsync(binding, CurrentGrant, new BriefSource(brief), open => CallAsync(open, messageId, cancellation));
        }
        finally { grants.RevokeGrant(grant.GrantId); }
    }

    static async Task<string> CallAsync(ToolTurn turn, string messageId, CancellationToken cancellation)
    {
        // Straight to the listener: no proxy, redirect or cookie, whatever the environment says.
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false, UseCookies = false })
            { Timeout = TimeSpan.FromSeconds(10) };
        async Task<(int Status, string? Session, byte[] Body)> Exchange(byte[] body, string? session = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, turn.Url) { Content = new ByteArrayContent(body) };
            request.Content.Headers.ContentType = new("application/json");
            request.Headers.Accept.Add(new("application/json"));
            request.Headers.Authorization = new("Bearer", turn.Token.Value);
            if (session is not null)
            {
                request.Headers.Add("Mcp-Session-Id", session);
                request.Headers.Add("MCP-Protocol-Version", McpPeer.Protocol);
            }
            try
            {
                using var response = await client.SendAsync(request, cancellation);
                return ((int)response.StatusCode, response.Headers.TryGetValues("Mcp-Session-Id", out var ids) ? ids.Single() : null,
                    await response.Content.ReadAsByteArrayAsync(cancellation));
            }
            catch (HttpRequestException) { throw new ContractException(ErrorCode.Unavailable); }
        }
        var initialize = await Exchange(JsonSerializer.SerializeToUtf8Bytes(new
        {
            jsonrpc = "2.0", id = 1, method = "initialize",
            @params = new { protocolVersion = McpPeer.Protocol, capabilities = new { }, clientInfo = new { name = "poe-fixture", version = "1" } }
        }));
        if (initialize is not { Status: 200, Session: { } sessionId } ||
            (await Exchange("""{"jsonrpc":"2.0","method":"notifications/initialized"}"""u8.ToArray(), sessionId)).Status != 202)
            throw new ContractException(ErrorCode.Unavailable);
        var response = await Exchange(JsonSerializer.SerializeToUtf8Bytes(new
        {
            jsonrpc = "2.0", id = 2, method = "tools/call", @params = new { name = Tool, arguments = new { id = messageId } }
        }), sessionId);
        if (response.Status != 200) throw new ContractException(ErrorCode.Unavailable);
        using var json = JsonDocument.Parse(response.Body);
        if (!json.RootElement.TryGetProperty("result", out var result) || result.GetProperty("isError").GetBoolean() ||
            result.GetProperty("content")[0].GetProperty("text").GetString() is not { } content)
            throw new ContractException(ErrorCode.Denied);
        return content;
    }

    sealed class BriefSource(Message brief) : IRoomReadSource
    {
        public Task<Message?> MessageAsync(Guid roomId, Guid messageId, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            return Task.FromResult<Message?>(roomId == brief.RoomId && messageId == brief.MessageId ? brief : null);
        }

        public Task<RoomEvidence?> EvidenceAsync(Guid roomId, Guid agentId, Guid evidenceId, CancellationToken cancellation) =>
            Task.FromResult<RoomEvidence?>(null);
    }
}
