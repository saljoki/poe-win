using Poe.Contracts;

namespace Poe.Memory.Host;

// In-process projections supplied by the authenticated host. These are not wire DTOs.
public sealed record OperatorGrant(Guid Generation, Caller Operator, Room Room, Classification Clearance);
public sealed record TurnGrant(TurnRequest Turn, Room Room, AgentRegistration Registration, Classification Clearance);

public enum OperatorAction { Approve, Promote, Export, Delete }

public interface IMemoryAuthority
{
    // The generation changes across logout, re-enrollment or a policy change.
    OperatorGrant? ResolveOperator(Guid authenticatedSession, OperatorAction action);
    // Only the current claimed turn with an explicit memory grant resolves.
    TurnGrant? ResolveTurn(Guid claimedTurn);
}

// C27 provisions one checkpoint per control store outside its restore domain. Missing evidence
// means unavailable. Advance compares the full expected value and durably installs an allowed successor.
public enum MemoryCheckpointPhase { Committed, Pending }

public sealed record MemoryCheckpoint(Guid Lineage, long Generation, Guid? ReservationId = null,
    MemoryCheckpointPhase Phase = MemoryCheckpointPhase.Committed, long? PredecessorGeneration = null,
    Guid? PredecessorReservationId = null, Guid? AbandonmentId = null)
{
    public bool IsValid()
    {
        if (Lineage == Guid.Empty || Generation < 0 || ReservationId == Guid.Empty || !Enum.IsDefined(Phase) ||
            (Generation == 0 && ReservationId is not null)) return false;
        bool hasNoPredecessor = PredecessorGeneration is null && PredecessorReservationId is null && AbandonmentId is null;
        if (Phase == MemoryCheckpointPhase.Committed) return hasNoPredecessor;
        if (ReservationId is null) return false;
        // A pending value written by the earlier format can only finalize matching committed SQLite receipts.
        if (hasNoPredecessor) return true;
        return PredecessorGeneration is >= 0 && PredecessorGeneration < Generation &&
            PredecessorReservationId != Guid.Empty && (PredecessorGeneration != 0 || PredecessorReservationId is null) &&
            AbandonmentId is not null && AbandonmentId != Guid.Empty && AbandonmentId != ReservationId &&
            AbandonmentId != PredecessorReservationId && ReservationId != PredecessorReservationId;
    }

    public MemoryCheckpoint Committed() => new(Lineage, Generation, ReservationId);

    public MemoryCheckpoint Abandoned() => new(Lineage, Generation,
        AbandonmentId ?? throw new InvalidOperationException("Checkpoint has no abandonment receipt"));

    public bool CanAdvanceTo(MemoryCheckpoint? next)
    {
        if (!IsValid() || next is null || !next.IsValid() || next.Lineage != Lineage) return false;
        // Only a valid pending value can name a predecessor.
        if (Phase == MemoryCheckpointPhase.Committed)
            return next.PredecessorGeneration == Generation && next.PredecessorReservationId == ReservationId;
        return next == Committed() || (AbandonmentId is not null && next == Abandoned());
    }
}

public interface IMemoryFreshness
{
    MemoryCheckpoint? Read();
    void Advance(MemoryCheckpoint expected, MemoryCheckpoint next);
}

// Supplied by the independent operator, separately from the endpoint returning the checkpoint.
public enum MemoryOpenMode { Reopen, ProvisionNew }

public abstract record MemoryRevision
{
    private MemoryRevision() { }

    public sealed record Observed(Room Room, Message Message, long Revision, SourceChannel Channel, bool Shareable = false) : MemoryRevision;
    public sealed record Withdrawn(Guid Project, Guid Room, Guid Message, long Revision) : MemoryRevision;

    internal void Apply(ProjectMemory store)
    {
        switch (this)
        {
            case Observed row:
                store.Observe(row.Room, row.Message, row.Revision, row.Channel, row.Shareable);
                break;
            case Withdrawn row:
                store.Withdraw(row.Project, row.Room, row.Message, row.Revision);
                break;
        }
    }
}
