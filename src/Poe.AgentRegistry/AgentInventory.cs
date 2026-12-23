using System.Collections.Immutable;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Poe.Contracts;

namespace Poe.AgentRegistry;

// In-process component types. The host resolves an opaque reference against its protected enrollments;
// an API caller can neither supply an adapter nor set the trusted registration's capability ceiling.
public sealed record HostEnrollment(AgentRegistration Approved, IProviderAdapter Adapter);
public sealed record InventoryEntry(Guid EnrollmentId, Guid AgentId, Guid ProviderId, long Revision, bool Enabled);
public sealed record AgentStatus(InventoryEntry Entry, AgentRegistration Registration, ProviderHealth Health);
public sealed record AgentSelection(Participant Participant, long ExpectedRevision, ImmutableArray<Capability> Requested);
public sealed record RoomRoster(Guid RoomId, ImmutableArray<AgentSelection> Seats);
public enum RegistryChange { Enrolled, Enabled, Disabled }
public sealed record AuditEntry(long Sequence, Guid ActorId, Guid AgentId, long Revision, RegistryChange Change);

public sealed class AgentInventory
{
    // Local resource ceiling pending the reviewed C26 participant negotiation.
    const int MaxPreparedParticipants = 100;
    readonly RegistryStore store;
    readonly Guid operatorId;
    readonly Func<Guid, HostEnrollment?> resolve;
    readonly Func<string, bool> containsCredential;
    readonly int maxParticipants, minParticipants;

    public AgentInventory(SqliteConnection privateDatabase, Guid operatorId, Func<Guid, HostEnrollment?> resolve,
        Func<string, bool> containsCredential, int maxParticipants = 2, int minParticipants = 2)
    {
        if (operatorId == Guid.Empty || operatorId == Message.SystemSenderId ||
            maxParticipants is < 2 or > MaxPreparedParticipants || minParticipants is < 1 or > 2)
            throw new ArgumentException("An operator identity and a bounded participant limit are required.");
        this.operatorId = operatorId;
        this.resolve = resolve ?? throw new ArgumentNullException(nameof(resolve));
        this.containsCredential = containsCredential ?? throw new ArgumentNullException(nameof(containsCredential));
        this.maxParticipants = maxParticipants;
        this.minParticipants = minParticipants;
        store = new RegistryStore(privateDatabase, operatorId);
    }

    public async Task<InventoryEntry> EnrollAsync(Caller caller, Guid enrollmentId, CancellationToken cancellation)
    {
        Authorize(caller);
        if (enrollmentId == Guid.Empty) throw new ContractException(ErrorCode.InvalidInput);
        var observed = await DiscoverAsync(enrollmentId, null, cancellation);
        cancellation.ThrowIfCancellationRequested();
        return store.Enroll(enrollmentId, observed.Registration.AgentId, observed.Registration.ProviderId, observed.Fingerprint);
    }

    public IReadOnlyList<InventoryEntry> List(Caller caller, Guid? afterAgentId, int limit)
    {
        Authorize(caller);
        RoomApi.ValidatePage(0, limit);
        if (afterAgentId == Guid.Empty) throw new ContractException(ErrorCode.InvalidInput);
        return store.List(afterAgentId, limit);
    }

    public IReadOnlyList<AuditEntry> ReadAudit(Caller caller, long afterSequence, int limit)
    {
        Authorize(caller);
        RoomApi.ValidatePage(afterSequence, limit);
        return store.Audit(afterSequence, limit);
    }

    public async Task<AgentStatus> InspectAsync(Caller caller, Guid agentId, CancellationToken cancellation)
    {
        Authorize(caller);
        var stored = store.Get(agentId);
        var observed = await DiscoverAsync(stored.Entry.EnrollmentId, stored.Fingerprint, cancellation, inspectOnly: true);
        cancellation.ThrowIfCancellationRequested();
        store.RequireCurrent([stored.Entry]);
        return new(stored.Entry, observed.Registration with
        {
            Enabled = stored.Entry.Enabled && observed.Registration.Enabled
        }, observed.Health);
    }

    public async Task<InventoryEntry> SetEnabledAsync(Caller caller, Guid agentId, long expectedRevision,
        bool enabled, CancellationToken cancellation)
    {
        Authorize(caller);
        var stored = store.Get(agentId);
        if (expectedRevision != stored.Entry.Revision) throw new ContractException(ErrorCode.StaleVersion);
        // A broken or revoked enrollment must still be possible to disable.
        if (enabled)
        {
            var observed = await DiscoverAsync(stored.Entry.EnrollmentId, stored.Fingerprint, cancellation);
            if (!observed.Registration.Enabled || observed.Health != ProviderHealth.Ready)
                throw new ContractException(ErrorCode.Denied);
        }
        cancellation.ThrowIfCancellationRequested();
        return store.SetEnabled(stored.Entry, enabled);
    }

    // Prepares a roster for a specific room. Dispatch and the final room/turn grant belong to C15/C28.
    public async Task<RoomRoster> PrepareRosterAsync(Caller caller, Guid roomId,
        ImmutableArray<AgentSelection> seats, CancellationToken cancellation)
    {
        Authorize(caller);
        if (roomId == Guid.Empty || seats.IsDefault || seats.Length < minParticipants || seats.Length > maxParticipants)
            throw new ContractException(ErrorCode.InvalidInput);

        var ids = new HashSet<Guid>();
        foreach (var seat in seats)
        {
            if (seat?.Participant is null || seat.ExpectedRevision is < 1 or > Wire.MaxExactInteger ||
                seat.Requested.IsDefault || seat.Requested.Length > 4 || !seat.Requested.All(Enum.IsDefined) ||
                seat.Requested.Distinct().Count() != seat.Requested.Length || !ids.Add(seat.Participant.AgentId))
                throw new ContractException(ErrorCode.InvalidInput);
            seat.Participant.Validate();
            if (seat.Requested.Contains(Capability.NativeSessionResume))
                throw new ContractException(ErrorCode.Denied); // The current turn contract forbids session reuse.
        }

        var entries = new List<RegistryStore.Stored>();
        foreach (var seat in seats)
        {
            var stored = store.Get(seat.Participant.AgentId);
            if (stored.Entry.Revision != seat.ExpectedRevision) throw new ContractException(ErrorCode.StaleVersion);
            if (!stored.Entry.Enabled) throw new ContractException(ErrorCode.Denied);
            RequireHostApproval(stored);
            entries.Add(stored);
        }
        // Catch a revoked seat anywhere in the roster before contacting even the first provider.
        foreach (var (seat, stored) in seats.Zip(entries))
        {
            var observed = await DiscoverAsync(stored.Entry.EnrollmentId, stored.Fingerprint, cancellation);
            if (!observed.Registration.Enabled || observed.Health != ProviderHealth.Ready ||
                !seat.Requested.All(observed.Registration.Capabilities.Contains))
                throw new ContractException(ErrorCode.Denied);
        }
        cancellation.ThrowIfCancellationRequested();
        // All revisions must coexist, including when the operator edits the first seat while probing the last.
        foreach (var entry in entries) RequireHostApproval(entry);
        store.RequireCurrent(entries.Select(stored => stored.Entry));
        return new(roomId, seats);
    }

    static bool HostRevoked(AgentRegistration pin) => !pin.Enabled || pin.PolicyStatus == Entitlement.Denied;

    void RequireHostApproval(RegistryStore.Stored stored)
    {
        var pin = Resolve(stored.Entry.EnrollmentId, stored.Fingerprint).Enrollment.Approved;
        if (!pin.Enabled || pin.PolicyStatus != Entitlement.Permitted) throw new ContractException(ErrorCode.Denied);
    }

    (HostEnrollment Enrollment, string Fingerprint) Resolve(Guid enrollmentId, string? expectedFingerprint)
    {
        try { return ValidateEnrollment(enrollmentId, expectedFingerprint); }
        catch (ContractException) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException) { throw new ContractException(ErrorCode.Unavailable); }
    }

    (HostEnrollment Enrollment, string Fingerprint) ValidateEnrollment(Guid enrollmentId, string? expectedFingerprint)
    {
        var binding = resolve(enrollmentId) ?? throw new ContractException(ErrorCode.Unavailable);
        var pin = binding.Approved ?? throw new ContractException(ErrorCode.Denied);
        pin.Validate();
        if (pin.AgentId == operatorId || pin.AgentId == Message.SystemSenderId || containsCredential(pin.ModelId) || containsCredential(pin.ExecutionProfile))
            throw new ContractException(ErrorCode.Denied);
        // Entitlement and health can change. Agent, provider, model, profile and approved capabilities are pinned.
        var identity = pin with { Enabled = false, PolicyStatus = Entitlement.Unknown, Capabilities = [.. pin.Capabilities.Order()] };
        string fingerprint = Convert.ToHexStringLower(SHA256.HashData(Wire.Encode(identity)));
        if (expectedFingerprint != null && fingerprint != expectedFingerprint)
            throw new ContractException(ErrorCode.StaleVersion);

        return (binding, fingerprint);
    }

    async Task<(AgentRegistration Registration, ProviderHealth Health, string Fingerprint)> DiscoverAsync(
        Guid enrollmentId, string? expectedFingerprint, CancellationToken cancellation, bool inspectOnly = false)
    {
        cancellation.ThrowIfCancellationRequested();
        var (binding, fingerprint) = Resolve(enrollmentId, expectedFingerprint);
        (AgentRegistration, ProviderHealth, string) HostRefusal(AgentRegistration pin)
        {
            if (!inspectOnly) throw new ContractException(ErrorCode.Denied);
            return (pin with { Enabled = false, Capabilities = [] }, ProviderHealth.Denied, fingerprint);
        }

        var pin = binding.Approved;
        if (HostRevoked(pin)) return HostRefusal(pin);
        var adapter = binding.Adapter ?? throw new ContractException(ErrorCode.Unavailable);
        var reported = await Probe(adapter.DiscoverAsync, cancellation);
        if (reported is null) throw new ContractException(ErrorCode.Denied);
        reported.Validate();
        if (reported.AgentId != pin.AgentId || reported.ProviderId != pin.ProviderId || reported.ModelId != pin.ModelId ||
            reported.ExecutionProfile != pin.ExecutionProfile || !reported.Capabilities.All(pin.Capabilities.Contains))
            throw new ContractException(ErrorCode.Denied);
        // A revocation during discovery stops the next probe. A revocation during health stops the pending change.
        pin = Resolve(enrollmentId, fingerprint).Enrollment.Approved;
        if (HostRevoked(pin)) return HostRefusal(pin);
        var health = await Probe(adapter.HealthAsync, cancellation);
        if (!Enum.IsDefined(health)) throw new ContractException(ErrorCode.Denied);
        pin = Resolve(enrollmentId, fingerprint).Enrollment.Approved;
        if (HostRevoked(pin)) return HostRefusal(pin);
        var entitlement = reported.PolicyStatus == Entitlement.Denied ? Entitlement.Denied :
            pin.PolicyStatus == reported.PolicyStatus ? pin.PolicyStatus : Entitlement.Unknown;
        return (reported with { Enabled = reported.Enabled && entitlement == Entitlement.Permitted, PolicyStatus = entitlement }, health, fingerprint);
    }

    static async Task<T> Probe<T>(Func<CancellationToken, Task<T>> operation, CancellationToken cancellation)
    {
        try { return await operation(cancellation).WaitAsync(cancellation); }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException) { throw new ContractException(ErrorCode.Unavailable); }
    }

    void Authorize(Caller caller)
    {
        if (caller?.ActorId != operatorId) throw new ContractException(ErrorCode.Unauthorized);
    }
}
