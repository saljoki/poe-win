using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Poe.Collaboration.Channels;
using Poe.Contracts;
using Poe.Contracts.V2;

// The authenticated Rooms transports against an in-memory HTTP provider. No socket, account, credential, phone number
// or provider is involved: the "credentials" are synthetic canaries that must never appear outside the request itself.
internal static partial class TransportChecks
{
    const long Bot = 4242424242, Creator = 123456789, Stranger = 987654321;
    internal const string TgToken = "4242424242:CANARYtgCANARYtgCANARYtgCANARYtg42", TgSecretPart = "CANARYtgCANARYtgCANARYtgCANARYtg42";
    const string TgOther = "4242424242:ROTATEDtgROTATEDtgROTATEDtgROTATED1";
    internal const string WaKey = "WAKEY.CANARY-0123456789abcdef-CANARY";
    const string WaOther = "WAKEY.ROTATED-0123456789abcdef-ROTATED";
    const string Agent = "777000111", WaCreator = "15550102030", WaStranger = "15550109999";
    static readonly List<string> Seen = [];

    static async Task<TransportFault?> Fault(Func<Task> action)
    {
        try { await action(); return null; }
        catch (ChannelTransportException e) { Seen.Add(e.ToString()); return e.Fault; }
    }

    static string Ser(string text) => JsonSerializer.Serialize(text);

    internal static async Task RunAll(Action<bool, string> check)
    {
        Handler(check);
        Secret(check);
        Cursor(check);
        await Telegram(check);
        await TelegramReset(check);
        await WhatsApp(check);
        await Enrollment(check);
        await Mounted(check);
        await Review(check);
        await Lifecycle(check);
        await EnrollmentPinning(check);
        string tdir = Directory.CreateTempSubdirectory("poe-c22-telemetry-").FullName;
        try { await TelemetryChecks.Run(check, TgToken, new MemorySecrets(), tdir); } finally { Directory.Delete(tdir, true); }
        Leakage(check);
    }

    static void Handler(Action<bool, string> check)
    {
        using var direct = ChannelHttp.CreateHandler(null);
        check(!direct.AllowAutoRedirect && !direct.UseCookies && !direct.UseProxy && direct.Proxy is null && direct.Credentials is null &&
              direct.DefaultProxyCredentials is null && !direct.PreAuthenticate && direct.AutomaticDecompression == DecompressionMethods.None &&
              direct.MaxResponseHeadersLength == ChannelHttp.MaxHeaderKilobytes && direct.ConnectTimeout <= TimeSpan.FromSeconds(10) &&
              direct.SslOptions.EnabledSslProtocols == (System.Security.Authentication.SslProtocols.Tls12 | System.Security.Authentication.SslProtocols.Tls13),
            "Transport/HTTP: no redirects, cookies, ambient credentials, inherited proxy or decompression; TLS 1.2+ and bounded headers");
        using var proxied = ChannelHttp.CreateHandler(new Uri("http://proxy.invalid:3128"));
        check(proxied.UseProxy && proxied.Proxy is WebProxy { UseDefaultCredentials: false } && !proxied.AllowAutoRedirect,
            "Transport/HTTP: an explicitly configured proxy is used without default credentials");
        foreach (var bad in new[] { "http://user:pw@proxy.invalid:3128", "ftp://proxy.invalid", "http://proxy.invalid/path?x=1" })
        {
            bool refused = false;
            try { ChannelHttp.CreateHandler(new Uri(bad)).Dispose(); } catch (ArgumentException) { refused = true; }
            check(refused, "Transport/HTTP: a proxy with credentials, another scheme or a path is refused");
        }
    }

    static void Secret(Action<bool, string> check)
    {
        var secret = new ChannelSecret(TgToken);
        check(secret.ToString() == "ChannelSecret(redacted)" && !secret.ToString().Contains(TgSecretPart), "Transport/secret: formatting never shows the credential");
        check(secret.Digest().Length == 64 && secret.Digest() == new ChannelSecret(TgToken).Digest() && secret.Digest() != new ChannelSecret(TgOther).Digest(),
            "Transport/secret: the digest identifies one credential");
        secret.Dispose();
        bool zeroed = false;
        try { secret.ExportUtf8(); } catch (ObjectDisposedException) { zeroed = true; }
        check(zeroed, "Transport/secret: a disposed credential cannot be read");
        bool empty = false;
        try { _ = new ChannelSecret(""); } catch (ArgumentException e) { empty = !e.Message.Contains(TgSecretPart); }
        check(empty, "Transport/secret: an empty credential is refused");
        check(new ChannelSecretName(ChatChannel.Telegram, "rooms-telegram").ToString().Contains("rooms-telegram"), "Transport/secret: the name is nonsecret");
    }

    static void Cursor(Action<bool, string> check)
    {
        string dir = Directory.CreateTempSubdirectory("poe-c22-cursor-").FullName;
        try
        {
            string path = Path.Combine(dir, "tg.cursor");
            using (var cursor = TransportCursor.Open(path, ChatChannel.Telegram, "rooms-telegram"))
            {
                check(cursor.Offset is null, "Transport/cursor: a new cursor has no position");
                bool held = false;
                try { TransportCursor.Open(path, ChatChannel.Telegram, "rooms-telegram").Dispose(); } catch (IOException) { held = true; }
                check(held, "Transport/cursor: a second poller cannot open a held cursor");
                cursor.Advance(10); cursor.Advance(10); cursor.Advance(12);
                bool backwards = false;
                try { cursor.Advance(11); } catch (InvalidOperationException) { backwards = true; }
                check(backwards && cursor.Offset == 12, "Transport/cursor: a position never moves backwards");
            }
            if (!OperatingSystem.IsWindows())
                check(File.GetUnixFileMode(path) == (UnixFileMode.UserRead | UnixFileMode.UserWrite), "Transport/cursor: created owner-only");
            using (var again = TransportCursor.Open(path, ChatChannel.Telegram, "rooms-telegram"))
                check(again.Offset == 12, "Transport/cursor: the position survives a restart");
            bool foreign = false;
            try { TransportCursor.Open(path, ChatChannel.Telegram, "other-account").Dispose(); } catch (InvalidDataException) { foreign = true; }
            check(foreign, "Transport/cursor: a cursor from another enrollment is refused");
            foreign = false;
            try { TransportCursor.Open(path, ChatChannel.WhatsApp, "rooms-telegram").Dispose(); } catch (InvalidDataException) { foreign = true; }
            check(foreign, "Transport/cursor: a cursor from another channel is refused");
            // Torn write: the newest slot (sequence 2, offset 12, slot 0) is damaged; the previous position remains.
            byte[] bytes = File.ReadAllBytes(path);
            bytes[20] ^= 0xFF;
            File.WriteAllBytes(path, bytes);
            using (var torn = TransportCursor.Open(path, ChatChannel.Telegram, "rooms-telegram"))
                check(torn.Offset == 10, "Transport/cursor: a torn newest slot falls back to the previous position");
            bytes[64 + 20] ^= 0xFF;
            File.WriteAllBytes(path, bytes);
            bool damaged = false;
            try { TransportCursor.Open(path, ChatChannel.Telegram, "rooms-telegram").Dispose(); } catch (InvalidDataException) { damaged = true; }
            check(damaged, "Transport/cursor: a cursor with no valid slot is refused, never guessed");
            File.WriteAllBytes(path, new byte[100]);
            damaged = false;
            try { TransportCursor.Open(path, ChatChannel.Telegram, "rooms-telegram").Dispose(); } catch (InvalidDataException) { damaged = true; }
            check(damaged, "Transport/cursor: a file of the wrong size is refused");
            bool relative = false;
            try { TransportCursor.Open("relative.cursor", ChatChannel.Telegram, "rooms-telegram").Dispose(); } catch (ArgumentException) { relative = true; }
            check(relative, "Transport/cursor: a relative path is refused");
            if (!OperatingSystem.IsWindows())
            {
                string target = Path.Combine(dir, "target.cursor"), link = Path.Combine(dir, "link.cursor");
                File.WriteAllBytes(target, []);
                File.CreateSymbolicLink(link, target);
                bool linked = false;
                try { TransportCursor.Open(link, ChatChannel.Telegram, "rooms-telegram").Dispose(); } catch (IOException) { linked = true; }
                check(linked, "Transport/cursor: a linked cursor file is refused");
                string absent = Path.Combine(dir, "absent.cursor"), dangling = Path.Combine(dir, "dangling.cursor");
                File.CreateSymbolicLink(dangling, absent);
                linked = false;
                try { TransportCursor.Open(dangling, ChatChannel.Telegram, "rooms-telegram").Dispose(); } catch (IOException) { linked = true; }
                check(linked && !File.Exists(absent), "Transport/cursor: a link to a missing file is refused and creates nothing");
                string linkedDir = Path.Combine(dir, "linked-dir");
                Directory.CreateSymbolicLink(linkedDir, dir);
                linked = false;
                try { TransportCursor.Open(Path.Combine(linkedDir, "x.cursor"), ChatChannel.Telegram, "rooms-telegram").Dispose(); } catch (IOException) { linked = true; }
                check(linked, "Transport/cursor: a cursor under a linked directory is refused");
            }
        }
        finally { Directory.Delete(dir, true); }
    }

    // ---------------------------------------------------------------- Telegram
    sealed class Tg(ManualClock clock)
    {
        public string Update(long id, long from, string text, long? date = null, string type = "private", long? chat = null, string extra = "",
            bool isBot = false, string updateExtra = "", string? field = null) =>
            $$"""{"update_id":{{id}},{{(field ?? "\"message\"")}}:{"message_id":{{id + 1000}},"from":{"id":{{from}},"is_bot":{{(isBot ? "true" : "false")}},"first_name":"x"},"chat":{"id":{{chat ?? from}},"type":"{{type}}"},"date":{{date ?? clock.Now}},"text":{{Ser(text)}},"entities":[{"type":"bot_command","offset":0,"length":5}]{{extra}}}{{updateExtra}}}""";
        public static string Ok(params string[] updates) => $$"""{"ok":true,"result":[{{string.Join(",", updates)}}]}""";
        public static string Me(long id = Bot, bool isBot = true) => """{"ok":true,"result":{"id":""" + (id) + ""","is_bot":""" + ((isBot ? "true" : "false")) + ""","first_name":"Rooms"}}""";
        public static string Sent(long chat = Creator) => """{"ok":true,"result":{"message_id":55,"chat":{"id":""" + (chat) + ""","type":"private"},"date":1,"text":"x"}}""";
        public static string Error(int code, int? retry = null) =>
            $$"""{"ok":false,"error_code":{{code}},"description":"synthetic {{code}}"{{(retry is int r ? $",\"parameters\":{{\"retry_after\":{r}}}" : "")}}}""";
    }

    static async Task Telegram(Action<bool, string> check)
    {
        const string lane = "Transport/Telegram";
        string dir = Directory.CreateTempSubdirectory("poe-c22-tg-").FullName;
        try
        {
            var clock = new ManualClock();
            var http = new FakeHttp();
            var secrets = new MemorySecrets();
            var waits = new List<TimeSpan>();
            var options = new TelegramRoomsOptions("rooms-telegram", Bot, Creator, Path.Combine(dir, "tg.cursor"));
            var tg = new Tg(clock);
            TelegramRoomsTransport Open() => new(options, secrets, http, clock, (d, _) => { waits.Add(d); clock.Now += (long)d.TotalSeconds; return Task.CompletedTask; })
                { RequestTimeout = TimeSpan.FromMilliseconds(200) };

            foreach (var bad in new[] { options with { BotId = 0 }, options with { CreatorId = -1 }, options with { CreatorId = Bot }, options with { CursorPath = "relative" },
                         options with { Account = "bad account" } })
            {
                bool refused = false;
                try { new TelegramRoomsTransport(bad, secrets, http, clock).Dispose(); } catch (ArgumentException) { refused = true; }
                check(refused, lane + ": an invalid enrollment is refused at construction");
            }

            var t = Open();
            check(t.Live && t.Channel == ChatChannel.Telegram && t.Destination == new Destination(ChatChannel.Telegram, "rooms-telegram", "123456789"),
                lane + ": the transport is live and serves exactly its enrolled destination");
            check(await Fault(() => t.ReceiveAsync(default)) == TransportFault.CredentialUnavailable && http.Requests.Count == 0,
                lane + ": no stored credential, no request");
            secrets.Fail = true;
            check(await Fault(() => t.ReceiveAsync(default)) == TransportFault.CredentialUnavailable && http.Requests.Count == 0,
                lane + ": a secret store fault fails closed without a request");
            secrets.Fail = false;
            secrets.Put(options.Secret, "1111111111:" + TgSecretPart);
            check(await Fault(() => t.ReceiveAsync(default)) == TransportFault.IdentityMismatch && http.Requests.Count == 0,
                lane + ": another bot's token (the alert bot) is refused locally, before any request");
            secrets.Put(options.Secret, "not a token");
            check(await Fault(() => t.ReceiveAsync(default)) == TransportFault.CredentialUnavailable && http.Requests.Count == 0,
                lane + ": a malformed token is refused locally");
            secrets.Put(options.Secret, TgToken);
            check(await Fault(() => t.SendAsync("123456789", "early", default)) == TransportFault.IdentityMismatch && http.Requests.Count == 0,
                lane + ": nothing is sent before getMe confirms the bot");

            // getMe confirms the enrolled bot before the first poll.
            http.On("getMe", 200, Tg.Me(id: 1111111111));
            check(await Fault(() => t.ReceiveAsync(default)) == TransportFault.IdentityMismatch && http.Count("getUpdates") == 0,
                lane + ": getMe naming another bot stops before polling");
            check(await Fault(() => t.ReceiveAsync(default)) == TransportFault.IdentityMismatch && http.Requests.Count == 1 && t.Health.CooldownUntilUtc is not null,
                lane + ": an identity mismatch holds off further requests");
            clock.Now += 61;
            http.On("getMe", 200, Tg.Me(isBot: false));
            check(await Fault(() => t.ReceiveAsync(default)) == TransportFault.IdentityMismatch, lane + ": getMe must report a bot");
            clock.Now += 61;
            http.Clear();

            // A batch with one verified creator command among everything that must not route.
            string big = new('x', RoomsTransport.MaxText);
            http.On("getMe", 200, Tg.Me()).On("getUpdates", 200, Tg.Ok(
                tg.Update(100, Creator, "/room select work"),
                tg.Update(101, Stranger, "/room select work"),
                tg.Update(102, Creator, "/room select work", type: "group", chat: -100),
                tg.Update(103, Creator, "/room select work", extra: ",\"forward_origin\":{\"type\":\"user\",\"date\":1}"),
                tg.Update(104, Creator, "/room select work", isBot: true),
                tg.Update(105, Creator, "/room select work", field: "\"edited_message\""),
                tg.Update(106, Creator, "/room select work", chat: Stranger),
                tg.Update(107, Creator, "/room select work", date: clock.Now - 3600),
                tg.Update(108, Creator, "/room select work", extra: ",\"business_connection_id\":\"b\""),
                tg.Update(109, Creator, "/room select work", extra: ",\"via_bot\":{\"id\":5,\"is_bot\":true,\"first_name\":\"v\"}"),
                tg.Update(110, Creator, "/room select work", extra: ",\"sender_chat\":{\"id\":-5,\"type\":\"channel\"}"),
                tg.Update(111, Creator, "/room select work", updateExtra: ",\"edited_message\":{}"),
                tg.Update(112, Creator, big + "y"),
                """{"update_id":113,"message":{"message_id":9,"from":{"id":""" + (Creator) + ""","is_bot":false},"chat":{"id":""" + (Creator) + ""","type":"private"},"date":""" + (clock.Now) + ""","photo":[]}}""",
                tg.Update(114, Creator, "/room select work", extra: ",\"guest_query_id\":\"g\""),
                tg.Update(115, Creator, "/room select work", extra: ",\"message_thread_id\":4")));
            var batch = await t.ReceiveAsync(default);
            check(batch.Count == 1 && batch[0].Verified, lane + ": exactly the private, direct, fresh creator text is delivered, verified");
            var parsed = JsonNode.Parse(batch[0].Bytes.Span)!;
            check(parsed["update_id"]!.GetValue<long>() == 100 && parsed["message"]!["from"]!["id"]!.GetValue<long>() == Creator &&
                  parsed["message"]!["chat"]!["type"]!.GetValue<string>() == "private" && parsed["message"]!["entities"] is null &&
                  parsed["message"]!.AsObject().Count == 5, lane + ": the event is rebuilt from verified fields only");
            check(t.Health.Foreign == 1 && t.Health.Skipped == 14 && t.Health.Events == 1, lane + ": foreign and ineligible updates are counted, not delivered");
            var poll = http.Requests.Single(r => r.Name == "getUpdates");
            using (var body = JsonDocument.Parse(poll.Body))
                check(poll.Method == HttpMethod.Post && poll.Uri.Scheme == "https" && poll.Uri.Host == "api.telegram.org" &&
                      poll.Uri.AbsolutePath == "/bot" + TgToken + "/getUpdates" && !body.RootElement.TryGetProperty("offset", out _) &&
                      body.RootElement.GetProperty("limit").GetInt32() == 16 && body.RootElement.GetProperty("timeout").GetInt32() == 20 &&
                      body.RootElement.GetProperty("allowed_updates").EnumerateArray().Single().GetString() == "message" &&
                      !poll.Headers.ContainsKey("Cookie") && !poll.Headers.ContainsKey("Authorization") && poll.ContentType!.StartsWith("application/json"),
                    lane + ": getUpdates is a bounded long poll for messages only, with no cookie or ambient authorization");
            check(t.Offset is null, lane + ": the position is not committed while the worker still holds the batch");

            // The next poll confirms the handled batch: offset is last update + 1, committed durably first.
            http.On("getUpdates", 200, Tg.Ok());
            check((await t.ReceiveAsync(default)).Count == 0 && t.Offset == 116 && http.Count("getMe") == 1, lane + ": the next poll commits offset 116");
            check(JsonDocument.Parse(http.Requests.Last().Body).RootElement.GetProperty("offset").GetInt64() == 116, lane + ": and sends it as the offset");

            // Server replay of confirmed updates is dropped; a non-increasing or oversized response moves nothing.
            http.On("getUpdates", 200, Tg.Ok(tg.Update(115, Creator, "/room status"), tg.Update(116, Creator, "/room status")));
            var replay = await t.ReceiveAsync(default);
            check(replay.Count == 2 && t.Health.Resets == 1,
                lane + ": an update below the committed offset is a sequence restart: delivered for the worker's claims to judge, and counted");
            http.On("getUpdates", 200, Tg.Ok());
            await t.ReceiveAsync(default);
            check(t.Offset == 117, lane + ": asking for the next batch confirms the previous one");
            http.On("getUpdates", 200, Tg.Ok(tg.Update(117, Creator, "/room select work", type: "supergroup", chat: Creator),
                tg.Update(118, Creator, "/room select work", type: "channel", chat: Creator),
                tg.Update(119, Creator, "/room select work", extra: ",\"link_preview_options\":{\"url\":\"" + new string('u', RoomsTransport.MaxEventBytes) + "\"}")));
            check((await t.ReceiveAsync(default)).Count == 0, lane + ": a non-private chat, or an update over 32 KiB, is refused even when its ID equals the creator's");
            http.On("getUpdates", 200, Tg.Ok());
            await t.ReceiveAsync(default);
            foreach (var (reply, fault, title) in new (Func<CancellationToken, Task<HttpResponseMessage>>, TransportFault, string)[] {
                         (_ => Task.FromResult(FakeHttp.Response(200, "not json")), TransportFault.Malformed, "a non-JSON response"),
                         (_ => Task.FromResult(FakeHttp.Response(200, "{\"ok\":false}")), TransportFault.Malformed, "ok false with 200"),
                         (_ => Task.FromResult(FakeHttp.Response(200, "{\"ok\":true,\"result\":{}}")), TransportFault.Malformed, "a result that is not a list"),
                         (_ => Task.FromResult(FakeHttp.Response(200, "{\"ok\":true,\"ok\":true,\"result\":[]}")), TransportFault.Malformed, "a duplicated property"),
                         (_ => Task.FromResult(FakeHttp.Response(200, Tg.Ok(tg.Update(130, Creator, "a"), tg.Update(129, Creator, "b")))), TransportFault.Malformed, "decreasing update IDs"),
                         (_ => Task.FromResult(FakeHttp.Response(200, Tg.Ok(tg.Update(130, Creator, "a"), tg.Update(130, Creator, "b")))), TransportFault.Malformed, "a repeated update ID"),
                         (_ => Task.FromResult(FakeHttp.Response(200, Tg.Ok(Enumerable.Range(140, 17).Select(i => tg.Update(i, Creator, "x")).ToArray()))), TransportFault.Malformed, "more updates than requested"),
                         (_ => Task.FromResult(FakeHttp.Response(200, "{\"ok\":true,\"result\":[{\"message\":{}}]}")), TransportFault.Malformed, "an update without an ID"),
                         (_ => Task.FromResult(FakeHttp.Response(200, "{\"ok\":true,\"result\":[" + new string(' ', TelegramRoomsTransport.MaxPollBytes) + "]}")), TransportFault.Oversized, "a response over 1 MiB"),
                         (_ => Task.FromResult(FakeHttp.Response(200, Tg.Ok(), r => r.Content!.Headers.ContentLength = TelegramRoomsTransport.MaxPollBytes + 1)), TransportFault.Oversized, "a declared length over 1 MiB"),
                         (_ => Task.FromResult(FakeHttp.Streamed(200, "{\"ok\":true,\"result\":[" + new string(' ', TelegramRoomsTransport.MaxPollBytes) + "]}")), TransportFault.Oversized, "a streamed response over 1 MiB without a length"),
                         (_ => Task.FromResult(FakeHttp.Response(200, Tg.Ok(), r => r.Content!.Headers.ContentEncoding.Add("gzip"))), TransportFault.Malformed, "a compressed response"),
                         (_ => Task.FromResult(FakeHttp.Response(302, "", r => r.Headers.Location = new Uri("https://elsewhere.invalid/"))), TransportFault.Refused, "a redirect"),
                         (_ => Task.FromResult(FakeHttp.Response(500, Tg.Error(500))), TransportFault.ProviderUnavailable, "a 500"),
                         (_ => Task.FromResult(FakeHttp.Response(502, "<html>")), TransportFault.ProviderUnavailable, "a 502 with an HTML body"),
                         (async ct => { await Task.Delay(Timeout.Infinite, ct); return null!; }, TransportFault.Timeout, "a hung poll"),
                         (_ => Task.FromException<HttpResponseMessage>(new HttpRequestException("socket " + TgToken, null, HttpStatusCode.BadGateway)), TransportFault.Network, "a connection fault whose message carries the token"),
                     })
            {
                clock.Now += 61;
                long? before = t.Offset;
                http.On("getUpdates", reply);
                var got = await Fault(() => t.ReceiveAsync(default));
                http.On("getUpdates", 200, Tg.Ok());
                await t.ReceiveAsync(default);
                check(got == fault && t.Offset == before, $"{lane}: {title} is {fault} and moves no position");
            }
            check(http.Requests.Count(r => r.Uri.Host != "api.telegram.org") == 0, lane + ": a redirect is never followed");

            // Provider instructions: 409 and 429 hold off further requests; 401 retires the token until it changes.
            int sent = http.Requests.Count;
            http.On("getUpdates", 409, Tg.Error(409));
            check(await Fault(() => t.ReceiveAsync(default)) == TransportFault.PollConflict, lane + ": 409 is a poll conflict (another poller or a webhook)");
            check(await Fault(() => t.ReceiveAsync(default)) == TransportFault.PollConflict && http.Requests.Count == sent + 1, lane + ": the conflict cools down without requests");
            clock.Now += 61;
            http.On("getUpdates", 429, Tg.Error(429, retry: 7));
            check(await Fault(() => t.ReceiveAsync(default)) == TransportFault.RateLimited && t.Health.CooldownUntilUtc == DateTimeOffset.FromUnixTimeSeconds(clock.Now + 7),
                lane + ": 429 honours retry_after");
            clock.Now += 6;
            check(await Fault(() => t.ReceiveAsync(default)) == TransportFault.RateLimited && http.Requests.Count == sent + 2, lane + ": no request before retry_after elapses");
            clock.Now += 2;
            http.On("getUpdates", 200, Tg.Ok());
            check((await t.ReceiveAsync(default)).Count == 0, lane + ": polling resumes after retry_after");
            http.On("getUpdates", 401, Tg.Error(401));
            check(await Fault(() => t.ReceiveAsync(default)) == TransportFault.CredentialRejected, lane + ": 401 rejects the token");
            int afterReject = http.Requests.Count;
            check(await Fault(() => t.ReceiveAsync(default)) == TransportFault.CredentialRejected && http.Requests.Count == afterReject,
                lane + ": a rejected token is never presented again");
            secrets.Put(options.Secret, TgOther);
            http.On("getMe", 200, Tg.Me()).On("getUpdates", 200, Tg.Ok());
            await t.ReceiveAsync(default);
            check(http.Requests.Skip(afterReject).Select(r => r.Name).SequenceEqual(["getMe", "getUpdates"]),
                lane + ": a rotated token is confirmed with getMe before polling");
            secrets.Put(options.Secret, TgToken);
            int beforeBack = http.Requests.Count;
            check(await Fault(() => t.ReceiveAsync(default)) == TransportFault.CredentialRejected &&
                  await Fault(() => t.SendAsync("123456789", "x", default)) == TransportFault.CredentialRejected && http.Requests.Count == beforeBack,
                lane + ": the previously rejected token stays retired after a rotation back");
            secrets.Put(options.Secret, TgOther);

            // Sends: only the creator, only plain text, one attempt unless Telegram said it was not accepted.
            http.Clear();
            check(await Fault(() => t.SendAsync("987654321", "x", default)) == TransportFault.Refused &&
                  await Fault(() => t.SendAsync("123456789", new string('x', RoomsTransport.MaxText + 1), default)) == TransportFault.Refused &&
                  await Fault(() => t.SendAsync("123456789", " ", default)) == TransportFault.Refused && http.Requests.Count == 0,
                lane + ": another recipient, oversized or empty text never reaches the provider");
            http.On("sendMessage", 200, Tg.Sent());
            await t.SendAsync("123456789", "Room selected.", default);
            var send = http.Requests.Single();
            using (var body = JsonDocument.Parse(send.Body))
                check(send.Uri.AbsolutePath == "/bot" + TgOther + "/sendMessage" && body.RootElement.GetProperty("chat_id").GetInt64() == Creator &&
                      body.RootElement.GetProperty("text").GetString() == "Room selected." &&
                      body.RootElement.GetProperty("link_preview_options").GetProperty("is_disabled").GetBoolean() &&
                      body.RootElement.GetProperty("protect_content").GetBoolean() && !body.RootElement.TryGetProperty("parse_mode", out _) &&
                      !body.RootElement.TryGetProperty("reply_markup", out _) && body.RootElement.EnumerateObject().Count() == 4,
                    lane + ": sendMessage is plain text to the creator, previews off, content protected");
            foreach (var (status, payload, fault, title) in new (int, string, TransportFault, string)[] {
                         (200, Tg.Sent(chat: Stranger), TransportFault.UncertainDelivery, "a 200 naming another chat"),
                         (200, "garbage", TransportFault.UncertainDelivery, "an unreadable 200"),
                         (500, Tg.Error(500), TransportFault.UncertainDelivery, "a 500"),
                         (403, Tg.Error(403), TransportFault.Refused, "a 403 (bot blocked)"),
                         (400, Tg.Error(400), TransportFault.Refused, "a 400") })
            {
                http.Clear();
                http.On("sendMessage", status, payload);
                check(await Fault(() => t.SendAsync("123456789", "status", default)) == fault && http.Count("sendMessage") == 1,
                    $"{lane}: {title} is {fault} after exactly one attempt");
            }
            http.Clear();
            http.Hang("sendMessage");
            check(await Fault(() => t.SendAsync("123456789", "status", default)) == TransportFault.UncertainDelivery && http.Count("sendMessage") == 1,
                lane + ": a send timeout is uncertain and never repeated");
            http.Clear();
            http.On("sendMessage", 429, Tg.Error(429, retry: 1)).On("sendMessage", 200, Tg.Sent());
            await t.SendAsync("123456789", "status", default);
            check(http.Count("sendMessage") == 2 && waits.Last() == TimeSpan.FromSeconds(1), lane + ": a short 429 is retried once after retry_after");
            http.Clear();
            http.On("sendMessage", 429, Tg.Error(429, retry: 1)).On("sendMessage", 429, Tg.Error(429, retry: 1));
            check(await Fault(() => t.SendAsync("123456789", "status", default)) == TransportFault.RateLimited && http.Count("sendMessage") == 2,
                lane + ": a second 429 is final");
            clock.Now += 2;
            http.Clear();
            http.On("sendMessage", 429, Tg.Error(429, retry: 30));
            check(await Fault(() => t.SendAsync("123456789", "status", default)) == TransportFault.RateLimited && http.Count("sendMessage") == 1,
                lane + ": a long retry_after is not waited out inline");
            check(await Fault(() => t.SendAsync("123456789", "status", default)) == TransportFault.RateLimited && http.Count("sendMessage") == 1,
                lane + ": and no send is attempted before it elapses");
            check(await Fault(() => t.ReceiveAsync(default)) == TransportFault.RateLimited && http.Requests.Count == 1, lane + ": nor any poll");
            clock.Now += 31;
            http.Clear();
            for (int i = 0; i < 30; i++) http.On("sendMessage", 200, Tg.Sent());
            int accepted = 0;
            for (int i = 0; i < 25; i++) if (await Fault(() => t.SendAsync("123456789", "n" + i, default)) is null) accepted++;
            check(accepted < 25 && accepted <= TelegramRoomsTransport.SendsPerMinute && http.Count("sendMessage") == accepted, lane + ": the local send budget is enforced without requests");
            clock.Now += 61;
            http.Clear();
            for (int i = 0; i < 30; i++) http.On("getUpdates", 200, Tg.Ok());
            int polled = 0;
            for (int i = 0; i < 25; i++) if (await Fault(() => t.ReceiveAsync(default)) is null) polled++;
            check(polled == TelegramRoomsTransport.PollsPerMinute && http.Count("getUpdates") == polled, lane + ": the local poll budget is enforced without requests");
            clock.Now += 61;
            using (var cancelled = new CancellationTokenSource())
            {
                cancelled.Cancel();
                bool threw = false;
                try { await t.SendAsync("123456789", "x", cancelled.Token); } catch (OperationCanceledException) { threw = true; }
                check(threw, lane + ": caller cancellation surfaces as cancellation");
            }

            // Concurrent polls are refused locally; a deleted credential stops the transport at once.
            http.Clear();
            var gate = new TaskCompletionSource<HttpResponseMessage>();
            http.On("getUpdates", _ => gate.Task);
            var first = t.ReceiveAsync(default);
            check(await Fault(() => t.ReceiveAsync(default)) == TransportFault.PollConflict && http.Count("getUpdates") == 1, lane + ": a concurrent poll is refused");
            gate.SetResult(FakeHttp.Response(200, Tg.Ok()));
            await first;
            secrets.Delete(options.Secret);
            check(await Fault(() => t.ReceiveAsync(default)) == TransportFault.CredentialUnavailable &&
                  await Fault(() => t.SendAsync("123456789", "x", default)) == TransportFault.CredentialUnavailable && http.Requests.Count == 1,
                lane + ": deleting the credential revokes polling and sending at once");
            t.Dispose();
            check(await Fault(() => t.ReceiveAsync(default)) == TransportFault.Closed, lane + ": a disposed transport fails closed");
            using (var reopened = Open()) check(reopened.Offset == 120, lane + ": a restart resumes from the committed position");
        }
        finally { Directory.Delete(dir, true); }
    }

    // Review 6258798381 B1: the Bot API restarts update IDs at a random value after a week without updates, and serves the
    // queue head when the offset is ahead of it. A lower ID must re-seat the cursor, never wedge the transport.
    static async Task TelegramReset(Action<bool, string> check)
    {
        const string lane = "Transport/Telegram reset";
        string dir = Directory.CreateTempSubdirectory("poe-c22-tgreset-").FullName;
        try
        {
            var clock = new ManualClock();
            var http = new FakeHttp();
            var secrets = new MemorySecrets();
            var options = new TelegramRoomsOptions("rooms-telegram", Bot, Creator, Path.Combine(dir, "tg.cursor"));
            secrets.Put(options.Secret, TgToken);
            var tg = new Tg(clock);
            var t = new TelegramRoomsTransport(options, secrets, http, clock);
            http.On("getMe", 200, Tg.Me()).On("getUpdates", 200, Tg.Ok(tg.Update(99, Creator, "/room select work")));
            await t.ReceiveAsync(default);
            http.On("getUpdates", 200, Tg.Ok());
            await t.ReceiveAsync(default);
            check(t.Offset == 100, lane + ": the cursor stands at 100");
            // The reviewer's repro: cursor 100, the provider returns only update 50.
            http.On("getUpdates", 200, Tg.Ok(tg.Update(50, Creator, "/room status", date: clock.Now + 1)));
            var low = await t.ReceiveAsync(default);
            check(low.Count == 1 && low[0].Verified && t.Health.Resets == 1, lane + ": the restarted update is delivered and the restart counted");
            http.On("getUpdates", 200, Tg.Ok());
            var after = await Fault(() => t.ReceiveAsync(default));
            check(after is null && t.Offset == 51 && JsonDocument.Parse(http.Requests.Last().Body).RootElement.GetProperty("offset").GetInt64() == 51,
                lane + ": the next poll re-seats the cursor to 51 and polls from there instead of wedging");
            for (int i = 0; i < 3; i++)
            {
                http.On("getUpdates", 200, Tg.Ok());
                check(await Fault(() => t.ReceiveAsync(default)) is null, lane + ": polling continues after the restart");
                clock.Now += 1;
            }
            t.Dispose();
            using (var again = new TelegramRoomsTransport(options, secrets, http, clock))
                check(again.Offset == 51, lane + ": the re-seated position is durable");
            // A forward batch never re-seats backwards.
            using (var c = TransportCursor.Open(Path.Combine(dir, "x.cursor"), ChatChannel.Telegram, "rooms-telegram"))
            {
                c.Advance(10); c.Reseat(4);
                bool negative = false;
                try { c.Reseat(-1); } catch (InvalidOperationException) { negative = true; }
                check(c.Offset == 4 && negative, lane + ": only an explicit re-seat moves the cursor back, and never below zero");
            }
        }
        finally { Directory.Delete(dir, true); }
    }

    // ---------------------------------------------------------------- WhatsApp
    sealed class Wa(ManualClock clock)
    {
        public string Message(string from, string text, string id, long? at = null, string type = "text", string extra = "") =>
            $$"""{"from":"{{from}}","id":"{{id}}","timestamp":"{{at ?? clock.Now}}","type":"{{type}}","text":{"body":{{Ser(text)}}}{{extra}}}""";
        public static string Ok(long next, string agent = Agent, params string[] messages) =>
            "{\"object\":\"whatsapp_agent_platform\",\"entry\":[{\"id\":\"" + agent + "\",\"changes\":[{\"field\":\"messages\",\"value\":{\"messaging_product\":\"whatsapp\",\"contacts\":[{\"wa_id\":\"user:" + WaCreator + "\"}],\"messages\":[" + string.Join(",", messages) + "],\"statuses\":[]}}]}],\"next_offset\":" + next + "}";
        public static string Sent(string to = "user:" + WaCreator, string id = "wamid.SENT1") =>
            $$"""{"messaging_product":"whatsapp","contacts":[{"input":"{{to}}","wa_id":"{{to}}"}],"messages":[{"id":"{{id}}"}]}""";
        public static string Error(int code) => """{"error":{"message":"(#""" + (code) + """) synthetic","type":"OAuthException","code":""" + (code) + ""","fbtrace_id":"T"}}""";
    }

    static async Task WhatsApp(Action<bool, string> check)
    {
        const string lane = "Transport/WhatsApp";
        string dir = Directory.CreateTempSubdirectory("poe-c22-wa-").FullName;
        try
        {
            var clock = new ManualClock();
            var http = new FakeHttp();
            var secrets = new MemorySecrets();
            var waits = new List<TimeSpan>();
            var options = new WhatsAppRoomsOptions("rooms-whatsapp", Agent, WaCreator, Path.Combine(dir, "wa.cursor"));
            var wa = new Wa(clock);
            WhatsAppRoomsTransport Open() => new(options, secrets, http, clock, (d, _) => { waits.Add(d); return Task.CompletedTask; })
                { RequestTimeout = TimeSpan.FromMilliseconds(200) };
            foreach (var bad in new[] { options with { AgentId = "agent" }, options with { CreatorId = "user:" + WaCreator }, options with { CreatorId = "0155" },
                         options with { CreatorId = new string('9', 20) } })
            {
                bool refused = false;
                try { new WhatsAppRoomsTransport(bad, secrets, http, clock).Dispose(); } catch (ArgumentException) { refused = true; }
                check(refused, lane + ": an invalid enrollment is refused at construction");
            }
            var t = Open();
            check(await Fault(() => t.ReceiveAsync(default)) == TransportFault.CredentialUnavailable && http.Requests.Count == 0, lane + ": no stored key, no request");
            secrets.Put(options.Secret, "bad key\r\nX-Injected: 1");
            check(await Fault(() => t.ReceiveAsync(default)) == TransportFault.CredentialUnavailable && http.Requests.Count == 0,
                lane + ": a key that could inject headers is refused locally");
            secrets.Put(options.Secret, WaKey);

            http.On("updates", 204, "");
            check((await t.ReceiveAsync(default)).Count == 0 && t.Offset is null, lane + ": 204 is an empty poll and moves nothing");
            var poll = http.Requests.Single();
            check(poll.Method == HttpMethod.Get && poll.Uri.ToString() == "https://api.whatsapp.com/agent/v1/updates?offset=0&limit=16&timeout=20" &&
                  poll.Headers["Authorization"] == "Bearer " + WaKey && !poll.Headers.ContainsKey("Cookie"),
                lane + ": GET /updates always carries an explicit offset, a bounded limit and timeout, and the bearer key");
            check(await Fault(() => t.SendAsync(WaCreator, "x", default)) == TransportFault.IdentityMismatch && http.Requests.Count == 1,
                lane + ": nothing is sent until a response has confirmed the agent");

            http.On("updates", 200, Wa.Ok(5, agent: "999000111", wa.Message("user:" + WaCreator, "/room select work", "wamid.A1")));
            check(await Fault(() => t.ReceiveAsync(default)) == TransportFault.IdentityMismatch && t.Offset is null,
                lane + ": a response from another agent (the chat agent) delivers nothing");
            check(await Fault(() => t.ReceiveAsync(default)) == TransportFault.IdentityMismatch && http.Requests.Count == 2, lane + ": and holds off further polls");
            clock.Now += 61;

            string fwd = ",\"context\":{\"id\":\"wamid.Q\",\"from\":\"user:1\",\"forwarded\":true}";
            http.On("updates", 200, Wa.Ok(20, Agent,
                wa.Message("user:" + WaCreator, "/room select work", "wamid.A1"),
                wa.Message("user:" + WaStranger, "/room select work", "wamid.A2"),
                wa.Message(WaCreator, "/room select work", "wamid.A3"),
                wa.Message("user:" + WaCreator, "/room select work", "wamid.A4", extra: fwd),
                wa.Message("user:" + WaCreator, "/room select work", "wamid.A5", extra: ",\"context\":{\"id\":\"wamid.Q\",\"frequently_forwarded\":true}"),
                wa.Message("user:" + WaCreator, "/room select work", "wamid.A6", type: "image"),
                wa.Message("user:" + WaCreator, "/room select work", "wamid.A7", extra: ",\"group_id\":\"g\""),
                wa.Message("user:" + WaCreator, "/room select work", "not-a-wamid"),
                wa.Message("user:" + WaCreator, "/room select work", "wamid.A9", at: clock.Now - 3600),
                wa.Message("user:" + WaCreator, "/room select work", "wamid.A10", at: clock.Now + 3600),
                wa.Message("agent:" + Agent, "/room select work", "wamid.A11"),
                wa.Message("user:" + WaCreator, new string('x', RoomsTransport.MaxText + 1), "wamid.A12"),
                wa.Message("user:" + WaCreator + "0", "/room select work", "wamid.A13"),
                wa.Message("user:" + WaCreator, "/room select work", "wamid.A16", extra: ",\"pad\":\"" + new string('p', RoomsTransport.MaxEventBytes) + "\""),
                "{\"from\":\"user:" + WaCreator + "\",\"id\":\"wamid.A14\",\"timestamp\":\"" + clock.Now + "\",\"type\":\"reaction\",\"reaction\":{\"message_id\":\"wamid.A1\",\"emoji\":\"x\"}}",
                "{\"from\":\"user:" + WaCreator + "\",\"id\":\"wamid.A15\",\"timestamp\":\"1.5e9\",\"type\":\"text\",\"text\":{\"body\":\"/room status\"}}"));
            var batch = await t.ReceiveAsync(default);
            check(batch.Count == 1 && batch[0].Verified, lane + ": exactly the creator's fresh direct text is delivered, verified");
            var parsed = JsonNode.Parse(batch[0].Bytes.Span)!.AsObject();
            check(parsed["from"]!.GetValue<string>() == WaCreator && parsed["id"]!.GetValue<string>() == "wamid.A1" && parsed.Count == 5 &&
                  parsed["text"]!["body"]!.GetValue<string>() == "/room select work", lane + ": the event is rebuilt from verified fields in the bridge's shape");
            check(t.Health.Foreign == 4 && t.Health.Skipped == 11, lane + ": foreign senders and ineligible messages are counted, not delivered");
            check(t.Offset is null, lane + ": next_offset is not committed while the worker holds the batch");
            http.On("updates", 204, "");
            await t.ReceiveAsync(default);
            check(t.Offset == 20 && http.Requests.Last().Uri.Query.Contains("offset=20"), lane + ": the next poll commits and uses next_offset");

            foreach (var (status, payload, fault, title) in new (int, string, TransportFault, string)[] {
                         (200, Wa.Ok(19, Agent), TransportFault.Malformed, "a next_offset behind the request"),
                         (200, Wa.Ok(25, Agent).Replace("whatsapp_agent_platform", "other"), TransportFault.Malformed, "another object type"),
                         (200, Wa.Ok(25, Agent).Replace("\"field\":\"messages\"", "\"field\":\"calls\""), TransportFault.Malformed, "another change field"),
                         (200, "{\"object\":\"whatsapp_agent_platform\",\"entry\":[],\"next_offset\":25}", TransportFault.Malformed, "no entry"),
                         (200, "{\"object\":\"whatsapp_agent_platform\",\"object\":\"x\",\"entry\":[],\"next_offset\":25}", TransportFault.Malformed, "a duplicated property"),
                         (200, "[]", TransportFault.Malformed, "a list"),
                         (200, "", TransportFault.Malformed, "an empty 200"),
                         (400, Wa.Error(131009), TransportFault.Malformed, "a 400"),
                         (403, Wa.Error(131005), TransportFault.Malformed, "a 403"),
                         (500, Wa.Error(2), TransportFault.ProviderUnavailable, "a 500"),
                         (503, Wa.Error(131016), TransportFault.ProviderUnavailable, "a 503") })
            {
                clock.Now += 61;
                http.On("updates", status, payload);
                var got = await Fault(() => t.ReceiveAsync(default));
                http.On("updates", 204, "");
                await t.ReceiveAsync(default);
                check(got == fault && t.Offset == 20, $"{lane}: {title} is {fault} and moves no position");
            }
            http.Hang("updates");
            check(await Fault(() => t.ReceiveAsync(default)) == TransportFault.Timeout && t.Offset == 20, lane + ": a hung poll times out");
            http.On("updates", 200, new string(' ', WhatsAppRoomsTransport.MaxPollBytes + 1));
            check(await Fault(() => t.ReceiveAsync(default)) == TransportFault.Oversized, lane + ": a response over 1 MiB is refused");
            http.On("updates", _ => Task.FromResult(FakeHttp.Streamed(200, Wa.Ok(25, Agent) + new string(' ', WhatsAppRoomsTransport.MaxPollBytes))));
            check(await Fault(() => t.ReceiveAsync(default)) == TransportFault.Oversized, lane + ": a streamed response over 1 MiB without a length is refused");
            http.On("updates", 409, Wa.Error(1752041));
            check(await Fault(() => t.ReceiveAsync(default)) == TransportFault.PollConflict, lane + ": 409 is a poll conflict with the chat lane or a second worker");
            clock.Now += 61;
            int count = http.Requests.Count;
            http.On("updates", 429, Wa.Error(130429));
            check(await Fault(() => t.ReceiveAsync(default)) == TransportFault.RateLimited && t.Health.CooldownUntilUtc == DateTimeOffset.FromUnixTimeSeconds(clock.Now + 5),
                lane + ": 429 backs off (5 s first)");
            clock.Now += 5;
            http.On("updates", 429, Wa.Error(130429));
            check(await Fault(() => t.ReceiveAsync(default)) == TransportFault.RateLimited && t.Health.CooldownUntilUtc == DateTimeOffset.FromUnixTimeSeconds(clock.Now + 10),
                lane + ": then exponentially (10 s)");
            check(await Fault(() => t.ReceiveAsync(default)) == TransportFault.RateLimited && http.Requests.Count == count + 2, lane + ": with no request during the back-off");
            clock.Now += 10;
            http.On("updates", 429, Wa.Error(130429), r => r.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(40)));
            check(await Fault(() => t.ReceiveAsync(default)) == TransportFault.RateLimited && t.Health.CooldownUntilUtc == DateTimeOffset.FromUnixTimeSeconds(clock.Now + 40),
                lane + ": a Retry-After header is honoured");
            clock.Now += 40;

            // Sends follow the manual's retry table.
            http.Clear();
            http.On("updates", 200, Wa.Ok(20, Agent));
            await t.ReceiveAsync(default);
            http.On("messages", 200, Wa.Sent());
            await t.SendAsync(WaCreator, "Reply posted.", default);
            var send = http.Requests.Single(r => r.Name == "messages");
            using (var body = JsonDocument.Parse(send.Body))
                check(send.Uri.ToString() == "https://api.whatsapp.com/agent/v1/messages" && send.Headers["Authorization"] == "Bearer " + WaKey &&
                      body.RootElement.GetProperty("messaging_product").GetString() == "whatsapp" && body.RootElement.GetProperty("to").GetString() == "user:" + WaCreator &&
                      body.RootElement.GetProperty("type").GetString() == "text" && body.RootElement.GetProperty("text").GetProperty("body").GetString() == "Reply posted." &&
                      !body.RootElement.GetProperty("text").GetProperty("preview_url").GetBoolean() && !body.RootElement.TryGetProperty("context", out _),
                    lane + ": POST /messages is plain text to the creator's identifier with previews off");
            check(await Fault(() => t.SendAsync(WaStranger, "x", default)) == TransportFault.Refused && http.Count("messages") == 1,
                lane + ": another recipient never reaches the provider");
            foreach (var (replies, fault, attempts, title) in new ((int, string)[], TransportFault?, int, string)[] {
                         ([(503, Wa.Error(131016)), (200, Wa.Sent())], null, 2, "503/131016 (not accepted) is sent again once"),
                         ([(503, Wa.Error(131016)), (503, Wa.Error(131016))], TransportFault.Refused, 2, "a second 503/131016 is final and certainly not sent"),
                         ([(429, Wa.Error(130429)), (200, Wa.Sent())], null, 2, "429 is sent again once"),
                         ([(503, "")], TransportFault.UncertainDelivery, 1, "a 503 without 131016 is uncertain and not repeated"),
                         ([(500, Wa.Error(2))], TransportFault.UncertainDelivery, 1, "a 500 is uncertain and not repeated"),
                         ([(200, Wa.Sent(to: "user:" + WaStranger))], TransportFault.UncertainDelivery, 1, "a 200 routed elsewhere is uncertain"),
                         ([(200, Wa.Sent(id: "x"))], TransportFault.UncertainDelivery, 1, "a 200 without a wamid is uncertain"),
                         ([(403, Wa.Error(131005))], TransportFault.Refused, 1, "403/131005 is refused"),
                         ([(400, Wa.Error(131009))], TransportFault.Refused, 1, "a 400 is refused") })
            {
                http.Clear();
                foreach (var (status, payload) in replies) http.On("messages", status, payload);
                clock.Now += 61;
                check(await Fault(() => t.SendAsync(WaCreator, "status", default)) == fault && http.Count("messages") == attempts, $"{lane}: {title}");
            }
            http.Clear();
            http.Hang("messages");
            check(await Fault(() => t.SendAsync(WaCreator, "status", default)) == TransportFault.UncertainDelivery && http.Count("messages") == 1,
                lane + ": a send timeout is uncertain and never repeated");
            http.Clear();
            http.Throw("messages", new IOException("reset"));
            check(await Fault(() => t.SendAsync(WaCreator, "status", default)) == TransportFault.UncertainDelivery && http.Count("messages") == 1,
                lane + ": a reset after the request is uncertain and never repeated");
            http.Clear();
            http.On("messages", 429, Wa.Error(130429), r => r.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(30)));
            check(await Fault(() => t.SendAsync(WaCreator, "status", default)) == TransportFault.RateLimited && http.Count("messages") == 1,
                lane + ": a long Retry-After on a send is not waited out inline");
            clock.Now += 61;
            http.Clear();
            for (int i = 0; i < 20; i++) http.On("messages", 200, Wa.Sent());
            int accepted = 0;
            for (int i = 0; i < 15; i++) if (await Fault(() => t.SendAsync(WaCreator, "n" + i, default)) is null) accepted++;
            check(accepted == WhatsAppRoomsTransport.SendsPerMinute && http.Count("messages") == accepted, lane + ": the 12/min send limit is kept locally");
            clock.Now += 61;
            http.Clear();
            http.On("messages", 401, Wa.Error(190));
            check(await Fault(() => t.SendAsync(WaCreator, "x", default)) == TransportFault.CredentialRejected, lane + ": 401/190 rejects the key");
            check(await Fault(() => t.ReceiveAsync(default)) == TransportFault.CredentialRejected && http.Requests.Count == 1, lane + ": a rejected key is not presented again");
            secrets.Put(options.Secret, WaOther);
            http.On("updates", 400, Wa.Error(100));
            check(await Fault(() => t.ReceiveAsync(default)) == TransportFault.CredentialRejected, lane + ": 400/100 (invalid token) rejects the key");
            t.Dispose();
        }
        finally { Directory.Delete(dir, true); }
    }

    // ---------------------------------------------------------------- Enrollment
    static async Task Enrollment(Action<bool, string> check)
    {
        const string lane = "Transport/enrollment";
        string dir = Directory.CreateTempSubdirectory("poe-c22-enrol-").FullName;
        try
        {
            var clock = new ManualClock();
            var http = new FakeHttp();
            var secrets = new MemorySecrets();
            var tg = new Tg(clock);
            var wa = new Wa(clock);
            var challenge = ChannelEnrollment.Challenge(clock);
            var codes = Enumerable.Range(0, 50).Select(_ => ChannelEnrollment.Challenge(clock).Code).ToHashSet();
            check(System.Text.RegularExpressions.Regex.IsMatch(challenge.Code, @"\AROOMS-[A-Z2-9]{5}-[A-Z2-9]{5}\z") && codes.Count == 50 &&
                  challenge.ExpiresUtc - challenge.IssuedUtc == TimeSpan.FromMinutes(10) && !challenge.ToString().Contains(challenge.Code),
                lane + ": the one-time code is random, short-lived and never formatted");

            var tgName = new ChannelSecretName(ChatChannel.Telegram, "rooms-telegram");
            var waName = new ChannelSecretName(ChatChannel.WhatsApp, "rooms-whatsapp");
            var alert = new ChannelSecret("5555555555:" + TgSecretPart);
            var reserved = new ReservedLanes([alert.Digest(), new ChannelSecret(WaOther).Digest()], ["5555555555", "999000111"]);
            check(ChannelEnrollment.StoreCredential(tgName, alert, secrets, reserved).Reason == "reserved-lane" &&
                  ChannelEnrollment.StoreCredential(tgName, new ChannelSecret("5555555555:" + TgOther[11..]), secrets, reserved).Reason == "reserved-lane" &&
                  ChannelEnrollment.StoreCredential(waName, new ChannelSecret(WaOther), secrets, reserved).Reason == "reserved-lane" &&
                  secrets.Read(tgName) is null && secrets.Read(waName) is null,
                lane + ": the alert bot and chat agent credentials are refused for Rooms");
            check(ChannelEnrollment.StoreCredential(tgName, new ChannelSecret("12:short"), secrets, reserved).Reason == "credential-format" &&
                  ChannelEnrollment.StoreCredential(waName, new ChannelSecret("a b"), secrets, reserved).Reason == "credential-format",
                lane + ": malformed credentials are refused before storage");
            check(ChannelEnrollment.StoreCredential(tgName, new ChannelSecret(TgToken), secrets, reserved).Status == EnrollmentStatus.Stored &&
                  ChannelEnrollment.StoreCredential(waName, new ChannelSecret(WaKey), secrets, reserved).Status == EnrollmentStatus.Stored,
                lane + ": separate Rooms credentials are stored through the host interface");

            string tgCursor = Path.Combine(dir, "tg.cursor");
            http.On("getMe", 200, Tg.Me(id: 1234567));
            check((await ChannelEnrollment.BindTelegramAsync("rooms-telegram", challenge, tgCursor, secrets, reserved, http, clock: clock)).Reason == "identity-mismatch",
                lane + ": Telegram binding stops when getMe names another bot");
            http.Clear();
            http.On("getMe", 200, Tg.Me()).On("getUpdates", 200, Tg.Ok(
                tg.Update(300, Stranger, "ROOMS-WRONG-CODE0"),
                tg.Update(301, Creator, challenge.Code, extra: ",\"forward_origin\":{\"type\":\"user\",\"date\":1}"),
                tg.Update(302, Creator, challenge.Code, type: "group", chat: -100),
                tg.Update(303, Creator, challenge.Code, date: challenge.IssuedUtc.ToUnixTimeSeconds() - 600),
                tg.Update(304, Creator, " " + challenge.Code.ToLowerInvariant() + " ")));
            var bound = await ChannelEnrollment.BindTelegramAsync("rooms-telegram", challenge, tgCursor, secrets, reserved, http, clock: clock);
            check(bound is { Status: EnrollmentStatus.Bound, Record: { AccountId: "4242424242", CreatorId: "123456789", InitialOffset: 305 } },
                lane + ": the code from a direct private chat binds its sender, past forwarded, group and old copies");
            using (var c = TransportCursor.Open(tgCursor, ChatChannel.Telegram, "rooms-telegram")) check(c.Offset == 305, lane + ": the cursor is seeded past the code");
            int beforeSpent = http.Requests.Count;
            check((await ChannelEnrollment.BindTelegramAsync("rooms-telegram", challenge, Path.Combine(dir, "other.cursor"), secrets, reserved, http, clock: clock)).Reason ==
                  "challenge-used" && http.Requests.Count == beforeSpent, lane + ": a spent code binds nothing again, before any request");
            var fresh = ChannelEnrollment.Challenge(clock);
            http.On("getMe", 200, Tg.Me()).On("getUpdates", 200, Tg.Ok(tg.Update(306, Creator, fresh.Code)));
            check((await ChannelEnrollment.BindTelegramAsync("rooms-telegram", fresh, tgCursor, secrets, reserved, http, clock: clock)).Reason == "cursor-exists",
                lane + ": a second binding never overwrites an existing cursor");
            var record = bound.Record!;
            using (var fromRecord = new TelegramRoomsTransport(record.Telegram(tgCursor), secrets, http, clock))
                check(fromRecord.Destination == new Destination(ChatChannel.Telegram, "rooms-telegram", "123456789") && fromRecord.Offset == 305,
                    lane + ": the record builds the transport options");
            http.Clear();
            challenge = ChannelEnrollment.Challenge(clock);
            http.On("getMe", 401, Tg.Error(401));
            check((await ChannelEnrollment.BindTelegramAsync("rooms-telegram", challenge, Path.Combine(dir, "x.cursor"), secrets, reserved, http, clock: clock)).Status ==
                  EnrollmentStatus.CredentialRejected, lane + ": a revoked token is reported");
            http.Clear();
            var late = clock.Now;
            clock.Now = challenge.ExpiresUtc.ToUnixTimeSeconds() + 1;
            http.On("getMe", 200, Tg.Me());
            check((await ChannelEnrollment.BindTelegramAsync("rooms-telegram", challenge, Path.Combine(dir, "y.cursor"), secrets, reserved, http, clock: clock)).Status ==
                  EnrollmentStatus.Expired && http.Count("getUpdates") == 0, lane + ": an expired code binds nothing");
            clock.Now = late;

            challenge = ChannelEnrollment.Challenge(clock);
            string waCursor = Path.Combine(dir, "wa.cursor");
            http.Clear();
            http.On("updates", 204, "").On("updates", 200, Wa.Ok(40, Agent,
                wa.Message("user:" + WaStranger, challenge.Code, "wamid.E1"),
                wa.Message("user:" + WaCreator, "hello", "wamid.E2"),
                wa.Message("user:" + WaCreator, challenge.Code, "wamid.E3")));
            http.On("statuses", 403, Wa.Error(131005)).On("statuses", 200, "{\"success\":true}");
            var waBound = await ChannelEnrollment.BindWhatsAppAsync("rooms-whatsapp", challenge, waCursor, secrets, reserved, http, clock: clock);
            check(waBound is { Status: EnrollmentStatus.Bound, Record: { AccountId: Agent, CreatorId: WaCreator, InitialOffset: 40 } } && http.Count("statuses") == 2,
                lane + ": WhatsApp binds only the sender the provider confirms as the agent's creator");
            check(JsonDocument.Parse(http.Requests.Last(r => r.Name == "statuses").Body).RootElement.GetProperty("message_id").GetString() == "wamid.E3",
                lane + ": the confirming read receipt names the code message");
            challenge = ChannelEnrollment.Challenge(clock);
            http.Clear();
            http.On("updates", 200, Wa.Ok(40, "999000111", wa.Message("user:" + WaCreator, challenge.Code, "wamid.E3")));
            check((await ChannelEnrollment.BindWhatsAppAsync("rooms-whatsapp", challenge, Path.Combine(dir, "wa2.cursor"), secrets, reserved, http, clock: clock)).Reason ==
                  "reserved-lane", lane + ": a key for the reserved chat agent is refused");
            challenge = ChannelEnrollment.Challenge(clock);
            http.Clear();
            http.On("updates", 200, Wa.Ok(40, Agent, wa.Message("user:" + new string('7', 25), challenge.Code, "wamid.E4")));
            check((await ChannelEnrollment.BindWhatsAppAsync("rooms-whatsapp", challenge, Path.Combine(dir, "wa3.cursor"), secrets, reserved, http, clock: clock)).Reason ==
                  "creator-unsupported", lane + ": an identifier the bridge cannot hold is refused, not truncated");
            challenge = ChannelEnrollment.Challenge(clock);
            http.Clear();
            http.On("updates", 401, Wa.Error(190));
            check((await ChannelEnrollment.BindWhatsAppAsync("rooms-whatsapp", challenge, Path.Combine(dir, "wa4.cursor"), secrets, reserved, http, clock: clock)).Status ==
                  EnrollmentStatus.CredentialRejected, lane + ": a rejected key is reported");

            // Revoke: credential and cursor go; the transport stops at its next request.
            using var live = new WhatsAppRoomsTransport(waBound.Record!.WhatsApp(Path.Combine(dir, "wa-live.cursor")), secrets, http, clock);
            var revoked = ChannelEnrollment.Revoke(tgName, secrets, tgCursor);
            check(revoked.Status == EnrollmentStatus.Revoked && secrets.Read(tgName) is null && !File.Exists(tgCursor), lane + ": revoke removes the credential and cursor");
            check(ChannelEnrollment.Revoke(tgName, secrets, tgCursor).Reason == "no-credential", lane + ": revoking twice is harmless");
            ChannelEnrollment.Revoke(waName, secrets, Path.Combine(dir, "none.cursor"));
            http.Clear();
            check(await Fault(() => live.ReceiveAsync(default)) == TransportFault.CredentialUnavailable && http.Requests.Count == 0,
                lane + ": a running transport stops at its next request after revocation");
        }
        finally { Directory.Delete(dir, true); }
    }

    // ---------------------------------------------------------------- Mounted on the worker and host
    static async Task Mounted(Action<bool, string> check)
    {
        const string lane = "Transport/mounted";
        string root = Directory.CreateTempSubdirectory("poe-c22-mount-").FullName;
        try
        {
            var clock = new ManualClock();
            var http = new FakeHttp();
            var secrets = new MemorySecrets();
            var service = new ServiceDouble();
            var tg = new Tg(clock);
            var wa = new Wa(clock);
            string Dir(string name) => Directory.CreateDirectory(Path.Combine(root, name)).FullName;
            var tgOptions = new TelegramRoomsOptions("rooms-telegram", Bot, Creator, Path.Combine(Dir("state"), "tg.cursor"));
            var waOptions = new WhatsAppRoomsOptions("rooms-whatsapp", Agent, WaCreator, Path.Combine(Dir("state"), "wa.cursor"));
            secrets.Put(tgOptions.Secret, TgToken); secrets.Put(waOptions.Secret, WaKey);
            var tgT = new TelegramRoomsTransport(tgOptions, secrets, http, clock);
            var waT = new WhatsAppRoomsTransport(waOptions, secrets, http, clock);
            var actor = new Caller(Guid.NewGuid());
            var aliases = new Dictionary<string, Guid> { ["work"] = ServiceDouble.First };
            ChannelMount Mount(RoomsTransport t, string name, out WorkerChecks.Policy policy)
            {
                policy = new WorkerChecks.Policy(clock, ChannelWorker.DestinationId(t.Destination));
                policy.Allow(ServiceDouble.First);
                policy.Egress[ServiceDouble.First] = [policy.EgressGrant(ServiceDouble.First)];
                return new(new(t.Destination, actor, Dir(name + "-receipts"), Path.Combine(Dir("state"), name + ".db"), aliases), t, policy.Build());
            }
            var mounts = new[] { Mount(tgT, "tg", out _), Mount(waT, "wa", out _) };
            HostConfiguration Config(params string[] features) => new(1, [.. features.Select(f => new HostFeature(f, 1, true))], []);
            using (var off = ChannelHost.Create(Config(ChannelHost.TelegramFeature, ChannelHost.WhatsAppFeature), mounts, service, []))
                check(off.Routes.All(r => r is { State: RouteState.Refused, Reason: "live-not-approved" }) && off.Workers.Count == 0 && http.Requests.Count == 0,
                    lane + ": real transports never start without channels.live");
            using (var reservedHost = ChannelHost.Create(Config(ChannelHost.TelegramFeature, ChannelHost.WhatsAppFeature, ChannelHost.LiveFeature), mounts, service,
                       [(ChatChannel.Telegram, "rooms-telegram"), (ChatChannel.WhatsApp, "rooms-whatsapp")]))
                check(reservedHost.Routes.All(r => r.Reason == "reserved-lane"), lane + ": a transport on a reserved lane is refused");

            var host = ChannelHost.Create(Config(ChannelHost.TelegramFeature, ChannelHost.WhatsAppFeature, ChannelHost.LiveFeature), mounts, service, [],
                clock, TimeSpan.FromMilliseconds(10), TimeSpan.FromSeconds(5));
            check(host.Workers.Count == 2 && host.Routes.All(r => r.State == RouteState.Started), lane + ": with every gate on, both routes start");
            var tgWorker = host.Workers.Single(w => w.Health.Channel == ChatChannel.Telegram);
            var waWorker = host.Workers.Single(w => w.Health.Channel == ChatChannel.WhatsApp);

            async Task<IReadOnlyList<ChannelResult>> Drive(ChannelWorker worker, RoomsTransport t)
            {
                var results = new List<ChannelResult>();
                foreach (var e in await t.ReceiveAsync(default)) results.Add(await worker.HandleAsync(e));
                return results;
            }

            // Telegram: select then status, through HTTP end to end. Status leaves only through sendMessage to the creator.
            http.On("getMe", 200, Tg.Me()).On("getUpdates", 200, Tg.Ok(tg.Update(500, Creator, "/room select work"), tg.Update(501, Stranger, "/room select work"),
                tg.Update(502, Creator, "/room status", date: clock.Now + 1)));
            http.On("sendMessage", 200, Tg.Sent());
            var tgResults = await Drive(tgWorker, tgT);
            check(tgResults.SequenceEqual([ChannelResult.Selected, ChannelResult.Delivered]), lane + ": Telegram select and status run end to end; the stranger never reaches the worker");
            var status = http.Requests.Single(r => r.Name == "sendMessage");
            check(JsonDocument.Parse(status.Body).RootElement.GetProperty("text").GetString()!.StartsWith($"Room {ServiceDouble.First:D}") &&
                  JsonDocument.Parse(status.Body).RootElement.GetProperty("chat_id").GetInt64() == Creator, lane + ": the status went only to the enrolled creator");
            // Replay: the provider re-sends the batch (the offset was never confirmed). The worker's claims refuse it.
            http.On("getUpdates", 200, Tg.Ok(tg.Update(500, Creator, "/room select work"), tg.Update(502, Creator, "/room status", date: clock.Now + 1)));
            var replayed = await Drive(tgWorker, tgT);
            check(replayed.SequenceEqual([ChannelResult.Duplicate, ChannelResult.Duplicate]) && tgT.Offset == 503 && http.Count("sendMessage") == 1,
                lane + ": updates served again below the offset reach the worker, whose durable claims refuse them with no second send");
            // Uncertain send: one attempt, recorded failed, never repeated by the worker.
            http.On("getUpdates", 200, Tg.Ok(tg.Update(503, Creator, "/room status", date: clock.Now + 2)));
            http.On("sendMessage", 500, Tg.Error(500));
            int before = http.Count("sendMessage");
            var uncertain = await Drive(tgWorker, tgT);
            check(uncertain.SequenceEqual([ChannelResult.Unavailable]) && http.Count("sendMessage") == before + 1 &&
                  tgWorker.Store.ReadAudit().Any(a => a.Code == "delivery.failed"), lane + ": an uncertain status send is recorded failed and not retried");

            // WhatsApp: the same through /updates and /messages.
            http.On("updates", 200, Wa.Ok(60, Agent, wa.Message("user:" + WaCreator, "/room select work", "wamid.M1"),
                wa.Message("user:" + WaStranger, "/room select work", "wamid.M2"), wa.Message("user:" + WaCreator, "/room status", "wamid.M3", at: clock.Now + 1)));
            http.On("messages", 200, Wa.Sent());
            var waResults = await Drive(waWorker, waT);
            check(waResults.SequenceEqual([ChannelResult.Selected, ChannelResult.Delivered]) && http.Count("messages") == 1,
                lane + ": WhatsApp select and status run end to end");
            // The provider sends the same messages again: the worker's durable claims refuse them all.
            http.On("updates", 200, Wa.Ok(60, Agent, wa.Message("user:" + WaCreator, "/room select work", "wamid.M1"),
                wa.Message("user:" + WaCreator, "/room status", "wamid.M3", at: clock.Now + 1)));
            var again = await Drive(waWorker, waT);
            check(again.SequenceEqual([ChannelResult.Duplicate, ChannelResult.Duplicate]) && http.Count("messages") == 1,
                lane + ": a replayed WhatsApp batch is Duplicate, with no second send");

            // RunAsync over the real transports: a failing provider is contained, and cancellation stops both workers.
            http.Clear();
            for (int i = 0; i < 50; i++) { http.On("getUpdates", 500, Tg.Error(500)); http.On("updates", 204, ""); }
            using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
            await host.RunAsync(stop.Token);
            check(tgWorker.Health.Faults > 0 && tgWorker.Store.ReadAudit().Any(a => a.Code == "transport.receive-failed") && !tgWorker.Health.Running &&
                  !waWorker.Health.Running, lane + ": a provider outage is recorded and contained in its worker until cancellation");
            host.Dispose();
            tgT.Dispose(); waT.Dispose();
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                string bytes = Encoding.Latin1.GetString(File.ReadAllBytes(file));
                Seen.Add(file + ":" + bytes);
            }
            Seen.Add(tgT.Health.ToString()); Seen.Add(waT.Health.ToString()); Seen.Add(tgWorker.Health.ToString());
            Seen.AddRange(host.Routes.Select(r => r.ToString()));
        }
        finally { Directory.Delete(root, true); }
    }

    // Every exception, health record, audit code, store and cursor file seen in this suite is free of the credentials.
    static void Leakage(Action<bool, string> check)
    {
        check(Seen.Count > 50, "Transport/leakage: the suite collected exceptions and files to inspect");
        string[] canaries = [TgSecretPart, "CANARYtg", "WAKEY.CANARY", "CANARY-0123456789", "ROTATEDtg", "WAKEY.ROTATED"];
        check(!Seen.Any(text => canaries.Any(c => text.Contains(c, StringComparison.Ordinal))),
            "Transport/leakage: no credential appears in any exception, health record, receipt, audit row, store or cursor");
    }
}
