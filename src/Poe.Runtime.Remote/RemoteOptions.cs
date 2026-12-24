using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Poe.Contracts;
using Poe.Contracts.V2;
using Poe.Policy;

namespace Poe.Runtime.Remote;

/// <summary>One agent a worker may run, with the exact provider and model the operator enrolled.</summary>
public sealed record RemoteAgent(Guid AgentId, Guid ProviderId, string ModelId);

/// <summary>One revision of a worker's enrolment. Everything but <see cref="Enabled"/> and <see cref="Revoked"/> is fixed for
/// the life of the revision, and a revoked revision never comes back.</summary>
public sealed record WorkerEnrollment(Guid WorkerId, long Revision, string CertificateSha256, ImmutableArray<RemoteAgent> Agents,
    ImmutableArray<Capability> Capabilities, bool Enabled, bool Revoked);

/// <summary>The host's durable record of one attempt. A null status is still open.</summary>
public sealed record RemoteAttempt(Guid AttemptId, Guid WorkerId, long EnrollmentRevision, Guid RoomId, Guid TurnId, Guid AgentId,
    Guid ClaimToken, string RequestSha256, long GrantRevision, DateTimeOffset IssuedUtc, DateTimeOffset ExpiresUtc, TurnStatus? Status, string? Code);

/// <summary>The worker's durable record of one run. A null status is still running.</summary>
public sealed record RemoteRun(Guid AttemptId, Guid RoomId, Guid TurnId, DateTimeOffset ExpiresUtc, TurnStatus? Status, string? Code);

/// <summary>What the host is about to let one worker do, for the policy decision. <see cref="Capability"/> is the policy code the
/// turn needs, and the decision must grant it.</summary>
public sealed record RemoteTurnScope(Guid WorkerId, long EnrollmentRevision, Guid RoomId, Guid TurnId, Guid AgentId, Guid ClaimToken,
    string RequestSha256, WorkBudget Budget, DateTimeOffset ExpiresUtc, string Capability);

/// <summary>The host's own authority over a turn. Both answers come from protected host state, never from a peer. They are
/// asked before the attempt is recorded and again before an answer is published.</summary>
public interface IRemoteTurnAuthority
{
    /// <summary>The token of the live claim this exact request runs under, or null when the host holds none.</summary>
    Guid? ClaimToken(TurnRequest request);
    /// <summary>The policy decision for this scope, normally <see cref="IPolicyEngine.AuthorizeTurn"/>'s own answer.</summary>
    PolicyEvaluation Authorize(RemoteTurnScope scope);
}

/// <summary>Bounds for either side. The defaults suit the two-machine pilot; the ceilings are fixed here.</summary>
public sealed record RemoteLimits
{
    /// <summary>Connections the host holds, those still authenticating included.</summary>
    public int MaxConnections { get; init; } = 4;
    /// <summary>Open attempts across every worker.</summary>
    public int MaxInFlight { get; init; } = 4;
    /// <summary>Open attempts on one worker; on the worker, provider runs that have not ended.</summary>
    public int MaxInFlightPerWorker { get; init; } = 1;
    /// <summary>Attempts or runs kept in the database.</summary>
    public int MaxHistory { get; init; } = 1024;
    /// <summary>One encoded result, frame header excluded.</summary>
    public int MaxResultBytes { get; init; } = 64 * 1024;
    /// <summary>TLS and both greetings together.</summary>
    public TimeSpan Handshake { get; init; } = TimeSpan.FromSeconds(10);
    /// <summary>The longest wait for one complete frame. Never under three beats, so the two sides may differ.</summary>
    public TimeSpan Idle { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan Write { get; init; } = TimeSpan.FromSeconds(10);
    /// <summary>How long a worker waits for its provider to confirm a stop. The host waits this and one write longer.</summary>
    public TimeSpan StopGrace { get; init; } = TimeSpan.FromSeconds(15);
    /// <summary>How far ahead of the worker's clock a grant may have been issued.</summary>
    public TimeSpan ClockSkew { get; init; } = TimeSpan.FromSeconds(30);

    // Fixed, not set: a beat tied to the sender's own idle limit would be too slow for a peer with a shorter one.
    internal static readonly TimeSpan Beat = TimeSpan.FromSeconds(10);

    internal void Validate()
    {
        static bool Time(TimeSpan value, int seconds) => value > TimeSpan.Zero && value <= TimeSpan.FromSeconds(seconds);
        if (MaxConnections is < 1 or > 32 || MaxInFlight is < 1 or > 32 || MaxInFlightPerWorker < 1 || MaxInFlightPerWorker > MaxInFlight ||
            MaxHistory is < 1 or > 65536 || MaxResultBytes is < 1024 or > 256 * 1024 ||
            !Time(Handshake, 60) || !Time(Idle, 300) || Idle < 3 * Beat || !Time(Write, 60) || !Time(StopGrace, 120) || !Time(ClockSkew, 120))
            throw new ArgumentOutOfRangeException(nameof(RemoteLimits));
    }
}

public sealed record RemoteHostOptions(string DatabasePath, X509Certificate2 Certificate, IRemoteTurnAuthority Authority,
    Func<string, bool> ContainsCredential, WorkBudget Budget)
{
    /// <summary>Off unless the operator turns it on. While off, nothing is opened, accepted or dispatched.</summary>
    public bool Enabled { get; init; }
    public RemoteLimits Limits { get; init; } = new();
    public TimeProvider Clock { get; init; } = TimeProvider.System;
}

public sealed record RemoteWorkerOptions(string DatabasePath, X509Certificate2 Certificate, string HostCertificateSha256, Guid WorkerId,
    long EnrollmentRevision, Func<string, bool> ContainsCredential, WorkBudget Ceiling)
{
    /// <summary>Off unless the operator turns it on. While off, nothing is opened and no connection is used.</summary>
    public bool Enabled { get; init; }
    public RemoteLimits Limits { get; init; } = new();
    public TimeProvider Clock { get; init; } = TimeProvider.System;
}

public static class RemoteIdentity
{
    /// <summary>The value to enrol or pin: SHA-256 of the exact leaf certificate, in lowercase hexadecimal.</summary>
    public static string Pin(X509Certificate2 certificate) => Convert.ToHexStringLower(SHA256.HashData(certificate.RawData));

    internal static bool IsSha256(string? value) =>
        value is { Length: 64 } && value.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f');

    // The pilot runs text turns only: no tools, no session and no streaming over the connection.
    internal static bool TextOnly(ImmutableArray<Capability> capabilities) =>
        !capabilities.IsDefault && capabilities.Length <= 1 && capabilities.All(c => c == Capability.StructuredResponse);

    internal static bool TextOnly(WorkBudget? budget)
    {
        if (budget is not { MaxToolCalls: 0 }) return false;
        try { budget.Validate(); return true; }
        catch (ContractException) { return false; }
    }

    // A screen that fails has not cleared the text.
    internal static bool Sensitive(Func<string, bool> screen, IEnumerable<string?> texts)
    {
        try { return texts.Any(text => text is not null && screen(text)); }
        catch (Exception e) when (e is not OutOfMemoryException) { return true; }
    }
}
