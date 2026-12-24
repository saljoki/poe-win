using System.Net;
using System.Text.Json;
using Poe.Collaboration.Channels;

// Internal review 6258798381: checks that kill each surviving security mutant and cover the non-blocking findings.
internal static partial class TransportChecks
{
    // The same complete element twice: only the count can make it malformed.
    static string Twice(string json, string array)
    {
        var root = System.Text.Json.Nodes.JsonNode.Parse(json)!;
        var target = array == "entry" ? root["entry"]!.AsArray() : root["entry"]![0]!["changes"]!.AsArray();
        target.Add(target[0]!.DeepClone());
        return root.ToJsonString();
    }

    static async Task Review(Action<bool, string> check)
    {
        const string lane = "Review";
        string dir = Directory.CreateTempSubdirectory("poe-c22-review-").FullName;
        try
        {
            // ---- HTTP handler and fixed exception text
            using (var direct = ChannelHttp.CreateHandler(null))
                check(direct.SslOptions.RemoteCertificateValidationCallback is null && direct.SslOptions.CertificateChainPolicy is null &&
                      direct.ActivityHeadersPropagator is null, lane + ": default certificate validation and no trace header propagator");
            using (var proxied = ChannelHttp.CreateHandler(new Uri("http://proxy.invalid:3128")))
                check(proxied.Proxy is WebProxy { BypassProxyOnLocal: false }, lane + ": the explicit proxy is never bypassed for local names");
            bool socks = false;
            try { ChannelHttp.CreateHandler(new Uri("socks5://proxy.invalid:1080")).Dispose(); } catch (ArgumentException) { socks = true; }
            check(socks, lane + ": a SOCKS proxy is refused");
            check(Enum.GetValues<TransportFault>().All(f => new ChannelTransportException(f) is { InnerException: null } e &&
                      System.Text.RegularExpressions.Regex.IsMatch(e.Message, @"\AChannel transport: [a-z-]+\z")),
                lane + ": every transport fault has a fixed one-code message and no inner exception");

            // ---- Secrets
            var secret = new ChannelSecret(TgToken);
            var field = typeof(ChannelSecret).GetField("value", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var chars = (char[])field.GetValue(secret)!;
            secret.Dispose();
            check(chars.All(c => c == '\0'), lane + ": a disposed credential is zeroed in memory");

            var clock = new ManualClock();
            var http = new FakeHttp();
            var secrets = new MemorySecrets();
            var tg = new Tg(clock);
            var wa = new Wa(clock);
            var tgOptions = new TelegramRoomsOptions("rooms-telegram", Bot, Creator, Path.Combine(dir, "tg.cursor"));
            secrets.Put(tgOptions.Secret, TgToken);
            var t = new TelegramRoomsTransport(tgOptions, secrets, http, clock, (_, _) => Task.CompletedTask);
            secrets.FailWith = new InvalidOperationException("synthetic store bug");
            check(await Fault(() => t.ReceiveAsync(default)) == TransportFault.CredentialUnavailable && http.Requests.Count == 0,
                lane + ": any secret store exception fails closed with a fixed code");
            secrets.FailWith = null;

            // ---- Telegram eligibility: forum and channel direct-messages chats, every provenance field, a non-object sender
            string[] indirect = ["forward_origin", "forward_from", "forward_from_chat", "forward_from_message_id", "forward_signature", "forward_sender_name",
                "forward_date", "is_automatic_forward", "sender_chat", "via_bot", "business_connection_id", "sender_business_bot", "guest_query_id",
                "receiver_user", "ephemeral_message_id", "direct_messages_topic", "message_thread_id", "is_topic_message", "external_reply", "story",
                "sender_boost_count"];
            http.On("getMe", 200, Tg.Me());
            long id = 1000;
            foreach (var group in indirect.Chunk(8))
            {
                http.On("getUpdates", 200, Tg.Ok([.. group.Select(name => tg.Update(id++, Creator, "/room select work", extra: ",\"" + name + "\":1"))]));
                var got = await t.ReceiveAsync(default);
                check(got.Count == 0, lane + ": Telegram provenance fields " + string.Join(", ", group) + " each make a message ineligible");
            }
            http.On("getUpdates", 200, Tg.Ok(
                tg.Update(id++, Creator, "/room select work", extra: "").Replace("\"type\":\"private\"", "\"type\":\"private\",\"is_forum\":true"),
                tg.Update(id++, Creator, "/room select work", extra: "").Replace("\"type\":\"private\"", "\"type\":\"private\",\"is_direct_messages\":true"),
                "{\"update_id\":" + id++ + ",\"message\":{\"message_id\":5,\"from\":5,\"chat\":{\"id\":5,\"type\":\"private\"},\"date\":" + clock.Now + ",\"text\":\"/room x\"}}",
                tg.Update(id++, Creator, "/room select work")));
            var mixed = await t.ReceiveAsync(default);
            check(mixed.Count == 1 && t.Health.LastFault == TransportFault.None,
                lane + ": forum and channel direct-messages chats and a non-object sender are skipped without a raw exception");

            // ---- Telegram sends: a 5xx with a retry hint is not repeated; flood-control body that is not an object; budget on retry
            clock.Now += 61;
            http.Clear();
            http.On("sendMessage", 500, Tg.Error(500, retry: 1)).On("sendMessage", 200, Tg.Sent());
            check(await Fault(() => t.SendAsync("123456789", "x", default)) == TransportFault.UncertainDelivery && http.Count("sendMessage") == 1,
                lane + ": a 5xx carrying retry_after is uncertain and never repeated");
            http.Clear();
            http.On("sendMessage", 503, Tg.Error(503, retry: 1)).On("sendMessage", 200, Tg.Sent());
            check(await Fault(() => t.SendAsync("123456789", "x", default)) == TransportFault.UncertainDelivery && http.Count("sendMessage") == 1,
                lane + ": a 503 carrying retry_after is uncertain and never repeated");
            http.Clear();
            http.On("sendMessage", 429, "[]");
            check(await Fault(() => t.SendAsync("123456789", "x", default)) == TransportFault.RateLimited, lane + ": a 429 body that is not an object maps to a fixed code");
            clock.Now += 61;
            http.Clear();
            for (int i = 0; i < TelegramRoomsTransport.SendsPerMinute - 1; i++) http.On("sendMessage", 200, Tg.Sent());
            for (int i = 0; i < TelegramRoomsTransport.SendsPerMinute - 1; i++) await t.SendAsync("123456789", "n" + i, default);
            http.On("sendMessage", 429, Tg.Error(429, retry: 1)).On("sendMessage", 200, Tg.Sent());
            check(await Fault(() => t.SendAsync("123456789", "last", default)) == TransportFault.RateLimited &&
                  http.Count("sendMessage") == TelegramRoomsTransport.SendsPerMinute, lane + ": the inline retry needs a send-budget slot");
            clock.Now += 61;

            // ---- Cooldowns are never shortened by a later, shorter instruction
            http.Clear();
            var held = new TaskCompletionSource<HttpResponseMessage>();
            http.On("getUpdates", _ => held.Task);
            var poll = t.ReceiveAsync(default);
            http.On("sendMessage", 429, Tg.Error(429, retry: 30));
            await Fault(() => t.SendAsync("123456789", "x", default));
            held.SetResult(FakeHttp.Response(429, Tg.Error(429, retry: 2)));
            await Fault(() => poll);
            check(t.Health.CooldownUntilUtc == DateTimeOffset.FromUnixTimeSeconds(clock.Now + 30), lane + ": a shorter cooldown never replaces a longer one");
            clock.Now += 31;

            // ---- Revocation while a poll is in flight: nothing from it is delivered or confirmed
            http.Clear();
            var inflight = new TaskCompletionSource<HttpResponseMessage>();
            http.On("getUpdates", _ => inflight.Task);
            long? before = t.Offset;
            var pending = t.ReceiveAsync(default);
            secrets.Delete(tgOptions.Secret);
            inflight.SetResult(FakeHttp.Response(200, Tg.Ok(tg.Update(id++, Creator, "/room status"))));
            check(await Fault(() => pending) == TransportFault.CredentialUnavailable, lane + ": an event fetched while the credential was revoked is dropped");
            secrets.Put(tgOptions.Secret, TgToken);
            http.On("getUpdates", 200, Tg.Ok());
            await t.ReceiveAsync(default);
            check(t.Offset == before, lane + ": and its position is never confirmed");

            // ---- Rotation while a poll is in flight: the batch belongs to the old credential and is dropped
            http.Clear();
            var rotating = new TaskCompletionSource<HttpResponseMessage>();
            http.On("getUpdates", _ => rotating.Task);
            long? beforeRotation = t.Offset;
            var rotated = t.ReceiveAsync(default);
            secrets.Put(tgOptions.Secret, TgOther);
            rotating.SetResult(FakeHttp.Response(200, Tg.Ok(tg.Update(id++, Creator, "/room status"))));
            check(await Fault(() => rotated) == TransportFault.CredentialUnavailable, lane + ": an event fetched while the credential was rotated is dropped");
            secrets.Put(tgOptions.Secret, TgToken);
            http.On("getUpdates", 200, Tg.Ok());
            await t.ReceiveAsync(default);
            check(t.Offset == beforeRotation, lane + ": and its position is never confirmed");

            // ---- 404 retires the Telegram token
            http.Clear();
            http.On("getUpdates", 404, Tg.Error(404));
            check(await Fault(() => t.ReceiveAsync(default)) == TransportFault.CredentialRejected &&
                  await Fault(() => t.ReceiveAsync(default)) == TransportFault.CredentialRejected && http.Requests.Count == 1,
                lane + ": a 404 (malformed or deleted token) retires the token");
            t.Dispose();

            // ---- WhatsApp response shape, 409 cooldown, 401 without a code, non-object context, batch bound
            var waOptions = new WhatsAppRoomsOptions("rooms-whatsapp", Agent, WaCreator, Path.Combine(dir, "wa.cursor"));
            secrets.Put(waOptions.Secret, WaKey);
            var w = new WhatsAppRoomsTransport(waOptions, secrets, http, clock);
            string ok = Wa.Ok(10, Agent);
            foreach (var (body, title) in new[] {
                         (Twice(ok, "entry"), "two complete entries"),
                         (Twice(ok, "changes"), "two complete changes"),
                         (ok.Replace("\"changes\":[{\"field\":\"messages\",\"value\":{", "\"changes\":[5],\"x\":[{\"value\":{"), "a change that is not an object"),
                         (ok.Replace("\"messaging_product\":\"whatsapp\"", "\"messaging_product\":\"other\""), "another messaging product"),
                         (Wa.Ok(10, Agent, [.. Enumerable.Range(0, ChannelWorker.MaxBatch + 1).Select(i => wa.Message("user:" + WaCreator, "x", "wamid.B" + i))]), "more messages than the worker accepts") })
            {
                clock.Now += 61;
                http.On("updates", 200, body);
                check(await Fault(() => w.ReceiveAsync(default)) == TransportFault.Malformed, $"{lane}: WhatsApp {title} is malformed");
            }
            clock.Now += 61;
            http.Clear();
            http.On("updates", 409, Wa.Error(1752041));
            check(await Fault(() => w.ReceiveAsync(default)) == TransportFault.PollConflict &&
                  await Fault(() => w.ReceiveAsync(default)) == TransportFault.PollConflict && http.Requests.Count == 1,
                lane + ": a WhatsApp 409 cools down without further requests");
            clock.Now += 61;
            http.On("updates", 200, Wa.Ok(12, Agent, wa.Message("user:" + WaCreator, "/room select work", "wamid.C1", extra: ",\"context\":5"),
                wa.Message("user:" + WaCreator, "/room select work", "wamid.C2")));
            var ctx = await w.ReceiveAsync(default);
            check(ctx.Count == 1 && w.Health.Skipped == 1, lane + ": a non-object context makes a WhatsApp message ineligible");
            http.Clear();
            http.On("updates", 401, "");
            check(await Fault(() => w.ReceiveAsync(default)) == TransportFault.CredentialRejected &&
                  await Fault(() => w.ReceiveAsync(default)) == TransportFault.CredentialRejected && http.Requests.Count == 1,
                lane + ": a WhatsApp 401 without an error code retires the key");
            w.Dispose();

            // ---- Enrollment: reserved lanes at bind time, code window, provider confirmation, agent stability, entropy
            var codes = Enumerable.Range(0, 300).Select(_ => ChannelEnrollment.Challenge(clock).Code.Replace("ROOMS-", "").Replace("-", "")).ToList();
            check(Enumerable.Range(0, 10).All(i => codes.Select(c => c[i]).Distinct().Count() >= 15), lane + ": every code position is random");
            var none = ReservedLanes.None;
            async Task<EnrollmentOutcome> BindTg(ReservedLanes r, params string[] updates)
            {
                http.Clear();
                var c = ChannelEnrollment.Challenge(clock);
                http.On("getMe", 200, Tg.Me()).On("getUpdates", 200, Tg.Ok([.. updates.Select(u => u.Replace("CODE", c.Code))]));
                return await ChannelEnrollment.BindTelegramAsync("rooms-telegram", c, Path.Combine(dir, Guid.NewGuid() + ".cursor"), secrets, r, http, clock: clock);
            }
            var tokenDigest = new ChannelSecret(TgToken).Digest();
            check((await BindTg(new([tokenDigest], []), tg.Update(1, Creator, "CODE"))).Reason == "reserved-lane", lane + ": binding refuses a reserved credential digest");
            check((await BindTg(new([], ["4242424242"]), tg.Update(1, Creator, "CODE"))).Reason == "reserved-lane", lane + ": binding refuses a reserved bot");
            check((await BindTg(new([], [ChannelHttp.Invariant(Creator)]), tg.Update(1, Creator, "CODE"))).Reason == "creator-invalid",
                lane + ": binding refuses a reserved account as the creator");
            check((await BindTg(none, tg.Update(1, Creator, "CODE", date: clock.Now + 3600))).Status != EnrollmentStatus.Bound,
                lane + ": a Telegram code dated after the challenge expires binds nothing");
            http.Clear();
            var c2 = ChannelEnrollment.Challenge(clock);
            http.On("getMe", 200, Tg.Me(isBot: false));
            check((await ChannelEnrollment.BindTelegramAsync("rooms-telegram", c2, Path.Combine(dir, "nb.cursor"), secrets, none, http, clock: clock)).Reason ==
                  "identity-mismatch", lane + ": binding requires getMe to report a bot");

            async Task<EnrollmentOutcome> BindWa(ReservedLanes r, Func<string, string[]> responses, params (int, string)[] receipts)
            {
                http.Clear();
                var c = ChannelEnrollment.Challenge(clock);
                foreach (var body in responses(c.Code)) http.On("updates", 200, body);
                foreach (var (status, body) in receipts) http.On("statuses", status, body);
                return await ChannelEnrollment.BindWhatsAppAsync("rooms-whatsapp", c, Path.Combine(dir, Guid.NewGuid() + ".cursor"), secrets, r, http, clock: clock);
            }
            string Code(string code, long? at = null) => Wa.Ok(5, Agent, wa.Message("user:" + WaCreator, code, "wamid.E" + Guid.NewGuid().ToString("N")[..8], at: at));
            check((await BindWa(new([new ChannelSecret(WaKey).Digest()], []), c => [Code(c)], (200, "{\"success\":true}"))).Reason == "reserved-lane",
                lane + ": WhatsApp binding refuses a reserved key digest");
            check((await BindWa(none, c => [Code(c, clock.Now - 3600)], (200, "{\"success\":true}"))).Status != EnrollmentStatus.Bound,
                lane + ": a WhatsApp code sent before the challenge binds nothing");
            check((await BindWa(none, c => [Code(c, clock.Now + 3600)], (200, "{\"success\":true}"))).Status != EnrollmentStatus.Bound,
                lane + ": a WhatsApp code dated after expiry binds nothing");
            check((await BindWa(none, c => [Code(c)], (200, "{\"success\":false}"))).Status != EnrollmentStatus.Bound,
                lane + ": a read receipt without success:true does not confirm the creator");
            check((await BindWa(none, c => [Code(c)], (400, Wa.Error(131009)))).Status != EnrollmentStatus.Bound,
                lane + ": a refused read receipt does not confirm the creator");
            check((await BindWa(none, c => [Wa.Ok(3, Agent, wa.Message("user:" + WaCreator, "hello", "wamid.F1")), Wa.Ok(5, "888000111", wa.Message("user:" + WaCreator, c, "wamid.F2"))],
                      (200, "{\"success\":true}"))).Reason == "identity-mismatch", lane + ": an agent that changes during binding is refused");
            check((await BindWa(none, c => [Wa.Ok(5, Agent).Replace("\"changes\":[{\"field\":\"messages\"", "\"changes\":[5,{\"field\":\"messages\"")])).Reason ==
                  "provider-unavailable", lane + ": an unexpected binding response shape maps to a fixed code");
            http.Clear();
            http.On("updates", 400, "[]");
            check((await ChannelEnrollment.BindWhatsAppAsync("rooms-whatsapp", ChannelEnrollment.Challenge(clock), Path.Combine(dir, "z.cursor"), secrets, none, http,
                      clock: clock)).Status == EnrollmentStatus.Unavailable, lane + ": a 400 body that is not an object maps to a fixed code");
            http.Clear();
            var once = ChannelEnrollment.Challenge(clock);
            http.On("updates", 200, Code(once.Code)).On("statuses", 200, "{\"success\":true}");
            check((await ChannelEnrollment.BindWhatsAppAsync("rooms-whatsapp", once, Path.Combine(dir, "once1.cursor"), secrets, none, http, clock: clock)).Status ==
                  EnrollmentStatus.Bound, lane + ": the confirmed creator binds");
            http.Clear();
            http.On("updates", 200, Code(once.Code)).On("statuses", 200, "{\"success\":true}");
            var reused = await ChannelEnrollment.BindWhatsAppAsync("rooms-whatsapp", once, Path.Combine(dir, "once2.cursor"), secrets, none, http, clock: clock);
            check(reused.Reason == "challenge-used", lane + ": a spent WhatsApp code binds nothing again");
            check(http.Requests.Count == 0 && !File.Exists(Path.Combine(dir, "once2.cursor")), lane + ": and is refused before any request or cursor");

            // ---- Revocation never deletes through a link
            if (!OperatingSystem.IsWindows())
            {
                string target = Path.Combine(dir, "target.cursor"), link = Path.Combine(dir, "link.cursor");
                File.WriteAllBytes(target, new byte[128]);
                File.CreateSymbolicLink(link, target);
                var revoked = ChannelEnrollment.Revoke(new ChannelSecretName(ChatChannel.Telegram, "rooms-telegram"), secrets, link);
                check(revoked.Reason == "cursor-failed" && File.Exists(target), lane + ": revocation refuses a linked cursor and deletes nothing through it");
                string linked = Path.Combine(dir, "linked");
                Directory.CreateSymbolicLink(linked, dir);
                check(ChannelEnrollment.Revoke(new ChannelSecretName(ChatChannel.Telegram, "rooms-telegram"), secrets, Path.Combine(linked, "missing", "a.cursor")).Reason == "cursor-failed",
                    lane + ": revocation refuses a missing folder under a linked one");
            }
            foreach (string path in new[] { "", "relative.cursor" })
                check(ChannelEnrollment.Revoke(new ChannelSecretName(ChatChannel.Telegram, "rooms-telegram"), secrets, path).Reason == "cursor-failed",
                    lane + ": revocation reports a path it cannot use");
            if (OperatingSystem.IsWindows())
            {
                // The removal itself, as if the folder had changed after the first checks.
                string state = Path.Combine(dir, "state"), copy = Path.Combine(dir, "copy"), inside = Path.Combine(state, "telegram.cursor"), outside = Path.Combine(copy, "telegram.cursor");
                foreach (string file in new[] { inside, outside }) { Directory.CreateDirectory(Path.GetDirectoryName(file)!); File.WriteAllBytes(file, new byte[128]); }
                static bool Refused(Action action) { try { action(); return false; } catch (IOException) { return true; } }
                using (var folder = TransportCursor.OpenFolder(state))
                {
                    check(Refused(() => Directory.Move(state, state + "-moved")) && Directory.Exists(state), lane + ": the state folder cannot be replaced during the removal");
                    using (var file = TransportCursor.OpenFile(outside))
                        check(Refused(() => TransportCursor.Remove(folder, file, "telegram.cursor")), lane + ": a cursor opened in another folder is refused");
                    using (var file = TransportCursor.OpenFile(inside))
                        TransportCursor.Remove(folder, file, "telegram.cursor");
                }
                check(File.Exists(outside) && !File.Exists(inside), lane + ": only the cursor in the held folder is removed");
                using (new FileStream(outside, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                    check(Refused(() => TransportCursor.Delete(outside)), lane + ": a cursor that a transport still holds is not removed");
                File.SetAttributes(outside, FileAttributes.ReadOnly);
                check(TransportCursor.Delete(outside) && !File.Exists(outside), lane + ": a read-only cursor is removed");
                // Opening, as if the folder had become a link after the first checks. A junction needs no privilege.
                string junction = Path.Combine(dir, "junction");
                using (var made = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", ["/d", "/c", "mklink", "/J", junction, state]) { UseShellExecute = false, RedirectStandardOutput = true })!)
                { made.StandardOutput.ReadToEnd(); made.WaitForExit(); }
                File.WriteAllBytes(inside, []);
                check(Directory.Exists(junction) && Refused(() => TransportCursor.OpenHeld(Path.Combine(junction, "telegram.cursor")).Dispose()) && new FileInfo(inside).Length == 0,
                    lane + ": a cursor reached through a linked folder is not opened or changed");
                using (TransportCursor.OpenHeld(inside))
                    check(Refused(() => TransportCursor.OpenHeld(inside).Dispose()), lane + ": a cursor opened by its handle is held by one transport");
                Directory.Delete(junction);
            }
        }
        finally { Directory.Delete(dir, true); }
    }
}
