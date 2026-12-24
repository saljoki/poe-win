using System.Collections.Immutable;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Poe.Collaboration.Channels;
using Poe.Contracts;

namespace PoeWin;

// PoeWin.exe rooms-channel ...: the local operator's steps for a Rooms chat channel, from an elevated console. They print
// fixed codes and the one-time enrollment code, never a credential, phone number or Telegram ID. Only approve prints more:
// the message, and the last digits of the ID it would go to.
internal sealed class ChannelCommands(ChannelFiles files, IChannelSecretStore secrets, Func<ReservedLanes> reserved, TextWriter output,
    Func<ChannelSecret?> readSecret, bool live, HttpMessageHandler? handler = null, TimeProvider? clock = null,
    Func<Guid, long, CancellationToken, Task<Message?>>? readMessage = null, Func<bool>? confirm = null, int width = 80)
{
    internal const string Usage = """
        Usage: PoeWin rooms-channel status
               PoeWin rooms-channel store|bind|pause|resume|revoke telegram|whatsapp
               PoeWin rooms-channel allow telegram|whatsapp <short-name> <room-id> <days 1-30> [--status]
               PoeWin rooms-channel deny telegram|whatsapp <short-name>
               PoeWin rooms-channel approve telegram|whatsapp <short-name> <message-number>
        """;
    readonly TimeProvider clock = clock ?? TimeProvider.System;

    internal static async Task<int> RunAsync(string home, string[] args)
    {
        // A wrong command never reaches the Rooms files.
        if (!Known(args)) { Console.Error.WriteLine(Usage); return 2; }
        bool approving = args[0] == "approve";
        // Consent needs a person who has seen the message.
        if (approving && (Console.IsInputRedirected || Console.IsOutputRedirected)) { Console.Error.WriteLine("Approve a message at the console; redirected input or output is refused."); return 1; }
        var files = ChannelFiles.ForAdministrator(Path.Combine(home, "rooms"));
        using var stop = new CancellationTokenSource();
        // Only binding waits for the provider. Elsewhere Ctrl+C ends the process as usual.
        ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; stop.Cancel(); };
        if (args[0] == "bind") Console.CancelKeyPress += cancel;
        Encoding? usual = null;
        try
        {
            if (approving)
            {
                // The usual console encoding replaces characters it does not have, and the operator must see the real text.
                usual = Console.OutputEncoding;
                Console.OutputEncoding = Encoding.UTF8;
            }
            return await new ChannelCommands(files, ChannelSecretFiles.ForWindows(files.Secrets, files.CheckControlled), () => Lanes(home, Notifier.Unprotect),
                Console.Out, ReadSecret, RoomsChannels.LiveApproved, readMessage: (room, number, ct) => ReadMessageAsync(files, room, number, ct),
                confirm: () => Console.ReadLine() == "yes", width: approving ? Console.WindowWidth : 80).ExecuteAsync(args, stop.Token);
        }
        catch (OperationCanceledException) { Console.Error.WriteLine("Cancelled."); return 1; }
        finally
        {
            Console.CancelKeyPress -= cancel;
            if (usual is not null) Console.OutputEncoding = usual;
        }
    }

    static bool Known(string[] args) => args is ["status"] ||
        args is [_, "telegram" or "whatsapp", ..] && args is ["store" or "bind" or "pause" or "resume" or "revoke", _] or ["deny", _, _]
            or ["approve", _, _, _] or ["allow", _, _, _, _] or ["allow", _, _, _, _, "--status"];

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
                Paused = true, Rooms = [.. entry.Rooms.Select(r => r with { GrantId = Guid.NewGuid(), Approval = null })]
            }, "paused"),
            ("resume", []) => Change(channel, entry => entry with { Paused = false }, "resumed; select the room again"),
            ("allow", [var alias, var room, var days]) => Allow(channel, alias, room, days, false),
            ("allow", [var alias, var room, var days, "--status"]) => Allow(channel, alias, room, days, true),
            ("deny", [var alias]) => Deny(channel, alias),
            ("approve", [var alias, var number]) => await ApproveAsync(channel, alias, number, cancellation),
            _ => Help()
        };
    }

    int Help() { output.WriteLine(Usage); return 2; }
    int Say(ChatChannel channel, string code, bool ok) { output.WriteLine($"{ChannelFiles.Name(channel)}: {code}"); return ok ? 0 : 1; }

    // Every command that changes something decides and saves in here, from the configuration as it is now, so it cannot undo
    // what another console has just done. The change neither asks nor prints: a person takes time, and a console stops a
    // program that prints while text in the window is selected. Neither may keep the others waiting.
    int Alone(ChatChannel channel, Func<ChannelSettings, (string Code, bool Ok)> change)
    {
        string code = "busy; another rooms-channel command is running, try again";
        bool ok = false;
        using (var held = files.Hold(clock))
            if (held is not null) (code, ok) = change(files.Load());
        return Say(channel, code, ok);
    }

    // Until the owner approves a live account there is no use for a real credential, so none is accepted.
    int Store(ChatChannel channel)
    {
        if (!live) return Say(channel, "live-not-approved", false);
        if (files.Load().Find(channel) is not null) return Say(channel, "already-enrolled; revoke first", false);
        var lanes = reserved();
        files.Prepare();
        using var secret = readSecret();
        if (secret is null) return Say(channel, "no-credential", false);
        return Alone(channel, settings =>
        {
            if (settings.Find(channel) is not null) return ("already-enrolled; revoke first", false);
            var outcome = ChannelEnrollment.StoreCredential(new(channel, ChannelSettings.Account), secret, secrets, lanes);
            return (outcome.Reason, outcome.Status == EnrollmentStatus.Stored);
        });
    }

    async Task<int> BindAsync(ChatChannel channel, CancellationToken cancellation)
    {
        if (!live) return Say(channel, "live-not-approved", false);
        if (files.Load().Find(channel) is not null) return Say(channel, "already-enrolled; revoke first", false);
        var lanes = reserved();
        files.Prepare();
        var challenge = ChannelEnrollment.Challenge(clock);
        output.WriteLine($"Send this from your phone to the new Rooms account within {ChannelEnrollment.ChallengeLifetime.TotalMinutes:0} minutes: {challenge.Code}");
        string cursor = files.Cursor(channel);
        string? credential = Credential();
        var outcome = channel == ChatChannel.Telegram
            ? await ChannelEnrollment.BindTelegramAsync(ChannelSettings.Account, challenge, cursor, secrets, lanes, handler, null, clock, cancellation)
            : await ChannelEnrollment.BindWhatsAppAsync(ChannelSettings.Account, challenge, cursor, secrets, lanes, handler, null, clock, cancellation);
        if (outcome is not { Status: EnrollmentStatus.Bound, Record: { } record }) return Say(channel, outcome.Reason, false);
        return Alone(channel, settings =>
        {
            if (settings.Find(channel) is not null) return ("already-enrolled; revoke first", false);
            // A revoke that is done has removed the credential. The phone must not come back after it.
            if (Credential() is not { } now || now != credential) return ("credential-changed; revoke, then start again", false);
            // Bound to nobody's rooms yet: each room is allowed separately.
            files.Save(settings.With(channel, new(record, false, [])));
            return ("bound", true);
        });

        string? Credential()
        {
            using var secret = secrets.Read(new(channel, ChannelSettings.Account));
            return secret?.Digest();
        }
    }

    // The configuration goes first: a host that is still running refuses its next command at once.
    int Revoke(ChatChannel channel)
    {
        int code = Alone(channel, settings =>
        {
            files.Save(settings.With(channel, null));
            var outcome = ChannelEnrollment.Revoke(new(channel, ChannelSettings.Account), secrets, files.Cursor(channel));
            return (outcome.Reason, outcome.Status == EnrollmentStatus.Revoked);
        });
        if (code == 0) output.WriteLine("Now revoke it at the provider too: @BotFather /revoke for Telegram, or a new API key for the WhatsApp agent.");
        return code;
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

    // Consent for one message to leave this machine. The operator sees the exact text and the phone first, and the
    // approval fits only those. The host checks everything again when the phone asks.
    async Task<int> ApproveAsync(ChatChannel channel, string alias, string number, CancellationToken cancellation)
    {
        if (!long.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out long sequence) || sequence is < 1 or > Wire.MaxExactInteger) return Help();
        if (files.Load().Find(channel) is not { } entry) return Say(channel, "not-enrolled", false);
        if (entry.Paused) return Say(channel, "paused; resume first", false);
        if (entry.Rooms.FirstOrDefault(r => r.Alias == alias && r.ExpiresUtc > clock.GetUtcNow()) is not { } room) return Say(channel, "room-not-allowed", false);
        Message? message;
        try { message = readMessage is null ? null : await readMessage(room.RoomId, sequence, cancellation); }
        catch (Exception e) when (e is HttpRequestException or ContractException) { return Say(channel, "rooms-unavailable; start the Rooms host", false); }
        if (message is null || !RoomChannel.Showable(message, room.RoomId, sequence)) return Say(channel, "no-such-message, or not one a phone may receive", false);
        if (SecretScreen.Matches(SecretScan.Matches, message.Content)) return Say(channel, "credential-refused", false);
        // Text that would hide or reorder itself on the console cannot be approved by reading it.
        if (!Pipeline.PlanTextSafe(message.Content.Replace("\r\n", "\n"))) return Say(channel, "hidden-characters-refused", false);
        if (width < 40) return Say(channel, "window-too-narrow; widen it and try again", false);

        output.WriteLine($"Message {sequence} of the room {alias}:");
        string[] rows = [.. Rows(message.Content, width)];
        foreach (string row in rows) output.WriteLine(row);
        output.WriteLine($"It would go through {channel} to the phone bound on {entry.Enrollment.BoundUtc.ToString("yyyy-MM-dd HH:mm'Z'", CultureInfo.InvariantCulture)}, ID ending {entry.Enrollment.CreatorId[^Math.Min(3, entry.Enrollment.CreatorId.Length)..]}.");
        output.WriteLine("It cannot be recalled, and the provider and the phone may keep it.");
        // Spaces or empty lines can push text out of the window. The count gives that away.
        output.Write($"Rows above: {rows.Length}. Characters: {message.Content.EnumerateRunes().Count()}. Type yes to approve sending it once: ");
        if (confirm?.Invoke() != true) return Say(channel, "not-approved", false);

        return Alone(channel, settings =>
        {
            // The approval is for what was shown. A channel changed in the meantime needs a new look.
            if (settings.Find(channel) is not { Paused: false } current || current.Enrollment != entry.Enrollment || !current.Rooms.Contains(room))
                return ("changed; approve it again", false);
            var now = clock.GetUtcNow();
            if (room.ExpiresUtc <= now) return ("room-not-allowed", false);
            // The phone cannot use the approval after the room's own grant ends.
            var expires = room.ExpiresUtc - now < ChannelApproval.Lifetime ? room.ExpiresUtc : now + ChannelApproval.Lifetime;
            var approval = new ChannelApproval(Guid.NewGuid(), ChannelApproval.DigestOf(new(channel, entry.Enrollment.Account, entry.Enrollment.CreatorId), room.GrantId, message), expires);
            // One approval at a time: a new one replaces the channel's last.
            files.Save(settings.With(channel, current with { Rooms = [.. current.Rooms.Select(r => r with { Approval = r == room ? approval : null })] }));
            return ($"approved until {Time(expires)}; on the phone select {alias}, then send /room show {sequence}", true);
        });
    }

    static string Time(DateTimeOffset utc) => utc.ToString("HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    // A message as rows of the window. No two messages give the same rows: a bar starts a line of the text, a colon goes on
    // with a line that was too long, and a character that could be missed or mistaken is shown as its number. That covers the
    // last space of a row, which a console does not show, and a < that would read as the start of such a number. The bar or
    // colon also keeps the text from passing for a line of this command, so every row needs one.
    internal static IEnumerable<string> Rows(string text, int width)
    {
        // Four columns for the mark, seven so that the last space always has room for its number, and one that stays free:
        // some consoles wrap when the last column is filled.
        int columns = width - 12;
        foreach (string line in text.Split('\n'))
        {
            string mark = "  | ";
            var row = new StringBuilder();
            int used = 0, at = 0;
            foreach (var rune in line.EnumerateRunes())
            {
                string shown = Unclear(rune) || string.CompareOrdinal(line, at, "<U+", 0, 3) == 0 ? $"<U+{rune.Value:X4}>" : rune.ToString();
                at += rune.Utf16SequenceLength;
                // Two columns for every character outside ASCII: a console gives none more.
                int size = rune.IsAscii || shown.Length > 2 ? shown.Length : 2;
                if (used + size > columns) { yield return mark + Closed(row); mark = "  : "; row.Clear(); used = 0; }
                row.Append(shown);
                used += size;
            }
            yield return mark + Closed(row);
        }

        static string Closed(StringBuilder row) => row.Length > 0 && row[^1] == ' ' ? row.ToString(0, row.Length - 1) + "<U+0020>" : row.ToString();
    }

    // Takes no space of its own, or is blank without being a space. The last blanks are the fillers of Hangul, Braille,
    // hieroglyphs and music, which Unicode files under letters and symbols.
    static bool Unclear(Rune rune) => rune.Value != ' ' && Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark or
        UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or UnicodeCategory.SpaceSeparator or UnicodeCategory.Control ||
        rune.Value is 0x115F or 0x1160 or 0x3164 or 0xFFA0 or 0x2800 or 0x13441 or 0x13442 or 0x1D159;

    // The rooms data folder admits only the host account, so the operator reads a message as the browser does: from the
    // running host, with the enrolled operator certificate.
    static async Task<Message?> ReadMessageAsync(ChannelFiles files, Guid room, long sequence, CancellationToken cancellation)
    {
        var file = new FileInfo(files.Pilot);
        files.Check(file);
        var options = RoomsPilot.ReadOptions(file);
        using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadOnly);
        using var certificate = store.Certificates.FirstOrDefault(c => c.HasPrivateKey && OperatorConsole.Authorized(c, options.OperatorCertificate)) ??
            throw new InvalidOperationException("The Rooms operator certificate is not in this account's Personal store.");
        return await ReadMessageAsync(options, certificate, room, sequence, cancellation);
    }

    internal static async Task<Message?> ReadMessageAsync(RoomsPilot.Options options, X509Certificate2 certificate, Guid room, long sequence, CancellationToken cancellation)
    {
        using var handler = new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false, UseCookies = false, ClientCertificateOptions = ClientCertificateOption.Manual,
            ServerCertificateCustomValidationCallback = (_, server, _, _) =>
                string.Equals(server?.GetCertHashString(HashAlgorithmName.SHA256), options.ServerCertificate, StringComparison.OrdinalIgnoreCase) };
        handler.ClientCertificates.Add(certificate);
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = Wire.MaxFrameBytes };
        try
        {
            using var response = await client.GetAsync($"https://127.0.0.1:{options.Port}{RoomApi.Prefix}/rooms/{room:D}/messages?after={sequence - 1}&limit=1", cancellation);
            if (response.StatusCode == HttpStatusCode.NotFound) return null;
            response.EnsureSuccessStatusCode();
            return Wire.Decode<Page<Message>>(await response.Content.ReadAsByteArrayAsync(cancellation)).Items.FirstOrDefault();
        }
        catch (OperationCanceledException e) when (!cancellation.IsCancellationRequested) { throw new HttpRequestException("The Rooms host did not answer.", e); }
    }

    int Change(ChatChannel channel, Func<ChannelEntry, ChannelEntry> change, string done) => Alone(channel, settings =>
    {
        if (settings.Find(channel) is not { } entry) return ("not-enrolled", false);
        files.Save(settings.With(channel, change(entry)));
        return (done, true);
    });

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
                    (room.Status ? ", may send room status" : "") +
                    (room.Approval is { } approval && approval.Live(now) ? $", one message approved until {Time(approval.ExpiresUtc)} unless it has been sent" : ""));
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
