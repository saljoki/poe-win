using System.Collections.Immutable;
using Microsoft.Data.Sqlite;
using Poe.Collaboration.Store;
using Poe.Contracts;
using Poe.Contracts.V2;

internal static partial class Program
{
    static void FixtureConcurrencyRecovery()
    {
        foreach (bool effect in new[] { false, true })
            foreach (bool recovered in new[] { false, true })
                RefuseLegacyUnknown(effect, recovered);

        // A real format-2 room, including an operator brief, survives both the explicit upgrade and rollback.
        InFixture(source => InFixture(backup =>
        {
            Room room;
            using (var original = new SqliteRoomStore(source.FullName))
                room = FreshRunning(original);
            var provider = room.AllowedProviderIds.Single();
            var limits = new FixtureConcurrencyLimits(2, 2, 2, 2,
                [new(Author.AgentId, provider, Guid.NewGuid()), new(Critic.AgentId, provider, Guid.NewGuid())]);

            long Format()
            {
                using var connection = Raw(source.FullName);
                using var command = connection.CreateCommand();
                command.CommandText = "PRAGMA user_version";
                return (long)command.ExecuteScalar()!;
            }

            byte[] Snapshot(SqliteRoomStore store)
            {
                using var output = new MemoryStream();
                store.ExportAsync(room.RoomId, output, None).GetAwaiter().GetResult();
                return output.ToArray();
            }

            void RefusesBusyUpgrade(string held)
            {
                byte[] before;
                using (var original = new SqliteRoomStore(source.FullName)) before = Snapshot(original);
                Refuses(() => { using var store = SqliteRoomStore.OpenForFixtureConcurrency(source.FullName, limits); },
                    ErrorCode.HostBusy, $"format-2 upgrade refuses {held}");
                Check(Format() == 2, $"refusing {held} leaves the format at 2");
                using var after = new SqliteRoomStore(source.FullName);
                Check(Snapshot(after).AsSpan().SequenceEqual(before), $"refusing {held} preserves the room and its event history");
            }

            RefusesBusyUpgrade("an active room without a turn");
            var turn = Request(room);
            using (var original = new SqliteRoomStore(source.FullName))
            {
                room = original.ClaimAsync(turn, room.Version, None).Result.Room;
                room = Append(original, room, "pause", new StateWrite(RoomState.Paused, RoomReasons.OperatorPause));
            }
            RefusesBusyUpgrade("a paused room with an unsettled turn");

            ToolRequest action;
            ActionDecision permission;
            Guid effectToken;
            using (var original = new SqliteRoomStore(source.FullName))
            {
                room = original.CompleteAsync(room.RoomId, turn.TurnId, new(TurnStatus.Cancelled, null, null, null, []), null, None).Result;
                room = Start(original, room);
                turn = Request(room);
                room = original.ClaimAsync(turn, room.Version, None).Result.Room;
                action = new("fixture.read", room.RoomId, Author.AgentId, turn.TurnId, ImmutableDictionary<string, string>.Empty,
                    ToolEffect.Read, Guid.NewGuid());
                permission = new(Guid.NewGuid(), room.RoomId, turn.TurnId, action.IdempotencyKey,
                    action.ComputeDigest(), room.PolicyVersion, room.Version, Operator.ActorId, DateTimeOffset.UtcNow.AddHours(1),
                    PolicyDecision.Permitted);
                room = original.RecordDecisionAsync(permission, None).Result;
                effectToken = original.ClaimApprovedActionAsync(new(Author.AgentId), action, None).Result.ClaimToken!.Value;
                room = original.CompleteAsync(room.RoomId, turn.TurnId, Success("fixture answer"), Answer(turn, "fixture answer"), None).Result;
                room = Append(original, room, "pause", new StateWrite(RoomState.Paused, RoomReasons.OperatorPause));
            }
            RefusesBusyUpgrade("an unsettled effect after its turn completed");

            byte[] beforeUpgrade;
            var effectResult = new ToolResult(ToolStatus.Success, "fixture effect result", "ok");
            using (var original = new SqliteRoomStore(source.FullName))
            {
                original.CompleteActionAsync(room.RoomId, action.IdempotencyKey, effectToken, effectResult, None).Wait();
                beforeUpgrade = Snapshot(original);
            }
            foreach (var file in source.GetFiles())
                file.CopyTo(Path.Combine(backup.FullName, file.Name));

            // Force a failure late in the actual migration, after it drops the old one-host index.
            using (var connection = Raw(source.FullName))
                Sql(connection, "CREATE TABLE fixture_unverified(marker INTEGER); INSERT INTO fixture_unverified VALUES(37)");
            var failure = Thrown(() => { using var store = SqliteRoomStore.OpenForFixtureConcurrency(source.FullName, limits); },
                "interrupted fixture schema upgrade");
            Check(failure is SqliteException or ContractException, "a fixture schema collision refuses the upgrade");
            using (var connection = Raw(source.FullName))
            {
                using var verify = connection.CreateCommand();
                verify.CommandText = """
                    SELECT (SELECT marker FROM fixture_unverified)=37
                        AND EXISTS(SELECT 1 FROM sqlite_schema WHERE type='index' AND name='one_host_slot')
                        AND NOT EXISTS(SELECT 1 FROM sqlite_schema WHERE name IN ('fixture_policy','fixture_admissions','fixture_seats'))
                    """;
                Check(Format() == 2 && (long)verify.ExecuteScalar()! == 1,
                    "failed migration rolls back the format, original unique index and partially created tables");
                Sql(connection, "DROP TABLE fixture_unverified");
            }
            using (var upgraded = SqliteRoomStore.OpenForFixtureConcurrency(source.FullName, limits))
            {
                Check(Format() == 3 && Snapshot(upgraded).AsSpan().SequenceEqual(beforeUpgrade),
                    "explicit fixture upgrade preserves the paused room and every existing event byte");
                Check(upgraded.FindDecisionAsync(room.RoomId, action.IdempotencyKey, None).Result == permission,
                    "the original decision is readable after the fixture upgrade");
                var replay = upgraded.ClaimApprovedActionAsync(new(Author.AgentId), action, None).Result;
                Check(replay.Disposition == ClaimDisposition.Completed && replay.ClaimToken == null && replay.PriorResult == effectResult,
                    "the fixture upgrade preserves the old receipt without authorizing another effect");
                var newAction = action with { IdempotencyKey = Guid.NewGuid() };
                Refuses(() => upgraded.ClaimApprovedActionAsync(new(Author.AgentId), newAction, None).GetAwaiter().GetResult(), ErrorCode.Denied,
                    "the fixture-only store denies new tool effects");
                Check(upgraded.AdmitAsync(new(room.RoomId, [Author.AgentId, Critic.AgentId], 1), None).Result.Outcome == AdmissionOutcome.Admitted,
                    "the migrated paused room can obtain a fixture grant");
            }
            Refuses(() => { using var store = new SqliteRoomStore(source.FullName); }, ErrorCode.UnsupportedVersion,
                "the default constructor refuses the opt-in format");
            var changed = limits with { MaxQueued = 1 };
            Refuses(() => { using var store = SqliteRoomStore.OpenForFixtureConcurrency(source.FullName, changed); },
                ErrorCode.Conflict, "an outstanding grant pins the fixture limits across reopen");
            using (var upgraded = SqliteRoomStore.OpenForFixtureConcurrency(source.FullName, limits))
                Check(Start(upgraded, room).State == RoomState.Running, "the original grant remains usable after reopen");

            using var rollback = new SqliteRoomStore(backup.FullName);
            Check(Snapshot(rollback).AsSpan().SequenceEqual(beforeUpgrade),
                "restoring the stopped pre-upgrade directory recovers the format-2 room and exact history");
            Check(rollback.ClaimApprovedActionAsync(new(Author.AgentId), action, None).Result.PriorResult == effectResult &&
                Start(rollback, room).State == RoomState.Running,
                "the compatible backup still replays its effect receipt and starts through the default single-room path");
        }));
    }

    static void RefuseLegacyUnknown(bool effect, bool recovered) => InFixture(dir =>
    {
        Room room;
        TurnRequest turn;
        using (var legacy = new SqliteRoomStore(dir.FullName))
        {
            room = FreshRunning(legacy);
            turn = Request(room);
            room = legacy.ClaimAsync(turn, room.Version, None).Result.Room;
            if (effect)
            {
                var action = new ToolRequest("fixture.read", room.RoomId, Author.AgentId, turn.TurnId,
                    ImmutableDictionary<string, string>.Empty, ToolEffect.Read, Guid.NewGuid());
                var approval = new ActionDecision(Guid.NewGuid(), room.RoomId, turn.TurnId, action.IdempotencyKey,
                    action.ComputeDigest(), room.PolicyVersion, room.Version, Operator.ActorId,
                    DateTimeOffset.UtcNow.AddHours(1), PolicyDecision.Permitted);
                legacy.RecordDecisionAsync(approval, None).GetAwaiter().GetResult();
                var token = legacy.ClaimApprovedActionAsync(new(Author.AgentId), action, None).Result.ClaimToken!.Value;
                room = legacy.CompleteAsync(room.RoomId, turn.TurnId, Success("done"), Answer(turn, "done"), None).Result;
                if (!recovered)
                    legacy.CompleteActionAsync(room.RoomId, action.IdempotencyKey, token,
                        new ToolResult(ToolStatus.Unknown, null, "fixtureUnverified"), None).GetAwaiter().GetResult();
            }
            else if (!recovered)
                room = legacy.CompleteAsync(room.RoomId, turn.TurnId,
                    new TurnResult(TurnStatus.Unknown, null, null, "fixtureUnverified", []), null, None).Result;
            if (!recovered)
                Append(legacy, room, "pause", new StateWrite(RoomState.Paused, RoomReasons.OperatorPause));
        }
        if (recovered)
        {
            using var restarted = new SqliteRoomStore(dir.FullName);
            Check(restarted.RecoverIncompleteAsync(None).Result.SequenceEqual([room.RoomId]),
                "legacy recovery settles the original active claim");
        }
        var kind = $"{(recovered ? "recovered" : "completed")} Unknown {(effect ? "effect" : "turn")}";
        var provider = room.AllowedProviderIds.Single();
        var limits = new FixtureConcurrencyLimits(2, 2, 2, 2,
            [new(Author.AgentId, provider, Guid.NewGuid()), new(Critic.AgentId, provider, Guid.NewGuid())]);
        Refuses(() => { using var upgraded = SqliteRoomStore.OpenForFixtureConcurrency(dir.FullName, limits); },
            ErrorCode.HostBusy, $"format-2 upgrade refuses a {kind} without cleanup evidence");
        using var unchanged = new SqliteRoomStore(dir.FullName);
        Check(unchanged.GetAsync(room.RoomId, None).Result.State == RoomState.Paused,
            $"refusing the {kind} preserves the paused format-2 room");
    });
}
