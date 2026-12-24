using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Poe.Contracts;
using Poe.Contracts.V2;

namespace Poe.Collaboration.Channels;

// One authenticated inbound event. Verified is the transport's own judgment (bot/account authentication, sender and
// direct-conversation provenance); it is never read from the event body.
public sealed record InboundEvent(ReadOnlyMemory<byte> Bytes, bool Verified);

// The C11/C27 transport for exactly one enrolled account. A real implementation authenticates the account, bounds its
// network calls and honours cancellation. Live is true for anything that can reach Telegram or WhatsApp; such a
// transport runs only behind the owner's live gate (ChannelHost).
public interface IChannelTransport
{
    ChatChannel Channel { get; }
    string Account { get; }
    bool Live { get; }
    // A bounded batch of authenticated events (at most ChannelWorker.MaxBatch). An empty batch is a quiet poll.
    Task<IReadOnlyList<InboundEvent>> ReceiveAsync(CancellationToken cancellation);
    // Plain text to the enrolled creator only. No rich rendering, link previews, mentions or fallback recipients.
    Task SendAsync(string creator, string text, CancellationToken cancellation);
}

// The local ACL entry that lets one channel destination use one room. Issued and revoked by the host's policy store.
// Any change of grant or revision after a selection makes the selection stale: the creator must select again.
public sealed record ChannelGrant(Guid GrantId, string DestinationId, Guid RoomId, ImmutableArray<RoomPermission> Operations, long Revision,
    DateTimeOffset ExpiresUtc)
{
    internal bool Covers(string destinationId, Guid room, RoomPermission operation, DateTimeOffset now) =>
        GrantId != Guid.Empty && RoomId == room && DestinationId == destinationId && Revision is >= 1 and <= Wire.MaxExactInteger &&
        Operations.Contains(operation) && ExpiresUtc.Offset == TimeSpan.Zero && ExpiresUtc > now;
}

// Host-supplied decisions. Every member defaults to refusal when it is missing, throws or returns nothing.
//   Enabled         the enrollment is active (default off).
//   Access          the current ChannelGrant for (destination, room), or null.
//   EgressGrants    the live C26/C28 grants for a room. Status or content leaves only under a room-wide grant carrying
//                   network.egress and ResourceScope(Destination, destinationId, Export).
//   ContainsSecret  the host's shared secret screen (SecretScan.Matches). Required.
//   ApproveExport   the ID of the local operator's approval of one exact message for this destination, or null. The worker
//                   asks again just before it sends and needs the same ID. It accepts an ID once, ever. Default: none.
public sealed record ChannelPolicy(Func<bool> Enabled, Func<string, Guid, ChannelGrant?> Access, Func<Guid, IReadOnlyList<Grant>> EgressGrants,
    Func<string, bool> ContainsSecret, Func<Destination, Caller, Message, Guid?>? ApproveExport = null);

// One enrolled account. The store and receipt directory are protected, local and private to this account.
public sealed record ChannelRoute(Destination Destination, Caller Operator, string ReceiptDirectory, string StorePath,
    IReadOnlyDictionary<string, Guid>? RoomAliases = null, bool AcknowledgeCommands = false);

public sealed record WorkerHealth(ChatChannel Channel, bool Running, long Handled, long Refused, long Faults, DateTimeOffset? LastFaultUtc);

// Plug-in and host results are enumerated with their bound enforced during enumeration. Count is never trusted, and
// nothing larger than the bound is ever materialised.
internal static class Bounded
{
    // At most max items, or null when the source is missing or yields more than max.
    internal static T[]? Take<T>(IEnumerable<T>? source, int max)
    {
        if (source is null) return null;
        var items = new List<T>();
        foreach (var item in source)
        {
            if (items.Count == max) return null;
            items.Add(item);
        }
        return [.. items];
    }
}

// Credential screening before anything enters a room from a channel or leaves through one. The host screen is
// authoritative; these patterns add the transport credentials this package itself is near. A screen that throws or
// cannot finish counts as a match.
public static class SecretScreen
{
    static readonly Regex Pattern = new(
        @"(?:^|[^0-9])[0-9]{5,16}:[A-Za-z0-9_-]{30,64}" +                     // Telegram bot token
        @"|gh[pousr]_[A-Za-z0-9_.-]{20,}|github_pat_[A-Za-z0-9_]{20,}|sk-[A-Za-z0-9_-]{20,}|xai-[A-Za-z0-9_-]{20,}|AIza[A-Za-z0-9_-]{35}" +
        @"|-----BEGIN (?:[A-Z0-9]+ )*PRIVATE KEY|[Bb]earer\s+[A-Za-z0-9._~+/=-]{20,}|EAA[A-Za-z0-9]{40,}",   // EAA: Meta access token
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public static bool Matches(Func<string, bool> host, string text)
    {
        try { return Pattern.IsMatch(text) || host(text); }
        catch (Exception e) when (e is not OutOfMemoryException) { return true; }
    }
}

/// <summary>
/// C22 transport worker: mounts the C12 creator-only <see cref="RoomChannel"/> on one authenticated transport, with a
/// protected <see cref="ChannelStore"/>. Each event is screened, claimed durably (replay-safe across restart), routed
/// through the bridge and recorded. Grants are pinned per command and per selection, so a stale grant is refused. Every
/// outbound text is screened and claimed before one attempt. No exception from the transport, store, policy or room
/// service escapes the worker. The worker has no start, tool, export or credential surface.
/// </summary>
public sealed class ChannelWorker : IDisposable
{
    public const int MaxBatch = 64, MaxGrants = 64;
    readonly ChannelRoute route;
    readonly IChannelTransport transport;
    readonly ChannelPolicy policy;
    readonly ChannelStore store;
    readonly RoomChannel bridge;
    readonly TimeProvider clock;
    readonly TimeSpan retryDelay, pollTimeout;
    readonly string destinationId;
    readonly Dictionary<Guid, (Guid Grant, long Revision)> accessPins = [], egressPins = [];
    (Guid Room, Guid Grant, long Revision)? selectedPin;
    string? currentEvent;
    (Guid Approval, Caller Actor, Message Message)? approved;
    readonly SemaphoreSlim gate = new(1);
    long handled, refused, faults, lastFaultTicks;
    volatile bool running;

    public ChannelWorker(ChannelRoute route, IChannelTransport transport, IRoomService rooms, ChannelPolicy policy,
        TimeProvider? clock = null, TimeSpan? retryDelay = null, TimeSpan? pollTimeout = null)
    {
        this.route = route ?? throw new ArgumentNullException(nameof(route));
        this.transport = transport ?? throw new ArgumentNullException(nameof(transport));
        this.policy = policy ?? throw new ArgumentNullException(nameof(policy));
        ArgumentNullException.ThrowIfNull(rooms);
        if (policy.Enabled is null || policy.Access is null || policy.EgressGrants is null || policy.ContainsSecret is null)
            throw new ArgumentException("Every channel policy decision is required", nameof(policy));
        if (route.Destination is null || transport.Channel != route.Destination.Channel || transport.Account != route.Destination.Account)
            throw new ArgumentException("The transport is not the route's enrolled account");
        this.clock = clock ?? TimeProvider.System;
        this.retryDelay = retryDelay ?? TimeSpan.FromSeconds(5);
        this.pollTimeout = pollTimeout ?? TimeSpan.FromSeconds(60);
        destinationId = DestinationId(route.Destination);
        store = ChannelStore.Open(route.StorePath);
        try
        {
            bridge = new RoomChannel(route.Destination, route.Operator, rooms, route.ReceiptDirectory, Permitted, SendAsync, Enabled, this.clock,
                ApproveExport, route.RoomAliases, route.AcknowledgeCommands,
                (ingress, _) => { store.RecordIngress(ingress, this.clock.GetUtcNow()); return Task.CompletedTask; },
                (ingress, version, _) => { store.ConfirmIngress(ingress, version, this.clock.GetUtcNow()); return Task.CompletedTask; });
        }
        catch { store.Dispose(); throw; }
        Audit(null, "worker.opened");
    }

    // The nonsecret name a C26 ResourceScope(Destination, ..., Export) and a ChannelGrant use for this route. It hides the
    // creator's phone number or Telegram ID.
    public static string DestinationId(Destination destination) => "chan-" + Convert.ToHexStringLower(
        SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[] { destination.Channel.ToString(), destination.Account, destination.Creator })))[..40];

    public ChannelStore Store => store;
    public WorkerHealth Health => new(route.Destination.Channel, running, Interlocked.Read(ref handled), Interlocked.Read(ref refused),
        Interlocked.Read(ref faults),
        Interlocked.Read(ref lastFaultTicks) is var ticks and > 0 ? new DateTimeOffset(ticks, TimeSpan.Zero) : null);

    // Whenever a disabled enrollment is observed (here or inside the bridge), the selection pin is dropped, as C12 drops
    // its selection: a re-enabled enrollment needs a fresh /room select.
    bool Enabled()
    {
        bool on;
        try { on = policy.Enabled(); }
        catch (Exception e) when (e is not OutOfMemoryException) { on = false; }
        if (!on) selectedPin = null;
        return on;
    }

    void Audit(Guid? room, string code)
    {
        try { store.Audit(route.Destination.Channel, room, code, clock.GetUtcNow()); }
        catch (Exception e) when (e is not OutOfMemoryException) { Fault(); }
    }

    void Fault() { Interlocked.Increment(ref faults); Interlocked.Exchange(ref lastFaultTicks, clock.GetUtcNow().UtcTicks); }

    /// <summary>Handles one event. Never throws, except for the caller's own cancellation.</summary>
    public async Task<ChannelResult> HandleAsync(InboundEvent inbound, CancellationToken cancellation = default)
    {
        // One event at a time: the per-command pins and the delivery binding belong to exactly one event.
        if (!gate.Wait(0)) return ChannelResult.Unavailable;
        try
        {
            ChannelResult result = await Handle(inbound, cancellation);
            if (result is ChannelResult.Denied or ChannelResult.Stale or ChannelResult.Duplicate or ChannelResult.Unavailable) Interlocked.Increment(ref refused);
            else Interlocked.Increment(ref handled);
            return result;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Fault(); Audit(null, "worker.fault");
            return ChannelResult.Unavailable;
        }
        finally { currentEvent = null; approved = null; gate.Release(); }
    }

    async Task<ChannelResult> Handle(InboundEvent inbound, CancellationToken cancellation)
    {
        if (inbound is null || !Enabled()) return ChannelResult.Denied;
        // Unverified and foreign events are refused before anything durable happens, so they cannot burn a real event's key.
        if (!inbound.Verified) return ChannelResult.Denied;
        Delivery? message;
        try { message = Transport.Parse(route.Destination.Channel, inbound.Bytes); }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException) { return ChannelResult.Ignored; }
        if (message is null) return ChannelResult.Ignored;
        if (message.Sender != route.Destination.Creator) return ChannelResult.Denied;
        // Ordinary chat is not for Rooms: never claimed, answered or forwarded.
        if (!message.Text.StartsWith("/room ", StringComparison.Ordinal)) return ChannelResult.Ignored;
        if (SecretScreen.Matches(policy.ContainsSecret, message.Text)) { Audit(null, "inbound.secret-refused"); return ChannelResult.Denied; }
        string key = Convert.ToHexStringLower(ReceiptBook.Hash(route.Destination.Channel.ToString(), route.Destination.Account,
            route.Destination.Creator, message.Id));
        if (!store.ClaimInbound(key, route.Destination.Channel, clock.GetUtcNow())) { Audit(null, "inbound.duplicate"); return ChannelResult.Duplicate; }
        currentEvent = key;
        accessPins.Clear(); egressPins.Clear();
        ChannelResult result = await bridge.ReceiveAsync(inbound.Bytes, true, cancellation);
        if (result == ChannelResult.Selected && accessPins.Count == 1)
        {
            var (room, pin) = accessPins.Single();
            selectedPin = (room, pin.Grant, pin.Revision);
        }
        store.CompleteInbound(key, result, clock.GetUtcNow());
        Audit(accessPins.Count == 1 ? accessPins.Keys.Single() : null, "command." + result.ToString().ToLowerInvariant());
        return result;
    }

    bool Permitted(Destination destination, Caller actor, Guid room, RoomPermission operation, long? sequence)
    {
        try
        {
            // The bridge is built with this route's destination and operator, so only room and operation vary here.
            var now = clock.GetUtcNow();
            if (policy.Access(destinationId, room) is not { } grant || !grant.Covers(destinationId, room, operation, now)) return false;
            // One grant revision for the whole command: a change between its checks refuses it.
            if (!Pin(accessPins, room, (grant.GrantId, grant.Revision))) return false;
            // After selection, only the grant the selection was made under. A reissued or revised grant needs a fresh selection.
            if (operation != RoomPermission.Select && selectedPin != (room, grant.GrantId, grant.Revision)) return false;
            if (operation is RoomPermission.Status or RoomPermission.ShowMessage && !Egress(room, now)) return false;
            return true;
        }
        catch (Exception e) when (e is not OutOfMemoryException) { return false; }
    }

    static bool Pin(Dictionary<Guid, (Guid, long)> pins, Guid room, (Guid, long) current) =>
        pins.TryGetValue(room, out var pinned) ? pinned == current : pins.TryAdd(room, current);

    bool Egress(Guid room, DateTimeOffset now)
    {
        var target = new GrantScope(room, null, null);
        var wanted = new ResourceScope(ResourceKind.Destination, destinationId, ResourceEffect.Export);
        Grant? chosen = null;
        foreach (var grant in Bounded.Take(policy.EgressGrants(room), MaxGrants) ?? [])
        {
            if (grant is null) continue;
            try { grant.Validate(); } catch (ContractException) { continue; }
            // A valid grant carries network.egress whenever it names a Destination resource (C26 Grant.Validate).
            if (grant.Scope.Covers(target) && grant.Live(now) && grant.Resources.Contains(wanted) &&
                (chosen is null || grant.GrantId.CompareTo(chosen.GrantId) < 0)) chosen = grant;
        }
        return chosen is not null && Pin(egressPins, room, (chosen.GrantId, chosen.Revision));
    }

    bool ApproveExport(Destination destination, Caller actor, Message message)
    {
        try
        {
            if (policy.ApproveExport is not { } approve || SecretScreen.Matches(policy.ContainsSecret, message.Content) ||
                approve(destination, actor, message) is not { } approval || approval == Guid.Empty) return false;
            if (store.FindDelivery(ApprovalKey(approval)) is not null) { Audit(message.RoomId, "delivery.approval-used"); return false; }
            approved = (approval, actor, message);
            return true;
        }
        catch (Exception e) when (e is not OutOfMemoryException) { return false; }
    }

    internal static string ApprovalKey(Guid approval) => Digest("approval:" + approval.ToString("D"));
    static string Digest(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    // The only outbound path. One claimed attempt per accepted event; a claimed but unfinished attempt is never resent.
    async Task SendAsync(Destination destination, string text, CancellationToken cancellation)
    {
        // Bound to the event being handled; the bridge sends only while handling one.
        string key = currentEvent ?? throw new InvalidOperationException("Unbound channel delivery");
        if (SecretScreen.Matches(policy.ContainsSecret, text)) { Audit(null, "delivery.secret-withheld"); throw new InvalidOperationException("Delivery withheld"); }
        if (approved is { } export && export.Message.Content == text)
        {
            // The bridge's last check passes under any approval in the room. This text needs its own, still in force.
            if (policy.ApproveExport?.Invoke(destination, export.Actor, export.Message) != export.Approval)
            {
                Audit(export.Message.RoomId, "delivery.approval-withdrawn");
                throw new InvalidOperationException("Approval withdrawn");
            }
            // Claimed under its approval, so the write that allows the one attempt also uses the approval up.
            key = ApprovalKey(export.Approval);
        }
        // Throws if this event or approval already has an attempt: an uncertain delivery is never repeated.
        store.ClaimDelivery(key, route.Destination.Channel, Digest(text), clock.GetUtcNow());
        bool sent = false;
        try
        {
            await transport.SendAsync(route.Destination.Creator, text, cancellation);
            sent = true;
        }
        finally
        {
            try { store.CompleteDelivery(key, sent, clock.GetUtcNow()); Audit(null, sent ? "delivery.sent" : "delivery.failed"); }
            catch (Exception e) when (e is not OutOfMemoryException) { Fault(); }
        }
    }

    /// <summary>
    /// Polls the transport until cancelled. A failed or malformed poll is recorded and retried after a delay; it never
    /// throws and never affects another worker or the room service.
    /// </summary>
    public async Task RunAsync(CancellationToken cancellation)
    {
        running = true;
        try
        {
            while (!cancellation.IsCancellationRequested)
            {
                InboundEvent[]? batch = null;
                try
                {
                    using var poll = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                    // A poll that outlives its timeout is abandoned, so a hung transport cannot hold the worker forever.
                    poll.CancelAfter(pollTimeout);
                    var received = await transport.ReceiveAsync(poll.Token).WaitAsync(poll.Token);
                    // The batch is enumerated once, bounded while enumerating and off this worker's path, under the same
                    // timeout: a lying Count, a throwing enumerator or a hanging one is refused here and never dispatched.
                    batch = await Task.Run(() => Bounded.Take(received, MaxBatch), CancellationToken.None).WaitAsync(poll.Token);
                    if (batch is null) Audit(null, "transport.batch-refused");
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { break; }
                catch (Exception e) when (e is not OutOfMemoryException) { Fault(); Audit(null, "transport.receive-failed"); }
                if (batch is null)
                {
                    try { await Task.Delay(retryDelay, cancellation); } catch (OperationCanceledException) { break; }
                    continue;
                }
                foreach (var inbound in batch)
                {
                    try { await HandleAsync(inbound, cancellation); }
                    catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { return; }
                }
            }
        }
        finally { running = false; }
    }

    // Stop RunAsync and let the last delivery settle first; the bridge refuses disposal while one is outstanding.
    public void Dispose()
    {
        bridge.Dispose();
        Audit(null, "worker.closed");
        store.Dispose();
    }
}
