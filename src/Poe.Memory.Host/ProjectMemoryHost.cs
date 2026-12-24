using Poe.Contracts;

namespace Poe.Memory.Host;

// C27 supplies a private store and trusted state. No provider, route or external export is registered here.
public sealed class ProjectMemoryHost : IDisposable
{
    static readonly TimeSpan WipeRetry = TimeSpan.FromHours(1);
    readonly object gate = new();
    readonly ProjectMemory store;
    readonly FileStream directoryLease, controlLease;
    readonly IMemoryAuthority authority;
    readonly TimeProvider clock;
    readonly IMemoryFreshness freshness;
    MemoryCheckpoint checkpoint;
    readonly Dictionary<Guid, (OperatorGrant Grant, Guid Handle)> operators = [];
    bool stopped, fenceAttempted;
    readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    ITimer? maintenance;
    // C27 supervises the returned host until a clean shutdown or a failed maintenance/witness operation.
    public Task Completion => completion.Task;

    ProjectMemoryHost(ProjectMemory store, FileStream directoryLease, FileStream controlLease, IMemoryAuthority authority,
        IMemoryFreshness freshness, MemoryCheckpoint checkpoint, TimeProvider clock)
    {
        this.store = store;
        this.directoryLease = directoryLease;
        this.controlLease = controlLease;
        this.authority = authority;
        this.clock = clock;
        this.freshness = freshness;
        this.checkpoint = checkpoint;
        store.BeforeControlCommit = FenceCheckpoint;
    }

    // Kept internal to exercise recovery of databases produced by earlier builds in the migration fixtures.
    internal static ProjectMemoryHost? Start(bool enabled, string privateDirectory, string controlDirectory,
        Func<IEnumerable<MemoryRevision>> currentSources, IMemoryAuthority authority, IMemoryFreshness freshness, TimeProvider? clock = null)
        => Open(enabled, privateDirectory, controlDirectory, currentSources, authority, freshness, clock, null, null);

    // Production enrollment pins the lineage independently of both the SQLite files and the witness read.
    public static ProjectMemoryHost? Start(bool enabled, string privateDirectory, string controlDirectory,
        Func<IEnumerable<MemoryRevision>> currentSources, IMemoryAuthority authority, IMemoryFreshness freshness,
        TimeProvider clock, Guid enrolledLineage, MemoryOpenMode mode)
    {
        if (!enabled) return null;
        if (enrolledLineage == Guid.Empty || !Enum.IsDefined(mode))
            throw new ArgumentException("Invalid project memory enrollment");
        return Open(true, privateDirectory, controlDirectory, currentSources, authority, freshness, clock, enrolledLineage, mode);
    }

    static ProjectMemoryHost? Open(bool enabled, string privateDirectory, string controlDirectory,
        Func<IEnumerable<MemoryRevision>> currentSources, IMemoryAuthority authority, IMemoryFreshness freshness,
        TimeProvider? clock, Guid? enrolledLineage, MemoryOpenMode? mode)
    {
        if (!enabled) return null;
        ArgumentNullException.ThrowIfNull(authority);
        ArgumentNullException.ThrowIfNull(freshness);
        var time = clock ?? throw new ArgumentNullException(nameof(clock), "An enabled memory host requires a trusted clock");
        MemoryDirectory.RequireSeparateDirectories(privateDirectory, controlDirectory);
        var lease = MemoryDirectory.Claim(privateDirectory, MemoryDirectory.Database);
        FileStream? controlLease = null;
        ProjectMemory? store = null;
        ProjectMemoryHost? host = null;
        try
        {
            controlLease = MemoryDirectory.Claim(controlDirectory, MemoryDirectory.ControlDatabase);
            var checkpoint = freshness.Read();
            if (checkpoint is null || !checkpoint.IsValid())
                throw new InvalidOperationException("Independent project memory checkpoint unavailable");
            if (enrolledLineage.HasValue && checkpoint.Lineage != enrolledLineage.Value)
                throw new InvalidOperationException("Independent checkpoint does not match the enrolled memory lineage");
            if (mode == MemoryOpenMode.ProvisionNew && checkpoint != new MemoryCheckpoint(checkpoint.Lineage, 0))
                throw new InvalidOperationException("New project memory enrollment requires an unused, committed checkpoint");
            var contentPath = Path.Combine(privateDirectory, MemoryDirectory.Database);
            var controlPath = Path.Combine(controlDirectory, MemoryDirectory.ControlDatabase);
            if (mode.HasValue)
            {
                MemoryDirectory.VerifyOpenMode(contentPath, mode.Value);
                MemoryDirectory.VerifyOpenMode(controlPath, mode.Value);
            }
            MemoryDirectory.PrepareDatabase(contentPath, mode);
            MemoryDirectory.PrepareDatabase(controlPath, mode);
            store = new ProjectMemory(contentPath, () => DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime),
                hostControlled: true, requireBinding: mode == MemoryOpenMode.Reopen);
            bool abandoning = store.BindNoteControls(controlPath, checkpoint.Lineage,
                checkpoint.Generation, checkpoint.ReservationId, checkpoint.Phase == MemoryCheckpointPhase.Pending,
                checkpoint.PredecessorGeneration, checkpoint.PredecessorReservationId, checkpoint.AbandonmentId);
            store.ReplaySources(() =>
            {
                foreach (var revision in currentSources()) revision.Apply(store);
            });
            host = new ProjectMemoryHost(store, lease, controlLease, authority, freshness, checkpoint, time);
            host.StartMaintenance(abandoning, mode.HasValue);
            return host;
        }
        catch
        {
            if (host is not null) host.Dispose();
            else
            {
                try { store?.Dispose(); } finally { controlLease?.Dispose(); lease.Dispose(); }
            }
            throw;
        }
    }

    public void Observe(MemoryRevision revision)
    {
        lock (gate)
        {
            EnsureRunning();
            try { revision.Apply(store); }
            catch (Exception e)
            {
                // The projection may have missed a revocation. Only a fresh, complete replay can reopen it.
                Stop(e);
                throw;
            }
        }
    }

    public byte[]? Recall(Guid claimedTurn, string keywords)
    {
        lock (gate)
        {
            EnsureRunning();
            var grant = authority.ResolveTurn(claimedTurn);
            if (claimedTurn == Guid.Empty || grant == null || grant.Turn.TurnId != claimedTurn ||
                grant.Turn.DeadlineUtc <= clock.GetUtcNow()) throw Denied();
            var handle = store.RegisterAgent(grant.Room, grant.Registration, grant.Clearance);
            byte[]? packet;
            try { packet = store.ContextForTurn(handle, grant.Turn, grant.Room, grant.Registration, grant.Clearance, keywords); }
            finally { store.Revoke(handle); }
            ConfirmReadableCheckpoint();
            if (grant.Turn.DeadlineUtc <= clock.GetUtcNow()) throw Denied();
            return packet;
        }
    }

    Guid OperatorHandle(Guid session, OperatorAction action)
    {
        EnsureRunning();
        if (session == Guid.Empty) throw Denied();
        OperatorGrant current;
        try
        {
            current = authority.ResolveOperator(session, action) ?? throw Denied();
            if (current.Generation == Guid.Empty) throw Denied();
            current.Room.Validate();
        }
        catch
        {
            ForgetOperator(session);
            throw;
        }
        if (operators.TryGetValue(session, out var existing))
        {
            var previous = existing.Grant;
            if (current.Generation == previous.Generation && current.Operator == previous.Operator &&
                current.Room.RoomId == previous.Room.RoomId && current.Room.ProjectId == previous.Room.ProjectId &&
                current.Clearance == previous.Clearance && current.Room.Classification == previous.Room.Classification &&
                current.Room.AllowedProviderIds.AsSpan().SequenceEqual(previous.Room.AllowedProviderIds.AsSpan()))
                return existing.Handle;
            ForgetOperator(session);
        }
        var handle = store.RegisterOperator(current.Room, current.Operator, current.Clearance);
        operators.Add(session, (current, handle));
        return handle;
    }

    public Guid Approve(Guid session, Candidate proposal)
    {
        lock (gate) return store.Approve(OperatorHandle(session, OperatorAction.Approve), proposal);
    }

    public void Promote(Guid session, Guid receipt, Candidate proposal)
    {
        lock (gate)
        {
            Mutate(() => store.Promote(OperatorHandle(session, OperatorAction.Promote), receipt, proposal));
            Wipe();
        }
    }

    public string[] Export(Guid session)
    {
        lock (gate)
        {
            var rows = store.Export(OperatorHandle(session, OperatorAction.Export));
            ConfirmReadableCheckpoint();
            return rows;
        }
    }

    public void Delete(Guid session, Guid note, long expectedVersion)
    {
        lock (gate)
        {
            Mutate(() => store.Delete(OperatorHandle(session, OperatorAction.Delete), note, expectedVersion));
            Wipe();
        }
    }

    // An explicit sweep uses the same trusted UTC floor as the timer and the read path.
    public void ExpireRetainedNotes()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(stopped, this);
            Maintain(force: true);
            Wipe();
        }
    }

    // False while the content file may still hold text that was deleted, expired or replaced. A stopped host cannot say.
    public bool ForgottenTextErased
    {
        get
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(stopped, this);
                return store.ForgottenTextErased;
            }
        }
    }

    // Runs after a change is published, so a wipe never holds up the external checkpoint. A refused one is tried again
    // within the hour.
    void Wipe()
    {
        if (store.Wipe()) return;
        var midnight = UntilMidnight();
        maintenance?.Change(midnight < WipeRetry ? midnight : WipeRetry, TimeSpan.FromDays(1));
    }

    // Called after the SQLite changes have succeeded, while they can still roll back. Reserving the
    // generation first prevents two different durable histories from acquiring the same checkpoint.
    Guid? FenceCheckpoint(long generation, bool allowUnchanged)
    {
        if (allowUnchanged && generation == checkpoint.Generation) return null;
        fenceAttempted = true;
        var next = new MemoryCheckpoint(checkpoint.Lineage, generation, Guid.NewGuid(), MemoryCheckpointPhase.Pending,
            checkpoint.Generation, checkpoint.ReservationId, Guid.NewGuid());
        Transition(next);
        return next.ReservationId;
    }

    // Called under gate just before returning prepared data. Another live copy may
    // have changed the witness while this host was gathering its local result.
    void ConfirmReadableCheckpoint()
    {
        try
        {
            if (checkpoint.Phase != MemoryCheckpointPhase.Committed || freshness.Read() != checkpoint)
                throw new InvalidOperationException("Independent project memory checkpoint no longer confirms this reader");
        }
        catch (Exception error)
        {
            Stop(error);
            throw;
        }
    }

    void Transition(MemoryCheckpoint next)
    {
        if (!checkpoint.CanAdvanceTo(next)) throw new InvalidOperationException("Invalid project memory checkpoint transition");
        freshness.Advance(checkpoint, next);
        if (freshness.Read() != next)
            throw new InvalidOperationException("Independent project memory checkpoint was not confirmed");
        checkpoint = next;
    }

    void Mutate(Action change)
    {
        try
        {
            change();
            if (fenceAttempted) ConfirmCommit();
        }
        catch (Exception e)
        {
            // The external store may already have advanced, including on timeout. Release the
            // leases only after the SQLite transaction has unwound. Restart verifies both stores.
            if (fenceAttempted) Stop(e);
            throw;
        }
        finally { fenceAttempted = false; }
    }

    void ConfirmCommit() => Transition(checkpoint.Committed());

    void StartMaintenance(bool abandoning, bool enrolled)
    {
        lock (gate)
        {
            if (checkpoint.Phase == MemoryCheckpointPhase.Pending)
                Transition(abandoning ? checkpoint.Abandoned() : checkpoint.Committed());
            Maintain(force: true, claimGenesis: enrolled && checkpoint.Generation == 0);
            maintenance = clock.CreateTimer(_ => ScheduledMaintenance(), null, UntilMidnight(), TimeSpan.FromDays(1));
            Wipe();
            if (enrolled) ConfirmReadableCheckpoint();
            // Replay, recovery and the final witness read can span a change to trusted UTC.
            if (DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime) < store.HostDay)
                throw new InvalidOperationException("Trusted clock precedes the last project memory retention sweep");
        }
    }

    TimeSpan UntilMidnight()
    {
        var now = clock.GetUtcNow().UtcDateTime;
        return store.HostDay < DateOnly.FromDateTime(now) ? TimeSpan.Zero : TimeSpan.FromDays(1) - now.TimeOfDay;
    }

    void ScheduledMaintenance()
    {
        lock (gate)
        {
            if (stopped) return;
            try
            {
                Maintain(force: false);
                maintenance?.Change(UntilMidnight(), TimeSpan.FromDays(1));
                Wipe();
            }
            catch (Exception e) { Stop(e); }
        }
    }

    void Maintain(bool force, bool claimGenesis = false)
    {
        try
        {
            var day = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
            if (store.HostDay is { } previous && previous >= day)
            {
                if (!force) return;
                day = previous;
            }
            Mutate(() => store.Expire(day, checkpoint.Generation, claimGenesis));
            store.HostDay = day;
        }
        catch (Exception e) { Stop(e); throw; }
    }

    public void RevokeOperator(Guid session)
    {
        lock (gate) ForgetOperator(session);
    }

    void ForgetOperator(Guid session)
    {
        if (operators.Remove(session, out var existing)) store.Revoke(existing.Handle);
    }

    static UnauthorizedAccessException Denied() => new("Project memory grant refused");
    void EnsureRunning()
    {
        ObjectDisposedException.ThrowIf(stopped, this);
        var swept = store.HostDay;
        Maintain(force: false);
        // The caller may be a turn. The timer wipes what this first sweep of the day removed.
        if (store.HostDay != swept && !store.ForgottenTextErased) maintenance?.Change(TimeSpan.Zero, TimeSpan.FromDays(1));
    }

    public void Dispose()
    {
        lock (gate) Stop(null);
    }

    void Stop(Exception? fault)
    {
        if (stopped) return;
        stopped = true;
        maintenance?.Dispose();
        operators.Clear();
        try { store.Dispose(); }
        finally
        {
            try { controlLease.Dispose(); } finally { directoryLease.Dispose(); }
            if (fault is null) completion.TrySetResult();
            else completion.TrySetException(fault);
        }
    }
}
