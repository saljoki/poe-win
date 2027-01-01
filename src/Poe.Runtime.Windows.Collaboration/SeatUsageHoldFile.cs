using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Poe.Providers;

namespace Poe.Runtime.Windows.Collaboration;

// What a hold is bound to: the provider and the Windows account the seat's subscription is signed into. Not the agent or
// provider GUID, so re-enrolling a seat under new identifiers never clears its hold.
public sealed record SeatHoldKey(NativeSeatProvider Provider, string AccountSid)
{
    static readonly Regex LocalSid = new(@"\AS-1-5-21-(?:[1-9][0-9]{0,9}-){3}[1-9][0-9]{0,9}\z", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    public static SeatHoldKey For(SeatActivation activation)
    {
        ArgumentNullException.ThrowIfNull(activation);
        return Create(NativeSeats.Provider(activation.Seat.Family), activation.Seat.AccountSid);
    }

    public static SeatHoldKey Create(NativeSeatProvider provider, string accountSid)
    {
        if (!Enum.IsDefined(provider) || accountSid is null || !LocalSid.IsMatch(accountSid))
            throw new ArgumentException("A hold is keyed by a defined provider and a local account SID.");
        return new(provider, accountSid.ToUpperInvariant());
    }

    // Stable account identity for any host-side hold or quarantine, e.g. "codex-S-1-5-21-…". Also the record's file stem.
    public string Id => Provider.ToString().ToLowerInvariant() + "-" + AccountSid;
    internal string FileStem => Id;
}

// The owner's attestation for clearing a seat's hold: the plan's limit was seen to have reset after the hold and after every
// unended launch began, and each unended launch (an Unknown turn, a crash, a failed write) was reviewed. It is content, not
// authority: the host calls Clear only from its operator-authenticated route and never from a browser-supplied value. The
// #176 release route reviews no launch: it passes UnendedLaunchesReviewed false to ClearWithoutUnendedLaunches.
public sealed record SeatHoldClearance(SeatHoldKey Key, DateTimeOffset LimitResetObservedUtc, bool UnendedLaunchesReviewed, DateTimeOffset ClearedUtc);

// A02 (#175): the durable per-seat usage hold, one file per seat key in a host-only directory outside the Rooms data
// directory and every checkpoint, restore or rollback set (%ProgramData%\PoeWin\seat-holds; the installer sets its ACL).
// It protects against a Rooms restore, not against a whole-machine rollback (VM checkpoint, system image): until the owner
// attests the machine has none, or an off-machine witness exists, it is fixture-grade and native readiness is not marked.
// The file is created only at enrollment (Initialize). A missing, inaccessible, oversized, malformed or substituted (other
// key) record is never read as clear: Read and TryBegin throw, and the seat is held. Writes go to a temporary file, are
// flushed through to disk and then replace the record; a per-key lock file serialises every read-modify-write.
public sealed class SeatUsageHoldFile : ISeatUsageHold
{
    internal const int MaxBytes = 64 * 1024, MaxPending = 64;
    readonly string path, lockPath;
    readonly TimeProvider clock;
    static readonly object processGate = new();
    readonly HashSet<Guid> begun = [];
    bool recording;

    public SeatHoldKey Key { get; }

    SeatUsageHoldFile(string directory, SeatHoldKey key, TimeProvider? clock)
    {
        Key = key;
        this.clock = clock ?? TimeProvider.System;
        path = Path.Combine(directory, key.FileStem + ".hold.json");
        lockPath = path + ".lock";
    }

    public static SeatUsageHoldFile Open(string directory, SeatHoldKey key, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(key);
        return new(CheckDirectory(directory), SeatHoldKey.Create(key.Provider, key.AccountSid), clock);
    }

    // Enrollment only: creates a clear record, and refuses if any record (held or not) already exists.
    public static void Initialize(string directory, SeatHoldKey key)
    {
        var store = Open(directory, key);
        store.Create(new Record(1, store.Key.Provider, store.Key.AccountSid, false, null, [], null));
    }

    // Enrollment only: the same record, held or not, in the folder of another host account. It must be readable, and the
    // target must have none. The original stays. The caller first makes sure that no host still writes the original.
    public static void Copy(string directory, string target, SeatHoldKey key)
    {
        var source = Open(directory, key);
        Open(target, key).Create(source.Locked(source.ReadRecord));
    }

    // Owner only (see SeatHoldClearance). The record must be readable and for this key; the reset must have been seen after
    // the hold was recorded and after every unended launch began, no later than the clearance, which is no later than now.
    public static void Clear(string directory, SeatHoldKey key, SeatHoldClearance clearance, TimeProvider? clock = null) =>
        Clear(directory, key, clearance, clock, reviewed: true);

    // #176 operator route: the owner reviewed no launch (UnendedLaunchesReviewed is false), so the record must have none.
    // The check runs under the same per-key lock as the write, so a launch begun after the host's earlier read is never
    // erased, whatever its BegunUtc or the clock. Otherwise the rules of Clear apply. Reviewing launches stays with Clear.
    public static void ClearWithoutUnendedLaunches(string directory, SeatHoldKey key, SeatHoldClearance clearance,
        TimeProvider? clock = null) => Clear(directory, key, clearance, clock, reviewed: false);

    static void Clear(string directory, SeatHoldKey key, SeatHoldClearance clearance, TimeProvider? clock, bool reviewed)
    {
        ArgumentNullException.ThrowIfNull(clearance);
        var store = Open(directory, key, clock);
        var now = store.clock.GetUtcNow();
        if (clearance.Key != store.Key || clearance.UnendedLaunchesReviewed != reviewed ||
            clearance.LimitResetObservedUtc.Offset != TimeSpan.Zero || clearance.ClearedUtc.Offset != TimeSpan.Zero ||
            clearance.LimitResetObservedUtc > clearance.ClearedUtc || clearance.ClearedUtc > now)
            throw new ArgumentException("A hold is cleared only with the owner's clearance for this seat after a verified reset and review.");
        store.Locked(() => {
            var r = store.ReadRecord();
            if (!reviewed && r.Pending.Length != 0)
                throw new ArgumentException("An unended launch is cleared only after the owner's review.");
            if ((r.HeldUtc is { } held && clearance.LimitResetObservedUtc <= held) || r.Pending.Any(p => clearance.LimitResetObservedUtc <= p.BegunUtc))
                throw new ArgumentException("The attested reset is not later than the hold or an unended launch: stale clearance.");
            store.Write(new Record(1, store.Key.Provider, store.Key.AccountSid, false, null, [], clearance.ClearedUtc));
            return 0;
        });
    }

    public SeatUsageHoldState Read() => Locked(() => {
        var r = ReadRecord();
        return new SeatUsageHoldState(r.Held, [.. r.Pending.Select(p => new SeatPendingLaunch(p.Launch, p.Owner))], r.HeldUtc);
    });

    public SeatUsageAdmission TryBegin(Guid owner, Guid launch)
    {
        if (owner == Guid.Empty || launch == Guid.Empty) throw new ArgumentException("Invalid launch.");
        return Locked(() => {
            var r = ReadRecord();
            if (r.Held) return SeatUsageAdmission.Held;
            if (r.Pending.Any(p => p.Owner != owner)) return SeatUsageAdmission.ForeignLaunch;
            if (r.Pending.Length >= MaxPending || r.Pending.Any(p => p.Launch == launch)) throw new InvalidDataException("Usage hold record full or duplicate launch.");
            // A launch path that records its processes starts an empty list. Any other leaves none, and none is never confirmed.
            Write(r with { Pending = [.. r.Pending, new PendingRecord(launch, owner, clock.GetUtcNow())],
                Processes = r.Pending.Length == 0 ? recording ? [] : null : recording ? r.Processes : null });
            begun.Add(launch);
            return SeatUsageAdmission.Admitted;
        });
    }

    // For the launch path of this seat: writes the processes of its launch. Any failure, also of a launch that the record no longer
    // has, is thrown. When the list is full, those that have ended make room.
    internal SeatLaunchRecorder Recorder(ISeatProcessProbe probe)
    {
        ArgumentNullException.ThrowIfNull(probe);
        recording = true;
        IReadOnlyList<SeatProcess> earlier = [];
        void Keep(IReadOnlyCollection<uint> pids, bool started) => Locked(() => {
            var r = ReadRecord();
            if (!r.Pending.Any(p => begun.Contains(p.Launch)) || r.Processes is not { } kept) throw new InvalidDataException("No pending launch takes a process.");
            var running = probe.List();
            if (started) earlier = running;
            var added = SeatLaunches.Observe(running, pids, earlier);
            // Without a name it could never be confirmed as ended.
            if (started && added.Length == 0) throw new InvalidDataException("A started process is not in the process list.");
            var next = r with { Processes = [.. kept, .. added.Where(a => !kept.Any(k => k.Pid == a.Pid && k.Name == a.Name))] };
            if (!Fits(next)) next = r with { Processes = [.. next.Processes.Where(p => SeatLaunches.Shows(running, p))] };
            if (!next.Processes.SequenceEqual(kept)) Write(next);
            return 0;
        });
        return new(pid => Keep([pid], started: true), pids => Keep(pids, started: false));
    }

    // True when no launch is pending, or when every pending one was pending before (earlier: read when the host took its store's
    // lock, so whoever began them has gone) and every process recorded for them has ended.
    internal bool LaunchesEnded(IReadOnlySet<Guid> earlier, ISeatProcessProbe probe) => Ended(Locked(ReadRecord), earlier, probe);

    // The same decision under the lock of the write, which removes only the launches. A usage hold and its times stay.
    internal bool EndLaunches(IReadOnlySet<Guid> earlier, ISeatProcessProbe probe) => Locked(() => {
        var r = ReadRecord();
        if (!Ended(r, earlier, probe)) return false;
        if (r.Pending.Length != 0) Write(r with { Pending = [], Processes = null });
        return true;
    });

    static bool Ended(Record r, IReadOnlySet<Guid> earlier, ISeatProcessProbe probe)
    {
        ArgumentNullException.ThrowIfNull(earlier);
        ArgumentNullException.ThrowIfNull(probe);
        return r.Pending.Length == 0 || r.Pending.All(p => earlier.Contains(p.Launch)) && r.Processes is { } processes &&
            SeatLaunches.Ended(probe, processes);
    }

    public void End(Guid launch, bool usageLimited) => Locked(() => {
        var r = ReadRecord();
        // Every usage-limit stop moves HeldUtc to the latest stop (concurrent launches can stop at different times), never
        // backwards when the clock does; an ordinary end keeps the hold and its time. Clear requires a reset after HeldUtc.
        var now = clock.GetUtcNow();
        var heldUtc = usageLimited ? (r.HeldUtc is { } previous && previous > now ? previous : now) : r.HeldUtc;
        PendingRecord[] pending = [.. r.Pending.Where(p => p.Launch != launch)];
        Write(r with { Held = r.Held || usageLimited, HeldUtc = heldUtc, Pending = pending, Processes = pending.Length == 0 ? null : r.Processes });
        begun.Remove(launch);
        return 0;
    });

    T Locked<T>(Func<T> action)
    {
        lock (processGate)
        {
            using var gate = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            return action();
        }
    }

    internal sealed record PendingRecord(Guid Launch, Guid Owner, DateTimeOffset BegunUtc);
    // Processes is written only while a launch is pending, so at rest the file is what an earlier build wrote. An earlier build
    // that meets it reads the record as malformed and holds the seat.
    internal sealed record Record(int Version, NativeSeatProvider Provider, string AccountSid, bool Held, DateTimeOffset? HeldUtc,
        PendingRecord[] Pending, DateTimeOffset? ClearedUtc,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SeatLaunchProcess[]? Processes = null);

    static readonly JsonSerializerOptions Strict = new() {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false, RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true, Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };

    static byte[] Encode(Record record) => JsonSerializer.SerializeToUtf8Bytes(record, Strict);

    Record ReadRecord()
    {
        var info = new FileInfo(path);
        if (!info.Exists) throw new FileNotFoundException("Usage hold record missing: the seat is held until the owner re-initialises it.");
        if (info.Length is <= 0 or > MaxBytes) throw new InvalidDataException("Usage hold record size invalid.");
        Record? record;
        try { record = JsonSerializer.Deserialize<Record>(File.ReadAllBytes(path), Strict); }
        catch (JsonException) { throw new InvalidDataException("Usage hold record malformed."); }
        if (record is null || record.Version != 1 || record.Provider != Key.Provider || record.AccountSid != Key.AccountSid ||
            record.Held != record.HeldUtc.HasValue || record.HeldUtc is { Offset.Ticks: not 0 } ||
            record.Pending is null || record.Pending.Length > MaxPending ||
            record.Pending.Any(p => p is null || p.Launch == Guid.Empty || p.Owner == Guid.Empty || p.BegunUtc.Offset != TimeSpan.Zero) ||
            record.Pending.Select(p => p.Launch).Distinct().Count() != record.Pending.Length ||
            record.Processes is { } processes && (record.Pending.Length == 0 || processes.Length > SeatLaunches.MaxProcesses || !processes.All(SeatLaunches.Valid)))
            throw new InvalidDataException("Usage hold record invalid or for another seat.");
        return record;
    }

    // The first record gets its name only when it is complete. An interruption leaves a temporary file, which enrollment
    // takes as the trace of a lost record, and never an empty record. Such a trace is not written over.
    void Create(Record record) => Locked(() => {
        if (File.Exists(path)) throw new IOException("A usage hold record already exists.");
        Write(record, first: true);
        return 0;
    });

    static bool Fits(Record record) => record.Processes is not { Length: > SeatLaunches.MaxProcesses } && Encode(record).Length <= MaxBytes;

    // A record that ReadRecord would refuse never takes the place of one that it reads.
    void Write(Record record, bool first = false)
    {
        if (!Fits(record)) throw new InvalidDataException("The usage hold record has no room.");
        string temporary = path + ".tmp";
        using (var file = new FileStream(temporary, first ? FileMode.CreateNew : FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        {
            file.Write(Encode(record));
            file.Flush(true);
        }
        File.Move(temporary, path, overwrite: !first);
    }

    static string CheckDirectory(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory) || Path.GetFullPath(directory) != directory.TrimEnd(Path.DirectorySeparatorChar))
            throw new ArgumentException("The seat hold directory must be a full, canonical path.");
        if (!Directory.Exists(directory)) throw new DirectoryNotFoundException("The seat hold directory does not exist.");
        return directory;
    }
}
