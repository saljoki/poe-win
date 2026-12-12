using System.Collections.Immutable;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Runtime.Versioning;
using Microsoft.Data.Sqlite;
using Poe.Contracts;

namespace Poe.Collaboration.Store;

public sealed partial class SqliteRoomStore : IRoomStore, IDisposable
{
    // ASCII POER. Never adopt an unmarked database from another application.
    private const int ApplicationId = 0x504F4552;
    private const int Format = 2;
    private readonly string connectionString;
    private readonly FileStream lease;
    private readonly ReaderWriterLockSlim lifetime = new();
    private readonly TimeProvider clock;
    private bool disposed;

    public SqliteRoomStore(string privateDirectory, TimeProvider? timeProvider = null)
        : this(privateDirectory, timeProvider, null) { }

    private SqliteRoomStore(string privateDirectory, TimeProvider? timeProvider, FixtureConcurrencyLimits? limits)
    {
        fixtureLimits = limits;
        clock = timeProvider ?? TimeProvider.System;
        if (!Path.IsPathFullyQualified(privateDirectory)) throw new ArgumentException("An absolute Rooms directory is required");
        var dir = new DirectoryInfo(privateDirectory);
        for (var entry = dir; entry != null; entry = entry.Parent)
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) throw new UnauthorizedAccessException("Linked Rooms directory");
        if (OperatingSystem.IsWindows())
        {
            var acl = dir.GetAccessControl();
            if (!acl.AreAccessRulesProtected) throw new UnauthorizedAccessException("Rooms directory must have a protected DACL");
            RequireTrustedAcl(acl);
        }
        else if ((File.GetUnixFileMode(dir.FullName) & (UnixFileMode)0x3f) != 0)
            throw new UnauthorizedAccessException("Shared Rooms directory");
        foreach (var name in new[] { "rooms.sqlite", "rooms.sqlite-wal", "rooms.sqlite-shm", "rooms.sqlite-journal", "rooms.lock" })
        {
            try
            {
                var file = new FileInfo(Path.Combine(dir.FullName, name));
                var attributes = File.GetAttributes(file.FullName);
                if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.Device)) != 0)
                    throw new UnauthorizedAccessException("Unexpected Rooms entry");
                if (OperatingSystem.IsWindows()) RequireTrustedAcl(file.GetAccessControl());

            }
            catch (FileNotFoundException) { }
        }
        var path = Path.Combine(dir.FullName, "rooms.sqlite");
        try { lease = new FileStream(Path.Combine(dir.FullName, "rooms.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { throw new ContractException(ErrorCode.Unavailable); }
        connectionString = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false, ForeignKeys = true, DefaultTimeout = 5 }.ToString();
        try { Initialize(!File.Exists(path)); }
        catch { lease.Dispose(); throw; }
    }

    [SupportedOSPlatform("windows")]
    private static void RequireTrustedAcl(FileSystemSecurity acl)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var current = identity.User ?? throw new UnauthorizedAccessException("Rooms account SID is unavailable");
        bool Trusted(SecurityIdentifier sid) => sid.Equals(current) ||
            sid.IsWellKnown(WellKnownSidType.LocalSystemSid) || sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid);
        if (new RawSecurityDescriptor(acl.GetSecurityDescriptorBinaryForm(), 0).DiscretionaryAcl == null)
            throw new UnauthorizedAccessException("Rooms DACL is absent");
        if (acl.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner || !Trusted(owner))
            throw new UnauthorizedAccessException("Untrusted Rooms owner");
        foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            if (rule.AccessControlType == AccessControlType.Allow && !Trusted((SecurityIdentifier)rule.IdentityReference))
                throw new UnauthorizedAccessException("Shared Rooms DACL");
    }

    private void Initialize(bool fresh)
    {
        try
        {
            using var db = new SqliteConnection(connectionString);
            db.Open();
            using var tx = db.BeginTransaction();
            var q = new Queries(tx);
            if (fresh)
            {
                if (q.Number("PRAGMA application_id") != 0 || q.Number("PRAGMA user_version") != 0 ||
                    q.Number("SELECT count(*) FROM sqlite_schema") != 0) throw new ContractException(ErrorCode.UnsupportedVersion);
                ApplySchema(q, "schema.sql");
                q.Execute($"PRAGMA application_id={ApplicationId}; PRAGMA user_version=1");
            }
            if (q.Number("PRAGMA application_id") != ApplicationId) throw new ContractException(ErrorCode.UnsupportedVersion);
            switch (q.Number("PRAGMA user_version"))
            {
                case 1:
                    ApplySchema(q, "decision-resolutions.sql");
                    q.Execute($"PRAGMA user_version={Format}");
                    break;
                case Format: break;
                case 3 when fixtureLimits != null: break;
                default: throw new ContractException(ErrorCode.UnsupportedVersion);
            }
            if (fixtureLimits != null) InitializeFixtureAdmission(q, fixtureLimits);
            tx.Commit();
            using var journal = db.CreateCommand(); journal.CommandText = "PRAGMA journal_mode=WAL";
            if (!Equals(journal.ExecuteScalar(), "wal")) throw new ContractException(ErrorCode.Unavailable);
        }
        catch (SqliteException e) when (e.SqliteErrorCode == 26) { throw new ContractException(ErrorCode.UnsupportedVersion); }
        catch (SqliteException e) when (e.SqliteErrorCode is 5 or 6) { throw new ContractException(ErrorCode.Unavailable); }
    }

    private static void ApplySchema(Queries q, string name)
    {
        using var resource = typeof(SqliteRoomStore).Assembly.GetManifestResourceStream("Poe.Collaboration.Store." + name)!;
        using var reader = new StreamReader(resource);
        q.Execute(reader.ReadToEnd());
    }
    private sealed class Queries(SqliteTransaction transaction)
    {
        private SqliteCommand Command(string sql, object?[] args)
        {
            var cmd = transaction.Connection!.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = sql;
            for (int i = 0; i < args.Length; i++) cmd.Parameters.AddWithValue("$" + (i + 1),
                args[i] is Guid id ? id.ToString("D") : args[i] ?? DBNull.Value);
            return cmd;
        }
        public void Execute(string sql, params object?[] args) { using var command = Command(sql, args); command.ExecuteNonQuery(); }
        public long Number(string sql, params object?[] args) { using var command = Command(sql, args); return (long)command.ExecuteScalar()!; }
        public IEnumerable<object[]> Rows(string sql, params object?[] args)
        {
            using var cmd = Command(sql, args);
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) { var row = new object[reader.FieldCount]; reader.GetValues(row); yield return row; }
        }
        public object[]? One(string sql, params object?[] args) => Rows(sql, args).FirstOrDefault();
    }
    private Task<T> Transaction<T>(CancellationToken cancel, bool write, Func<Queries, T> action)
    {
        lifetime.EnterReadLock();
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            cancel.ThrowIfCancellationRequested();
            using var db = new SqliteConnection(connectionString);
            db.Open();
            using (var settings = db.CreateCommand()) { settings.CommandText = "PRAGMA synchronous=FULL"; settings.ExecuteNonQuery(); }
            using var tx = db.BeginTransaction(deferred: !write);
            var value = action(new(tx));
            cancel.ThrowIfCancellationRequested();
            tx.Commit();
            return Task.FromResult(value);
        }
        catch (SqliteException e) when (e.SqliteErrorCode is 5 or 6) { throw new ContractException(ErrorCode.Unavailable); }
        catch (SqliteException e) when (e.SqliteErrorCode == 19) { throw new ContractException(ErrorCode.Conflict); }
        finally { lifetime.ExitReadLock(); }
    }
    public void Dispose()
    {
        lifetime.EnterWriteLock();
        try { if (!disposed) { disposed = true; lease.Dispose(); } }
        finally { lifetime.ExitWriteLock(); }
    }
    private static void Require(bool condition, ErrorCode error = ErrorCode.InvalidInput)
    { if (!condition) throw new ContractException(error); }
    private static T Required<T>(T? value) where T : class => value ?? throw new ContractException(ErrorCode.InvalidInput);
    private static void Id(Guid id) => Require(id != Guid.Empty);
    private static string Digest<T>(T value) where T : IContract => Convert.ToHexStringLower(SHA256.HashData(Wire.Encode(value)));
    private static T Decode<T>(object bytes) where T : IContract => Wire.Decode<T>((byte[])bytes);
    private static Room Load(Queries q, Guid id)
    {
        Id(id);
        var row = q.One("SELECT data FROM rooms WHERE id=$1", id) ?? throw new ContractException(ErrorCode.NotFound);
        return Decode<Room>(row[0]);
    }
    private static void Expected(Room room, long version) => Require(room.Version == version, ErrorCode.StaleVersion);
    public Task<Room> GetAsync(Guid roomId, CancellationToken cancellation) => Transaction(cancellation, false, q => Load(q, roomId));
    public Task<Inventory<Room>> ListAsync(Guid? afterId, int limit, CancellationToken cancellation) => Transaction(cancellation, false, q =>
    {
        RoomApi.ValidatePage(0, limit);
        if (afterId.HasValue) Id(afterId.Value);
        var rooms = q.Rows("SELECT data FROM rooms WHERE id>$1 ORDER BY id LIMIT $2", afterId?.ToString("D") ?? "", limit)
            .Select(r => Decode<Room>(r[0])).ToImmutableArray();
        return new Inventory<Room>(rooms);
    });
    public Task<Page<RoomEvent>> ReadAsync(Guid roomId, long after, int limit, CancellationToken cancellation) => Transaction(cancellation, false, q =>
    {
        RoomApi.ValidatePage(after, limit); Load(q, roomId);
        var items = ImmutableArray.CreateBuilder<RoomEvent>();
        long cursor = after;
        // Individual envelopes overestimate each embedded event. Reserve the exact page wrapper separately.
        int size = Wire.Encode(new Page<RoomEvent>([], Wire.MaxExactInteger)).Length;
        foreach (var row in q.Rows("SELECT data FROM events WHERE room=$1 AND seq>$2 ORDER BY seq LIMIT $3", roomId, after, limit))
        {
            cancellation.ThrowIfCancellationRequested();
            var bytes = (byte[])row[0];
            if (size + bytes.Length > Wire.MaxFrameBytes) break;
            var item = Wire.Decode<RoomEvent>(bytes);
            items.Add(item);
            cursor = item.Sequence;
            size += bytes.Length;
        }
        return new Page<RoomEvent>(items.ToImmutable(), cursor);
    });

    private static Room? Replay(Queries q, string scope, MutationIdentity m)
    {
        Required(m);
        Id(m.ActorId);
        Id(m.IdempotencyKey);
        Require(!string.IsNullOrWhiteSpace(m.Operation) && m.Operation.Length <= 128 && m.Operation.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_'));
        new ArtifactRef(m.ActorId, m.RequestSha256).Validate();
        var r = q.One("SELECT operation,digest,ack FROM receipts WHERE scope=$1 AND actor=$2 AND key=$3", scope, m.ActorId, m.IdempotencyKey);
        if (r == null) return null;
        Require((string)r[0] == m.Operation && (string)r[1] == m.RequestSha256, ErrorCode.Conflict);
        return Decode<Room>(r[2]);
    }
    private static Room Receipt(Queries q, string scope, MutationIdentity m, Room result)
    {
        q.Execute("INSERT INTO receipts VALUES($1,$2,$3,$4,$5,$6)", scope, m.ActorId, m.IdempotencyKey, m.Operation, m.RequestSha256, Wire.Encode(result));
        return result;
    }
    public Task<Room> CreateAsync(Caller caller, CreateRoom input, Room proposedRoom, CancellationToken cancellation) => Transaction(cancellation, true, q =>
    {
        Required(input).Validate(); Required(proposedRoom);
        var m = new MutationIdentity(Required(caller).ActorId, input.IdempotencyKey, "create", Digest(input));
        if (Replay(q, "", m) is Room cached) return cached;
        var room = proposedRoom with
        {
            ProjectId = input.ProjectId,
            Title = input.Title,
            Mode = input.Mode,
            Participants = input.Participants,
            Limits = input.Limits,
            Classification = input.Classification,
            State = RoomState.Draft,
            Version = 1,
            CreatedUtc = clock.GetUtcNow()
        };
        room.Validate();
        q.Execute("INSERT INTO rooms VALUES($1,0,$2)", room.RoomId, Wire.Encode(room));
        var created = new RoomEvent(room.RoomId, 1, room.CreatedUtc, EventKind.RoomCreated, null, RoomState.Draft, null, RoomReasons.Created);
        q.Execute("INSERT INTO events VALUES($1,1,NULL,$2)", room.RoomId, Wire.Encode(created));
        return Receipt(q, "", m, room);
    });

    private static Room Record(Queries q, Room room, RoomEvent item)
    {
        var next = room with { State = item.State ?? room.State, Version = item.Sequence }; next.Validate();
        q.Execute("INSERT INTO events VALUES($1,$2,$3,$4)", room.RoomId, item.Sequence, item.Message?.MessageId, Wire.Encode(item));
        q.Execute("UPDATE rooms SET holds=$1,data=$2 WHERE id=$3", RoomTransitions.HoldsSlot(next.State) ? 1 : 0, Wire.Encode(next), room.RoomId);
        return next;
    }
    private static void CheckBrief(Queries q, Room room)
    {
        // Wire.Encode wraps every payload in the same schemaVersion/data envelope.
        // Replacing [] inside the canonical empty snapshot needs just the exact message bytes and commas.
        var empty = Wire.Encode(new ContextSnapshot([], false, null));
        using var document = System.Text.Json.JsonDocument.Parse(empty);
        var size = System.Text.Encoding.UTF8.GetByteCount(document.RootElement.GetProperty("data").GetRawText());
        int wrapperBytes = empty.Length - size;
        int count = 0;
        foreach (var row in q.Rows("SELECT data FROM events WHERE room=$1 AND message IS NOT NULL ORDER BY seq", room.RoomId))
        {
            var message = Decode<RoomEvent>(row[0]).Message!;
            size += Wire.Encode(message).Length - wrapperBytes + (count == 0 ? 0 : 1);
            count++;
            Require(count <= 256 && size <= room.Limits.ContextBytes - 20_480, ErrorCode.TooLarge);
        }
    }

    private Room State(Queries q, Room room, StateWrite state)
    {
        state.Validate();
        if (state.Reason is RoomReasons.OperatorStart or RoomReasons.OperatorPause or RoomReasons.OperatorCancel)
        {
            var action = state.Reason switch { RoomReasons.OperatorStart => RoomAction.Start, RoomReasons.OperatorPause => RoomAction.Pause, _ => RoomAction.Cancel };
            bool messages = q.Number("SELECT EXISTS(SELECT 1 FROM events WHERE room=$1 AND message IS NOT NULL)", room.RoomId) != 0;
            bool busy = fixtureLimits is null
                ? q.Number("SELECT EXISTS(SELECT 1 FROM rooms WHERE id!=$1 AND holds=1)", room.RoomId) != 0
                : !HasFixtureGrant(q, room.RoomId);
            if (action == RoomAction.Start && AlphaSchemaExists(q))
                busy |= q.Number("SELECT EXISTS(SELECT 1 FROM alpha_rooms WHERE holds=1)") != 0;
            RoomTransitions.ApplyOperator(room.State, action, messages, busy);
            if (room.State == RoomState.Draft && action == RoomAction.Start) CheckBrief(q, room);
        }
        else RoomTransitions.ApplySystem(room.State, state.Reason);
        if (!RoomTransitions.HoldsSlot(state.State))
            q.Execute("UPDATE turns SET interrupted=1 WHERE room=$1 AND disposition=$2", room.RoomId, (int)ClaimDisposition.Acquired);
        var changed = Record(q, room, new(room.RoomId, room.Version + 1, clock.GetUtcNow(), EventKind.StateChanged, null, state.State, null, state.Reason));
        if (fixtureLimits != null && !RoomTransitions.HoldsSlot(changed.State))
        {
            q.Execute("UPDATE fixture_admissions SET state=2 WHERE room=$1", room.RoomId);
            ReleaseDrainedFixtureRoom(q, room.RoomId);
        }
        return changed;
    }
    private Room Post(Queries q, Room room, MessageWrite write)
    {
        write.Validate();
        RoomTransitions.RequirePost(room.State);
        bool Participant(Guid id) => room.Participants.Any(x => x.AgentId == id);
        Require(write.SenderKind != SenderKind.Agent || Participant(write.SenderId));
        Require(write.RecipientIds.All(Participant));
        if (write.ReplyTo is Guid reply) Require(q.Number("SELECT EXISTS(SELECT 1 FROM events WHERE room=$1 AND message=$2)", room.RoomId, reply) != 0);
        if (write.TurnId is Guid turn) Require(q.Number("SELECT EXISTS(SELECT 1 FROM turns WHERE room=$1 AND id=$2)", room.RoomId, turn) != 0);
        var at = clock.GetUtcNow();
        var seq = room.Version + 1;
        var msg = new Message(write.MessageId, room.RoomId, seq, write.SenderKind, write.SenderId, write.RecipientIds, write.Kind, write.ReplyTo,
            write.TurnId, at, write.Content, write.Artifacts, write.Provenance, write.Visibility);
        return Record(q, room, new(room.RoomId, seq, at, EventKind.MessagePosted, msg, null, null, null));
    }
    public Task<Room> AppendAsync(Guid roomId, long expectedVersion, MutationIdentity mutation, ImmutableArray<EventWrite> events, CancellationToken cancellation) =>
        Transaction(cancellation, true, q =>
        {
            Id(roomId);
            var scope = roomId.ToString("D");
            if (Replay(q, scope, mutation) is Room cached) return cached;
            var room = Load(q, roomId);
            Expected(room, expectedVersion);
            Require(!events.IsDefaultOrEmpty && events.Length <= RoomApi.MaxPageSize);
            foreach (var item in events)
            {
                cancellation.ThrowIfCancellationRequested();
                // Only recovery writes recoveredUnknown. Live pause reasons originate in the scheduler.
                if (item is StateWrite {Reason:RoomReasons.RecoveredUnknown}) throw new ContractException(ErrorCode.Denied);
                // Contract 2.2: start, pause and cancel are the operator's only state changes. Every other reason
                // (turnFailed and the rest of 2.5) is a system transition, so only the system actor may write it.
                if (item is StateWrite {Reason: not (RoomReasons.OperatorStart or RoomReasons.OperatorPause or RoomReasons.OperatorCancel)})
                    Require(mutation.ActorId==Message.SystemSenderId, ErrorCode.Denied);
                // Amendment 4: only the operator resumes, pauses or cancels a room, never the system.
                else if (item is StateWrite)
                    Require(mutation.ActorId!=Message.SystemSenderId, ErrorCode.Denied);
                if (item is MessageWrite { SenderKind: SenderKind.Operator } m) Require(m.SenderId == mutation.ActorId, ErrorCode.Denied);
                room = item switch { StateWrite state => State(q, room, state), MessageWrite msg => Post(q, room, msg), _ => throw new ContractException(ErrorCode.InvalidInput) };
            }
            return Receipt(q, scope, mutation, room);
        });
}
