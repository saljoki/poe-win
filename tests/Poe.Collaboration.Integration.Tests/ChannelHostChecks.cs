using System.Collections.Immutable;
using System.Net;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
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
        Settings();
        await Commands();
        await Host(server, peer);
        if (OperatingSystem.IsWindows()) WindowsAccess();
        else Console.WriteLine("SKIP channels: machine DPAPI and folder access need Windows");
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
        string root = Integration.PrivateDirectory();
        try
        {
            var files = ChannelFiles.ForHost(root);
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
            foreach (string name in new[] { "rooms", "state" }) MakePrivate(Path.Combine(home, name));
            var files = ChannelFiles.ForHost(root);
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
                var status = await Do("status");
                Check(status.Text.Contains("telegram: enrolled, paused") && status.Text.Contains("pilot: until") && status.Text.Contains("whatsapp: not enrolled") &&
                    !status.Text.Contains(Creator.ToString()) && !status.Text.Contains(Bot.ToString()) && !status.Text.Contains(room.ToString()),
                    "status shows no account, creator or room ID");
                Check((await Do("resume telegram")).Code == 0 && !files.Load().Find(ChatChannel.Telegram)!.Paused, "a paused channel can be resumed");
                Check((await Do("deny telegram pilot")).Code == 0 && files.Load().Find(ChatChannel.Telegram)!.Rooms.IsEmpty &&
                    (await Do("deny telegram pilot")).Code == 1, "a room can be denied once");
                Check((await Do("revoke telegram", live: false)).Code == 0 && files.Load().Channels.IsEmpty && store.Read(Telegram) is null &&
                    !File.Exists(files.Cursor(ChatChannel.Telegram)), "revoking works without approval and removes the enrollment, credential and position");
            }
            else Console.WriteLine("SKIP channels: the enrollment walk-through runs on Linux; Windows checks the real folders and DPAPI");
        }
        finally { Directory.Delete(home, true); }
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
        string root = Integration.PrivateDirectory(), data = Path.Combine(root, "data");
        var options = new RoomsPilot.Options(true, 18741, server.GetCertHashString(HashAlgorithmName.SHA256), peer.GetCertHashString(HashAlgorithmName.SHA256),
            ConfigVersion: 2, Features: new(Channels: true));
        try
        {
            var files = ChannelFiles.ForHost(root);
            File.WriteAllText(files.Settings, "{}");
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(files.Settings, UnixFileMode.UserRead | UnixFileMode.UserWrite);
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
                Check(health.Contains("\"Running\":false") && health.Contains("\"telegram\"") && !health.Contains(Creator.ToString()) && !health.Contains(Bot.ToString()) &&
                    !health.Contains(Token) && !health.Contains(pilot.ToString()), "the health file shows the stop and holds no ID or credential");
            }

            // A new host for each group: the transport polls at most 20 times a minute.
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

    // The real folders, access rules and machine DPAPI, as the elevated command creates them.
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    static void WindowsAccess()
    {
        if (!ChannelFiles.Elevated())
        {
            if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true") throw new InvalidOperationException("Windows CI must run the elevated channel checks.");
            Console.WriteLine("SKIP channels: folder access needs an elevated Windows console");
            return;
        }
        string root = Integration.PrivateDirectory();
        try
        {
            using var self = WindowsIdentity.GetCurrent();
            var files = ChannelFiles.ForAdministrator(root);
            files.Prepare();
            void Access(string path, FileSystemRights expected)
            {
                var acl = new DirectoryInfo(path).GetAccessControl();
                var rules = acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();
                bool Has(IdentityReference sid, FileSystemRights rights) => rules.Any(r => r.IdentityReference.Equals(sid) &&
                    (r.FileSystemRights & ~FileSystemRights.Synchronize) == (rights & ~FileSystemRights.Synchronize));
                Check(acl.AreAccessRulesProtected && rules.Length == 3 && rules.All(r => r.AccessControlType == AccessControlType.Allow) &&
                    Has(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl) &&
                    Has(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl) && Has(self.User!, expected) &&
                    acl.GetOwner(typeof(SecurityIdentifier)) is SecurityIdentifier owner && owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid),
                    Path.GetFileName(path) + " gives the host account exactly " + expected);
            }
            Access(files.Secrets, FileSystemRights.ReadAndExecute);
            Access(files.State, FileSystemRights.Modify);
            var store = ChannelSecretFiles.ForWindows(files.Secrets, files.Check);
            Put(store, Telegram, Token);
            string path = Path.Combine(files.Secrets, Telegram.Name + ".dpapi");
            Check(Value(ChannelSecretFiles.ForWindows(files.Secrets, ChannelFiles.ForHost(root).Check), Telegram) == Token &&
                !File.ReadAllText(path, Encoding.Latin1).Contains(Token), "the host reads what the elevated command protected with machine DPAPI");
            files.Save(ChannelSettings.Empty.With(ChatChannel.Telegram, new(Record(), false, [])));
            foreach (string file in new[] { path, files.Settings })
                Check(new FileInfo(file).GetAccessControl().GetOwner(typeof(SecurityIdentifier)) is SecurityIdentifier owner &&
                    owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid), Path.GetExtension(file) + " file is owned by Administrators");
            Check(ChannelFiles.ForHost(root).Load().Channels.Length == 1, "the host accepts the configuration the elevated command wrote");
            byte[] bytes = File.ReadAllBytes(path);
            bytes[^1] ^= 1;
            File.WriteAllBytes(path, bytes);
            Check(store.Read(Telegram) is null, "a damaged protected credential reads as none");
            Check(store.Delete(Telegram) && !File.Exists(path), "the elevated command deletes a credential");

            var rooms = new DirectoryInfo(root);
            var shared = rooms.GetAccessControl();
            shared.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalServiceSid, null), FileSystemRights.Read, AccessControlType.Allow));
            rooms.SetAccessControl(shared);
            Refuses<UnauthorizedAccessException>(() => ChannelFiles.ForAdministrator(root), "a rooms folder that admits a second account names no host");
            var group = new DirectorySecurity();
            group.SetAccessRuleProtection(true, false);
            group.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.FullControl, AccessControlType.Allow));
            group.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            rooms.SetAccessControl(group);
            Refuses<UnauthorizedAccessException>(() => ChannelFiles.ForAdministrator(root), "a group is not accepted as the host account");
        }
        finally { Directory.Delete(root, true); }
    }
}
