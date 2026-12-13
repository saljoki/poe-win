using System.Collections.Immutable;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Poe.Collaboration.Store;
using Poe.Contracts;

internal static partial class Program
{
    static readonly CancellationToken None = default;
    static readonly Caller Operator = new(Guid.NewGuid());
    static readonly Participant Author = new(Guid.Parse("10000000-0000-4000-8000-000000000001"), "author");
    static readonly Participant Critic = new(Guid.Parse("10000000-0000-4000-8000-000000000002"), "critic");
    static readonly Guid CrashTurn = Guid.Parse("20000000-0000-4000-8000-000000000001");
    static int passed;
    static void Check(bool value, string name)
    {
        if (!value) throw new Exception("FAIL " + name);
        Console.WriteLine("PASS " + name); passed++;
    }
    static void Refuses(Action action, ErrorCode expected, string name)
    {
        try { action(); } catch (ContractException e) when (e.Code == expected) { Check(true, name); return; }
        catch (Exception e) { throw new Exception("FAIL " + name + " received " + e.GetType().Name, e); }
        throw new Exception("FAIL " + name + " did not refuse " + expected);
    }
    static CreateRoom Input() => new(Guid.NewGuid(), null, "fixture room", RoomMode.Roundtable, [Author, Critic], RoomLimits.Pilot, Classification.NonSensitive);
    static Room Proposal() => new(Guid.NewGuid(), null, "fixture", RoomMode.Roundtable, RoomState.Draft, 1, DateTimeOffset.UnixEpoch, [Author, Critic],
        RoomLimits.Pilot, Classification.NonSensitive, "fixture-v1", Visibility.Room, [Guid.NewGuid()]);
    static Room Create(IRoomStore db) => db.CreateAsync(Operator, Input(), Proposal(), None).Result;
    static MutationIdentity Identity<T>(Guid key, string op, T command) where T : IContract =>
        new(Operator.ActorId, key, op, Convert.ToHexStringLower(SHA256.HashData(Wire.Encode(command))));
    static Room Append(IRoomStore db, Room room, string op, params EventWrite[] writes)
    {
        var cmd = new RoomCommand(room.Version, Guid.NewGuid());
        return db.AppendAsync(room.RoomId, room.Version, Identity(cmd.IdempotencyKey, op, cmd), [.. writes], None).Result;
    }
    // System transitions (contract 2.3) are written by the system actor, as the engine's TurnPump does.
    static Room SystemAppend(IRoomStore db, Room room, string op, params EventWrite[] writes)
    {
        var cmd = new RoomCommand(room.Version, Guid.NewGuid());
        return db.AppendAsync(room.RoomId, room.Version, Identity(cmd.IdempotencyKey, op, cmd) with { ActorId = Message.SystemSenderId }, [.. writes], None).Result;
    }
    static MessageWrite Text(string text) => new(Guid.NewGuid(), SenderKind.Operator, Operator.ActorId, [], MessageKind.Proposal, null, null, text, [], "fixture", Visibility.Room);
    static Room Start(IRoomStore db, Room room) => Append(db, room, "start", new StateWrite(RoomState.Running, RoomReasons.OperatorStart));
    static Room FreshRunning(IRoomStore db) => Start(db, Append(db, Create(db), "post", Text("brief")));
    static TurnRequest Request(Room r, Guid? id = null) => new(r.RoomId, id ?? Guid.NewGuid(), Author.AgentId, 1, TurnPurpose.InitialAssessment, r.Mode,
        Author.Role, new([], false, null), DateTimeOffset.UtcNow.AddMinutes(8), []);
    static MessageWrite Answer(TurnRequest t, string text) => new(Guid.NewGuid(), SenderKind.Agent, t.AgentId, [], MessageKind.Proposal, null, t.TurnId, text, [], "fixture", Visibility.Room);
    static TurnResult Success(string text) => new(TurnStatus.Success, text, new(12, 3), null, []);
    static Page<RoomEvent> Events(IRoomStore db, Room room) => db.ReadAsync(room.RoomId, 0, 100, None).Result;
    internal static SqliteConnection Raw(string path)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(path, "rooms.sqlite"), Pooling = false, DefaultTimeout = 1 }.ToString());
        db.Open(); return db;
    }
    static void Sql(SqliteConnection db, string sql, SqliteTransaction? tx = null, params object[] args)
    {
        using var c = db.CreateCommand(); c.CommandText = sql; c.Transaction = tx;
        for (int i = 0; i < args.Length; i++) c.Parameters.AddWithValue("$" + (i + 1), args[i]); c.ExecuteNonQuery();
    }
    static void Immutable(string path, string sql, string name)
    {
        using var raw = Raw(path);
        try { Sql(raw, sql); } catch (SqliteException e) when (e.SqliteErrorCode == 19) { Check(true, name); return; }
        throw new Exception("FAIL " + name + " allowed a rewrite");
    }
    static int Main(string[] args)
    {
        if (args is ["--crash-fixture", var path, var stage]) return CrashChild(path, stage);
        if (args is ["--crash-repeat", var n]) return int.TryParse(n, out var count) && count > 0 ? CrashRepeat(count) : 2;
        if (args is ["--alpha-only"]) { VerifyAlphaRooms().GetAwaiter().GetResult(); return 0; }
        if (args.Length != 0) return 2;
        VerifyAlphaRooms().GetAwaiter().GetResult();
        VerifyActiveTurnLookup();
        var dir = FixtureDirectory.Create();
        try
        {
            // The store's fixed instant and every expiry compared against it come from this one value (#68).
            var instant = DateTimeOffset.UtcNow;
            using (var db = new SqliteRoomStore(dir.FullName, new FixedClock(instant)))
            {
                Refuses(() => { using var other = new SqliteRoomStore(dir.FullName); }, ErrorCode.Unavailable, "a live host excludes a second recovery owner");
                Check(Directory.EnumerateFiles(dir.FullName).Any(f => Path.GetFileName(f) == "rooms.sqlite"), "dedicated Rooms database created");
                var create = Input(); var proposed = Proposal(); var room = db.CreateAsync(Operator, create, proposed, None).Result;
                var original = room;
                Check(room.RoomId == proposed.RoomId && room.CreatedUtc > proposed.CreatedUtc && room.State == RoomState.Draft && room.Version == 1, "store assigns UTC, initial version and Draft");
                Refuses(() => Start(db, room), ErrorCode.InvalidState, "empty draft cannot start");
                Refuses(() => db.ClaimAsync(Request(room), room.Version, None), ErrorCode.InvalidState, "new claim on Draft is refused");
                var replayCmd = new PostMessage(1, Guid.NewGuid(), [], MessageKind.Proposal, null, "hello");
                var replayMutation = Identity(replayCmd.IdempotencyKey, "post", replayCmd);
                room = db.AppendAsync(room.RoomId, 1, replayMutation, [Text("hello")], None).Result;
                var other = db.CreateAsync(Operator, create, Proposal(), None).Result;
                Check(other.RoomId == room.RoomId && other.CreatedUtc == original.CreatedUtc && other.Version == 1, "create replay ignores replacement proposed ID and returns original acknowledgement");
                Refuses(() => db.CreateAsync(Operator, create with { Title = "changed" }, Proposal(), None), ErrorCode.Conflict, "create receipt binds canonical command");
                var anotherActor = db.CreateAsync(new(Guid.NewGuid()), create, Proposal(), None).Result;
                Check(anotherActor.RoomId != room.RoomId, "create receipt scoped to authenticated actor");
                room = Start(db, room);
                Check(db.AppendAsync(room.RoomId, 1, replayMutation, [], None).Result.Version == 2, "identical append replay returns original acknowledgement before event and version checks");
                Refuses(() => db.AppendAsync(room.RoomId, 1, replayMutation with { Operation = "other" }, [], None), ErrorCode.Conflict, "changed operation conflicts before checking stale version");
                Refuses(() => db.AppendAsync(room.RoomId, 1, replayMutation with { IdempotencyKey = Guid.NewGuid() }, [], None), ErrorCode.StaleVersion, "uncached stale retry checks version before derived events");
                var waiting = Append(db, anotherActor, "post", Text("other room"));
                Refuses(() => Start(db, waiting), ErrorCode.HostBusy, "second start refused in same write transaction");
                var all = db.ListAsync(null, 100, None).Result.Items;
                Check(all.Length == 2 && all.Select(r => r.RoomId.ToString("D")).SequenceEqual(all.Select(r => r.RoomId.ToString("D")).Order(StringComparer.Ordinal)) &&
                    db.ListAsync(all[0].RoomId, 1, None).Result.Items.Single().RoomId == all[1].RoomId, "room inventory uses exclusive canonical UUID cursor");
                var unchanged = room;
                using var gate = new ManualResetEventSlim(false);
                Task<bool> Race(string msg) => Task.Run(() =>
                {
                    gate.Wait(); try { Append(db, unchanged, "post", Text(msg)); return true; }
                    catch (ContractException e) when (e.Code == ErrorCode.StaleVersion) { return false; }
                });
                var racers = new[] { Race("first"), Race("second") }; gate.Set();
                Check(Task.WhenAll(racers).Result.Count(x => x) == 1, "concurrent writers with matching prior version commit exactly one");
                room = db.GetAsync(room.RoomId, None).Result;
                var events = Events(db, room);
                Check(events.Items.Select(x => x.Sequence).SequenceEqual(Enumerable.Range(1, (int)room.Version).Select(n => (long)n)) &&
                    events.Items.All(x => x.RoomId == room.RoomId), "immutable event sequences remain contiguous and room-local");
                Check(db.ReadAsync(room.RoomId, 1, 1, None).Result.Items.Single().Sequence == 2, "event page uses an exclusive cursor and bound");
                Refuses(() => db.ReadAsync(room.RoomId, 0, 101, None), ErrorCode.InvalidInput, "invalid page size refused");
                var bad = Text("wrong owner") with { SenderId = Guid.NewGuid() };
                Refuses(() => Append(db, room, "post", Text("rolled back"), bad), ErrorCode.Denied, "bad second append rolls back the batch");
                Check(db.GetAsync(room.RoomId, None).Result.Version == room.Version, "failed batch exposes no prefix");
                Refuses(() => Append(db, room, "post", Text("secret") with { RecipientIds = [Guid.NewGuid()], Visibility = Visibility.Recipients }),
                    ErrorCode.InvalidInput, "nonparticipant directed message is refused");
                var otherMessage = Events(db, waiting).Items.Last().Message!.MessageId;
                Refuses(() => Append(db, room, "post", Text("cross room") with { ReplyTo = otherMessage }),
                    ErrorCode.InvalidInput, "reply target in another room is refused");
                var req = Request(room);
                Refuses(() => db.ClaimAsync(req with { Role = Critic.Role }, room.Version, None), ErrorCode.Denied, "claim cannot borrow another role");
                Refuses(() => db.ClaimAsync(req with { Mode = RoomMode.Debate }, room.Version, None), ErrorCode.Denied, "claim cannot change the room mode");
                Refuses(() => db.ClaimAsync(req, room.Version - 1, None), ErrorCode.StaleVersion, "claim compares expected version");
                var claim = db.ClaimAsync(req, room.Version, None).Result; room = claim.Room;
                Check(claim.Disposition == ClaimDisposition.Acquired && db.ClaimAsync(req, room.Version - 1, None).Result.Disposition == ClaimDisposition.InProgress, "turn claim authorizes only first dispatch");
                Refuses(() => db.ClaimAsync(Request(room), room.Version, None), ErrorCode.InvalidState, "only one pending turn per room");
                Refuses(() => db.ClaimAsync(req with { Round = 2, Purpose = TurnPurpose.PeerReply }, room.Version, None), ErrorCode.Conflict, "changed claim content cannot replay key");
                room = Append(db, room, "post", Text("operator update during turn"));
                var msg = Answer(req, "reply"); var result = Success("reply");
                Refuses(() => db.CompleteAsync(room.RoomId, req.TurnId, result, null, None), ErrorCode.InvalidInput, "successful claim cannot lose its answer");
                Refuses(() => db.CompleteAsync(room.RoomId, req.TurnId, new(TurnStatus.Denied,null,null,null,[]), msg, None),
                    ErrorCode.InvalidInput, "unsuccessful claim cannot publish an answer");
                Refuses(() => db.CompleteAsync(room.RoomId, req.TurnId, result, msg with { SenderId=Critic.AgentId }, None),
                    ErrorCode.InvalidInput, "only the claimed participant can send its completion");
                room = db.CompleteAsync(room.RoomId, req.TurnId, result, msg, None).Result;
                Check(Events(db, room).Items.Count(e => e.Message?.Content == "reply") == 1 &&
                    Events(db, room).Items.Last().Turn?.Usage == result.Usage, "completion using claim survives unrelated version advance");
                var later = Append(db, room, "post", Text("later"));
                Check(db.CompleteAsync(room.RoomId, req.TurnId, result, msg, None).Result.Version == room.Version &&
                    db.GetAsync(room.RoomId, None).Result.Version == later.Version, "identical completion returns original ack exactly once");
                Refuses(() => db.CompleteAsync(room.RoomId, req.TurnId, Success("different"), null, None), ErrorCode.Conflict, "different second completion conflicts");
                Immutable(dir.FullName, "UPDATE events SET data=x'00'", "event update refused");
                Immutable(dir.FullName, "DELETE FROM events", "event delete refused");
                Immutable(dir.FullName, "INSERT OR REPLACE INTO events SELECT * FROM events LIMIT 1", "event replacement refused");
                VerifyEffects(db, dir.FullName, later, instant);
                VerifyDecisionLifecycle(db, dir.FullName, instant);
                VerifyLate(db, dir.FullName);
                VerifyLateUnknown(db);
                VerifyBytesAndExport(db);
                Refuses(() => db.CreateAsync(Operator, null!, Proposal(), None), ErrorCode.InvalidInput, "null create input refused with contract error");
                VerifyBrief(db);
                using var raw = Raw(dir.FullName); using var busy = raw.BeginTransaction();
                Refuses(() => Create(db), ErrorCode.Unavailable, "busy database maps to typed Unavailable"); busy.Rollback();
            }
            AmendmentPauses();
            SystemReasonWriters();
            ReopenWaitTests();
            CrashTests();
            FormatTests();
            BackupRestore.Run(FreshRunning, (db, room, op, writes) =>
            {
                var cmd = new RoomCommand(room.Version, Guid.NewGuid());
                var mutation = Identity(cmd.IdempotencyKey, op, cmd);
                return (db.AppendAsync(room.RoomId, room.Version, mutation, [.. writes], None).Result, mutation);
            }, r => Request(r), Answer, Text, Check);
            UpgradeFormatOne();
            FixtureAdmissions();
            AdmissionGuardChecks();
            FixtureConcurrencyRecovery();
            FixtureScheduleChecks();
            SerialServiceUsesOneSlot();
            ConcurrencyEngineChecks.Run(Check).GetAwaiter().GetResult();
        }
        finally { dir.Delete(true); }
        Console.WriteLine($"{passed} store checks passed"); return 0;
    }
    static void UpgradeFormatOne()
    {
        var directory=FixtureDirectory.Create();
        try
        {
            Room room;
            ActionDecision pending;
            using (var db=new SqliteRoomStore(directory.FullName))
            {
                room=FreshRunning(db);
                var turn=Request(room);
                room=db.ClaimAsync(turn,room.Version,None).Result.Room;
                var tool=new ToolRequest("fixture.read",room.RoomId,Author.AgentId,turn.TurnId,ImmutableDictionary<string,string>.Empty,ToolEffect.Read,Guid.NewGuid());
                pending=new(Guid.NewGuid(),room.RoomId,turn.TurnId,tool.IdempotencyKey,tool.ComputeDigest(),room.PolicyVersion,
                    room.Version,Operator.ActorId,DateTimeOffset.UtcNow.AddHours(1),PolicyDecision.WaitingApproval);
                room=db.RecordDecisionAsync(pending,None).Result;
            }
            // Format 1 contains the original decision, its immutable event and the request-key foreign key.
            using(var legacy=Raw(directory.FullName))
                Sql(legacy,"DROP VIEW decision_history; DROP TABLE decision_resolutions; PRAGMA user_version=1");
            using var upgraded=new SqliteRoomStore(directory.FullName);
            Check(upgraded.FindDecisionAsync(room.RoomId,pending.IdempotencyKey,None).Result==pending &&
                upgraded.GetAsync(room.RoomId,None).Result.Version==room.Version,"format 1 upgrade preserves pending decision and room version");
            var final=pending with {DecisionId=Guid.NewGuid(),Decision=PolicyDecision.Denied,ExpectedRoomVersion=room.Version};
            Check(upgraded.RecordDecisionAsync(final,None).Result.Version==room.Version+1 &&
                upgraded.RecordDecisionAsync(pending,None).Result.Version==room.Version,"legacy pending request resolves without rewriting original receipt");
        }
        finally { directory.Delete(true); }
    }
    // Issue #75: contract 2.2 lists the operator's only state changes (start, pause, cancel); 2.3 and 2.5 leave every other
    // reason to the system. The store must refuse an operator-identified append of a system reason, leave the room exactly
    // as it was, and still accept the same reason from the system actor.
    static readonly string[] SystemOnlyReasons = [RoomReasons.UsageLimited, RoomReasons.AuthRequired, RoomReasons.TimedOut, RoomReasons.Denied,
        RoomReasons.HostStopped, RoomReasons.TurnUnknown, RoomReasons.TurnFailed, RoomReasons.PolicyDenied, RoomReasons.ContextBudget,
        RoomReasons.SynthesisRecorded, RoomReasons.TurnPlanFinished, RoomReasons.RoomDeadline, RoomReasons.InternalError];
    static void SystemReasonWriters()
    {
        var dir = FixtureDirectory.Create();
        try
        {
            foreach (var reason in SystemOnlyReasons)
            {
                Room room; int events;
                // Resulting state per contract 2.5.
                var next = reason switch
                {
                    RoomReasons.SynthesisRecorded or RoomReasons.TurnPlanFinished or RoomReasons.RoomDeadline => RoomState.Completed,
                    RoomReasons.InternalError => RoomState.Failed,
                    _ => RoomState.Paused,
                };
                using (var db = new SqliteRoomStore(dir.FullName))
                {
                    room = FreshRunning(db); events = Events(db, room).Items.Length;
                    var cmd = new RoomCommand(room.Version, Guid.NewGuid());
                    var write = new StateWrite(next, reason);
                    Refuses(() => db.AppendAsync(room.RoomId, room.Version, Identity(cmd.IdempotencyKey, "transition", cmd), [write], None),
                        ErrorCode.Denied, $"operator cannot append {reason}");
                    if (reason == RoomReasons.TurnFailed)
                    {
                        var batch = new RoomCommand(room.Version, Guid.NewGuid());
                        Refuses(() => db.AppendAsync(room.RoomId, room.Version, Identity(batch.IdempotencyKey, "post", batch), [Text("before the forged failure"), write], None),
                            ErrorCode.Denied, "operator batch ending in turnFailed is refused whole");
                    }
                }
                using (var reopened = new SqliteRoomStore(dir.FullName))
                {
                    var after = reopened.GetAsync(room.RoomId, None).Result;
                    var history = Events(reopened, room).Items;
                    Check(after.State == RoomState.Running && after.Version == room.Version && history.Length == events &&
                        history.All(e => e.Reason != reason) && history.Count(e => e.Message != null) == 1,
                        $"refused operator {reason} leaves the room Running at the same version after reopen");
                    // The refused room still holds the host slot and still obeys the operator.
                    var paused = Append(reopened, after, "pause", new StateWrite(RoomState.Paused, RoomReasons.OperatorPause));
                    Check(paused.State == RoomState.Paused && Events(reopened, paused).Items[^1].Reason == RoomReasons.OperatorPause,
                        $"room refused {reason} still accepts the operator's own pause");
                    Append(reopened, paused, "cancel", new StateWrite(RoomState.Cancelled, RoomReasons.OperatorCancel));
                }
            }
            // Amendment 4: only the operator starts, pauses or cancels a room. The system actor cannot write those reasons.
            using (var db = new SqliteRoomStore(dir.FullName))
            {
                var running = FreshRunning(db);
                var paused = Append(db, running, "pause", new StateWrite(RoomState.Paused, RoomReasons.OperatorPause));
                foreach (var (room, write) in new[] { (paused, new StateWrite(RoomState.Running, RoomReasons.OperatorStart)),
                    (paused, new StateWrite(RoomState.Cancelled, RoomReasons.OperatorCancel)) })
                {
                    var cmd = new RoomCommand(room.Version, Guid.NewGuid());
                    Refuses(() => db.AppendAsync(room.RoomId, room.Version, Identity(cmd.IdempotencyKey, "transition", cmd) with { ActorId = Message.SystemSenderId }, [write], None),
                        ErrorCode.Denied, $"system actor cannot append {write.Reason}");
                }
                var resumed = Append(db, paused, "start", new StateWrite(RoomState.Running, RoomReasons.OperatorStart));
                var pauseCmd = new RoomCommand(resumed.Version, Guid.NewGuid());
                Refuses(() => db.AppendAsync(resumed.RoomId, resumed.Version, Identity(pauseCmd.IdempotencyKey, "transition", pauseCmd) with { ActorId = Message.SystemSenderId },
                    [new StateWrite(RoomState.Paused, RoomReasons.OperatorPause)], None), ErrorCode.Denied, "system actor cannot append operatorPause");
                Check(db.GetAsync(resumed.RoomId, None).Result is { State: RoomState.Running } now && now.Version == resumed.Version,
                    "refused system-actor operator reasons leave the room unchanged; the operator's own start still works");
                Append(db, resumed, "cancel", new StateWrite(RoomState.Cancelled, RoomReasons.OperatorCancel));
            }
            // A genuine failure from the system actor is still recorded.
            Room failed;
            using (var db = new SqliteRoomStore(dir.FullName))
            {
                var room = FreshRunning(db);
                var cmd = new RoomCommand(room.Version, Guid.NewGuid());
                var system = Identity(cmd.IdempotencyKey, "transition", cmd) with { ActorId = Message.SystemSenderId };
                failed = db.AppendAsync(room.RoomId, room.Version, system, [new StateWrite(RoomState.Paused, RoomReasons.TurnFailed)], None).Result;
            }
            using (var reopened = new SqliteRoomStore(dir.FullName))
            {
                var history = Events(reopened, failed).Items;
                Check(reopened.GetAsync(failed.RoomId, None).Result.State == RoomState.Paused && history[^1].Reason == RoomReasons.TurnFailed &&
                    history[^1].State == RoomState.Paused, "system actor still records turnFailed and it survives reopen");
            }
        }
        finally { dir.Delete(true); }
    }
    static void AmendmentPauses()
    {
        var dir=FixtureDirectory.Create();
        try
        {
            foreach (string reason in new[]{RoomReasons.HostStopped,RoomReasons.TurnUnknown})
            {
                Room room;
                MutationIdentity system;
                using (var db=new SqliteRoomStore(dir.FullName))
                {
                    room=FreshRunning(db);
                    var cmd=new RoomCommand(room.Version,Guid.NewGuid());
                    var actor=Identity(cmd.IdempotencyKey,"transition",cmd);
                    system=actor with {ActorId=Message.SystemSenderId};
                    var pause=new StateWrite(RoomState.Paused,reason);
                    Refuses(()=>db.AppendAsync(room.RoomId,room.Version,actor,[pause],None),ErrorCode.Denied,reason+" cannot be written by operator");
                    Refuses(()=>db.AppendAsync(room.RoomId,room.Version,system,[new StateWrite(RoomState.Paused,RoomReasons.RecoveredUnknown)],None),
                        ErrorCode.Denied,"only the recovery path can append recoveredUnknown");
                    room=db.AppendAsync(room.RoomId,room.Version,system,[pause],None).Result;
                }
                using var reopened=new SqliteRoomStore(dir.FullName);
                var before=Events(reopened,room);
                var receipt=reopened.AppendAsync(room.RoomId,room.Version-1,system,[],None).Result;
                Check(receipt.State==RoomState.Paused && receipt.Version==room.Version &&
                    before.Items[^1].Reason==reason && Events(reopened,room).Items.Length==before.Items.Length,
                    reason+" survives SQLite reopen and receipt replay without an extra event");
            }
        }
        finally { dir.Delete(true); }
    }

    static void VerifyDecisionLifecycle(SqliteRoomStore db, string path, DateTimeOffset now)
    {
        var room = FreshRunning(db);
        var previousTurn = Request(room);
        room = db.ClaimAsync(previousTurn, room.Version, None).Result.Room;
        room = db.CompleteAsync(room.RoomId, previousTurn.TurnId, Success("first"), Answer(previousTurn,"first"), None).Result;
        var turn = Request(room);
        room = db.ClaimAsync(turn, room.Version, None).Result.Room;
        var actor = new Caller(Author.AgentId);
        ToolRequest Tool() => new("fixture.read", room.RoomId, Author.AgentId, turn.TurnId, ImmutableDictionary<string,string>.Empty, ToolEffect.Read, Guid.NewGuid());
        ActionDecision Decision(ToolRequest tool, PolicyDecision state) => new(Guid.NewGuid(), room.RoomId, turn.TurnId, tool.IdempotencyKey,
            tool.ComputeDigest(),room.PolicyVersion,room.Version,Operator.ActorId,now.AddHours(1),state);
        foreach (var state in new[]{ PolicyDecision.Denied, PolicyDecision.Permitted })
        {
            var directTool = Tool();
            var direct = Decision(directTool,state);
            room = db.RecordDecisionAsync(direct,None).Result;
            var opposite = state == PolicyDecision.Denied ? PolicyDecision.Permitted : PolicyDecision.Denied;
            Refuses(() => db.RecordDecisionAsync(Decision(directTool,opposite),None), ErrorCode.Conflict,
                $"an initial {state} decision cannot change to {opposite}");
            Check(db.FindDecisionAsync(room.RoomId,directTool.IdempotencyKey,None).Result == direct &&
                db.GetAsync(room.RoomId,None).Result.Version == room.Version, "refusing a changed terminal decision preserves its receipt and version");

            var tool=Tool(); var wait=Decision(tool,PolicyDecision.WaitingApproval);
            var waited=room=db.RecordDecisionAsync(wait,None).Result;
            Refuses(()=>db.ClaimApprovedActionAsync(actor,tool,None),ErrorCode.Denied,"pending approval refuses an effect");
            var final=Decision(tool,state);
            Refuses(()=>db.RecordDecisionAsync(final with { RequestSha256=new string('0',64) },None),ErrorCode.Conflict,"resolution cannot transfer to different request bytes");
            Refuses(() => db.RecordDecisionAsync(final with { TurnId=previousTurn.TurnId },None), ErrorCode.Conflict,
                "resolution cannot transfer to another recorded turn in the same room");
            Refuses(() => db.RecordDecisionAsync(final with { DecisionId=wait.DecisionId },None), ErrorCode.Conflict,
                "resolution cannot reuse the waiting decision ID");
            room=db.RecordDecisionAsync(final,None).Result;
            var reasons=Events(db,room).Items.Where(e=>e.Kind==EventKind.ActionDecided).TakeLast(2).Select(e=>e.Reason);
            Check(reasons.SequenceEqual(new[]{"waitingApproval",state==PolicyDecision.Denied?"denied":"permitted"}),"pending and final decisions publish immutable wire reasons");
            Check(db.FindDecisionAsync(room.RoomId,tool.IdempotencyKey,None).Result==final,"lookup returns the final decision");
            Check(db.RecordDecisionAsync(wait,None).Result.Version==waited.Version && db.RecordDecisionAsync(final,None).Result.Version==room.Version,
                "both original and resolved decisions replay their own acknowledgements");
            Refuses(()=>db.RecordDecisionAsync(Decision(tool,PolicyDecision.Permitted),None),ErrorCode.Conflict,"a final decision cannot change again");
            if (state==PolicyDecision.Denied)
                Refuses(()=>db.ClaimApprovedActionAsync(actor,tool,None),ErrorCode.Denied,"a final denial still blocks an effect");
            else
            {
                var acquired=db.ClaimApprovedActionAsync(actor,tool,None).Result;
                Check(acquired.Disposition==ClaimDisposition.Acquired,"resolved permission can be consumed once");
                db.CompleteActionAsync(room.RoomId,tool.IdempotencyKey,acquired.ClaimToken!.Value,new(ToolStatus.Success,"ok","ok"),None).Wait();
            }
        }
        Immutable(path,"UPDATE decision_resolutions SET data=x'00'","decision resolution update refused");
        Immutable(path,"DELETE FROM decision_resolutions","decision resolution delete refused");
        Immutable(path,"INSERT OR REPLACE INTO decision_resolutions SELECT * FROM decision_resolutions LIMIT 1","decision resolution replacement refused");
        room=Append(db,room,"pause",new StateWrite(RoomState.Paused,RoomReasons.OperatorPause));
        var paused=Tool();room=db.RecordDecisionAsync(Decision(paused,PolicyDecision.Permitted),None).Result;
        Refuses(()=>db.ClaimApprovedActionAsync(actor,paused,None),ErrorCode.Denied,"effect cannot run while room is paused");
        room=Start(db,room);
        var interrupted=Tool();room=db.RecordDecisionAsync(Decision(interrupted,PolicyDecision.Permitted),None).Result;
        Refuses(()=>db.ClaimApprovedActionAsync(actor,interrupted,None),ErrorCode.Denied,"effect cannot use interrupted turn after resume");
        room=db.CompleteAsync(room.RoomId,turn.TurnId,new(TurnStatus.Cancelled,null,null,null,[]),null,None).Result;
        turn=Request(room);
        room=db.ClaimAsync(turn,room.Version,None).Result.Room;
        room=db.CompleteAsync(room.RoomId,turn.TurnId,Success("done"),Answer(turn,"done"),None).Result;
        var completed=Tool();room=db.RecordDecisionAsync(Decision(completed,PolicyDecision.Permitted),None).Result;
        Refuses(()=>db.ClaimApprovedActionAsync(actor,completed,None),ErrorCode.Denied,"effect cannot use a settled turn");
        Append(db,room,"cancel",new StateWrite(RoomState.Cancelled,RoomReasons.OperatorCancel));
    }
    static void VerifyEffects(SqliteRoomStore db, string path, Room room, DateTimeOffset now)
    {
        var req = Request(room); room = db.ClaimAsync(req, room.Version, None).Result.Room;
        var caller = new Caller(Author.AgentId);
        ToolRequest Tool() => new("fixture.read", room.RoomId, Author.AgentId, req.TurnId, ImmutableDictionary<string, string>.Empty.Add("item", "safe"), ToolEffect.Read, Guid.NewGuid());
        ActionDecision Decide(ToolRequest tool, DateTimeOffset expiry, PolicyDecision mode = PolicyDecision.Permitted)
        {
            var decision = new ActionDecision(Guid.NewGuid(), room.RoomId, req.TurnId, tool.IdempotencyKey, tool.ComputeDigest(), room.PolicyVersion, room.Version, Operator.ActorId, expiry, mode);
            room = db.RecordDecisionAsync(decision, None).Result; return decision;
        }
        var stale = Tool(); var decision = Decide(stale, now.AddHours(1));
        Check(db.FindDecisionAsync(room.RoomId, stale.IdempotencyKey, None).Result == decision &&
            db.FindDecisionAsync(Guid.NewGuid(), stale.IdempotencyKey, None).Result == null, "protected decision lookup is room-local");
        Check(db.RecordDecisionAsync(decision, None).Result.Version == room.Version, "identical decision replay has no side effects");
        room = Append(db, room, "post", Text("invalidate approval"));
        Refuses(() => db.ClaimApprovedActionAsync(caller, stale, None), ErrorCode.StaleVersion, "room advance invalidates the approval's post-decision version");
        var expired = Tool(); Decide(expired, now.AddSeconds(-5));
        Refuses(() => db.ClaimApprovedActionAsync(caller, expired, None), ErrorCode.Denied, "expired approval refused");
        var denied = Tool(); Decide(denied, now.AddHours(1), PolicyDecision.Denied);
        Refuses(() => db.ClaimApprovedActionAsync(caller, denied, None), ErrorCode.Denied, "denied decision cannot authorize execution");
        var valid = Tool(); Decide(valid, now.AddHours(1));
        Refuses(() => db.ClaimApprovedActionAsync(new(Critic.AgentId), valid, None), ErrorCode.Denied, "requesting agent identity bound to effect");
        Refuses(() => db.ClaimApprovedActionAsync(caller, valid with { Arguments = valid.Arguments.Add("extra", "value") }, None), ErrorCode.Denied, "altered tool digest cannot consume approval");
        var claim = db.ClaimApprovedActionAsync(caller, valid, None).Result;
        Check(claim.Disposition == ClaimDisposition.Acquired && claim.ClaimToken.HasValue &&
            db.ClaimApprovedActionAsync(caller, valid, None).Result.Disposition == ClaimDisposition.InProgress, "only acquired effect gets an execution token");
        Refuses(() => db.ClaimApprovedActionAsync(new(Critic.AgentId), valid, None), ErrorCode.Conflict, "different caller cannot replay an effect receipt");
        var answer = new ToolResult(ToolStatus.Success, "fixture output", "ok");
        Refuses(() => db.CompleteActionAsync(room.RoomId, valid.IdempotencyKey, Guid.NewGuid(), answer, None), ErrorCode.Denied, "effect settlement verifies token");
        db.CompleteActionAsync(room.RoomId, valid.IdempotencyKey, claim.ClaimToken!.Value, answer, None).Wait();
        db.CompleteActionAsync(room.RoomId, valid.IdempotencyKey, claim.ClaimToken.Value, answer, None).Wait();
        Check(db.ClaimApprovedActionAsync(caller, valid, None).Result.PriorResult == answer, "completed effect returns original result without execution token");
        var abandoned = Tool(); Decide(abandoned, now.AddHours(1)); db.ClaimApprovedActionAsync(caller, abandoned, None).Wait();
        Check(db.RecoverIncompleteAsync(None).Result.Contains(room.RoomId) &&
            db.ClaimApprovedActionAsync(caller, abandoned, None).Result.Disposition == ClaimDisposition.RecoveredUnknown &&
            db.GetAsync(room.RoomId, None).Result.State == RoomState.Paused, "interrupted effect and turn recover to Unknown and pause active room");
        Immutable(path, "UPDATE decisions SET data=x'00'", "decision update refused");
        Immutable(path, "DELETE FROM decisions", "decision delete refused");
        Immutable(path, "INSERT OR REPLACE INTO decisions SELECT * FROM decisions LIMIT 1", "decision replacement refused");
    }
    // Rule 2.6 as amended by Amendment 3: an interrupted or late Unknown stays Unknown; everything else is Cancelled.
    static void VerifyLateUnknown(SqliteRoomStore db)
    {
        var usage = new TokenUsage(9, 4);
        foreach (var stop in new[] { "interrupted", "Paused", "Cancelled" })
            foreach (var status in new[] { TurnStatus.Unknown, TurnStatus.Success, TurnStatus.Failed, TurnStatus.TimedOut })
            {
                var room = FreshRunning(db); var req = Request(room); room = db.ClaimAsync(req, room.Version, None).Result.Room;
                room = stop switch
                {
                    "interrupted" => Start(db, Append(db, room, "pause", new StateWrite(RoomState.Paused, RoomReasons.OperatorPause))),
                    "Paused" => Append(db, room, "pause", new StateWrite(RoomState.Paused, RoomReasons.OperatorPause)),
                    _ => Append(db, room, "cancel", new StateWrite(RoomState.Cancelled, RoomReasons.OperatorCancel))
                };
                bool success = status == TurnStatus.Success, unknown = status == TurnStatus.Unknown;
                var message = success ? Answer(req, "late " + stop) : null;
                var result = new TurnResult(status, message?.Content, usage, unknown ? "runtime.cleanup_unverified" : status == TurnStatus.Failed ? "provider.stop" : null,
                    unknown ? ["late position"] : []);
                room = db.CompleteAsync(room.RoomId, req.TurnId, result, message, None).Result;
                var events = Events(db, room).Items;
                Check(events.Last().Turn is { } t && t.TurnId == req.TurnId && t.Usage == usage && t.Disagreements.IsEmpty &&
                    t.Status == (unknown ? TurnStatus.Unknown : TurnStatus.Cancelled) &&
                    t.DiagnosticCode == (unknown ? "runtime.cleanup_unverified" : null) && events.All(e => e.Message?.TurnId != req.TurnId),
                    unknown ? $"{stop} completion submitted as Unknown with disagreements is stored as Unknown with its diagnostic and usage, no disagreements and no message"
                        : $"{stop} completion submitted as {status} is stored as Cancelled with its usage exactly as before");
                if (unknown)
                {
                    Check(db.CompleteAsync(room.RoomId, req.TurnId, result, message, None).Result.Version == room.Version &&
                        Events(db, room).Items.Length == events.Length, $"identical {stop} Unknown completion replays its receipt without an event");
                    Refuses(() => db.CompleteAsync(room.RoomId, req.TurnId, result with { DiagnosticCode = "runtime.other" }, null, None),
                        ErrorCode.Conflict, $"different second completion of a {stop} Unknown conflicts");
                }
                if (room.State == RoomState.Running) Append(db, room, "cancel", new StateWrite(RoomState.Cancelled, RoomReasons.OperatorCancel));
            }
    }
    static void VerifyLate(SqliteRoomStore db, string path)
    {
        foreach (var target in new[] { RoomState.Cancelled, RoomState.Paused, RoomState.Completed, RoomState.Failed })
        {
            var room = FreshRunning(db); var req = Request(room); room = db.ClaimAsync(req, room.Version, None).Result.Room;
            var reason = target switch
            {
                RoomState.Paused => RoomReasons.OperatorPause,
                RoomState.Cancelled => RoomReasons.OperatorCancel,
                RoomState.Completed => RoomReasons.RoomDeadline,
                _ => RoomReasons.InternalError
            };
            room = target is RoomState.Completed or RoomState.Failed
                ? SystemAppend(db, room, "stop", new StateWrite(target, reason)) : Append(db, room, "stop", new StateWrite(target, reason));
            Refuses(() => db.ClaimAsync(Request(room), room.Version, None), ErrorCode.InvalidState, $"new claim on {target} refused");
            Refuses(() => db.ClaimAsync(req, room.Version, None), ErrorCode.InvalidState, $"existing turn cannot be claimed again on {target}");
            var msg = Answer(req, "late " + target); var result = Success(msg.Content);
            Refuses(()=>db.CompleteAsync(room.RoomId,req.TurnId,new(TurnStatus.Cancelled,null,null,null,[]),msg,None),
                ErrorCode.InvalidInput,"interrupted failure cannot supply an answer");
            try { room = db.CompleteAsync(room.RoomId, req.TurnId, result, msg, None).Result; }
            catch (Exception e) { throw new Exception($"FAIL late completion in {target} must settle the claim", e); }
            var events = Events(db, room).Items;
            Check(room.State == target && events.All(e => e.Message?.MessageId != msg.MessageId) &&
                events.Last().Turn?.Status == TurnStatus.Cancelled && events.Last().Turn?.Usage == result.Usage,
                $"late completion in {target} discards answer and preserves reported usage");
            Check(db.CompleteAsync(room.RoomId, req.TurnId, result, msg, None).Result.Version == room.Version, $"identical late {target} completion replays without event");
        }
        var paused = FreshRunning(db); var old = Request(paused);
        paused = db.ClaimAsync(old, paused.Version, None).Result.Room;
        paused = Append(db, paused, "pause", new StateWrite(RoomState.Paused, RoomReasons.OperatorPause));
        var resumed = Start(db, paused);
        Refuses(() => db.ClaimAsync(Request(resumed), resumed.Version, None), ErrorCode.InvalidState, "resume drains interrupted attempt before replacing it");
        resumed = db.CompleteAsync(resumed.RoomId, old.TurnId, Success("stale"), Answer(old, "stale"), None).Result;
        Check(Events(db, resumed).Items.Last().Turn?.Status == TurnStatus.Cancelled && Events(db, resumed).Items.All(e => e.Message?.Content != "stale"), "rapid resume cannot revive prior provider result");
        var fresh = Request(resumed); resumed = db.ClaimAsync(fresh, resumed.Version, None).Result.Room;
        resumed = Append(db, resumed, "cancel", new StateWrite(RoomState.Cancelled, RoomReasons.OperatorCancel));
        var before = resumed.Version; db.RecoverIncompleteAsync(None).Wait();
        resumed = db.GetAsync(resumed.RoomId, None).Result;
        Check(resumed.Version == before + 1 && resumed.State == RoomState.Cancelled && Events(db, resumed).Items.Last().Turn?.Status == TurnStatus.Unknown,
            "startup recovery settles a cancelled room's abandoned turn without pausing it");
        Refuses(() => db.CompleteAsync(resumed.RoomId, fresh.TurnId, Success("late"), null, None), ErrorCode.Conflict, "completion cannot overwrite recovered Unknown");
        Check(db.RecoverIncompleteAsync(None).Result.IsEmpty, "second recovery appends nothing");
        using var raw = Raw(path);
        var reserved = Create(db) with { State = RoomState.WaitingApproval };
        Sql(raw, "UPDATE rooms SET holds=1,data=$1 WHERE id=$2", null, Wire.Encode(reserved), reserved.RoomId.ToString("D"));
        var other = Append(db, Create(db), "post", Text("brief"));
        Refuses(() => Start(db, other), ErrorCode.HostBusy, "reserved WaitingApproval holds the host slot");
        Append(db, reserved, "pause", new StateWrite(RoomState.Paused, RoomReasons.OperatorPause));
    }
    private sealed class OnFirstWriteStream(Action run) : MemoryStream
    {
        bool reported;
        public override void Write(byte[] data, int offset, int count)
        {
            base.Write(data, offset, count);
            if (!reported) { reported = true; Task.Run(run).GetAwaiter().GetResult(); }
        }
    }
    static void VerifyBytesAndExport(SqliteRoomStore db)
    {
        var room = Create(db); var artifact = new ArtifactRef(Guid.NewGuid(), Convert.ToHexStringLower(SHA256.HashData("evidence"u8)));
        var large = Text(new string('a', Wire.MaxTextBytes)) with { Artifacts = [artifact] };
        room = Append(db, room, "bulk", [.. Enumerable.Range(0, 70).Select(_ => large with { MessageId = Guid.NewGuid() })]);
        var first = db.ReadAsync(room.RoomId, 0, 100, None).Result;
        Check(first.Items.Length < 71 && first.Items.Length > 1 && Wire.Encode(first).Length <= Wire.MaxFrameBytes, "page byte limit accounts for actual wire envelope");
        var second = db.ReadAsync(room.RoomId, first.NextCursor, 100, None).Result;
        Check(first.Items.Length + second.Items.Length == 71 && second.Items[0].Sequence == first.NextCursor + 1, "first undelivered row remains available");
        using var dest = new OnFirstWriteStream(() => Append(db, room, "post", Text("after export started")));
        db.ExportAsync(room.RoomId, dest, None).Wait();
        var lines = Encoding.UTF8.GetString(dest.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var snapshot = Wire.Decode<Room>(Encoding.UTF8.GetBytes(lines[0]));
        var events = lines.Skip(1).Select(l => Wire.Decode<RoomEvent>(Encoding.UTF8.GetBytes(l))).ToArray();
        Check(snapshot.Version == room.Version && events.Last().Sequence == room.Version && events.Length == snapshot.Version &&
            events.All(e => e.RoomId == room.RoomId && e.Message?.Content != "after export started") && db.GetAsync(room.RoomId, None).Result.Version == room.Version + 1,
            "export holds one consistent room snapshot across a concurrent commit");
        Check(events.Skip(1).All(e => e.Message?.Artifacts.Single() == artifact), "export binds immutable artifact ID and SHA-256 to its message");
    }
    static void VerifyBrief(SqliteRoomStore db)
    {
        foreach (var extra in new[] { 0, 1 })
        {
            var input = Input() with { Limits = RoomLimits.Pilot with { ContextBytes = 32768 } };
            var room = db.CreateAsync(Operator, input, Proposal(), None).Result;
            var first = Text("x");
            // UTC precision influences actual wire length. Keep the stored message immutable and construct
            // the boundary from its observed bytes using a fixed clock in Main.
            var msg = new Message(first.MessageId, room.RoomId, 2, first.SenderKind, first.SenderId, [], first.Kind,
                null, null, room.CreatedUtc, "x", [], first.Provenance, first.Visibility);
            using var frame = System.Text.Json.JsonDocument.Parse(Wire.Encode(new ContextSnapshot([msg], false, null)));
            var initial = Encoding.UTF8.GetByteCount(frame.RootElement.GetProperty("data").GetRawText());
            first = first with { Content = new string('x', 1 + 32768 - 20480 - initial + extra) };
            room = Append(db, room, "post", first);
            if (extra == 0)
            {
                room = Start(db, room);
                Check(room.State == RoomState.Running, "exact canonical brief admission boundary permits first start");
                Append(db, room, "cancel", new StateWrite(RoomState.Cancelled, RoomReasons.OperatorCancel));
            }
            else Refuses(() => Start(db, room), ErrorCode.TooLarge, "one byte above brief admission boundary refuses first start");
        }
    }
    private sealed class FixedClock(DateTimeOffset instant) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => instant;
    }

    static void FormatTests()
    {
        if (OperatingSystem.IsWindows())
        {
            var directory = FixtureDirectory.Create();
            try
            {
                using (var store = new SqliteRoomStore(directory.FullName)) { Create(store); }
                var file = new FileInfo(Path.Combine(directory.FullName, "rooms.sqlite"));
                var security = file.GetAccessControl();
                var users = new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.BuiltinUsersSid, null);
                security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(users,
                    System.Security.AccessControl.FileSystemRights.Read, System.Security.AccessControl.AccessControlType.Allow));
                file.SetAccessControl(security);
                try { using var store = new SqliteRoomStore(directory.FullName); throw new Exception("shared database accepted"); }
                catch (UnauthorizedAccessException) { Check(true, "shared existing SQLite file is refused even under a private directory"); }
            }
            finally { directory.Delete(true); }
        }
        else Console.WriteLine("SKIP Windows file DACL drill requires a Windows identity");
        foreach (var stage in new[] { "foreign-zero", "foreign-one", "future", "wrong-app", "rollback", "weak", "linked-dir", "linked-file" })
        {
            var dir = FixtureDirectory.Create(); var path = Path.Combine(dir.FullName, "rooms.sqlite");
            try
            {
                if (stage == "weak")
                {
                    FixtureDirectory.GrantOtherRead(dir);
                    try { using var db = new SqliteRoomStore(dir.FullName); throw new Exception("shared directory accepted"); }
                    catch (UnauthorizedAccessException) { Check(!File.Exists(path), "shared directory refused before database creation"); }
                    continue;
                }
                if (stage.StartsWith("linked-", StringComparison.Ordinal))
                {
                    string link = Path.Combine(dir.FullName, stage == "linked-dir" ? "linked" : "rooms.sqlite");
                    try
                    {
                        if (stage == "linked-dir") Directory.CreateSymbolicLink(link, dir.CreateSubdirectory("target").FullName);
                        else File.CreateSymbolicLink(link, Path.Combine(dir.FullName, "missing"));
                    }
                    catch (IOException ex) when (OperatingSystem.IsWindows() && ex.HResult == unchecked((int)0x80070522))
                    {
                        Console.WriteLine($"SKIP {stage}: Windows refused fixture symlink creation (ERROR_PRIVILEGE_NOT_HELD, 1314)");
                        continue;
                    }
                    try { using var db = new SqliteRoomStore(stage == "linked-dir" ? link : dir.FullName); throw new Exception("linked path accepted"); }
                    catch (UnauthorizedAccessException) { Check(true, stage + " refused before SQLite opens"); }
                    continue;
                }
                if (stage is "future" or "wrong-app" or "rollback") { using var initial = new SqliteRoomStore(dir.FullName); }
                using (var raw = Raw(dir.FullName))
                {
                    if (stage == "rollback")
                    {
                        using (var tx = raw.BeginTransaction())
                        { Sql(raw, "CREATE TABLE candidate(id INTEGER); PRAGMA user_version=3", tx); tx.Rollback(); }
                        using var store = new SqliteRoomStore(dir.FullName); Check(Create(store).Version == 1, "rolled-back migration preserves usable schema and version"); continue;
                    }
                    if (stage.StartsWith("foreign", StringComparison.Ordinal)) Sql(raw, "CREATE TABLE foreign_data(id INTEGER)");
                    Sql(raw, stage switch
                    {
                        "foreign-zero" => "PRAGMA user_version=0",
                        "foreign-one" => "PRAGMA user_version=1",
                        "future" => "PRAGMA user_version=3",
                        _ => "PRAGMA application_id=777"
                    });
                }
                Refuses(() => { using var db = new SqliteRoomStore(dir.FullName); }, ErrorCode.UnsupportedVersion, stage + " SQLite database refused");
                using var verify = Raw(dir.FullName); using var check = verify.CreateCommand();
                check.CommandText = stage.StartsWith("foreign", StringComparison.Ordinal) ? "SELECT count(*) FROM sqlite_schema WHERE name='foreign_data'" :
                    stage == "future" ? "PRAGMA user_version" : "PRAGMA application_id";
                Check((long)check.ExecuteScalar()! == (stage == "future" ? 3 : stage == "wrong-app" ? 777 : 1), stage + " preserved on refusal");
            }
            finally { dir.Delete(true); }
        }
    }
    static int CrashChild(string path, string stage)
    {
        var candidate = new DirectoryInfo(path); const string prefix = "poe-store-fixture-";
        if (candidate.Parent?.FullName != Path.TrimEndingDirectorySeparator(Path.GetTempPath()) || !candidate.Name.StartsWith(prefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(candidate.Name[prefix.Length..], "N", out _) || !File.Exists(Path.Combine(path, "rooms.sqlite"))) return 2;
        using var db = new SqliteRoomStore(path);
        var room = db.ListAsync(null, 1, None).Result.Items.Single();
        if (stage == "after-claim") { db.ClaimAsync(Request(room, CrashTurn), room.Version, None).Wait(); Hold(); }
        if (stage == "before-commit") { using var raw = Raw(path); using var tx = raw.BeginTransaction(); Sql(raw, "UPDATE rooms SET holds=0", tx); Hold(); }
        return 2;
    }
    static void Hold() { Console.WriteLine("boundary"); Console.Out.Flush(); Thread.Sleep(Timeout.Infinite); }
    static readonly TimeSpan ReopenBudget = TimeSpan.FromSeconds(10);

    // Runs body, then cleanup. If body failed, a cleanup failure (for example Windows still holding a handle in the
    // fixture directory) is logged and the original exception propagates; if body passed, a cleanup failure propagates.
    internal static void Guarded(Action body, Action cleanup)
    {
        try { body(); }
        catch (Exception)
        {
            try { cleanup(); }
            catch (Exception secondary) { Console.WriteLine($"NOTE cleanup also failed after the primary failure: {secondary.GetType().Name} 0x{secondary.HResult:X8} {secondary.Message}"); }
            throw;
        }
        cleanup();
    }
    static void InFixture(Action<DirectoryInfo> body) { var dir = FixtureDirectory.Create(); Guarded(() => body(dir), () => dir.Delete(true)); }

    // A TimeProvider whose clock moves only when the test advances it.
    sealed class ControlledTime : TimeProvider
    {
        long ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref ticks);
        public void Advance(TimeSpan by) => Interlocked.Add(ref ticks, by.Ticks);
        public TimeSpan Now => TimeSpan.FromTicks(Interlocked.Read(ref ticks));
    }
    static Exception Thrown(Action action, string name)
    {
        try { action(); } catch (Exception e) { return e; }
        throw new Exception("FAIL " + name + " did not throw");
    }

    static void ReopenWaitTests()
    {
        // Cleanup never hides the failure that caused it, and still reports its own failure when nothing else failed.
        var primary = new InvalidOperationException("primary"); var secondary = new IOException("cleanup");
        Check(ReferenceEquals(Thrown(() => Guarded(() => throw primary, () => throw secondary), "guarded primary"), primary), "a cleanup failure preserves the original exception");
        Check(ReferenceEquals(Thrown(() => Guarded(() => { }, () => throw secondary), "guarded cleanup"), secondary), "a cleanup failure alone still surfaces");

        InFixture(dir =>
        {
            using (new SqliteRoomStore(dir.FullName)) { }
            var lockPath = Path.Combine(dir.FullName, "rooms.lock");
            // Another handle keeps the file exclusive until the helper reports its first refusal, so that refusal always
            // meets the held file and a single attempt can never succeed.
            foreach (var (name, prefix) in new[] { ("rooms.lock", "store refused: ContractException Unavailable; independent rooms.lock probe: probe IOException"),
                ("rooms.sqlite", "pre-wait rooms.sqlite held: probe IOException") })
            {
                using var refused = new ManualResetEventSlim();
                var holder = new FileStream(Path.Combine(dir.FullName, name), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                var release = Task.Run(() => { refused.Wait(); holder.Dispose(); });
                using (var store = ReopenAfterExit.Open(dir.FullName, ReopenBudget, TimeProvider.System, out var trace, refused.Set))
                    Check(trace.Attempts >= 2 && trace.FirstRefusal?.StartsWith(prefix, StringComparison.Ordinal) == true,
                        $"reopen waits for a released {name} and records the refusal");
                Check(release.Wait(TimeSpan.FromSeconds(10)), $"{name} holder released");
            }
            // A lock that is never released exhausts the elapsed-time budget and surfaces the store's last refusal.
            using (new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var budget = TimeSpan.FromMilliseconds(300); var started = Stopwatch.GetTimestamp();
                var e = Thrown(() => { using var never = ReopenAfterExit.Open(dir.FullName, budget, TimeProvider.System, out _); }, "held rooms.lock");
                Check(e.Message.StartsWith("FAIL reopen after child exit still refused", StringComparison.Ordinal) &&
                    e.InnerException is ContractException { Code: ErrorCode.Unavailable } && Stopwatch.GetElapsedTime(started) >= budget &&
                    e.Message.Contains("last refusal: store refused: ContractException Unavailable; independent rooms.lock probe: probe IOException", StringComparison.Ordinal),
                    "held rooms.lock times out with the last Unavailable and its cause");
            }

            // Scripted cases: a controlled clock, scripted store results and a pause that only advances the clock.
            var budget10 = TimeSpan.FromMilliseconds(100);
            SqliteRoomStore Real() => new(dir.FullName);
            ReopenAfterExit.Seams Script(ControlledTime clock, Func<int, SqliteRoomStore> open, Action<string, int>? probe = null, List<TimeSpan>? starts = null)
            {
                int opens = 0, probes = 0;
                return new(_ => { starts?.Add(clock.Now); return open(++opens); },
                    path => { probe?.Invoke(path, path.EndsWith("rooms.sqlite", StringComparison.Ordinal) ? ++probes : probes); ReopenAfterExit.Real.ProbeExclusive(path); },
                    clock.Advance);
            }

            {   // SQLite error 10 from Initialize is retried, then the real store opens.
                var clock = new ControlledTime();
                using var store = ReopenAfterExit.Open(dir.FullName, budget10, clock, out var trace, seams: Script(clock,
                    n => n == 1 ? throw new SqliteException("disk I/O error", 10, 4618) : Real()));
                Check(trace.Attempts == 2 && trace.FirstRefusal?.StartsWith("store refused: SqliteException error 10 extended 4618; independent rooms.lock probe: probe opened", StringComparison.Ordinal) == true,
                    "SQLite error 10 is retried and reported with the lock probe separately");
            }
            {   // Access denied on a SQLite file (pending delete) is retried, then the real store opens.
                var clock = new ControlledTime();
                using var store = ReopenAfterExit.Open(dir.FullName, budget10, clock, out var trace, seams: Script(clock, _ => Real(),
                    (path, n) => { if (n == 1 && path.EndsWith("rooms.sqlite", StringComparison.Ordinal)) throw new UnauthorizedAccessException("pending delete"); }));
                Check(trace.Attempts == 2 && trace.FirstRefusal?.StartsWith("pre-wait rooms.sqlite denied: probe UnauthorizedAccessException", StringComparison.Ordinal) == true,
                    "access denied in the pre-wait is retried and reported");
            }
            {   // The constructor's Unavailable with a free rooms.lock (SQLite contention) is told apart from a held lease.
                var clock = new ControlledTime();
                using var store = ReopenAfterExit.Open(dir.FullName, budget10, clock, out var trace, seams: Script(clock,
                    n => n == 1 ? throw new ContractException(ErrorCode.Unavailable) : Real()));
                Check(trace.Attempts == 2 && trace.FirstRefusal?.StartsWith("store refused: ContractException Unavailable; independent rooms.lock probe: probe opened", StringComparison.Ordinal) == true,
                    "Unavailable with a free rooms.lock reports the store error and the lock probe separately");
            }
            // Unrelated errors propagate unchanged on the first attempt, with no pause.
            foreach (var (label, unrelated) in new (string, Exception)[] { ("InvalidOperationException", new InvalidOperationException("unrelated")),
                ("SQLite corrupt (11)", new SqliteException("corrupt", 11)), ("ContractException UnsupportedVersion", new ContractException(ErrorCode.UnsupportedVersion)) })
            {
                var clock = new ControlledTime(); int opens = 0;
                var e = Thrown(() => ReopenAfterExit.Open(dir.FullName, budget10, clock, out _, seams: Script(clock, _ => { opens++; throw unrelated; })), label);
                Check(ReferenceEquals(e, unrelated) && opens == 1 && clock.Now == TimeSpan.Zero, $"unrelated {label} propagates at once without retry");
            }
            {
                var clock = new ControlledTime(); var unrelated = new InvalidOperationException("probe bug");
                var e = Thrown(() => ReopenAfterExit.Open(dir.FullName, budget10, clock, out _, seams: Script(clock, _ => Real(), (_, _) => throw unrelated)), "probe unrelated");
                Check(ReferenceEquals(e, unrelated), "unrelated pre-wait error propagates at once");
            }
            {   // No attempt starts after the deadline: refusals stop at the cutoff and the last error is inside.
                var clock = new ControlledTime(); var starts = new List<TimeSpan>();
                var e = Thrown(() => ReopenAfterExit.Open(dir.FullName, budget10, clock, out _, seams: Script(clock, _ => throw new ContractException(ErrorCode.Unavailable), starts: starts)), "deadline");
                Check(e.InnerException is ContractException { Code: ErrorCode.Unavailable } && starts.Count == 10 && starts.All(t => t < budget10) && clock.Now == budget10,
                    "retries stop at the deadline and no attempt starts after it");
            }
            {   // A refusal that itself ends past the deadline is not followed by a pause or another attempt.
                var clock = new ControlledTime(); int opens = 0;
                var e = Thrown(() => ReopenAfterExit.Open(dir.FullName, budget10, clock, out _, seams: Script(clock, _ => { opens++; clock.Advance(TimeSpan.FromMilliseconds(150)); throw new SqliteException("disk I/O error", 10); })), "slow refusal");
                Check(e.InnerException is SqliteException { SqliteErrorCode: 10 } && opens == 1 && clock.Now == TimeSpan.FromMilliseconds(150), "a refusal past the deadline ends the wait without another attempt");
            }
            {   // A success after the deadline is rejected and the late store is released.
                var clock = new ControlledTime();
                var e = Thrown(() => ReopenAfterExit.Open(dir.FullName, budget10, clock, out _, seams: Script(clock, n =>
                {
                    if (n == 1) throw new ContractException(ErrorCode.Unavailable);
                    var late = Real(); clock.Advance(TimeSpan.FromMilliseconds(120)); return late;
                })), "late success");
                Check(e.Message.StartsWith("FAIL reopen after child exit succeeded late at 130 ms (budget 100 ms; that store open took 120 ms)", StringComparison.Ordinal),
                    "a reopen that succeeds after the deadline fails");
                using var again = new SqliteRoomStore(dir.FullName);
                Check(true, "the late store was disposed and released rooms.lock");
            }
        });
    }
    static int CrashRepeat(int count)
    {
        Console.WriteLine($"ProcessPath={Environment.ProcessPath}");
        int ok = 0, failed = 0;
        for (int i = 1; i <= count; i++)
        {
            try { CrashTests(); ok++; }
            catch (Exception e) { failed++; Console.WriteLine($"ITER {i} FAIL {e.ToString().ReplaceLineEndings(" | ")}"); }
        }
        Console.WriteLine($"SUMMARY iterations={count} passed={ok} failed={failed}");
        // Any failed iteration fails the run.
        return failed == 0 && ok == count ? 0 : 1;
    }
    static void CrashTests() => InFixture(dir =>
    {
        {
            Room room; using (var store = new SqliteRoomStore(dir.FullName)) room = FreshRunning(store);
            foreach (var stage in new[] { "before-commit", "after-claim" })
            {
                var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, RedirectStandardOutput = true };
                if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                    start.ArgumentList.Add(typeof(Program).Assembly.Location);
                foreach (var arg in new[] { "--crash-fixture", dir.FullName, stage }) start.ArgumentList.Add(arg);
                using var child = Process.Start(start)!;
                try
                {
                    Check(child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20)).Result == "boundary", stage + " child reached deterministic boundary");
                    Refuses(() => { using var db = new SqliteRoomStore(dir.FullName); }, ErrorCode.Unavailable, "live process excludes premature recovery " + stage);
                }
                finally { if (!child.HasExited) child.Kill(true); child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)).Wait(); }
                // Windows can report the child's exit before rooms.lock opens exclusively again (#78); only this reopen waits.
                using var reopened = ReopenAfterExit.Open(dir.FullName, ReopenBudget, TimeProvider.System, out var trace);
                if (trace.Attempts > 1) Console.WriteLine($"NOTE child={child.Id} {stage} reopen needed {trace.Attempts} attempts over {trace.Waited.TotalMilliseconds:F0} ms " +
                    $"(last store open {trace.LastOpen.TotalMilliseconds:F0} ms); first refusal: {trace.FirstRefusal}");
                if (stage == "before-commit")
                {
                    using var raw = Raw(dir.FullName); using var query = raw.CreateCommand(); query.CommandText = "SELECT holds FROM rooms";
                    Check((long)query.ExecuteScalar()! != 0 && reopened.GetAsync(room.RoomId, None).Result.Version == room.Version, "killed uncommitted writer rolls back");
                }
                else
                {
                    Check(reopened.RecoverIncompleteAsync(None).Result.SequenceEqual([room.RoomId]) && reopened.RecoverIncompleteAsync(None).Result.IsEmpty,
                        "cold restart recovers committed claim once");
                    var events = Events(reopened, room).Items;
                    Check(events[^2].Turn?.Status == TurnStatus.Unknown && events[^2].Turn?.TurnId == CrashTurn &&
                        events[^1].Reason == RoomReasons.RecoveredUnknown, "cold recovery emits explicit Unknown and recoveredUnknown pause");
                }
            }
        }
    });
}
