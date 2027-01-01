namespace Poe.Providers;

// A native seat's durable usage-limit hold (A02, #175). The same protocol as the Antigravity (#164) and Grok (#171) holds,
// without a provider in its name, so one host store serves every seat. One store per seat.
//
// Kept by the host in durable storage that survives restarts and lies outside any restorable volume or checkpoint set.
// TryBegin admits and records a launch before it starts, atomically with the hold check; End records its end and, for a
// usage-limit stop, the hold. Each must be durable before it returns and must throw if it cannot be. Read reports the hold
// and every launch begun but not ended, and must throw if it cannot read them (a missing or unreadable store is held).
// Nothing is launched while the store records a hold or an unended launch of another owner, or cannot be read. Only the
// owner clears either, after reviewing unended launches and seeing the plan's limit reset; nothing clears it automatically.
public interface ISeatUsageHold
{
    SeatUsageHoldState Read();
    // Atomically: refuses (Held, or ForeignLaunch for an unended launch recorded by another owner) or records the launch
    // under this owner, durably, before returning Admitted. Throws if it cannot answer.
    SeatUsageAdmission TryBegin(Guid owner, Guid launch);
    void End(Guid launch, bool usageLimited);
}

public enum SeatUsageAdmission { Admitted, Held, ForeignLaunch }

public readonly record struct SeatPendingLaunch(Guid Launch, Guid Owner);

/// <summary>HeldUtc is when the usage hold was noted, for a store that keeps it.</summary>
public sealed record SeatUsageHoldState(bool Held, IReadOnlyCollection<SeatPendingLaunch> Pending, DateTimeOffset? HeldUtc = null);
