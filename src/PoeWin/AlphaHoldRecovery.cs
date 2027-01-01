using System.Collections.Immutable;
using Poe.Collaboration.Engine.Peer;
using Poe.Collaboration.Store;
using Poe.Contracts;
using Poe.Providers;
using Poe.Runtime.Windows.Collaboration;

namespace PoeWin;

// #176 owner decisions. 13 December 2026: a usage limit or failed sign-in must not remove an account permanently. The owner
// releases one specific hold, on the operator-certificate route or in the desktop window. UsageLimited: the A02 seat hold is
// cleared after the attested reset, then the store release is appended. AuthRequired: the owner confirms the seat account signed
// in again and the seat reports a fresh Ready. 1 January 2027: the same for an Unknown turn, once this host has confirmed that
// the client is no longer running. The turn stays Unknown and is never sent again.
// Whatever a hold is for, launches that never ended in the A02 record are ended there first, on that same confirmation.
// The A02 record can also hold the seat alone: a limit noted for a turn that was stopped, or a launch whose end was not saved.
// No room recorded that, so it is listed without a room and the owner releases it in the A02 record only.

/// <summary>One enrolled native seat whose account holds the owner may release. The host resolves it from its own
/// enrollment; a browser only names it by <see cref="SeatHoldKey.Id"/>.</summary>
internal interface IAlphaSeatAccount
{
    Guid AgentId { get; }
    SeatHoldKey Key { get; }
    /// <summary>The seat's availability. Never launches a provider.</summary>
    Task<NativeSeatStatus> StatusAsync(CancellationToken cancellation);
    /// <summary>A fresh read of the A02 seat hold. Throws when the record is missing, unreadable or for another seat.</summary>
    SeatUsageHoldState ReadUsageHold();
    /// <summary>A02's clearance for this route, which reviews no launch. Throws <see cref="ArgumentException"/> when A02
    /// refuses it: a stale or early reset, or any unended launch, checked under the same lock as the write.</summary>
    void ClearUsageHold(SeatHoldClearance clearance);
    /// <summary>Whether no client of the seat is still running: no launch is pending, or all pending ones are in
    /// <paramref name="earlier"/> and the processes recorded for them have ended. Anything that cannot be told is false.</summary>
    bool LaunchesEnded(IReadOnlySet<Guid> earlier);
    /// <summary>Decides the same under the lock of the record's write, and if so ends those launches there. A usage hold stays.</summary>
    bool EndLaunches(IReadOnlySet<Guid> earlier);
}

/// <summary>Production binding of an enrolled <see cref="INativeSeat"/> to its A02 hold record.</summary>
internal sealed class NativeSeatAccount(INativeSeat seat, string holdDirectory, TimeProvider clock, ISeatProcessProbe? processes = null,
    Func<CancellationToken, Task<NativeSeatStatus>>? status = null) : IAlphaSeatAccount
{
    readonly ISeatProcessProbe processes = processes ?? SeatLaunches.Probe;
    public Guid AgentId => seat.AgentId;
    public SeatHoldKey Key => seat.HoldKey;
    public Task<NativeSeatStatus> StatusAsync(CancellationToken cancellation) => (status ?? seat.StatusAsync)(cancellation);
    public SeatUsageHoldState ReadUsageHold() => SeatUsageHoldFile.Open(holdDirectory, Key, clock).Read();
    public void ClearUsageHold(SeatHoldClearance clearance) =>
        SeatUsageHoldFile.ClearWithoutUnendedLaunches(holdDirectory, Key, clearance, clock);
    public bool LaunchesEnded(IReadOnlySet<Guid> earlier) => SeatUsageHoldFile.Open(holdDirectory, Key, clock).LaunchesEnded(earlier, processes);
    public bool EndLaunches(IReadOnlySet<Guid> earlier) => SeatUsageHoldFile.Open(holdDirectory, Key, clock).EndLaunches(earlier, processes);
}

internal sealed class AlphaHoldRecovery
{
    internal const string Unknown = "hold.unknown", Multiple = "hold.multiple", Legacy = "hold.legacy",
        Unreadable = NativeSeats.HoldUnreadableCode, NotReady = "seat.not_ready",
        SeatUnknown = "seat.unknown", SeatUnavailable = "seat.unavailable", ClientUnconfirmed = "seat.client_unconfirmed",
        ClockBehind = "hold.clock_behind";

    readonly Caller owner;
    readonly AlphaRoomService rooms;
    readonly TimeProvider clock;
    readonly ImmutableArray<IAlphaSeatAccount> seats;
    readonly Func<Guid, Guid?> providerOf;
    readonly Func<string, Guid> accountOf;
    // The launches that were pending when this host opened. It holds its store's lock, so the host that began them has gone and
    // starts nothing more. A launch of this run is never among them: after a turn that it lost, Poe is restarted first.
    readonly Dictionary<string, IReadOnlySet<Guid>> earlier = new(StringComparer.Ordinal);
    readonly SemaphoreSlim gate = new(1, 1);

    internal AlphaHoldRecovery(Caller owner, AlphaRoomService rooms, TimeProvider clock, IEnumerable<IAlphaSeatAccount> seats,
        Func<Guid, Guid?> providerOf, Func<string, Guid>? accountOf = null)
    {
        this.owner = owner;
        this.rooms = rooms;
        this.clock = clock;
        this.providerOf = providerOf;
        this.accountOf = accountOf ?? AlphaAccounts.FromHoldKey;
        this.seats = [.. seats];
        if (this.seats.Any(s => s is null || !AlphaAccounts.IsHoldKey(s.Key?.Id)) ||
            this.seats.Select(s => s.AgentId).Distinct().Count() != this.seats.Length)
            throw new ArgumentException("Alpha seat accounts need distinct agents and valid hold keys.");
        foreach (var group in this.seats.GroupBy(s => s.Key.Id, StringComparer.Ordinal)) earlier.Add(group.Key, Pending(group.First()));
    }

    // A record that cannot be read now has no launch that can be confirmed later in this run.
    static HashSet<Guid> Pending(IAlphaSeatAccount seat)
    {
        try { return [.. seat.ReadUsageHold().Pending.Select(p => p.Launch)]; }
        catch (Exception error) when (error is not OutOfMemoryException) { return []; }
    }

    internal IAlphaSeatAccount? Seat(Guid agentId) => seats.FirstOrDefault(s => s.AgentId == agentId);

    // A native seat's store account is derived from its SeatHoldKey.Id, so a hold follows the provider and Windows account
    // across re-enrollment under another agent ID. Fixture seats keep their provider ID. This digest is the Alpha Rooms
    // store's namespace only; another store (e.g. the desktop roundtable's "desktop-seat:" keys) keeps its own.
    internal Guid AccountFor(Guid agentId, Guid providerId) =>
        Seat(agentId) is { } seat ? accountOf(seat.Key.Id) : providerId;

    // Codex review 7816473856, point 2: a native seat stays held by any hold an earlier build recorded under its provider
    // registration ID. Such a hold is never re-keyed to the hold key, and this route cannot release it.
    // Every seat bound to the same hold key is the same Windows account, so it shares all of their holds.
    internal ImmutableArray<Guid> AccountsFor(Guid agentId, Guid providerId)
    {
        if (Seat(agentId) is not { } seat) return [providerId];
        return [.. Group(seat.Key.Id).Select(s => providerOf(s.AgentId)).OfType<Guid>().Prepend(providerId)
            .Prepend(accountOf(seat.Key.Id)).Distinct()];
    }

    IEnumerable<IAlphaSeatAccount> Group(string keyId) => seats.Where(s => string.Equals(s.Key.Id, keyId, StringComparison.Ordinal));

    internal async Task<NativeSeatAvailability?> AvailabilityAsync(Guid agentId, CancellationToken ct)
    {
        if (Seat(agentId) is not { } seat) return null;
        try { return (await seat.StatusAsync(ct)).Availability; }
        catch (Exception error) when (error is not (OutOfMemoryException or OperationCanceledException))
        { return NativeSeatAvailability.Unavailable; }
    }

    internal async Task<ImmutableArray<AccountView>> ListAsync(Caller caller, CancellationToken ct)
    {
        RequireOwner(caller);
        var views = ImmutableArray.CreateBuilder<AccountView>();
        foreach (var group in seats.GroupBy(s => s.Key.Id, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal))
            views.Add(await ViewAsync([.. group], ct));
        return views.ToImmutable();
    }

    // For the desktop window, which offers one release at a time: the first hold that can be released now, or else the first one
    // and why it cannot.
    internal async Task<(AlphaAccountHold? Hold, string? Blocked)> CurrentAsync(Caller caller, Guid agentId, CancellationToken ct)
    {
        RequireOwner(caller);
        if (Seat(agentId) is not { } seat) return default;
        var holds = (await HoldsAsync([.. Group(seat.Key.Id)], ct)).Holds;
        return holds.Where(h => h.Blocked is null).Concat(holds).FirstOrDefault();
    }

    /// <summary>Releases the hold that the request names. One that only the seat's record has is named by no room and sequence 0,
    /// and its release is saved there and not in the store.</summary>
    internal async Task<(AlphaHoldRelease? Release, AccountView Account)> ReleaseAsync(Caller caller, Guid key,
        AlphaHoldReleaseRequest request, CancellationToken ct)
    {
        RequireOwner(caller);
        if (key == Guid.Empty || request is null || !AlphaAccounts.IsHoldKey(request.AccountKey))
            throw new ContractException(ErrorCode.InvalidInput);
        // Only the host's own enrolled key, by exact match; never a key built from the request.
        IAlphaSeatAccount[] group = [.. Group(request.AccountKey)];
        if (group.Length == 0) throw new ContractException(ErrorCode.NotFound);

        await gate.WaitAsync(ct);
        try
        {
            if (await rooms.FindHoldReleaseAsync(owner, key, request, ct) is { } replay)
                return (replay, await ViewAsync(group, ct));
            bool seatOnly = request.RoomId == Guid.Empty && request.Sequence == 0;
            var hold = seatOnly ? await CheckSeatReleaseAsync(group, request, ct) : await rooms.CheckHoldReleaseAsync(owner, request, ct);
            if (!(await LegacyHoldsAsync(group, ct)).IsEmpty) throw new ContractException(ErrorCode.Denied);
            // The same decision the list shows, from the same kind of observation of every seat on the key.
            var observed = await ObserveAsync(group, ct);
            if (SeatBlocked(hold, observed) is { } blocked) throw new ContractException(blocked.Code);
            if (observed.Usage == "unended")
            {
                bool ended;
                try { ended = group[0].EndLaunches(earlier[request.AccountKey]); }
                catch (Exception error) when (error is not OutOfMemoryException) { throw new ContractException(ErrorCode.Unavailable); }
                if (!ended) throw new ContractException(ErrorCode.InvalidState);
                // A fresh read must show that no launch is left. What the seats report without it decides the rest.
                observed = await ObserveAsync(group, ct);
                if (observed.Usage == "unended") throw new ContractException(ErrorCode.Unavailable);
                if (SeatBlocked(hold, observed) is { } still) throw new ContractException(still.Code);
            }
            AlphaHoldEvidence evidence;
            if (hold.Reason == AlphaHoldReason.UsageLimited)
            {
                var reset = request.LimitResetObservedUtc ?? throw new ContractException(ErrorCode.Denied);
                var seat = group[0];
                var cleared = clock.GetUtcNow();
                try { seat.ClearUsageHold(new SeatHoldClearance(seat.Key, reset, UnendedLaunchesReviewed: false, cleared)); }
                catch (ArgumentException) { throw new ContractException(ErrorCode.Denied); }
                catch (Exception error) when (error is not OutOfMemoryException) { throw new ContractException(ErrorCode.Unavailable); }
                // Release the store hold only after a fresh read proves the seat hold is clear.
                if (Read(seat) is not { Held: false, Pending.Count: 0 }) throw new ContractException(ErrorCode.Unavailable);
                evidence = new(SeatHoldClearedUtc: cleared);
            }
            // No launch is pending any more, and the store pre-check required the owner's sign-in confirmation for a sign-in hold,
            // where every seat was just observed Ready.
            else evidence = hold.Reason == AlphaHoldReason.Unknown ? new(ClientEndedUtc: clock.GetUtcNow()) : new(ReadyObservedUtc: clock.GetUtcNow());
            if (seatOnly) return (null, await ViewAsync(group, CancellationToken.None));
            // After the seat-side write, finish the store write even if the request goes away.
            var release = await rooms.ReleaseHoldAsync(owner, key, request, evidence, CancellationToken.None);
            return (release, await ViewAsync(group, CancellationToken.None));
        }
        finally { gate.Release(); }
    }

    async Task<AlphaAccountHold> CheckSeatReleaseAsync(IAlphaSeatAccount[] group, AlphaHoldReleaseRequest request, CancellationToken ct)
    {
        var stored = await rooms.GetAccountHoldsAsync(owner, accountOf(group[0].Key.Id), ct);
        var hold = SeatOnly(stored, await ObserveAsync(group, ct)) ?? throw new ContractException(ErrorCode.StaleVersion);
        if (request.Reason != hold.Reason) throw new ContractException(ErrorCode.Denied);
        if (request.SignInConfirmed || request.LimitResetObservedUtc is not null != (hold.Reason == AlphaHoldReason.UsageLimited))
            throw new ContractException(ErrorCode.InvalidInput);
        return hold;
    }

    static SeatUsageHoldState Read(IAlphaSeatAccount seat)
    {
        SeatUsageHoldState? state;
        try { state = seat.ReadUsageHold(); }
        catch (Exception error) when (error is not OutOfMemoryException) { throw new ContractException(ErrorCode.Unavailable); }
        return state is { Pending: not null } ? state : throw new ContractException(ErrorCode.Unavailable);
    }

    // What the key's A02 record and each of its seats report now. Left: every unended launch is from before this host opened.
    // Ended: none is pending, or that and its client is no longer running. A status that cannot be read is null.
    // LimitedUtc is when the record noted its usage limit, or null without one.
    sealed record SeatObservation(string Usage, DateTimeOffset? LimitedUtc, bool Left, bool Ended, ImmutableArray<NativeSeatStatus?> Statuses);

    async Task<SeatObservation> ObserveAsync(IAlphaSeatAccount[] group, CancellationToken ct)
    {
        var before = earlier[group[0].Key.Id];
        string usage = "unreadable";
        DateTimeOffset? limited = null;
        bool left = false, ended = false;
        try
        {
            if (group[0].ReadUsageHold() is { Pending: { } pending } state)
            {
                (limited, left) = (state.Held ? state.HeldUtc ?? DateTimeOffset.UnixEpoch : null, pending.All(p => before.Contains(p.Launch)));
                ended = pending.Count == 0 || left && group[0].LaunchesEnded(before);
                usage = pending.Count != 0 ? "unended" : state.Held ? "held" : "clear";
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException) { (usage, limited, left, ended) = ("unreadable", null, false, false); }
        var statuses = ImmutableArray.CreateBuilder<NativeSeatStatus?>();
        foreach (var seat in group)
        {
            try { statuses.Add(await seat.StatusAsync(ct)); }
            catch (Exception error) when (error is not (OutOfMemoryException or OperationCanceledException)) { statuses.Add(null); }
        }
        return new(usage, limited, left, ended, statuses.ToImmutable());
    }

    // Codex review of #199, B1: the one seat-side decision for both the list and the route, so that the list offers a release
    // only when the route would accept it. Returns the blocked reason the list shows and the error the route returns.
    (string Reason, ErrorCode Code)? SeatBlocked(AlphaAccountHold hold, SeatObservation seats)
    {
        if (seats.Statuses.Any(s => s?.Code == AlphaNativeSeat.QualificationRequired))
            return (AlphaNativeSeat.QualificationRequired, ErrorCode.Denied);
        if (seats.Usage == "unreadable") return (Unreadable, ErrorCode.Unavailable);
        // A launch that may still run keeps every hold. A02 checks again under the lock of its write.
        if (!seats.Ended) return (ClientUnconfirmed, ErrorCode.InvalidState);
        // That is all an Unknown needs: no status and no time adds to it.
        if (hold.Reason == AlphaHoldReason.Unknown) return null;
        if (seats.Statuses.Any(s => s is null)) return (SeatUnavailable, ErrorCode.Unavailable);
        // A seat reports Unknown for as long as its record has the launch that this release ends first.
        var statuses = seats.Statuses.Where(s => seats.Usage != "unended" || s!.Availability != NativeSeatAvailability.Unknown).ToArray();
        if (statuses.Any(s => s!.Availability == NativeSeatAvailability.Unknown)) return (SeatUnknown, ErrorCode.InvalidState);
        // For a sign-in every seat on the account must report Ready. Neither that nor the reset of a limit can be seen before the hold.
        if (hold.Reason == AlphaHoldReason.AuthRequired && statuses.Any(s => s!.Availability != NativeSeatAvailability.Ready)) return (NotReady, ErrorCode.InvalidState);
        return hold.HeldUtc > clock.GetUtcNow() ? (ClockBehind, ErrorCode.InvalidState) : null;
    }

    // What the A02 record holds without a hold in the store that its release would clear. A launch of this run may be a turn that
    // is still running, so it is not one.
    static AlphaAccountHold? SeatOnly(ImmutableArray<AlphaAccountHold> stored, SeatObservation seats) =>
        seats.LimitedUtc is { } noted ? stored.Any(h => h.Reason == AlphaHoldReason.UsageLimited) ? null : InSeat(AlphaHoldReason.UsageLimited, noted)
        : seats.Usage == "unended" && seats.Left && stored.IsEmpty ? InSeat(AlphaHoldReason.Unknown, DateTimeOffset.UnixEpoch) : null;
    static AlphaAccountHold InSeat(AlphaHoldReason reason, DateTimeOffset heldUtc) => new(Guid.Empty, Guid.Empty, Guid.Empty, 0, reason, heldUtc);

    // Each hold on the account, and why it cannot be released now, or null. An Unknown that no release can name, or beside another
    // hold, keeps the whole account held.
    async Task<(ImmutableArray<(AlphaAccountHold? Hold, string? Blocked)> Holds, SeatObservation Seats)> HoldsAsync(IAlphaSeatAccount[] group, CancellationToken ct)
    {
        var holds = await rooms.GetAccountHoldsAsync(owner, accountOf(group[0].Key.Id), ct);
        var legacy = await LegacyHoldsAsync(group, ct);
        var seats = await ObserveAsync(group, ct);
        string? stored = legacy.Any(h => h.Reason == AlphaHoldReason.Unknown) ||
                holds.Any(h => h.Reason == AlphaHoldReason.Unknown && (h.Sequence == 0 || holds.Length != 1)) ? Unknown
            : !legacy.IsEmpty ? Legacy
            : holds.Length != 1 ? Multiple : null;
        var all = holds.AddRange(legacy).Select(h => ((AlphaAccountHold?)h, stored ?? SeatBlocked(h, seats)?.Reason));
        if (SeatOnly(holds.AddRange(legacy), seats) is { } only)
            all = all.Append((only, legacy.IsEmpty ? SeatBlocked(only, seats)?.Reason : Legacy));
        return ([.. all], seats);
    }

    // Holds under the provider registration IDs of the account's seats: their key before they were bound to this hold key.
    async Task<ImmutableArray<AlphaAccountHold>> LegacyHoldsAsync(IAlphaSeatAccount[] group, CancellationToken ct)
    {
        var account = accountOf(group[0].Key.Id);
        var legacy = ImmutableArray.CreateBuilder<AlphaAccountHold>();
        foreach (var provider in group.Select(s => providerOf(s.AgentId)).OfType<Guid>().Distinct())
            if (provider != account) legacy.AddRange(await rooms.GetAccountHoldsAsync(owner, provider, ct));
        return legacy.ToImmutable();
    }

    async Task<AccountView> ViewAsync(IAlphaSeatAccount[] group, CancellationToken ct)
    {
        var first = group[0];
        var (holds, seats) = await HoldsAsync(group, ct);
        var releases = await rooms.GetHoldReleasesAsync(owner, accountOf(first.Key.Id), ct);
        // The seat summary shows the most limiting report: Unknown, then a status that cannot be read, then any other.
        var shown = seats.Statuses.FirstOrDefault(s => s?.Availability == NativeSeatAvailability.Unknown)
            ?? (seats.Statuses.Any(s => s is null)
                ? new NativeSeatStatus(first.AgentId, first.Key.Provider, NativeSeatAvailability.Unavailable, SeatUnavailable) : null)
            ?? seats.Statuses.FirstOrDefault(s => s!.Availability != NativeSeatAvailability.Ready) ?? seats.Statuses[0]!;
        return new(first.Key.Id, AlphaRoomsEndpoints.Code(first.Key.Provider), [.. group.Select(s => s.AgentId)],
            new(AlphaRoomsEndpoints.Code(shown.Availability), shown.Code, seats.Usage),
            [.. holds.Select(h => new HoldView(h.Hold!.RoomId, h.Hold.Sequence, AlphaRoomsEndpoints.Code(h.Hold.Reason), h.Hold.Sequence == 0 ? null : h.Hold.AgentId,
                h.Hold.Sequence == 0 ? null : h.Hold.HeldUtc, h.Blocked is null, h.Blocked))],
            [.. releases.Select(r => new ReleaseView(r.Sequence, r.Request.RoomId, r.Request.Sequence, AlphaRoomsEndpoints.Code(r.Request.Reason),
                r.AgentId, r.HeldUtc, r.ReleasedUtc, r.Request.LimitResetObservedUtc, r.Evidence.SeatHoldClearedUtc,
                r.Request.SignInConfirmed, r.Evidence.ReadyObservedUtc, r.Evidence.ClientEndedUtc))]);
    }

    void RequireOwner(Caller caller)
    {
        if (caller != owner) throw new ContractException(ErrorCode.Unauthorized);
    }

    internal sealed record AccountView(string AccountKey, string Provider, Guid[] AgentIds, SeatView Seat, HoldView[] Holds,
        ReleaseView[] Releases);
    internal sealed record SeatView(string Availability, string? Code, string UsageHold);
    internal sealed record HoldView(Guid RoomId, long Sequence, string Reason, Guid? AgentId, DateTimeOffset? HeldUtc, bool Releasable,
        string? BlockedReason);
    internal sealed record ReleaseView(long Sequence, Guid RoomId, long HoldSequence, string Reason, Guid AgentId, DateTimeOffset HeldUtc,
        DateTimeOffset ReleasedUtc, DateTimeOffset? LimitResetObservedUtc, DateTimeOffset? SeatHoldClearedUtc, bool SignInConfirmed,
        DateTimeOffset? ReadyObservedUtc, DateTimeOffset? ClientEndedUtc);
}
