using System.Collections.Immutable;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Poe.Collaboration.Channels;
using Poe.Contracts;
using Poe.Contracts.V2;

namespace PoeWin;

// Fixed codes and counters only: no phone number, Telegram ID, room or credential.
internal sealed record ChannelHealthEntry(string Channel, string State, string Reason, bool Running, long Handled, long Refused, long Faults,
    string? LastFault, DateTimeOffset? CooldownUntilUtc);
internal sealed record ChannelHealthReport(DateTimeOffset WrittenUtc, bool Running, ImmutableArray<ChannelHealthEntry> Channels);

// Offline checks only. Live admits a transport that reports Live; Transport replaces the provider.
internal sealed record ChannelHooks(Func<ChannelEnrollmentRecord, string, IChannelTransport> Transport, bool Live = false,
    TimeProvider? Clock = null, TimeSpan? HealthInterval = null, TimeSpan? RetryDelay = null);

// Mounts the enrolled chat channels on the Rooms host (#126, #119). Each channel is its own worker: it can select a room,
// post the creator's words into it and, with a separate permission, send its status. Nothing here can start a room, approve
// a turn, run a tool or send message text.
internal sealed class RoomsChannels : BackgroundService
{
    // The owner's approval for a real Telegram or WhatsApp account. It changes only in a reviewed commit.
    internal static bool LiveApproved => false;
    internal const string PolicyVersion = "host.channels.v1";
    // Account names of the existing lanes. No Rooms route may use them.
    static readonly (ChatChannel, string)[] ReservedLanes = [(ChatChannel.Telegram, "alerts"), (ChatChannel.WhatsApp, "chat")];

    readonly ChannelFiles files;
    readonly ILogger<RoomsChannels> logger;
    readonly TimeProvider clock;
    readonly TimeSpan interval;
    readonly List<IChannelTransport> transports = [];
    readonly List<RouteStatus> withheld = [];
    readonly ChannelHost host;

    internal RoomsChannels(ChannelFiles files, IRoomService rooms, Caller owner, ILogger<RoomsChannels> logger, ChannelHooks? hooks = null)
    {
        (this.files, this.logger) = (files, logger);
        clock = hooks?.Clock ?? TimeProvider.System;
        interval = hooks?.HealthInterval ?? TimeSpan.FromSeconds(30);
        bool live = hooks?.Live ?? LiveApproved;
        var settings = files.Load();
        var mounts = new List<ChannelMount>();
        try
        {
            foreach (var entry in settings.Channels)
            {
                var enrolled = entry.Enrollment;
                var destination = new Destination(enrolled.Channel, enrolled.Account, enrolled.CreatorId);
                // Before the owner's approval no transport is built, so no cursor, store or credential is opened.
                if (hooks is null && !live)
                {
                    withheld.Add(new(enrolled.Channel, ChannelWorker.DestinationId(destination), RouteState.Refused, "live-not-approved"));
                    continue;
                }
                files.Prepare();
                files.PrepareReceipts(enrolled.Channel);
                IChannelTransport transport;
                try { transport = hooks is null ? Provider(enrolled) : hooks.Transport(enrolled, files.Cursor(enrolled.Channel)); }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    // For example another process still holds the cursor. The other channel and the rooms still start.
                    withheld.Add(new(enrolled.Channel, ChannelWorker.DestinationId(destination), RouteState.Refused, "transport-failed"));
                    continue;
                }
                transports.Add(transport);
                mounts.Add(new(new(destination, owner, files.Receipts(enrolled.Channel), files.Store(enrolled.Channel),
                    entry.Rooms.ToDictionary(r => r.Alias, r => r.RoomId)), transport, Policy(enrolled)));
            }
            host = ChannelHost.Create(new HostConfiguration(1, [new(ChannelHost.TelegramFeature, 1, true), new(ChannelHost.WhatsAppFeature, 1, true),
                new(ChannelHost.LiveFeature, 1, live)], []), mounts, rooms, ReservedLanes, hooks?.Clock, hooks?.RetryDelay);
        }
        catch { CloseTransports(); throw; }
    }

    internal IReadOnlyList<RouteStatus> Routes => [.. withheld, .. host.Routes];

    // Built with the transports' own handler. Never wrap them in an HttpClient, a factory or a logging handler: the
    // Telegram token is part of the request path.
    IChannelTransport Provider(ChannelEnrollmentRecord enrolled)
    {
        var secrets = ChannelSecretFiles.ForWindows(files.Secrets, files.Check);
        string cursor = files.Cursor(enrolled.Channel);
        return enrolled.Channel == ChatChannel.Telegram ? new TelegramRoomsTransport(enrolled.Telegram(cursor), secrets)
            : new WhatsAppRoomsTransport(enrolled.WhatsApp(cursor), secrets);
    }

    // Every decision reads the protected file again, so pausing, denying a room or revoking applies to the next command.
    // A file that cannot be read makes the worker refuse.
    ChannelPolicy Policy(ChannelEnrollmentRecord enrolled)
    {
        ChannelEntry? Current() => files.Load().Find(enrolled.Channel) is { Paused: false } entry && entry.Enrollment == enrolled ? entry : null;
        ChannelRoom? Room(Guid room) => Current()?.Rooms.FirstOrDefault(r => r.RoomId == room);
        string destination = ChannelWorker.DestinationId(new(enrolled.Channel, enrolled.Account, enrolled.CreatorId));
        return new(() => Current() is not null,
            (target, room) => target == destination && Room(room) is { } allowed
                ? new ChannelGrant(allowed.GrantId, destination, room, allowed.Status
                    ? [RoomPermission.Select, RoomPermission.Reply, RoomPermission.Status] : [RoomPermission.Select, RoomPermission.Reply], 1, allowed.ExpiresUtc)
                : null,
            room => Room(room) is { Status: true } allowed
                ? [new Grant(allowed.GrantId, new(room, null, null), ["network.egress"],
                    [new(ResourceKind.Destination, destination, ResourceEffect.Export)], PolicyVersion, 1, allowed.ExpiresUtc)]
                : [],
            SecretScan.Matches);
    }

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        foreach (var route in Routes) Console.WriteLine($"Rooms channel {ChannelFiles.Name(route.Channel)}: {route.State.ToString().ToLowerInvariant()} ({route.Reason})");
        var workers = host.RunAsync(stopping);
        try
        {
            while (true)
            {
                Publish(true);
                await Task.Delay(interval, clock, stopping);
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        await workers;
        Publish(false);
    }

    void Publish(bool running)
    {
        // With nothing mounted there is no state folder to write to, and nothing to report beyond the console line.
        if (transports.Count == 0) return;
        try
        {
            var workers = host.Workers.ToDictionary(w => w.Health.Channel, w => w.Health);
            var entries = Routes.Select(route =>
            {
                var worker = workers.GetValueOrDefault(route.Channel);
                var transport = (transports.FirstOrDefault(t => t.Channel == route.Channel) as RoomsTransport)?.Health;
                return new ChannelHealthEntry(ChannelFiles.Name(route.Channel), route.State.ToString(), route.Reason, running && worker?.Running == true,
                    worker?.Handled ?? 0, worker?.Refused ?? 0, worker?.Faults ?? 0, transport?.LastFault.ToString(), transport?.CooldownUntilUtc);
            });
            ChannelFiles.Replace(files.Health, JsonSerializer.SerializeToUtf8Bytes(new ChannelHealthReport(clock.GetUtcNow(), running, [.. entries])));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(new EventId(5120, "RoomsChannelHealth"), "Rooms channel health could not be written ({Reason}).", e.GetType().Name);
        }
    }

    void CloseTransports()
    {
        foreach (var transport in transports.OfType<IDisposable>()) transport.Dispose();
    }

    // The workers release their stores before their transports close.
    public override void Dispose()
    {
        try { host.Dispose(); }
        finally { CloseTransports(); base.Dispose(); }
    }
}
