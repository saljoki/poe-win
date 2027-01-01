using System.Collections.Immutable;
using Poe.Collaboration.Engine.Peer;
using Poe.Contracts;

namespace Poe.Collaboration.Store;

// #176 owner decisions: release one named hold as an appended record. Room history is never edited, so the turn of an Unknown
// hold stays Unknown, and alpha_quarantine is never trimmed, so a reader without releases still holds the account.
public sealed partial class SqliteRoomStore
{
    static readonly TimeSpan AlphaReadyWindow = TimeSpan.FromMinutes(1);
    const string AlphaUnreleased = "NOT EXISTS(SELECT 1 FROM alpha_releases r WHERE r.room=h.room AND r.hold=h.seq)";

    static AlphaHoldReason AlphaReason(TurnStatus status) => status switch
    {
        TurnStatus.UsageLimited => AlphaHoldReason.UsageLimited,
        TurnStatus.AuthRequired => AlphaHoldReason.AuthRequired,
        _ => AlphaHoldReason.Unknown
    };

    // A legacy index row that no indexed settlement explains, e.g. after a partial restore. It holds as Unknown.
    static bool AlphaUnexplained(Queries q, Guid? seat, Guid account) => q.Number("""
        SELECT EXISTS(SELECT 1 FROM alpha_quarantine x WHERE
          (x.kind=0 AND x.id=$1 AND NOT EXISTS(SELECT 1 FROM alpha_holds h WHERE h.seat=x.id))
          OR (x.kind BETWEEN 1 AND 4 AND x.id=$2 AND
              NOT EXISTS(SELECT 1 FROM alpha_holds h WHERE h.account=x.id AND (x.kind=1 OR h.reason=x.kind))))
        """, seat, account) != 0;

    static AlphaAccountHold AlphaHoldRow(object[] row) => new(Guid.Parse((string)row[3]), Guid.Parse((string)row[2]),
        Guid.Parse((string)row[0]), (long)row[1], (AlphaHoldReason)(long)row[4], new DateTimeOffset((long)row[5], TimeSpan.Zero));

    // Unreleased holds on the account, from every owner's rooms unless an owner is given.
    static List<AlphaAccountHold> AlphaOutstanding(Queries q, Guid account, Guid? owner)
    {
        var holds = q.Rows($"""
            SELECT h.room,h.seq,h.seat,h.account,h.reason,h.at FROM alpha_holds h
            WHERE h.account=$1 AND {AlphaUnreleased}
              AND ($2 IS NULL OR EXISTS(SELECT 1 FROM alpha_rooms o WHERE o.id=h.room AND o.owner=$2))
            ORDER BY h.at, h.room, h.seq
            """, account, owner).Select(AlphaHoldRow).ToList();
        if (AlphaUnexplained(q, null, account))
            holds.Add(new(account, Guid.Empty, Guid.Empty, 0, AlphaHoldReason.Unknown, DateTimeOffset.UnixEpoch));
        return holds;
    }

    internal Task<ImmutableArray<AlphaAccountHold>> AlphaAccountHoldsAsync(Guid owner, Guid account, CancellationToken ct) =>
        Transaction(ct, false, q => AlphaOutstanding(q, account, owner).ToImmutableArray());

    internal Task<ImmutableArray<AlphaHoldRelease>> AlphaHoldReleasesAsync(Guid owner, Guid account, CancellationToken ct) =>
        Transaction(ct, false, q => q.Rows("""
            SELECT data FROM alpha_releases WHERE account=$1 AND owner=$2 ORDER BY seq
            """, account, owner).Select(row => AlphaDecode<AlphaHoldRelease>(row[0])).ToImmutableArray());

    static AlphaHoldRelease? AlphaReleaseReplay(Queries q, Guid owner, Guid key, AlphaHoldReleaseRequest request)
    {
        var row = q.One("SELECT digest,data FROM alpha_releases WHERE owner=$1 AND key=$2", owner, key);
        if (row is null) return null;
        Require((string)row[0] == AlphaDigest(request), ErrorCode.Conflict);
        return AlphaDecode<AlphaHoldRelease>(row[1]);
    }

    internal Task<AlphaHoldRelease?> AlphaFindReleaseAsync(Guid owner, Guid key, AlphaHoldReleaseRequest request, CancellationToken ct) =>
        Transaction(ct, false, q => AlphaReleaseReplay(q, owner, key, request));

    internal Task<AlphaAccountHold> AlphaCheckReleaseAsync(Guid owner, AlphaHoldReleaseRequest request, Func<string, Guid> accountOf,
        DateTimeOffset now, CancellationToken ct) => Transaction(ct, false, q => AlphaReleasable(q, owner, request, accountOf, now));

    // Every guard the owner decision names, evaluated against the current index and releases.
    static AlphaAccountHold AlphaReleasable(Queries q, Guid owner, AlphaHoldReleaseRequest request, Func<string, Guid> accountOf,
        DateTimeOffset now)
    {
        if (request is null) throw new ContractException(ErrorCode.InvalidInput);
        Require(AlphaAccounts.IsHoldKey(request.AccountKey) && request.RoomId != Guid.Empty && request.Sequence > 0 &&
            Enum.IsDefined(request.Reason));
        var row = q.One("""
            SELECT h.room,h.seq,h.seat,h.account,h.reason,h.at FROM alpha_holds h JOIN alpha_rooms o ON o.id=h.room
            WHERE h.room=$1 AND h.seq=$2 AND o.owner=$3
            """, request.RoomId, request.Sequence, owner) ?? throw new ContractException(ErrorCode.NotFound);
        var hold = AlphaHoldRow(row);
        // Another provider or Windows account never reaches this hold: the key must hash to the hold's account.
        Require(hold.AccountId == accountOf(request.AccountKey), ErrorCode.Denied);
        Require(hold.Reason == request.Reason, ErrorCode.Denied);
        Require(q.Number("SELECT EXISTS(SELECT 1 FROM alpha_releases WHERE room=$1 AND hold=$2)",
            request.RoomId, request.Sequence) == 0, ErrorCode.StaleVersion);
        var outstanding = AlphaOutstanding(q, hold.AccountId, null);
        // Another Unknown, or an index row that no settlement explains (sequence 0), keeps the account held whatever is named.
        Require(outstanding.All(h => h.Reason != AlphaHoldReason.Unknown || h == hold), ErrorCode.Denied);
        // The named hold must be the account's only current hold: a more recent or second hold is never released by it.
        Require(outstanding is [var only] && only.RoomId == hold.RoomId && only.Sequence == hold.Sequence, ErrorCode.StaleVersion);
        if (hold.Reason == AlphaHoldReason.UsageLimited)
        {
            Require(!request.SignInConfirmed && request.LimitResetObservedUtc is not { Offset.Ticks: not 0 });
            Require(request.LimitResetObservedUtc is { } reset && reset > hold.HeldUtc && reset <= now, ErrorCode.Denied);
        }
        else
        {
            Require(request.LimitResetObservedUtc is null);
            // For an Unknown turn the host supplies the evidence, and the request carries no statement of its own.
            if (hold.Reason == AlphaHoldReason.Unknown) Require(!request.SignInConfirmed);
            else Require(request.SignInConfirmed, ErrorCode.Denied);
        }
        return hold;
    }

    internal Task<AlphaHoldRelease> AlphaReleaseAsync(Guid owner, Guid key, AlphaHoldReleaseRequest request, AlphaHoldEvidence evidence,
        Func<string, Guid> accountOf, DateTimeOffset now, CancellationToken ct) => Transaction(ct, true, q =>
    {
        if (evidence is null) throw new ContractException(ErrorCode.InvalidInput);
        Require(key != Guid.Empty);
        if (AlphaReleaseReplay(q, owner, key, request) is { } replay) return replay;
        var hold = AlphaReleasable(q, owner, request, accountOf, now);
        Require(hold.Reason switch
        {
            // The host cleared the A02 seat hold after the attested reset and before this write.
            AlphaHoldReason.UsageLimited => evidence is { ReadyObservedUtc: null, ClientEndedUtc: null, SeatHoldClearedUtc: { Offset.Ticks: 0 } cleared } &&
                cleared >= request.LimitResetObservedUtc!.Value && cleared <= now,
            // The host read a fresh Ready status after the owner confirmed the seat account signed in again.
            AlphaHoldReason.AuthRequired => evidence is { SeatHoldClearedUtc: null, ClientEndedUtc: null, ReadyObservedUtc: { Offset.Ticks: 0 } ready } &&
                ready >= hold.HeldUtc && ready <= now && now - ready <= AlphaReadyWindow,
            // The host confirmed just now that no client is running, and the seat's record has no launch left. That says nothing about
            // time, so a clock that was ahead when the turn was lost does not matter.
            AlphaHoldReason.Unknown => evidence is { SeatHoldClearedUtc: null, ReadyObservedUtc: null, ClientEndedUtc: { Offset.Ticks: 0 } ended } &&
                ended <= now && now - ended <= AlphaReadyWindow,
            _ => false
        }, ErrorCode.Denied);
        long sequence = q.Number("SELECT coalesce(max(seq),0)+1 FROM alpha_releases");
        var release = new AlphaHoldRelease(sequence, owner, key, hold.AccountId, hold.AgentId, request, evidence, hold.HeldUtc, now);
        q.Execute("INSERT INTO alpha_releases VALUES($1,$2,$3,$4,$5,$6,$7,$8)", sequence, owner, key, AlphaDigest(request),
            request.RoomId, request.Sequence, hold.AccountId, AlphaEncode(release));
        return release;
    });
}
