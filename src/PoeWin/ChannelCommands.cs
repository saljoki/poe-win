using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Poe.Collaboration.Channels;

namespace PoeWin;

// PoeWin.exe rooms-channel ...: the local operator's steps for a Rooms chat channel, from an elevated console. They print
// fixed codes and the one-time enrollment code, never a credential, phone number or Telegram ID.
internal sealed class ChannelCommands(ChannelFiles files, IChannelSecretStore secrets, Func<ReservedLanes> reserved, TextWriter output,
    Func<ChannelSecret?> readSecret, bool live, HttpMessageHandler? handler = null, TimeProvider? clock = null)
{
    internal const string Usage = """
        Usage: PoeWin rooms-channel status
               PoeWin rooms-channel store|bind|pause|resume|revoke telegram|whatsapp
               PoeWin rooms-channel allow telegram|whatsapp <short-name> <room-id> <days 1-30> [--status]
               PoeWin rooms-channel deny telegram|whatsapp <short-name>
        """;
    readonly TimeProvider clock = clock ?? TimeProvider.System;

    internal static async Task<int> RunAsync(string home, string[] args)
    {
        // A wrong command never reaches the Rooms files.
        if (!Known(args)) { Console.Error.WriteLine(Usage); return 2; }
        var files = ChannelFiles.ForAdministrator(Path.Combine(home, "rooms"));
        using var stop = new CancellationTokenSource();
        // Only binding waits for the provider. Elsewhere Ctrl+C ends the process as usual.
        ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; stop.Cancel(); };
        if (args[0] == "bind") Console.CancelKeyPress += cancel;
        try
        {
            return await new ChannelCommands(files, ChannelSecretFiles.ForWindows(files.Secrets, files.CheckControlled), () => Lanes(home, Notifier.Unprotect),
                Console.Out, ReadSecret, RoomsChannels.LiveApproved).ExecuteAsync(args, stop.Token);
        }
        catch (OperationCanceledException) { Console.Error.WriteLine("Cancelled."); return 1; }
        finally { Console.CancelKeyPress -= cancel; }
    }

    static bool Known(string[] args) => args is ["status"] ||
        args is [_, "telegram" or "whatsapp", ..] && args is ["store" or "bind" or "pause" or "resume" or "revoke", _] or ["deny", _, _]
            or ["allow", _, _, _, _] or ["allow", _, _, _, _, "--status"];

    internal async Task<int> ExecuteAsync(string[] args, CancellationToken cancellation = default)
    {
        if (!Known(args)) return Help();
        if (args is ["status"]) return Status();
        var channel = args[1] == "telegram" ? ChatChannel.Telegram : ChatChannel.WhatsApp;
        return (args[0], args[2..]) switch
        {
            ("store", []) => Store(channel),
            ("bind", []) => await BindAsync(channel, cancellation),
            ("revoke", []) => Revoke(channel),
            // New grant IDs end the current selection, even if the host sees no message before the channel is resumed.
            ("pause", []) => Change(channel, entry => entry with
            {
                Paused = true, Rooms = [.. entry.Rooms.Select(r => r with { GrantId = Guid.NewGuid() })]
            }, "paused"),
            ("resume", []) => Change(channel, entry => entry with { Paused = false }, "resumed; select the room again"),
            ("allow", [var alias, var room, var days]) => Allow(channel, alias, room, days, false),
            ("allow", [var alias, var room, var days, "--status"]) => Allow(channel, alias, room, days, true),
            ("deny", [var alias]) => Deny(channel, alias),
            _ => Help()
        };
    }

    int Help() { output.WriteLine(Usage); return 2; }
    int Say(ChatChannel channel, string code, bool ok) { output.WriteLine($"{ChannelFiles.Name(channel)}: {code}"); return ok ? 0 : 1; }

    // Until the owner approves a live account there is no use for a real credential, so none is accepted.
    int Store(ChatChannel channel)
    {
        if (!live) return Say(channel, "live-not-approved", false);
        if (files.Load().Find(channel) is not null) return Say(channel, "already-enrolled; revoke first", false);
        var lanes = reserved();
        files.Prepare();
        using var secret = readSecret();
        if (secret is null) return Say(channel, "no-credential", false);
        var outcome = ChannelEnrollment.StoreCredential(new(channel, ChannelSettings.Account), secret, secrets, lanes);
        return Say(channel, outcome.Reason, outcome.Status == EnrollmentStatus.Stored);
    }

    async Task<int> BindAsync(ChatChannel channel, CancellationToken cancellation)
    {
        if (!live) return Say(channel, "live-not-approved", false);
        var settings = files.Load();
        if (settings.Find(channel) is not null) return Say(channel, "already-enrolled; revoke first", false);
        var lanes = reserved();
        files.Prepare();
        var challenge = ChannelEnrollment.Challenge(clock);
        output.WriteLine($"Send this from your phone to the new Rooms account within {ChannelEnrollment.ChallengeLifetime.TotalMinutes:0} minutes: {challenge.Code}");
        string cursor = files.Cursor(channel);
        var outcome = channel == ChatChannel.Telegram
            ? await ChannelEnrollment.BindTelegramAsync(ChannelSettings.Account, challenge, cursor, secrets, lanes, handler, null, clock, cancellation)
            : await ChannelEnrollment.BindWhatsAppAsync(ChannelSettings.Account, challenge, cursor, secrets, lanes, handler, null, clock, cancellation);
        if (outcome is not { Status: EnrollmentStatus.Bound, Record: { } record }) return Say(channel, outcome.Reason, false);
        // Bound to nobody's rooms yet: each room is allowed separately.
        files.Save(files.Load().With(channel, new(record, false, [])));
        return Say(channel, "bound", true);
    }

    // The configuration goes first: a host that is still running refuses its next command at once.
    int Revoke(ChatChannel channel)
    {
        files.Save(files.Load().With(channel, null));
        var outcome = ChannelEnrollment.Revoke(new(channel, ChannelSettings.Account), secrets, files.Cursor(channel));
        bool ok = outcome.Status == EnrollmentStatus.Revoked;
        if (ok) output.WriteLine("Now revoke it at the provider too: @BotFather /revoke for Telegram, or a new API key for the WhatsApp agent.");
        return Say(channel, outcome.Reason, ok);
    }

    int Allow(ChatChannel channel, string alias, string roomId, string days, bool status)
    {
        if (!Guid.TryParseExact(roomId, "D", out var room) || room == Guid.Empty ||
            !int.TryParse(days, NumberStyles.None, CultureInfo.InvariantCulture, out int count) || count is < 1 or > 30) return Help();
        return Change(channel, entry => entry with
        {
            Rooms = [.. entry.Rooms.Where(r => r.Alias != alias && r.RoomId != room),
                new ChannelRoom(alias, room, Guid.NewGuid(), status, clock.GetUtcNow().AddDays(count))]
        }, "allowed; restart the Rooms host unless this short name already meant this room");
    }

    int Deny(ChatChannel channel, string alias)
    {
        if (files.Load().Find(channel)?.Rooms.Any(r => r.Alias == alias) != true) return Say(channel, "not-allowed-before", false);
        return Change(channel, entry => entry with { Rooms = [.. entry.Rooms.Where(r => r.Alias != alias)] }, "denied");
    }

    int Change(ChatChannel channel, Func<ChannelEntry, ChannelEntry> change, string done)
    {
        var settings = files.Load();
        if (settings.Find(channel) is not { } entry) return Say(channel, "not-enrolled", false);
        files.Save(settings.With(channel, change(entry)));
        return Say(channel, done, true);
    }

    int Status()
    {
        var settings = files.Load();
        var now = clock.GetUtcNow();
        output.WriteLine(live ? "Live channels: approved" : "Live channels: not approved in this build");
        foreach (var channel in Enum.GetValues<ChatChannel>())
        {
            if (settings.Find(channel) is not { } entry) { Say(channel, "not enrolled", true); continue; }
            Say(channel, entry.Paused ? "enrolled, paused" : "enrolled", true);
            foreach (var room in entry.Rooms)
                output.WriteLine($"  {room.Alias}: {(room.ExpiresUtc <= now ? "expired" : "until " + room.ExpiresUtc.ToString("yyyy-MM-dd HH:mm'Z'", CultureInfo.InvariantCulture))}" +
                    (room.Status ? ", may send room status" : ""));
        }
        ChannelHealthReport? report;
        try
        {
            if (files.Read(files.Health, 8192) is not { } bytes) return 0;
            report = ChannelHealthReport.Parse(bytes);
        }
        // The host may be replacing it, or may have broken it.
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { report = null; }
        if (report is null) { output.WriteLine("Host report: unreadable"); return 1; }
        output.WriteLine($"Host report: {(report.Running ? "running" : "stopped")}, written {report.WrittenUtc.ToString("yyyy-MM-dd HH:mm:ss'Z'", CultureInfo.InvariantCulture)}");
        foreach (var entry in report.Channels)
            output.WriteLine($"  {ChannelFiles.Name(entry.Channel)}: {entry.State} ({entry.Reason}), handled {entry.Handled}, refused {entry.Refused}, faults {entry.Faults}" +
                (entry.LastFault is { } fault and not TransportFault.None ? $", last fault {fault}" : "") + (entry.CooldownUntilUtc is { } until ? $", waiting until {until:HH:mm:ss}Z" : ""));
        return 0;
    }

    // The alert bot's token and the chat agent's key must never serve Rooms. A credential that is present but cannot be
    // read stops the command: it could be the one being offered.
    internal static ReservedLanes Lanes(string home, Func<byte[], byte[]> unprotect)
    {
        var digests = ImmutableArray.CreateBuilder<string>();
        var ids = ImmutableArray.CreateBuilder<string>();
        if (Clear(Path.Combine(home, "state", "telegram.dpapi")) is { } alerts)
            try
            {
                var token = JsonSerializer.Deserialize<TelegramConfig>(alerts)?.Token ?? throw new InvalidDataException("The alert credential could not be checked.");
                using var secret = new ChannelSecret(token);
                digests.Add(secret.Digest());
                ids.Add(token.Split(':')[0]);
            }
            finally { CryptographicOperations.ZeroMemory(alerts); }
        if (Clear(Path.Combine(home, "whatsapp", "key.dpapi")) is { } key)
            try { using var secret = new ChannelSecret(System.Text.Encoding.UTF8.GetString(key)); digests.Add(secret.Digest()); }
            finally { CryptographicOperations.ZeroMemory(key); }
        return new(digests.ToImmutable(), ids.ToImmutable());

        byte[]? Clear(string path)
        {
            byte[] cipher;
            try { cipher = File.ReadAllBytes(path); }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return null; }
            return unprotect(cipher);
        }
    }

    // Typed or pasted at the console without echo. Redirected input is refused: it usually comes from a file or a
    // command line that keeps a copy.
    static ChannelSecret? ReadSecret()
    {
        if (Console.IsInputRedirected) throw new InvalidOperationException("Paste the credential at the console; redirected input is refused.");
        Console.Write("Paste the credential, then press Enter: ");
        var value = new char[ChannelSecret.MaxLength];
        int length = 0;
        try
        {
            while (true)
            {
                var key = Console.ReadKey(intercept: true);
                if (key.Key == ConsoleKey.Enter) break;
                if (key.Key == ConsoleKey.Backspace) { if (length > 0) value[--length] = '\0'; continue; }
                if (key.KeyChar == '\0') continue;
                if (length == value.Length) return null;
                value[length++] = key.KeyChar;
            }
            return length == 0 ? null : new ChannelSecret(value.AsSpan(0, length));
        }
        finally { Array.Clear(value); Console.WriteLine(); }
    }
}
