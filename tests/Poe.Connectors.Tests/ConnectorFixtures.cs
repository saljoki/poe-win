using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Poe.Connectors;
using Poe.Contracts;

namespace Poe.Connectors.Tests;

/// <summary>
/// Offline fixture vault kept strictly inside tests (never shipped in production Poe.Connectors).
/// Detects raw, Base64, URL-escaped, and lowercase/uppercase hex-encoded vault secret representations.
/// </summary>
internal sealed class FixtureSecretVaultGateway : ISecretVaultGateway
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
        byte[] utf8 = Encoding.UTF8.GetBytes(syntheticToken);
        lock (gate)
        {
            credentials[(connectorId, projectId)] = syntheticToken;
            secretRepresentations.Add(syntheticToken);
            secretRepresentations.Add(Convert.ToBase64String(utf8));
            secretRepresentations.Add(Uri.EscapeDataString(syntheticToken));
            secretRepresentations.Add(Convert.ToHexStringLower(utf8));
            secretRepresentations.Add(Convert.ToHexString(utf8));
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

internal sealed record FixtureGitHubItem(
    int Number,
    string Title,
    string State,
    string Summary);

internal sealed record FixtureTransportBehavior(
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
    Func<GatewayTransportRequest, CancellationToken, Task>? OnBeforeReturnAsync = null);

/// <summary>
/// Deterministic offline read-only fixture transport kept strictly in tests.
/// Never opens sockets or performs live network calls.
/// </summary>
internal sealed class FixtureGitHubMetadataTransport : IConnectorTransport
{
    readonly object gate = new();
    readonly Dictionary<(string Repo, string Resource), ImmutableArray<FixtureGitHubItem>> catalog = new();
    readonly List<GatewayTransportRequest> recordedQueries = [];
    readonly List<string> recordedAuthHeadersSeenInsideTransport = [];

    public bool IsLiveTransport { get; init; } = false;
    public FixtureTransportBehavior Behavior { get; set; } = new();

    public int QueryCallCount { get { lock (gate) return recordedQueries.Count; } }
    public ImmutableArray<GatewayTransportRequest> RecordedQueries { get { lock (gate) return [.. recordedQueries]; } }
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
}
