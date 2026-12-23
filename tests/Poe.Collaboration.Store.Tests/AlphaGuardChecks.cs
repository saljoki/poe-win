using System.Collections.Immutable;
using System.Reflection;
using Microsoft.Data.Sqlite;
using Poe.Collaboration.Engine.Peer;
using Poe.Collaboration.Store;
using Poe.Contracts;

internal static partial class Program
{
    static async Task VerifyAlphaGuards()
    {
        await AlphaUnknownDispatchHold(adapterThrows: false);
        await AlphaUnknownDispatchHold(adapterThrows: true);
        await AlphaRevokedDispatchPolicy();
        await AlphaControlReplayDuringClaim();
        await AlphaScopedReceipts();
        await AlphaLegacySlotAndTriggers();
        await AlphaFormatGate(version: null);
        await AlphaFormatGate(version: 2);
        await AlphaCreateGuards();
        await AlphaRoomLimit();
        await AlphaLogGuards();
    }

    static async Task AlphaUnknownDispatchHold(bool adapterThrows)
    {
        var dir = FixtureDirectory.Create();
        try
        {
            using var db = new SqliteRoomStore(dir.FullName);
            var input = AlphaInput(2);
            var heldSeat = input.Participants[0].AgentId;
            var calls = new List<Guid>();
            var service = new AlphaRoomService(db, new AllowAlpha(), (_, config) =>
                config.Participants.Select(p => new AlphaSeat(p.AgentId, (work, _) =>
                {
                    calls.Add(work.Item.To);
                    if (calls.Count != 1) return Task.FromResult(Reply(work));
                    if (adapterThrows) throw new InvalidOperationException("fixture adapter failure");
                    return Task.FromResult(new PeerOutcome(TurnStatus.Unknown, null, [], [], "fixture.unknown"));
                })), _ => false, schedule: (_, _) => new(heldSeat, PeerWorkKind.Synthesis, Guid.Empty, null, "Fixture synthesis."));
            await AlphaStart(service, input);
            await service.StepAsync(Operator, input.RoomId, None);
            var paused = await service.GetAsync(Operator, input.RoomId, None);
            string source = adapterThrows ? "thrown adapter failure" : "returned Unknown";
            Check(paused.State.State == PeerRoomState.Paused && paused.State.OpenClaim is null &&
                paused.State.Items[0].Status == TurnStatus.Unknown &&
                await service.IsQuarantinedAsync(input.AccountIds[0], None), $"{source} durably holds the account");

            await AlphaDo(service, paused, AlphaRoomCommand.Resume);
            await service.StepAsync(Operator, input.RoomId, None);
            await service.StepAsync(Operator, input.RoomId, None);
            var denied = await service.GetAsync(Operator, input.RoomId, None);
            var item = denied.State.Items[^1];
            Check(calls.SequenceEqual(input.Participants.Select(p => p.AgentId)) &&
                item.Item.To == heldSeat && item.Item.Kind == PeerWorkKind.Synthesis && item.Status == TurnStatus.Denied &&
                denied.Events.Any(e => e.ItemId == item.Item.ItemId && e.Status == TurnStatus.Denied && e.Reason == PeerReasons.PolicyDenied),
                $"host schedule cannot contact an account held after {source}");
        }
        finally { dir.Delete(true); }
    }

    static async Task AlphaRevokedDispatchPolicy()
    {
        var dir = FixtureDirectory.Create();
        try
        {
            using var db = new SqliteRoomStore(dir.FullName);
            var policy = new AlphaDispatchPolicy();
            int calls = 0;
            var service = new AlphaRoomService(db, policy, (_, config) =>
                config.Participants.Select(p => new AlphaSeat(p.AgentId, (work, _) =>
                {
                    calls++;
                    return Task.FromResult(Reply(work));
                })), _ => false);
            var input = AlphaInput(2);
            await AlphaStart(service, input);
            policy.Allowed = false;
            await service.StepAsync(Operator, input.RoomId, None);
            var denied = await service.GetAsync(Operator, input.RoomId, None);
            Check(policy.Checks == 1 && calls == 0 && denied.State.Items[0].Status == TurnStatus.Denied &&
                denied.Events.Any(e => e.Status == TurnStatus.Denied && e.Reason == PeerReasons.PolicyDenied),
                "revoking live policy after Start denies the turn before invoking its adapter");
        }
        finally { dir.Delete(true); }
    }

    static async Task AlphaControlReplayDuringClaim()
    {
        var dir = FixtureDirectory.Create();
        try
        {
            using var db = new SqliteRoomStore(dir.FullName);
            var timeout = TimeSpan.FromSeconds(5);
            var firstEntered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
            var secondEntered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
            var firstRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var secondRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var input = AlphaInput(2);
            int calls = 0;
            var service = Alpha(db, async (work, ct) =>
            {
                var (entered, release) = ++calls == 1 ? (firstEntered, firstRelease) : (secondEntered, secondRelease);
                entered.SetResult(ct);
                await release.Task.WaitAsync(timeout);
                ct.ThrowIfCancellationRequested();
                return Reply(work);
            });
            await AlphaStart(service, input);
            var pauseKey = Guid.NewGuid();
            var first = service.StepAsync(Operator, input.RoomId, None);
            AlphaRoomSnapshot claimed, pauseAck;
            try
            {
                var firstToken = await firstEntered.Task.WaitAsync(timeout);
                claimed = await service.GetAsync(Operator, input.RoomId, None);
                pauseAck = await AlphaDo(service, claimed, AlphaRoomCommand.Pause, key: pauseKey);
                Check(firstToken.IsCancellationRequested && pauseAck.State.OpenClaim.HasValue,
                    "the original Pause cancels the adapter token while the claim is draining");
                Refuses(() => AlphaDo(service, pauseAck, AlphaRoomCommand.Resume).GetAwaiter().GetResult(), ErrorCode.InvalidState,
                    "Resume is refused while the paused claim still drains");
            }
            finally
            {
                firstRelease.TrySetResult();
                await first.WaitAsync(timeout);
            }
            var paused = await service.GetAsync(Operator, input.RoomId, None);
            await AlphaDo(service, paused, AlphaRoomCommand.Resume);
            var second = service.StepAsync(Operator, input.RoomId, None);
            try
            {
                var secondToken = await secondEntered.Task.WaitAsync(timeout);
                var beforeReplay = await service.GetAsync(Operator, input.RoomId, None);
                var replay = await AlphaDo(service, claimed, AlphaRoomCommand.Pause, key: pauseKey);
                var afterReplay = await service.GetAsync(Operator, input.RoomId, None);
                Check(replay.State.Version == pauseAck.State.Version && replay.State.OpenToken == pauseAck.State.OpenToken &&
                    beforeReplay.State.OpenToken != pauseAck.State.OpenToken && afterReplay.State.Version == beforeReplay.State.Version &&
                    !secondToken.IsCancellationRequested, "replaying a Pause receipt leaves the new claim and its token untouched");
            }
            finally
            {
                secondRelease.TrySetResult();
                await second.WaitAsync(timeout);
            }
        }
        finally { dir.Delete(true); }
    }

    static async Task AlphaScopedReceipts()
    {
        var dir = FixtureDirectory.Create();
        try
        {
            using var db = new SqliteRoomStore(dir.FullName);
            var service = Alpha(db, (work, _) => Task.FromResult(Reply(work)));
            var first = AlphaInput(2);
            var second = AlphaInput(2);
            var firstDraft = await service.CreateAsync(Operator, first, first.RoomId, None);
            var secondDraft = await service.CreateAsync(Operator, second, second.RoomId, None);
            var key = Guid.NewGuid();
            var firstEdit = await AlphaDo(service, firstDraft, AlphaRoomCommand.EditBrief, "Scoped brief.", key);
            var secondEdit = await AlphaDo(service, secondDraft, AlphaRoomCommand.EditBrief, "Scoped brief.", key);
            var firstReplay = await AlphaDo(service, firstDraft, AlphaRoomCommand.EditBrief, "Scoped brief.", key);
            var secondReplay = await AlphaDo(service, secondDraft, AlphaRoomCommand.EditBrief, "Scoped brief.", key);
            Check(firstEdit.Room.RoomId == first.RoomId && firstReplay.Room.RoomId == first.RoomId &&
                secondEdit.Room.RoomId == second.RoomId && secondReplay.Room.RoomId == second.RoomId &&
                (await service.GetAsync(Operator, second.RoomId, None)).Room.Brief == "Scoped brief.",
                "the same operator key and payload produce independent room-scoped receipts");
        }
        finally { dir.Delete(true); }
    }

    static async Task AlphaLegacySlotAndTriggers()
    {
        var dir = FixtureDirectory.Create();
        try
        {
            using var db = new SqliteRoomStore(dir.FullName);
            var legacy = FreshRunning(db);
            var service = Alpha(db, (work, _) => Task.FromResult(Reply(work)));
            var input = AlphaInput(2) with { Brief = "Wait for the v1 slot." };
            var draft = await service.CreateAsync(Operator, input, input.RoomId, None);
            Refuses(() => AlphaDo(service, draft, AlphaRoomCommand.Start).GetAwaiter().GetResult(), ErrorCode.HostBusy,
                "a legacy room holding the slot blocks alpha Start before it claims a turn");

            var request = Request(legacy);
            var claim = await db.ClaimAsync(request, legacy.Version, None);
            Check(claim.Disposition == ClaimDisposition.Acquired, "legacy fixture durably acquires its turn");
            legacy = Append(db, claim.Room, "cancel", new StateWrite(RoomState.Cancelled, RoomReasons.OperatorCancel));
            Refuses(() => AlphaDo(service, draft, AlphaRoomCommand.Start).GetAwaiter().GetResult(), ErrorCode.HostBusy,
                "a cancelled legacy room's acquired turn still blocks alpha Start");
            await db.CompleteAsync(legacy.RoomId, request.TurnId, new(TurnStatus.Cancelled, null, null, null, []), null, None);
            var running = await AlphaDo(service, draft, AlphaRoomCommand.Start);
            Check(running.State.State == PeerRoomState.Running, "alpha Start succeeds after the legacy turn drains");

            // Exercise the guards a rolled-back binary and a raw SQLite writer depend on.
            using var raw = Raw(dir.FullName);
            Sql(raw, "PRAGMA foreign_keys=OFF; PRAGMA recursive_triggers=OFF");
            AlphaTriggerRefuses(raw, "UPDATE rooms SET holds=1 WHERE id=$1", legacy.RoomId,
                "SQLite refuses a legacy slot update while alpha holds the slot");
            AlphaTriggerRefuses(raw, "DELETE FROM alpha_events WHERE room=$1 AND seq=1", input.RoomId,
                "the alpha delete trigger protects recorded events");
            AlphaTriggerRefuses(raw, """
                INSERT OR REPLACE INTO alpha_events
                SELECT room, seq, x'00' FROM alpha_events WHERE room=$1 AND seq=1
                """, input.RoomId, "the alpha insert trigger protects events from replacement");
        }
        finally { dir.Delete(true); }
    }

    static void AlphaTriggerRefuses(SqliteConnection raw, string sql, Guid roomId, string check)
    {
        const int SqliteConstraintTrigger = 1811;
        using var tx = raw.BeginTransaction();
        try { Sql(raw, sql, tx, roomId.ToString("D")); }
        catch (SqliteException e) when (e.SqliteExtendedErrorCode == SqliteConstraintTrigger) { Check(true, check); return; }
        Check(false, check);
    }

    static async Task AlphaFormatGate(int? version)
    {
        var dir = FixtureDirectory.Create();
        try
        {
            using (var db = new SqliteRoomStore(dir.FullName))
                await AlphaStart(Alpha(db, (work, _) => Task.FromResult(Reply(work))), AlphaInput(2));

            using var raw = Raw(dir.FullName);
            Sql(raw, "DELETE FROM alpha_format");
            if (version is { } unsupported)
            {
                Sql(raw, "PRAGMA ignore_check_constraints=ON");
                Sql(raw, "INSERT INTO alpha_format VALUES($1)", null, unsupported);
            }

            using var reopened = new SqliteRoomStore(dir.FullName);
            var service = Alpha(reopened, (_, _) => throw new Exception("unexpected adapter call on unsupported format"));
            var input = AlphaInput(2);
            string format = version.HasValue ? "unsupported" : "missing";
            var before = AlphaDataVersion(raw);
            Refuses(() => service.CreateAsync(Operator, input, input.RoomId, None).GetAwaiter().GetResult(),
                ErrorCode.UnsupportedVersion, $"{format} alpha format prevents attachment and writes");
            Check(AlphaDataVersion(raw) == before, $"{format} alpha format leaves the existing store untouched");
        }
        finally { dir.Delete(true); }
    }

    static async Task AlphaCreateGuards()
    {
        var dir = FixtureDirectory.Create();
        try
        {
            using var db = new SqliteRoomStore(dir.FullName);
            var service = Alpha(db, (work, _) => Task.FromResult(Reply(work)));
            await service.RecoverAsync(None);
            using var raw = Raw(dir.FullName);
            var before = AlphaDataVersion(raw);
            var input = AlphaInput(2);
            Refuses(() => service.CreateAsync(new(Guid.Empty), input, input.RoomId, None).GetAwaiter().GetResult(),
                ErrorCode.Unauthorized, "an empty actor cannot create an alpha room");

            const string credential = "FIXTURE_SECRET";
            var cases = new (string Field, AlphaRoomCreate Input)[]
            {
                ("title", input with { Title = credential }),
                ("brief", input with { Brief = credential }),
                ("role", input with { Participants = input.Participants.SetItem(1, input.Participants[1] with { Role = credential }) })
            };
            foreach (var (field, unsafeInput) in cases)
                Refuses(() => service.CreateAsync(Operator, unsafeInput, input.RoomId, None).GetAwaiter().GetResult(),
                    ErrorCode.Denied, $"alpha Create screens credentials in the {field}");

            foreach (var seats in new[] { 1, 4 })
            {
                var invalid = AlphaInput(seats);
                Refuses(() => service.CreateAsync(Operator, invalid, invalid.RoomId, None).GetAwaiter().GetResult(),
                    ErrorCode.InvalidInput, $"alpha Create rejects a {seats}-seat roster");
            }
            foreach (var (mode, seats) in new[] { (AlphaRoomCreate.SingleMode, 2), (AlphaRoomCreate.SingleMode, 0), ("solo", 1), ("solo", 2) })
            {
                var invalid = AlphaInput(2) with { Mode = mode };
                invalid = invalid with { Participants = [.. invalid.Participants.Take(seats)] };
                Refuses(() => service.CreateAsync(Operator, invalid, invalid.RoomId, None).GetAwaiter().GetResult(),
                    ErrorCode.InvalidInput, $"alpha Create rejects mode {mode} with {seats} seats");
            }

            Check(AlphaDataVersion(raw) == before && (await service.ListAsync(Operator, None)).IsEmpty,
                "invalid alpha Create requests do not change the store");
        }
        finally { dir.Delete(true); }
    }

    static async Task AlphaRoomLimit()
    {
        var dir = FixtureDirectory.Create();
        try
        {
            using var db = new SqliteRoomStore(dir.FullName);
            var service = Alpha(db, (work, _) => Task.FromResult(Reply(work)));
            var foreign = new Caller(Guid.NewGuid());
            var cancelledInput = AlphaInput(2);
            var cancelled = await service.CreateAsync(foreign, cancelledInput, cancelledInput.RoomId, None);
            await AlphaDo(service, cancelled, AlphaRoomCommand.Cancel, caller: foreign);
            for (int i = 0; i < 31; i++)
            {
                var input = AlphaInput(2);
                await service.CreateAsync(Operator, input, input.RoomId, None);
            }

            using var raw = Raw(dir.FullName);
            var before = AlphaDataVersion(raw);
            var excess = AlphaInput(2);
            Refuses(() => service.CreateAsync(Operator, excess, excess.RoomId, None).GetAwaiter().GetResult(),
                ErrorCode.TooLarge, "the 33rd alpha room is refused even when the cap includes a cancelled room from another owner");
            Check(AlphaDataVersion(raw) == before && (await service.ListAsync(Operator, None)).Length == 31,
                "room-cap refusal adds no draft or receipt");
        }
        finally { dir.Delete(true); }
    }

    static async Task AlphaLogGuards()
    {
        var dir = FixtureDirectory.Create();
        try
        {
            using var db = new SqliteRoomStore(dir.FullName);
            var service = Alpha(db, (work, _) => Task.FromResult(Reply(work)));
            var input = AlphaInput(2);
            var running = await AlphaStart(service, input);
            // Bind the actual store log used by the coordinator without exposing it as a public API.
            var bind = typeof(SqliteRoomStore).GetMethod("BindAlphaLog", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var log = (IPeerLog)bind.Invoke(db, [Operator.ActorId, input.RoomId])!;
            var now = DateTimeOffset.UtcNow;
            await service.PauseForHostStopAsync(None);
            var paused = await service.GetAsync(Operator, input.RoomId, None);
            var suppressed = new PeerEvent(0, PeerEventKind.Suppressed, now, Reason: PeerReasons.BudgetExhausted);
            using var raw = Raw(dir.FullName);
            var before = AlphaDataVersion(raw);
            Refuses(() => log.AppendAsync(input.RoomId, running.State.Version, [suppressed], None).GetAwaiter().GetResult(),
                ErrorCode.StaleVersion, "the store log refuses an append based on a revision before a host pause");
            Check(AlphaDataVersion(raw) == before, "stale store-log append leaves history untouched");

            const int eventLimit = 384;
            var fill = Enumerable.Repeat(suppressed, eventLimit - 1 - (int)paused.State.Version).ToImmutableArray();
            var nearLimit = await log.AppendAsync(input.RoomId, paused.State.Version, fill, None);
            before = AlphaDataVersion(raw);
            Refuses(() => log.AppendAsync(input.RoomId, nearLimit, [suppressed, suppressed], None).GetAwaiter().GetResult(),
                ErrorCode.TooLarge, "the store log refuses an over-limit batch before appending any event");
            Check(AlphaDataVersion(raw) == before, "the over-limit batch leaves the final event slot untouched");
            var full = await service.GetAsync(Operator, input.RoomId, None);
            var cancelled = await AlphaDo(service, full, AlphaRoomCommand.Cancel);
            Check(cancelled.State.Version == eventLimit && cancelled.State.State == PeerRoomState.Cancelled,
                "Cancel can use the final slot at the event ceiling");
        }
        finally { dir.Delete(true); }
    }

    static long AlphaDataVersion(SqliteConnection raw)
    {
        using var cmd = raw.CreateCommand();
        cmd.CommandText = "PRAGMA data_version";
        return (long)cmd.ExecuteScalar()!;
    }

    sealed class AlphaDispatchPolicy : IPeerPolicy
    {
        public bool Allowed { get; set; } = true;
        public int Checks { get; private set; }
        public ImmutableArray<string> Effective(Guid roomId, Guid agentId) => [];
        public bool AuthorizeDispatch(Guid roomId, Guid agentId, WorkItem item, ImmutableArray<string> effective)
        {
            Checks++;
            return Allowed;
        }
        public bool AuthorizeDelegation(Guid roomId, Guid delegator, Guid delegatee, ImmutableArray<string> delegated) => false;
    }
}
