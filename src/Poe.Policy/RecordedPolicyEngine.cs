using Poe.Contracts;

namespace Poe.Policy;

// Writes every decision to the log before returning it. A decision that cannot be written is a denial, so nothing is
// allowed without a row that says so. An evaluation that fails is written and returned as a denial too. Policy is not asked
// while the log is busy, so an answer is never older than its row.
public sealed class RecordedPolicyEngine(IPolicyEngine inner, SqlitePolicyDecisionLog log, TimeProvider clock) : IPolicyEngine
{
    public const string Unrecorded = "policy.decision_unrecorded", Failed = "policy.evaluation_failed";

    public PolicyProfile Profile => inner.Profile;
    public string ActivePolicyVersion => inner.ActivePolicyVersion;

    public PolicyEvaluation AuthorizeTurn(TurnAuthorizationRequest request) => Record(PolicyDecisionKind.Turn,
        request?.Caller, request?.RoomId, request?.TurnId, request?.AgentPin?.AgentId, () => inner.AuthorizeTurn(request!));
    public PolicyEvaluation AuthorizeTool(ToolAuthorizationRequest request) => Record(PolicyDecisionKind.Tool,
        request?.Caller, request?.RoomId, request?.TurnId, request?.AgentPin?.AgentId, () => inner.AuthorizeTool(request!));
    public PolicyEvaluation AuthorizeMemory(MemoryAuthorizationRequest request) => Record(PolicyDecisionKind.Memory,
        request?.Caller, request?.RoomId, request?.TurnId, request?.AgentPin?.AgentId, () => inner.AuthorizeMemory(request!));
    // The agent of a delegation is the one that asks to delegate.
    public PolicyEvaluation AuthorizeDelegation(DelegationAuthorizationRequest request) => Record(PolicyDecisionKind.Delegation,
        request?.Caller, request?.RoomId, request?.TurnId, request?.DelegatorPin?.AgentId, () => inner.AuthorizeDelegation(request!));
    public PolicyEvaluation AuthorizeSession(SessionAuthorizationRequest request) => Record(PolicyDecisionKind.Session,
        request?.Caller, request?.RoomId, request?.TurnId, request?.AgentPin?.AgentId, () => inner.AuthorizeSession(request!));
    public PolicyEvaluation AuthorizeExport(ExportAuthorizationRequest request) => Record(PolicyDecisionKind.Export,
        request?.Caller, request?.StoredOrigin?.RoomId, request?.StoredOrigin?.TurnId, request?.AgentPin?.AgentId, () => inner.AuthorizeExport(request!));
    public PolicyEvaluation AuthorizeEgress(EgressAuthorizationRequest request) => Record(PolicyDecisionKind.Egress,
        request?.Caller, request?.RoomId, request?.TurnId, request?.AgentPin?.AgentId, () => inner.AuthorizeEgress(request!));

    // For an approval that the host checks itself. AuthorizeTool and AuthorizeExport check their own.
    public PolicyEvaluation VerifyApproval(Caller caller, Guid agentId, ApprovalRecord? approval, ApprovalSubject subject,
        Guid approver, long grantRevision) => Record(PolicyDecisionKind.Approval, caller, subject?.RoomId, subject?.TurnId, agentId,
            () => PolicyApprovals.Verify(approval, subject!, clock.GetUtcNow(), approver, grantRevision));

    PolicyEvaluation Record(PolicyDecisionKind kind, Caller? caller, Guid? room, Guid? turn, Guid? agent, Func<PolicyEvaluation> evaluate)
    {
        PolicyEvaluation Evaluate()
        {
            try { return evaluate(); }
            catch (Exception e) when (e is not OutOfMemoryException) { return PolicyEvaluation.Deny(PolicyOutcome.Denied, Failed); }
        }
        try { return log.Record(kind, ActivePolicyVersion, caller?.ActorId, room, turn, agent, clock, Evaluate); }
        catch (Exception e) when (e is not OutOfMemoryException) { return PolicyEvaluation.Deny(PolicyOutcome.Denied, Unrecorded); }
    }
}
