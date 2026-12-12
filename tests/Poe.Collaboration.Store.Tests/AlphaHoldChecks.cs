using Poe.Collaboration.Engine.Peer;
using Poe.Collaboration.Store;
using Poe.Contracts;

internal static partial class Program
{
    static async Task AlphaAccountHolds()
    {
        await AlphaIncompleteHistory();
        foreach (var status in new[] { TurnStatus.AuthRequired, TurnStatus.UsageLimited, TurnStatus.Unknown })
        {
            var dir = FixtureDirectory.Create();
            var input = AlphaInput(2);
            int calls = 0;
            try
            {
                using (var db = new SqliteRoomStore(dir.FullName))
                {
                    var service = new AlphaRoomService(db, new AllowAlpha(), (_, config) =>
                        config.Participants.Select(p => new AlphaSeat(p.AgentId, (_, _) =>
                        {
                            calls++;
                            return Task.FromResult(new PeerOutcome(status, null, [], []));
                        })), _ => false, cancelOnly: state => state.Items.Any(i => i.State == PeerItemState.Settled));
                    var running = await AlphaStart(service, input);
                    var key = Guid.NewGuid();
                    var steered = await AlphaDo(service, running, AlphaRoomCommand.Steer, "Continue", key);
                    await service.StepAsync(Operator, input.RoomId, None);
                    var paused = await service.GetAsync(Operator, input.RoomId, None);
                    Check(calls == 1 && paused.State.State == PeerRoomState.Paused &&
                        await service.GetHoldAsync(input.AccountIds[0], None) == status &&
                        await service.GetHoldAsync(input.AccountIds[1], None) is null,
                        $"{status} immediately holds just the settled account");
                    var retry = await AlphaDo(service, running, AlphaRoomCommand.Steer, "Continue", key);
                    Check(retry.State.Version == steered.State.Version, $"{status} preserves a pre-hold steer receipt");
                    Refuses(() => AlphaDo(service, paused, AlphaRoomCommand.Resume).GetAwaiter().GetResult(),
                        ErrorCode.Denied, $"{status} cancel-only policy refuses resume");
                    Refuses(() => AlphaDo(service, paused, AlphaRoomCommand.Steer, "Continue").GetAwaiter().GetResult(),
                        ErrorCode.Denied, $"{status} cancel-only policy refuses steer");
                    await AlphaDo(service, paused, AlphaRoomCommand.Cancel);
                }

                // Simulate the older build's complete history with no usage or auth index.
                using (var raw = Raw(dir.FullName))
                {
                    if (status == TurnStatus.Unknown)
                    {
                        // History may include an earlier auth stop on the same account.
                        Sql(raw, "INSERT INTO alpha_quarantine SELECT 3,id FROM alpha_quarantine WHERE kind=1");
                        Sql(raw, "DELETE FROM alpha_quarantine WHERE kind=4");
                    }
                    else Sql(raw, "DELETE FROM alpha_quarantine");
                }
                using (var db = new SqliteRoomStore(dir.FullName))
                {
                    var service = Alpha(db, (_, _) => throw new Exception("unexpected dispatch"));
                    Check(await service.GetHoldAsync(input.AccountIds[0], None) == status,
                        $"{status} restored from cancelled history on upgrade");
                    var alias = AlphaInput(2);
                    alias = alias with { AccountIds = [input.AccountIds[0], alias.AccountIds[1]] };
                    Refuses(() => AlphaStart(service, alias).GetAwaiter().GetResult(), ErrorCode.Denied,
                        $"{status} blocks a new room with a renamed seat after restart");
                }
            }
            finally { dir.Delete(true); }
        }
    }

    static async Task AlphaIncompleteHistory()
    {
        foreach (var (change, code, name) in new[]
        {
            ("DROP INDEX alpha_host_slot", ErrorCode.Unavailable, "missing host slot index"),
            ("DROP TRIGGER alpha_events_delete", ErrorCode.Unavailable, "missing immutability trigger"),
            ("DROP TRIGGER alpha_guard_legacy_slot", ErrorCode.Unavailable, "missing legacy slot trigger"),
            ("""
                INSERT INTO alpha_events(room,seq,data)
                SELECT room,seq+1,CAST(json_set(CAST(data AS TEXT),'$.Kind',9999,'$.Sequence',seq+1) AS BLOB)
                FROM alpha_events ORDER BY seq DESC LIMIT 1
                """, ErrorCode.UnsupportedVersion, "unknown event kind")
        })
        {
            var dir = FixtureDirectory.Create();
            try
            {
                using (var db = new SqliteRoomStore(dir.FullName))
                {
                    var service = Alpha(db, (work, _) => Task.FromResult(Reply(work)));
                    var room = await AlphaStart(service, AlphaInput(2));
                    await AlphaDo(service, room, AlphaRoomCommand.Cancel);
                }
                using (var raw = Raw(dir.FullName)) Sql(raw, change);
                using var reopened = new SqliteRoomStore(dir.FullName);
                var recovering = Alpha(reopened, (_, _) => throw new Exception("unexpected dispatch"));
                Refuses(() => recovering.RecoverAsync(None).GetAwaiter().GetResult(), code, $"startup refuses {name}");
            }
            finally { dir.Delete(true); }
        }
    }
}
