using System.Collections.Immutable;
using System.Text.Json;
using Poe.Connectors;
using Poe.Contracts;
using Poe.Contracts.V2;
using Poe.Policy;
using ResourceEffect = Poe.Policy.ResourceEffect;
using ResourceKind = Poe.Policy.ResourceKind;

namespace PoeWin;

// One page of built-in repository metadata for the built-in Planner, read through the connector gateway, its owner
// confirmation, entitlement and grant, and the policy engine. This class is also the transport and the vault: it opens no
// socket and holds no credential, and the gateway refuses any transport that calls itself live.
internal sealed class SyntheticConnector : IConnectorTransport, ISecretVaultGateway
{
    internal const string Read = " The Planner read one untrusted connector page.";
    internal static readonly ConnectorDescriptor Descriptor = DefaultConnectorCatalog.GitHubReadOnlyMetadata;
    const string Resource = "metadata", Scope = "metadata:read";
    static readonly ImmutableArray<string> Capabilities = [PolicyCapabilities.NetworkEgress, PolicyCapabilities.ToolsRead];
    readonly Caller owner;
    readonly RoomSpec room;
    readonly Guid project;
    readonly AgentPolicyPin pin;
    readonly SqlitePolicyDecisionLog decisions;
    readonly TimeProvider clock;
    readonly Action<ConnectorQueryRequest>? beforeQuery;

    internal SyntheticConnector(Caller owner, RoomSpec room, AgentRegistration registration, long enrollmentRevision,
        SqlitePolicyDecisionLog decisions, TimeProvider clock, Action<ConnectorQueryRequest>? beforeQuery = null)
    {
        this.owner = owner;
        this.room = room;
        this.decisions = decisions;
        this.clock = clock;
        this.beforeQuery = beforeQuery;
        project = room.ProjectId ?? throw new ContractException(ErrorCode.Denied);
        if (room.Classification != Classification.NonSensitive || registration.ExecutionProfile != "fixture.synthetic" ||
            room.Seats[0].AgentId != registration.AgentId || room.Seats[0].ExpectedEnrollmentRevision != enrollmentRevision)
            throw new ContractException(ErrorCode.Denied);
        // This in-process fixture simulates egress filtering. Never copy this pin to a real adapter.
        pin = new(registration.AgentId, registration.ProviderId, null, registration.ModelId, registration.ExecutionProfile,
            Capabilities, enrollmentRevision, registration.Enabled, registration.PolicyStatus, TermsAttestation.Permitted,
            BillingMode.Fixture, false, IsolationTier.PerPairEgressFiltered, false, []);
    }

    // The page for one synthesis turn, as a message that only the Planner may see. Its text is the gateway's envelope,
    // which marks the content as untrusted. toolCallsUsed is what the turn has read before.
    internal async Task<Message> ReadAsync(TurnRequest turn, int toolCallsUsed, long expectedRoomVersion, Func<long> currentRoomVersion,
        CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (turn.RoomId != room.RoomId || turn.AgentId != pin.AgentId || turn.Purpose != TurnPurpose.Synthesis)
            throw new ContractException(ErrorCode.Denied);

        var grants = new InMemoryGrantAuthority();
        var policy = HostPolicy.Engine(decisions, owner, project, room.PolicyVersion, grants, clock,
            new DestinationRule(Descriptor.DestinationId, DestinationKind.ExternalProvider, room.Classification, RequiresEgressIsolation: true, Approved: true));
        grants.Issue(new(room.RoomId, turn.TurnId, pin.AgentId), Capabilities,
            [new(ResourceKind.Tool, $"connector.{Descriptor.ConnectorId}.{Resource}", ResourceEffect.Read, project),
             new(ResourceKind.Destination, Descriptor.DestinationId, ResourceEffect.Export)], room.PolicyVersion, turn.DeadlineUtc);

        // The gateway, its catalogue and every grant last for this turn only.
        var gateway = new ConnectorGateway(new(Enabled: true, MaxPageSize: 1, MaxOutputBytes: ConnectorFeatureOptions.AbsoluteMinOutputBytes),
            new([owner.ActorId], [new(owner, PrincipalRole.Operator, [project], CanApproveActions: true)]), policy, this, this, clock);
        string source = Descriptor.AllowedSources.Single();
        // Not an owner's decision about a real connector: it names this room's own random ID and lasts for one turn.
        const string reference = "https://github.com/saljoki/poe-win/issues/126";
        Require(gateway.RegisterConnector(owner, Descriptor, new(Guid.NewGuid(), Descriptor.ConnectorId, Descriptor.ComputeDigest(),
            room.RoomId, owner.ActorId, reference, clock.GetUtcNow(), turn.DeadlineUtc)));
        Require(gateway.RecordEntitlement(owner, Descriptor.ConnectorId, project, reference, [Scope], turn.DeadlineUtc).Result);
        Require(gateway.IssueGrant(owner, new(Descriptor.ConnectorId, project, pin.ProviderId, pin.AgentId, room.Classification,
            [source], [Scope], turn.DeadlineUtc)).Result);
        var query = new ConnectorQueryRequest(Guid.NewGuid(), turn.TurnId, Descriptor.ConnectorId, project, room.RoomId,
            turn.TurnId, pin.AgentId, pin.ProviderId, expectedRoomVersion, currentRoomVersion(), room.Classification, room.PolicyVersion,
            pin, pin.ComputeIdentityDigest(), pin.EnrollmentRevision, Capabilities, source, Resource, PageSize: 1, PageCursor: null,
            toolCallsUsed, SyntheticTurns.MaxToolCalls, BudgetMaxToolCalls: SyntheticTurns.MaxToolCalls, InitiatedByUntrustedText: false);
        beforeQuery?.Invoke(query);
        var result = await gateway.QueryAsync(owner, query, cancellation);
        cancellation.ThrowIfCancellationRequested();
        Require(result);
        // The gateway takes the room version as a number, so only the host can see the room move during the read.
        if (currentRoomVersion() != expectedRoomVersion) throw new ContractException(ErrorCode.Denied);
        return new(Guid.NewGuid(), room.RoomId, turn.Context.Messages.Length + 1, SenderKind.System, Message.SystemSenderId, [pin.AgentId],
            MessageKind.System, null, turn.TurnId, clock.GetUtcNow(), result.UntrustedPayload!, [], "connector." + Descriptor.ConnectorId,
            Visibility.Recipients);
    }

    static void Require(ConnectorResult result)
    {
        if (!result.IsSuccess) throw new ContractException(ErrorCode.Denied);
    }

    bool IConnectorTransport.IsLiveTransport => false;

    Task<RawConnectorTransportResponse> IConnectorTransport.ExecuteReadOnlyAsync(GatewayTransportRequest request,
        ISecretVaultGateway secretVault, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var uri = request.TargetUri;
        return Task.FromResult(new RawConnectorTransportResponse(true, 200, uri.Scheme, uri.Host, uri.AbsolutePath,
            JsonSerializer.SerializeToUtf8Bytes(new { items = new[] { new { name = "poe-win", summary = "Built-in synthetic record." } } }), null));
    }

    bool ISecretVaultGateway.TryAttachOfficialAuth(string connectorId, Guid projectId, Uri targetUri, string expectedAllowedHost,
        IDictionary<string, string> outboundHeaders, out string diagnosticCode)
    {
        diagnosticCode = "vault.credential_missing";
        return false;
    }

    // The vault is empty. The gateway still screens everything for text that looks like a credential.
    bool ISecretVaultGateway.ContainsVaultSecret(string text) => false;
}
