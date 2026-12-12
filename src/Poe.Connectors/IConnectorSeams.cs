using System.Collections.Immutable;

namespace Poe.Connectors;

/// <summary>
/// Trusted-gateway credential seam. Secrets remain strictly inside the gateway transport layer
/// and are never exposed to prompts, model inputs, tool arguments, results, or diagnostics.
/// </summary>
public interface ISecretVaultGateway
{
    bool TryAttachOfficialAuth(
        string connectorId,
        Guid projectId,
        Uri targetUri,
        string expectedAllowedHost,
        IDictionary<string, string> outboundHeaders,
        out string diagnosticCode);

    /// <summary>
    /// Scans untrusted text inside the trusted gateway for any stored vault secret (raw, Base64,
    /// URL-escaped, or hex-encoded) without ever exporting raw secret values.
    /// </summary>
    bool ContainsVaultSecret(string text);
}

public sealed record GatewayTransportRequest(
    Guid RequestId,
    string ConnectorId,
    Guid ProjectId,
    string AllowedHost,
    Uri TargetUri,
    string RequiredScope,
    int PageSize,
    string? PageCursor,
    ImmutableDictionary<string, string> Filters);

public sealed record RawConnectorTransportResponse(
    bool Succeeded,
    int HttpStatusCode,
    string ActualScheme,
    string ActualHost,
    string ActualPath,
    byte[] RawBodyUtf8,
    string? NextPageCursor,
    string? ErrorCode = null);

/// <summary>
/// Read-only external connector transport seam. Write/export transports are excluded from C32 initial scope.
/// </summary>
public interface IConnectorTransport
{
    bool IsLiveTransport { get; }

    Task<RawConnectorTransportResponse> ExecuteReadOnlyAsync(
        GatewayTransportRequest request,
        ISecretVaultGateway secretVault,
        CancellationToken cancellationToken);
}
