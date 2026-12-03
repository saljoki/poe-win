using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;

namespace Poe.Contracts;

public enum ToolEffect { Read, Write }
public enum PolicyDecision { Denied, WaitingApproval, Permitted }
public sealed record ToolRequest(string ToolId,Guid RoomId,Guid AgentId,Guid TurnId,ImmutableDictionary<string,string> Arguments,
    ToolEffect RequestedEffect,Guid IdempotencyKey) : IContract
{
    public void Validate()
    {
        Check.Code(ToolId); Check.Id(RoomId); Check.Id(AgentId); Check.Id(TurnId); Check.Id(IdempotencyKey);
        Check.Require(Enum.IsDefined(RequestedEffect) && Check.Required(Arguments).Count<=32);
        foreach (var (key,value) in Arguments) { Check.Code(key); Check.Text(value,2048); }
    }
    // Use the wire member order and a sorted argument map. Hash only trusted,
    // validated arguments; never accept a claimed digest from the requester.
    public string ComputeDigest()
    {
        Validate();
        var normalized = new
        {
            SchemaVersion = Wire.Version,
            Data = new { ToolId, RoomId, AgentId, TurnId,
                Arguments = Arguments.ToImmutableSortedDictionary(StringComparer.Ordinal),
                RequestedEffect, IdempotencyKey }
        };
        return Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(normalized,Wire.Options)));
    }
}

// Authenticated by host/IPC. Never deserialize identities from HTTP mutation DTOs.
public sealed record Caller(Guid ActorId);
public sealed record ActionDecision(Guid DecisionId,Guid RoomId,Guid TurnId,Guid IdempotencyKey,
    string RequestSha256,string PolicyVersion,long ExpectedRoomVersion,Guid DecidedBy,DateTimeOffset ExpiresUtc,
    PolicyDecision Decision) : IContract
{
    public void Validate()
    {
        Check.Id(DecisionId); Check.Id(RoomId); Check.Id(TurnId); Check.Id(IdempotencyKey); Check.Id(DecidedBy);
        new ArtifactRef(DecisionId,RequestSha256).Validate();
        Check.Code(PolicyVersion); Check.Utc(ExpiresUtc); Check.Require(ExpectedRoomVersion is >=1 and <=Wire.MaxExactInteger && Enum.IsDefined(Decision));
    }
}
public enum ToolStatus { Success, WaitingApproval, Denied, Failed, Unknown }
public sealed record EffectClaim(ClaimDisposition Disposition, Guid? ClaimToken, ToolResult? PriorResult);
public sealed record ToolResult(ToolStatus Status,string? UntrustedOutput,string DiagnosticCode) : IContract
{
    public void Validate()
    {
        Check.Require(Enum.IsDefined(Status)); Check.Code(DiagnosticCode);
        if (UntrustedOutput!=null) { Check.Require(Status==ToolStatus.Success); Check.Text(UntrustedOutput,65536); }
    }
}
public interface IRoomPolicy
{
    Task<PolicyDecision> AuthorizeTurnAsync(Caller caller,Room room,AgentRegistration agent,TurnRequest request,CancellationToken cancellation);
    Task<PolicyDecision> AuthorizeToolAsync(Caller caller,ToolRequest request,CancellationToken cancellation);
}
public interface IToolBroker
{
    Task<ToolResult> ExecuteAsync(Caller caller,ToolRequest request,CancellationToken cancellation);
}
