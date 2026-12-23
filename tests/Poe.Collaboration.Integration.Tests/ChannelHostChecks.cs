using System.Collections.Immutable;
using System.Net;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Poe.Collaboration.Channels;
using Poe.Collaboration.Engine;
using Poe.Contracts;
using PoeWin;

// The Rooms host's chat channels (#126, #119), against an in-memory Telegram. No account, credential or network.
internal static class ChannelHostChecks
{
    const long Bot = 7000000001, Creator = 123456789, Stranger = 555666777;
    const string Token = "7000000001:SYNTHETIC-rooms-bot-token-000000000", AlertToken = "7000000002:SYNTHETIC-alert-bot-token-000000000";
    static readonly ChannelSecretName Telegram = new(ChatChannel.Telegram, ChannelSettings.Account);

    static void Check(bool value, string name)
    {
        if (!value) throw new InvalidOperationException("FAIL channels: " + name);
        Console.WriteLine("PASS channels: " + name);
    }

    static void Refuses<T>(Action action, string name) where T : Exception
    {
        try { action(); }
        catch (T) { Check(true, name); return; }
        throw new InvalidOperationException("FAIL channels: " + name);
    }

    internal static async Task Run(X509Certificate2 server, X509Certificate2 peer)
    {
        Secrets();
        if (OperatingSystem.IsWindows() && !ChannelFiles.Elevated())
        {
            if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true") throw new InvalidOperationException("Windows CI must run the elevated channel checks.");
            Console.WriteLine("SKIP channels: the rooms folder needs an elevated Windows console");
            return;
        }
        Settings();
        await Reports();
        await Commands();
        await Cleanup();
        await Host(server, peer);
        if (OperatingSystem.IsWindows()) WindowsAccess();
        else Console.WriteLine("SKIP channels: machine DPAPI and folder access need Windows");
    }

    // The rooms folder as an administrator sets it up: the host account may read it and add folders, and nothing more.
    static string RoomsFolder(string? path = null)
    {
        path ??= Path.Combine(Path.GetTempPath(), "poe-rooms-channels-" + Guid.NewGuid().ToString("N"));
        if (!OperatingSystem.IsWindows()) { MakePrivate(path); return path; }
        using var self = WindowsIdentity.GetCurrent();
        new DirectoryInfo(path).Create((DirectorySecurity)Access(true, null, HostRules(self.User!)));
        return path;
    }

    static ChannelFiles Files(string root) => OperatingSystem.IsWindows() ? ChannelFiles.ForAdministrator(root) : ChannelFiles.ForHost(root);

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    const InheritanceFlags Inside = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    static FileSystemAccessRule[] HostRules(SecurityIdentifier host) =>
        [new(host, FileSystemRights.ReadAndExecute, Inside, PropagationFlags.None, AccessControlType.Allow),
            new(host, FileSystemRights.CreateDirectories, AccessControlType.Allow)];

    // SYSTEM and Administrators full, Administrators as owner unless another is named, and the given rules.
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    static FileSystemSecurity Access(bool folder, SecurityIdentifier? owner, params FileSystemAccessRule[] rules)
    {
        FileSystemSecurity acl = folder ? new DirectorySecurity() : new FileSecurity();
        acl.SetAccessRuleProtection(true, false);
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        acl.SetOwner(owner ?? administrators);
        foreach (var sid in new[] { new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), administrators })
            acl.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, folder ? Inside : InheritanceFlags.None, PropagationFlags.None, AccessControlType.Allow));
        foreach (var rule in rules) acl.AddAccessRule(rule);
        return acl;
    }

    // Reversible and obviously not protection: it lets the file format be checked on any system.
    static byte[] Flip(byte[] bytes) => [.. bytes.Select(b => (byte)(b ^ 0x5a))];

    static void Share(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
            if (Directory.Exists(path))
            {
                var folder = new DirectoryInfo(path);
                var acl = folder.GetAccessControl();
                acl.AddAccessRule(new FileSystemAccessRule(users, FileSystemRights.Read, AccessControlType.Allow));
                folder.SetAccessControl(acl);
            }
            else
            {
                var file = new FileInfo(path);
                var acl = file.GetAccessControl();
                acl.AddAccessRule(new FileSystemAccessRule(users, FileSystemRights.Read, AccessControlType.Allow));
                file.SetAccessControl(acl);
            }
        }
        else File.SetUnixFileMode(path, File.GetUnixFileMode(path) | UnixFileMode.GroupRead);
    }

    static string? Value(IChannelSecretStore store, ChannelSecretName name)
    {
        using var secret = store.Read(name);
        return secret is null ? null : Encoding.UTF8.GetString(secret.ExportUtf8());
    }

    static void Put(IChannelSecretStore store, ChannelSecretName name, string value)
    {
        using var secret = new ChannelSecret(value);
        store.Write(name, secret);
    }

    static void Secrets()
    {
        string folder = Integration.PrivateDirectory();
        try
        {
            var store = new ChannelSecretFiles(folder, item => RoomsPilot.CheckPrivate(item), Flip, Flip);
            string PathOf(ChannelSecretName name) => Path.Combine(folder, name.Name + ".dpapi");
            var whatsapp = new ChannelSecretName(ChatChannel.WhatsApp, "rooms");
            Check(store.Read(Telegram) is null && !store.Delete(Telegram), "an absent credential reads as none");
            Put(store, Telegram, Token);
            Check(Value(store, Telegram) == Token && store.Read(whatsapp) is null, "a credential is returned for its own name only");
            Check(!File.ReadAllText(PathOf(Telegram), Encoding.Latin1).Contains(Token), "the file holds the protected form");
            Put(store, Telegram, Token + "2");
            Check(Value(store, Telegram) == Token + "2" && Directory.GetFiles(folder).Length == 1, "a new credential replaces the old one and leaves no copy");

            File.Copy(PathOf(Telegram), PathOf(whatsapp));
            Check(store.Read(whatsapp) is null, "a copied credential is refused under another name");
            File.WriteAllBytes(PathOf(whatsapp), Flip(Encoding.UTF8.GetBytes("opaque-chat-lane-key")));
            Check(store.Read(whatsapp) is null, "another lane's credential file is refused");
            var upper = new ChannelSecretName(ChatChannel.Telegram, "ROOMS");
            // Windows file names ignore case, so there both names already reach the same file.
            if (!File.Exists(PathOf(upper))) File.Copy(PathOf(Telegram), PathOf(upper));
            Check(store.Read(upper) is null, "a name that differs only by case is another credential");
            File.WriteAllBytes(PathOf(whatsapp), []);
            Check(store.Read(whatsapp) is null, "an empty credential file is refused");
            File.WriteAllBytes(PathOf(whatsapp), new byte[17 * 1024]);
            Check(store.Read(whatsapp) is null, "an oversized credential file is refused");
            var failing = new ChannelSecretFiles(folder, item => RoomsPilot.CheckPrivate(item), Flip, _ => throw new CryptographicException());
            Check(failing.Read(Telegram) is null, "a credential Windows cannot open reads as none");
            Refuses<ArgumentException>(() => store.Delete(new(ChatChannel.Telegram, "../rooms")), "a name cannot leave the folder");

            if (OperatingSystem.IsLinux())
            {
                File.Delete(PathOf(whatsapp));
                Put(store, whatsapp, "opaque-rooms-agent-key");
                CreateHardLink(PathOf(whatsapp), Path.Combine(folder, "second-link"));
                Check(store.Read(whatsapp) is null, "a credential with a second link is refused");
            }
            Share(PathOf(Telegram));
            Check(store.Read(Telegram) is null, "a credential other accounts can read is refused");
            Put(store, Telegram, Token);
            Check(Value(store, Telegram) == Token, "writing it again restores private access");
            Share(folder);
            Check(store.Read(Telegram) is null, "a credential in a shared folder is refused");
            Refuses<UnauthorizedAccessException>(() => Put(store, Telegram, Token), "a shared folder accepts no credential");
            Refuses<UnauthorizedAccessException>(() => store.Delete(Telegram), "a failed deletion is reported");
        }
        finally { Directory.Delete(folder, true); }
    }

    static void CreateHardLink(string existing, string link)
    {
        using var ln = System.Diagnostics.Process.Start("ln", [existing, link]);
        ln.WaitForExit();
        if (ln.ExitCode != 0) throw new IOException("Could not create the fixture link.");
    }

    static ChannelEnrollmentRecord Record(ChatChannel channel = ChatChannel.Telegram, long creator = Creator) =>
        new(channel, ChannelSettings.Account, Bot.ToString(), creator.ToString(), DateTimeOffset.UtcNow, 1);

    static ChannelRoom Allowed(string alias, Guid room, bool status = false, TimeSpan? lifetime = null) =>
        new(alias, room, Guid.NewGuid(), status, DateTimeOffset.UtcNow.Add(lifetime ?? TimeSpan.FromDays(1)));

    static void Settings()
    {
        string root = RoomsFolder();
        try
        {
            var files = Files(root);
            Check(files.Load().Channels.IsEmpty, "without a channel file nothing is enrolled");
            var room = Allowed("pilot", Guid.NewGuid(), true);
            var good = ChannelSettings.Empty.With(ChatChannel.Telegram, new(Record(), false, [room]));
            files.Save(good);
            var entry = files.Load().Find(ChatChannel.Telegram);
            Check(entry?.Enrollment == good.Channels[0].Enrollment && entry.Rooms.Single() == room, "the channel file round-trips");
            string json = File.ReadAllText(files.Settings);
            void Bad(ChannelEntry changed, string name) => Refuses<InvalidDataException>(() => files.Save(ChannelSettings.Empty.With(changed.Enrollment.Channel, changed)), name);
            Bad(new(Record() with { Account = "alerts" }, false, []), "another account name is refused");
            Bad(new(Record() with { CreatorId = "+15550102030" }, false, []), "a creator that is not a plain number is refused");
            Bad(new(Record() with { CreatorId = Bot.ToString() }, false, []), "a bot cannot be its own creator");
            Bad(new(Record(), false, [Allowed("Pilot", Guid.NewGuid())]), "an invalid short name is refused");
            Bad(new(Record(), false, [room, Allowed("pilot", Guid.NewGuid())]), "a repeated short name is refused");
            Bad(new(Record(), false, [room, Allowed("again", room.RoomId)]), "one room cannot have two grants");
            Bad(new(Record(), false, [.. Enumerable.Range(0, 17).Select(i => Allowed("r" + i, Guid.NewGuid()))]), "too many rooms are refused");
            Check(File.ReadAllText(files.Settings) == json, "a refused change leaves the file as it was");
            void Text(string text, string name) { File.WriteAllText(files.Settings, text); Refuses<InvalidDataException>(() => files.Load(), name); }
            Text(json.Replace("\"Version\": 1", "\"Version\": 2"), "a newer file version is refused");
            Text(json.Replace("\"Version\": 1", "\"Version\": 1, \"Live\": true"), "an unknown member is refused");
            Text(json.Replace("\"Version\": 1", "\"Version\": 1, \"Version\": 1"), "a repeated member is refused");
            Text("{\"Version\": 1}", "a missing member is refused");
            Text("null", "an empty document is refused");
            Text(json + new string(' ', 17 * 1024), "an oversized file is refused");
            File.WriteAllText(files.Settings, json);
            Share(files.Settings);
            Refuses<UnauthorizedAccessException>(() => files.Load(), "a channel file other accounts can read is refused");
            File.Delete(files.Settings);
            files.Save(good);
            Share(root);
            Refuses<UnauthorizedAccessException>(() => files.Load(), "a channel file in a shared rooms folder is refused");
            Refuses<UnauthorizedAccessException>(() => files.Save(good), "a shared rooms folder accepts no channel file");
        }
        finally { Directory.Delete(root, true); }
    }

    // The host account can write this file, and an elevated console prints it.
    static async Task Reports()
    {
        string root = RoomsFolder();
        try
        {
            var files = Files(root);
            files.Prepare();
            async Task<(int Code, string Text)> Status()
            {
                var output = new StringWriter();
                int code = await new ChannelCommands(files, new ChannelSecretFiles(files.Secrets, files.Check, Flip, Flip), () => throw new InvalidOperationException("asked"),
                    output, () => throw new InvalidOperationException("asked"), false).ExecuteAsync(["status"]);
                return (code, output.ToString());
            }
            Check(await Status() is (0, var none) && !none.Contains("Host report"), "status works before the host has written a report");
            var now = new DateTimeOffset(2026, 12, 23, 9, 30, 0, TimeSpan.Zero);
            var good = new ChannelHealthReport(now, true, [new(ChatChannel.Telegram, RouteState.Started, "started", true, 3, 2, 1, TransportFault.RateLimited, now.AddMinutes(1)),
                new(ChatChannel.WhatsApp, RouteState.Refused, "transport-failed", false, 0, 0, 0, null, null)]);
            ChannelFiles.Replace(files.Health, good.Write());
            Check(await Status() is (0, var running) && running.Contains("Host report: running, written 2026-12-23 09:30:00Z") &&
                running.Contains("  telegram: Started (started), handled 3, refused 2, faults 1, last fault RateLimited, waiting until 09:31:00Z") &&
                running.Contains("  whatsapp: Refused (transport-failed), handled 0, refused 0, faults 0"), "status shows a running host's report");
            ChannelFiles.Replace(files.Health, (good with { Running = false, Channels = [good.Channels[0] with { Running = false, LastFault = TransportFault.None, CooldownUntilUtc = null }] }).Write());
            Check(await Status() is (0, var stopped) && stopped.Contains("Host report: stopped") && !stopped.Contains("last fault"), "status shows a stopped host's report");

            string json = Encoding.UTF8.GetString(good.Write());
            const string Echo = "INJECTED";
            async Task Bad(string text, string name)
            {
                if (text == json) throw new InvalidOperationException("The fixture did not change: " + name);
                ChannelFiles.Replace(files.Health, Encoding.UTF8.GetBytes(text));
                Check(await Status() is (1, var shown) && shown.TrimEnd().EndsWith("Host report: unreadable", StringComparison.Ordinal) &&
                    !shown.Contains(Echo) && !shown.Contains('\u001b'), "a host report with " + name + " is not shown");
            }
            string[] lines = json.Split('\n');
            string Without(string member) => string.Join('\n', lines.Where(l => !l.Contains($"\"{member}\"")));
            await Bad("{}", "no members");
            await Bad("null", "no content");
            await Bad("", "no text");
            await Bad(Echo, "text that is not JSON");
            await Bad("[" + json + "]", "an array around it");
            await Bad(Without("Reason"), "a missing reason");
            await Bad(Without("WrittenUtc"), "no time");
            await Bad(Without("Handled"), "a missing counter");
            await Bad("{\"WrittenUtc\":\"2026-12-23T09:30:00+00:00\",\"Running\":true}", "no channels");
            await Bad("{\"WrittenUtc\":\"2026-12-23T09:30:00+00:00\",\"Running\":true,\"Channels\":null}", "null channels");
            await Bad("{\"WrittenUtc\":\"2026-12-23T09:30:00+00:00\",\"Running\":true,\"Channels\":[null]}", "a null channel");
            await Bad(json.Replace("\"started\"", "null"), "a null reason");
            await Bad(json.Replace("\"started\"", "\"" + Echo + "\\u001b[2J\""), "an unknown reason");
            await Bad(json.Replace("\"started\"", "\"feature-off\""), "a reason that belongs to another state");
            await Bad(json.Replace("\"transport-failed\"", "\"started\""), "a refused channel that says it started");
            await Bad(json.Replace("\"WhatsApp\"", "\"Telegram\""), "a repeated channel");
            await Bad(json.Replace("\"WhatsApp\"", "\"" + Echo + "\""), "an unknown channel");
            await Bad(json.Replace("\"WhatsApp\"", "\"7\""), "a numbered channel");
            await Bad(json.Replace("\"Refused\",", "\"" + Echo + "\","), "an unknown state");
            await Bad(json.Replace("\"RateLimited\"", "\"" + Echo + "\""), "an unknown fault");
            await Bad(json.Replace("\"RateLimited\"", "99"), "a numbered fault");
            foreach (string counter in new[] { "Handled\": 3", "Refused\": 2", "Faults\": 1" })
                await Bad(json.Replace(counter, counter.Insert(counter.Length - 1, "-")), "a negative counter");
            await Bad(json.Replace("\"Handled\": 3", "\"Handled\": 3, \"Handled\": 4"), "a repeated member");
            await Bad(json.Replace("\"Handled\": 3", "\"Handled\": 3, \"" + Echo + "\": 4"), "an unknown member");
            await Bad(json.Replace("09:30:00+00:00", "09:30:00+01:00"), "a local time");
            await Bad(json.Replace("09:31:00+00:00", "09:31:00+01:00"), "a local waiting time");
            await Bad(json + new string(' ', 9000), "too many bytes");
            if (OperatingSystem.IsLinux())
            {
                ChannelFiles.Replace(files.Health, good.Write());
                CreateHardLink(files.Health, Path.Combine(root, "second-link"));
                Check(await Status() is (1, var linked) && linked.Contains("Host report: unreadable"), "a host report with a second link is not shown");
            }
        }
        finally { Directory.Delete(root, true); }
    }

    // Telegram as the transport sees it. An idle poll waits, as the real long poll does.
    sealed class FakeTelegram : HttpMessageHandler
    {
        readonly Lock gate = new();
        readonly SortedDictionary<long, object> updates = [];
        readonly List<(long Chat, string Text)> sent = [];
        TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        long next = 100, confirmed;
        // Telegram times have one-second precision, and a short command must be later than its selection.
        long time = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 120;
        internal int Requests;
        internal IReadOnlyList<(long Chat, string Text)> Sent { get { lock (gate) return [.. sent]; } }

        internal long Say(string text, long sender = Creator, long? message = null, long? date = null)
        {
            lock (gate)
            {
                long id = ++next;
                updates[id] = new { update_id = id, message = new { message_id = message ?? id, from = new { id = sender, is_bot = false },
                    chat = new { id = sender, type = "private" }, date = date ?? ++time, text } };
                Signal();
                return id;
            }
        }

        void Signal() { var done = changed; changed = new(TaskCreationOptions.RunContinuationsAsynchronously); done.SetResult(); }

        // The transport confirms an update only after the worker has finished with it.
        internal async Task HandledAsync(long id)
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            while (true)
            {
                Task wait;
                lock (gate) { if (confirmed > id) return; wait = changed.Task; }
                await wait.WaitAsync(limit.Token);
            }
        }

        internal async Task TellAsync(string text, long sender = Creator) => await HandledAsync(Say(text, sender));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
        {
            Interlocked.Increment(ref Requests);
            if (!request.RequestUri!.AbsoluteUri.StartsWith("https://api.telegram.org/bot" + Token + "/", StringComparison.Ordinal))
                throw new InvalidOperationException("Unexpected provider request.");
            string method = request.RequestUri.AbsolutePath.Split('/')[^1];
            using var body = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(cancellation));
            object result;
            switch (method)
            {
                case "getMe": result = new { id = Bot, is_bot = true }; break;
                case "sendMessage":
                    long chat = body.RootElement.GetProperty("chat_id").GetInt64();
                    lock (gate) sent.Add((chat, body.RootElement.GetProperty("text").GetString()!));
                    result = new { message_id = 1, chat = new { id = chat } };
                    break;
                case "getUpdates":
                    long offset = body.RootElement.TryGetProperty("offset", out var from) ? from.GetInt64() : 0;
                    while (true)
                    {
                        Task wait;
                        lock (gate)
                        {
                            if (offset > confirmed) { confirmed = offset; Signal(); }
                            foreach (long old in updates.Keys.Where(k => k < offset).ToArray()) updates.Remove(old);
                            if (updates.Count > 0) { result = updates.Values.ToArray(); break; }
                            wait = changed.Task;
                        }
                        await wait.WaitAsync(cancellation);
                    }
                    break;
                default: throw new InvalidOperationException("Unexpected provider method.");
            }
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(new { ok = true, result })) };
        }
    }

    static async Task Commands()
    {
        string home = Integration.PrivateDirectory();
        try
        {
            string root = Path.Combine(home, "rooms");
            RoomsFolder(root);
            MakePrivate(Path.Combine(home, "state"));
            var files = Files(root);
            // On Windows only an elevated run creates these folders, with its own access rules (WindowsAccess).
            var store = new ChannelSecretFiles(files.Secrets, files.Check, Flip, Flip);
            using var telegram = new FakeTelegram();
            string offered = Token;
            int asked = 0;
            var output = new StringWriter();
            async Task<(int Code, string Text)> Do(string line, bool live = true)
            {
                output.GetStringBuilder().Clear();
                var commands = new ChannelCommands(files, store, () => ChannelCommands.Lanes(home, Flip), output,
                    () => { asked++; return new ChannelSecret(offered); }, live, telegram);
                int code = await commands.ExecuteAsync(line.Split(' '));
                return (code, output.ToString());
            }

            Check(!RoomsChannels.LiveApproved, "this build does not approve a live channel");
            foreach (string action in new[] { "store telegram", "bind telegram", "store whatsapp", "bind whatsapp" })
                Check(await Do(action, live: false) is (1, var text) && text.Contains("live-not-approved"), action + " is refused before approval");
            Check(asked == 0 && telegram.Requests == 0 && !Directory.EnumerateFileSystemEntries(root).Any(),
                "before approval no credential is asked for, no request is made and nothing is written");
            foreach (string line in new[] { "store", "store sms", "store telegram extra", "erase telegram", "allow telegram pilot not-a-room 5",
                $"allow telegram pilot {Guid.NewGuid()} 31", $"allow telegram pilot {Guid.NewGuid()} 0", $"allow telegram pilot {Guid.NewGuid()} 5 --all" })
                Check((await Do(line)).Code == 2, $"'{line.Split(' ')[0]}' with a wrong argument shows the usage");
            Check(!Directory.EnumerateFileSystemEntries(root).Any(), "a wrong command writes nothing");
            foreach (string line in new[] { "pause telegram", "resume telegram", $"allow telegram pilot {Guid.NewGuid()} 5", "deny telegram pilot" })
                Check((await Do(line)).Code == 1 && !File.Exists(files.Settings), $"'{line.Split(' ')[0]}' needs an enrolled channel");

            if (!OperatingSystem.IsWindows())
            {
                File.WriteAllBytes(Path.Combine(home, "state", "telegram.dpapi"),
                    Flip(JsonSerializer.SerializeToUtf8Bytes(new TelegramConfig(AlertToken, "1"))));
                offered = AlertToken;
                Check(await Do("store telegram") is (1, var same) && same.Contains("reserved-lane") && store.Read(Telegram) is null, "the alert bot's token is refused");
                offered = AlertToken[..^1] + "9";
                Check((await Do("store telegram")).Text.Contains("reserved-lane"), "the alert bot is refused with another token");
                MakePrivate(Path.Combine(home, "whatsapp"));
                File.WriteAllBytes(Path.Combine(home, "whatsapp", "key.dpapi"), Flip(Encoding.UTF8.GetBytes("opaque-chat-lane-key")));
                offered = "opaque-chat-lane-key";
                Check((await Do("store whatsapp")).Text.Contains("reserved-lane"), "the chat agent's key is refused");
                var blind = new ChannelCommands(files, store, () => ChannelCommands.Lanes(home, _ => throw new CryptographicException()), output,
                    () => throw new InvalidOperationException("asked"), true, telegram);
                try { await blind.ExecuteAsync(["store", "telegram"]); throw new InvalidOperationException("FAIL channels: an unreadable lane was ignored"); }
                catch (CryptographicException) { Check(true, "an existing lane that cannot be read stops the command"); }

                offered = Token;
                Check((await Do("bind telegram")).Text.Contains("credential-unavailable"), "binding needs a stored credential");
                Check(await Do("store telegram") is (0, var stored) && !stored.Contains(Token) && Value(store, Telegram) == Token, "a separate credential is stored and never shown");
                var binding = Do("bind telegram");
                while (!output.ToString().Contains("ROOMS-")) await Task.Delay(10);
                string code = output.ToString().Split(": ")[1].Trim();
                telegram.Say("hello", Stranger);
                telegram.Say(code, date: DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                var bound = await binding.WaitAsync(TimeSpan.FromSeconds(20));
                var entry = files.Load().Find(ChatChannel.Telegram);
                Check(bound.Code == 0 && entry is { Paused: false, Rooms.IsEmpty: true } && entry.Enrollment.CreatorId == Creator.ToString(),
                    "the phone that sends the code is bound, with no room allowed");
                Check((await Do("bind telegram")).Text.Contains("already-enrolled") && (await Do("store telegram")).Text.Contains("already-enrolled"),
                    "an enrolled channel must be revoked before it is enrolled again");

                var room = Guid.NewGuid();
                await Do($"allow telegram pilot {room} 5");
                var first = files.Load().Find(ChatChannel.Telegram)!.Rooms.Single();
                await Do($"allow telegram pilot {room} 5 --status");
                var second = files.Load().Find(ChatChannel.Telegram)!.Rooms.Single();
                Check(first is { Status: false } && second.Status && first.GrantId != second.GrantId, "allowing a room again issues a new grant");
                await Do("pause telegram");
                var paused = files.Load().Find(ChatChannel.Telegram)!;
                Check(paused.Paused && paused.Rooms.Single() is var kept && kept.GrantId != second.GrantId && kept == second with { GrantId = kept.GrantId },
                    "pausing keeps the room and its expiry under a new grant");
                var status = await Do("status");
                Check(status.Text.Contains("telegram: enrolled, paused") && status.Text.Contains("pilot: until") && status.Text.Contains("whatsapp: not enrolled") &&
                    !status.Text.Contains(Creator.ToString()) && !status.Text.Contains(Bot.ToString()) && !status.Text.Contains(room.ToString()),
                    "status shows no account, creator or room ID");
                Check(await Do("resume telegram") is (0, var resumed) && resumed.Contains("select the room again") && !files.Load().Find(ChatChannel.Telegram)!.Paused, "a paused channel can be resumed");
                Check((await Do("deny telegram pilot")).Code == 0 && files.Load().Find(ChatChannel.Telegram)!.Rooms.IsEmpty &&
                    (await Do("deny telegram pilot")).Code == 1, "a room can be denied once");
                Check((await Do("revoke telegram", live: false)).Code == 0 && files.Load().Channels.IsEmpty && store.Read(Telegram) is null &&
                    !File.Exists(files.Cursor(ChatChannel.Telegram)), "revoking works without approval and removes the enrollment, credential and position");
            }
            else Console.WriteLine("SKIP channels: the enrollment walk-through runs on Linux; Windows checks the real folders and DPAPI");
        }
        finally { Directory.Delete(home, true); }
    }

    // The state folder belongs to the host account, and an administrator runs revoke. Whatever stands in the folder's or the
    // position's place, revoke removes nothing outside it and never reports a position it left behind as removed.
    static async Task Cleanup()
    {
        string home = Integration.PrivateDirectory();
        try
        {
            string root = Path.Combine(home, "rooms"), copy = Path.Combine(home, "older-copy");
            RoomsFolder(root);
            var files = Files(root);
            var store = new ChannelSecretFiles(files.Secrets, files.Check, Flip, Flip);
            string cursor = files.Cursor(ChatChannel.Telegram), kept = files.Store(ChatChannel.Telegram), other = Path.Combine(copy, Path.GetFileName(cursor));
            Directory.CreateDirectory(copy);
            File.WriteAllText(other, "older");

            async Task Revoke(string what, bool clean, Action arrange)
            {
                files.Prepare();
                files.Save(ChannelSettings.Empty.With(ChatChannel.Telegram, new(Record(), false, [])));
                arrange();
                var output = new StringWriter();
                int code = await new ChannelCommands(files, store, () => throw new InvalidOperationException("asked"), output,
                    () => throw new InvalidOperationException("asked"), false).ExecuteAsync(["revoke", "telegram"]);
                Check(clean ? code == 0 && !output.ToString().Contains("cursor-failed") : code == 1 && output.ToString() == "telegram: cursor-failed" + Environment.NewLine,
                    "revoke with " + what + (clean ? " succeeds" : " reports that the position was not removed"));
                Check(files.Load().Channels.IsEmpty, "revoke with " + what + " removes the enrollment first");
                Check(File.ReadAllText(other) == "older" && Directory.EnumerateFileSystemEntries(copy).Count() == 1, "revoke with " + what + " leaves the other copy alone");
            }
            void Replace(string path, Action put)
            {
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) Unlink(path);
                else if (Directory.Exists(path)) Directory.Delete(path, true);
                else File.Delete(path);
                put();
            }

            await Revoke("a saved position", true, () => { File.WriteAllText(cursor, "position"); File.WriteAllText(kept, "claims"); });
            Check(!File.Exists(cursor) && File.ReadAllText(kept) == "claims", "revoke removes the position and keeps the claims");
            await Revoke("no position", true, () => { });
            await Revoke("no state folder", true, () => Replace(files.State, () => { }));

            await Revoke("a linked state folder", false, () => Replace(files.State, () => LinkFolder(files.State, copy)));
            Unlink(files.State);
            string empty = Path.Combine(home, "empty");
            Directory.CreateDirectory(empty);
            await Revoke("a linked state folder that holds no position", false, () => Replace(files.State, () => LinkFolder(files.State, empty)));
            Unlink(files.State);
            await Revoke("a state folder linked to nothing", false, () => Replace(files.State, () => { LinkFolder(files.State, empty); Directory.Delete(empty); }));
            Unlink(files.State);
            await Revoke("a file in place of the state folder", false, () => Replace(files.State, () => File.WriteAllText(files.State, "file")));
            File.Delete(files.State);

            await Revoke("a folder in place of the position", false, () => Directory.CreateDirectory(cursor));
            Check(Directory.Exists(cursor), "revoke leaves a folder in place of the position alone");
            Directory.Delete(cursor);
            await Revoke("a linked position", false, () => File.CreateSymbolicLink(cursor, other));
            File.Delete(cursor);
            await Revoke("a position linked to nothing", false, () => File.CreateSymbolicLink(cursor, Path.Combine(copy, "missing")));
            File.Delete(cursor);
            await Revoke("a linked folder in place of the position", false, () => LinkFolder(cursor, copy));
            Unlink(cursor);
            await Revoke("a position again", true, () => File.WriteAllText(cursor, "position"));
            Check(!File.Exists(cursor), "revoke removes the position once nothing stands in its way");
        }
        finally { Directory.Delete(home, true); }
    }

    // A junction on Windows, which an ordinary account can create.
    static void LinkFolder(string link, string target)
    {
        if (!OperatingSystem.IsWindows()) { Directory.CreateSymbolicLink(link, target); return; }
        using var made = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", ["/d", "/c", "mklink", "/J", link, target])
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        made.StandardOutput.ReadToEnd();
        made.WaitForExit();
        if (made.ExitCode != 0 || (File.GetAttributes(link) & FileAttributes.ReparsePoint) == 0) throw new InvalidOperationException("The junction was not created.");
    }

    static void Unlink(string link)
    {
        if (OperatingSystem.IsWindows()) Directory.Delete(link); else File.Delete(link);
    }

    static void MakePrivate(string path)
    {
        if (!OperatingSystem.IsWindows()) { Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); return; }
        using var id = WindowsIdentity.GetCurrent();
        var acl = new DirectorySecurity();
        acl.SetAccessRuleProtection(true, false);
        acl.AddAccessRule(new FileSystemAccessRule(id.User!, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(path).Create(acl);
    }

    static async Task Host(X509Certificate2 server, X509Certificate2 peer)
    {
        string root = RoomsFolder(), data = Path.Combine(root, "data");
        var options = new RoomsPilot.Options(true, 18741, server.GetCertHashString(HashAlgorithmName.SHA256), peer.GetCertHashString(HashAlgorithmName.SHA256),
            ConfigVersion: 2, Features: new(Channels: true));
        try
        {
            var files = Files(root);
            files.Save(ChannelSettings.Empty);
            File.WriteAllText(files.Settings, "{}");
            try { await using var invalid = await RoomsPilot.BuildAsync(options, server, data); throw new InvalidOperationException("FAIL channels: damaged file accepted"); }
            catch (InvalidDataException) { Check(!Directory.Exists(data), "a damaged channel file stops the host before it creates its store"); }
            File.Delete(files.Settings);

            Guid pilot, other;
            await using (var host = await RoomsPilot.BuildAsync(options, server, data))
            {
                Check(host.Services.GetRequiredService<RoomsChannels>().Routes.Count == 0 && !Directory.Exists(files.State), "the feature alone enrolls nothing");
                (pilot, other) = (await RoomAsync(host, "Pilot"), await RoomAsync(host, "Other"));
            }
            void Save(bool paused, params ChannelRoom[] rooms) => files.Save(ChannelSettings.Empty.With(ChatChannel.Telegram, new(enrolled, paused, [.. rooms])));
            Save(false, Allowed("pilot", pilot));
            await using (var host = await RoomsPilot.BuildAsync(options, server, data))
            {
                var channels = host.Services.GetRequiredService<RoomsChannels>();
                await channels.StartAsync(default);
                await channels.StopAsync(default);
                Check(channels.Routes.Single() is { State: RouteState.Refused, Reason: "live-not-approved" } && !Directory.Exists(files.State) && !Directory.Exists(files.Secrets),
                    "an enrolled channel stays off in this build: no credential, position or store is opened");
                Check((await RoomTextAsync(host, pilot)).Length == 1, "the rooms work without the channel");
            }
            await using (var host = await RoomsPilot.BuildAsync(options with { Features = null }, server, data))
                Check(host.Services.GetService<RoomsChannels>() is null, "without the feature the channel code is not loaded");

            if (OperatingSystem.IsWindows()) { Console.WriteLine("SKIP channels: the delivery walk-through runs on Linux"); return; }
            var secrets = new Dictionary<string, string> { [Telegram.Name] = Token };
            using var telegram = new FakeTelegram();
            ChannelHooks Hooks(bool live = true) => new((record, cursor) => new TelegramRoomsTransport(record.Telegram(cursor), new MemorySecrets(secrets), telegram), live,
                HealthInterval: TimeSpan.FromMilliseconds(50), RetryDelay: TimeSpan.FromMilliseconds(20));
            await using (var host = await RoomsPilot.BuildAsync(options, server, data, channelHooks: Hooks(live: false)))
                Check(host.Services.GetRequiredService<RoomsChannels>().Routes.Single().Reason == "live-not-approved" && telegram.Requests == 0,
                    "the channel host refuses a live transport without the live switch as well");

            long repeated;
            await using (var host = await RoomsPilot.BuildAsync(options, server, data, channelHooks: Hooks()))
            {
                var channels = host.Services.GetRequiredService<RoomsChannels>();
                Check(channels.Routes.Single().State == RouteState.Started, "with approval the enrolled channel starts");
                await channels.StartAsync(default);
                await telegram.TellAsync("/room reply Too early.");
                await telegram.TellAsync("/room select pilot", Stranger);
                await telegram.TellAsync("Just chatting.");
                await telegram.TellAsync($"/room {other} select");
                await telegram.TellAsync("/room reply Still nowhere.");
                Check((await RoomTextAsync(host, pilot)).Length == 1 && (await RoomTextAsync(host, other)).Length == 1,
                    "nothing is posted before a selection, from a stranger, as chat or to a room that is not allowed");
                await telegram.TellAsync("/room select pilot");
                repeated = telegram.Say("/room reply What changed?");
                await telegram.HandledAsync(repeated);
                Check((await RoomTextAsync(host, pilot)).SequenceEqual(["Start.", "What changed?"]), "the creator's reply is posted into the selected room");
                await telegram.TellAsync("/room status");
                await telegram.TellAsync("/room show 1");
                Check(telegram.Sent.Count == 0, "no status or message text leaves without its permission");

                Save(false, Allowed("pilot", pilot, status: true));
                await telegram.TellAsync("/room reply Old selection.");
                Check((await RoomTextAsync(host, pilot)).Length == 2, "a new grant needs a new selection");
                await telegram.TellAsync("/room select pilot");
                await telegram.TellAsync("/room status");
                Check(telegram.Sent.Count == 1 && telegram.Sent[0].Chat == Creator && telegram.Sent[0].Text.Contains(pilot.ToString()) &&
                    !telegram.Sent[0].Text.Contains("What changed?"), "with permission the room status goes to the creator only");
                await telegram.TellAsync("/room show 1");
                Check(telegram.Sent.Count == 1, "message text is never sent");
                await telegram.TellAsync("/room reply The key is " + "ghp_" + new string('a', 36));
                Check((await RoomTextAsync(host, pilot)).Length == 2, "a reply that contains a credential is refused");

                await WaitAsync(() => File.Exists(files.Health));
                await channels.StopAsync(default);
                string health = File.ReadAllText(files.Health);
                Check(ChannelHealthReport.Parse(File.ReadAllBytes(files.Health)) is { Running: false, Channels: [{ Channel: ChatChannel.Telegram, State: RouteState.Started, Handled: > 0 }] } && !health.Contains(Creator.ToString()) && !health.Contains(Bot.ToString()) &&
                    !health.Contains(Token) && !health.Contains(pilot.ToString()), "the health file shows the stop and holds no ID or credential");
            }

            async Task Do(string line) => Check(await new ChannelCommands(files, new MemorySecrets(secrets), () => throw new InvalidOperationException("asked"), TextWriter.Null,
                () => throw new InvalidOperationException("asked"), true, telegram).ExecuteAsync(line.Split(' ')) == 0, $"'{line.Split(' ')[0]}' while the host runs");
            async Task<(int Pilot, int Other, int Sent)> Seen(WebApplication host) =>
                ((await RoomTextAsync(host, pilot)).Length, (await RoomTextAsync(host, other)).Length, telegram.Sent.Count);

            // A new host for each group: the transport polls at most 20 times a minute.
            Save(false, Allowed("pilot", pilot, status: true), Allowed("other", other, status: true));
            (int Pilot, int Other, int Sent) before;
            await using (var host = await RoomsPilot.BuildAsync(options, server, data, channelHooks: Hooks()))
            {
                var channels = host.Services.GetRequiredService<RoomsChannels>();
                await channels.StartAsync(default);
                await telegram.TellAsync("/room select pilot");
                before = await Seen(host);
                await Do($"allow telegram pilot {other} 5 --status");
                await Do($"allow telegram other {pilot} 5 --status");
                Check(files.Load().Find(ChatChannel.Telegram)!.Rooms.Select(r => (r.Alias, r.RoomId)).ToHashSet().SetEquals([("pilot", other), ("other", pilot)]),
                    "two short names can be swapped");
                await telegram.TellAsync("/room reply Selected before the swap.");
                await telegram.TellAsync("/room status");
                Check(await Seen(host) == before, "a selection made before its short name moved posts and shows nothing");
                foreach (string select in new[] { "/room select pilot", "/room select other", $"/room {pilot} select", $"/room {other} select" })
                {
                    await telegram.TellAsync(select);
                    await telegram.TellAsync("/room reply Selected after the swap.");
                    if (select == "/room select pilot") await telegram.TellAsync("/room status");
                }
                Check(await Seen(host) == before, "a moved short name reaches neither room until the host restarts");
                await channels.StopAsync(default);
            }
            await using (var host = await RoomsPilot.BuildAsync(options, server, data, channelHooks: Hooks()))
            {
                var channels = host.Services.GetRequiredService<RoomsChannels>();
                await channels.StartAsync(default);
                await telegram.TellAsync("/room select pilot");
                await telegram.TellAsync("/room reply After the restart.");
                await telegram.TellAsync("/room status");
                Check(await Seen(host) == (before.Pilot, before.Other + 1, before.Sent + 1) && (await RoomTextAsync(host, other))[^1] == "After the restart." &&
                    telegram.Sent[^1].Text.Contains(other.ToString()) && !telegram.Sent[^1].Text.Contains(pilot.ToString()),
                    "after a restart the short name reaches only its new room");

                foreach (bool delivery in new[] { false, true })
                {
                    string how = delivery ? "with a message during the pause" : "with no message during the pause";
                    before = await Seen(host);
                    await Do("pause telegram");
                    if (delivery) await telegram.TellAsync("/room reply While paused.");
                    await Do("resume telegram");
                    await telegram.TellAsync("/room reply Resumed.");
                    await telegram.TellAsync("/room status");
                    Check(await Seen(host) == before, "a pause ends the selection, " + how);
                    await telegram.TellAsync("/room select pilot");
                    await telegram.TellAsync("/room reply Selected again.");
                    Check(await Seen(host) == (before.Pilot, before.Other + 1, before.Sent), "after a pause a new selection works, " + how);
                }
                await channels.StopAsync(default);
            }

            Save(false, Allowed("pilot", pilot));
            await using (var host = await RoomsPilot.BuildAsync(options, server, data, channelHooks: Hooks()))
            {
                var channels = host.Services.GetRequiredService<RoomsChannels>();
                await channels.StartAsync(default);
                var open = files.Load();
                await telegram.TellAsync("/room select pilot");
                files.Save(open.With(ChatChannel.Telegram, open.Find(ChatChannel.Telegram)! with { Paused = true }));
                await telegram.TellAsync("/room reply Paused after selecting.");
                await telegram.TellAsync("/room select pilot");
                await telegram.TellAsync("/room reply Paused.");
                Check((await RoomTextAsync(host, pilot)).Length == 2, "pausing the channel applies to the next command");
                files.Save(open);
                await telegram.TellAsync("/room select pilot");
                Save(false);
                await telegram.TellAsync("/room reply Denied.");
                Check((await RoomTextAsync(host, pilot)).Length == 2, "denying the room applies to the next command");
                Save(false, Allowed("pilot", pilot, lifetime: TimeSpan.FromSeconds(-1)));
                await telegram.TellAsync("/room select pilot");
                await telegram.TellAsync("/room reply Expired.");
                files.Save(ChannelSettings.Empty.With(ChatChannel.Telegram, new(enrolled with { CreatorId = Stranger.ToString() }, false, [Allowed("pilot", pilot)])));
                await telegram.TellAsync("/room select pilot");
                await telegram.TellAsync("/room reply Rebound.");
                Check((await RoomTextAsync(host, pilot)).Length == 2, "an expired room, or a channel since bound to another phone, is refused");
                await channels.StopAsync(default);
            }
            Save(false, Allowed("pilot", pilot));
            await using (var host = await RoomsPilot.BuildAsync(options, server, data, channelHooks: Hooks()))
            {
                var channels = host.Services.GetRequiredService<RoomsChannels>();
                await channels.StartAsync(default);
                await telegram.TellAsync("/room select pilot");
                await telegram.HandledAsync(telegram.Say("/room reply What changed?", message: repeated));
                Check((await RoomTextAsync(host, pilot)).Length == 2, "a message delivered again after a restart is not posted twice");
                await telegram.TellAsync("/room reply Second question.");
                Check((await RoomTextAsync(host, pilot)).Length == 3, "a new message is posted after a restart");
                secrets.Clear();
                telegram.Say("/room reply After revocation.");
                await WaitAsync(() => File.ReadAllText(files.Health).Contains(nameof(TransportFault.CredentialUnavailable)));
                Check((await RoomTextAsync(host, pilot)).Length == 3, "deleting the credential stops the channel, and its health says why");
                await channels.StopAsync(default);
            }
            using (TransportCursor.Open(files.Cursor(ChatChannel.Telegram), ChatChannel.Telegram, ChannelSettings.Account))
            await using (var host = await RoomsPilot.BuildAsync(options, server, data, channelHooks: Hooks()))
                Check(host.Services.GetRequiredService<RoomsChannels>().Routes.Single().Reason == "transport-failed" && (await RoomTextAsync(host, pilot)).Length == 3,
                    "a position held by another process keeps the channel off and leaves the rooms working");
            await using (var host = await RoomsPilot.BuildAsync(options, server, data, channelHooks: Hooks()))
                Check(host.Services.GetRequiredService<RoomsChannels>().Routes.Single().State == RouteState.Started, "a stopped host releases its position and store");
        }
        finally
        {
            // After a failed check the channel may still be writing its last report. Show the check, not the clean-up.
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    static readonly ChannelEnrollmentRecord enrolled = Record();

    sealed class MemorySecrets(Dictionary<string, string> values) : IChannelSecretStore
    {
        public ChannelSecret? Read(ChannelSecretName name) { lock (values) return values.TryGetValue(name.Name, out var value) ? new(value) : null; }
        public void Write(ChannelSecretName name, ChannelSecret secret) => throw new NotSupportedException();
        public bool Delete(ChannelSecretName name) => throw new NotSupportedException();
    }

    static async Task WaitAsync(Func<bool> ready)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (true)
        {
            try { if (ready()) return; } catch (IOException) { }
            await Task.Delay(20, limit.Token);
        }
    }

    static async Task<Guid> RoomAsync(WebApplication host, string title)
    {
        var engine = host.Services.GetRequiredService<RoomService>();
        var owner = host.Services.GetRequiredService<Caller>();
        var agents = (await engine.ListAgentsAsync(owner, null, 2, default)).Items;
        var room = await engine.CreateRoomAsync(owner, new(Guid.NewGuid(), null, title, RoomMode.Roundtable,
            [new(agents[0].AgentId, "Author"), new(agents[1].AgentId, "Reviewer")], RoomLimits.Pilot, Classification.NonSensitive), default);
        await engine.PostMessageAsync(owner, room.RoomId, new(room.Version, Guid.NewGuid(), [], MessageKind.Question, null, "Start."), default);
        return room.RoomId;
    }

    static async Task<string[]> RoomTextAsync(WebApplication host, Guid room) =>
        [.. (await host.Services.GetRequiredService<RoomService>().MessagesAsync(host.Services.GetRequiredService<Caller>(), room, 0, 100, default)).Items.Select(m => m.Content)];

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    struct SidAndAttributes { internal IntPtr Sid; internal uint Attributes; }

    [System.Runtime.InteropServices.DllImport("advapi32.dll", SetLastError = true)]
    static extern bool CreateRestrictedToken(SafeAccessTokenHandle token, uint flags, int disabledCount, SidAndAttributes[] disabled,
        int privilegeCount, IntPtr privileges, int restrictedCount, IntPtr restricted, out SafeAccessTokenHandle created);

    // Runs as this same account without its Administrators membership or privileges: an ordinary Rooms host.
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    static void AsOrdinaryHost(Action action)
    {
        using var self = WindowsIdentity.GetCurrent(TokenAccessLevels.Query | TokenAccessLevels.Duplicate | TokenAccessLevels.Impersonate);
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var bytes = new byte[administrators.BinaryLength];
        administrators.GetBinaryForm(bytes, 0);
        var pinned = System.Runtime.InteropServices.GCHandle.Alloc(bytes, System.Runtime.InteropServices.GCHandleType.Pinned);
        try
        {
            const uint DisableMaxPrivilege = 1;
            if (!CreateRestrictedToken(self.AccessToken, DisableMaxPrivilege, 1, [new() { Sid = pinned.AddrOfPinnedObject() }], 0, IntPtr.Zero, 0, IntPtr.Zero, out var ordinary))
                throw new System.ComponentModel.Win32Exception(System.Runtime.InteropServices.Marshal.GetLastPInvokeError());
            using (ordinary)
                WindowsIdentity.RunImpersonated(ordinary, () =>
                {
                    if (ChannelFiles.Elevated()) throw new InvalidOperationException("The ordinary host token is still elevated.");
                    action();
                });
        }
        finally { pinned.Free(); }
    }

    // The real folders, access rules and machine DPAPI, as the elevated command creates them.
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    static void WindowsAccess()
    {
        string root = RoomsFolder();
        try
        {
            using var self = WindowsIdentity.GetCurrent();
            var user = self.User!;
            var files = ChannelFiles.ForAdministrator(root);
            files.Prepare();
            void Exactly(FileSystemInfo item, FileSystemRights expected)
            {
                FileSystemSecurity acl = item is DirectoryInfo folder ? folder.GetAccessControl() : ((FileInfo)item).GetAccessControl();
                var rules = acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();
                bool Has(IdentityReference sid, FileSystemRights rights) => rules.Any(r => r.IdentityReference.Equals(sid) &&
                    (r.FileSystemRights & ~FileSystemRights.Synchronize) == (rights & ~FileSystemRights.Synchronize));
                Check(rules.Length == 3 && rules.All(r => r.AccessControlType == AccessControlType.Allow) &&
                    Has(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl) &&
                    Has(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl) && Has(user, expected) &&
                    acl.GetOwner(typeof(SecurityIdentifier)) is SecurityIdentifier owner && owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid),
                    item.Name + " belongs to Administrators and gives the host account exactly " + expected);
                if (item is DirectoryInfo or { Name: "channels.json" }) Check(acl.AreAccessRulesProtected, item.Name + " inherits no access");
            }
            var secrets = new DirectoryInfo(files.Secrets);
            Exactly(secrets, FileSystemRights.ReadAndExecute);
            Exactly(new DirectoryInfo(files.State), FileSystemRights.Modify);
            var store = ChannelSecretFiles.ForWindows(files.Secrets, files.CheckControlled);
            Put(store, Telegram, Token);
            var credential = new FileInfo(Path.Combine(files.Secrets, Telegram.Name + ".dpapi"));
            var settings = new FileInfo(files.Settings);
            files.Save(ChannelSettings.Empty.With(ChatChannel.Telegram, new(Record(), false, [])));
            Exactly(credential, FileSystemRights.ReadAndExecute);
            Exactly(settings, FileSystemRights.Read);
            Check(!File.ReadAllText(credential.FullName, Encoding.Latin1).Contains(Token), "machine DPAPI protects the credential");

            AsOrdinaryHost(() =>
            {
                var host = ChannelFiles.ForHost(root);
                Check(host.Load().Channels.Length == 1, "an ordinary host account reads the configuration");
                Check(Value(ChannelSecretFiles.ForWindows(host.Secrets, host.CheckControlled), Telegram) == Token, "an ordinary host account reads the credential");
                host.Prepare();
                host.PrepareReceipts(ChatChannel.Telegram);
                ChannelFiles.Replace(host.Health, "{}"u8.ToArray());
                ChannelFiles.Replace(host.Health, new ChannelHealthReport(DateTimeOffset.UtcNow, true, []).Write());
                File.WriteAllText(Path.Combine(host.Receipts(ChatChannel.Telegram), "receipt"), "1");
                Check(ChannelHealthReport.Parse(host.Read(host.Health, 8192)!) is { Running: true }, "an ordinary host account writes and replaces its working state");
                string spare = Path.Combine(host.State, "spare");
                File.WriteAllText(spare, "{}");
                foreach (string path in new[] { host.Settings, credential.FullName })
                {
                    string name = Path.GetFileName(path);
                    Refuses<UnauthorizedAccessException>(() => { using var open = File.OpenWrite(path); }, "an ordinary host account cannot write " + name);
                    Refuses<UnauthorizedAccessException>(() => File.Delete(path), "an ordinary host account cannot delete " + name);
                    Refuses<UnauthorizedAccessException>(() => File.Move(spare, path, true), "an ordinary host account cannot replace " + name);
                    Refuses<UnauthorizedAccessException>(() => new FileInfo(path).SetAccessControl((FileSecurity)Access(false, user)), "an ordinary host account cannot take over " + name);
                }
                Refuses<UnauthorizedAccessException>(() => File.WriteAllText(Path.Combine(host.Secrets, "new"), "1"), "an ordinary host account cannot add a credential file");
                Refuses<UnauthorizedAccessException>(() => Put(ChannelSecretFiles.ForWindows(host.Secrets, host.CheckControlled), Telegram, Token + "2"),
                    "an ordinary host account cannot store a credential");
                Refuses<UnauthorizedAccessException>(() => host.Save(ChannelSettings.Empty), "an ordinary host account cannot save the configuration");
            });
            Check(Value(store, Telegram) == Token && files.Load().Channels.Length == 1, "the credential and configuration are unchanged");

            // Why revoke distrusts the state folder: the host account can put something else in its place.
            AsOrdinaryHost(() =>
            {
                Directory.Delete(files.State, true);
                Directory.CreateDirectory(files.State);
            });
            Check(!File.Exists(files.Health), "an ordinary host account can replace its own state folder");
            Directory.Delete(files.State, true);
            files.Prepare();

            // What an administrator or an earlier version may have left behind. Each is refused by the commands and by the host.
            FileSystemAccessRule Allow(FileSystemRights rights, bool folder) =>
                new(user, rights, folder ? Inside : InheritanceFlags.None, PropagationFlags.None, AccessControlType.Allow);
            void Unsafe(FileSystemInfo item, SecurityIdentifier? owner, FileSystemRights rights, FileSystemAccessRule[] restore, Action<ChannelFiles> use, string name)
            {
                void Set(FileSystemSecurity acl) { if (item is DirectoryInfo folder) folder.SetAccessControl((DirectorySecurity)acl); else ((FileInfo)item).SetAccessControl((FileSecurity)acl); }
                bool isFolder = item is DirectoryInfo;
                Set(Access(isFolder, owner, Allow(rights, isFolder)));
                try
                {
                    Refuses<UnauthorizedAccessException>(() => use(files), name);
                    AsOrdinaryHost(() => Refuses<UnauthorizedAccessException>(() => use(ChannelFiles.ForHost(root)), name + ", also by the host"));
                }
                finally { Set(Access(isFolder, null, restore)); }
                use(files);
            }
            static void NeedCredential(ChannelFiles from)
            {
                if (Value(ChannelSecretFiles.ForWindows(from.Secrets, from.CheckControlled), Telegram) is null) throw new UnauthorizedAccessException();
            }
            FileSystemAccessRule[] read = [Allow(FileSystemRights.ReadAndExecute, true)], readFile = [Allow(FileSystemRights.Read, false)];
            Unsafe(secrets, null, FileSystemRights.Modify, read, f => f.Prepare(), "a credential folder the host can change is refused");
            Unsafe(secrets, null, FileSystemRights.Modify, read, NeedCredential, "a credential in a folder the host can change is refused");
            Unsafe(secrets, user, FileSystemRights.ReadAndExecute, read, f => f.Prepare(), "a credential folder the host owns is refused");
            Unsafe(credential, null, FileSystemRights.Modify, readFile, NeedCredential, "a credential the host can change is refused");
            Unsafe(credential, user, FileSystemRights.Read, readFile, NeedCredential, "a credential the host owns is refused");
            Unsafe(settings, null, FileSystemRights.Modify, readFile, f => f.Load(), "a configuration the host can change is refused");
            Unsafe(settings, null, FileSystemRights.Read | FileSystemRights.Delete, readFile, f => f.Load(), "a configuration the host can delete is refused");
            Unsafe(settings, user, FileSystemRights.Read, readFile, f => f.Load(), "a configuration the host owns is refused");
            var rooms = new DirectoryInfo(root);
            Unsafe(rooms, null, FileSystemRights.FullControl, HostRules(user), f => f.Load(), "a rooms folder whose files the host can replace is refused");
            Unsafe(rooms, user, FileSystemRights.ReadAndExecute, HostRules(user), f => f.Load(), "a rooms folder the host owns is refused");

            byte[] bytes = File.ReadAllBytes(credential.FullName);
            bytes[^1] ^= 1;
            File.WriteAllBytes(credential.FullName, bytes);
            Check(store.Read(Telegram) is null, "a damaged protected credential reads as none");
            Check(store.Delete(Telegram) && !File.Exists(credential.FullName), "the elevated command deletes a credential");
        }
        finally { Directory.Delete(root, true); }

        // The rooms folder must name its host before anything is created in it.
        using var current = WindowsIdentity.GetCurrent();
        SecurityIdentifier me = current.User!, service = new(WellKnownSidType.LocalServiceSid, null), users = new(WellKnownSidType.BuiltinUsersSid, null);
        FileSystemAccessRule Rule(SecurityIdentifier sid, FileSystemRights rights, PropagationFlags propagation = PropagationFlags.None, AccessControlType type = AccessControlType.Allow) =>
            new(sid, rights, Inside, propagation, type);
        void NoHost(string name, params FileSystemAccessRule[] rules)
        {
            string folder = RoomsFolder();
            try
            {
                new DirectoryInfo(folder).SetAccessControl((DirectorySecurity)Access(true, null, rules));
                Refuses<UnauthorizedAccessException>(() => ChannelFiles.ForAdministrator(folder).Prepare(), name);
                Check(!Directory.EnumerateFileSystemEntries(folder).Any(), name + ", and nothing is created");
            }
            finally { Directory.Delete(folder, true); }
        }
        // Denied rights that do not stop the test from removing its folder.
        const FileSystemRights Harmless = FileSystemRights.WriteExtendedAttributes;
        NoHost("a rooms folder that names no host account is refused");
        NoHost("a rooms folder that admits a second account names no host", Rule(me, FileSystemRights.ReadAndExecute), Rule(service, FileSystemRights.Read));
        NoHost("a group is not accepted as the host account", Rule(users, FileSystemRights.ReadAndExecute));
        NoHost("an account that is only denied is not the host", Rule(me, Harmless, type: AccessControlType.Deny));
        NoHost("an account that is both allowed and denied is not the host", Rule(me, FileSystemRights.ReadAndExecute), Rule(me, Harmless, type: AccessControlType.Deny));
        // The guide says that the host itself does not look for deny rules.
        string mixed = RoomsFolder();
        try
        {
            new DirectoryInfo(mixed).SetAccessControl((DirectorySecurity)Access(true, null, Rule(me, FileSystemRights.ReadAndExecute), Rule(me, Harmless, type: AccessControlType.Deny)));
            AsOrdinaryHost(() => Check(ChannelFiles.ForHost(mixed).Load().Channels.IsEmpty, "the host itself accepts a rooms folder with a harmless deny rule"));
            new DirectoryInfo(mixed).SetAccessControl((DirectorySecurity)Access(true, null, Rule(me, FileSystemRights.ReadAndExecute), Rule(service, FileSystemRights.Read)));
            AsOrdinaryHost(() => Refuses<UnauthorizedAccessException>(() => ChannelFiles.ForHost(mixed).Load(), "the host itself refuses a rooms folder that admits a second account"));
        }
        finally { Directory.Delete(mixed, true); }
        NoHost("an account admitted only to what is inside is not the host", Rule(me, FileSystemRights.ReadAndExecute, PropagationFlags.InheritOnly));
        NoHost("an account that cannot open the folder is not the host", Rule(me, FileSystemRights.ReadAttributes));
    }
}
