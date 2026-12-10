using Poe.Collaboration.Channels;

// Codex review 6284119379: the enrolled credential and any cooldown are rechecked before every outbound request, including
// a retry; a rejected credential stays blocked for the life of the enrollment; a binding is not committed after expiry.
internal static partial class TransportChecks
{
    static async Task Lifecycle(Action<bool, string> check)
    {
        const string lane = "Lifecycle";
        string dir = Directory.CreateTempSubdirectory("poe-c22-life-").FullName;
        try
        {
            var clock = new ManualClock();
            var http = new FakeHttp();
            var secrets = new MemorySecrets();
            var tg = new Tg(clock);
            var wa = new Wa(clock);
            Func<Task>? duringWait = null;
            Func<TimeSpan, CancellationToken, Task> wait = async (_, _) => { if (duringWait is { } f) await f(); };
            var tgOptions = new TelegramRoomsOptions("rooms-telegram", Bot, Creator, Path.Combine(dir, "tg.cursor"));
            secrets.Put(tgOptions.Secret, TgToken);
            var t = new TelegramRoomsTransport(tgOptions, secrets, http, clock, wait);

            // Revoked while getMe is outstanding: getUpdates is never sent.
            http.On("getMe", _ => { secrets.Delete(tgOptions.Secret); return Task.FromResult(FakeHttp.Response(200, Tg.Me())); });
            check(await Fault(() => t.ReceiveAsync(default)) == TransportFault.CredentialUnavailable && http.Count("getUpdates") == 0,
                lane + ": a credential revoked during getMe sends no getUpdates");
            secrets.Put(tgOptions.Secret, TgToken);
            http.Clear();
            http.On("getMe", 200, Tg.Me()).On("getUpdates", 200, Tg.Ok());
            await t.ReceiveAsync(default);

            // Revoked or rotated during a 429 back-off: the retry is never sent under either credential.
            http.Clear();
            http.On("sendMessage", 429, Tg.Error(429, retry: 1)).On("sendMessage", 200, Tg.Sent());
            duringWait = () => { secrets.Delete(tgOptions.Secret); return Task.CompletedTask; };
            check(await Fault(() => t.SendAsync("123456789", "x", default)) == TransportFault.CredentialUnavailable && http.Count("sendMessage") == 1 &&
                  t.Health.Sent == 0, lane + ": a Telegram credential revoked during back-off sends no retry");
            secrets.Put(tgOptions.Secret, TgToken);
            http.Clear();
            http.On("sendMessage", 429, Tg.Error(429, retry: 1)).On("sendMessage", 200, Tg.Sent());
            duringWait = () => { secrets.Put(tgOptions.Secret, TgOther); return Task.CompletedTask; };
            check(await Fault(() => t.SendAsync("123456789", "x", default)) == TransportFault.CredentialUnavailable && http.Count("sendMessage") == 1,
                lane + ": a Telegram credential rotated during back-off sends no retry under either token");
            duringWait = null;
            secrets.Put(tgOptions.Secret, TgToken);

            // A cooldown set while a send waits also stops its retry.
            http.Clear();
            var held = new TaskCompletionSource<HttpResponseMessage>();
            http.On("getUpdates", _ => held.Task);
            http.On("sendMessage", 429, Tg.Error(429, retry: 1)).On("sendMessage", 200, Tg.Sent());
            var poll = t.ReceiveAsync(default);
            duringWait = async () => { held.SetResult(FakeHttp.Response(409, Tg.Error(409))); await Fault(() => poll); };
            check(await Fault(() => t.SendAsync("123456789", "x", default)) == TransportFault.PollConflict && http.Count("sendMessage") == 1,
                lane + ": a cooldown that starts during back-off stops the retry");
            duringWait = null;
            clock.Now += 61;

            // Rejected while a send waits out its back-off: the retry is never presented.
            http.Clear();
            var rejecting = new TaskCompletionSource<HttpResponseMessage>();
            http.On("getUpdates", _ => rejecting.Task);
            http.On("sendMessage", 429, Tg.Error(429, retry: 1)).On("sendMessage", 200, Tg.Sent());
            var doomed = t.ReceiveAsync(default);
            duringWait = async () => { rejecting.SetResult(FakeHttp.Response(401, Tg.Error(401))); await Fault(() => doomed); };
            check(await Fault(() => t.SendAsync("123456789", "x", default)) == TransportFault.CredentialRejected && http.Count("sendMessage") == 1,
                lane + ": a credential rejected during back-off is not presented for the retry");
            duringWait = null;
            secrets.Put(tgOptions.Secret, "4242424242:FRESHtgFRESHtgFRESHtgFRESHtgFRESH12");
            using (var fresh = new TelegramRoomsTransport(tgOptions with { CursorPath = Path.Combine(dir, "fresh.cursor") }, secrets, http, clock))
            {
                // The store changes between the entry read and the getMe request, with no await in between.
                http.Clear();
                int entry = secrets.Reads;
                secrets.OnRead = n => { if (n == entry + 2) secrets.Delete(tgOptions.Secret); };
                check(await Fault(() => fresh.ReceiveAsync(default)) == TransportFault.CredentialUnavailable && http.Requests.Count == 0,
                    lane + ": the credential is rechecked immediately before getMe");
                secrets.OnRead = null;
            }
            secrets.Put(tgOptions.Secret, TgToken);

            // Rejected credentials stay blocked until re-enrollment: reject A, reject B, restore A.
            http.Clear();
            http.On("getUpdates", 401, Tg.Error(401));
            await Fault(() => t.ReceiveAsync(default));
            secrets.Put(tgOptions.Secret, TgOther);
            http.On("getMe", 401, Tg.Error(401));
            await Fault(() => t.ReceiveAsync(default));
            secrets.Put(tgOptions.Secret, TgToken);
            int before = http.Requests.Count;
            check(await Fault(() => t.ReceiveAsync(default)) == TransportFault.CredentialRejected && http.Requests.Count == before,
                lane + ": an earlier rejected credential stays blocked after another is rejected");
            t.Dispose();
            using (var reenrolled = new TelegramRoomsTransport(tgOptions with { CursorPath = Path.Combine(dir, "tg2.cursor") }, secrets, http, clock))
            {
                http.Clear();
                http.On("getMe", 200, Tg.Me()).On("getUpdates", 200, Tg.Ok());
                check(await Fault(() => reenrolled.ReceiveAsync(default)) is null, lane + ": a new enrollment starts with no rejection history");
            }

            // WhatsApp: rotated during the 503/131016 back-off.
            var waOptions = new WhatsAppRoomsOptions("rooms-whatsapp", Agent, WaCreator, Path.Combine(dir, "wa.cursor"));
            secrets.Put(waOptions.Secret, WaKey);
            var w = new WhatsAppRoomsTransport(waOptions, secrets, http, clock, wait);
            http.Clear();
            http.On("updates", 200, Wa.Ok(3, Agent));
            await w.ReceiveAsync(default);
            http.Clear();
            int waEntry = secrets.Reads;
            secrets.OnRead = n => { if (n == waEntry + 2) secrets.Delete(waOptions.Secret); };
            check(await Fault(() => w.ReceiveAsync(default)) == TransportFault.CredentialUnavailable && http.Requests.Count == 0,
                lane + ": the key is rechecked immediately before /updates");
            secrets.OnRead = null;
            secrets.Put(waOptions.Secret, WaKey);
            http.On("messages", 503, Wa.Error(131016)).On("messages", 200, Wa.Sent());
            duringWait = () => { secrets.Put(waOptions.Secret, WaOther); return Task.CompletedTask; };
            check(await Fault(() => w.SendAsync(WaCreator, "x", default)) == TransportFault.CredentialUnavailable && http.Count("messages") == 1 &&
                  w.Health.Sent == 0, lane + ": a WhatsApp key rotated during back-off sends no retry");
            duringWait = null;
            w.Dispose();

            // Enrollment: a challenge that expires while the response or receipt is outstanding binds nothing.
            secrets.Put(tgOptions.Secret, TgToken);
            secrets.Put(waOptions.Secret, WaKey);
            var c1 = ChannelEnrollment.Challenge(clock);
            http.Clear();
            http.On("getMe", 200, Tg.Me()).On("getUpdates", _ =>
            {
                clock.Now = c1.ExpiresUtc.ToUnixTimeSeconds() + 1;
                return Task.FromResult(FakeHttp.Response(200, Tg.Ok(tg.Update(1, Creator, c1.Code, date: c1.IssuedUtc.ToUnixTimeSeconds()))));
            });
            string tgBind = Path.Combine(dir, "bind-tg.cursor");
            var expiredTg = await ChannelEnrollment.BindTelegramAsync("rooms-telegram", c1, tgBind, secrets, ReservedLanes.None, http, clock: clock);
            check(expiredTg.Status == EnrollmentStatus.Expired && !File.Exists(tgBind), lane + ": Telegram binding is not committed after the code expires mid-poll");
            var c2 = ChannelEnrollment.Challenge(clock);
            http.Clear();
            http.On("updates", 200, Wa.Ok(5, Agent, wa.Message("user:" + WaCreator, c2.Code, "wamid.L1")));
            http.On("statuses", _ =>
            {
                clock.Now = c2.ExpiresUtc.ToUnixTimeSeconds() + 1;
                return Task.FromResult(FakeHttp.Response(200, "{\"success\":true}"));
            });
            string waBind = Path.Combine(dir, "bind-wa.cursor");
            var expiredWa = await ChannelEnrollment.BindWhatsAppAsync("rooms-whatsapp", c2, waBind, secrets, ReservedLanes.None, http, clock: clock);
            check(expiredWa.Status == EnrollmentStatus.Expired && !File.Exists(waBind), lane + ": WhatsApp binding is not committed after the code expires mid-receipt");
        }
        finally { Directory.Delete(dir, true); }
    }
}

// Codex review 6284836025: the enrollment credential is pinned for the whole binding.
internal static partial class TransportChecks
{
    static async Task EnrollmentPinning(Action<bool, string> check)
    {
        const string lane = "Lifecycle/enrollment";
        string dir = Directory.CreateTempSubdirectory("poe-c22-pin-").FullName;
        try
        {
            var clock = new ManualClock();
            var http = new FakeHttp();
            var secrets = new MemorySecrets();
            var tg = new Tg(clock);
            var wa = new Wa(clock);
            var tgName = new ChannelSecretName(ChatChannel.Telegram, "rooms-telegram");
            var waName = new ChannelSecretName(ChatChannel.WhatsApp, "rooms-whatsapp");
            foreach (var (change, title) in new (Action, string)[] { (() => secrets.Delete(tgName), "deleted"), (() => secrets.Put(tgName, TgOther), "rotated") })
            {
                secrets.Put(tgName, TgToken);
                var c = ChannelEnrollment.Challenge(clock);
                http.Clear();
                http.On("getMe", 200, Tg.Me()).On("getUpdates", _ =>
                {
                    change();
                    return Task.FromResult(FakeHttp.Response(200, Tg.Ok(tg.Update(1, Creator, c.Code))));
                });
                string cursor = Path.Combine(dir, "tg-" + title + ".cursor");
                var outcome = await ChannelEnrollment.BindTelegramAsync("rooms-telegram", c, cursor, secrets, ReservedLanes.None, http, clock: clock);
                check(outcome is { Status: EnrollmentStatus.Refused, Reason: "credential-changed", Record: null } && !File.Exists(cursor),
                    $"{lane}: a Telegram credential {title} during the poll binds nothing and seeds no cursor");
                secrets.Put(tgName, TgToken);
                c = ChannelEnrollment.Challenge(clock);
                http.Clear();
                http.On("getMe", _ => { change(); return Task.FromResult(FakeHttp.Response(200, Tg.Me())); });
                http.On("getUpdates", 200, Tg.Ok(tg.Update(2, Creator, c.Code)));
                outcome = await ChannelEnrollment.BindTelegramAsync("rooms-telegram", c, cursor, secrets, ReservedLanes.None, http, clock: clock);
                check(outcome.Reason == "credential-changed" && http.Count("getUpdates") == 0 && !File.Exists(cursor),
                    $"{lane}: a Telegram credential {title} during getMe sends no poll");
            }
            foreach (var (change, title) in new (Action, string)[] { (() => secrets.Delete(waName), "deleted"), (() => secrets.Put(waName, WaOther), "rotated") })
            {
                secrets.Put(waName, WaKey);
                var c = ChannelEnrollment.Challenge(clock);
                http.Clear();
                http.On("updates", _ =>
                {
                    change();
                    return Task.FromResult(FakeHttp.Response(200, Wa.Ok(5, Agent, wa.Message("user:" + WaCreator, c.Code, "wamid.P1"))));
                });
                http.On("statuses", 200, "{\"success\":true}");
                string cursor = Path.Combine(dir, "wa-poll-" + title + ".cursor");
                var outcome = await ChannelEnrollment.BindWhatsAppAsync("rooms-whatsapp", c, cursor, secrets, ReservedLanes.None, http, clock: clock);
                check(outcome is { Status: EnrollmentStatus.Refused, Reason: "credential-changed", Record: null } && http.Count("statuses") == 0 && !File.Exists(cursor),
                    $"{lane}: a WhatsApp key {title} during the poll sends no receipt and seeds no cursor");
                secrets.Put(waName, WaKey);
                c = ChannelEnrollment.Challenge(clock);
                http.Clear();
                http.On("updates", _ => { change(); return Task.FromResult(FakeHttp.Response(204, "")); });
                http.On("updates", 200, Wa.Ok(5, Agent, wa.Message("user:" + WaCreator, c.Code, "wamid.P3")));
                outcome = await ChannelEnrollment.BindWhatsAppAsync("rooms-whatsapp", c, Path.Combine(dir, "wa-empty-" + title + ".cursor"), secrets, ReservedLanes.None,
                    http, clock: clock);
                check(outcome.Reason == "credential-changed" && http.Count("updates") == 1, $"{lane}: a WhatsApp key {title} during an empty poll sends no further poll");
                secrets.Put(waName, WaKey);
                c = ChannelEnrollment.Challenge(clock);
                http.Clear();
                http.On("updates", 200, Wa.Ok(5, Agent, wa.Message("user:" + WaCreator, c.Code, "wamid.P2")));
                http.On("statuses", _ => { change(); return Task.FromResult(FakeHttp.Response(200, "{\"success\":true}")); });
                cursor = Path.Combine(dir, "wa-receipt-" + title + ".cursor");
                outcome = await ChannelEnrollment.BindWhatsAppAsync("rooms-whatsapp", c, cursor, secrets, ReservedLanes.None, http, clock: clock);
                check(outcome is { Status: EnrollmentStatus.Refused, Reason: "credential-changed", Record: null } && !File.Exists(cursor) &&
                      ChannelEnrollment.Challenge(clock) is not null, $"{lane}: a WhatsApp key {title} during receipt confirmation binds nothing and seeds no cursor");
            }
        }
        finally { Directory.Delete(dir, true); }
    }
}
