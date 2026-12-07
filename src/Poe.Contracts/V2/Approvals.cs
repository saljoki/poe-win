using System.Text.Json.Serialization;
using System.Collections.Immutable;

namespace Poe.Contracts.V2;

// What an approval is about. Binding the agent's identity digest and every revision means an approval given for one
// enrollment, grant, policy or room version cannot authorize another.
public sealed record ApprovalSubject(Guid RoomId, Guid TurnId, string AgentIdentityDigest, string RequestDigest, string PolicyVersion,
    long GrantRevision, long EnrollmentRevision, long ExpectedRoomVersion) : IContract
{
    public void Validate()
    {
        Check.Id(RoomId); Check.Id(TurnId); Digest.Hex(AgentIdentityDigest); Digest.Hex(RequestDigest); Check.Code(PolicyVersion);
        Check.Require(GrantRevision is >= 1 and <= Wire.MaxExactInteger && EnrollmentRevision is >= 1 and <= Wire.MaxExactInteger &&
            ExpectedRoomVersion is >= 1 and <= Wire.MaxExactInteger);
    }
    public string ComputeDigest() { Validate(); return Digest.Of("approval-subject", this); }
}

public sealed record ApprovalV2(Guid DecisionId, string SubjectDigest, Guid DecidedBy, DateTimeOffset ExpiresUtc, PolicyDecision Decision) : IContractV2
{
    [JsonIgnore] public ImmutableArray<string> Requires => [];
    public void Validate() { Check.Id(DecisionId); Digest.Hex(SubjectDigest); Check.Id(DecidedBy); Check.Utc(ExpiresUtc); Check.Require(Enum.IsDefined(Decision)); }
}

public static class Approvals
{
    // Throws StaleRevision when the subject has moved since the decision (a new enrollment, grant, policy, request or
    // room version), Denied when the decision is not Permitted or has expired. Recompute current from trusted state;
    // never accept a digest supplied by the requester.
    public static void Check(ApprovalV2 approval, ApprovalSubject current, DateTimeOffset now)
    {
        approval.Validate();
        if (approval.SubjectDigest != current.ComputeDigest()) throw new ContractException(ErrorCode.StaleRevision);
        if (approval.Decision != PolicyDecision.Permitted || approval.ExpiresUtc <= now) throw new ContractException(ErrorCode.Denied);
    }
}
