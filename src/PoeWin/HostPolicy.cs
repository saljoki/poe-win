using Poe.Contracts;
using Poe.Policy;

namespace PoeWin;

// The host's policy decisions. Every engine it asks is made here, so every answer is in the log before anything acts on it.
internal static class HostPolicy
{
    internal const string DecisionFile = "policy-decisions.sqlite";

    // The directory must already be private to the host account.
    internal static SqlitePolicyDecisionLog OpenLog(string directory)
    {
        RoomsPilot.CheckPrivate(new DirectoryInfo(directory));
        return SqlitePolicyDecisionLog.Open(RoomHostFiles.PreparePrivateDatabasePath(directory, DecisionFile));
    }

    // One operator, who also approves, and one project.
    internal static RecordedPolicyEngine Engine(SqlitePolicyDecisionLog decisions, Caller owner, Guid project, string policyVersion,
        IGrantAuthority grants, TimeProvider clock, params DestinationRule[] destinations) =>
        new(new CapabilityPolicyEngine(new(PolicyProfile.V2BoundedExtension, policyVersion, owner.ActorId,
            [new(owner, PrincipalRole.Operator, [project], CanApproveActions: true)], [.. destinations]), grants, clock), decisions, clock);
}
