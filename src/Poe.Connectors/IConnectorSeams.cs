using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Poe.Contracts;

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
    /// or URL-escaped) without ever exporting raw secret values.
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

public sealed record GatewayExportTransportRequest(
    Guid RequestId,
    string ConnectorId,
    Guid ProjectId,
    string DestinationId,
    string AllowedHost,
    Uri TargetUri,
    Guid ArtifactId,
    string ContentSha256,
    string PayloadUtf8);

public sealed record RawExportTransportResponse(
    bool Succeeded,
    int HttpStatusCode,
    string ActualScheme,
    string ActualHost,
    string ActualPath,
    string? ReceiptId,
    string? ErrorCode = null);

public interface IConnectorTransport
{
    bool IsLiveTransport { get; }

    Task<RawConnectorTransportResponse> ExecuteReadOnlyAsync(
        GatewayTransportRequest request,
        ISecretVaultGateway secretVault,
        CancellationToken cancellationToken);

    Task<RawExportTransportResponse> ExecuteExportAsync(
        GatewayExportTransportRequest request,
        ISecretVaultGateway secretVault,
        CancellationToken cancellationToken);
}

/// <summary>
/// Offline fixture vault that holds synthetic credentials strictly inside the trusted gateway seam.
/// Never prints, returns, or injects credentials into prompts or results.
/// </summary>
public sealed class FixtureSecretVaultGateway : ISecretVaultGateway
{
    readonly object gate = new();
    readonly Dictionary<(string ConnectorId, Guid ProjectId), string> credentials = new();
    readonly HashSet<string> secretRepresentations = new(StringComparer.Ordinal);
    int attachCalls;
    int deniedHostMismatchCalls;

    public int AttachCalls { get { lock (gate) return attachCalls; } }
    public int DeniedHostMismatchCalls { get { lock (gate) return deniedHostMismatchCalls; } }

    public void RegisterSyntheticCredential(string connectorId, Guid projectId, string syntheticToken)
    {
        if (string.IsNullOrWhiteSpace(connectorId) || projectId == Guid.Empty || string.IsNullOrWhiteSpace(syntheticToken))
            throw new ContractException(ErrorCode.InvalidInput);
        lock (gate)
        {
            credentials[(connectorId, projectId)] = syntheticToken;
            secretRepresentations.Add(syntheticToken);
            secretRepresentations.Add(Convert.ToBase64String(Encoding.UTF8.GetBytes(syntheticToken)));
            secretRepresentations.Add(Uri.EscapeDataString(syntheticToken));
        }
    }

    public bool TryAttachOfficialAuth(
        string connectorId,
        Guid projectId,
        Uri targetUri,
        string expectedAllowedHost,
        IDictionary<string, string> outboundHeaders,
        out string diagnosticCode)
    {
        ArgumentNullException.ThrowIfNull(targetUri);
        ArgumentNullException.ThrowIfNull(outboundHeaders);

        try
        {
            ConnectorValidation.ValidateCanonicalExternalHost(expectedAllowedHost);
        }
        catch (ContractException)
        {
            lock (gate) { deniedHostMismatchCalls++; }
            diagnosticCode = "vault.destination_invalid";
            return false;
        }

        lock (gate)
        {
            if (!targetUri.IsAbsoluteUri ||
                !string.Equals(targetUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
                targetUri.Port != 443 ||
                !string.Equals(targetUri.Host, expectedAllowedHost, StringComparison.OrdinalIgnoreCase) ||
                !string.IsNullOrEmpty(targetUri.UserInfo))
            {
                deniedHostMismatchCalls++;
                diagnosticCode = "vault.destination_mismatch";
                return false;
            }

            if (!credentials.TryGetValue((connectorId, projectId), out var token))
            {
                diagnosticCode = "vault.credential_missing";
                return false;
            }

            outboundHeaders["Authorization"] = $"Bearer {token}";
            attachCalls++;
            diagnosticCode = "vault.attached";
            return true;
        }
    }

    public bool ContainsVaultSecret(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        lock (gate)
        {
            foreach (var rep in secretRepresentations)
            {
                if (text.Contains(rep, StringComparison.Ordinal))
                    return true;
            }
            return false;
        }
    }
}

public sealed record FixtureGitHubItem(
    int Number,
    string Title,
    string State,
    string Summary);

public sealed record FixtureTransportBehavior(
    bool ThrowNetworkError = false,
    bool ThrowTimeout = false,
    bool ReturnRateLimited = false,
    bool ReturnServerError = false,
    string? OverrideActualHost = null,
    string? OverrideActualScheme = null,
    string? OverrideActualPath = null,
    byte[]? OverrideRawBody = null,
    string? OverrideNextPageCursor = null,
    string? OverrideErrorCode = null,
    string? OverrideExportReceiptId = null,
    Func<GatewayTransportRequest, CancellationToken, Task>? OnBeforeReturnAsync = null,
    Func<GatewayExportTransportRequest, CancellationToken, Task>? OnBeforeExportReturnAsync = null);

/// <summary>
/// Deterministic offline fixture transport for GitHub read-only metadata and controlled exports.
/// Never opens sockets or performs live network calls.
/// </summary>
public sealed class FixtureGitHubMetadataTransport : IConnectorTransport
{
    readonly object gate = new();
    readonly Dictionary<(string Repo, string Resource), ImmutableArray<FixtureGitHubItem>> catalog = new();
    readonly List<GatewayTransportRequest> recordedQueries = [];
    readonly List<GatewayExportTransportRequest> recordedExports = [];
    readonly List<string> recordedAuthHeadersSeenInsideTransport = [];

    public bool IsLiveTransport { get; init; } = false;
    public FixtureTransportBehavior Behavior { get; set; } = new();

    public int QueryCallCount { get { lock (gate) return recordedQueries.Count; } }
    public int ExportCallCount { get { lock (gate) return recordedExports.Count; } }
    public ImmutableArray<GatewayTransportRequest> RecordedQueries { get { lock (gate) return [.. recordedQueries]; } }
    public ImmutableArray<GatewayExportTransportRequest> RecordedExports { get { lock (gate) return [.. recordedExports]; } }
    public int AuthHeaderAttachmentCount { get { lock (gate) return recordedAuthHeadersSeenInsideTransport.Count; } }

    public void Seed(string canonicalRepo, string resource, params FixtureGitHubItem[] items)
    {
        lock (gate)
        {
            catalog[(canonicalRepo.ToLowerInvariant(), resource)] = [.. items];
        }
    }

    public async Task<RawConnectorTransportResponse> ExecuteReadOnlyAsync(
        GatewayTransportRequest request,
        ISecretVaultGateway secretVault,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(secretVault);

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!secretVault.TryAttachOfficialAuth(
            request.ConnectorId,
            request.ProjectId,
            request.TargetUri,
            request.AllowedHost,
            headers,
            out var vaultDiag))
        {
            return new RawConnectorTransportResponse(
                Succeeded: false,
                HttpStatusCode: 401,
                ActualScheme: request.TargetUri.Scheme,
                ActualHost: request.TargetUri.Host,
                ActualPath: request.TargetUri.AbsolutePath,
                RawBodyUtf8: [],
                NextPageCursor: null,
                ErrorCode: vaultDiag);
        }

        var behavior = Behavior;
        lock (gate)
        {
            recordedQueries.Add(request);
            if (headers.TryGetValue("Authorization", out var authHeader))
                recordedAuthHeadersSeenInsideTransport.Add($"present:{authHeader.Length}");
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (behavior.OnBeforeReturnAsync is not null)
            await behavior.OnBeforeReturnAsync(request, cancellationToken).ConfigureAwait(false);

        if (behavior.ThrowTimeout)
            throw new TimeoutException("Simulated upstream timeout.");
        if (behavior.ThrowNetworkError)
            throw new HttpRequestException("Simulated upstream network failure.");
        if (behavior.ReturnRateLimited)
        {
            return new RawConnectorTransportResponse(
                false, 429,
                behavior.OverrideActualScheme ?? request.TargetUri.Scheme,
                behavior.OverrideActualHost ?? request.TargetUri.Host,
                behavior.OverrideActualPath ?? request.TargetUri.AbsolutePath,
                Encoding.UTF8.GetBytes("{\"message\":\"API rate limit exceeded\"}"),
                null,
                behavior.OverrideErrorCode ?? "upstream.rate_limited");
        }
        if (behavior.ReturnServerError)
        {
            return new RawConnectorTransportResponse(
                false, 502,
                behavior.OverrideActualScheme ?? request.TargetUri.Scheme,
                behavior.OverrideActualHost ?? request.TargetUri.Host,
                behavior.OverrideActualPath ?? request.TargetUri.AbsolutePath,
                Encoding.UTF8.GetBytes("{\"message\":\"Bad gateway\"}"),
                null,
                behavior.OverrideErrorCode ?? "upstream.server_error");
        }

        string actualScheme = behavior.OverrideActualScheme ?? request.TargetUri.Scheme;
        string actualHost = behavior.OverrideActualHost ?? request.TargetUri.Host;
        string actualPath = behavior.OverrideActualPath ?? request.TargetUri.AbsolutePath;

        if (behavior.OverrideRawBody is not null)
        {
            return new RawConnectorTransportResponse(
                true, 200, actualScheme, actualHost, actualPath, behavior.OverrideRawBody, behavior.OverrideNextPageCursor);
        }

        // Parse /{prefix}/{owner}/{repo}/{resource}
        string[] segs = request.TargetUri.AbsolutePath.Trim('/').Split('/');
        string repo = segs.Length >= 3 ? $"{segs[1]}/{segs[2]}".ToLowerInvariant() : string.Empty;
        string resource = segs.Length >= 4 ? segs[3] : "metadata";

        ImmutableArray<FixtureGitHubItem> items;
        lock (gate)
        {
            items = catalog.TryGetValue((repo, resource), out var found)
                ? found
                : [new FixtureGitHubItem(1, $"{repo}:{resource}", "open", "Default synthetic metadata record.")];
        }

        int offset = 0;
        if (request.PageCursor is not null &&
            request.PageCursor.StartsWith("page:", StringComparison.Ordinal) &&
            int.TryParse(request.PageCursor["page:".Length..], NumberStyles.None, CultureInfo.InvariantCulture, out int parsedOffset) &&
            parsedOffset >= 0)
        {
            offset = parsedOffset;
        }

        var slice = items.Skip(offset).Take(request.PageSize).ToArray();
        string? nextCursor = behavior.OverrideNextPageCursor ?? (offset + slice.Length < items.Length
            ? $"page:{offset + slice.Length}"
            : null);

        byte[] body = JsonSerializer.SerializeToUtf8Bytes(new
        {
            repository = repo,
            resource,
            count = slice.Length,
            items = slice
        });

        return new RawConnectorTransportResponse(
            true, 200, actualScheme, actualHost, actualPath, body, nextCursor);
    }

    public async Task<RawExportTransportResponse> ExecuteExportAsync(
        GatewayExportTransportRequest request,
        ISecretVaultGateway secretVault,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(secretVault);

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!secretVault.TryAttachOfficialAuth(
            request.ConnectorId,
            request.ProjectId,
            request.TargetUri,
            request.AllowedHost,
            headers,
            out var vaultDiag))
        {
            return new RawExportTransportResponse(
                false, 401,
                request.TargetUri.Scheme, request.TargetUri.Host, request.TargetUri.AbsolutePath,
                null, vaultDiag);
        }

        var behavior = Behavior;
        lock (gate)
        {
            recordedExports.Add(request);
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (behavior.OnBeforeExportReturnAsync is not null)
            await behavior.OnBeforeExportReturnAsync(request, cancellationToken).ConfigureAwait(false);

        if (behavior.ThrowTimeout)
            throw new TimeoutException("Simulated export timeout.");
        if (behavior.ThrowNetworkError)
            throw new HttpRequestException("Simulated export network failure.");

        string actualScheme = behavior.OverrideActualScheme ?? request.TargetUri.Scheme;
        string actualHost = behavior.OverrideActualHost ?? request.TargetUri.Host;
        string actualPath = behavior.OverrideActualPath ?? request.TargetUri.AbsolutePath;

        string receipt = behavior.OverrideExportReceiptId ??
            "exp_" + Convert.ToHexStringLower(SHA256.HashData(
                Encoding.UTF8.GetBytes($"{request.RequestId:D}:{request.ContentSha256}")))[..16];

        return new RawExportTransportResponse(true, 201, actualScheme, actualHost, actualPath, receipt);
    }
}
