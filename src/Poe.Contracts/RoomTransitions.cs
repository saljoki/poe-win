namespace Poe.Contracts;

public static class RoomReasons
{
    public const string Created = "created";
    public const string OperatorStart = "operatorStart";
    public const string OperatorPause = "operatorPause";
    public const string OperatorCancel = "operatorCancel";
    public const string UsageLimited = "usageLimited";
    public const string AuthRequired = "authRequired";
    public const string TimedOut = "timedOut";
    public const string Denied = "denied";
    public const string HostStopped = "hostStopped";
    public const string TurnUnknown = "turnUnknown";
    public const string TurnFailed = "turnFailed";
    public const string PolicyDenied = "policyDenied";
    public const string ContextBudget = "contextBudget";
    public const string RecoveredUnknown = "recoveredUnknown";
    public const string SynthesisRecorded = "synthesisRecorded";
    public const string TurnPlanFinished = "turnPlanFinished";
    public const string RoomDeadline = "roomDeadline";
    public const string InternalError = "internalError";

    internal static RoomState? ResultingState(string? reason) => reason switch
    {
        Created => RoomState.Draft,
        OperatorStart => RoomState.Running,
        OperatorPause or UsageLimited or AuthRequired or TimedOut or Denied or TurnFailed or PolicyDenied
            or HostStopped or TurnUnknown or ContextBudget or RecoveredUnknown => RoomState.Paused,
        OperatorCancel => RoomState.Cancelled,
        SynthesisRecorded or TurnPlanFinished or RoomDeadline => RoomState.Completed,
        InternalError => RoomState.Failed,
        _ => null
    };
}

// Pure contract rules. The store evaluates them against its locked state and commits atomically.
public static class RoomTransitions
{
    public static bool HoldsSlot(RoomState state) => state is RoomState.Running or RoomState.WaitingApproval;
    private static bool Nonterminal(RoomState state) => state is RoomState.Draft or RoomState.Running
        or RoomState.WaitingApproval or RoomState.Paused;

    public static StateWrite ApplyOperator(RoomState state,RoomAction action,bool hasMessages,bool anotherRoomHoldsSlot)
    {
        switch (action)
        {
            case RoomAction.Start when (state==RoomState.Draft && hasMessages) || state==RoomState.Paused:
                if (anotherRoomHoldsSlot) throw new ContractException(ErrorCode.HostBusy);
                return new(RoomState.Running,RoomReasons.OperatorStart);
            case RoomAction.Pause when HoldsSlot(state):
                return new(RoomState.Paused,RoomReasons.OperatorPause);
            case RoomAction.Cancel when Nonterminal(state):
                return new(RoomState.Cancelled,RoomReasons.OperatorCancel);
            default:
                throw new ContractException(ErrorCode.InvalidState);
        }
    }

    public static void RequirePost(RoomState state)
    {
        if (!Nonterminal(state)) throw new ContractException(ErrorCode.InvalidState);
    }

    public static void RequireClaim(RoomState state)
    {
        if (state!=RoomState.Running) throw new ContractException(ErrorCode.InvalidState);
    }

    public static StateWrite ApplySystem(RoomState state,string reason)
    {
        var next=RoomReasons.ResultingState(Check.Required(reason));
        var allowed=reason switch
        {
            RoomReasons.InternalError => Nonterminal(state),
            RoomReasons.RecoveredUnknown => HoldsSlot(state),
            RoomReasons.OperatorPause => false,
            _ => state==RoomState.Running && next is RoomState.Paused or RoomState.Completed
        };
        if (!allowed || !next.HasValue) throw new ContractException(ErrorCode.InvalidState);
        return new(next.Value,reason);
    }
}
