using Poe.Contracts;
using Poe.Contracts.V2;

namespace Poe.Collaboration.Channels;

public enum RouteState { Started, Disabled, Refused }
// Status for the local operator: no creator address, account credential or raw error.
public sealed record RouteStatus(ChatChannel Channel, string DestinationId, RouteState State, string Reason);
public sealed record ChannelMount(ChannelRoute Route, IChannelTransport Transport, ChannelPolicy Policy);

/// <summary>
/// Composes one independent worker per enrolled account. Every route is off unless the operator's host configuration
/// enables its channel feature; a live transport additionally needs the owner's live feature. A route on an existing
/// alert or Claude chat account is refused, so the Rooms worker never competes with those lanes. A route that cannot
/// start is reported and the others still start. Each worker runs on its own task: one channel's outage, hang or fault
/// never blocks another channel or the room service.
/// </summary>
public sealed class ChannelHost : IDisposable
{
    public const string TelegramFeature = "channels.telegram", WhatsAppFeature = "channels.whatsapp", LiveFeature = "channels.live";
    readonly List<ChannelWorker> workers;

    ChannelHost(List<ChannelWorker> workers, IReadOnlyList<RouteStatus> routes) { this.workers = workers; Routes = routes; }

    public IReadOnlyList<RouteStatus> Routes { get; }
    public IReadOnlyList<ChannelWorker> Workers => workers;

    public static ChannelHost Create(HostConfiguration configuration, IEnumerable<ChannelMount> mounts, IRoomService rooms,
        IEnumerable<(ChatChannel Channel, string Account)> reservedLanes, TimeProvider? clock = null, TimeSpan? retryDelay = null,
        TimeSpan? pollTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(mounts);
        ArgumentNullException.ThrowIfNull(rooms);
        configuration.Validate();
        var configured = configuration.Configured;
        var reserved = (reservedLanes ?? throw new ArgumentNullException(nameof(reservedLanes))).ToHashSet();
        var taken = new HashSet<(ChatChannel, string)>();
        var started = new List<ChannelWorker>();
        var routes = new List<RouteStatus>();
        foreach (var mount in mounts)
        {
            ChatChannel channel = default; string destination = "";
            try
            {
                if (mount?.Route?.Destination is not { } enrolled || mount.Transport is null || mount.Policy is null)
                { routes.Add(new(channel, destination, RouteState.Refused, "invalid-mount")); continue; }
                channel = enrolled.Channel; destination = ChannelWorker.DestinationId(enrolled);
                string feature = channel switch { ChatChannel.Telegram => TelegramFeature, ChatChannel.WhatsApp => WhatsAppFeature, _ => "" };
                if (!configured.Contains(feature)) { routes.Add(new(channel, destination, RouteState.Disabled, "feature-off")); continue; }
                if (reserved.Contains((channel, enrolled.Account))) { routes.Add(new(channel, destination, RouteState.Refused, "reserved-lane")); continue; }
                if (!taken.Add((channel, enrolled.Account))) { routes.Add(new(channel, destination, RouteState.Refused, "duplicate-account")); continue; }
                if (mount.Transport.Live && !configured.Contains(LiveFeature))
                { routes.Add(new(channel, destination, RouteState.Refused, "live-not-approved")); continue; }
                started.Add(new ChannelWorker(mount.Route, mount.Transport, rooms, mount.Policy, clock, retryDelay, pollTimeout));
                routes.Add(new(channel, destination, RouteState.Started, "started"));
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                routes.Add(new(channel, destination, RouteState.Refused, "open-failed"));
            }
        }
        return new(started, routes);
    }

    // Runs every started worker until cancelled. Each worker is on its own task and never throws.
    public Task RunAsync(CancellationToken cancellation) =>
        Task.WhenAll(workers.Select(worker => Task.Run(() => worker.RunAsync(cancellation), CancellationToken.None)));

    // Stop RunAsync first. A worker with an outstanding delivery keeps its lease; the others are still closed.
    public void Dispose()
    {
        var undrained = new List<Exception>();
        foreach (var worker in workers)
        {
            try { worker.Dispose(); }
            catch (InvalidOperationException e) { undrained.Add(e); }
        }
        if (undrained.Count > 0) throw new AggregateException("Drain the channel workers before disposing them", undrained);
    }
}
