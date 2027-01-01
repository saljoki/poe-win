using System.Collections.Immutable;
using System.Text.Json;
using Poe.Collaboration.Engine.Peer;
using Poe.Collaboration.Store;
using Poe.Contracts;

// #176 owner decisions: the owner releases one hold as an appended record. For an Unknown turn the host itself supplies the
// evidence, that no client is running any more, and the turn stays Unknown.
internal static partial class Program
{
    const string HoldKey = "codex-S-1-5-21-100-200-300-1001";

    sealed class HoldClock(DateTimeOffset? start = null) : TimeProvider
    {
        DateTimeOffset now = start ?? DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan by) => now += by;
    }

    static async Task AlphaHoldReleases()
    {
        AlphaHoldKeys();
        await AlphaHoldRelease(TurnStatus.UsageLimited);
        await AlphaHoldRelease(TurnStatus.AuthRequired);
        await AlphaHoldRelease(TurnStatus.Unknown);
        await AlphaUnknownUnderAnEarlierClock();
        await AlphaUnexplainedHoldStays();
        foreach (var second in new[] { TurnStatus.UsageLimited, TurnStatus.AuthRequired, TurnStatus.Unknown })
            foreach (var first in new[] { TurnStatus.UsageLimited, TurnStatus.Unknown }) await AlphaSecondHoldStays(first, second);
        await AlphaSavedReleases();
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
    static async Task<AlphaRoomSnapshot> HoldRoom(AlphaRoomService service, Queue<TurnStatus> stops, Guid account, TurnStatus status,
        AlphaRoomCreate? input = null)
    {
        input ??= HoldInput(account);
        await AlphaStart(service, input);
        stops.Enqueue(status);
        await service.StepAsync(Operator, input.RoomId, None);
        return await service.GetAsync(Operator, input.RoomId, None);
    }

    static AlphaHoldReleaseRequest Attest(AlphaAccountHold hold, DateTimeOffset now, string key = HoldKey) =>
        new(key, hold.RoomId, hold.Sequence, hold.Reason, hold.Reason == AlphaHoldReason.UsageLimited ? now : null,
            hold.Reason == AlphaHoldReason.AuthRequired);

    static AlphaHoldEvidence Observed(AlphaAccountHold hold, DateTimeOffset now) => hold.Reason switch
    {
        AlphaHoldReason.UsageLimited => new(SeatHoldClearedUtc: now), AlphaHoldReason.AuthRequired => new(ReadyObservedUtc: now),
        _ => new(ClientEndedUtc: now)
    };

    static long Count(string path, string sql)
    {
        using var raw = Raw(path);
        using var command = raw.CreateCommand();
        command.CommandText = sql;
        return (long)command.ExecuteScalar()!;
    }

    static async Task AlphaHoldRelease(TurnStatus status)
    {
        var (name, reason) = status switch
        {
            TurnStatus.UsageLimited => ("usage", AlphaHoldReason.UsageLimited),
            TurnStatus.AuthRequired => ("sign-in", AlphaHoldReason.AuthRequired),
            _ => ("unknown", AlphaHoldReason.Unknown)
        };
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
                foreach (var other in Enum.GetValues<AlphaHoldReason>().Where(r => r != reason))
                {
                    Refused(valid with { Reason = other }, ErrorCode.Denied, $"its own attestation for {other}");
                    Refused(Attest(hold with { Reason = other }, now), ErrorCode.Denied, $"the attestation for {other}");
                    Refused(valid, ErrorCode.Denied, $"the evidence for {other} instead of its own", Observed(hold with { Reason = other }, now));
                }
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
                    Refused(valid, ErrorCode.Denied, "an ended client beside the clearance", new(SeatHoldClearedUtc: now, ClientEndedUtc: now));
                    Refused(valid, ErrorCode.Denied, "a clearance that is not in UTC", new(SeatHoldClearedUtc: now.ToOffset(TimeSpan.FromHours(1))));
                }
                else if (reason == AlphaHoldReason.AuthRequired)
                {
                    Refused(valid with { SignInConfirmed = false }, ErrorCode.Denied, "a missing sign-in confirmation");
                    Refused(valid with { LimitResetObservedUtc = now }, ErrorCode.InvalidInput, "a reset attestation on a sign-in hold");
                    Refused(valid, ErrorCode.Denied, "no Ready observation", new());
                    Refused(valid, ErrorCode.Denied, "a Ready observation before the hold", new(ReadyObservedUtc: hold.HeldUtc.AddSeconds(-1)));
                    Refused(valid, ErrorCode.Denied, "a stale Ready observation", new(ReadyObservedUtc: now.AddSeconds(-61)));
                    Refused(valid, ErrorCode.Denied, "a future Ready observation", new(ReadyObservedUtc: now.AddSeconds(1)));
                    Refused(valid, ErrorCode.Denied, "a seat clearance instead of Ready", new(SeatHoldClearedUtc: now, ReadyObservedUtc: now));
                    Refused(valid, ErrorCode.Denied, "an ended client beside Ready", new(ReadyObservedUtc: now, ClientEndedUtc: now));
                    Refused(valid, ErrorCode.Denied, "a Ready observation that is not in UTC", new(ReadyObservedUtc: now.ToOffset(TimeSpan.FromHours(1))));
                }
                else
                {
                    Refused(valid with { SignInConfirmed = true }, ErrorCode.InvalidInput, "a sign-in confirmation on an Unknown hold");
                    Refused(valid with { LimitResetObservedUtc = now }, ErrorCode.InvalidInput, "a reset attestation on an Unknown hold");
                    Refused(valid, ErrorCode.Denied, "no confirmation that the client has ended", new());
                    Refused(valid, ErrorCode.Denied, "a seat clearance beside the ended client", new(SeatHoldClearedUtc: now, ClientEndedUtc: now));
                    Refused(valid, ErrorCode.Denied, "a Ready observation beside the ended client", new(ReadyObservedUtc: now, ClientEndedUtc: now));
                    Refused(valid, ErrorCode.Denied, "a stale confirmation", new(ClientEndedUtc: now.AddSeconds(-61)));
                    Refused(valid, ErrorCode.Denied, "a future confirmation", new(ClientEndedUtc: now.AddSeconds(1)));
                    Refused(valid, ErrorCode.Denied, "a confirmation that is not in UTC", new(ClientEndedUtc: now.ToOffset(TimeSpan.FromHours(1))));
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
                var unchanged = await service.GetAsync(Operator, room.Room.RoomId, None);
                Check(JsonSerializer.SerializeToUtf8Bytes(unchanged.Events).AsSpan().SequenceEqual(history) &&
                    unchanged.Events.Single(e => e.Sequence == hold.Sequence).Status == status &&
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

                // A new stop on the same account holds it again, and the old release cannot reach it.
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
                (long)reason, $"hold release ({name}): the pre-release reader still holds the account");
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

    // The clock was ahead when the turn was lost. That the client has ended now says nothing about that time.
    static async Task AlphaUnknownUnderAnEarlierClock()
    {
        var dir = FixtureDirectory.Create();
        var clock = new HoldClock();
        var stops = new Queue<TurnStatus>();
        var account = AlphaAccounts.FromHoldKey(HoldKey);
        try
        {
            using var db = new SqliteRoomStore(dir.FullName);
            var service = HoldService(db, clock, stops);
            await AlphaDo(service, await HoldRoom(service, stops, account, TurnStatus.Unknown), AlphaRoomCommand.Cancel);
            var hold = (await service.GetAccountHoldsAsync(Operator, account, None)).Single();
            clock.Advance(TimeSpan.FromHours(-1));
            var now = clock.GetUtcNow();
            var released = await service.ReleaseHoldAsync(Operator, Guid.NewGuid(), Attest(hold, now), Observed(hold, now), None);
            Check(released.Evidence.ClientEndedUtc < released.HeldUtc && await service.GetHoldAsync(account, None) is null,
                "hold release (unknown): a clock that was ahead when the turn was lost does not keep the hold");
        }
        finally { dir.Delete(true); }
    }

    // An index row that no settlement explains is Unknown too. No release can name it, and it blocks the release of any hold beside it.
    static async Task AlphaUnexplainedHoldStays()
    {
        const string claude = "claude-S-1-5-21-100-200-300-1001";
        foreach (var (status, kind) in new[] { (TurnStatus.UsageLimited, AlphaHoldReason.Unknown), (TurnStatus.Unknown, AlphaHoldReason.UsageLimited) })
        {
            var dir = FixtureDirectory.Create();
            var clock = new HoldClock();
            var stops = new Queue<TurnStatus>();
            var other = AlphaAccounts.FromHoldKey(claude);
            try
            {
                using var db = new SqliteRoomStore(dir.FullName);
                var service = HoldService(db, clock, stops);
                var room = await HoldRoom(service, stops, other, status);
                var hold = (await service.GetAccountHoldsAsync(Operator, other, None)).Single();
                using (var raw = Raw(dir.FullName)) Sql(raw, $"INSERT INTO alpha_quarantine VALUES({(int)kind},'{other:D}')");
                clock.Advance(TimeSpan.FromSeconds(30));
                var now = clock.GetUtcNow();
                Refuses(() => service.ReleaseHoldAsync(Operator, Guid.NewGuid(), Attest(hold, now, claude), Observed(hold, now), None)
                    .GetAwaiter().GetResult(), ErrorCode.Denied, $"hold release refuses a hold for {status} while an unexplained Unknown holds the account");
                var unexplained = (await service.GetAccountHoldsAsync(Operator, other, None)).Single(h => h.Sequence == 0);
                Check(unexplained is { Reason: AlphaHoldReason.Unknown, RoomId: var none } && none == Guid.Empty &&
                    await service.GetHoldAsync(other, None) == TurnStatus.Unknown, $"hold release: an unexplained index row beside {status} reports Unknown");
                foreach (long sequence in new[] { 0, hold.Sequence })
                    Refuses(() => service.ReleaseHoldAsync(Operator, Guid.NewGuid(), Attest(unexplained with { Sequence = sequence }, now, claude),
                        Observed(unexplained, now), None).GetAwaiter().GetResult(), ErrorCode.InvalidInput,
                        $"hold release refuses the unexplained row beside {status}, named by no room and event {sequence}");
                await AlphaDo(service, room, AlphaRoomCommand.Cancel);
            }
            finally { dir.Delete(true); }
        }
    }

    // Defensive: a second outstanding hold on the account (crafted index) is never released by naming either one.
    static async Task AlphaSecondHoldStays(TurnStatus first, TurnStatus second)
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
                await AlphaDo(service, await HoldRoom(service, stops, account, first), AlphaRoomCommand.Cancel);
                clock.Advance(TimeSpan.FromSeconds(30));
                await AlphaDo(service, await HoldRoom(service, stops, spare, second), AlphaRoomCommand.Cancel);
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
                        .GetAwaiter().GetResult(), holds.Any(h => h != hold && h.Reason == AlphaHoldReason.Unknown) ? ErrorCode.Denied : ErrorCode.StaleVersion,
                        $"hold release refuses one of two outstanding holds ({first} and {second}, naming {hold.Reason})");
                // The reason of the account is the one that counts most: Unknown, then sign-in, then usage.
                Check(holds.Length == 2 && await service.GetHoldAsync(account, None) == (first == TurnStatus.Unknown ? first : second) &&
                    Count(dir.FullName, "SELECT count(*) FROM sqlite_schema WHERE name='alpha_holds_update'") == 1,
                    $"hold release: two outstanding holds ({first} and {second}) keep the account held, and attach restores the index trigger");
            }
        }
        finally { dir.Delete(true); }
    }

    // Releases that the build of commit a3f5e92 saved, before ClientEndedUtc existed: the digest and the record as it wrote them. A
    // retry of such a request must still find its record, so neither the request's shape nor the old record's may change.
    static async Task AlphaSavedReleases()
    {
        DateTimeOffset held = new(2026, 12, 20, 9, 0, 0, TimeSpan.Zero), at = held.AddHours(1);
        var account = AlphaAccounts.FromHoldKey(HoldKey);
        foreach (var (status, room, digest, request, evidence) in new[]
        {
            (TurnStatus.UsageLimited, Guid.Parse("30000000-0000-4000-8000-000000000001"), "5b77822fcf8003dc2979c4419add279d4879d25b3369154808219afe20f13bbd",
                """{"AccountKey":"codex-S-1-5-21-100-200-300-1001","RoomId":"30000000-0000-4000-8000-000000000001","Sequence":6,"Reason":2,"LimitResetObservedUtc":"2026-12-20T10:00:00+00:00","SignInConfirmed":false}""",
                """{"SeatHoldClearedUtc":"2026-12-20T10:00:00+00:00","ReadyObservedUtc":null}"""),
            (TurnStatus.AuthRequired, Guid.Parse("30000000-0000-4000-8000-000000000002"), "f903d5f324021b148825aa5445ce965bcf994ae1f45eb498eda7aea4bb3ede6b",
                """{"AccountKey":"codex-S-1-5-21-100-200-300-1001","RoomId":"30000000-0000-4000-8000-000000000002","Sequence":6,"Reason":3,"LimitResetObservedUtc":null,"SignInConfirmed":true}""",
                """{"SeatHoldClearedUtc":null,"ReadyObservedUtc":"2026-12-20T10:00:00+00:00"}""")
        })
        {
            var dir = FixtureDirectory.Create();
            var clock = new HoldClock(held);
            var stops = new Queue<TurnStatus>();
            var key = Guid.NewGuid();
            try
            {
                AlphaAccountHold hold;
                using (var db = new SqliteRoomStore(dir.FullName))
                {
                    var service = HoldService(db, clock, stops);
                    await HoldRoom(service, stops, account, status, HoldInput(account) with { RoomId = room, Participants = [Author, Critic] });
                    hold = (await service.GetAccountHoldsAsync(Operator, account, None)).Single();
                }
                string saved = $$"""{"Sequence":1,"OwnerId":"{{Operator.ActorId}}","IdempotencyKey":"{{key}}","AccountId":"{{account}}","AgentId":"{{Author.AgentId}}","Request":{{request}},"Evidence":{{evidence}},"HeldUtc":"2026-12-20T09:00:00+00:00","ReleasedUtc":"2026-12-20T10:00:00+00:00"}""";
                using (var raw = Raw(dir.FullName))
                    Sql(raw, "INSERT INTO alpha_releases VALUES(1,$1,$2,$3,$4,6,$5,CAST($6 AS BLOB))", null,
                        Operator.ActorId.ToString("D"), key.ToString("D"), digest, room.ToString("D"), account.ToString("D"), saved);
                clock.Advance(TimeSpan.FromDays(20));
                using (var db = new SqliteRoomStore(dir.FullName))
                {
                    var service = HoldService(db, clock, stops);
                    var expected = new AlphaHoldRelease(1, Operator.ActorId, key, account, Author.AgentId, Attest(hold, at), Observed(hold, at), held, at);
                    Check(await service.GetHoldAsync(account, None) is null && (await service.GetHoldReleasesAsync(Operator, account, None)).Single() == expected &&
                        expected.Evidence.ClientEndedUtc is null, $"hold release: a saved release for {status} from an earlier build still reads and still counts");
                    Check(await service.FindHoldReleaseAsync(Operator, key, Attest(hold, at), None) == expected &&
                        await service.ReleaseHoldAsync(Operator, key, Attest(hold, at), Observed(hold, at), None) == expected,
                        $"hold release: a retry of that release for {status} still finds its record by the same digest");
                }
            }
            finally { dir.Delete(true); }
        }
    }
}
