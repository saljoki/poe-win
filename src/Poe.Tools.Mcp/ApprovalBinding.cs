using Poe.Contracts;

namespace Poe.Tools.Mcp;

// This pure comparison is for the future approval protocol. It cannot grant, claim
// or execute any effect. C02 owns atomic consumption and C05 rechecks live policy.
public static class ApprovalBinding
{
    public static bool Matches(TurnBinding approved,TurnBinding current,ToolRequest request,ActionDecision decision,
        Guid verifiedOperator,long currentRoomVersion,DateTimeOffset now)
    {
        request.Validate(); decision.Validate();
        return approved==current && request.RequestedEffect==ToolEffect.Write && decision.Decision==PolicyDecision.Permitted &&
            current.RoomId==request.RoomId && current.AgentId==request.AgentId && current.TurnId==request.TurnId &&
            decision.RoomId==request.RoomId && decision.TurnId==request.TurnId && decision.IdempotencyKey==request.IdempotencyKey &&
            decision.DecidedBy==verifiedOperator && current.PolicyVersion==decision.PolicyVersion &&
            currentRoomVersion==decision.ExpectedRoomVersion+1 && now<decision.ExpiresUtc && decision.RequestSha256==request.ComputeDigest();
    }
}
