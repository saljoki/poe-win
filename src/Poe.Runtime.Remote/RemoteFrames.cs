using System.Security.Cryptography;
using Poe.Contracts;
using Poe.Contracts.V2;

namespace Poe.Runtime.Remote;

// The whole protocol. No frame has a field for a credential, a command, a path or an address, and the decoder refuses a
// member it does not know, so there is nowhere to put one.
internal enum FrameKind : byte { WorkerHello = 1, HostHello = 2, Beat = 3, Dispatch = 4, Cancel = 5, Result = 6, Refusal = 7 }

// One permission for one attempt on one worker. The worker checks every field itself.
internal sealed record RemoteGrant(Guid AttemptId, Guid WorkerId, long EnrollmentRevision, Guid RoomId, Guid TurnId, Guid AgentId, Guid ClaimToken,
    string RequestSha256, WorkBudget Budget, DateTimeOffset IssuedUtc, DateTimeOffset ExpiresUtc) : IContract
{
    public void Validate()
    {
        RemoteFrames.Id(AttemptId); RemoteFrames.Id(WorkerId); RemoteFrames.Id(RoomId); RemoteFrames.Id(TurnId); RemoteFrames.Id(AgentId);
        RemoteFrames.Id(ClaimToken); RemoteFrames.Require(EnrollmentRevision is >= 1 and <= Wire.MaxExactInteger && RemoteIdentity.IsSha256(RequestSha256));
        Budget.Validate();
        RemoteFrames.Require(IssuedUtc.Offset == TimeSpan.Zero && ExpiresUtc.Offset == TimeSpan.Zero && IssuedUtc > DateTimeOffset.UnixEpoch && ExpiresUtc > IssuedUtc);
    }

    // Cancellation, refusal and result name the attempt and this digest, so each is tied to every bound field at once.
    internal string Sha256() => RemoteFrames.Sha256(Wire.Encode(this));
}

internal sealed record WorkerHello(Guid WorkerId, long EnrollmentRevision, AgentRegistration Agent, ProviderHealth Health) : IContract
{
    public void Validate()
    {
        RemoteFrames.Id(WorkerId); RemoteFrames.Require(EnrollmentRevision is >= 1 and <= Wire.MaxExactInteger && Enum.IsDefined(Health));
        Agent.Validate();
    }
}

internal sealed record HostHello(Guid WorkerId, long EnrollmentRevision) : IContract
{
    public void Validate() { RemoteFrames.Id(WorkerId); RemoteFrames.Require(EnrollmentRevision is >= 1 and <= Wire.MaxExactInteger); }
}

// Request holds the exact bytes the grant's digest covers, so neither side has to encode it again to compare them.
internal sealed record DispatchFrame(RemoteGrant Grant, byte[] Request) : IContract
{
    public void Validate() { Grant.Validate(); RemoteFrames.Require(Request.Length > 0); }
}

internal sealed record CancelFrame(Guid AttemptId, string GrantSha256) : IContract
{
    public void Validate() { RemoteFrames.Id(AttemptId); RemoteFrames.Require(RemoteIdentity.IsSha256(GrantSha256)); }
}

internal sealed record ResultFrame(Guid AttemptId, string GrantSha256, TurnResult Outcome) : IContract
{
    public void Validate() { RemoteFrames.Id(AttemptId); RemoteFrames.Require(RemoteIdentity.IsSha256(GrantSha256)); Outcome.Validate(); }
}

internal sealed record RefusalFrame(Guid AttemptId, string GrantSha256, string Code) : IContract
{
    public void Validate()
    {
        RemoteFrames.Id(AttemptId); RemoteFrames.Require(RemoteIdentity.IsSha256(GrantSha256) && RemoteCodes.Refusals.Contains(Code));
    }
}

internal static class RemoteFrames
{
    // A context is at most 64 KiB, which is 88 KiB in base64, plus the role and the grant.
    internal const int MaxHello = 4096, MaxDispatch = 128 * 1024, MaxControl = 1024;

    // The longest body each side accepts from the other, by kind; -1 refuses the kind.
    internal static int FromWorker(FrameKind kind, RemoteLimits limits) => kind switch
    {
        FrameKind.Beat => 0, FrameKind.Result => limits.MaxResultBytes, FrameKind.Refusal => MaxControl, _ => -1
    };
    internal static int FromHost(FrameKind kind) => kind switch
    {
        FrameKind.Beat => 0, FrameKind.Dispatch => MaxDispatch, FrameKind.Cancel => MaxControl, _ => -1
    };

    // The contracts' own strict reader: unknown or repeated members, loose enums and non-UTC times are all refused.
    internal static T Decode<T>(byte[] body) where T : IContract
    {
        try { return Wire.Decode<T>(body); }
        catch (ContractException) { throw new RemoteFault(RemoteCodes.FrameInvalid); }
    }

    internal static string Sha256(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    internal static void Id(Guid id) => Require(id != Guid.Empty);
    internal static void Require(bool condition) { if (!condition) throw new ContractException(ErrorCode.InvalidInput); }
}
