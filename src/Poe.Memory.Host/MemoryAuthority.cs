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
// means unavailable. Advance must durably compare-and-swap before returning to the caller.
public sealed record MemoryCheckpoint(Guid Lineage, long Generation);

public interface IMemoryFreshness
{
    MemoryCheckpoint? Read();
    void Advance(MemoryCheckpoint expected, MemoryCheckpoint next);
}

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
