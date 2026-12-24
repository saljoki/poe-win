using System.Collections.Immutable;
using Poe.AgentRegistry;
using Poe.Contracts;
using Poe.Contracts.V2;
using Poe.Policy;
using Poe.Usage;

namespace PoeWin;

// Each claim token identifies one attempt and one C30 reservation, including when an item is requeued.
internal class RoomTurnAuthority
{
    internal static readonly ImmutableArray<string> Capabilities =
        PolicyCapabilities.Canonical([PolicyCapabilities.ParticipantsN, PolicyCapabilities.TurnStructured]);
    sealed record SeatAdmission(string IdentityDigest, long EnrollmentRevision, Guid GrantId, long GrantRevision, UsageScope Scope);

    readonly Caller owner;
    readonly RoomSpec spec;
    readonly AgentInventory registry;
    readonly UsageLedger usage;
    readonly IGrantAuthority grants;
    readonly RecordedPolicyEngine policy;
    readonly Func<AgentRegistration, long, AgentPolicyPin> policyPin;
    readonly TimeProvider clock;
    readonly int turnTokenReservation, roomBudget, providerBudget;
    readonly ImmutableArray<AgentSelection> selections;
    readonly ImmutableArray<Guid> providers;
    readonly Dictionary<Guid, SeatAdmission> seats = [];
    readonly Dictionary<Guid, UsageScope> outstanding = [];

    internal RoomTurnAuthority(Caller owner, RoomSpec spec, AgentInventory registry, UsageLedger usage,
        IEnumerable<(InventoryEntry Entry, AgentRegistration Pin)> enrolled, IGrantAuthority grants,
        SqlitePolicyDecisionLog decisions, DateTimeOffset deadline, TimeProvider clock,
        Func<AgentRegistration, long, AgentPolicyPin> policyPin, int turnTokenReservation, int? maxAttempts = null, int maxProviderAttempts = 2)
    {
        this.owner = owner;
        this.spec = spec;
        this.registry = registry;
        this.usage = usage;
        this.grants = grants;
        this.clock = clock;
        this.policyPin = policyPin;
        this.turnTokenReservation = turnTokenReservation;
        var project = spec.ProjectId ?? throw Denied();
        policy = HostPolicy.Engine(decisions, owner, project, spec.PolicyVersion, grants, clock);
        selections = [.. spec.Seats.Select(s => new AgentSelection(new(s.AgentId, s.Role),
            s.ExpectedEnrollmentRevision, [Capability.StructuredResponse]))];
        var entries = enrolled.ToDictionary(item => item.Entry.AgentId);
        if (entries.Count != selections.Length) throw Denied();
        roomBudget = turnTokenReservation * (maxAttempts ?? spec.Limits.MaxTurns);
        providerBudget = turnTokenReservation * maxProviderAttempts;
        usage.SetBudget(project, BudgetDimension.Room, spec.RoomId, roomBudget);
        foreach (var selection in selections)
        {
            var id = selection.Participant.AgentId;
            if (!entries.TryGetValue(id, out var agent) || agent.Pin.AgentId != id ||
                agent.Entry.ProviderId != agent.Pin.ProviderId || agent.Entry.Revision != selection.ExpectedRevision)
                throw Denied();
            var expectedPin = policyPin(agent.Pin, agent.Entry.Revision);
            var grant = grants.Issue(new(spec.RoomId, null, id), Capabilities, [], spec.PolicyVersion, deadline);
            var scope = new UsageScope(project, spec.RoomId, agent.Pin.ProviderId);
            seats.Add(id, new(expectedPin.ComputeIdentityDigest(), agent.Entry.Revision, grant.GrantId, grant.Revision, scope));
            usage.SetBudget(project, BudgetDimension.Provider, scope.Provider, providerBudget);
        }
        providers = [.. seats.Values.Select(s => s.Scope.Provider).Distinct()];
    }

    internal static long RegistryWatermark(AgentInventory registry, Caller owner)
    {
        long latest = 0;
        while (true)
        {
            var page = registry.ReadAudit(owner, latest, RoomApi.MaxPageSize);
            if (page.Count == 0) return latest;
            latest = page[^1].Sequence;
            if (page.Count < RoomApi.MaxPageSize) return latest;
        }
    }

    internal Task ReserveAsync(Guid agentId, Guid turnId, Guid attemptToken, long expectedRoomVersion,
        Func<long> currentRoomVersion, CancellationToken cancellation) =>
        ReserveAsync(agentId, turnId, attemptToken, expectedRoomVersion, _ => Task.FromResult(currentRoomVersion()), cancellation);

    internal async Task ReserveAsync(Guid agentId, Guid turnId, Guid attemptToken, long expectedRoomVersion,
        Func<CancellationToken, Task<long>> currentRoomVersion, CancellationToken cancellation,
        Func<CancellationToken, Task>? checkSeatReadiness = null)
    {
        bool reserved = false;
        string? refusal = null;
        try
        {
            cancellation.ThrowIfCancellationRequested();
            if (attemptToken == Guid.Empty || !seats.TryGetValue(agentId, out var seat)) throw Denied();
            async Task RequireCurrentAsync()
            {
                if (expectedRoomVersion != await currentRoomVersion(cancellation) ||
                    spec.RegistryRevision != RegistryWatermark(registry, owner)) throw Denied();
                var live = grants.GetActiveSnapshot(new(spec.RoomId, turnId, agentId), clock.GetUtcNow());
                if (live.GrantRevision != seat.GrantRevision || !live.Grants.Any(g => g.GrantId == seat.GrantId)) throw Denied();
            }
            await RequireCurrentAsync();
            await registry.PrepareRosterAsync(owner, spec.RoomId, selections, cancellation);
            var current = await registry.InspectAsync(owner, agentId, cancellation);
            if (current.Health != ProviderHealth.Ready) throw Denied();
            var pin = policyPin(current.Registration, current.Entry.Revision);
            var scope = seat.Scope;
            var roomUse = usage.Totals(scope.Project, BudgetDimension.Room, scope.Room);
            var providerUse = usage.Totals(scope.Project, BudgetDimension.Provider, scope.Provider);
            var decision = policy.AuthorizeTurn(new(owner, scope.Project, scope.Room, turnId, expectedRoomVersion,
                await currentRoomVersion(cancellation), RoomMode.Roundtable, spec.Classification, spec.PolicyVersion, seats.Count, 1, 1,
                spec.RegistryRevision, RegistryWatermark(registry, owner), pin, seat.IdentityDigest, seat.EnrollmentRevision,
                providers, Capabilities, Capabilities, new(roomBudget, (long)roomUse.BudgetConsumed,
                    providerBudget, (long)providerUse.BudgetConsumed, turnTokenReservation, turnTokenReservation, 0, spec.Limits.TurnTimeoutSeconds,
                    roomUse.UnavailableTurns != 0)));
            if (!decision.IsPermitted)
            {
                refusal = decision.ReasonCode;
                throw Denied();
            }
            if (decision.GrantRevision != seat.GrantRevision ||
                grants.CurrentRevision(scope.Room, agentId) != seat.GrantRevision) throw Denied();
            cancellation.ThrowIfCancellationRequested();
            lock (outstanding)
            {
                if (usage.Reserve(attemptToken, scope, turnTokenReservation) != Admission.Granted) throw Denied();
                outstanding.Add(attemptToken, scope);
                reserved = true;
            }
            // The registry, grant and quota use independent stores. A change concurrent with
            // the quota write must withhold the adapter and close the reservation.
            if (checkSeatReadiness is not null) await checkSeatReadiness(cancellation);
            await RequireCurrentAsync();
            cancellation.ThrowIfCancellationRequested();
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            if (reserved) Settle(attemptToken, null);
            cancellation.ThrowIfCancellationRequested();
            throw Denied(refusal);
        }
    }

    internal void Settle(Guid attemptToken, TokenUsage? evidence)
    {
        lock (outstanding)
        {
            // A denied claim never reserved. A recovered or interrupted claim may already
            // have closed before its provider returned; late evidence cannot change its receipt.
            if (!outstanding.TryGetValue(attemptToken, out var scope)) return;
            try { usage.SettleVendorUsage(attemptToken, scope, evidence); }
            catch (ContractException) { usage.SettleVendorUsage(attemptToken, scope, null); }
            outstanding.Remove(attemptToken);
        }
    }

    // The code recorded with a refused turn: policy's own reason, or the host's when one of its other checks refused.
    internal static string Refusal(ContractException error) => error.Data[nameof(Refusal)] as string ?? "host.admission_refused";

    static ContractException Denied(string? reason = null) => new(ErrorCode.Denied) { Data = { [nameof(Refusal)] = reason } };
}

internal sealed class SyntheticTurnAuthority(Caller owner, RoomSpec spec, AgentInventory registry, UsageLedger usage,
    IEnumerable<(InventoryEntry Entry, AgentRegistration Pin)> enrolled, IGrantAuthority grants, SqlitePolicyDecisionLog decisions,
    DateTimeOffset deadline, TimeProvider clock, int? maxAttempts = null, int maxProviderAttempts = 2)
    : RoomTurnAuthority(owner, spec, registry, usage, enrolled, grants, decisions, deadline, clock, FixturePin, TokenReservation, maxAttempts,
        maxProviderAttempts)
{
    internal const int TokenReservation = 256;

    internal static AgentPolicyPin FixturePin(AgentRegistration registration, long revision)
    {
        if (registration.ExecutionProfile != "fixture.synthetic" || registration.Capabilities.IsDefault ||
            !registration.Capabilities.Contains(Capability.StructuredResponse)) throw new ContractException(ErrorCode.Denied);
        return new(registration.AgentId, registration.ProviderId, null, registration.ModelId,
            registration.ExecutionProfile, Capabilities, revision, registration.Enabled, registration.PolicyStatus,
            TermsAttestation.Permitted, BillingMode.Fixture, false, IsolationTier.ReadOnlyPilotSeat, false, []);
    }
}
