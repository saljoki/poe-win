using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Poe.Contracts;

namespace Poe.Providers.Additional;

// In-process host contracts. None of these types is accepted from a room or a provider.
public sealed record OllamaPeer(string OwnerSid, int ProcessId, long ProcessCreationTicks, string ImageSha256);
public sealed record OllamaInstallation(Guid EnrollmentId, long Revision, AgentRegistration Agent, OllamaPeer Peer,
    string BrokerSid, string IsolationPolicySha256, string ModelSha256, string LicenseSha256, int ContextTokens,
    int TemplateReserve)
{
    // Use the adapter's full offline preparation before granting or charging a dispatch.
    public bool AcceptsPrompt(TurnRequest turn, int outputTokens, Func<TurnRequest, string> render, Func<string, bool> screen) =>
        OllamaChat.Prepare(turn, ContextTokens, TemplateReserve, outputTokens, render, screen, out _) is null;

    public bool Allows(AgentRegistration expected)
    {
        static bool Digest(string? value) => value is { Length: 64 } && value.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f');
        static bool Account(string? value) => value is { Length: <= 128 } && Regex.IsMatch(value,
            @"\AS-1-5-21-(?:[0-9]{1,10}-){3}[0-9]{1,10}\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
        return EnrollmentId != Guid.Empty && Revision is > 0 and <= Wire.MaxExactInteger &&
            expected.Enabled && expected.PolicyStatus == Entitlement.Permitted && expected.ExecutionProfile == "local.ollama" &&
            Agent is not null && Agent.AgentId == expected.AgentId && Agent.ProviderId == expected.ProviderId &&
            Agent.ModelId == expected.ModelId && Agent.ExecutionProfile == expected.ExecutionProfile &&
            Agent.Enabled && Agent.PolicyStatus == Entitlement.Permitted && Agent.Capabilities is { IsDefault: false, Length: 0 } && expected.Capabilities.IsEmpty &&
            !expected.ModelId.StartsWith("cloud:", StringComparison.Ordinal) && !expected.ModelId.Contains(":cloud-", StringComparison.Ordinal) &&
            !expected.ModelId.EndsWith(":cloud", StringComparison.Ordinal) && !expected.ModelId.EndsWith("-cloud", StringComparison.Ordinal) &&
            expected.ModelId.Length <= 128 && Regex.IsMatch(expected.ModelId,
                @"\A[a-z0-9][a-z0-9_-]{0,62}:[a-z0-9][a-z0-9._-]{0,62}\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking) &&
            Peer is { ProcessId: > 0, ProcessCreationTicks: > 0 } && Account(Peer.OwnerSid) && Account(BrokerSid) &&
            Peer.OwnerSid != BrokerSid && Digest(Peer.ImageSha256) && Digest(IsolationPolicySha256) &&
            Digest(ModelSha256) && Digest(LicenseSha256) && TemplateReserve is >= 128 and <= 4096 &&
            ContextTokens >= LocalProvider.MinimumContextTokens - 128 + TemplateReserve && ContextTokens <= 131072;
    }
}

// The broker obtains these facts independently from the held OS connection, effective daemon process
// configuration, protected weight store and enforced access policy. No claims from GET /api/tags are evidence here.
public sealed record OllamaConnection(Stream Stream, OllamaPeer Peer, string IsolationPolicySha256, string NoCloudSetting,
    ImmutableArray<string> AllowedClientSids, ImmutableArray<string> AllowedOutboundDestinations,
    ImmutableArray<string> ModelWriterSids, string ModelSha256, string LicenseSha256) : IDisposable
{
    internal bool Matches(OllamaInstallation pin) => Stream is { CanRead: true, CanWrite: true } &&
        Peer == pin.Peer && IsolationPolicySha256 == pin.IsolationPolicySha256 && NoCloudSetting == "1" &&
        !AllowedClientSids.IsDefault && AllowedClientSids.AsSpan().SequenceEqual([pin.BrokerSid]) &&
        AllowedOutboundDestinations is { IsDefault: false, Length: 0 } && ModelWriterSids is { IsDefault: false, Length: 0 } &&
        ModelSha256 == pin.ModelSha256 && LicenseSha256 == pin.LicenseSha256;

    public void Dispose() => Stream?.Dispose();
}

// The host reserves an exact claimed turn and quota, before it returns the lease. The host must durably
// prevent replay even after the lease ends. A permit is a snapshot; cancellation also signals revocation.
public sealed record OllamaPermit(Guid EnrollmentId, long Revision, Guid RoomId, Guid TurnId, Guid AgentId,
    Guid ProviderId, string RequestSha256, Classification Classification, int OutputTokens, DateTimeOffset ExpiresUtc)
{
    public static string Digest(TurnRequest authoritativeTurn) =>
        Convert.ToHexStringLower(SHA256.HashData(Wire.Encode(authoritativeTurn)));
}

public interface IOllamaTurnLease : IDisposable
{
    OllamaPermit Permit { get; }
    CancellationToken Revoked { get; }
    // Open exactly one connected private stream. Hold native identity, access policy and weights immutable
    // through Dispose. No redirects, secondary listeners or remote fallback may sit behind this connection.
    Task<OllamaConnection> OpenAsync(CancellationToken cancellation);
}

public interface IOllamaAuthority
{
    // Only current operator-approved enrolled installations may be returned. Reads / reservations are local.
    OllamaInstallation? Resolve(Guid agentId);
    // Inspect the current claim and its output limit without spending quota or opening a connection.
    OllamaPermit? Inspect(Guid enrollmentId, long revision, Guid turnId, string requestSha256);
    // Compare the digest to the authoritative claim before consuming quota. The lease must still match the inspected permit.
    IOllamaTurnLease? TryReserve(Guid enrollmentId, long revision, Guid turnId, string requestSha256);
}
