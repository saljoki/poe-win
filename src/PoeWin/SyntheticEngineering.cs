using Poe.Collaboration.Web;
using Poe.Contracts;
using Poe.Contracts.V2;
using Poe.Engineering.Collaboration;

namespace PoeWin;

// The synthesis of a completed synthetic room as one engineering plan, which waits for the operator. Approval is bound to the
// exact plan held here and places it in a simulated overnight queue. No repository, worktree, real queue or pull request is
// involved: the authorities are the library's in-memory ones, and they end with the host, as does the plan.
internal sealed class SyntheticEngineering
{
    const string Paths = "docs/synthetic-exercise";
    readonly Caller owner;
    readonly TimeProvider clock;
    readonly EngineeringWorkflowCoordinator workflow;
    readonly EngineeringPlanSnapshot plan;
    readonly SemaphoreSlim deciding = new(1, 1);
    volatile Decided? decided;
    sealed record Decided(WorkspaceDecisionRequest Request, WorkspaceDecisionResult Result);

    internal SyntheticEngineering(Caller owner, RoomSpec room, long roomVersion, Guid synthesisTurn, string synthesis, TimeProvider clock)
    {
        this.owner = owner;
        this.clock = clock;
        // Draft pull requests stay off, so a queued plan is as far as this can go.
        workflow = new(new InMemoryOvernightQueueGateway(), new InMemoryWorktreeCoordinator(), new InMemoryDraftPrAuthority(),
            new(Enabled: true, AllowDraftPrPublication: false, MaxTasksPerPlan: 1, MaxConcurrentPlans: 1, OwnerActorIds: [owner.ActorId]), clock);
        // The synthesis is not a stored message, so its turn stands for the decision. The Planner and Reviewer seats are the
        // builder and the independent reviewer.
        plan = workflow.TranslateRoomDecisionToPlan(owner, new(room.ProjectId ?? throw new ContractException(ErrorCode.Denied), room.RoomId,
            roomVersion, synthesisTurn, synthesisTurn, "Synthetic exercise plan", synthesis, new("synthetic", "exercise"),
            new("poe/synthetic-exercise", [Paths]), "specs/synthetic-exercise.md", room.Classification,
            room.Seats[0].AgentId, room.Seats[1].AgentId, []),
            [new(synthesisTurn, "Record the synthetic assessment", "Write the room's synthesis to one file.", [Paths], ["dotnet test"])]);
    }

    internal string Describe(Caller caller) => caller == owner
        ? $"Engineering plan {plan.PlanDigest} (simulated, waiting for a decision):{Environment.NewLine}{plan.SpecMarkdown}"
        : throw new ContractException(ErrorCode.Unauthorized);

    internal WorkspaceDecisionSummary Summary => decided is { } done
        ? Entry(done.Result.Status, false) : Entry("pending", true);

    WorkspaceDecisionSummary Entry(string status, bool open) =>
        new(plan.PlanId, WorkspaceSurfaces.Engineering, "Synthetic exercise plan (simulated)", plan.PlanDigest, status, open);

    internal async Task<WorkspaceDecisionResult> DecideAsync(Caller caller, Guid decisionId, WorkspaceDecisionRequest request,
        CancellationToken cancellation)
    {
        if (caller != owner) throw new ContractException(ErrorCode.Unauthorized);
        if (decisionId != plan.PlanId) throw new ContractException(ErrorCode.NotFound);
        await deciding.WaitAsync(cancellation);
        try
        {
            // A repeated request gets the first answer. Any other request comes too late.
            if (decided is { } done) return done.Request == request ? done.Result : throw new ContractException(ErrorCode.Conflict);
            WorkspaceDecisionResult result;
            switch (request.Action)
            {
                case "approve":
                    var approved = workflow.ApprovePlan(owner, PlanApprovalRecord.Create(owner, plan, clock.GetUtcNow(), PlanApprovalRecord.MaxTtl));
                    // An approved plan is queued even if the operator's connection has gone.
                    await workflow.QueueApprovedPlanAsync(owner, plan.PlanId, approved.Revision, request.IdempotencyKey, CancellationToken.None);
                    result = new(plan.PlanId, "approved", "Placed in the simulated overnight queue. Nothing will run.");
                    break;
                case "reject":
                    workflow.RejectPlan(owner, plan.PlanId, plan.Revision, "Rejected by the operator.");
                    result = new(plan.PlanId, "rejected", "Rejected by the operator.");
                    break;
                default: throw new ContractException(ErrorCode.InvalidInput);
            }
            decided = new(request, result);
            return result;
        }
        finally { deciding.Release(); }
    }

    internal EngineeringPlanSnapshot Plan => workflow.InspectPlan(owner, plan.PlanId)!;
}
