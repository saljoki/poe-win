using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Poe.Contracts.V2;

namespace Poe.Collaboration.Channels;

// What an external read connector may read: a fixed list of named sources (one chat, feed or document set each), never a
// whole account, and at most MaxItems bounded items per read. The owner approves the digest of exactly this descriptor.
public sealed record ConnectorDescriptor(string ConnectorId, string Kind, int Version, ImmutableArray<string> Sources, int MaxItems, int MaxItemBytes)
{
    public const int MaxSources = 8, ItemCeiling = 20, ItemBytesCeiling = 4096;
    // Names that would read as "everything". A source is always one exact, named thing.
    static readonly ImmutableHashSet<string> Broad = ["all", "any", "everything", "account", "inbox", "me", "default", "global"];

    static bool Name(string? value) => value is { Length: >= 1 and <= 128 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_');

    internal bool Valid() => Name(ConnectorId) && Name(Kind) && Version is >= 1 and <= 1000 && !Sources.IsDefault &&
        Sources.Length is >= 1 and <= MaxSources && Sources.All(s => Name(s) && !Broad.Contains(s.ToLowerInvariant())) &&
        Sources.Distinct(StringComparer.Ordinal).Count() == Sources.Length &&
        MaxItems is >= 1 and <= ItemCeiling && MaxItemBytes is >= 1 and <= ItemBytesCeiling;

    // Lowercase SHA-256 over every field, sources in ordinal order. The approval binds this exact value.
    public string Digest() => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new object[] {
        "poe.channels.connector", ConnectorId, Kind, Version, Sources.IsDefault ? Array.Empty<string>() : Sources.Order(StringComparer.Ordinal).ToArray(),
        MaxItems, MaxItemBytes })));
}

public sealed record ConnectorItem(string SourceId, string ItemId, DateTimeOffset AtUtc, string Text);

// The whole plug-in surface: describe yourself, and read one named source. There is no send, write, list or account call.
public interface IReadConnector
{
    ConnectorDescriptor Descriptor { get; }
    Task<IReadOnlyList<ConnectorItem>> ReadAsync(string sourceId, int limit, CancellationToken cancellation);
}

// The owner's explicit approval of one descriptor digest for one room, until an expiry.
public sealed record ConnectorApproval(string ConnectorId, string DescriptorDigest, Guid RoomId, Guid ApprovedBy, DateTimeOffset ExpiresUtc);

public enum ConnectorStatus { Read, Denied, Unavailable }
// Items are untrusted content for the room: the registry never interprets them, and the host posts them only as evidence.
public sealed record ConnectorRead(ConnectorStatus Status, ImmutableArray<ConnectorItem> Items, int Withheld)
{
    internal static readonly ConnectorRead Denied = new(ConnectorStatus.Denied, [], 0), Unavailable = new(ConnectorStatus.Unavailable, [], 0);
}

/// <summary>
/// Registration and use of approved external read connectors. A connector is registered only with an approval matching
/// its descriptor digest, for one room, before expiry. Each read also needs a live room-wide C26 grant carrying
/// tools.read and ResourceScope(Tool, connectorId, Read), checked before and after the read, so revocation takes effect
/// at once. Output is bounded, must come from the requested source, and credential-like items are withheld.
/// </summary>
public sealed class ConnectorRegistry
{
    sealed record Entry(IReadConnector Connector, ConnectorDescriptor Descriptor, ConnectorApproval Approval);
    readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);
    public const int MaxGrants = 64;
    readonly object gate = new();
    readonly Func<Guid, IReadOnlyList<Grant>> grants;
    readonly Func<string, bool> containsSecret;
    readonly TimeProvider clock;
    readonly TimeSpan readTimeout;

    public ConnectorRegistry(Func<Guid, IReadOnlyList<Grant>> grants, Func<string, bool> containsSecret, TimeProvider? clock = null,
        TimeSpan? readTimeout = null)
    {
        this.grants = grants ?? throw new ArgumentNullException(nameof(grants));
        this.containsSecret = containsSecret ?? throw new ArgumentNullException(nameof(containsSecret));
        this.clock = clock ?? TimeProvider.System;
        this.readTimeout = readTimeout ?? TimeSpan.FromSeconds(10);
    }

    public bool Register(IReadConnector connector, ConnectorApproval approval)
    {
        try
        {
            if (connector?.Descriptor is not { } descriptor || approval is null || !descriptor.Valid()) return false;
            // Snapshot the approved shape: a connector that later reports a different descriptor is refused.
            descriptor = descriptor with { Sources = [.. descriptor.Sources] };
            if (approval.ConnectorId != descriptor.ConnectorId || approval.DescriptorDigest != descriptor.Digest() ||
                approval.ApprovedBy == Guid.Empty || approval.RoomId == Guid.Empty || approval.ExpiresUtc.Offset != TimeSpan.Zero ||
                approval.ExpiresUtc <= clock.GetUtcNow()) return false;
            lock (gate) return entries.TryAdd(descriptor.ConnectorId, new(connector, descriptor, approval));
        }
        catch (Exception e) when (e is not OutOfMemoryException) { return false; }
    }

    public bool Revoke(string connectorId) { lock (gate) return connectorId is not null && entries.Remove(connectorId); }

    Entry? Authorized(Guid room, string connectorId, string sourceId)
    {
        Entry? entry;
        lock (gate) entry = connectorId is null ? null : entries.GetValueOrDefault(connectorId);
        var now = clock.GetUtcNow();
        if (entry is null || entry.Approval.RoomId != room || entry.Approval.ExpiresUtc <= now ||
            !SameShape(entry.Connector.Descriptor, entry.Descriptor) ||
            sourceId is null || !entry.Descriptor.Sources.Contains(sourceId, StringComparer.Ordinal)) return null;
        var target = new GrantScope(room, null, null);
        var wanted = new ResourceScope(ResourceKind.Tool, entry.Descriptor.ConnectorId, ResourceEffect.Read);
        foreach (var grant in Bounded.Take(grants(room), MaxGrants) ?? [])
        {
            if (grant is null) continue;
            try { grant.Validate(); } catch (Poe.Contracts.ContractException) { continue; }
            // A valid grant carries tools.read whenever it names a Tool read resource (C26 Grant.Validate).
            if (grant.Scope.Covers(target) && grant.Live(now) && grant.Resources.Contains(wanted))
                return entry;
        }
        return null;
    }

    static bool SameShape(ConnectorDescriptor? current, ConnectorDescriptor approved) => current is not null && current.Digest() == approved.Digest();

    public async Task<ConnectorRead> ReadAsync(Guid roomId, string connectorId, string sourceId, CancellationToken cancellation = default)
    {
        try
        {
            // A caller that has already gone never reaches the connector. Later cancellation ends the waits below.
            cancellation.ThrowIfCancellationRequested();
            if (Authorized(roomId, connectorId, sourceId) is not { } entry) return ConnectorRead.Denied;
            var limits = entry.Descriptor;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            deadline.CancelAfter(readTimeout);
            var result = await entry.Connector.ReadAsync(sourceId, limits.MaxItems, deadline.Token).WaitAsync(deadline.Token);
            if (result is null) return ConnectorRead.Unavailable;
            // Enumerated once, bounded while enumerating and off the caller's path, under the same deadline: a lying Count,
            // a throwing enumerator or a hanging one cannot exceed the bound, escape or hold the caller.
            var items = await Task.Run(() => Bounded.Take(result, limits.MaxItems), CancellationToken.None).WaitAsync(deadline.Token);
            if (items is null) return ConnectorRead.Denied;
            var kept = ImmutableArray.CreateBuilder<ConnectorItem>();
            int withheld = 0;
            foreach (var item in items)
            {
                if (item is null || item.SourceId != sourceId || item.ItemId is not { Length: >= 1 and <= 128 } || item.Text is null ||
                    item.AtUtc.Offset != TimeSpan.Zero || Encoding.UTF8.GetByteCount(item.Text) > limits.MaxItemBytes) return ConnectorRead.Denied;
                if (SecretScreen.Matches(containsSecret, item.Text) || SecretScreen.Matches(containsSecret, item.ItemId)) withheld++;
                else kept.Add(item);
            }
            // Revoked or expired while reading: nothing is released.
            if (Authorized(roomId, connectorId, sourceId) is null) return ConnectorRead.Denied;
            return new(ConnectorStatus.Read, kept.ToImmutable(), withheld);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
        catch (Exception e) when (e is not OutOfMemoryException) { return ConnectorRead.Unavailable; }
    }
}
