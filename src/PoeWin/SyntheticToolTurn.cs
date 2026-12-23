using System.Collections.Immutable;
using System.Text.Json;
using Poe.Contracts;
using Poe.Contracts.V2;
using Poe.Policy;
using Poe.Tools.Host;
using Poe.Tools.Mcp;

namespace PoeWin;

// The built-in Planner reads its synthetic brief through the same broker as a future MCP client.
// Both ends of the exchange are in-process, and the source contains exactly one room message.
internal sealed class SyntheticToolTurn : IDisposable
{
    internal const string ReceiptFile = "synthetic-tool-receipts.sqlite";
    const string Tool = "room_message";
    static readonly ImmutableArray<string> Capabilities = [PolicyCapabilities.ToolsRead];
    readonly Guid project;
    readonly Caller owner;
    readonly RoomSpec room;
    readonly AgentPolicyPin pin;
    readonly TimeProvider clock;
    readonly SqliteReceiptStore receipts;

    internal SyntheticToolTurn(string directory, Caller owner, RoomSpec room, AgentRegistration registration,
        long enrollmentRevision, TimeProvider clock)
    {
        this.owner = owner;
        this.room = room;
        this.clock = clock;
        project = room.ProjectId ?? throw new ContractException(ErrorCode.Denied);
        if (room.Classification != Classification.NonSensitive || registration.ExecutionProfile != "fixture.synthetic" ||
            room.Seats[0].AgentId != registration.AgentId || room.Seats[0].ExpectedEnrollmentRevision != enrollmentRevision)
            throw new ContractException(ErrorCode.Denied);
        // This in-process fixture simulates egress filtering. Never copy this pin to a real adapter.
        pin = new(registration.AgentId, registration.ProviderId, null, registration.ModelId, registration.ExecutionProfile,
            Capabilities, enrollmentRevision, registration.Enabled, registration.PolicyStatus, TermsAttestation.Permitted,
            BillingMode.Fixture, false, IsolationTier.PerPairEgressFiltered, false, []);
        RoomsPilot.CheckPrivate(new DirectoryInfo(directory));
        receipts = SqliteReceiptStore.Open(RoomHostFiles.PreparePrivateDatabasePath(directory, ReceiptFile));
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
        ReadGrant? CurrentGrant(TurnBinding candidate)
        {
            if (candidate != binding || cancellation.IsCancellationRequested) return null;
            var decision = policy.AuthorizeTool(new(owner, project, room.RoomId, turn.TurnId, expectedRoomVersion,
                currentRoomVersion(), room.Classification, room.PolicyVersion, pin, digest, pin.EnrollmentRevision,
                Capabilities, read, 0, 1, 1, InitiatedByUntrustedText: false));
            return decision.IsPermitted && decision.GrantRevision == grant.Revision
                ? PilotTools.Grant(binding, room.Classification, [Capability.ReadOnlyTools], [Tool]) : null;
        }

        var host = new ToolHost(receipts, CurrentGrant, PilotTools.Reader(new BriefSource(brief)), clock);
        var endpoint = new McpHttpEndpoint(host, 18741);
        string authority = new Uri(endpoint.Url).Authority;
        var token = host.OpenTurn(binding);
        try
        {
            Task<McpHttpResponse> Exchange(ReadOnlyMemory<byte> body, string? sessionId = null) =>
                endpoint.HandleAsync(new("POST", authority, null, "Bearer " + token.Value,
                    "application/json", "application/json", sessionId is null ? null : McpPeer.Protocol, sessionId, body), cancellation);
            var initialize = await Exchange(JsonSerializer.SerializeToUtf8Bytes(new
            {
                jsonrpc = "2.0", id = 1, method = "initialize",
                @params = new { protocolVersion = McpPeer.Protocol, capabilities = new { }, clientInfo = new { name = "poe-fixture", version = "1" } }
            }));
            if (initialize is not { Status: 200, SessionId: { } sessionId } ||
                (await Exchange("""{"jsonrpc":"2.0","method":"notifications/initialized"}"""u8.ToArray(), sessionId)).Status != 202)
                throw new ContractException(ErrorCode.Unavailable);
            var response = await Exchange(JsonSerializer.SerializeToUtf8Bytes(new
            {
                jsonrpc = "2.0", id = 2, method = "tools/call",
                @params = new { name = Tool, arguments = new { id = messageId } }
            }), sessionId);
            if (response.Status != 200) throw new ContractException(ErrorCode.Unavailable);
            using var json = JsonDocument.Parse(response.Body);
            if (!json.RootElement.TryGetProperty("result", out var result) || result.GetProperty("isError").GetBoolean() ||
                result.GetProperty("content")[0].GetProperty("text").GetString() is not { } content)
                throw new ContractException(ErrorCode.Denied);
            return content;
        }
        finally
        {
            grants.RevokeGrant(grant.GrantId);
            host.CloseTurn(binding);
        }
    }

    public void Dispose() => receipts.Dispose();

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
