using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Poe.AgentRegistry;
using Poe.Collaboration.Engine.Peer;
using Poe.Collaboration.Store;
using Poe.Contracts;
using Poe.Runtime.Windows.Collaboration;

namespace PoeWin;

/// <summary>In-process composition for an attended local operator. Use a dedicated private directory.</summary>
internal sealed partial class DesktopRoundtable : IDisposable
{
    internal sealed class SlowCaptureException : TimeoutException;
    // Public attended approval contract. Keep the full snapshot recheck at each launch boundary.
    static readonly TimeSpan ApprovalBudget = TimeSpan.FromSeconds(5);
    internal const string EnrollmentChanged = "desktop.enrollment_changed", ClockBehind = "desktop.clock_behind";
    readonly Caller owner;
    readonly SqliteRoomStore store;
    readonly SqliteConnection registryDatabase;
    readonly TimeProvider clock;
    readonly Func<DesktopSnapshotSource, CancellationToken, Task<DesktopSnapshot>> recapture;
    readonly Dictionary<Guid, SeatBinding> seats;
    readonly AgentInventory registry;
    readonly AlphaRoomService service;
    readonly AlphaHoldRecovery holds;

    DesktopRoundtable(Caller owner, SqliteRoomStore store, SqliteConnection registryDatabase,
        IEnumerable<DesktopSeatEnrollment> enrollments, Func<DesktopSnapshotSource, CancellationToken, Task<DesktopSnapshot>> recapture,
        TimeProvider clock)
    {
        this.owner = owner;
        this.store = store;
        this.registryDatabase = registryDatabase;
        this.recapture = recapture;
        this.clock = clock;
        DesktopSeatEnrollment[] enrolled = [.. enrollments];
        seats = enrolled.Select(BindEnrollment).ToDictionary(s => s.Seat.AgentId);
        if (seats.Count > 2 || seats.Values.Select(s => s.Seat.Provider).Distinct().Count() != seats.Count ||
            seats.Values.Select(s => s.Approved.ProviderId).Distinct().Count() != seats.Count)
            throw new ContractException(ErrorCode.Denied);
        registry = new AgentInventory(registryDatabase, owner.ActorId,
            id => seats.TryGetValue(id, out var binding) ? new(binding.Approved, binding) : null, SecretScan.Matches,
            minParticipants: 1);
        service = new AlphaRoomService(store, new DesktopPolicy(), BindAgents, SecretScan.Matches, clock,
            Schedule, AuthorizeStartAsync, HasUnsuccessfulSettlement, AlphaAccounts.FromDesktopHoldKey);
        // The store is open, so its lock is this host's: a launch that is pending now was begun by a host that has gone.
        holds = new(owner, service, clock, enrolled.Select(e => e.Account).OfType<IAlphaSeatAccount>(), _ => null, AlphaAccounts.FromDesktopHoldKey);
    }

    internal static async Task<DesktopRoundtable> OpenAsync(string privateDirectory, Caller owner,
        IEnumerable<DesktopSeatEnrollment> enrollments, Func<DesktopSnapshotSource, CancellationToken, Task<DesktopSnapshot>> recapture,
        CancellationToken ct, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(enrollments);
        ArgumentNullException.ThrowIfNull(recapture);
        clock ??= TimeProvider.System;
        RoomsPilot.SelectHostSqlite();
        var store = new SqliteRoomStore(privateDirectory, clock);
        SqliteConnection? db = null;
        try
        {
            db = RoomHostFiles.OpenPrivateDatabase(privateDirectory, "desktop-registry.sqlite");
            var host = new DesktopRoundtable(owner, store, db, enrollments, recapture, clock);
            await host.service.RecoverAsync(ct);
            await host.InitializeRegistryAsync(ct);
            return host;
        }
        catch
        {
            db?.Dispose();
            store.Dispose();
            throw;
        }
    }

    async Task InitializeRegistryAsync(CancellationToken ct)
    {
        foreach (var seat in seats.Values)
        {
            var agentId = seat.Seat.AgentId;
            try
            {
                var entry = await registry.EnrollAsync(owner, agentId, ct);
                if (entry.Revision == 1 && !entry.Enabled)
                    await registry.SetEnabledAsync(owner, agentId, entry.Revision, true, ct);
            }
            // A missing, changed or unavailable seat can still leave private history available.
            catch (ContractException error) when (error.Code is ErrorCode.Denied or ErrorCode.StaleVersion or
                ErrorCode.Unavailable or ErrorCode.Conflict) { }
        }
    }

    internal async Task<ImmutableArray<DesktopSeatView>> AgentsAsync(Caller caller, CancellationToken ct)
    {
        RequireOwner(caller);
        var result = ImmutableArray.CreateBuilder<DesktopSeatView>();
        foreach (var seat in seats.Values.OrderBy(s => s.Seat.Provider))
        {
            var hold = await service.GetHoldAsync(seat.AccountId, ct);
            AgentStatus? status = null;
            try { status = await registry.InspectAsync(owner, seat.Seat.AgentId, ct); }
            catch (ContractException) { }
            var availability = hold switch
            {
                TurnStatus.Unknown => NativeSeatAvailability.Unknown,
                TurnStatus.AuthRequired => NativeSeatAvailability.AuthRequired,
                TurnStatus.UsageLimited => NativeSeatAvailability.UsageHeld,
                _ => Availability(status)
            };
            NativeSeatStatus? native = null;
            bool signIn = hold == TurnStatus.AuthRequired;
            if (signIn || hold is null && availability != NativeSeatAvailability.Ready)
            {
                try { native = await seat.StatusAsync(ct); }
                catch (Exception error) when (error is not OutOfMemoryException && !ct.IsCancellationRequested) { }
            }
            string? diagnostic = native is { Availability: var observed } && (signIn || observed == availability) ? native.Code : null;
            bool held = hold is not null || diagnostic is NativeSeats.HoldCode or NativeSeats.HoldUnreadableCode or NativeSeats.UnendedCode;
            AlphaAccountHold? releasable = null;
            if (signIn && native?.Availability == NativeSeatAvailability.Ready &&
                await service.GetAccountHoldsAsync(owner, seat.AccountId, ct) is [{ Reason: AlphaHoldReason.AuthRequired } only])
            {
                // The store refuses a release dated before its hold, so do not offer one.
                if (only.HeldUtc <= clock.GetUtcNow()) releasable = only;
                else diagnostic = ClockBehind;
            }
            else if (hold is TurnStatus.UsageLimited or TurnStatus.Unknown && holds.Seat(seat.Seat.AgentId) is not null)
            {
                var (current, blocked) = await holds.CurrentAsync(owner, seat.Seat.AgentId, ct);
                if (blocked is null) releasable = current;
                else diagnostic = blocked;
            }
            result.Add(new(seat.Seat.AgentId, seat.Approved.ProviderId, seat.Approved.ModelId, seat.Seat.Provider,
                status?.Entry.Revision ?? 0, availability, held, diagnostic, seat.VerifyEnrollment is not null, releasable));
        }
        return result.ToImmutable();
    }

    // #176 owner decisions: a usage limit or a turn without a result must not remove an account permanently either. The owner
    // names the one hold the window showed. For a usage limit, the confirmation is that the limit has reset by now. For an
    // unknown result it says nothing about the client: this host itself confirms that the client is no longer running.
    internal async Task ReleaseHoldAsync(Caller caller, Guid agentId, Guid roomId, long sequence, AlphaHoldReason reason, CancellationToken ct)
    {
        RequireOwner(caller);
        if (reason is not (AlphaHoldReason.UsageLimited or AlphaHoldReason.Unknown) || holds.Seat(agentId) is not { } account)
            throw new ContractException(ErrorCode.Denied);
        await holds.ReleaseAsync(owner, Guid.NewGuid(), new(account.Key.Id, roomId, sequence, reason,
            reason == AlphaHoldReason.UsageLimited ? clock.GetUtcNow() : null), ct);
    }

    // #176 owner decision: a failed sign-in must not remove an account permanently. The owner confirms a new sign-in and that
    // one hold is released. The seat reports Ready again only after a restart, and no status starts a client, so the
    // sign-in itself is checked before the next turn.
    internal async Task ConfirmSignInAsync(Caller caller, Guid agentId, Guid roomId, long sequence, CancellationToken ct)
    {
        RequireOwner(caller);
        if (!seats.TryGetValue(agentId, out var seat)) throw new ContractException(ErrorCode.Denied);
        var request = new AlphaHoldReleaseRequest(seat.Seat.HoldKey.Id, roomId, sequence, AlphaHoldReason.AuthRequired, SignInConfirmed: true);
        NativeSeatStatus status;
        try { status = await seat.StatusAsync(ct); }
        catch (Exception error) when (error is not OutOfMemoryException && !ct.IsCancellationRequested)
        { throw new ContractException(ErrorCode.Unavailable); }
        if (status.Availability != NativeSeatAvailability.Ready) throw new ContractException(ErrorCode.InvalidState);
        await service.ReleaseHoldAsync(owner, Guid.NewGuid(), request, new(ReadyObservedUtc: clock.GetUtcNow()), ct);
    }

    static NativeSeatAvailability Availability(AgentStatus? status) => status?.Health switch
    {
        ProviderHealth.Ready when status.Registration.Enabled && status.Registration.PolicyStatus == Entitlement.Permitted =>
            NativeSeatAvailability.Ready,
        ProviderHealth.Ready or ProviderHealth.Denied => NativeSeatAvailability.Denied,
        ProviderHealth.UsageLimited => NativeSeatAvailability.UsageHeld,
        ProviderHealth.AuthRequired => NativeSeatAvailability.AuthRequired,
        ProviderHealth.Unknown => NativeSeatAvailability.Unknown,
        _ => NativeSeatAvailability.Unavailable
    };

    internal async Task<DesktopReview> PreviewAsync(Caller caller, Guid roomId, string title, string brief,
        DesktopSnapshotSource source, ImmutableArray<(Participant Participant, long Revision)> selections,
        int deadlineMinutes, CancellationToken ct)
    {
        RequireOwner(caller);
        if (roomId == Guid.Empty || string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(brief) ||
            selections.IsDefault || selections.Length is not (1 or 2) || deadlineMinutes is < 1 or > 60)
            throw new ContractException(ErrorCode.InvalidInput);
        RequireSource(source);
        RequireSafeText(title, 256);
        RequireSafeText(brief, AlphaRooms.MaxOperatorTextBytes);
        var started = clock.GetTimestamp();
        var snapshot = await CaptureAsync(source, ct);
        if (clock.GetElapsedTime(started) >= ApprovalBudget)
            throw new SlowCaptureException();
        var plan = DesktopReviewPlan.For(selections.Length);
        var review = new DesktopReview(roomId, owner.ActorId, title, brief, snapshot,
            [.. selections.Select(s => ReviewedSeat(s.Participant, s.Revision))], deadlineMinutes,
            plan.Rounds, plan.Turns, DesktopReview.TurnSeconds, RoomLimits.Pilot.ContextBytes, plan.Attempts, plan.Sharing);
        var room = Config(review);
        ValidateReview(review, room);
        await RequireRosterAsync(review, ct);
        return review;
    }

    internal async Task<AlphaRoomSnapshot> CreateAsync(Caller caller, DesktopReview review, string consentDigest, CancellationToken ct)
    {
        RequireOwner(caller);
        ArgumentNullException.ThrowIfNull(review);
        var room = Config(review);
        ValidateReview(review, room);
        if (!string.Equals(review.ConsentDigest, consentDigest, StringComparison.Ordinal))
            throw new ContractException(ErrorCode.Denied);
        var binding = JsonSerializer.Serialize(new Consent(review, consentDigest));
        AlphaRoomSnapshot? prior = null;
        try { prior = await service.GetAsync(owner, room.RoomId, ct); }
        catch (ContractException error) when (error.Code == ErrorCode.NotFound) { }
        if (prior is null)
        {
            await RequireRosterAsync(review, ct);
            await RequireCurrentSnapshotAsync(review, ct);
        }
        return await service.CreateAsync(owner, room with { HostBinding = binding }, room.RoomId, ct);
    }

    internal Task<AlphaRoomSnapshot> CommandAsync(Caller caller, Guid roomId, long expectedVersion, Guid key,
        AlphaRoomCommand command, string? note, CancellationToken ct)
    {
        RequireOwner(caller);
        if (command == AlphaRoomCommand.EditBrief) throw new ContractException(ErrorCode.Denied);
        return service.CommandAsync(owner, roomId, expectedVersion, key, command, note, ct);
    }

    internal Task<AlphaRoomSnapshot> GetAsync(Caller caller, Guid roomId, CancellationToken ct)
    {
        RequireOwner(caller);
        return service.GetAsync(owner, roomId, ct);
    }

    internal Task<ImmutableArray<AlphaRoomSnapshot>> ListAsync(Caller caller, CancellationToken ct)
    {
        RequireOwner(caller);
        return service.ListAsync(owner, ct);
    }

    internal Task<bool> StepAsync(Caller caller, Guid roomId, CancellationToken ct)
    {
        RequireOwner(caller);
        return service.StepAsync(owner, roomId, ct);
    }

    internal Task PauseForHostStopAsync(CancellationToken ct) => service.PauseForHostStopAsync(ct);

    void RequireOwner(Caller caller)
    {
        if (caller != owner) throw new ContractException(ErrorCode.Unauthorized);
    }

    static AlphaRoomCreate Config(DesktopReview review)
    {
        if (review.Seats.IsDefault || review.Seats.Any(s => s?.Participant is null))
            throw new ContractException(ErrorCode.InvalidInput);
        var plan = DesktopReviewPlan.For(review.Seats.Length);
        return new(review.RoomId, review.Title, [.. review.Seats.Select(s => s.Participant)], review.Brief,
            new(plan.Attempts, 1, 1, 0, DateTimeOffset.UnixEpoch), plan.Mode,
            Revisions: [.. review.Seats.Select(s => s.Revision)], DeadlineMinutes: review.DeadlineMinutes,
            AccountIds: [.. review.Seats.Select(s => s.AccountId)]);
    }

    void ValidateReview(DesktopReview review, AlphaRoomCreate room)
    {
        if (review.Seats.IsDefault || review.Seats.Any(s => s?.Participant is null)) throw new ContractException(ErrorCode.Denied);
        var plan = DesktopReviewPlan.For(review.Seats.Length);
        if (review.OwnerId != owner.ActorId || review.RoomId != room.RoomId || review.Title != room.Title ||
            review.Brief != room.Brief || review.DeadlineMinutes != room.DeadlineMinutes ||
            review.DeadlineMinutes is < 1 or > 60 || review.RoundCount != plan.Rounds ||
            review.TurnCount != plan.Turns || review.MaxAttempts != plan.Attempts ||
            room.Budget.MaxWorkItems != review.MaxAttempts ||
            review.TurnTimeoutSeconds != DesktopReview.TurnSeconds || review.ContextBytes != RoomLimits.Pilot.ContextBytes ||
            review.PeerSharing != plan.Sharing || review.Snapshot is null || !IsFingerprint(review.Snapshot.Fingerprint) ||
            !review.Seats.Select(s => s.AccountId).SequenceEqual(room.AccountIds) ||
            !review.Seats.Select(s => s.Participant).SequenceEqual(room.Participants) ||
            !review.Seats.Select(s => s.Revision).SequenceEqual(room.Revisions))
            throw new ContractException(ErrorCode.Denied);
        RequireSource(review.Snapshot.Source);
        RequireSafeText(review.Title, 256);
        RequireSafeText(review.Brief, AlphaRooms.MaxOperatorTextBytes);
        RequireSafeText(review.Snapshot.Context, Wire.MaxTextBytes);
        ValidateRoster(room);
        OutgoingBase(review, DateTimeOffset.UnixEpoch).Validate();
    }

    DesktopReview Review(AlphaRoomCreate room)
    {
        Consent? consent;
        try { consent = room.HostBinding is { } json ? JsonSerializer.Deserialize<Consent>(json) : null; }
        catch (JsonException) { throw new ContractException(ErrorCode.Denied); }
        if (consent?.Review is not { } review) throw new ContractException(ErrorCode.Denied);
        ValidateReview(review, room);
        if (consent.Digest != review.ConsentDigest) throw new ContractException(ErrorCode.Denied);
        return review;
    }

    async Task AuthorizeStartAsync(Caller caller, AlphaRoomCreate room, CancellationToken ct)
    {
        RequireOwner(caller);
        var review = Review(room);
        await RequireRosterAsync(review, ct);
        await RequireCurrentSnapshotAsync(review, ct);
    }

    async Task RequireRosterAsync(DesktopReview review, CancellationToken ct)
    {
        foreach (var reviewed in review.Seats)
        {
            if (reviewed != ReviewedSeat(reviewed.Participant, reviewed.Revision) ||
                !seats[reviewed.Participant.AgentId].EnrollmentCurrent ||
                await service.IsQuarantinedAsync(reviewed.AccountId, ct))
                throw new ContractException(ErrorCode.Denied);
        }
        await registry.PrepareRosterAsync(owner, review.RoomId,
            [.. review.Seats.Select(s => new AgentSelection(s.Participant, s.Revision, TurnCapabilities))], ct);
    }

    DesktopReviewedSeat ReviewedSeat(Participant participant, long revision)
    {
        if (participant is null || revision is < 1 or > Wire.MaxExactInteger)
            throw new ContractException(ErrorCode.InvalidInput);
        if (!seats.TryGetValue(participant.AgentId, out var binding))
            throw new ContractException(ErrorCode.Denied);
        participant.Validate();
        RequireSafeText(participant.Role, 128);
        return new(participant, revision, binding.Approved.ProviderId, binding.Approved.ModelId,
            binding.Approved.ExecutionProfile, binding.Seat.Provider, binding.AccountId, binding.EnrollmentFingerprint);
    }

    async Task<DesktopSnapshot> CaptureAsync(DesktopSnapshotSource source, CancellationToken ct)
    {
        try
        {
            var snapshot = await recapture(source, ct).WaitAsync(ct);
            if (snapshot is null || snapshot.Source != source || !IsFingerprint(snapshot.Fingerprint))
                throw new ContractException(ErrorCode.Denied);
            return snapshot;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { ct.ThrowIfCancellationRequested(); throw; }
        catch (ContractException) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        { throw new ContractException(ErrorCode.Unavailable); }
    }

    async Task RequireCurrentSnapshotAsync(DesktopReview review, CancellationToken ct)
    {
        if (await CaptureAsync(review.Snapshot.Source, ct) != review.Snapshot)
            throw new ContractException(ErrorCode.StaleVersion);
    }

    static void RequireSource(DesktopSnapshotSource source)
    {
        if (source?.RepositoryPath is not { } path || !Path.IsPathFullyQualified(path) ||
            (OperatingSystem.IsWindows() && path.StartsWith(@"\\", StringComparison.Ordinal)) || !Enum.IsDefined(source.Kind))
            throw new ContractException(ErrorCode.InvalidInput);
        try
        {
            if (Path.GetFullPath(path) != path) throw new ContractException(ErrorCode.InvalidInput);
        }
        catch (ArgumentException) { throw new ContractException(ErrorCode.InvalidInput); }
        RequireSafeText(path, 4096);
    }

    static void RequireSafeText(string text, int limit)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new ContractException(ErrorCode.InvalidInput);
        if (Encoding.UTF8.GetByteCount(text) > limit) throw new ContractException(ErrorCode.TooLarge);
        if (SecretScan.Matches(text)) throw new ContractException(ErrorCode.Denied);
    }

    static bool IsFingerprint(string? value) =>
        value is { Length: 64 } && value.All(c => char.IsAsciiHexDigitLower(c));

    static SeatBinding BindEnrollment(DesktopSeatEnrollment enrollment)
    {
        var (seat, approved, fingerprint, verifyEnrollment, _) = enrollment;
        var provider = seat.Provider switch
        {
            NativeSeatProvider.Claude => "claude",
            NativeSeatProvider.Codex => "codex",
            _ => throw new ContractException(ErrorCode.Denied)
        };
        approved.Validate();
        var key = SeatHoldKey.Create(seat.Provider, seat.HoldKey.AccountSid);
        if (approved.AgentId != seat.AgentId ||
            approved.ExecutionProfile != "attended." + provider ||
            approved.Capabilities is not [Capability.StructuredResponse] || !IsFingerprint(fingerprint) || seat.HoldKey != key)
            throw new ContractException(ErrorCode.Denied);
        // The existing durable quarantine index accepts GUIDs. Derive its key from the seat's provider/account identity.
        return new(seat, approved, fingerprint, AlphaAccounts.FromDesktopHoldKey(key.Id), verifyEnrollment);
    }

    public void Dispose()
    {
        registryDatabase.Dispose();
        store.Dispose();
    }

    sealed record Consent(DesktopReview Review, string Digest);

    sealed record SeatBinding(INativeSeat Seat, AgentRegistration Approved, string EnrollmentFingerprint, Guid AccountId,
        Func<bool>? VerifyEnrollment) : IProviderAdapter
    {
        internal bool EnrollmentCurrent => VerifyEnrollment?.Invoke() ?? true;

        public Task<AgentRegistration> DiscoverAsync(CancellationToken ct) => Seat.DiscoverAsync(ct);

        internal async Task<NativeSeatStatus> StatusAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (!EnrollmentCurrent) return new(Seat.AgentId, Seat.Provider, NativeSeatAvailability.Denied, EnrollmentChanged);
            var status = await Seat.StatusAsync(ct);
            return status.AgentId == Seat.AgentId && status.Provider == Seat.Provider
                ? status : new(Seat.AgentId, Seat.Provider, NativeSeatAvailability.Denied, null);
        }

        public async Task<ProviderHealth> HealthAsync(CancellationToken ct)
        {
            var status = await StatusAsync(ct);
            return status.Availability switch
            {
                NativeSeatAvailability.Ready => ProviderHealth.Ready,
                NativeSeatAvailability.AuthRequired => ProviderHealth.AuthRequired,
                NativeSeatAvailability.UsageHeld => ProviderHealth.UsageLimited,
                NativeSeatAvailability.Denied => ProviderHealth.Denied,
                NativeSeatAvailability.Unavailable => ProviderHealth.Unavailable,
                _ => ProviderHealth.Unknown
            };
        }

        public Task<TurnResult> InvokeAsync(TurnRequest request, CancellationToken ct) => Seat.InvokeAsync(request, ct);
    }
}
