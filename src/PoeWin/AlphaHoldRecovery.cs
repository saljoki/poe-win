using System.Collections.Immutable;
using Poe.Collaboration.Engine.Peer;
using Poe.Collaboration.Store;
using Poe.Contracts;
using Poe.Providers;
using Poe.Runtime.Windows.Collaboration;

namespace PoeWin;

// #176 owner decision (13 Dec 2026): a usage limit or failed sign-in must not remove an account permanently. The owner
// releases one specific hold on the operator-certificate route only. UsageLimited: the A02 seat hold is cleared after the
// attested reset, then the store release is appended. AuthRequired: the owner confirms the seat account signed in again
// and the seat reports a fresh Ready. Unknown is never released here; its incident path is unchanged.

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
}

/// <summary>Production binding of an enrolled <see cref="INativeSeat"/> to its A02 hold record.</summary>
internal sealed class NativeSeatAccount(INativeSeat seat, string holdDirectory, TimeProvider clock) : IAlphaSeatAccount
{
    public Guid AgentId => seat.AgentId;
    public SeatHoldKey Key => seat.HoldKey;
    public Task<NativeSeatStatus> StatusAsync(CancellationToken cancellation) => seat.StatusAsync(cancellation);
    public SeatUsageHoldState ReadUsageHold() => SeatUsageHoldFile.Open(holdDirectory, Key, clock).Read();
    public void ClearUsageHold(SeatHoldClearance clearance) =>
        SeatUsageHoldFile.ClearWithoutUnendedLaunches(holdDirectory, Key, clearance, clock);
}

internal sealed class AlphaHoldRecovery
{
    internal const string Unknown = "hold.unknown", Multiple = "hold.multiple", Legacy = "hold.legacy",
        Unended = NativeSeats.UnendedCode, Unreadable = NativeSeats.HoldUnreadableCode, NotReady = "seat.not_ready";

    readonly Caller owner;
    readonly AlphaRoomService rooms;
    readonly TimeProvider clock;
    readonly ImmutableArray<IAlphaSeatAccount> seats;
    readonly Func<Guid, Guid?> providerOf;
    readonly SemaphoreSlim gate = new(1, 1);

    internal AlphaHoldRecovery(Caller owner, AlphaRoomService rooms, TimeProvider clock, IEnumerable<IAlphaSeatAccount> seats,
        Func<Guid, Guid?> providerOf)
    {
        this.owner = owner;
        this.rooms = rooms;
        this.clock = clock;
        this.providerOf = providerOf;
        this.seats = [.. seats];
        if (this.seats.Any(s => s is null || !AlphaAccounts.IsHoldKey(s.Key?.Id)) ||
            this.seats.Select(s => s.AgentId).Distinct().Count() != this.seats.Length)
            throw new ArgumentException("Alpha seat accounts need distinct agents and valid hold keys.");
    }

    internal IAlphaSeatAccount? Seat(Guid agentId) => seats.FirstOrDefault(s => s.AgentId == agentId);

    // A native seat's store account is derived from its SeatHoldKey.Id, so a hold follows the provider and Windows account
    // across re-enrollment under another agent ID. Fixture seats keep their provider ID. This digest is the Alpha Rooms
    // store's namespace only; another store (e.g. the desktop roundtable's "desktop-seat:" keys) keeps its own.
    internal Guid AccountFor(Guid agentId, Guid providerId) =>
        Seat(agentId) is { } seat ? AlphaAccounts.FromHoldKey(seat.Key.Id) : providerId;

    // Codex review 7816473856, point 2: a native seat stays held by any hold an earlier build recorded under its provider
    // registration ID. Such a hold is never re-keyed to the hold key, and this route cannot release it.
    // Every seat bound to the same hold key is the same Windows account, so it shares all of their holds.
    internal ImmutableArray<Guid> AccountsFor(Guid agentId, Guid providerId)
    {
        if (Seat(agentId) is not { } seat) return [providerId];
        return [.. Group(seat.Key.Id).Select(s => providerOf(s.AgentId)).OfType<Guid>().Prepend(providerId)
            .Prepend(AlphaAccounts.FromHoldKey(seat.Key.Id)).Distinct()];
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

    internal async Task<(AlphaHoldRelease Release, AccountView Account)> ReleaseAsync(Caller caller, Guid key,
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
            var hold = await rooms.CheckHoldReleaseAsync(owner, request, ct);
            if (!(await LegacyHoldsAsync(group, ct)).IsEmpty) throw new ContractException(ErrorCode.Denied);
            AlphaHoldEvidence evidence;
            if (hold.Reason == AlphaHoldReason.UsageLimited)
            {
                var reset = request.LimitResetObservedUtc ?? throw new ContractException(ErrorCode.Denied);
                var seat = group[0];
                // An unended launch is an Unknown outcome: its incident path is unchanged, so this route never clears it.
                // This read gives the clear refusal; A02 checks again under the lock of its write.
                if (Read(seat).Pending.Count != 0) throw new ContractException(ErrorCode.Denied);
                foreach (var each in group)
                    if (await Status(each, ct) == NativeSeatAvailability.Unknown) throw new ContractException(ErrorCode.InvalidState);
                var cleared = clock.GetUtcNow();
                try { seat.ClearUsageHold(new SeatHoldClearance(seat.Key, reset, UnendedLaunchesReviewed: false, cleared)); }
                catch (ArgumentException) { throw new ContractException(ErrorCode.Denied); }
                catch (Exception error) when (error is not OutOfMemoryException) { throw new ContractException(ErrorCode.Unavailable); }
                // Release the store hold only after a fresh read proves the seat hold is clear.
                if (Read(seat) is not { Held: false, Pending.Count: 0 }) throw new ContractException(ErrorCode.Unavailable);
                evidence = new(SeatHoldClearedUtc: cleared);
            }
            else
            {
                // The store pre-check required the owner's sign-in confirmation. Every seat on the account must now be Ready.
                foreach (var each in group)
                    if (await Status(each, ct) != NativeSeatAvailability.Ready) throw new ContractException(ErrorCode.InvalidState);
                evidence = new(ReadyObservedUtc: clock.GetUtcNow());
            }
            // After the seat-side write, finish the store write even if the request goes away.
            var release = await rooms.ReleaseHoldAsync(owner, key, request, evidence, CancellationToken.None);
            return (release, await ViewAsync(group, CancellationToken.None));
        }
        finally { gate.Release(); }
    }

    static SeatUsageHoldState Read(IAlphaSeatAccount seat)
    {
        SeatUsageHoldState? state;
        try { state = seat.ReadUsageHold(); }
        catch (Exception error) when (error is not OutOfMemoryException) { throw new ContractException(ErrorCode.Unavailable); }
        return state is { Pending: not null } ? state : throw new ContractException(ErrorCode.Unavailable);
    }

    static async Task<NativeSeatAvailability> Status(IAlphaSeatAccount seat, CancellationToken ct)
    {
        try { return (await seat.StatusAsync(ct)).Availability; }
        catch (Exception error) when (error is not (OutOfMemoryException or OperationCanceledException))
        { throw new ContractException(ErrorCode.Unavailable); }
    }

    // Holds under the provider registration IDs of the account's seats: their key before they were bound to this hold key.
    async Task<ImmutableArray<AlphaAccountHold>> LegacyHoldsAsync(IAlphaSeatAccount[] group, CancellationToken ct)
    {
        var account = AlphaAccounts.FromHoldKey(group[0].Key.Id);
        var legacy = ImmutableArray.CreateBuilder<AlphaAccountHold>();
        foreach (var provider in group.Select(s => providerOf(s.AgentId)).OfType<Guid>().Distinct())
            if (provider != account) legacy.AddRange(await rooms.GetAccountHoldsAsync(owner, provider, ct));
        return legacy.ToImmutable();
    }

    async Task<AccountView> ViewAsync(IAlphaSeatAccount[] group, CancellationToken ct)
    {
        var first = group[0];
        var account = AlphaAccounts.FromHoldKey(first.Key.Id);
        var holds = await rooms.GetAccountHoldsAsync(owner, account, ct);
        var legacy = await LegacyHoldsAsync(group, ct);
        var releases = await rooms.GetHoldReleasesAsync(owner, account, ct);
        string usage;
        try { usage = first.ReadUsageHold() is { Pending: { } pending } state ? pending.Count != 0 ? "unended" : state.Held ? "held" : "clear" : "unreadable"; }
        catch (Exception error) when (error is not OutOfMemoryException) { usage = "unreadable"; }
        NativeSeatStatus? status = null;
        foreach (var seat in group)
        {
            NativeSeatStatus observed;
            try { observed = await seat.StatusAsync(ct); }
            catch (Exception error) when (error is not (OutOfMemoryException or OperationCanceledException))
            { observed = new(seat.AgentId, seat.Key.Provider, NativeSeatAvailability.Unavailable, NotReady); }
            if (status is null || status.Availability == NativeSeatAvailability.Ready) status = observed;
        }
        bool unknown = holds.Concat(legacy).Any(h => h.Reason == AlphaHoldReason.Unknown);
        string? Blocked(AlphaAccountHold hold) =>
            hold.Reason == AlphaHoldReason.Unknown || unknown ? Unknown
            : !legacy.IsEmpty ? Legacy
            : holds.Length != 1 ? Multiple
            : hold.Reason == AlphaHoldReason.UsageLimited ? usage switch { "unended" => Unended, "unreadable" => Unreadable, _ => null }
            : status!.Availability != NativeSeatAvailability.Ready ? NotReady : null;
        return new(first.Key.Id, AlphaRoomsEndpoints.Code(first.Key.Provider), [.. group.Select(s => s.AgentId)],
            new(AlphaRoomsEndpoints.Code(status!.Availability), status.Code, usage),
            [.. holds.Concat(legacy).Select(h => new HoldView(h.RoomId, h.Sequence, AlphaRoomsEndpoints.Code(h.Reason),
                h.Sequence == 0 ? null : h.AgentId, h.Sequence == 0 ? null : h.HeldUtc, Blocked(h) is null, Blocked(h)))],
            [.. releases.Select(r => new ReleaseView(r.Sequence, r.Request.RoomId, r.Request.Sequence, AlphaRoomsEndpoints.Code(r.Request.Reason),
                r.AgentId, r.HeldUtc, r.ReleasedUtc, r.Request.LimitResetObservedUtc, r.Evidence.SeatHoldClearedUtc,
                r.Request.SignInConfirmed, r.Evidence.ReadyObservedUtc))]);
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
        DateTimeOffset? ReadyObservedUtc);
}
