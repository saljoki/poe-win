using System.Collections.Immutable;
using System.Text.Json;
using Poe.Collaboration.Engine.Peer;
using Poe.Collaboration.Store;
using Poe.Contracts;

internal static partial class Program
{
    static async Task VerifyAlphaRooms()
    {
        await AlphaTranscript(2);
        await AlphaTranscript(3);
        await AlphaRecovery();
        await AlphaAccountHolds();
        await AlphaHoldReleases();
        await AlphaLateAndConfirmedStops();
        await AlphaRefusedSettlements();
        await AlphaStopsOfFinishedRooms();
        await AlphaUnsuccessfulTurns();
        await AlphaCommandBoundaries();
        await VerifyAlphaGuards();
    }

    static AlphaRoomCreate AlphaInput(int seats) => new(Guid.NewGuid(), "Fixture room",
        [.. Enumerable.Range(1, seats).Select(i => new Participant(Guid.NewGuid(), $"Seat {i}"))], "",
        new(2 * seats + 1, 1, 1, 0, DateTimeOffset.UnixEpoch), Revisions: [.. Enumerable.Repeat(1L, seats)],
        DeadlineMinutes: 15, AccountIds: [.. Enumerable.Range(0, seats).Select(_ => Guid.NewGuid())]);

    static AlphaRoomService Alpha(SqliteRoomStore db, Func<PeerWork, CancellationToken, Task<PeerOutcome>> run,
        Action? bind = null, Action? preflight = null) => new(db, new AllowAlpha(), (_, config) =>
        {
            bind?.Invoke();
            return config.Participants.Select(p => new AlphaSeat(p.AgentId, run));
        }, text => text.Contains("FIXTURE_SECRET", StringComparison.Ordinal),
        authorizeStart: (_, _, _) => { preflight?.Invoke(); return Task.CompletedTask; });

    static PeerOutcome Reply(PeerWork work) => new(TurnStatus.Success, $"Answer for {work.Item.Kind}", ["Preserve this dissent."], []);

    static Task<AlphaRoomSnapshot> AlphaDo(AlphaRoomService service, AlphaRoomSnapshot room, AlphaRoomCommand command,
        string? note = null, Guid? key = null, Caller? caller = null) =>
        service.CommandAsync(caller ?? Operator, room.Room.RoomId, room.State.Version, key ?? Guid.NewGuid(), command, note, None);

    static async Task<AlphaRoomSnapshot> AlphaStart(AlphaRoomService service, AlphaRoomCreate room)
    {
        var draft = await service.CreateAsync(Operator, room with { Brief = "A fixture brief." }, room.RoomId, None);
        return await AlphaDo(service, draft, AlphaRoomCommand.Start);
    }

    static async Task AlphaTranscript(int seats)
    {
        var source = FixtureDirectory.Create();
        var restored = FixtureDirectory.Create();
        try
        {
            var room = AlphaInput(seats);
            var foreign = new Caller(Guid.NewGuid());
            Guid legacy;
            byte[] before;
            byte[] legacyBefore;
            var createKey = Guid.NewGuid();
            var startKey = Guid.NewGuid();
            AlphaRoomSnapshot edited;
            int calls = 0, binds = 0, preflights = 0;
            using (var db = new SqliteRoomStore(source.FullName))
            {
                var old = FreshRunning(db);
                old = Append(db, old, "cancel", new StateWrite(RoomState.Cancelled, RoomReasons.OperatorCancel));
                legacy = old.RoomId;
                legacyBefore = Wire.Encode(Events(db, old));
                AlphaRoomService? service = null;
                service = Alpha(db, async (work, ct) =>
                {
                    calls++;
                    var live = await service!.GetAsync(Operator, work.RoomId, ct);
                    Check(live.State.OpenClaim == work.Item.ItemId && live.State.OpenToken == work.ClaimToken &&
                        live.State.Version == work.ClaimVersion && live.Events[^1].Kind == PeerEventKind.Claimed,
                        "claim and exact version are durable before adapter dispatch");
                    Check(work.Item.Kind != PeerWorkKind.Assessment || work.Context.IsEmpty,
                        "initial assessment exposes no peer answer");
                    Check(work.OperatorNotes.SequenceEqual(["Keep the goals independent."]), "authorized steer is retained in turn context");
                    return Reply(work);
                }, () => binds++, () => preflights++);
                var draft = await service.CreateAsync(Operator, room, createKey, None);
                Check(draft.State.State == PeerRoomState.Draft && draft.State.Version == 1 && binds == 0 && calls == 0 && preflights == 0,
                    "creating Draft does not bind agents, preflight, or dispatch");
                Refuses(() => AlphaDo(service, draft, AlphaRoomCommand.Start).GetAwaiter().GetResult(), ErrorCode.InvalidInput,
                    "empty draft cannot start");
                Refuses(() => AlphaDo(service, draft, AlphaRoomCommand.EditBrief, "FIXTURE_SECRET").GetAwaiter().GetResult(), ErrorCode.Denied,
                    "credential-like operator input is denied before persistence");
                edited = await AlphaDo(service, draft, AlphaRoomCommand.EditBrief, "An independent fixture brief.");
                var started = await AlphaDo(service, edited, AlphaRoomCommand.Start, key: startKey);
                Check(preflights == 1 && calls == 0 && binds == 0 && started.State.State == PeerRoomState.Running &&
                    started.Room.Budget.DeadlineUtc > DateTimeOffset.UtcNow, "Start checks roster then commits relative deadline and assessments");
                var steerKey = Guid.NewGuid();
                var steered = await AlphaDo(service, started, AlphaRoomCommand.Steer, "Keep the goals independent.", steerKey);
                var replayed = await AlphaDo(service, started, AlphaRoomCommand.Steer, "Keep the goals independent.", steerKey);
                Check(replayed.State.Version == steered.State.Version, "steer replay at old revision returns original acknowledgement");
                Refuses(() => AlphaDo(service, started, AlphaRoomCommand.Steer, "Another note", steerKey).GetAwaiter().GetResult(), ErrorCode.Conflict,
                    "same key with changed steer payload conflicts");
                Refuses(() => AlphaDo(service, started, AlphaRoomCommand.Pause).GetAwaiter().GetResult(), ErrorCode.StaleVersion,
                    "stale new operator commands cannot change the room");
                Refuses(() => service.GetAsync(foreign, room.RoomId, None).GetAwaiter().GetResult(), ErrorCode.NotFound,
                    "foreign callers cannot read a known alpha room ID");
                Refuses(() => AlphaDo(service, steered, AlphaRoomCommand.Cancel, caller: foreign).GetAwaiter().GetResult(), ErrorCode.NotFound,
                    "foreign callers cannot control a known alpha room ID");
                Refuses(() => service.StepAsync(foreign, room.RoomId, None).GetAwaiter().GetResult(), ErrorCode.NotFound,
                    "foreign callers cannot dispatch work from a known alpha room ID");
                Refuses(() => service.CreateAsync(foreign, room, Guid.NewGuid(), None).GetAwaiter().GetResult(), ErrorCode.NotFound,
                    "foreign create cannot identify or claim another owner's room ID");
                Refuses(() => service.ListAsync(new Caller(Message.SystemSenderId), None).GetAwaiter().GetResult(), ErrorCode.Unauthorized,
                    "the nonempty system actor is never an operator");
                Check((await service.ListAsync(foreign, None)).IsEmpty && (await service.ListAsync(Operator, None)).Length == 1,
                    "inventory only includes the caller's rooms");

                var second = AlphaInput(2) with { Brief = "Another fixture." };
                var otherDraft = await service.CreateAsync(foreign, second, second.RoomId, None);
                Refuses(() => AlphaDo(service, otherDraft, AlphaRoomCommand.Start, caller: foreign).GetAwaiter().GetResult(), ErrorCode.HostBusy,
                    "one running alpha room blocks another owner's start");
                var pause = await AlphaDo(service, steered, AlphaRoomCommand.Pause);
                Refuses(() => AlphaDo(service, otherDraft, AlphaRoomCommand.Start, caller: foreign).GetAwaiter().GetResult(), ErrorCode.HostBusy,
                    "a paused alpha room retains the only host slot");
                var legacyDraft = Append(db, Create(db), "post", Text("blocked by alpha"));
                Refuses(() => Start(db, legacyDraft), ErrorCode.HostBusy, "the legacy room cannot bypass the active alpha slot");
                await AlphaDo(service, pause, AlphaRoomCommand.Resume);

                while (await service.StepAsync(Operator, room.RoomId, None)) { }
                var completed = await service.GetAsync(Operator, room.RoomId, None);
                Check(completed.State.State == PeerRoomState.Completed && calls == seats + 2 && binds == 1 &&
                    completed.State.Items.Select(i => i.Item.Kind).SequenceEqual(
                        Enumerable.Repeat(PeerWorkKind.Assessment, seats).Concat([PeerWorkKind.ReviewRequest, PeerWorkKind.Synthesis])) &&
                    completed.State.Items[^1].Answer == "Answer for Synthesis" && completed.State.Items.All(i => i.Disagreements.Length == 1),
                    $"{seats}-seat room records ordered independent assessments, peer exchange, synthesis and dissent");
                before = JsonSerializer.SerializeToUtf8Bytes(completed.Events);
                Check(Wire.Encode(Events(db, old)).AsSpan().SequenceEqual(legacyBefore), "alpha migration preserves pre-existing v1 event bytes");
            }

            foreach (var file in source.GetFiles()) file.CopyTo(Path.Combine(restored.FullName, file.Name));
            using (var db = new SqliteRoomStore(restored.FullName))
            {
                var service = Alpha(db, (_, _) => throw new Exception("No replay after restore"));
                var read = await service.GetAsync(Operator, room.RoomId, None);
                Check(read.Room.Participants.SequenceEqual(room.Participants) && read.Room.Revisions.SequenceEqual(room.Revisions) &&
                    JsonSerializer.SerializeToUtf8Bytes(read.Events).AsSpan().SequenceEqual(before),
                    "stopped-directory restore retains the pinned roles and ordered transcript byte for byte");
                var createReplay = await service.CreateAsync(Operator, room, createKey, None);
                var startReplay = await AlphaDo(service, edited, AlphaRoomCommand.Start, key: startKey);
                Check(createReplay.State.Version == 1 && createReplay.Room.Brief == "" &&
                    startReplay.State.State == PeerRoomState.Running && (await service.GetAsync(Operator, room.RoomId, None)).State.Version == read.State.Version,
                    "stored create and Start receipts return their earlier revisions after restore");
                Check(Wire.Encode(Events(db, db.GetAsync(legacy, None).Result)).AsSpan().SequenceEqual(legacyBefore),
                    "restored store can still read its original v1 event history");
            }
            Immutable(source.FullName, "UPDATE alpha_events SET seq=seq", "alpha events refuse rewrites");
        }
        finally { source.Delete(true); restored.Delete(true); }
    }

    static async Task AlphaRecovery()
    {
        var dir = FixtureDirectory.Create();
        var input = AlphaInput(3);
        int calls = 0;
        try
        {
            using (var db = new SqliteRoomStore(dir.FullName))
            {
                Refuses(() => { using var duplicate = new SqliteRoomStore(dir.FullName); }, ErrorCode.Unavailable,
                    "a second host cannot recover the first host's room claims while the lease is held");
                AlphaRoomService? service = null;
                service = Alpha(db, async (work, ct) =>
                {
                    calls++;
                    Check((await service!.GetAsync(Operator, work.RoomId, ct)).State.OpenClaim == work.Item.ItemId,
                        "fault injector observes committed claim");
                    using var raw = Raw(dir.FullName);
                    Sql(raw, """
                        CREATE TRIGGER refuse_alpha_settlement BEFORE INSERT ON alpha_events
                        BEGIN SELECT RAISE(ABORT,'fixture settlement write failure'); END;
                        """);
                    return Reply(work);
                });
                await AlphaStart(service, input);
                Refuses(() => service.StepAsync(Operator, input.RoomId, None).GetAwaiter().GetResult(), ErrorCode.Conflict,
                    "injected settlement commit fails after adapter returns");
                var unfinished = await service.GetAsync(Operator, input.RoomId, None);
                Check(unfinished.State.OpenClaim.HasValue && unfinished.State.Items.All(i => i.Answer is null),
                    "failed settlement records neither answer nor child and leaves its claim for recovery");
                using var raw = Raw(dir.FullName);
                Sql(raw, "DROP TRIGGER refuse_alpha_settlement");
            }

            using (var db = new SqliteRoomStore(dir.FullName))
            {
                var service = Alpha(db, (work, _) =>
                {
                    calls++;
                    Check(work.Item.To != input.Participants[0].AgentId, "explicit resume never redispatches the uncertain seat");
                    return Task.FromResult(Reply(work));
                });
                await service.RecoverAsync(None);
                await service.RecoverAsync(None);
                var recovered = await service.GetAsync(Operator, input.RoomId, None);
                Check(calls == 1 && recovered.State.State == PeerRoomState.Paused && recovered.State.OpenClaim is null &&
                    recovered.Events.Count(e => e is { Status: TurnStatus.Unknown, Reason: PeerReasons.RecoveredUnknown }) == 1 &&
                    await service.IsQuarantinedAsync(input.AccountIds[0], None), "startup records Unknown exactly once and durably quarantines the account");
                Check(!await service.StepAsync(Operator, input.RoomId, None) && calls == 1,
                    "recovery does not dispatch other work until explicit resume");
                await AlphaDo(service, recovered, AlphaRoomCommand.Resume);
                while (await service.StepAsync(Operator, input.RoomId, None)) { }
                Check(calls == 3, "safe peers can continue after explicit resume");
                var alias = AlphaInput(2);
                alias = alias with { AccountIds = [input.AccountIds[0], alias.AccountIds[1]], Brief = "Former account under a new agent ID." };
                var retry = await service.CreateAsync(Operator, alias, alias.RoomId, None);
                Refuses(() => AlphaDo(service, retry, AlphaRoomCommand.Start).GetAwaiter().GetResult(), ErrorCode.Denied,
                    "re-enrolling the same uncertain account under another seat cannot start it");
            }

            using (var db = new SqliteRoomStore(dir.FullName))
            {
                var service = Alpha(db, (_, _) => throw new Exception("unexpected dispatch after restart"));
                var again = await service.GetAsync(Operator, input.RoomId, None);
                Check(again.Events.Count(e => e.Status == TurnStatus.Unknown) == 1 &&
                    await service.IsQuarantinedAsync(input.AccountIds[0], None), "repeat reopen keeps one Unknown result and the original hold");
                var next = AlphaInput(2);
                await AlphaStart(service, next);
                input = next;
            }

            using (var db = new SqliteRoomStore(dir.FullName))
            {
                var service = Alpha(db, (_, _) => throw new Exception("unexpected dispatch after restart"));
                var paused = await service.GetAsync(Operator, input.RoomId, None);
                Check(paused.State.State == PeerRoomState.Paused && paused.State.StateReason == PeerReasons.HostStopped &&
                    paused.State.Dispatched == 0 && paused.Events.All(e => e.Status != TurnStatus.Unknown),
                    "reopen between claims pauses without inventing an uncertain provider result");
            }
        }
        finally { dir.Delete(true); }
    }

    static async Task AlphaLateAndConfirmedStops()
    {
        var dir = FixtureDirectory.Create();
        try
        {
            using var db = new SqliteRoomStore(dir.FullName);
            var input = AlphaInput(2);
            var started = new TaskCompletionSource<PeerWork>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var service = Alpha(db, async (work, _) =>
            {
                started.SetResult(work);
                await release.Task;
                return Reply(work);
            });
            var room = await AlphaStart(service, input);
            var execution = service.StepAsync(Operator, input.RoomId, None);
            var work = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var claimed = await service.GetAsync(Operator, input.RoomId, None);
            var cancelled = await AlphaDo(service, claimed, AlphaRoomCommand.Cancel);
            Check(cancelled.State.State == PeerRoomState.Cancelled && cancelled.State.OpenClaim == work.Item.ItemId,
                "operator cancel is durable while the native claim is still draining");
            Refuses(() => service.PauseForHostStopAsync(None).GetAwaiter().GetResult(), ErrorCode.InvalidState,
                "graceful shutdown refuses to classify a live claim as recovered");
            var other = AlphaInput(2) with { Brief = "The second draft." };
            var second = await service.CreateAsync(Operator, other, other.RoomId, None);
            Refuses(() => AlphaDo(service, second, AlphaRoomCommand.Start).GetAwaiter().GetResult(), ErrorCode.HostBusy,
                "cancel alone cannot relinquish the slot while the claim is still draining");
            release.SetResult();
            await execution;
            cancelled = await service.GetAsync(Operator, room.Room.RoomId, None);
            Check(cancelled.State.OpenClaim is null && cancelled.State.Items[0].Status == TurnStatus.Cancelled &&
                cancelled.State.Items[0].Answer is null, "late result after cancel never enters transcript");

            // A new store instance owns new coordinator bindings and makes the distinction durable.
            db.Dispose();
            using var reopened = new SqliteRoomStore(dir.FullName);
            var first = new TaskCompletionSource<PeerWork>(TaskCreationOptions.RunContinuationsAsynchronously);
            var seen = new List<PeerWork>();
            var confirmed = Alpha(reopened, async (turn, ct) =>
            {
                seen.Add(turn);
                if (seen.Count == 1)
                {
                    first.SetResult(turn);
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }
                return Reply(turn);
            });
            await AlphaDo(confirmed, second, AlphaRoomCommand.Start);
            var active = confirmed.StepAsync(Operator, other.RoomId, None);
            await first.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var live = await confirmed.GetAsync(Operator, other.RoomId, None);
            await AlphaDo(confirmed, live, AlphaRoomCommand.Pause);
            await active;
            var paused = await confirmed.GetAsync(Operator, other.RoomId, None);
            Check(paused.State.State == PeerRoomState.Paused && paused.State.Items[0].State == PeerItemState.Queued &&
                paused.Events[^1].Reason == PeerReasons.Interrupted && !await confirmed.IsQuarantinedAsync(other.AccountIds[0], None),
                "confirmed stop requeues work without marking the account uncertain");
            await AlphaDo(confirmed, paused, AlphaRoomCommand.Resume);
            await confirmed.StepAsync(Operator, other.RoomId, None);
            Check(seen.Count == 2 && seen[0].Item.ItemId == seen[1].Item.ItemId && seen[0].ClaimToken != seen[1].ClaimToken,
                "explicit resume of a confirmed stop issues a fresh claim for the same item");
        }
        finally { dir.Delete(true); }
    }

    // #124: another process holds the database while a turn settles. The host stop writes the outcome when it is free again.
    static async Task AlphaRefusedSettlements()
    {
        var dir = FixtureDirectory.Create();
        try
        {
            using var db = new SqliteRoomStore(dir.FullName);
            var turns = new List<PeerWork>();
            using var host = new CancellationTokenSource();
            Func<CancellationToken, PeerOutcome> result = ct => { host.Cancel(); throw new OperationCanceledException(ct); };
            Task<PeerOutcome> Run(PeerWork work, CancellationToken ct)
            {
                turns.Add(work);
                return Task.FromResult(result(ct));
            }
            async Task Refused(AlphaRoomService alpha, Guid room, CancellationToken ct)
            {
                using var other = Raw(dir.FullName);
                var normal = result;
                // Writers wait 5 s. Readers do not, so the turn itself is not disturbed.
                result = token => { Sql(other, "BEGIN IMMEDIATE"); return normal(token); };
                try { await alpha.StepAsync(Operator, room, ct); Check(false, "a held database refuses the settlement"); }
                catch (ContractException e) when (e.Code == ErrorCode.Unavailable) { }
                result = normal;
            }

            var service = Alpha(db, Run);
            var input = AlphaInput(2);
            await AlphaStart(service, input);
            await Refused(service, input.RoomId, host.Token);
            var open = await service.GetAsync(Operator, input.RoomId, None);
            // An operator note between the refusal and the retry moves the room to a new version.
            await AlphaDo(service, open, AlphaRoomCommand.Steer, "A note while the settlement waits.");
            await service.PauseForHostStopAsync(None);
            await service.PauseForHostStopAsync(None);
            var stopped = await service.GetAsync(Operator, input.RoomId, None);
            Check(open.State.OpenClaim == turns[0].Item.ItemId && stopped.State is { State: PeerRoomState.Paused, StateReason: PeerReasons.HostStopped, OpenClaim: null } &&
                stopped.Events[open.Events.Length..].Select(e => (e.Kind, e.Reason)).SequenceEqual([(PeerEventKind.Steered, PeerReasons.Operator),
                    (PeerEventKind.Settled, PeerReasons.Interrupted), (PeerEventKind.Paused, PeerReasons.HostStopped)]) &&
                !await service.IsQuarantinedAsync(input.AccountIds[0], None),
                "a host stop writes a refused confirmed stop once, with its pause, after an operator note, and holds no account");
            db.Dispose();

            using var second = new SqliteRoomStore(dir.FullName);
            service = Alpha(second, Run);
            var reopened = await service.GetAsync(Operator, input.RoomId, None);
            result = _ => new(TurnStatus.Unknown, null, [], [], "runtime.cleanup_unverified");
            var resumed = await AlphaDo(service, reopened, AlphaRoomCommand.Resume);
            await Refused(service, input.RoomId, None);
            Check(reopened.Events.Length == stopped.Events.Length && turns.Count == 2 && turns[0].Item.ItemId == turns[1].Item.ItemId && turns[0].ClaimToken != turns[1].ClaimToken,
                "after that stop the next start recovers nothing, and Resume dispatches the same item under a fresh claim");
            open = await service.GetAsync(Operator, input.RoomId, None);
            await AlphaDo(service, open, AlphaRoomCommand.Cancel);
            var other = AlphaInput(2);
            var waiting = await service.CreateAsync(Operator, other with { Brief = "The next room." }, other.RoomId, None);
            Refuses(() => AlphaDo(service, waiting, AlphaRoomCommand.Start).GetAwaiter().GetResult(), ErrorCode.HostBusy, "a refused settlement keeps the slot");
            await service.SettlePendingAsync(None);
            var cancelled = await service.GetAsync(Operator, input.RoomId, None);
            Check(cancelled.State is { State: PeerRoomState.Cancelled, StateReason: PeerReasons.Operator, OpenClaim: null } &&
                cancelled.Events[^1] is { Kind: PeerEventKind.Settled, Status: TurnStatus.Unknown, Reason: "runtime.cleanup_unverified" } &&
                await service.GetHoldAsync(input.AccountIds[0], None) == TurnStatus.Unknown,
                "a refused Unknown is written as Unknown in a room cancelled meanwhile, and holds the account");
            Check((await AlphaDo(service, waiting, AlphaRoomCommand.Start)).State.State == PeerRoomState.Running, "the slot is free once the refused outcome is written");

            // A limit or a sign-in failure that came before the operator's pause holds the account.
            var next = other;
            foreach (var status in new[] { TurnStatus.UsageLimited, TurnStatus.AuthRequired })
            {
                result = _ => new(status, null, [], [], "provider.stop");
                await Refused(service, next.RoomId, None);
                await AlphaDo(service, await service.GetAsync(Operator, next.RoomId, None), AlphaRoomCommand.Pause);
                await service.SettlePendingAsync(None);
                var limited = await service.GetAsync(Operator, next.RoomId, None);
                Check(limited.State is { State: PeerRoomState.Paused, StateReason: PeerReasons.Operator, OpenClaim: null } &&
                    limited.Events[^1] is { Kind: PeerEventKind.Settled, Reason: "provider.stop" } settled && settled.Status == status &&
                    await service.GetHoldAsync(next.AccountIds[0], None) == status, $"a refused {status} is written as itself after an operator pause, and holds the account");
                await AlphaDo(service, limited, AlphaRoomCommand.Cancel);
                next = AlphaInput(2);
                await AlphaStart(service, next);
            }
        }
        finally { dir.Delete(true); }
    }

    sealed class AlphaClock : TimeProvider
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        internal TimeSpan? AfterNextRead;
        public override DateTimeOffset GetUtcNow()
        {
            var read = now;
            if (AfterNextRead is { } by) { AfterNextRead = null; Advance(by); }
            return read;
        }
        internal void Advance(TimeSpan by) => now += by;
    }

    // A room whose work is done ends at the next step. The host can stop, or end, before that step. The room then ends at the
    // stop or at the next start. It is not paused: the operator could only cancel it once its deadline has passed.
    static async Task AlphaStopsOfFinishedRooms()
    {
        var clock = new AlphaClock();
        const int turns = 4;
        async Task Finish(AlphaRoomService service, Guid room, int count = turns)
        {
            for (int i = 0; i < count; i++) Check(await service.StepAsync(Operator, room, None), $"turn {i + 1} is dispatched");
        }
        AlphaRoomService? paused = null;
        AlphaRoomService Service(SqliteRoomStore db, Func<PeerWork, CancellationToken, Task<PeerOutcome>>? run = null,
            Func<AlphaRoomCreate, PeerState, PeerSchedule?>? schedule = null) => paused = new(db, new AllowAlpha(), (_, config) =>
                config.Participants.Select(p => new AlphaSeat(p.AgentId, run ?? ((work, _) => Task.FromResult(Reply(work))))), _ => false, clock, schedule);

        // before runs in the first host. Without a stop, only the next start can record anything.
        async Task Ends(string row, Func<AlphaRoomService, Guid, Task> before, PeerRoomState state, string reason, int adds = 1,
            Func<PeerWork, CancellationToken, Task<PeerOutcome>>? run = null, Func<AlphaRoomCreate, PeerState, PeerSchedule?>? schedule = null)
        {
            foreach (bool stops in new[] { true, false })
            {
                var dir = FixtureDirectory.Create();
                try
                {
                    var input = AlphaInput(2);
                    string name = $"{row}, {(stops ? "host stop" : "next start after the process ended")}";
                    int length;
                    using (var db = new SqliteRoomStore(dir.FullName, clock))
                    {
                        var service = Service(db, run, schedule);
                        await AlphaStart(service, input);
                        await before(service, input.RoomId);
                        length = (await service.GetAsync(Operator, input.RoomId, None)).Events.Length;
                        if (stops) { await service.PauseForHostStopAsync(None); await service.PauseForHostStopAsync(None); }
                    }
                    using (var db = new SqliteRoomStore(dir.FullName, clock))
                    {
                        var service = Service(db, (_, _) => throw new InvalidOperationException("unexpected dispatch"), schedule);
                        await service.RecoverAsync(None);
                        var room = await service.GetAsync(Operator, input.RoomId, None);
                        Check(room.State.State == state && room.State.StateReason == reason && room.State.OpenClaim is null &&
                            room.Events.Length == length + adds, $"{name}: the room is {state} with {reason}, recorded once ({room.State.State}, {room.State.StateReason}, {room.Events.Length - length})");
                        if (room.State.State != PeerRoomState.Completed) continue;
                        Check(!await service.StepAsync(Operator, input.RoomId, None) &&
                            (await AlphaStart(service, AlphaInput(2))).State.State == PeerRoomState.Running, $"{name}: another room can start");
                    }
                }
                finally { dir.Delete(true); }
            }
        }

        await Ends("finished room", (service, room) => Finish(service, room), PeerRoomState.Completed, PeerReasons.Quiescent);
        await Ends("room without its synthesis", (service, room) => Finish(service, room, turns - 1), PeerRoomState.Paused, PeerReasons.HostStopped);
        await Ends("finished room past its deadline", async (service, room) => { await Finish(service, room); clock.Advance(TimeSpan.FromHours(1)); },
            PeerRoomState.Completed, PeerReasons.Deadline);
        await Ends("unfinished room past its deadline", async (service, room) => { await Finish(service, room, 1); clock.Advance(TimeSpan.FromHours(1)); },
            PeerRoomState.Completed, PeerReasons.Deadline);
        // A turn that failed paused the room when it was written. A host stop or a start leaves that as it is.
        await Ends("room whose last turn failed", (service, room) => Finish(service, room), PeerRoomState.Paused, PeerReasons.TurnFailed, adds: 0,
            run: (work, _) => Task.FromResult(work.Item.Kind == PeerWorkKind.Synthesis ? new(TurnStatus.Failed, null, [], [], "provider.stop") : Reply(work)));
        await Ends("room whose first turn ran out of time", (service, room) => Finish(service, room, 1), PeerRoomState.Paused, PeerReasons.TimedOut, adds: 0,
            run: (_, _) => Task.FromResult(new PeerOutcome(TurnStatus.TimedOut, null, [], [], "turn.timed_out")));

        // Every attempt that the budget allows was stopped, and its item is queued again.
        CancellationTokenSource? host = null;
        await Ends("room with a spent work budget", async (service, room) =>
        {
            for (int i = 0; i < AlphaInput(2).Budget.MaxWorkItems; i++)
            {
                host = new();
                await service.StepAsync(Operator, room, host.Token);
                await AlphaDo(service, await service.GetAsync(Operator, room, None), AlphaRoomCommand.Resume);
            }
        }, PeerRoomState.Completed, PeerReasons.Budget, run: (_, ct) => { host!.Cancel(); return Task.FromCanceled<PeerOutcome>(ct); });

        // The host stops during the synthesis, and the agent answers all the same. That answer is discarded, so the room is not finished.
        await Ends("room whose synthesis came after the stop", async (service, room) =>
        {
            await Finish(service, room, turns - 1);
            host = new();
            await service.StepAsync(Operator, room, host.Token);
            var late = await service.GetAsync(Operator, room, None);
            Check(late.Events[^2..].Select(e => (e.Kind, e.Status, e.Reason)).SequenceEqual([(PeerEventKind.Settled, TurnStatus.Cancelled, PeerReasons.InterruptedLate),
                (PeerEventKind.Paused, null, PeerReasons.HostStopped)]), "an answer that comes after the host stop is discarded, and the room is paused with it");
        }, PeerRoomState.Paused, PeerReasons.HostStopped, adds: 0,
            run: (work, _) => { if (work.Item.Kind == PeerWorkKind.Synthesis) host!.Cancel(); return Task.FromResult(Reply(work)); });

        // The deadline passes while the host is stopping a turn. A pause would leave only Cancel, so the room is over, whatever
        // the agent does and whenever its answer is written.
        foreach (var (agent, reason, run) in new (string, string, Func<PeerWork, CancellationToken, Task<PeerOutcome>>)[]
        {
            ("confirms the stop after the deadline", PeerReasons.Interrupted, (_, ct) => { clock.Advance(TimeSpan.FromHours(1)); return Task.FromCanceled<PeerOutcome>(ct); }),
            ("answers after the deadline", PeerReasons.LateSettlement, (work, _) => { clock.Advance(TimeSpan.FromHours(1)); return Task.FromResult(Reply(work)); }),
            ("answers after the deadline, before the clock is set back,", PeerReasons.LateSettlement, (work, _) =>
            {
                clock.Advance(TimeSpan.FromHours(1));
                clock.AfterNextRead = TimeSpan.FromHours(-1);
                return Task.FromResult(Reply(work));
            }),
            ("answers just before the deadline", PeerReasons.InterruptedLate, (work, _) => { clock.AfterNextRead = TimeSpan.FromHours(1); return Task.FromResult(Reply(work)); }),
        })
        {
            await Ends("room whose agent " + agent, async (service, room) =>
            {
                host = null;
                await Finish(service, room, 1);
                host = new();
                await service.StepAsync(Operator, room, host.Token);
                var ended = await service.GetAsync(Operator, room, None);
                Check(ended.Events[^2..].Select(e => (e.Kind, e.Reason)).SequenceEqual([(PeerEventKind.Settled, reason), (PeerEventKind.Stopped, PeerReasons.Deadline)]) &&
                    ended.Events[^2].Answer is null, $"a room whose agent {agent} ends with that turn ({ended.Events[^2].Reason}, {ended.Events[^1].Kind}, {ended.Events[^1].Reason})");
            }, PeerRoomState.Completed, PeerReasons.Deadline, adds: 0,
                run: (work, ct) => { if (host is null) return Task.FromResult(Reply(work)); host.Cancel(); return run(work, ct); });
        }

        // The operator paused the room during that turn. Their pause stands, also after the deadline.
        await Ends("room that the operator paused during its last turn", async (service, room) =>
        {
            host = new();
            await service.StepAsync(Operator, room, host.Token);
            Check((await service.GetAsync(Operator, room, None)).Events[^1] is { Kind: PeerEventKind.Settled, Reason: PeerReasons.Interrupted },
                "a turn that an operator's pause and the host stop both ended adds nothing after its settlement");
        }, PeerRoomState.Paused, PeerReasons.Operator, adds: 0, run: async (work, ct) =>
        {
            await AlphaDo(paused!, await paused!.GetAsync(Operator, work.RoomId, None), AlphaRoomCommand.Pause);
            host!.Cancel();
            clock.Advance(TimeSpan.FromHours(1));
            return await Task.FromCanceled<PeerOutcome>(ct.IsCancellationRequested ? ct : new(true));
        });

        // A schedule that cannot read the room must not keep the host from stopping or starting.
        await Ends("room with an unreadable schedule", (service, room) => Finish(service, room, 2), PeerRoomState.Paused, PeerReasons.HostStopped,
            schedule: (_, _) => throw new IndexOutOfRangeException("fixed fixture"));

        // What the operator did after the last turn stands.
        foreach (var command in new[] { AlphaRoomCommand.Pause, AlphaRoomCommand.Cancel })
            await Ends($"finished room with an operator {command}", async (service, room) =>
            {
                await Finish(service, room);
                await AlphaDo(service, await service.GetAsync(Operator, room, None), command);
            }, command == AlphaRoomCommand.Pause ? PeerRoomState.Paused : PeerRoomState.Cancelled, PeerReasons.Operator, adds: 0);
        var folder = FixtureDirectory.Create();
        try
        {
            using var db = new SqliteRoomStore(folder.FullName, clock);
            var service = Service(db);
            var input = AlphaInput(2);
            await AlphaStart(service, input);
            await Finish(service, input.RoomId);
            var seen = await service.GetAsync(Operator, input.RoomId, None);
            await service.PauseForHostStopAsync(None);
            foreach (var command in new[] { AlphaRoomCommand.Pause, AlphaRoomCommand.Cancel })
                Refuses(() => AlphaDo(service, seen, command).GetAwaiter().GetResult(), ErrorCode.StaleVersion, $"an operator {command} that comes just after the stop of a finished room is refused");
            Check((await service.GetAsync(Operator, input.RoomId, None)).State is { State: PeerRoomState.Completed, StateReason: PeerReasons.Quiescent }, "that room stays completed");
        }
        finally { folder.Delete(true); }
    }

    // A turn that ends without an answer pauses its room in the same write, wherever it stands in the plan. The room must not go
    // on to a turn that the host would refuse, and must not finish as if the discussion were complete.
    static async Task AlphaUnsuccessfulTurns()
    {
        foreach (var (status, reason) in new[] { (TurnStatus.Failed, PeerReasons.TurnFailed), (TurnStatus.TimedOut, PeerReasons.TimedOut),
            // Nobody asked this agent to stop, so its turn did not end as it should.
            (TurnStatus.Cancelled, PeerReasons.TurnFailed), (TurnStatus.AuthRequired, PeerReasons.AuthRequired),
            (TurnStatus.UsageLimited, PeerReasons.UsageLimited), (TurnStatus.Denied, PeerReasons.DispatchDenied), (TurnStatus.Unknown, PeerReasons.TurnUnknown) })
            foreach (int at in new[] { 0, 1, 2, 3 })
            {
                var dir = FixtureDirectory.Create();
                try
                {
                    string name = $"turn {at + 1} of 4 that ends {status}";
                    int calls = 0;
                    using var db = new SqliteRoomStore(dir.FullName);
                    var service = Alpha(db, (work, _) => Task.FromResult(calls++ == at ? new(status, null, [], [], "fixture.stop") : Reply(work)));
                    var input = AlphaInput(2);
                    await AlphaStart(service, input);
                    for (int i = 0; i <= at; i++) Check(await service.StepAsync(Operator, input.RoomId, None), $"{name}: turn {i + 1} is dispatched");
                    var stopped = await service.GetAsync(Operator, input.RoomId, None);
                    Check(stopped.State is { State: PeerRoomState.Paused, OpenClaim: null } && stopped.State.StateReason == reason &&
                        stopped.Events[^2] is { Kind: PeerEventKind.Settled, Reason: "fixture.stop", Answer: null } settled && settled.Status == status &&
                        stopped.Events[^1].Kind == PeerEventKind.Paused, $"{name}: the room is paused with {reason} in the write that settles it ({stopped.State.State}, {stopped.State.StateReason})");
                    Check(!await service.StepAsync(Operator, input.RoomId, None) && calls == at + 1 &&
                        (await service.GetAsync(Operator, input.RoomId, None)).Events.Length == stopped.Events.Length, $"{name}: no other turn is dispatched and nothing is added");
                    Check((await AlphaDo(service, stopped, AlphaRoomCommand.Cancel)).State.State == PeerRoomState.Cancelled &&
                        (await AlphaStart(service, AlphaInput(2))).State.State == PeerRoomState.Running, $"{name}: once the room is cancelled, another room can start");
                }
                finally { dir.Delete(true); }
            }

        // The host's own check broke before the agent was asked. The record must not say that the provider failed.
        var faulted = FixtureDirectory.Create();
        try
        {
            using var db = new SqliteRoomStore(faulted.FullName);
            int calls = 0;
            var service = new AlphaRoomService(db, new BrokenAlpha(), (_, config) => config.Participants.Select(p => new AlphaSeat(p.AgentId, (work, _) =>
            {
                calls++;
                return Task.FromResult(Reply(work));
            })), _ => false);
            var input = AlphaInput(2);
            await AlphaStart(service, input);
            await service.StepAsync(Operator, input.RoomId, None);
            var room = await service.GetAsync(Operator, input.RoomId, None);
            Check(calls == 0 && room.Events[^2] is { Status: TurnStatus.Failed, Reason: PeerReasons.CheckFailed } && room.State is
                { State: PeerRoomState.Paused, StateReason: PeerReasons.TurnFailed }, "a policy that breaks fails the turn as the host's own fault, and asks no agent");
        }
        finally { faulted.Delete(true); }

        // The time limit of the room ran out during the turn. The room is over then, as before. The clock can be far past it while the
        // turn's timers still wait, because they leave out the time that a computer sleeps. The step must not wait for them.
        foreach (var status in new[] { TurnStatus.Failed, TurnStatus.TimedOut, TurnStatus.Cancelled })
        {
            var clock = new AlphaClock();
            var folder = FixtureDirectory.Create();
            try
            {
                using var db = new SqliteRoomStore(folder.FullName, clock);
                var service = new AlphaRoomService(db, new AllowAlpha(), (_, config) => config.Participants.Select(p => new AlphaSeat(p.AgentId, (_, _) =>
                {
                    clock.Advance(TimeSpan.FromHours(1));
                    return Task.FromResult(new PeerOutcome(status, null, [], [], "fixture.stop"));
                })), _ => false, clock);
                var input = AlphaInput(2);
                await AlphaStart(service, input);
                await service.StepAsync(Operator, input.RoomId, None).WaitAsync(TimeSpan.FromSeconds(20));
                Check(!await service.StepAsync(Operator, input.RoomId, None) && (await service.GetAsync(Operator, input.RoomId, None)).State is
                    { State: PeerRoomState.Completed, StateReason: PeerReasons.Deadline }, $"a room whose time ran out during a turn that ended {status} ends at its deadline, at once");
            }
            finally { folder.Delete(true); }
        }
    }

    static async Task AlphaCommandBoundaries()
    {
        var dir = FixtureDirectory.Create();
        try
        {
            using var db = new SqliteRoomStore(dir.FullName);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int preflight = 0;
            var service = new AlphaRoomService(db, new AllowAlpha(), (_, config) =>
                config.Participants.Select(p => new AlphaSeat(p.AgentId, (work, _) => Task.FromResult(Reply(work)))),
                _ => false, authorizeStart: async (_, _, ct) =>
                {
                    if (Interlocked.Increment(ref preflight) != 1) return;
                    entered.SetResult();
                    await release.Task.WaitAsync(ct);
                });
            var input = AlphaInput(2) with { Brief = "A concurrent draft." };
            var alternate = AlphaInput(2) with { Brief = "A competing draft." };
            var draft = await service.CreateAsync(Operator, input, input.RoomId, None);
            var competitor = await service.CreateAsync(Operator, alternate, alternate.RoomId, None);
            Refuses(() => AlphaDo(service, draft, AlphaRoomCommand.EditBrief, new string('界', 1366)).GetAwaiter().GetResult(), ErrorCode.TooLarge,
                "brief limits are enforced on UTF-8 input bytes");
            Refuses(() => AlphaDo(service, draft, AlphaRoomCommand.EditBrief, new string((char)0xD800, 1)).GetAwaiter().GetResult(), ErrorCode.InvalidInput,
                "invalid Unicode cannot be normalized into a different persisted brief");

            var key = Guid.NewGuid();
            var start = AlphaDo(service, draft, AlphaRoomCommand.Start, key: key);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var duplicate = AlphaDo(service, draft, AlphaRoomCommand.Start, key: key);
            var raced = AlphaDo(service, competitor, AlphaRoomCommand.Start);
            release.SetResult();
            var running = await start;
            var replay = await duplicate;
            Check(running.State.Version == replay.State.Version && preflight == 1, "simultaneous Start replay shares one preflight and receipt");
            Refuses(() => raced.GetAwaiter().GetResult(), ErrorCode.HostBusy, "concurrent Start of another room loses the sole slot");
            Refuses(() => AlphaDo(service, draft, AlphaRoomCommand.Cancel, key: key).GetAwaiter().GetResult(), ErrorCode.Conflict,
                "old revision with an acknowledged key and changed command conflicts");

            for (int i = 0; i < 32; i++) running = await AlphaDo(service, running, AlphaRoomCommand.Steer, $"Bounded steering {i}.");
            Refuses(() => AlphaDo(service, running, AlphaRoomCommand.Steer, "Too many notes.").GetAwaiter().GetResult(), ErrorCode.TooLarge,
                "the note quota reserves space for room controls and settlement");
            for (int i = 0; i < 96; i++) running = await AlphaDo(service, running, i % 2 == 0 ? AlphaRoomCommand.Pause : AlphaRoomCommand.Resume);
            Refuses(() => AlphaDo(service, running, AlphaRoomCommand.Pause).GetAwaiter().GetResult(), ErrorCode.TooLarge,
                "the operator control quota reserves space for host pause and cancel");
            await service.PauseForHostStopAsync(None);
            var paused = await service.GetAsync(Operator, input.RoomId, None);
            Check(paused.State.State == PeerRoomState.Paused && paused.State.StateReason == PeerReasons.HostStopped,
                "graceful shutdown records a host pause even at both operator limits");
            var ended = await AlphaDo(service, paused, AlphaRoomCommand.Cancel);
            Check(ended.State.State == PeerRoomState.Cancelled, "a flooded room remains cancellable");
            Check((await AlphaDo(service, competitor, AlphaRoomCommand.Start)).State.State == PeerRoomState.Running,
                "cancel releases the sole slot even after note and control limits");
        }
        finally { dir.Delete(true); }
    }

    sealed class AlphaSeat(Guid id, Func<PeerWork, CancellationToken, Task<PeerOutcome>> run) : IPeerAgent
    {
        public Guid AgentId => id;
        public Task<PeerOutcome> RunAsync(PeerWork work, CancellationToken cancellation) => run(work, cancellation);
    }

    sealed class BrokenAlpha : IPeerPolicy
    {
        public ImmutableArray<string> Effective(Guid roomId, Guid agentId) => [];
        public bool AuthorizeDispatch(Guid roomId, Guid agentId, WorkItem item, ImmutableArray<string> effective) => throw new InvalidOperationException("fixed fixture");
        public bool AuthorizeDelegation(Guid roomId, Guid delegator, Guid delegatee, ImmutableArray<string> delegated) => false;
    }

    sealed class AllowAlpha : IPeerPolicy
    {
        public ImmutableArray<string> Effective(Guid roomId, Guid agentId) => [];
        public bool AuthorizeDispatch(Guid roomId, Guid agentId, WorkItem item, ImmutableArray<string> effective) => true;
        public bool AuthorizeDelegation(Guid roomId, Guid delegator, Guid delegatee, ImmutableArray<string> delegated) => false;
    }
}
