using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Poe.Collaboration.Channels;
using Poe.Contracts;

namespace Poe.Connectors;

/// <summary>
/// C22 <see cref="IReadConnector"/> implementation for the C32 GitHub read-only metadata connector,
/// plugging directly into <see cref="ConnectorRegistry"/> with C22's exact bounds (<=8 sources, <=20 items,
/// <=4096 bytes/item), strict host/path verification, vault secret isolation, and forbidden-repository enforcement.
/// </summary>
public sealed class GitHubMetadataReadConnector : IReadConnector
{
    readonly Guid projectId;
    readonly string resource;
    readonly IConnectorTransport transport;
    readonly ISecretVaultGateway secretVault;
    readonly bool allowLive;
    readonly TimeProvider clock;
    readonly ImmutableDictionary<string, string> sourceToCanonicalRepo;

    public Collaboration.Channels.ConnectorDescriptor Descriptor { get; }

    public GitHubMetadataReadConnector(
        Guid projectId,
        string connectorId,
        IEnumerable<string> repositories,
        IConnectorTransport transport,
        ISecretVaultGateway secretVault,
        string resource = "issues",
        int maxItems = Collaboration.Channels.ConnectorDescriptor.ItemCeiling,
        int maxItemBytes = Collaboration.Channels.ConnectorDescriptor.ItemBytesCeiling,
        bool allowLive = false,
        TimeProvider? clock = null)
    {
        if (projectId == Guid.Empty) throw new ContractException(ErrorCode.InvalidInput);
        ArgumentNullException.ThrowIfNull(repositories);
        this.transport = transport ?? throw new ArgumentNullException(nameof(transport));
        this.secretVault = secretVault ?? throw new ArgumentNullException(nameof(secretVault));
        this.projectId = projectId;
        this.allowLive = allowLive;
        this.clock = clock ?? TimeProvider.System;

        if (resource is not ("metadata" or "issues" or "pulls" or "releases"))
            throw new ContractException(ErrorCode.InvalidInput);
        this.resource = resource;

        if (maxItems is < 1 or > Collaboration.Channels.ConnectorDescriptor.ItemCeiling ||
            maxItemBytes is < 1 or > Collaboration.Channels.ConnectorDescriptor.ItemBytesCeiling)
            throw new ContractException(ErrorCode.InvalidInput);

        var mapping = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
        var sourceNames = ImmutableArray.CreateBuilder<string>();
        foreach (var rawRepo in repositories)
        {
            if (!ConnectorValidation.TryCanonicalizeRepository(rawRepo, out var canonical) ||
                ConnectorValidation.IsForbiddenRepository(canonical, default))
                throw new ContractException(ErrorCode.Denied);

            // C22 source names allow [A-Za-z0-9._-]; map "owner/repo" to deterministic "owner.repo".
            string sourceId = canonical.Replace('/', '.');
            if (!mapping.TryAdd(sourceId, canonical))
                throw new ContractException(ErrorCode.InvalidInput);
            sourceNames.Add(sourceId);
        }

        if (sourceNames.Count is < 1 or > Collaboration.Channels.ConnectorDescriptor.MaxSources)
            throw new ContractException(ErrorCode.InvalidInput);

        sourceToCanonicalRepo = mapping.ToImmutable();
        Descriptor = new Collaboration.Channels.ConnectorDescriptor(
            ConnectorId: connectorId,
            Kind: "github_readonly_metadata",
            Version: 1,
            Sources: sourceNames.ToImmutable(),
            MaxItems: maxItems,
            MaxItemBytes: maxItemBytes);
    }

    public async Task<IReadOnlyList<ConnectorItem>> ReadAsync(string sourceId, int limit, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (transport.IsLiveTransport && !allowLive)
            throw new ContractException(ErrorCode.Denied);

        if (string.IsNullOrEmpty(sourceId) || !sourceToCanonicalRepo.TryGetValue(sourceId, out var canonicalRepo))
            throw new ContractException(ErrorCode.Denied);

        int boundedLimit = Math.Clamp(limit, 1, Descriptor.MaxItems);
        string expectedPath = $"/repos/{canonicalRepo}/{resource}";
        var targetUri = new Uri($"https://{DefaultConnectorCatalog.GitHubApiHost}{expectedPath}");
        string requiredScope = ConnectorValidation.RequiredScopeForResource(resource);

        var raw = await transport.ExecuteReadOnlyAsync(
            new GatewayTransportRequest(
                RequestId: Guid.NewGuid(),
                ConnectorId: Descriptor.ConnectorId,
                ProjectId: projectId,
                AllowedHost: DefaultConnectorCatalog.GitHubApiHost,
                TargetUri: targetUri,
                RequiredScope: requiredScope,
                PageSize: boundedLimit,
                PageCursor: null,
                Filters: ImmutableDictionary<string, string>.Empty),
            secretVault,
            cancellation).ConfigureAwait(false);

        if (raw is null || !raw.Succeeded ||
            !string.Equals(raw.ActualScheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(raw.ActualHost, DefaultConnectorCatalog.GitHubApiHost, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(raw.ActualPath, expectedPath, StringComparison.OrdinalIgnoreCase))
        {
            throw new ContractException(ErrorCode.Denied);
        }

        if (raw.RawBodyUtf8 is not { Length: <= ConnectorFeatureOptions.AbsoluteMaxRawTransportBytes } bytes)
            throw new ContractException(ErrorCode.Denied);
        string body = new UTF8Encoding(false, true).GetString(bytes);
        if (ConnectorSanitizer.ContainsSecretOrVault(body, secretVault))
            throw new ContractException(ErrorCode.Denied);

        using var doc = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 16 });
        if (!doc.RootElement.TryGetProperty("items", out var itemsEl) || itemsEl.ValueKind != JsonValueKind.Array)
            throw new ContractException(ErrorCode.InvalidInput);

        if (itemsEl.GetArrayLength() > boundedLimit)
            throw new ContractException(ErrorCode.Denied);

        var now = clock.GetUtcNow().ToUniversalTime();
        var results = new List<ConnectorItem>(itemsEl.GetArrayLength());
        int idx = 0;
        foreach (var item in itemsEl.EnumerateArray())
        {
            idx++;
            string itemId = item.TryGetProperty("number", out var numEl) && numEl.ValueKind == JsonValueKind.Number
                ? $"{resource}-{numEl.GetInt64().ToString(CultureInfo.InvariantCulture)}"
                : $"{resource}-{idx.ToString(CultureInfo.InvariantCulture)}";

            string title = item.TryGetProperty("title", out var tEl) && tEl.ValueKind == JsonValueKind.String ? tEl.GetString() ?? "" : "";
            string state = item.TryGetProperty("state", out var sEl) && sEl.ValueKind == JsonValueKind.String ? sEl.GetString() ?? "" : "";
            string summary = item.TryGetProperty("summary", out var sumEl) && sumEl.ValueKind == JsonValueKind.String ? sumEl.GetString() ?? "" : "";
            string text = ConnectorSanitizer.SanitizeUntrustedText($"[{state}] {title}: {summary}");
            if (ConnectorSanitizer.ContainsSecretOrVault(text, secretVault))
                continue;

            byte[] utf8 = Encoding.UTF8.GetBytes(text);
            if (utf8.Length > Descriptor.MaxItemBytes)
                text = TruncateUtf8(text, Descriptor.MaxItemBytes);

            results.Add(new ConnectorItem(sourceId, itemId, now, text));
        }

        return results;
    }

    static string TruncateUtf8(string value, int maxBytes)
    {
        var sb = new StringBuilder(Math.Min(value.Length, maxBytes));
        int used = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            int len = rune.Utf8SequenceLength;
            if (used + len > maxBytes) break;
            sb.Append(rune.ToString());
            used += len;
        }
        return sb.ToString();
    }
}
