using System.Collections.Immutable;
using System.Text.Json;
using Poe.Collaboration.Engine.Peer;
using Poe.Collaboration.Store;
using Poe.Contracts;

// #176 owner decision: the owner releases one usage or sign-in hold as an appended record; Unknown stays held.
internal static partial class Program
{
    const string HoldKey = "codex-S-1-5-21-100-200-300-1001";

    sealed class HoldClock : TimeProvider
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan by) => now += by;
    }

    static async Task AlphaHoldReleases()
    {
        AlphaHoldKeys();
        await AlphaHoldRelease(TurnStatus.UsageLimited);
        await AlphaHoldRelease(TurnStatus.AuthRequired);
        await AlphaUnknownHoldStays();
        await AlphaSecondHoldStays();
    }

    static void AlphaHoldKeys()
    {
        var account = AlphaAccounts.FromHoldKey(HoldKey);
        var bytes = account.ToByteArray(bigEndian: true);
        Check(account == AlphaAccounts.FromHoldKey(HoldKey) && (bytes[6] >> 4) == 8 && (bytes[8] & 0xC0) == 0x80 &&
            account != AlphaAccounts.FromHoldKey("claude-S-1-5-21-100-200-300-1001") &&
            account != AlphaAccounts.FromHoldKey("codex-S-1-5-21-100-200-300-1002"),
            "hold release: the account ID is a stable v8 UUID of the provider and Windows account");
        string[] seats = [.. new[] { "claude", "codex", "antigravity", "grok" }.Select(provider => provider + "-S-1-5-21-100-200-300-1001")];
        Check(seats.All(AlphaAccounts.IsHoldKey) && seats.Select(AlphaAccounts.FromHoldKey).Distinct().Count() == 4,
            "hold release: a seat of each provider on one Windows account has an account ID of its own");
        // Codex review 7816473856, point 2: the desktop roundtable (#192) keys its own store with "desktop-seat:" digests. The
        // namespaces stay distinct, so neither store's hold or release can name the other's account.
        var desktop = new Guid(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("desktop-seat:" + HoldKey))
            .AsSpan(0, 16));
        Check(AlphaAccounts.FromDesktopHoldKey(HoldKey) == desktop, "hold release: the desktop account ID still matches holds saved by earlier builds");
        Check(account != desktop, "hold release: the Alpha account ID is not the desktop roundtable's account ID for the same seat key");
        foreach (var bad in new[] { "", "codex", "codex-s-1-5-21-100-200-300-1001", "Codex-S-1-5-21-100-200-300-1001", "codex-S-1-5-18",
            "gemini-S-1-5-21-100-200-300-1001", "codex-S-1-5-21-100-200-1001", " codex-S-1-5-21-100-200-300-1001",
            "codex-S-1-5-21-100-200-300-1001\n", "codex-S-1-5-21-0100-200-300-1001" })
        {
            Check(!AlphaAccounts.IsHoldKey(bad), $"hold release: refuses the account key shape '{bad.ReplaceLineEndings("\\n")}'");
            Refuses(() => AlphaAccounts.FromHoldKey(bad), ErrorCode.InvalidInput, $"hold release: no account ID for '{bad.ReplaceLineEndings("\\n")}'");
            Refuses(() => AlphaAccounts.FromDesktopHoldKey(bad), ErrorCode.InvalidInput, $"hold release: no desktop account ID for '{bad.ReplaceLineEndings("\\n")}'");
        }
    }

    // A service whose seats answer with the next scripted status; Success otherwise.
    static AlphaRoomService HoldService(SqliteRoomStore db, TimeProvider clock, Queue<TurnStatus> stops, Action? dispatched = null) =>
        new(db, new AllowAlpha(), (_, config) => config.Participants.Select(p => new AlphaSeat(p.AgentId, (work, _) =>
        {
            dispatched?.Invoke();
            var status = stops.Count > 0 ? stops.Dequeue() : TurnStatus.Success;
            return Task.FromResult(status == TurnStatus.Success ? Reply(work) : new PeerOutcome(status, null, [], []));
        })), _ => false, clock, cancelOnly: state => state.Items.Any(i => i.State == PeerItemState.Settled && i.Status != TurnStatus.Success));

    static AlphaRoomCreate HoldInput(Guid account) => AlphaInput(2) with { AccountIds = [account, Guid.NewGuid()] };

    // Starts a room whose first seat (on the account) stops with the status, and returns the paused room.
    static async Task<AlphaRoomSnapshot> HoldRoom(AlphaRoomService service, Queue<TurnStatus> stops, Guid account, TurnStatus status)
    {
        var input = HoldInput(account);
        await AlphaStart(service, input);
        stops.Enqueue(status);
        await service.StepAsync(Operator, input.RoomId, None);
        return await service.GetAsync(Operator, input.RoomId, None);
    }

    static AlphaHoldReleaseRequest Attest(AlphaAccountHold hold, DateTimeOffset now, string key = HoldKey) =>
        hold.Reason == AlphaHoldReason.UsageLimited
            ? new(key, hold.RoomId, hold.Sequence, hold.Reason, LimitResetObservedUtc: now)
            : new(key, hold.RoomId, hold.Sequence, hold.Reason, SignInConfirmed: true);

    static AlphaHoldEvidence Observed(AlphaAccountHold hold, DateTimeOffset now) => hold.Reason == AlphaHoldReason.UsageLimited
        ? new(SeatHoldClearedUtc: now) : new(ReadyObservedUtc: now);

    static long Count(string path, string sql)
    {
        using var raw = Raw(path);
        using var command = raw.CreateCommand();
        command.CommandText = sql;
        return (long)command.ExecuteScalar()!;
    }

    static async Task AlphaHoldRelease(TurnStatus status)
    {
        string name = status == TurnStatus.UsageLimited ? "usage" : "sign-in";
        var reason = status == TurnStatus.UsageLimited ? AlphaHoldReason.UsageLimited : AlphaHoldReason.AuthRequired;
        var dir = FixtureDirectory.Create();
        var clock = new HoldClock();
        var stops = new Queue<TurnStatus>();
        var account = AlphaAccounts.FromHoldKey(HoldKey);
        var foreign = new Caller(Guid.NewGuid());
        int dispatches = 0;
        var key = Guid.NewGuid();
        AlphaHoldRelease released;
        AlphaAccountHold hold;
        try
        {
            using (var db = new SqliteRoomStore(dir.FullName))
            {
                var service = HoldService(db, clock, stops, () => dispatches++);
                var room = await HoldRoom(service, stops, account, status);
                var holds = await service.GetAccountHoldsAsync(Operator, account, None);
                hold = holds.Single();
                var settled = room.Events.Single(e => e.Kind == PeerEventKind.Settled);
                Check(await service.GetHoldAsync(account, None) == status && hold.Reason == reason && hold.RoomId == room.Room.RoomId &&
                    hold.Sequence == settled.Sequence && hold.HeldUtc == settled.AtUtc && hold.AgentId == room.Room.Participants[0].AgentId &&
                    (await service.GetAccountHoldsAsync(foreign, account, None)).IsEmpty,
                    $"hold release ({name}): the hold names its settlement and only the owner sees it");
                byte[] history = JsonSerializer.SerializeToUtf8Bytes(room.Events);

                // Far enough past the hold that a Ready observation older than the window still follows the hold.
                clock.Advance(TimeSpan.FromMinutes(5));
                var now = clock.GetUtcNow();
                var valid = Attest(hold, now);
                var evidence = Observed(hold, now);
                void Refused(AlphaHoldReleaseRequest request, ErrorCode code, string check, AlphaHoldEvidence? observed = null,
                    Caller? caller = null)
                {
                    Refuses(() => service.ReleaseHoldAsync(caller ?? Operator, Guid.NewGuid(), request, observed ?? evidence, None)
                        .GetAwaiter().GetResult(), code, $"hold release ({name}) refuses {check}");
                }
                Refused(valid, ErrorCode.NotFound, "a non-owner", caller: foreign);
                Refused(valid, ErrorCode.Unauthorized, "the system actor", caller: new Caller(Message.SystemSenderId));
                Refused(valid with { AccountKey = "codex-S-1-5-21-100-200-300-1002" }, ErrorCode.Denied, "another Windows account");
                Refused(valid with { AccountKey = "claude-S-1-5-21-100-200-300-1001" }, ErrorCode.Denied, "another provider");
                Refused(valid with { AccountKey = "codex-s-1-5-21-100-200-300-1001" }, ErrorCode.InvalidInput, "a malformed account key");
                Refused(valid with { Sequence = hold.Sequence + 1 }, ErrorCode.NotFound, "a sequence that is not a hold");
                Refused(valid with { RoomId = Guid.NewGuid() }, ErrorCode.NotFound, "an unknown room");
                Refused(valid with { Reason = AlphaHoldReason.Unknown }, ErrorCode.Denied, "an Unknown release");
                Refused(reason == AlphaHoldReason.UsageLimited
                        ? valid with { Reason = AlphaHoldReason.AuthRequired, LimitResetObservedUtc = null, SignInConfirmed = true }
                        : valid with { Reason = AlphaHoldReason.UsageLimited, LimitResetObservedUtc = now, SignInConfirmed = false },
                    ErrorCode.Denied, "the other reason's attestation");
                if (reason == AlphaHoldReason.UsageLimited)
                {
                    Refused(valid with { LimitResetObservedUtc = null }, ErrorCode.Denied, "a missing reset");
                    Refused(valid with { LimitResetObservedUtc = hold.HeldUtc }, ErrorCode.Denied, "a reset at the hold time");
                    Refused(valid with { LimitResetObservedUtc = hold.HeldUtc.AddSeconds(-1) }, ErrorCode.Denied, "an early reset");
                    Refused(valid with { LimitResetObservedUtc = now.AddSeconds(1) }, ErrorCode.Denied, "a future reset");
                    Refused(valid with { LimitResetObservedUtc = now.ToOffset(TimeSpan.FromHours(1)) }, ErrorCode.InvalidInput, "a non-UTC reset");
                    Refused(valid with { SignInConfirmed = true }, ErrorCode.InvalidInput, "a sign-in attestation on a usage hold");
                    Refused(valid, ErrorCode.Denied, "no seat clearance", new());
                    Refused(valid with { LimitResetObservedUtc = now.AddSeconds(-1) }, ErrorCode.Denied, "a clearance before the reset",
                        new(SeatHoldClearedUtc: now.AddSeconds(-2)));
                    Refused(valid, ErrorCode.Denied, "a future clearance", new(SeatHoldClearedUtc: now.AddSeconds(1)));
                    Refused(valid, ErrorCode.Denied, "a Ready observation instead of clearance", new(SeatHoldClearedUtc: now, ReadyObservedUtc: now));
                }
                else
                {
                    Refused(valid with { SignInConfirmed = false }, ErrorCode.Denied, "a missing sign-in confirmation");
                    Refused(valid with { LimitResetObservedUtc = now }, ErrorCode.InvalidInput, "a reset attestation on a sign-in hold");
                    Refused(valid, ErrorCode.Denied, "no Ready observation", new());
                    Refused(valid, ErrorCode.Denied, "a Ready observation before the hold", new(ReadyObservedUtc: hold.HeldUtc.AddSeconds(-1)));
                    Refused(valid, ErrorCode.Denied, "a stale Ready observation", new(ReadyObservedUtc: now.AddSeconds(-61)));
                    Refused(valid, ErrorCode.Denied, "a future Ready observation", new(ReadyObservedUtc: now.AddSeconds(1)));
                    Refused(valid, ErrorCode.Denied, "a seat clearance instead of Ready", new(SeatHoldClearedUtc: now, ReadyObservedUtc: now));
                }
                Check(await service.GetHoldAsync(account, None) == status &&
                    (await service.GetHoldReleasesAsync(Operator, account, None)).IsEmpty,
                    $"hold release ({name}): every refusal leaves the hold and appends nothing");
                Refuses(() => service.CheckHoldReleaseAsync(foreign, valid, None).GetAwaiter().GetResult(), ErrorCode.NotFound,
                    $"hold release ({name}) pre-check refuses a non-owner");
                Check((await service.CheckHoldReleaseAsync(Operator, valid, None)) == hold && await service.GetHoldAsync(account, None) == status,
                    $"hold release ({name}): the pre-check writes nothing");

                released = await service.ReleaseHoldAsync(Operator, key, valid, evidence, None);
                Check(released is { Sequence: 1 } && released.OwnerId == Operator.ActorId && released.Request == valid &&
                    released.Evidence == evidence && released.AccountId == account && released.HeldUtc == hold.HeldUtc && released.ReleasedUtc == now &&
                    await service.GetHoldAsync(account, None) is null && (await service.GetAccountHoldsAsync(Operator, account, None)).IsEmpty &&
                    (await service.GetHoldReleasesAsync(Operator, account, None)).Single() == released,
                    $"hold release ({name}) appends one record and the account is no longer held");
                Check(JsonSerializer.SerializeToUtf8Bytes((await service.GetAsync(Operator, room.Room.RoomId, None)).Events).AsSpan().SequenceEqual(history) &&
                    Count(dir.FullName, $"SELECT count(*) FROM alpha_quarantine WHERE id='{account:D}'") >= 2,
                    $"hold release ({name}) keeps the room history and the rollback index unchanged");

                Check(await service.ReleaseHoldAsync(Operator, key, valid, evidence, None) == released &&
                    await service.FindHoldReleaseAsync(Operator, key, valid, None) == released &&
                    await service.FindHoldReleaseAsync(Operator, Guid.NewGuid(), valid, None) is null &&
                    Count(dir.FullName, "SELECT count(*) FROM alpha_releases") == 1,
                    $"hold release ({name}): a duplicate request returns the original record");
                Refuses(() => service.ReleaseHoldAsync(Operator, key, valid with { Sequence = hold.Sequence + 1 }, evidence, None).GetAwaiter().GetResult(),
                    ErrorCode.Conflict, $"hold release ({name}): the same key with another request conflicts");
                Refused(valid, ErrorCode.StaleVersion, "a stale release of a released hold");

                // The held room's interrupted work is never replayed: it stays cancel-only and dispatches nothing.
                int before = dispatches;
                Refuses(() => AlphaDo(service, room, AlphaRoomCommand.Resume).GetAwaiter().GetResult(), ErrorCode.Denied,
                    $"hold release ({name}) leaves the held room cancel-only");
                Check(!await service.StepAsync(Operator, room.Room.RoomId, None) && dispatches == before,
                    $"hold release ({name}) never redispatches the interrupted work");
                await AlphaDo(service, await service.GetAsync(Operator, room.Room.RoomId, None), AlphaRoomCommand.Cancel);

                foreach (var (sql, check) in new[]
                {
                    ("UPDATE alpha_releases SET account='x'", "a release update"), ("DELETE FROM alpha_releases", "a release deletion"),
                    ("INSERT OR REPLACE INTO alpha_releases SELECT * FROM alpha_releases", "a release replacement"),
                    ("UPDATE alpha_holds SET reason=2", "a hold index update"), ("DELETE FROM alpha_holds", "a hold index deletion")
                })
                    Immutable(dir.FullName, sql, $"hold release ({name}): the store refuses {check}");
            }

            using (var db = new SqliteRoomStore(dir.FullName))
            {
                var service = HoldService(db, clock, stops, () => dispatches++);
                Check(await service.GetHoldAsync(account, None) is null &&
                    (await service.GetHoldReleasesAsync(Operator, account, None)).SequenceEqual([released]),
                    $"hold release ({name}) survives a restart");

                // A new limit or sign-in failure on the same account holds it again, and the old release cannot reach it.
                clock.Advance(TimeSpan.FromSeconds(30));
                var again = await HoldRoom(service, stops, account, status);
                var newer = (await service.GetAccountHoldsAsync(Operator, account, None)).Single();
                Check(await service.GetHoldAsync(account, None) == status && newer.RoomId == again.Room.RoomId,
                    $"hold release ({name}): a new hold after release holds the account again");
                Refuses(() => service.ReleaseHoldAsync(Operator, Guid.NewGuid(), Attest(hold, clock.GetUtcNow()), Observed(hold, clock.GetUtcNow()), None)
                    .GetAwaiter().GetResult(), ErrorCode.StaleVersion, $"hold release ({name}): the old hold's release cannot reach a new hold");
                Refuses(() => AlphaStart(service, HoldInput(account)).GetAwaiter().GetResult(), ErrorCode.Denied,
                    $"hold release ({name}): the new hold refuses a new room");
                await AlphaDo(service, again, AlphaRoomCommand.Cancel);
            }

            // Rebuild from history after losing the index: the release still names its settlement, the newer hold returns.
            using (var raw = Raw(dir.FullName)) Sql(raw, "DROP TABLE alpha_holds");
            using (var db = new SqliteRoomStore(dir.FullName))
            {
                var service = HoldService(db, clock, stops);
                var rebuilt = await service.GetAccountHoldsAsync(Operator, account, None);
                Check(await service.GetHoldAsync(account, None) == status && rebuilt.Length == 1 && rebuilt[0].RoomId != hold.RoomId &&
                    Count(dir.FullName, "SELECT count(*) FROM alpha_holds") == 2,
                    $"hold release ({name}): rebuild honours the release without masking the later hold");
                clock.Advance(TimeSpan.FromSeconds(30));
                var now = clock.GetUtcNow();
                var second = await service.ReleaseHoldAsync(Operator, Guid.NewGuid(), Attest(rebuilt[0], now), Observed(rebuilt[0], now), None);
                Check(second.Sequence == 2 && await service.GetHoldAsync(account, None) is null,
                    $"hold release ({name}): the later hold is released by its own record");
                var start = await AlphaStart(service, HoldInput(account));
                Check(start.State.State == PeerRoomState.Running, $"hold release ({name}): a released account starts a new room");
                await AlphaDo(service, start, AlphaRoomCommand.Cancel);
            }

            // A reader without releases (older build or restored releases) still holds the account: fail closed.
            Check(Count(dir.FullName, $"SELECT coalesce(max(kind),0) FROM alpha_quarantine WHERE id='{account:D}' AND kind BETWEEN 1 AND 4") ==
                (status == TurnStatus.UsageLimited ? 2 : 3), $"hold release ({name}): the pre-release reader still holds the account");
            using (var raw = Raw(dir.FullName)) Sql(raw, "DROP TABLE alpha_releases");
            using (var db = new SqliteRoomStore(dir.FullName))
            {
                var service = HoldService(db, clock, stops);
                Check(await service.GetHoldAsync(account, None) == status && (await service.GetAccountHoldsAsync(Operator, account, None)).Length == 2,
                    $"hold release ({name}): losing the release records holds the account again");
            }
        }
        finally { dir.Delete(true); }
    }

    static async Task AlphaUnknownHoldStays()
    {
        var dir = FixtureDirectory.Create();
        var clock = new HoldClock();
        var stops = new Queue<TurnStatus>();
        var account = AlphaAccounts.FromHoldKey(HoldKey);
        try
        {
            using var db = new SqliteRoomStore(dir.FullName);
            var service = HoldService(db, clock, stops);
            var room = await HoldRoom(service, stops, account, TurnStatus.Unknown);
            var hold = (await service.GetAccountHoldsAsync(Operator, account, None)).Single();
            clock.Advance(TimeSpan.FromSeconds(30));
            var now = clock.GetUtcNow();
            foreach (var reason in new[] { AlphaHoldReason.UsageLimited, AlphaHoldReason.AuthRequired, AlphaHoldReason.Unknown })
                Refuses(() => service.ReleaseHoldAsync(Operator, Guid.NewGuid(), Attest(hold with { Reason = reason }, now),
                    Observed(hold with { Reason = reason }, now), None).GetAwaiter().GetResult(), ErrorCode.Denied,
                    $"hold release refuses an Unknown hold named as {reason}");
            Check(hold.Reason == AlphaHoldReason.Unknown && await service.GetHoldAsync(account, None) == TurnStatus.Unknown,
                "hold release: Unknown stays held");
            await AlphaDo(service, room, AlphaRoomCommand.Cancel);

            // An index row that no settlement explains is Unknown too, and blocks releasing an ordinary hold on the account.
            var other = AlphaAccounts.FromHoldKey("claude-S-1-5-21-100-200-300-1001");
            var usage = await HoldRoom(service, stops, other, TurnStatus.UsageLimited);
            var limit = (await service.GetAccountHoldsAsync(Operator, other, None)).Single();
            using (var raw = Raw(dir.FullName)) Sql(raw, $"INSERT INTO alpha_quarantine VALUES(4,'{other:D}')");
            clock.Advance(TimeSpan.FromSeconds(30));
            now = clock.GetUtcNow();
            Refuses(() => service.ReleaseHoldAsync(Operator, Guid.NewGuid(), Attest(limit, now, "claude-S-1-5-21-100-200-300-1001"),
                Observed(limit, now), None).GetAwaiter().GetResult(), ErrorCode.Denied,
                "hold release refuses a usage hold while an unexplained Unknown holds the account");
            Check(await service.GetHoldAsync(other, None) == TurnStatus.Unknown &&
                (await service.GetAccountHoldsAsync(Operator, other, None)).Any(h => h is { Reason: AlphaHoldReason.Unknown, Sequence: 0 }),
                "hold release: an unexplained index row reports Unknown");
            await AlphaDo(service, usage, AlphaRoomCommand.Cancel);
        }
        finally { dir.Delete(true); }
    }

    // Defensive: a second outstanding hold on the account (crafted index) is never released by naming either one.
    static async Task AlphaSecondHoldStays()
    {
        var dir = FixtureDirectory.Create();
        var clock = new HoldClock();
        var stops = new Queue<TurnStatus>();
        var account = AlphaAccounts.FromHoldKey(HoldKey);
        var spare = Guid.NewGuid();
        try
        {
            using (var db = new SqliteRoomStore(dir.FullName))
            {
                var service = HoldService(db, clock, stops);
                await AlphaDo(service, await HoldRoom(service, stops, account, TurnStatus.UsageLimited), AlphaRoomCommand.Cancel);
                clock.Advance(TimeSpan.FromSeconds(30));
                await AlphaDo(service, await HoldRoom(service, stops, spare, TurnStatus.UsageLimited), AlphaRoomCommand.Cancel);
            }
            using (var raw = Raw(dir.FullName))
            {
                Sql(raw, "DROP TRIGGER alpha_holds_update");
                Sql(raw, $"UPDATE alpha_holds SET account='{account:D}' WHERE account='{spare:D}'");
            }
            using (var db = new SqliteRoomStore(dir.FullName))
            {
                var service = HoldService(db, clock, stops);
                var holds = await service.GetAccountHoldsAsync(Operator, account, None);
                clock.Advance(TimeSpan.FromSeconds(30));
                var now = clock.GetUtcNow();
                foreach (var hold in holds)
                    Refuses(() => service.ReleaseHoldAsync(Operator, Guid.NewGuid(), Attest(hold, now), Observed(hold, now), None)
                        .GetAwaiter().GetResult(), ErrorCode.StaleVersion, $"hold release refuses one of two outstanding holds ({hold.Sequence})");
                Check(holds.Length == 2 && await service.GetHoldAsync(account, None) == TurnStatus.UsageLimited &&
                    Count(dir.FullName, "SELECT count(*) FROM sqlite_schema WHERE name='alpha_holds_update'") == 1,
                    "hold release: two outstanding holds keep the account held, and attach restores the index trigger");
            }
        }
        finally { dir.Delete(true); }
    }
}
