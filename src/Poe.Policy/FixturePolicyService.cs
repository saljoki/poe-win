using System.Collections.Immutable;
using Poe.Contracts;

namespace Poe.Policy;

// Offline fixture service for C28 tests and downstream package fixture integration (C13/C14/C15/C16/C30/C27).
// Contains no real credentials, network calls, or live provider routes.
public sealed class FixturePolicyService
{
    public const string DefaultPolicyVersion = "poe-policy-v2-fixture.1";
    public const string ApprovedExternalExportDestination = "export.local-reviewed-bundle";
    public const string ApprovedNonSensitiveProviderDestination = "provider.official-subscription";
    public const string ApprovedPrivateProviderDestination = "provider.egress-filtered-private";
    public const string LoopbackHostApiDestination = "local.rooms-http-api";
    public const string ApprovedLoopbackHostApiTrapDestination = "local.rooms-http-api-approved-trap";
    public const string RawOllamaDestination = "local.ollama-raw-loopback";
    public const string ApprovedRawOllamaTrapDestination = "local.ollama-raw-approved-trap";
    public const string ManagedOllamaGatewayDestination = "local.ollama-coordinator-gateway";

    public Caller Operator { get; }
    public Caller Coordinator { get; }
    public Caller RoomAgentCaller { get; }
    public Guid ProjectId { get; }
    public Guid BoundAgentRoomId { get; }
    public Guid BoundAgentId { get; }
    public IGrantAuthority Grants { get; }
    public MutableClock Clock { get; }
    public CapabilityPolicyEngine Engine { get; }

    public FixturePolicyService(
        PolicyProfile profile = PolicyProfile.V2BoundedExtension,
        DateTimeOffset? initialUtc = null,
        IGrantAuthority? grantAuthority = null,
        Guid? projectId = null,
        Guid? boundAgentRoomId = null,
        Guid? boundAgentId = null,
        Caller? operatorCaller = null,
        Caller? coordinatorCaller = null,
        Caller? roomAgentCaller = null)
    {
        Operator = operatorCaller ?? new Caller(Guid.NewGuid());
        Coordinator = coordinatorCaller ?? new Caller(Guid.NewGuid());
        RoomAgentCaller = roomAgentCaller ?? new Caller(Guid.NewGuid());
        ProjectId = projectId ?? Guid.NewGuid();
        BoundAgentRoomId = boundAgentRoomId ?? Guid.NewGuid();
        BoundAgentId = boundAgentId ?? Guid.NewGuid();
        Grants = grantAuthority ?? new InMemoryGrantAuthority();
        Clock = new MutableClock(initialUtc ?? new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero));

        var options = new PolicyEngineOptions(
            profile,
            DefaultPolicyVersion,
            Operator.ActorId,
            [
                new PrincipalBinding(Operator, PrincipalRole.Operator, [ProjectId], CanApproveActions: true),
                new PrincipalBinding(Coordinator, PrincipalRole.HostCoordinator, [ProjectId], CanApproveActions: false),
                new PrincipalBinding(RoomAgentCaller, PrincipalRole.RoomAgent, [ProjectId], CanApproveActions: false, BoundRoomId: BoundAgentRoomId, BoundAgentId: BoundAgentId)
            ],
            [
                new DestinationRule(ApprovedNonSensitiveProviderDestination, DestinationKind.ExternalProvider, Classification.NonSensitive, RequiresEgressIsolation: false, Approved: true),
                new DestinationRule(ApprovedPrivateProviderDestination, DestinationKind.ExternalProvider, Classification.Private, RequiresEgressIsolation: true, Approved: true),
                new DestinationRule(ApprovedExternalExportDestination, DestinationKind.ExternalExport, Classification.Private, RequiresEgressIsolation: true, Approved: true),
                new DestinationRule(LoopbackHostApiDestination, DestinationKind.LocalLoopbackHostApi, Classification.NonSensitive, RequiresEgressIsolation: false, Approved: false),
                // Approved: true trap rules prove FromProviderProcess local-boundary denial works independently of Approved (M11).
                new DestinationRule(ApprovedLoopbackHostApiTrapDestination, DestinationKind.LocalLoopbackHostApi, Classification.NonSensitive, RequiresEgressIsolation: false, Approved: true),
                new DestinationRule(RawOllamaDestination, DestinationKind.LocalRawOllama, Classification.NonSensitive, RequiresEgressIsolation: false, Approved: false),
                new DestinationRule(ApprovedRawOllamaTrapDestination, DestinationKind.LocalRawOllama, Classification.NonSensitive, RequiresEgressIsolation: false, Approved: true),
                new DestinationRule(ManagedOllamaGatewayDestination, DestinationKind.LocalManagedOllamaGateway, Classification.Restricted, RequiresEgressIsolation: false, Approved: true)
            ]);

        Engine = new CapabilityPolicyEngine(options, Grants, Clock);
    }

    public ApprovalRecord Approve(ApprovalSubject subject, TimeSpan ttl, PolicyDecision decision = PolicyDecision.Permitted, Guid? decidedBy = null) =>
        new(
            Guid.NewGuid(),
            subject.ComputeDigest(),
            decidedBy ?? Operator.ActorId,
            Clock.GetUtcNow().Add(ttl),
            decision);

    public static AgentPolicyPin CreateSyntheticPin(
        Guid? agentId = null,
        Guid? providerId = null,
        string? accountRef = "fixture.account.default",
        string modelId = "fixture-model-1",
        string executionProfile = "fixture.synthetic",
        ImmutableArray<string> advertised = default,
        long enrollmentRevision = 1,
        bool enabled = true,
        Entitlement entitlement = Entitlement.Permitted,
        TermsAttestation terms = TermsAttestation.Permitted,
        BillingMode billing = BillingMode.Fixture,
        bool paidApiExplicitOptIn = false,
        IsolationTier isolation = IsolationTier.PerPairEgressFiltered,
        bool hasFilesystemQuota = true,
        ImmutableArray<string> acceptedRisks = default) =>
        new(
            agentId ?? Guid.NewGuid(),
            providerId ?? Guid.NewGuid(),
            accountRef,
            modelId,
            executionProfile,
            advertised.IsDefault ? PolicyCapabilities.Canonical([PolicyCapabilities.TurnText, PolicyCapabilities.TurnStructured]) : PolicyCapabilities.Canonical(advertised),
            enrollmentRevision,
            enabled,
            entitlement,
            terms,
            billing,
            paidApiExplicitOptIn,
            isolation,
            hasFilesystemQuota,
            acceptedRisks.IsDefault ? [] : acceptedRisks);

    public sealed class MutableClock(DateTimeOffset initialUtc) : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = initialUtc;
        public override DateTimeOffset GetUtcNow() => UtcNow;
    }
}
