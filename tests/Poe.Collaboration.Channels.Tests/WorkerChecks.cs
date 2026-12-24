using System.Collections.Immutable;
using Microsoft.Data.Sqlite;
using Poe.Collaboration.Channels;
using Poe.Contracts;
using Poe.Contracts.V2;

// C22 offline acceptance: fake Telegram and WhatsApp transports drive the mounted C12 bridge through ChannelWorker and
// ChannelHost. No account, credential, phone number, network, provider or model is involved.
internal static class WorkerChecks
{
    internal const string HostSecret = "SYNTHETIC-HOST-SECRET";
    static readonly Guid Room1 = ServiceDouble.First, Room2 = ServiceDouble.Second;
    static readonly RoomPermission[] Every = Enum.GetValues<RoomPermission>();

    internal sealed class Policy(ManualClock clock, string destinationId)
    {
        public bool Enabled = true, Consent = true, ThrowAccess, ThrowScreen, BumpOnAccess, BumpEgress, ThrowEnabled;
        public string? ScreenExtra;
        public readonly Dictionary<Guid, ChannelGrant> Access = [];
        public readonly Dictionary<Guid, List<Grant>> Egress = [];
        public readonly Dictionary<Guid, Guid> Approved = [];
        public Action? AfterApproval;
        readonly Dictionary<Guid, Guid> ids = [];

        // A new single-use approval of this message.
        public Guid Approve(Message message) => Approved[message.MessageId] = Guid.NewGuid();

        public ChannelGrant Allow(Guid room, long revision = 1, RoomPermission[]? operations = null, long ttl = 3600, string? destination = null,
            Guid? grantId = null, Guid? recordRoom = null)
        {
            if (!ids.TryGetValue(room, out var id)) ids[room] = id = Guid.NewGuid();
            var grant = new ChannelGrant(grantId ?? id, destination ?? destinationId, recordRoom ?? room, [.. operations ?? Every], revision,
                DateTimeOffset.FromUnixTimeSeconds(clock.Now + ttl));
            Access[room] = grant;
            return grant;
        }

        public Grant EgressGrant(Guid room, long ttl = 3600, Guid? agent = null, string? destination = null, string capability = Capabilities.NetworkEgress) =>
            new(Guid.NewGuid(), new GrantScope(room, null, agent), [capability],
                [new ResourceScope(ResourceKind.Destination, destination ?? destinationId, ResourceEffect.Export)], "policy-1", 1,
                DateTimeOffset.FromUnixTimeSeconds(clock.Now + ttl));

        public ChannelPolicy Build(bool consent = true) => new(() => ThrowEnabled ? throw new IOException("synthetic enrollment store outage") : Enabled,
            (destination, room) =>
            {
                if (ThrowAccess) throw new IOException("synthetic policy store outage");
                if (!Access.TryGetValue(room, out var grant)) return null;
                if (BumpOnAccess) Access[room] = grant with { Revision = grant.Revision + 1 };
                return grant;
            },
            room =>
            {
                if (!Egress.TryGetValue(room, out var list)) return [];
                if (BumpEgress) Egress[room] = [.. list.Select(g => g with { Revision = g.Revision + 1 })];
                return list;
            },
            text => ThrowScreen ? throw new InvalidOperationException("synthetic screen fault") :
                text.Contains(HostSecret, StringComparison.Ordinal) || ScreenExtra != null && text.Contains(ScreenExtra, StringComparison.Ordinal),
            consent ? (_, _, message) =>
            {
                Guid? approval = Consent && Approved.TryGetValue(message.MessageId, out var id) ? id : null;
                AfterApproval?.Invoke();
                return approval;
            } : null);
    }

    internal static async Task RunAll(Action<bool, string> check)
    {
        foreach (var kind in Enum.GetValues<ChatChannel>()) await Worker(kind, check);
        foreach (var kind in Enum.GetValues<ChatChannel>()) await SingleUse(kind, check);
        await Host(check);
        await HostEnumerators(check);
        Regression(check);
        await ConnectorChecks.Run(check);
    }

    static async Task Worker(ChatChannel kind, Action<bool, string> check)
    {
        string lane = kind + "/C22";
        string root = Directory.CreateTempSubdirectory("poe-c22-").FullName;
        try
        {
            var clock = new ManualClock();
            string account = "rooms-" + kind.ToString().ToLowerInvariant();
            var frames = new Frames(kind, clock, account);
            var dest = frames.Destination;
            string destId = ChannelWorker.DestinationId(dest);
            var actor = new Caller(Guid.NewGuid());
            var service = new ServiceDouble();
            var policy = new Policy(clock, destId);
            var transport = new FakeTransport(kind, account);
            string Dir(string name) => Directory.CreateDirectory(Path.Combine(root, name)).FullName;
            string receipts = Dir("receipts"), state = Dir("state"), db = Path.Combine(state, "channel.db");
            var aliases = new Dictionary<string, Guid> { ["work"] = Room1, ["other"] = Room2 };
            ChannelWorker Open(string? receiptDir = null, bool ack = false, bool consent = true) =>
                new(new(dest, actor, receiptDir ?? receipts, db, aliases, ack), transport, service, policy.Build(consent), clock, TimeSpan.FromMilliseconds(20));
            async Task Expect(ChannelWorker worker, byte[] bytes, ChannelResult want, string title, bool verified = true)
            {
                var got = await worker.HandleAsync(new(bytes, verified));
                check(got == want, $"{lane}: {title} (expected {want}, got {got})");
            }
            string Cmd(Guid room, string action) => $"/room {room:D} {action}";
            byte[] Ev(string text) => frames.Make(text).Bytes;
            string Status(Guid room) => $"Room {room:D}: Running (version {service.Rooms[room].Version}).";

            var reply = frames.Make(Cmd(Room1, "reply synthetic phone reply"));
            var worker = Open();
            try
            {
                // Feature and enrollment default off; ordinary chat and alerts stay with their existing lanes.
                policy.Enabled = false;
                await Expect(worker, Ev(Cmd(Room1, "select")), ChannelResult.Denied, "disabled enrollment refuses before any claim");
                policy.Enabled = true;
                await Expect(worker, Ev("hello Claude, how is the build?"), ChannelResult.Ignored, "ordinary Claude chat is never consumed");
                await Expect(worker, Ev("Poe alert: overnight build failed"), ChannelResult.Ignored, "alert-shaped text is never consumed");
                check(service.Reads == 0 && transport.Sent.Count == 0 && worker.Store.ReadAudit().Select(a => a.Code).SequenceEqual(["worker.opened"]),
                    lane + ": chat, alerts and disabled enrollment leave no claim, read, send or audit");

                // Verified creator only. An unverified or foreign copy cannot burn the real event's key.
                policy.Allow(Room1); policy.Allow(Room2);
                policy.ThrowEnabled = true;
                await Expect(worker, Ev(Cmd(Room1, "select")), ChannelResult.Denied, "enrollment store fault fails closed");
                policy.ThrowEnabled = false;
                check(service.Reads == 0, lane + ": a failed enrollment check never reads the room");
                var select = frames.Make(Cmd(Room1, "select"));
                await Expect(worker, select.Bytes, ChannelResult.Denied, "unverified event refused", verified: false);
                await Expect(worker, frames.Make(Cmd(Room1, "select"), sender: "321").Bytes, ChannelResult.Denied, "unknown sender refused");
                await Expect(worker, "{"u8.ToArray(), ChannelResult.Ignored, "malformed event refused");
                check(await worker.HandleAsync(null!) == ChannelResult.Denied, lane + ": missing event refused");
                await Expect(worker, frames.Make(Cmd(Room1, "select"), id: 7100, sender: "321").Bytes, ChannelResult.Denied, "foreign sender reusing a provider ID refused");
                await Expect(worker, new byte[32769], ChannelResult.Ignored, "oversized event refused");
                check(service.Reads == 0, lane + ": refused events never reach the room service");
                await Expect(worker, select.Bytes, ChannelResult.Selected, "verified creator selects a granted room after an unverified copy");
                await Expect(worker, select.Bytes, ChannelResult.Duplicate, "replayed selection refused");
                await Expect(worker, frames.Make(Cmd(Room1, "select"), id: 7100).Bytes, ChannelResult.Selected, "foreign sender cannot burn the creator's provider ID");
                check(worker.Store.ReadAudit().Any(a => a.Code == "inbound.duplicate"), lane + ": replay recorded in the append-only audit");

                // Reply through the canonical service, with durable ingress attribution.
                await Expect(worker, reply.Bytes, ChannelResult.Posted, "reply posts to the selected room");
                var post = service.Posts.Single();
                check(post.Room == Room1 && post.Actor == actor && post.Post.Content == "synthetic phone reply", lane + ": reply uses the enrolled operator and selected room");
                check(worker.Store.FindIngress(post.Post.IdempotencyKey) is { ConfirmedVersion: 5 } ingress &&
                    ingress.Ingress == new IngressAudit(kind, actor.ActorId, Room1, post.Post.IdempotencyKey),
                    lane + ": protected store holds the write-ahead ingress confirmed at the committed version");
                await Expect(worker, reply.Bytes, ChannelResult.Duplicate, "replayed reply refused");
                await Expect(worker, Ev(Cmd(Room2, "reply wrong room")), ChannelResult.Denied, "wrong room refused");
                check(service.Posts.Count == 1, lane + ": replay and wrong room never post");

                // Review B1: a disabled enrollment clears the selection; re-enabling needs a fresh selection.
                policy.Enabled = false;
                await Expect(worker, Ev(Cmd(Room1, "reply while disabled")), ChannelResult.Denied, "reply while the enrollment is disabled refused");
                policy.Enabled = true;
                await Expect(worker, Ev(Cmd(Room1, "reply after re-enable")), ChannelResult.Denied, "re-enabled enrollment refuses a reply until reselected");
                check(service.Posts.Count == 1, lane + ": nothing posts across a disable and re-enable");
                await Expect(worker, Ev(Cmd(Room1, "select")), ChannelResult.Selected, "fresh selection after re-enable");
                await Expect(worker, Ev(Cmd(Room1, "status")), ChannelResult.Denied, "status after reselection still needs egress");

                // No remote start, tool invocation, export or credential forwarding.
                foreach (var verb in new[] { "start", "resume", "cancel", "tool fixture_read docs/plan.md", "export 4", "publish", "approve", "run whoami" })
                    await Expect(worker, Ev(Cmd(Room1, verb)), ChannelResult.Denied, "remote '" + verb.Split(' ')[0] + "' has no route");
                await Expect(worker, Ev("/room list"), ChannelResult.Denied, "room inventory has no route");
                foreach (var (name, secret) in new[] { ("bot token", "123456789:AAHsyntheticsyntheticsyntheticsynth0"), ("host screen", HostSecret),
                    ("bearer", "Bearer abcdefghijklmnopqrstuvwxyz0123"), ("private key", "-----BEGIN PRIVATE KEY-----") })
                    await Expect(worker, Ev(Cmd(Room1, "reply here it is " + secret)), ChannelResult.Denied, "credential-like reply refused: " + name);
                check(service.Posts.Count == 1 && worker.Store.ReadAudit().Count(a => a.Code == "inbound.secret-refused") == 4,
                    lane + ": credential-like text never enters the room and is audited without content");

                // Status leaves only under a live room-wide C26 egress grant for this exact destination.
                await Expect(worker, Ev(Cmd(Room1, "status")), ChannelResult.Denied, "status without an egress grant refused");
                foreach (var (name, grant) in new[] {
                    ("other destination", policy.EgressGrant(Room1, destination: "chan-0000000000000000000000000000000000000000")),
                    ("agent-scoped", policy.EgressGrant(Room1, agent: Guid.NewGuid())),
                    ("expired", policy.EgressGrant(Room1, ttl: 0)),
                    ("other room", policy.EgressGrant(Room2)),
                    ("missing network.egress", policy.EgressGrant(Room1, capability: Capabilities.ArtifactsExport)) })
                {
                    policy.Egress[Room1] = [grant];
                    await Expect(worker, Ev(Cmd(Room1, "status")), ChannelResult.Denied, "egress grant refused: " + name);
                }
                check(transport.Sent.Count == 0, lane + ": nothing leaves without an exact egress grant");
                policy.Egress[Room1] = [policy.EgressGrant(Room1)];
                var status = frames.Make(Cmd(Room1, "status"));
                await Expect(worker, status.Bytes, ChannelResult.Delivered, "status leaves under an exact egress grant");
                check(transport.Sent.Single() == (frames.Creator, Status(Room1)), lane + ": status goes only to the enrolled creator");
                check(worker.Store.FindDelivery(status.Key) == DeliveryState.Sent, lane + ": delivery receipt records the single attempt");
                // Review S1: a null grant entry is skipped cleanly; it neither hides a valid grant nor throws.
                policy.Egress[Room1] = [null!, policy.EgressGrant(Room1)];
                await Expect(worker, Ev(Cmd(Room1, "status")), ChannelResult.Delivered, "null egress grant entry skipped beside a valid grant");
                policy.Egress[Room1] = [null!];
                await Expect(worker, Ev(Cmd(Room1, "status")), ChannelResult.Denied, "only a null egress grant entry refused");
                policy.Egress[Room1] = [.. Enumerable.Range(0, 64).Select(_ => policy.EgressGrant(Room2)), policy.EgressGrant(Room1)];
                await Expect(worker, Ev(Cmd(Room1, "status")), ChannelResult.Denied, "egress grant list beyond its bound refused");
                policy.Egress[Room1] = [policy.EgressGrant(Room1)];
                policy.BumpEgress = true;
                await Expect(worker, Ev(Cmd(Room1, "status")), ChannelResult.Denied, "egress grant revised during a command refused");
                policy.BumpEgress = false;
                policy.ScreenExtra = "Running";
                var screened = frames.Make(Cmd(Room1, "status"));
                await Expect(worker, screened.Bytes, ChannelResult.Unavailable, "final screen withholds any outbound text the host flags");
                check(transport.Sent.Count == 2 && worker.Store.FindDelivery(screened.Key) == null &&
                    worker.Store.ReadAudit().Any(a => a.Code == "delivery.secret-withheld"), lane + ": withheld status never reaches the transport or a receipt");
                policy.ScreenExtra = null;

                // Content: consent for the exact message, then the secret screen, before it leaves.
                service.History[(Room1, 4)] = service.Row(Room1, 4, "approved synthetic text");
                await Expect(worker, Ev(Cmd(Room1, "show 4")), ChannelResult.Denied, "content without operator consent refused");
                policy.Approve(service.History[(Room1, 4)]);
                await Expect(worker, Ev(Cmd(Room1, "show 4")), ChannelResult.Delivered, "consented content delivered");
                check(transport.Sent[^1].Text == "approved synthetic text", lane + ": exact consented text sent");
                foreach (var (sequence, content) in new[] { (6L, "token ghp_" + new string('a', 30)), (7L, "note " + HostSecret),
                    (8L, "token ghs_1234567_eyJhbGciOiJSUzI1NiJ9.eyJpc3MiOiJmaXh0dXJlIn0.c2lnbmF0dXJl") })
                {
                    var row = service.Row(Room1, sequence, content); service.History[(Room1, sequence)] = row; policy.Approve(row);
                    await Expect(worker, Ev(Cmd(Room1, "show " + sequence)), ChannelResult.Denied, "consented content with a credential withheld #" + sequence);
                }
                policy.Consent = false;
                await Expect(worker, Ev(Cmd(Room1, "show 4")), ChannelResult.Denied, "withdrawn consent refuses content");
                policy.Consent = true;
                check(transport.Sent.Count == 3, lane + ": withheld content never reaches the transport");

                // Delivery outage stays local to this channel; the room keeps working.
                transport.FailSend = true;
                var failed = frames.Make(Cmd(Room1, "status"));
                await Expect(worker, failed.Bytes, ChannelResult.Unavailable, "send outage reported locally");
                check(worker.Store.FindDelivery(failed.Key) == DeliveryState.Failed, lane + ": failed attempt recorded and never retried");
                await Expect(worker, Ev(Cmd(Room1, "reply room still works")), ChannelResult.Posted, "room accepts a reply during the send outage");
                transport.FailSend = false;
                await Expect(worker, failed.Bytes, ChannelResult.Duplicate, "failed delivery is not resent on redelivery");
                transport.HangSend = new();
                var hung = frames.Make(Cmd(Room1, "status"));
                using (var stop = new CancellationTokenSource())
                {
                    var pending = worker.HandleAsync(new(hung.Bytes, true), stop.Token);
                    check(!pending.IsCompleted && worker.Store.FindDelivery(hung.Key) == DeliveryState.Claimed, lane + ": stalled send holds a claimed receipt");
                    stop.Cancel();
                    try { await pending.WaitAsync(TimeSpan.FromSeconds(5)); check(false, lane + ": caller detaches from a stalled send"); }
                    catch (OperationCanceledException) { check(true, lane + ": caller detaches from a stalled send"); }
                }
                await Expect(worker, Ev(Cmd(Room1, "status")), ChannelResult.Unavailable, "stalled send keeps the single delivery slot");
                check((await service.GetRoomAsync(actor, Room1, default)).State == RoomState.Running, lane + ": stalled channel leaves the room service available");
                transport.HangSend.SetResult(); transport.HangSend = null;
                await Expect(worker, hung.Bytes, ChannelResult.Duplicate, "late send completion is never repeated");
                check(worker.Store.FindDelivery(hung.Key) == DeliveryState.Sent, lane + ": late completion settles the claimed receipt");
                service.FailGet = true;
                await Expect(worker, Ev(Cmd(Room1, "status")), ChannelResult.Unavailable, "room service failure contained in the worker");
                service.FailGet = false;

                // Stale grants.
                policy.Allow(Room1, revision: 2);
                await Expect(worker, Ev(Cmd(Room1, "reply after revision")), ChannelResult.Denied, "revised grant makes the selection stale");
                await Expect(worker, Ev(Cmd(Room1, "select")), ChannelResult.Selected, "fresh selection under the revised grant");
                await Expect(worker, Ev(Cmd(Room1, "reply after reselect")), ChannelResult.Posted, "reply after reselection");
                policy.Allow(Room1, revision: 2, grantId: Guid.NewGuid());
                await Expect(worker, Ev(Cmd(Room1, "reply after reissue")), ChannelResult.Denied, "reissued grant makes the selection stale");
                var current = policy.Allow(Room1, revision: 3);
                await Expect(worker, Ev(Cmd(Room1, "select")), ChannelResult.Selected, "select under the current grant");
                policy.Access[Room1] = current with { ExpiresUtc = DateTimeOffset.FromUnixTimeSeconds(clock.Now) };
                await Expect(worker, Ev(Cmd(Room1, "reply expired")), ChannelResult.Denied, "expired grant refused");
                foreach (var (name, malformed) in new[] { ("empty grant id", current with { GrantId = Guid.Empty }), ("revision zero", current with { Revision = 0 }),
                    ("local-time expiry", current with { ExpiresUtc = new DateTimeOffset(DateTime.UtcNow.AddYears(30).Ticks, TimeSpan.FromHours(1)) }),
                    ("missing operations", current with { Operations = default }) })
                {
                    policy.Access[Room1] = malformed;
                    await Expect(worker, Ev(Cmd(Room1, "select")), ChannelResult.Denied, "malformed grant refused: " + name);
                }
                policy.Access[Room1] = current;
                await Expect(worker, Ev(Cmd(Room1, "select")), ChannelResult.Selected, "select again under the current grant");
                policy.Access[Room1] = current with { Operations = [RoomPermission.Select] };
                await Expect(worker, Ev(Cmd(Room1, "reply ungranted")), ChannelResult.Denied, "grant without reply refused");
                policy.Access[Room1] = current;
                policy.BumpOnAccess = true;
                await Expect(worker, Ev(Cmd(Room1, "select")), ChannelResult.Denied, "grant revised during a command refused");
                policy.BumpOnAccess = false;
                policy.Allow(Room1, revision: 9);

                // ACL drill.
                await Expect(worker, Ev(Cmd(Room1, "select")), ChannelResult.Selected, "select before the ACL drill");
                int postsBefore = service.Posts.Count;
                policy.Allow(Room2, destination: "chan-0000000000000000000000000000000000000000");
                await Expect(worker, Ev(Cmd(Room2, "select")), ChannelResult.Denied, "grant for another destination refused");
                policy.Allow(Room2, recordRoom: Room1);
                await Expect(worker, Ev(Cmd(Room2, "select")), ChannelResult.Denied, "grant record for another room refused");
                policy.Access.Remove(Room2);
                await Expect(worker, Ev(Cmd(Room2, "select")), ChannelResult.Denied, "room without a grant refused");
                policy.Allow(Room2, operations: [RoomPermission.Reply, RoomPermission.Status]);
                await Expect(worker, Ev(Cmd(Room2, "select")), ChannelResult.Denied, "grant without select refused");
                policy.Allow(Room2);
                policy.ThrowAccess = true;
                await Expect(worker, Ev(Cmd(Room2, "select")), ChannelResult.Denied, "policy store fault fails closed");
                policy.ThrowAccess = false;
                await Expect(worker, Ev(Cmd(Room2, "select")), ChannelResult.Selected, "explicit selection of the second room");
                policy.ThrowScreen = true;
                await Expect(worker, Ev(Cmd(Room2, "reply screen unavailable")), ChannelResult.Denied, "secret screen fault fails closed");
                policy.ThrowScreen = false;
                check(service.Posts.Count == postsBefore, lane + ": ACL drill never posts");
            }
            finally { worker.Dispose(); }

            // Restart: replay refusal survives both a restart and a reset C12 journal; the selection does not.
            using (var restarted = Open())
            {
                await Expect(restarted, reply.Bytes, ChannelResult.Duplicate, "replay refused after restart");
                await Expect(restarted, Ev(Cmd(Room1, "status")), ChannelResult.Denied, "restart starts with no selection");
                try { using var second = Open(); check(false, lane + ": second worker cannot open a held store"); }
                catch (SqliteException) { check(true, lane + ": second worker cannot open a held store"); }
            }
            int posts = service.Posts.Count;
            using (var reset = Open(Dir("reset-journal"), consent: false))
            {
                await Expect(reset, reply.Bytes, ChannelResult.Duplicate, "replay refused after the C12 journal is reset");
                check(service.Posts.Count == posts, lane + ": a reset journal cannot repeat a post");
                await Expect(reset, Ev(Cmd(Room1, "select")), ChannelResult.Selected, "select after reset");
                policy.Egress[Room1] = [policy.EgressGrant(Room1)];
                await Expect(reset, Ev(Cmd(Room1, "show 4")), ChannelResult.Denied, "no consent callback means no content");
            }
            using (var acked = Open(Dir("ack-journal"), ack: true))
            {
                await Expect(acked, Ev(Cmd(Room1, "select")), ChannelResult.Selected, "acknowledged selection");
                check(transport.Sent[^1] == (frames.Creator, "Room selected."), lane + ": fixed acknowledgement goes through the same delivery path");
                transport.FailSend = true;
                var lost = frames.Make(Cmd(Room1, "reply ack lost"));
                await Expect(acked, lost.Bytes, ChannelResult.Posted, "acknowledgement outage preserves the committed post");
                check(acked.Store.FindDelivery(lost.Key) == DeliveryState.Failed, lane + ": failed acknowledgement recorded");
                transport.FailSend = false;
                check(acked.Store.Durability() == ("wal", 2), lane + ": store commits durably (WAL, synchronous=FULL)");
                long faultsBefore = acked.Health.Faults;
                acked.Store.Dispose();
                check(await acked.HandleAsync(new(Ev(Cmd(Room1, "status")), true)) == ChannelResult.Unavailable && acked.Health.Faults > faultsBefore,
                    lane + ": a store fault is contained in the worker and counted");
            }

            // The store: protected, owned, append-only, content-free.
            using (var raw = new SqliteConnection($"Data Source={db};Pooling=False"))
            {
                raw.Open();
                long Scalar(string sql) { using var c = raw.CreateCommand(); c.CommandText = sql; return Convert.ToInt64(c.ExecuteScalar()); }
                check(Scalar("PRAGMA application_id") == 0x506F6543 && Scalar("PRAGMA user_version") == 1, lane + ": store carries its application id and schema");
                foreach (var (name, sql) in new[] {
                    ("audit update", "UPDATE audit SET code = 'x'"), ("audit delete", "DELETE FROM audit"),
                    ("inbound delete", "DELETE FROM inbound"), ("inbound rewrite", "UPDATE inbound SET outcome = 0"),
                    ("ingress delete", "DELETE FROM ingress"), ("ingress rewrite", "UPDATE ingress SET version = 99"),
                    ("delivery delete", "DELETE FROM deliveries"), ("delivery rewrite", "UPDATE deliveries SET state = 1") })
                {
                    try { using var c = raw.CreateCommand(); c.CommandText = sql; c.ExecuteNonQuery(); check(false, lane + ": store refuses " + name); }
                    catch (SqliteException) { check(true, lane + ": store refuses " + name); }
                }
            }
            string text = string.Concat(new[] { db, db + "-wal", db + "-journal" }.Where(File.Exists)
                .Select(f => System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(f))));
            check(!text.Contains(frames.Creator) && !text.Contains("synthetic phone reply") && !text.Contains("approved synthetic text") &&
                !text.Contains(account) && !text.Contains("wamid"), lane + ": store holds no address, account, provider ID or message text");
            if (!OperatingSystem.IsWindows())
                check((File.GetUnixFileMode(db) & (UnixFileMode.GroupRead | UnixFileMode.OtherRead | UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) == 0,
                    lane + ": store file is owner-only");
            await StoreRefusals(lane, root, check);
        }
        finally { Directory.Delete(root, true); }
    }

    // One approval sends one message, once: also after a lost answer, a crash or a restart.
    static async Task SingleUse(ChatChannel kind, Action<bool, string> check)
    {
        string lane = kind + "/approval", root = Directory.CreateTempSubdirectory("poe-c22-once-").FullName;
        try
        {
            var clock = new ManualClock();
            var frames = new Frames(kind, clock, "rooms-once");
            var service = new ServiceDouble();
            var policy = new Policy(clock, ChannelWorker.DestinationId(frames.Destination));
            var transport = new FakeTransport(kind, "rooms-once");
            string db = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "state")).FullName, "channel.db");
            string receipts = Directory.CreateDirectory(Path.Combine(root, "receipts")).FullName;
            ChannelWorker Open(bool ack = false) => new(new(frames.Destination, new Caller(Guid.NewGuid()), receipts, db, null, ack), transport, service, policy.Build(), clock);
            async Task<ChannelResult> Do(ChannelWorker worker, string action) => await worker.HandleAsync(new(frames.Make($"/room {Room1:D} {action}").Bytes, true));
            policy.Allow(Room1); policy.Egress[Room1] = [policy.EgressGrant(Room1)];
            var message = service.History[(Room1, 4)] = service.Row(Room1, 4, "approved synthetic text");
            DeliveryState? State(ChannelWorker worker, Guid approval) => worker.Store.FindDelivery(ChannelWorker.ApprovalKey(approval));

            var first = policy.Approve(message);
            using (var worker = Open())
            {
                await Do(worker, "select");
                check(State(worker, first) is null && await Do(worker, "show 4") == ChannelResult.Delivered && State(worker, first) == DeliveryState.Sent, lane + ": the approved message is sent under its approval");
                check(await Do(worker, "show 4") == ChannelResult.Denied && transport.Sent.Count == 1 &&
                    worker.Store.ReadAudit().Any(a => a.Code == "delivery.approval-used" && a.RoomId == Room1), lane + ": a used approval is refused and recorded");
                policy.Approved[message.MessageId] = Guid.Empty;
                check(await Do(worker, "show 4") == ChannelResult.Denied, lane + ": an approval without an ID is refused");

                var failed = policy.Approve(message);
                transport.FailSend = true;
                check(await Do(worker, "show 4") == ChannelResult.Unavailable && State(worker, failed) == DeliveryState.Failed, lane + ": a failed send uses the approval");
                transport.FailSend = false;
                check(await Do(worker, "show 4") == ChannelResult.Denied && transport.Sent.Count == 1, lane + ": a failed send is not repeated");

                var hung = policy.Approve(message);
                transport.HangSend = new();
                using var stop = new CancellationTokenSource();
                var pending = worker.HandleAsync(new(frames.Make($"/room {Room1:D} show 4").Bytes, true), stop.Token);
                check(!pending.IsCompleted && State(worker, hung) == DeliveryState.Claimed, lane + ": the approval is used up before the transport has the text");
                transport.HangSend.SetResult(); transport.HangSend = null;
                check(await pending == ChannelResult.Delivered && State(worker, hung) == DeliveryState.Sent, lane + ": a late answer settles the approval");
            }

            // What a crash leaves behind: the approval is claimed and nothing says whether the text went out.
            var crashed = policy.Approve(message);
            using (var store = ChannelStore.Open(db)) store.ClaimDelivery(ChannelWorker.ApprovalKey(crashed), kind, "d", clock.GetUtcNow());
            using (var restarted = Open(ack: true))
            {
                await Do(restarted, "select");
                int sent = transport.Sent.Count;
                check(await Do(restarted, "show 4") == ChannelResult.Denied && State(restarted, crashed) == DeliveryState.Claimed &&
                    transport.Sent.Skip(sent).All(s => s.Text != message.Content), lane + ": an approval claimed before a crash is never sent after it");

                // The grant goes between the approval and the send. The refusal that is then acknowledged is not the approved text.
                var kept = policy.Approve(message);
                policy.AfterApproval = () => policy.Access.Remove(Room1);
                sent = transport.Sent.Count;
                check(await Do(restarted, "show 4") == ChannelResult.Denied && transport.Sent.Count == sent + 1 && transport.Sent[^1].Text.StartsWith("Command refused.", StringComparison.Ordinal) &&
                    State(restarted, kept) is null, lane + ": a refusal does not use the approval");
                policy.AfterApproval = null;
                policy.Allow(Room1);
                check(await Do(restarted, "show 4") == ChannelResult.Delivered && transport.Sent[^1] == (frames.Creator, message.Content) && State(restarted, kept) == DeliveryState.Sent,
                    lane + ": the unused approval still sends its message");

                // Between the approval and the send another one takes its place, or none does. The room still allows a message.
                var replaced = policy.Approve(message);
                var newer = Guid.Empty;
                policy.AfterApproval = () => { policy.AfterApproval = null; newer = policy.Approve(message); };
                sent = transport.Sent.Count;
                check(await Do(restarted, "show 4") == ChannelResult.Unavailable && transport.Sent.Count == sent && State(restarted, replaced) is null && State(restarted, newer) is null &&
                    restarted.Store.ReadAudit().Any(a => a.Code == "delivery.approval-withdrawn"), lane + ": an approval replaced before the send sends nothing");
                policy.AfterApproval = () => { policy.AfterApproval = null; policy.Approved.Clear(); };
                check(await Do(restarted, "show 4") == ChannelResult.Unavailable && transport.Sent.Count == sent && State(restarted, newer) is null, lane + ": an approval that ends before the send sends nothing");
                policy.Approved[message.MessageId] = newer;
                check(await Do(restarted, "show 4") == ChannelResult.Delivered && transport.Sent.Count == sent + 1 && State(restarted, newer) == DeliveryState.Sent, lane + ": an approval that did not send is still good");
            }
        }
        finally { Directory.Delete(root, true); }
    }

    static async Task StoreRefusals(string lane, string root, Action<bool, string> check)
    {
        void Refused<T>(string title, Func<string> path) where T : Exception
        {
            try { ChannelStore.Open(path()).Dispose(); check(false, lane + ": " + title); }
            catch (T) { check(true, lane + ": " + title); }
        }
        string Db(string name, string? sql = null)
        {
            string file = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "refuse-" + name)).FullName, "channel.db");
            if (sql != null)
            {
                using var raw = new SqliteConnection($"Data Source={file};Pooling=False");
                raw.Open(); using var c = raw.CreateCommand(); c.CommandText = sql; c.ExecuteNonQuery();
            }
            return file;
        }
        Refused<ArgumentException>("relative store path refused", () => "channel.db");
        Refused<InvalidDataException>("unclaimed file with a user version refused", () => Db("uv", "PRAGMA user_version=7"));
        Refused<InvalidDataException>("store with another schema version refused", () =>
        {
            string file = Db("version"); ChannelStore.Open(file).Dispose();
            using var raw = new SqliteConnection($"Data Source={file};Pooling=False");
            raw.Open(); using var c = raw.CreateCommand(); c.CommandText = "PRAGMA user_version=2"; c.ExecuteNonQuery();
            return file;
        });
        Refused<InvalidDataException>("store with another application id refused", () =>
        {
            string file = Db("owned-appid"); ChannelStore.Open(file).Dispose();
            using var raw = new SqliteConnection($"Data Source={file};Pooling=False");
            raw.Open(); using var c = raw.CreateCommand(); c.CommandText = "PRAGMA application_id=1"; c.ExecuteNonQuery();
            return file;
        });
        Refused<InvalidDataException>("store with another owner refused", () =>
        {
            string file = Db("owner"); ChannelStore.Open(file).Dispose();
            using var raw = new SqliteConnection($"Data Source={file};Pooling=False");
            raw.Open(); using var c = raw.CreateCommand(); c.CommandText = "UPDATE meta SET value = 'other' WHERE key = 'owner'"; c.ExecuteNonQuery();
            return file;
        });
        string held = Db("held");
        ChannelStore.Open(held).Dispose();
        using (var first = ChannelStore.Open(held))
        {
            Refused<SqliteException>("second opener refused while the store is held", () => held);
            var now = DateTimeOffset.UnixEpoch;
            string key = new('a', 64);
            first.ClaimDelivery(key, ChatChannel.Telegram, "d", now);
            try { first.ClaimDelivery(key, ChatChannel.Telegram, "d", now); check(false, lane + ": a delivery attempt is never claimed twice"); }
            catch (SqliteException) { check(true, lane + ": a delivery attempt is never claimed twice"); }
            check(first.ClaimInbound(key, ChatChannel.Telegram, now) && !first.ClaimInbound(key, ChatChannel.Telegram, now), lane + ": inbound claim is single");
            var intent = new IngressAudit(ChatChannel.Telegram, Guid.NewGuid(), Room1, Guid.NewGuid());
            first.RecordIngress(intent, now); first.RecordIngress(intent, now);
            try { first.RecordIngress(intent with { RoomId = Room2 }, now); check(false, lane + ": ingress key cannot be rebound to another room"); }
            catch (InvalidOperationException) { check(true, lane + ": ingress key cannot be rebound to another room"); }
            try { first.ConfirmIngress(intent with { PostKey = Guid.NewGuid() }, 3, now); check(false, lane + ": unknown ingress cannot be confirmed"); }
            catch (InvalidOperationException) { check(true, lane + ": unknown ingress cannot be confirmed"); }
            try { first.ConfirmIngress(intent with { ActorId = Guid.NewGuid() }, 3, now); check(false, lane + ": ingress confirmation must match its source"); }
            catch (InvalidOperationException) { check(true, lane + ": ingress confirmation must match its source"); }
            first.ConfirmIngress(intent, 3, now); first.ConfirmIngress(intent, 4, now);
            check(first.FindIngress(intent.PostKey)?.ConfirmedVersion == 3, lane + ": ingress confirmation is idempotent and final");
        }
        Refused<InvalidDataException>("foreign database refused", () => Db("foreign", "CREATE TABLE notes(x TEXT)"));
        Refused<InvalidDataException>("foreign application id refused", () => Db("appid", "PRAGMA application_id=1"));
        Refused<InvalidDataException>("altered store schema refused", () =>
        {
            string file = Db("altered");
            ChannelStore.Open(file).Dispose();
            using var raw = new SqliteConnection($"Data Source={file};Pooling=False");
            raw.Open(); using var c = raw.CreateCommand(); c.CommandText = "DROP TRIGGER audit_append_only_d"; c.ExecuteNonQuery();
            return file;
        });
        string windowsBuilt = Db("windows-built");
        ChannelStore.Open(windowsBuilt).Dispose();
        using (var raw = new SqliteConnection($"Data Source={windowsBuilt};Pooling=False"))
        {
            raw.Open(); using var c = raw.CreateCommand();
            c.CommandText = "PRAGMA writable_schema=ON; UPDATE sqlite_schema SET sql=replace(sql,char(10),char(13,10)) WHERE sql NOT LIKE '%'||char(13)||'%'";
            check(c.ExecuteNonQuery() > 0, lane + ": the fixture gives the store another build's line endings");
        }
        ChannelStore.Open(windowsBuilt).Dispose();
        check(true, lane + ": a store made by a build with other line endings opens");
        string target = Directory.CreateDirectory(Path.Combine(root, "link-target")).FullName, link = Path.Combine(root, "linked");
        try { Directory.CreateSymbolicLink(link, target); }
        catch (Exception e) when (OperatingSystem.IsWindows() && (e is UnauthorizedAccessException || e is IOException))
        { Console.WriteLine("SKIP " + lane + ": linked store directory needs symlink rights"); await Task.CompletedTask; return; }
        Refused<IOException>("linked store directory refused", () => Path.Combine(link, "channel.db"));
        string real = Db("link-file"), linkedFile = Path.Combine(Path.GetDirectoryName(real)!, "linked.db");
        ChannelStore.Open(real).Dispose();
        File.CreateSymbolicLink(linkedFile, real);
        Refused<IOException>("linked store file refused", () => linkedFile);
        check(!File.Exists(Path.Combine(target, "channel.db")), lane + ": refused link leaves the target untouched");
    }

    static async Task Host(Action<bool, string> check)
    {
        string root = Directory.CreateTempSubdirectory("poe-c22-host-").FullName;
        try
        {
            var clock = new ManualClock();
            var service = new ServiceDouble();
            var actor = new Caller(Guid.NewGuid());
            string Dir(string name) => Directory.CreateDirectory(Path.Combine(root, name)).FullName;
            (ChannelMount Mount, FakeTransport Transport, Frames Frames, Policy Policy) Mount(ChatChannel kind, string account, bool live = false, string? store = null)
            {
                var frames = new Frames(kind, clock, account);
                var policy = new Policy(clock, ChannelWorker.DestinationId(frames.Destination));
                policy.Allow(Room1); policy.Egress[Room1] = [policy.EgressGrant(Room1)];
                var transport = new FakeTransport(kind, account, live);
                var route = new ChannelRoute(frames.Destination, actor, Dir("r-" + account), store ?? Path.Combine(Dir("s-" + account), "channel.db"));
                return (new(route, transport, policy.Build()), transport, frames, policy);
            }
            HostConfiguration Config(params string[] features) => new(1, [.. features.Select(f => new HostFeature(f, 1, true))], []);
            (ChatChannel, string)[] reserved = [(ChatChannel.Telegram, "alerts-bot"), (ChatChannel.WhatsApp, "claude-chat")];

            var tg = Mount(ChatChannel.Telegram, "rooms-tg");
            var wa = Mount(ChatChannel.WhatsApp, "rooms-wa");
            using (var off = ChannelHost.Create(Config(), [tg.Mount, wa.Mount], service, reserved, clock))
                check(off.Workers.Count == 0 && off.Routes.All(r => r.State == RouteState.Disabled && r.Reason == "feature-off") &&
                    tg.Transport.Receives == 0 && !Directory.EnumerateFiles(Path.GetDirectoryName(tg.Mount.Route.StorePath)!).Any(),
                    "Host/C22: every route is off by default and touches nothing");

            var alerts = Mount(ChatChannel.Telegram, "alerts-bot");
            var chat = Mount(ChatChannel.WhatsApp, "claude-chat");
            var live = Mount(ChatChannel.WhatsApp, "rooms-wa-live", live: true);
            var twin = Mount(ChatChannel.Telegram, "rooms-tg");
            var broken = Mount(ChatChannel.Telegram, "rooms-tg-broken", store: "relative.db");
            var host = ChannelHost.Create(Config(ChannelHost.TelegramFeature, ChannelHost.WhatsAppFeature),
                [tg.Mount, alerts.Mount, chat.Mount, live.Mount, twin.Mount, broken.Mount, null!, wa.Mount], service, reserved, clock, TimeSpan.FromMilliseconds(20),
                TimeSpan.FromMilliseconds(100));
            try
            {
                string[] reasons = [.. host.Routes.Select(r => r.Reason)];
                check(reasons.SequenceEqual(["started", "reserved-lane", "reserved-lane", "live-not-approved", "duplicate-account", "open-failed", "invalid-mount", "started"]),
                    "Host/C22: existing alert and chat lanes, unapproved live, duplicate and broken routes are refused; others start (" + string.Join(",", reasons) + ")");
                check(host.Routes.All(r => !r.DestinationId.Contains("123456789") && !r.DestinationId.Contains("15550102030")),
                    "Host/C22: route status carries no creator address");

                tg.Transport.FailReceive = true;
                using var stop = new CancellationTokenSource();
                var running = host.RunAsync(stop.Token);
                async Task<bool> Until(Func<bool> condition)
                {
                    for (int i = 0; i < 500 && !condition(); i++) await Task.Delay(10);
                    return condition();
                }
                wa.Transport.Enqueue(wa.Frames.Make($"/room {Room1:D} select").Bytes);
                wa.Transport.Enqueue(wa.Frames.Make($"/room {Room1:D} status").Bytes);
                check(await Until(() => wa.Transport.Sent.Count == 1) && host.Workers[0].Health.Faults > 0 && host.Workers[0].Health.Running,
                    "Host/C22: WhatsApp delivers while the Telegram transport is failing, and the Telegram worker keeps running");
                int polls = tg.Transport.Receives;
                tg.Transport.FailReceive = false; tg.Transport.HangReceive = true;
                await Until(() => tg.Transport.Receives > polls);
                wa.Transport.Enqueue(wa.Frames.Make($"/room {Room1:D} status").Bytes);
                check(await Until(() => wa.Transport.Sent.Count == 2), "Host/C22: a hung Telegram transport never blocks WhatsApp");
                int hungPolls = tg.Transport.Receives;
                check(await Until(() => tg.Transport.Receives >= hungPolls + 2), "Host/C22: a hung poll is abandoned at its timeout and polled again");
                tg.Transport.HangReceive = false; // takes effect only after the hung poll is abandoned
                wa.Transport.FailSend = true;
                wa.Transport.Enqueue(wa.Frames.Make($"/room {Room1:D} status").Bytes);
                check(await Until(() => host.Workers[1].Health.Refused >= 1) && host.Workers[1].Health.Running,
                    "Host/C22: a WhatsApp send outage is contained in its worker");
                wa.Transport.FailSend = false;
                wa.Transport.NullBatch = true;
                check(await Until(() => host.Workers[1].Store.ReadAudit().Any(a => a.Code == "transport.batch-refused")),
                    "Host/C22: a malformed poll result is refused and recorded");
                wa.Transport.NullBatch = false; wa.Transport.OversizeBatch = true;
                int refusedBatches = host.Workers[1].Store.ReadAudit().Count(a => a.Code == "transport.batch-refused");
                check(await Until(() => host.Workers[1].Store.ReadAudit().Count(a => a.Code == "transport.batch-refused") > refusedBatches),
                    "Host/C22: an oversized poll batch is refused whole");
                wa.Transport.OversizeBatch = false;
                check((await service.GetRoomAsync(actor, Room1, default)).State == RoomState.Running && service.Posts.Count == 0,
                    "Host/C22: the room service is unaffected by channel faults");
                stop.Cancel();
                bool ended = await Until(() => running.IsCompleted);
                check(ended && running.Status == TaskStatus.RanToCompletion && host.Workers.All(w => !w.Health.Running),
                    "Host/C22: cancellation stops every worker, including one on a hung transport, without an exception");
            }
            finally { host.Dispose(); }

            var approvedLive = Mount(ChatChannel.WhatsApp, "rooms-wa-pilot", live: true);
            using (var pilot = ChannelHost.Create(Config(ChannelHost.WhatsAppFeature, ChannelHost.LiveFeature), [approvedLive.Mount], service, reserved, clock))
                check(pilot.Routes.Single().State == RouteState.Started, "Host/C22: a live transport starts only with the owner's live feature");
            using (var tgOnly = ChannelHost.Create(Config(ChannelHost.TelegramFeature, ChannelHost.LiveFeature), [approvedLive.Mount], service, reserved, clock))
                check(tgOnly.Routes.Single().Reason == "feature-off", "Host/C22: the live feature never enables a channel by itself");
        var unknown = Mount(ChatChannel.Telegram, "rooms-unknown");
        var undefined = unknown.Mount with { Route = unknown.Mount.Route with { Destination = unknown.Mount.Route.Destination with { Channel = (ChatChannel)7 } },
            Transport = new FakeTransport((ChatChannel)7, "rooms-unknown") };
        using (var strange = ChannelHost.Create(Config(ChannelHost.TelegramFeature, ChannelHost.WhatsAppFeature, ChannelHost.LiveFeature), [undefined], service, reserved, clock))
            check(strange.Routes.Single().Reason == "feature-off", "Host/C22: an unknown channel has no feature and never starts");
        }
        finally { Directory.Delete(root, true); }
    }

    // Review B2/C3/C4: a transport batch is bounded while it is enumerated, off the worker's own path, so a lying,
    // throwing or hanging enumerator is refused and recorded, and never stops this worker or another.
    static async Task HostEnumerators(Action<bool, string> check)
    {
        string root = Directory.CreateTempSubdirectory("poe-c22-enum-").FullName;
        try
        {
            var clock = new ManualClock();
            var service = new ServiceDouble();
            var actor = new Caller(Guid.NewGuid());
            string Dir(string name) => Directory.CreateDirectory(Path.Combine(root, name)).FullName;
            (ChannelMount Mount, FakeTransport Transport, Frames Frames) Mount(ChatChannel kind, string account)
            {
                var frames = new Frames(kind, clock, account);
                var policy = new Policy(clock, ChannelWorker.DestinationId(frames.Destination));
                policy.Allow(Room1); policy.Egress[Room1] = [policy.EgressGrant(Room1)];
                var transport = new FakeTransport(kind, account);
                return (new(new(frames.Destination, actor, Dir("r-" + account), Path.Combine(Dir("s-" + account), "channel.db")), transport, policy.Build()),
                    transport, frames);
            }
            var tg = Mount(ChatChannel.Telegram, "rooms-tg");
            var wa = Mount(ChatChannel.WhatsApp, "rooms-wa");
            tg.Transport.LyingEvent = i => tg.Frames.Make($"/room {Room1:D} select", id: 9000 + i).Bytes;
            var config = new HostConfiguration(1, [new(ChannelHost.TelegramFeature, 1, true), new(ChannelHost.WhatsAppFeature, 1, true)], []);
            var host = ChannelHost.Create(config, [tg.Mount, wa.Mount], service, [], clock, TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(150));
            async Task<bool> Until(Func<bool> condition)
            {
                for (int i = 0; i < 500 && !condition(); i++) await Task.Delay(10);
                return condition();
            }
            var telegram = host.Workers[0];
            int Refusals() => telegram.Store.ReadAudit().Count(a => a.Code == "transport.batch-refused");
            using var stop = new CancellationTokenSource();
            var running = host.RunAsync(stop.Token);
            try
            {
                tg.Transport.LyingBatch = true;
                check(await Until(() => Refusals() > 0), "Host/C22: a batch that enumerates more than MaxBatch events is refused");
                check(telegram.Health.Handled + telegram.Health.Refused == 0 && service.Reads == 0,
                    "Host/C22: a lying batch dispatches nothing, whatever its Count says");
                tg.Transport.LyingBatch = false;
                long faults = telegram.Health.Faults;
                tg.Transport.ThrowingBatch = true;
                check(await Until(() => telegram.Health.Faults > faults + 1), "Host/C22: a throwing batch enumerator is recorded as a fault");
                wa.Transport.Enqueue(wa.Frames.Make($"/room {Room1:D} select").Bytes);
                wa.Transport.Enqueue(wa.Frames.Make($"/room {Room1:D} status").Bytes);
                check(await Until(() => wa.Transport.Sent.Count == 1) && telegram.Health.Running && !running.IsCompleted,
                    "Host/C22: a throwing enumerator neither escapes nor stops either worker");
                tg.Transport.ThrowingBatch = false;
                tg.Transport.HangingBatch = true;
                int polls = tg.Transport.Receives;
                check(await Until(() => tg.Transport.Receives >= polls + 3), "Host/C22: a hanging batch enumerator is abandoned at the poll timeout");
                wa.Transport.Enqueue(wa.Frames.Make($"/room {Room1:D} status").Bytes);
                check(await Until(() => wa.Transport.Sent.Count == 2) && telegram.Health.Running,
                    "Host/C22: a hanging enumerator never blocks the other channel");
                tg.Transport.HangingBatch = false;
                stop.Cancel();
                check(await Until(() => running.IsCompleted) && running.Status == TaskStatus.RanToCompletion,
                    "Host/C22: the host stops cleanly after enumerator faults");
            }
            finally
            {
                stop.Cancel();
                Rogue<InboundEvent>.Gate.Release(1000);
                await Task.WhenAny(running, Task.Delay(TimeSpan.FromSeconds(5)));
                if (running.IsCompleted) host.Dispose();
            }
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }

    // The assembly has no socket, websocket or process surface and no dependency on the existing alert or Claude chat host.
    // Its only network client is the HTTP path of the two Rooms transports (C22 operational); the worker, bridge, host,
    // store and connector registry hold no HTTP type at all.
    static void Regression(Action<bool, string> check)
    {
        string[] references = [.. typeof(ChannelWorker).Assembly.GetReferencedAssemblies().Select(a => a.Name ?? "")];
        check(!references.Any(r => r is "System.Net.Sockets" or "System.Net.WebSockets" or "PoeWin" or "System.Diagnostics.Process"),
            "Regression/C22: channel assembly references no socket, websocket, process launcher or existing chat/alert host");
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public |
                    System.Reflection.BindingFlags.NonPublic;
        bool Http(Type t) => t.Namespace == "System.Net.Http" || t.Assembly.GetName().Name == "System.Net.Http";
        check(new[] { typeof(ChannelWorker), typeof(ChannelHost), typeof(RoomChannel), typeof(ChannelStore), typeof(ConnectorRegistry) }
                .All(t => t.GetFields(flags).All(f => !Http(f.FieldType))),
            "Regression/C22: the worker, bridge, host, store and connector registry hold no HTTP client");
        var listeners = typeof(ChannelWorker).Assembly.GetTypes().Where(t => t.GetFields(flags).Any(f => f.FieldType.Name is "HttpListener" or "Socket" or "TcpListener"));
        check(!listeners.Any(), "Regression/C22: nothing in the channel assembly listens for inbound connections");
    }
}
