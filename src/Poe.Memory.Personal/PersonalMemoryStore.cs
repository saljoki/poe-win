using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Poe.Contracts;
using Poe.Policy;

namespace Poe.Memory.Personal;

/// <summary>
/// Durable SQLite store for C29 personal memory ("PMP1").
/// Strictly isolated from C14 ProjectMemory ("PME1"), disabled by default (touches no disk files when disabled),
/// requires explicit operator consent (revoking consent atomically revokes active provider disclosures),
/// enforces provenance allowlists (no connected-account ingestion), detects and atomically resolves conflicting notes,
/// enforces per-provider disclosure rules and instant revocation, and integrates with C28 IPolicyEngine for agent recall.
/// </summary>
public sealed class PersonalMemoryStore : IDisposable
{
    // SQLite application ID "PMP1" (distinct from C14 ProjectMemory "PME1" = 0x504d4531).
    const int ApplicationId = 0x504d5031;
    const int SchemaVersion = 1;
    static readonly int EmptyPacketBytes = Wire.Encode(new PersonalRecallPacket([], false, 0)).Length;

    readonly Lock gate = new();
    readonly SqliteConnection? db;
    readonly FileStream? directoryLease;
    readonly Func<DateTimeOffset> utcNow;
    readonly PersonalMemoryFeatureOptions options;
    readonly CancellationToken stopping;
    bool disposed;

    public bool IsEnabled => options.Enabled;

    public PersonalMemoryStore(
        string dataSource,
        PersonalMemoryFeatureOptions? options = null,
        Func<DateTimeOffset>? utcNow = null)
        : this(dataSource, directoryLease: null, options, utcNow, stopping: default)
    {
    }

    PersonalMemoryStore(
        string dataSource,
        FileStream? directoryLease,
        PersonalMemoryFeatureOptions? options,
        Func<DateTimeOffset>? utcNow,
        CancellationToken stopping)
    {
        if (string.IsNullOrWhiteSpace(dataSource))
            throw new ArgumentException("Data source is required.", nameof(dataSource));

        this.options = options ?? PersonalMemoryFeatureOptions.Default;
        this.utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        this.directoryLease = directoryLease;
        this.stopping = stopping;

        // Default-off posture: do not create or open SQLite files on disk when disabled.
        if (!this.options.Enabled)
        {
            this.directoryLease?.Dispose();
            this.directoryLease = null;
            return;
        }

        db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dataSource,
            Pooling = false,
            // The wait for a file that another program uses. The default of 30 seconds is the whole time a host has to stop.
            DefaultTimeout = 5
        }.ToString());
        db.Open();
        try
        {
            InitializeSchema(isFileBacked: !string.Equals(dataSource, ":memory:", StringComparison.OrdinalIgnoreCase));
            // Also finishes for a process that stopped after it forgot some text and before it wiped the file.
            WipeLocked();
        }
        catch
        {
            db.Dispose();
            this.directoryLease?.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Opens a file-backed personal memory store inside a verified private local directory,
    /// enforcing non-overlapping storage with C14 project memory when <paramref name="projectMemoryDirectory"/> is provided.
    /// When disabled (default), validates directory separation without creating any files on disk.
    /// Once <paramref name="stopping"/> is cancelled, every call that has not begun is refused as unavailable. A call that is
    /// under way ends as usual, so a file that another program uses holds a stopping host for one wait at most.
    /// </summary>
    public static PersonalMemoryStore OpenPrivateDirectory(
        string personalDirectory,
        PersonalMemoryFeatureOptions? options = null,
        string? projectMemoryDirectory = null,
        Func<DateTimeOffset>? utcNow = null,
        CancellationToken stopping = default)
    {
        var effectiveOptions = options ?? PersonalMemoryFeatureOptions.Default;
        if (projectMemoryDirectory is not null)
            PersonalStorageGuard.RequireSeparateDirectories(personalDirectory, projectMemoryDirectory);

        if (!effectiveOptions.Enabled)
        {
            string virtualPath = Path.Combine(Path.GetFullPath(personalDirectory), PersonalStorageGuard.DatabaseFileName);
            return new PersonalMemoryStore(virtualPath, directoryLease: null, effectiveOptions, utcNow, stopping);
        }

        var lease = PersonalStorageGuard.ClaimPrivateDirectory(personalDirectory, PersonalStorageGuard.DatabaseFileName);
        try
        {
            string dbPath = Path.Combine(Path.GetFullPath(personalDirectory), PersonalStorageGuard.DatabaseFileName);
            return new PersonalMemoryStore(dbPath, lease, effectiveOptions, utcNow, stopping);
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    SqliteConnection Connection => db ?? throw new ContractException(ErrorCode.Denied);

    void InitializeSchema(bool isFileBacked)
    {
        using (var pragma = Connection.CreateCommand())
        {
            pragma.CommandText = isFileBacked
                ? "PRAGMA journal_mode=DELETE; PRAGMA synchronous=EXTRA; PRAGMA foreign_keys=ON; PRAGMA secure_delete=ON; PRAGMA temp_store=MEMORY;"
                : "PRAGMA synchronous=EXTRA; PRAGMA foreign_keys=ON; PRAGMA secure_delete=ON; PRAGMA temp_store=MEMORY;";
            pragma.ExecuteNonQuery();
        }

        // Verify critical durability and wipe pragmas took effect (fail closed if overridden or unsupported).
        long ReadPragmaInt(string name)
        {
            using var check = Connection.CreateCommand();
            check.CommandText = $"PRAGMA {name};";
            return Convert.ToInt64(check.ExecuteScalar());
        }

        if (ReadPragmaInt("secure_delete") != 1)
            throw new InvalidOperationException("Personal memory requires SQLite secure_delete=ON.");
        if (ReadPragmaInt("synchronous") != 3)
            throw new InvalidOperationException("Personal memory requires SQLite synchronous=EXTRA.");
        if (ReadPragmaInt("foreign_keys") != 1)
            throw new InvalidOperationException("Personal memory requires SQLite foreign_keys=ON.");
        // A wipe copies every note. That copy must not go to a temporary file outside the private directory.
        if (ReadPragmaInt("temp_store") != 2)
            throw new InvalidOperationException("Personal memory requires SQLite temp_store=MEMORY.");
        if (isFileBacked)
        {
            using var modeCheck = Connection.CreateCommand();
            modeCheck.CommandText = "PRAGMA journal_mode;";
            string? journalMode = modeCheck.ExecuteScalar()?.ToString();
            if (!string.Equals(journalMode, "delete", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Personal memory requires SQLite journal_mode=DELETE.");
        }

        using var tx = Connection.BeginTransaction();
        using var cmd = Connection.CreateCommand();
        cmd.Transaction = tx;

        long Number(string sql)
        {
            cmd.CommandText = sql;
            return Convert.ToInt64(cmd.ExecuteScalar());
        }

        var version = Number("PRAGMA user_version");
        var owner = Number("PRAGMA application_id");
        if (version == 0 && owner == 0 && Number("SELECT count(*) FROM sqlite_schema") == 0)
        {
            cmd.CommandText = $"""
                CREATE TABLE consent(
                    owner_operator_id TEXT PRIMARY KEY,
                    granted INTEGER NOT NULL CHECK(granted IN (0, 1)),
                    revision INTEGER NOT NULL,
                    updated_utc TEXT NOT NULL
                ) STRICT;

                CREATE TABLE personal_notes(
                    entry INTEGER PRIMARY KEY,
                    id TEXT UNIQUE NOT NULL,
                    owner_operator_id TEXT NOT NULL,
                    version INTEGER NOT NULL,
                    kind INTEGER NOT NULL,
                    title TEXT NOT NULL,
                    body TEXT NOT NULL,
                    topic_key TEXT,
                    clearance INTEGER NOT NULL,
                    valid_day INTEGER NOT NULL,
                    retain_day INTEGER NOT NULL,
                    disclosure_mode INTEGER NOT NULL,
                    allowed_providers TEXT NOT NULL,
                    prov_kind INTEGER NOT NULL,
                    prov_approved_by TEXT NOT NULL,
                    prov_approved_utc TEXT NOT NULL,
                    prov_source_room TEXT,
                    prov_source_message TEXT,
                    superseded_by TEXT,
                    resolution_reason TEXT,
                    created_utc TEXT NOT NULL,
                    updated_utc TEXT NOT NULL
                ) STRICT;

                CREATE INDEX idx_personal_notes_owner_topic ON personal_notes(owner_operator_id, topic_key);

                CREATE VIRTUAL TABLE personal_words USING fts5(title, body, topic_key);
                INSERT INTO personal_words(personal_words, rank) VALUES('secure-delete', 1);

                CREATE TRIGGER add_personal_words AFTER INSERT ON personal_notes BEGIN
                    INSERT INTO personal_words(rowid, title, body, topic_key)
                    VALUES(new.entry, new.title, new.body, coalesce(new.topic_key, ''));
                END;

                CREATE TRIGGER remove_personal_words AFTER DELETE ON personal_notes BEGIN
                    DELETE FROM personal_words WHERE rowid = old.entry;
                END;

                CREATE TRIGGER change_personal_words AFTER UPDATE OF title, body, topic_key ON personal_notes BEGIN
                    UPDATE personal_words
                    SET title = new.title, body = new.body, topic_key = coalesce(new.topic_key, '')
                    WHERE rowid = new.entry;
                END;

                CREATE TABLE retired(
                    id TEXT PRIMARY KEY,
                    retired_day INTEGER NOT NULL
                ) STRICT;

                CREATE TABLE provider_disclosures(
                    owner_operator_id TEXT NOT NULL,
                    provider_id TEXT NOT NULL,
                    allowed INTEGER NOT NULL CHECK(allowed IN (0, 1)),
                    max_classification INTEGER NOT NULL,
                    allowed_kinds TEXT NOT NULL,
                    expires_day INTEGER NOT NULL,
                    revision INTEGER NOT NULL,
                    updated_utc TEXT NOT NULL,
                    PRIMARY KEY(owner_operator_id, provider_id)
                ) STRICT;

                CREATE TABLE idempotency_receipts(
                    owner_operator_id TEXT NOT NULL,
                    idempotency_key TEXT NOT NULL,
                    operation TEXT NOT NULL,
                    note_id TEXT NOT NULL,
                    request_digest TEXT NOT NULL,
                    created_utc TEXT NOT NULL,
                    PRIMARY KEY(owner_operator_id, idempotency_key)
                ) STRICT;

                {WipeOwedTable}

                PRAGMA application_id={ApplicationId};
                PRAGMA user_version={SchemaVersion};
                """;
            cmd.ExecuteNonQuery();
        }
        else if (version != SchemaVersion || owner != ApplicationId)
        {
            throw new InvalidOperationException("Unsupported or unrelated personal memory database schema.");
        }
        else
        {
            // Ensure FTS5 secure-delete is enabled even on pre-existing v1 stores.
            cmd.CommandText = "INSERT INTO personal_words(personal_words, rank) VALUES('secure-delete', 1);";
            cmd.ExecuteNonQuery();
            // A store from before this record may already hold text that it was told to forget.
            if (Number("SELECT count(*) FROM sqlite_schema WHERE name = 'wipe_owed'") == 0)
            {
                cmd.CommandText = WipeOwedTable + OweWipe;
                cmd.ExecuteNonQuery();
            }
        }

        tx.Commit();
    }

    // secure_delete overwrites a row that is freed. It does not reach every copy: SQLite can leave an older one behind when
    // it moves rows between pages, and the search index can keep a deleted word to mark where one of its pages begins. A
    // change that forgets text therefore records, in its own transaction, that a wipe is owed. The record outlasts a crash
    // or a refusal, and the next such change, Expire or open pays it.
    const string WipeOwedTable = "CREATE TABLE wipe_owed(singleton INTEGER PRIMARY KEY CHECK(singleton = 1)) STRICT;";
    const string OweWipe = "INSERT OR IGNORE INTO wipe_owed VALUES(1);";

    void CommitAndWipeLocked(SqliteTransaction tx, bool forgot = true)
    {
        if (forgot)
        {
            using var owe = Command(OweWipe);
            owe.Transaction = tx;
            owe.ExecuteNonQuery();
        }
        tx.Commit();
        WipeLocked();
    }

    bool WipeOwedLocked()
    {
        using var owed = Command("SELECT EXISTS(SELECT 1 FROM wipe_owed)");
        return Convert.ToInt64(owed.ExecuteScalar()) != 0;
    }

    // Writes the search index and then the whole file again from the notes that are left.
    void WipeLocked()
    {
        try
        {
            if (!WipeOwedLocked()) return;
            using var wipe = Command("INSERT INTO personal_words(personal_words) VALUES('rebuild'); VACUUM; DELETE FROM wipe_owed;");
            // Another program may be reading the file. The change itself is made, so its caller does not wait long for this.
            wipe.CommandTimeout = 2;
            wipe.ExecuteNonQuery();
        }
        catch (SqliteException) { }
    }

    /// <summary>
    /// False while the file may still hold text that was deleted, expired or replaced. Another connection was using the file or
    /// the disk refused, or a note of any owner has reached its retention day and <see cref="Expire"/> has not removed it yet.
    /// Such a note is hidden at once, so this is false from that day until the next sweep, also when nothing is wrong. The next
    /// change that forgets text, Expire and the next open try again; only Expire removes an expired note.
    /// </summary>
    public bool ForgottenTextErased
    {
        get
        {
            lock (gate)
            {
                RequireActiveStore();
                using var expired = Command("SELECT EXISTS(SELECT 1 FROM personal_notes WHERE retain_day <= $today)", ("$today", TodayDayNumber()));
                return !WipeOwedLocked() && Convert.ToInt64(expired.ExecuteScalar()) == 0;
            }
        }
    }

    DateTimeOffset NowUtc()
    {
        var now = utcNow();
        return now.Offset == TimeSpan.Zero ? now : now.ToUniversalTime();
    }

    int TodayDayNumber() => DateOnly.FromDateTime(NowUtc().UtcDateTime).DayNumber;

    void RequireActiveStore()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!options.Enabled || db is null)
            throw new ContractException(ErrorCode.Denied);
        if (stopping.IsCancellationRequested)
            throw new ContractException(ErrorCode.Unavailable);
    }

    SqliteCommand Command(string sql, params (string Name, object? Value)[] args)
    {
        var cmd = Connection.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in args)
            cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd;
    }

    public PersonalConsentState GetConsent(Caller caller)
    {
        lock (gate)
        {
            RequireActiveStore();
            PersonalValidation.ValidateOperator(caller);
            return ReadConsentLocked(caller.ActorId);
        }
    }

    public PersonalConsentState GrantConsent(Caller caller)
    {
        lock (gate)
        {
            RequireActiveStore();
            PersonalValidation.ValidateOperator(caller);
            return SetConsentLocked(caller.ActorId, granted: true);
        }
    }

    /// <summary>
    /// Revokes personal-scope consent AND atomically revokes all active provider disclosures for this operator,
    /// so re-granting consent later never silently restores previously allowed providers.
    /// </summary>
    public PersonalConsentState RevokeConsent(Caller caller)
    {
        lock (gate)
        {
            RequireActiveStore();
            PersonalValidation.ValidateOperator(caller);
            return SetConsentLocked(caller.ActorId, granted: false);
        }
    }

    PersonalConsentState ReadConsentLocked(Guid ownerId)
    {
        using var cmd = Command(
            "SELECT granted, revision, updated_utc FROM consent WHERE owner_operator_id = $owner",
            ("$owner", ownerId.ToString("D")));
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
            return new PersonalConsentState(ownerId, Granted: false, Revision: 0, UpdatedUtc: DateTimeOffset.UnixEpoch);

        return new PersonalConsentState(
            ownerId,
            Granted: reader.GetInt64(0) == 1,
            Revision: reader.GetInt64(1),
            UpdatedUtc: ParseIsoUtc(reader.GetString(2)));
    }

    PersonalConsentState SetConsentLocked(Guid ownerId, bool granted)
    {
        var now = NowUtc();
        string nowIso = FormatIsoUtc(now);
        string owner = ownerId.ToString("D");
        int today = TodayDayNumber();

        using var tx = Connection.BeginTransaction();
        using (var cmd = Command("""
            INSERT INTO consent(owner_operator_id, granted, revision, updated_utc)
            VALUES($owner, $granted, 1, $now)
            ON CONFLICT(owner_operator_id) DO UPDATE SET
                granted = excluded.granted,
                revision = consent.revision + 1,
                updated_utc = excluded.updated_utc
            """,
            ("$owner", owner),
            ("$granted", granted ? 1 : 0),
            ("$now", nowIso)))
        {
            cmd.Transaction = tx;
            cmd.ExecuteNonQuery();
        }

        if (!granted)
        {
            using var revokeAll = Command("""
                UPDATE provider_disclosures
                SET allowed = 0,
                    allowed_kinds = '[]',
                    expires_day = $today,
                    revision = revision + 1,
                    updated_utc = $now
                WHERE owner_operator_id = $owner AND allowed = 1
                """,
                ("$owner", owner),
                ("$today", today),
                ("$now", nowIso));
            revokeAll.Transaction = tx;
            revokeAll.ExecuteNonQuery();
        }

        tx.Commit();
        return ReadConsentLocked(ownerId);
    }

    void RequireConsentLocked(Guid ownerId)
    {
        if (!ReadConsentLocked(ownerId).Granted)
            throw new ContractException(ErrorCode.Denied);
    }

    public PersonalNoteRecord CreateNote(Caller caller, PersonalNoteProposal proposal, Guid? idempotencyKey = null)
    {
        lock (gate)
        {
            RequireActiveStore();
            PersonalValidation.ValidateOperator(caller);
            if (proposal is null) throw new ContractException(ErrorCode.InvalidInput);
            proposal.Validate();
            if (proposal.Provenance.ApprovedByOperatorId != caller.ActorId)
                throw new ContractException(ErrorCode.Denied);
            if (idempotencyKey == Guid.Empty)
                throw new ContractException(ErrorCode.InvalidInput);

            PersonalValidation.RejectCredentials(proposal.Title, proposal.Body, proposal.TopicKey);
            RequireConsentLocked(caller.ActorId);

            int today = TodayDayNumber();
            if (proposal.ValidUntil.DayNumber <= today)
                throw new ContractException(ErrorCode.InvalidInput);

            string owner = caller.ActorId.ToString("D");
            string requestDigest = ComputeCreateDigest(proposal);

            using var tx = Connection.BeginTransaction();

            if (idempotencyKey is Guid key)
            {
                if (TryReplayReceiptLocked(tx, owner, key, "create", requestDigest, out Guid replayedNoteId))
                {
                    tx.Commit();
                    return InspectLocked(caller.ActorId, replayedNoteId)
                        ?? throw new ContractException(ErrorCode.NotFound);
                }
            }

            using var retiredCheck = Command(
                "SELECT EXISTS(SELECT 1 FROM retired WHERE id = $id)",
                ("$id", proposal.NoteId.ToString("D")));
            retiredCheck.Transaction = tx;
            if (Convert.ToInt64(retiredCheck.ExecuteScalar()) != 0)
                throw new ContractException(ErrorCode.Conflict);

            using var existsCheck = Command(
                "SELECT EXISTS(SELECT 1 FROM personal_notes WHERE id = $id)",
                ("$id", proposal.NoteId.ToString("D")));
            existsCheck.Transaction = tx;
            if (Convert.ToInt64(existsCheck.ExecuteScalar()) != 0)
                throw new ContractException(ErrorCode.Conflict);

            string nowIso = FormatIsoUtc(NowUtc());
            var allowedProviders = proposal.AllowedProviderIds.IsDefault
                ? ImmutableArray<Guid>.Empty
                : proposal.AllowedProviderIds.Distinct().OrderBy(g => g).ToImmutableArray();

            using var insert = Command("""
                INSERT INTO personal_notes(
                    id, owner_operator_id, version, kind, title, body, topic_key, clearance,
                    valid_day, retain_day, disclosure_mode, allowed_providers,
                    prov_kind, prov_approved_by, prov_approved_utc, prov_source_room, prov_source_message,
                    superseded_by, resolution_reason, created_utc, updated_utc)
                VALUES(
                    $id, $owner, 1, $kind, $title, $body, $topic, $clearance,
                    $valid, $retain, $disclosure, $providers,
                    $provKind, $provBy, $provUtc, $provRoom, $provMsg,
                    NULL, NULL, $now, $now)
                """,
                ("$id", proposal.NoteId.ToString("D")),
                ("$owner", owner),
                ("$kind", (int)proposal.Kind),
                ("$title", proposal.Title),
                ("$body", proposal.Body),
                ("$topic", proposal.TopicKey),
                ("$clearance", (int)proposal.Classification),
                ("$valid", proposal.ValidUntil.DayNumber),
                ("$retain", proposal.RetainUntil.DayNumber),
                ("$disclosure", (int)proposal.DisclosureMode),
                ("$providers", JsonSerializer.Serialize(allowedProviders.Select(g => g.ToString("D")))),
                ("$provKind", (int)proposal.Provenance.Kind),
                ("$provBy", proposal.Provenance.ApprovedByOperatorId.ToString("D")),
                ("$provUtc", FormatIsoUtc(proposal.Provenance.ApprovedUtc)),
                ("$provRoom", proposal.Provenance.SourceRoomId?.ToString("D")),
                ("$provMsg", proposal.Provenance.SourceMessageId?.ToString("D")),
                ("$now", nowIso));
            insert.Transaction = tx;
            if (insert.ExecuteNonQuery() != 1)
                throw new ContractException(ErrorCode.Conflict);

            if (idempotencyKey is Guid recordKey)
            {
                RecordReceiptLocked(tx, owner, recordKey, "create", proposal.NoteId, requestDigest, nowIso);
            }

            tx.Commit();
            return InspectLocked(caller.ActorId, proposal.NoteId)
                ?? throw new InvalidOperationException("Created note missing after commit.");
        }
    }

    public PersonalNoteRecord UpdateNote(Caller caller, PersonalNoteUpdate update)
    {
        lock (gate)
        {
            RequireActiveStore();
            PersonalValidation.ValidateOperator(caller);
            if (update is null) throw new ContractException(ErrorCode.InvalidInput);
            update.Validate();
            PersonalValidation.RejectCredentials(update.Title, update.Body, update.TopicKey);
            RequireConsentLocked(caller.ActorId);

            int today = TodayDayNumber();
            if (update.ValidUntil.DayNumber <= today)
                throw new ContractException(ErrorCode.InvalidInput);

            string nowIso = FormatIsoUtc(NowUtc());
            var allowedProviders = update.AllowedProviderIds.IsDefault
                ? ImmutableArray<Guid>.Empty
                : update.AllowedProviderIds.Distinct().OrderBy(g => g).ToImmutableArray();

            using var tx = Connection.BeginTransaction();
            using var cmd = Command("""
                UPDATE personal_notes
                SET version = version + 1,
                    title = $title,
                    body = $body,
                    topic_key = $topic,
                    clearance = $clearance,
                    valid_day = $valid,
                    retain_day = $retain,
                    disclosure_mode = $disclosure,
                    allowed_providers = $providers,
                    updated_utc = $now
                WHERE id = $id
                  AND owner_operator_id = $owner
                  AND version = $expected
                  AND retain_day > $today
                  AND superseded_by IS NULL
                """,
                ("$id", update.NoteId.ToString("D")),
                ("$owner", caller.ActorId.ToString("D")),
                ("$expected", update.ExpectedVersion),
                ("$today", today),
                ("$title", update.Title),
                ("$body", update.Body),
                ("$topic", update.TopicKey),
                ("$clearance", (int)update.Classification),
                ("$valid", update.ValidUntil.DayNumber),
                ("$retain", update.RetainUntil.DayNumber),
                ("$disclosure", (int)update.DisclosureMode),
                ("$providers", JsonSerializer.Serialize(allowedProviders.Select(g => g.ToString("D")))),
                ("$now", nowIso));
            cmd.Transaction = tx;
            if (cmd.ExecuteNonQuery() != 1)
                throw new ContractException(ErrorCode.Conflict);
            ForgetReceiptsLocked(tx, update.NoteId);

            CommitAndWipeLocked(tx);
            return InspectLocked(caller.ActorId, update.NoteId)
                ?? throw new InvalidOperationException("Updated note missing after commit.");
        }
    }

    /// <summary>
    /// Atomically resolves ALL active conflicting notes on a topic key into a single winning note.
    /// Rejects partial resolutions (e.g. 3-way conflicts or concurrent sibling additions) by verifying
    /// exactly one active retained note remains on the topic key before committing.
    /// Supports optional idempotency key replay for safe lost-response retries.
    /// </summary>
    public PersonalNoteRecord ResolveConflict(Caller caller, ConflictResolutionRequest resolution, Guid? idempotencyKey = null)
    {
        lock (gate)
        {
            RequireActiveStore();
            PersonalValidation.ValidateOperator(caller);
            if (resolution is null) throw new ContractException(ErrorCode.InvalidInput);
            resolution.Validate();
            if (idempotencyKey == Guid.Empty)
                throw new ContractException(ErrorCode.InvalidInput);
            PersonalValidation.RejectCredentials(resolution.Reason, resolution.UpdatedWinningBody);
            RequireConsentLocked(caller.ActorId);

            int today = TodayDayNumber();
            string owner = caller.ActorId.ToString("D");
            string nowIso = FormatIsoUtc(NowUtc());
            string requestDigest = ComputeResolveDigest(resolution);

            using var tx = Connection.BeginTransaction();

            if (idempotencyKey is Guid key)
            {
                if (TryReplayReceiptLocked(tx, owner, key, "resolve", requestDigest, out Guid replayedWinnerId))
                {
                    tx.Commit();
                    return InspectLocked(caller.ActorId, replayedWinnerId)
                        ?? throw new ContractException(ErrorCode.NotFound);
                }
            }

            string? winningTopic;
            using (var winnerQuery = Command("""
                SELECT topic_key
                FROM personal_notes
                WHERE id = $id AND owner_operator_id = $owner AND version = $expected
                  AND retain_day > $today AND superseded_by IS NULL
                """,
                ("$id", resolution.WinningNoteId.ToString("D")),
                ("$owner", owner),
                ("$expected", resolution.WinningExpectedVersion),
                ("$today", today)))
            {
                winnerQuery.Transaction = tx;
                using var reader = winnerQuery.ExecuteReader();
                if (!reader.Read() || reader.IsDBNull(0))
                    throw new ContractException(ErrorCode.Conflict);
                winningTopic = reader.GetString(0);
            }

            foreach (var item in resolution.SupersededNotes)
            {
                using var supersede = Command("""
                    UPDATE personal_notes
                    SET version = version + 1,
                        superseded_by = $winner,
                        resolution_reason = $reason,
                        updated_utc = $now
                    WHERE id = $id
                      AND owner_operator_id = $owner
                      AND version = $expected
                      AND topic_key = $topic
                      AND retain_day > $today
                      AND superseded_by IS NULL
                    """,
                    ("$winner", resolution.WinningNoteId.ToString("D")),
                    ("$reason", resolution.Reason),
                    ("$now", nowIso),
                    ("$id", item.NoteId.ToString("D")),
                    ("$owner", owner),
                    ("$expected", item.ExpectedVersion),
                    ("$topic", winningTopic),
                    ("$today", today));
                supersede.Transaction = tx;
                if (supersede.ExecuteNonQuery() != 1)
                    throw new ContractException(ErrorCode.Conflict);
                // The note may have won an earlier conflict, and the reason given then is overwritten here.
                ForgetReceiptsLocked(tx, item.NoteId);
            }

            // Enforce complete conflict resolution: no unaccounted active sibling may remain on winningTopic.
            using (var remainingCheck = Command("""
                SELECT COUNT(*)
                FROM personal_notes
                WHERE owner_operator_id = $owner
                  AND topic_key = $topic
                  AND retain_day > $today
                  AND superseded_by IS NULL
                """,
                ("$owner", owner),
                ("$topic", winningTopic),
                ("$today", today)))
            {
                remainingCheck.Transaction = tx;
                if (Convert.ToInt64(remainingCheck.ExecuteScalar()) != 1)
                    throw new ContractException(ErrorCode.Conflict);
            }

            using (var updateWinner = Command("""
                UPDATE personal_notes
                SET version = version + 1,
                    body = coalesce($newBody, body),
                    resolution_reason = $reason,
                    updated_utc = $now
                WHERE id = $winner
                  AND owner_operator_id = $owner
                  AND version = $expected
                  AND topic_key = $topic
                  AND retain_day > $today
                  AND superseded_by IS NULL
                """,
                ("$newBody", resolution.UpdatedWinningBody),
                ("$reason", resolution.Reason),
                ("$now", nowIso),
                ("$winner", resolution.WinningNoteId.ToString("D")),
                ("$owner", owner),
                ("$expected", resolution.WinningExpectedVersion),
                ("$topic", winningTopic),
                ("$today", today)))
            {
                updateWinner.Transaction = tx;
                if (updateWinner.ExecuteNonQuery() != 1)
                    throw new ContractException(ErrorCode.Conflict);
            }

            ForgetReceiptsLocked(tx, resolution.WinningNoteId);
            if (idempotencyKey is Guid recordKey)
            {
                RecordReceiptLocked(tx, owner, recordKey, "resolve", resolution.WinningNoteId, requestDigest, nowIso);
            }

            CommitAndWipeLocked(tx);
            return InspectLocked(caller.ActorId, resolution.WinningNoteId)
                ?? throw new InvalidOperationException("Resolved note missing after commit.");
        }
    }

    /// <summary>
    /// Permanently deletes an owned personal note with optimistic concurrency and records a durable tombstone.
    /// Operators may always delete their own notes even after revoking consent.
    /// </summary>
    public void DeleteNote(Caller caller, Guid noteId, long expectedVersion)
    {
        lock (gate)
        {
            RequireActiveStore();
            PersonalValidation.ValidateOperator(caller);
            if (noteId == Guid.Empty || expectedVersion is < 1 or >= Wire.MaxExactInteger)
                throw new ContractException(ErrorCode.InvalidInput);

            int today = TodayDayNumber();

            using var tx = Connection.BeginTransaction();
            using var deleteCmd = Command("""
                DELETE FROM personal_notes
                WHERE id = $id AND owner_operator_id = $owner AND version = $expected
                """,
                ("$id", noteId.ToString("D")),
                ("$owner", caller.ActorId.ToString("D")),
                ("$expected", expectedVersion));
            deleteCmd.Transaction = tx;
            if (deleteCmd.ExecuteNonQuery() != 1)
                throw new ContractException(ErrorCode.Conflict);

            using var tombstone = Command(
                "INSERT INTO retired(id, retired_day) VALUES($id, $day)",
                ("$id", noteId.ToString("D")),
                ("$day", today));
            tombstone.Transaction = tx;
            tombstone.ExecuteNonQuery();
            ForgetReceiptsLocked(tx, noteId);

            CommitAndWipeLocked(tx);
        }
    }

    public PersonalNoteRecord? InspectNote(Caller caller, Guid noteId)
    {
        lock (gate)
        {
            RequireActiveStore();
            PersonalValidation.ValidateOperator(caller);
            if (noteId == Guid.Empty) throw new ContractException(ErrorCode.InvalidInput);
            return InspectLocked(caller.ActorId, noteId);
        }
    }

    public ImmutableArray<PersonalNoteRecord> SearchNotes(
        Caller caller,
        string? query = null,
        bool onlyConflicting = false,
        bool includeSuperseded = false)
    {
        lock (gate)
        {
            RequireActiveStore();
            PersonalValidation.ValidateOperator(caller);
            if (query is not null && query.Length > 128)
                throw new ContractException(ErrorCode.InvalidInput);

            int today = TodayDayNumber();
            var conflictMap = BuildConflictMapLocked(caller.ActorId, today);
            string owner = caller.ActorId.ToString("D");

            string supersededClause = includeSuperseded && !onlyConflicting
                ? ""
                : "AND n.superseded_by IS NULL";

            // Push conflict filtering into SQL BEFORE LIMIT so >128 non-conflicting notes never hide older conflicts.
            string conflictClause = onlyConflicting
                ? """
                  AND n.topic_key IS NOT NULL
                  AND EXISTS (
                      SELECT 1 FROM personal_notes s
                      WHERE s.owner_operator_id = n.owner_operator_id
                        AND s.topic_key = n.topic_key
                        AND s.superseded_by IS NULL
                        AND s.retain_day > $today
                        AND s.id <> n.id
                  )
                  """
                : "";

            SqliteCommand cmd;
            if (!string.IsNullOrWhiteSpace(query))
            {
                string ftsQuery = BuildFtsQuery(query);
                cmd = Command($"""
                    SELECT {NoteSelectColumns("n")}
                    FROM personal_words w
                    JOIN personal_notes n ON n.entry = w.rowid
                    WHERE personal_words MATCH $query
                      AND n.owner_operator_id = $owner
                      AND n.retain_day > $today
                      {supersededClause}
                      {conflictClause}
                    ORDER BY n.updated_utc DESC, n.id ASC
                    LIMIT 128
                    """,
                    ("$query", ftsQuery),
                    ("$owner", owner),
                    ("$today", today));
            }
            else
            {
                cmd = Command($"""
                    SELECT {NoteSelectColumns("n")}
                    FROM personal_notes n
                    WHERE n.owner_operator_id = $owner
                      AND n.retain_day > $today
                      {supersededClause}
                      {conflictClause}
                    ORDER BY n.updated_utc DESC, n.id ASC
                    LIMIT 128
                    """,
                    ("$owner", owner),
                    ("$today", today));
            }

            using (cmd)
            using (var reader = cmd.ExecuteReader())
            {
                var list = ImmutableArray.CreateBuilder<PersonalNoteRecord>();
                while (reader.Read())
                {
                    var note = ReadNoteRow(reader, today, conflictMap);
                    if (PersonalValidation.ContainsCredentialInNote(note))
                        continue;
                    if (onlyConflicting && note.ConflictState != ConflictState.Conflicting)
                        continue;
                    list.Add(note);
                }
                return list.ToImmutable();
            }
        }
    }

    public ProviderDisclosureRule SetProviderDisclosure(Caller caller, ProviderDisclosureSettingRequest request)
    {
        lock (gate)
        {
            RequireActiveStore();
            PersonalValidation.ValidateOperator(caller);
            if (request is null) throw new ContractException(ErrorCode.InvalidInput);
            request.Validate();

            if (request.Allowed)
            {
                RequireConsentLocked(caller.ActorId);
                if (request.ExpiresUtcDay.DayNumber <= TodayDayNumber())
                    throw new ContractException(ErrorCode.InvalidInput);
            }

            var kinds = request.AllowedKinds.IsDefault
                ? ImmutableArray<PersonalNoteKind>.Empty
                : request.AllowedKinds.Distinct().OrderBy(k => (int)k).ToImmutableArray();
            string nowIso = FormatIsoUtc(NowUtc());

            using var tx = Connection.BeginTransaction();
            using var cmd = Command("""
                INSERT INTO provider_disclosures(
                    owner_operator_id, provider_id, allowed, max_classification,
                    allowed_kinds, expires_day, revision, updated_utc)
                VALUES($owner, $provider, $allowed, $maxClass, $kinds, $expires, 1, $now)
                ON CONFLICT(owner_operator_id, provider_id) DO UPDATE SET
                    allowed = excluded.allowed,
                    max_classification = excluded.max_classification,
                    allowed_kinds = excluded.allowed_kinds,
                    expires_day = excluded.expires_day,
                    revision = provider_disclosures.revision + 1,
                    updated_utc = excluded.updated_utc
                """,
                ("$owner", caller.ActorId.ToString("D")),
                ("$provider", request.ProviderId.ToString("D")),
                ("$allowed", request.Allowed ? 1 : 0),
                ("$maxClass", (int)request.MaxClassification),
                ("$kinds", JsonSerializer.Serialize(kinds.Select(k => (int)k))),
                ("$expires", request.ExpiresUtcDay.DayNumber),
                ("$now", nowIso));
            cmd.Transaction = tx;
            cmd.ExecuteNonQuery();
            tx.Commit();

            return GetProviderDisclosureLocked(caller.ActorId, request.ProviderId)
                ?? throw new InvalidOperationException("Disclosure rule missing after commit.");
        }
    }

    public ProviderDisclosureRule RevokeProviderDisclosure(Caller caller, Guid providerId)
    {
        lock (gate)
        {
            RequireActiveStore();
            PersonalValidation.ValidateOperator(caller);
            if (providerId == Guid.Empty) throw new ContractException(ErrorCode.InvalidInput);

            string nowIso = FormatIsoUtc(NowUtc());
            int today = TodayDayNumber();

            using var tx = Connection.BeginTransaction();
            using var cmd = Command("""
                INSERT INTO provider_disclosures(
                    owner_operator_id, provider_id, allowed, max_classification,
                    allowed_kinds, expires_day, revision, updated_utc)
                VALUES($owner, $provider, 0, 0, '[]', $today, 1, $now)
                ON CONFLICT(owner_operator_id, provider_id) DO UPDATE SET
                    allowed = 0,
                    allowed_kinds = '[]',
                    expires_day = $today,
                    revision = provider_disclosures.revision + 1,
                    updated_utc = excluded.updated_utc
                """,
                ("$owner", caller.ActorId.ToString("D")),
                ("$provider", providerId.ToString("D")),
                ("$today", today),
                ("$now", nowIso));
            cmd.Transaction = tx;
            cmd.ExecuteNonQuery();
            tx.Commit();

            return GetProviderDisclosureLocked(caller.ActorId, providerId)
                ?? throw new InvalidOperationException("Disclosure rule missing after revoke.");
        }
    }

    public int RevokeAllProviderDisclosures(Caller caller)
    {
        lock (gate)
        {
            RequireActiveStore();
            PersonalValidation.ValidateOperator(caller);
            string nowIso = FormatIsoUtc(NowUtc());
            int today = TodayDayNumber();

            using var tx = Connection.BeginTransaction();
            using var cmd = Command("""
                UPDATE provider_disclosures
                SET allowed = 0,
                    allowed_kinds = '[]',
                    expires_day = $today,
                    revision = revision + 1,
                    updated_utc = $now
                WHERE owner_operator_id = $owner AND allowed = 1
                """,
                ("$owner", caller.ActorId.ToString("D")),
                ("$today", today),
                ("$now", nowIso));
            cmd.Transaction = tx;
            int updated = cmd.ExecuteNonQuery();
            tx.Commit();
            return updated;
        }
    }

    public ImmutableArray<ProviderDisclosureRule> ListProviderDisclosures(Caller caller)
    {
        lock (gate)
        {
            RequireActiveStore();
            PersonalValidation.ValidateOperator(caller);
            return ListProviderDisclosuresLocked(caller.ActorId);
        }
    }

    /// <summary>
    /// Bounded, untrusted recall of personal memory for a specific agent turn.
    /// Enforces FOUR independent fail-closed gates:
    /// 1) Feature enabled; 2) Persisted operator personal-scope consent; 3) Persisted provider disclosure rule + note disclosure mode;
    /// 4) C28 IPolicyEngine.AuthorizeMemory with ResourceKind.MemoryPersonal and live memory.personal.read grant.
    /// Withholds unresolved conflicting notes so contradictory instructions never leak to an agent, and guarantees
    /// final wire payload length never exceeds <see cref="PersonalRecallRequest.BudgetBytes"/>.
    /// </summary>
    public byte[] RecallForAgent(
        PersonalRecallRequest request,
        IPolicyEngine policyEngine)
    {
        lock (gate)
        {
            RequireActiveStore();
            if (request is null || policyEngine is null)
                throw new ContractException(ErrorCode.InvalidInput);

            PersonalValidation.ValidateOperator(request.Caller);
            if (request.AgentPin is null ||
                request.BudgetBytes < 1 || request.BudgetBytes > RoomLimits.Pilot.ContextBytes ||
                string.IsNullOrWhiteSpace(request.Keywords) || request.Keywords.Length > 128)
                throw new ContractException(ErrorCode.InvalidInput);
            if (EmptyPacketBytes > request.BudgetBytes)
                throw new ArgumentOutOfRangeException(nameof(request.BudgetBytes));

            string ftsQuery = BuildFtsQuery(request.Keywords);
            var consent = ReadConsentLocked(request.Caller.ActorId);

            // Gate 4 (C28): Pass authoritative persisted consent state (never caller-claimed).
            var policyRequest = new MemoryAuthorizationRequest(
                Caller: request.Caller,
                ProjectId: request.ProjectId,
                RoomId: request.RoomId,
                TurnId: request.TurnId,
                Classification: request.Clearance,
                PolicyVersion: request.PolicyVersion,
                AgentPin: request.AgentPin,
                ExpectedAgentIdentityDigest: request.ExpectedAgentIdentityDigest,
                ExpectedEnrollmentRevision: request.ExpectedEnrollmentRevision,
                ConfiguredFeatures: request.ConfiguredFeatures,
                MemoryKind: ResourceKind.MemoryPersonal,
                ResourceId: request.ResourceId,
                Effect: ResourceEffect.Read,
                ResourceProjectId: null,
                ResourceOwnerAgentId: request.AgentPin.AgentId,
                PersonalScopeConsentGranted: consent.Granted,
                RuntimeAdvertisement: request.RuntimeAdvertisement);

            var evaluation = policyEngine.AuthorizeMemory(policyRequest);
            if (!evaluation.IsPermitted)
            {
                throw evaluation.Outcome == PolicyOutcome.StaleRevision
                    ? new ContractException(ErrorCode.StaleRevision)
                    : new ContractException(ErrorCode.Denied);
            }

            // Gate 2: Explicit persisted consent check (redundant defense-in-depth).
            if (!consent.Granted)
                throw new ContractException(ErrorCode.Denied);

            // Gate 3: Persisted provider-specific disclosure rule must exist, be allowed, and be unexpired.
            int today = TodayDayNumber();
            var disclosureRule = GetProviderDisclosureLocked(request.Caller.ActorId, request.AgentPin.ProviderId);
            if (disclosureRule is null || !disclosureRule.Allowed || disclosureRule.ExpiresUtcDay.DayNumber <= today ||
                disclosureRule.AllowedKinds.IsDefaultOrEmpty)
                throw new ContractException(ErrorCode.Denied);

            var effectiveClearance = request.Clearance <= disclosureRule.MaxClassification
                ? request.Clearance
                : disclosureRule.MaxClassification;

            var conflictMap = BuildConflictMapLocked(request.Caller.ActorId, today);
            // Push allowed kinds directly into SQL (validated integer enum values) without premature row LIMIT.
            string allowedKindsSql = string.Join(",", disclosureRule.AllowedKinds.Select(k => ((int)k).ToString(CultureInfo.InvariantCulture)));
            using var cmd = Command($"""
                SELECT {NoteSelectColumns("n")}
                FROM personal_words w
                JOIN personal_notes n ON n.entry = w.rowid
                WHERE personal_words MATCH $query
                  AND n.owner_operator_id = $owner
                  AND n.superseded_by IS NULL
                  AND n.disclosure_mode = $approvedOnly
                  AND n.clearance <= $clearance
                  AND n.kind IN ({allowedKindsSql})
                  AND n.valid_day > $today
                  AND n.retain_day > $today
                ORDER BY n.updated_utc DESC, n.id ASC
                """,
                ("$query", ftsQuery),
                ("$owner", request.Caller.ActorId.ToString("D")),
                ("$approvedOnly", (int)PersonalDisclosureMode.ApprovedProvidersOnly),
                ("$clearance", (int)effectiveClearance),
                ("$today", today));

            var items = new List<PersonalSnippet>();
            int withheldConflicting = 0;
            bool truncated = false;

            byte[] Encode(bool isTruncated) =>
                Wire.Encode(new PersonalRecallPacket([.. items], isTruncated, withheldConflicting));

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var note = ReadNoteRow(reader, today, conflictMap);

                if (!disclosureRule.AllowedKinds.Contains(note.Kind))
                    continue;
                if (!note.AllowedProviderIds.IsDefaultOrEmpty && !note.AllowedProviderIds.Contains(request.AgentPin.ProviderId))
                    continue;
                if (PersonalValidation.ContainsCredentialInNote(note))
                    continue;
                if (note.ConflictState == ConflictState.Conflicting)
                {
                    withheldConflicting++;
                    continue;
                }

                if (truncated)
                    continue;

                if (items.Count == 32)
                {
                    truncated = true;
                    continue;
                }

                items.Add(new PersonalSnippet(
                    note.NoteId,
                    note.Version,
                    note.Kind,
                    note.Title,
                    note.Body,
                    note.TopicKey,
                    note.Provenance.Kind,
                    note.Provenance.ApprovedByOperatorId,
                    Trust: "untrusted"));

                if (Encode(false).Length > request.BudgetBytes)
                {
                    items.RemoveAt(items.Count - 1);
                    truncated = true;
                }
            }

            // Re-verify exact budget AFTER final withheldConflictingCount and truncated flag are known.
            byte[] encoded = Encode(truncated);
            while (encoded.Length > request.BudgetBytes && items.Count > 0)
            {
                items.RemoveAt(items.Count - 1);
                truncated = true;
                encoded = Encode(true);
            }

            if (encoded.Length > request.BudgetBytes)
                throw new ArgumentOutOfRangeException(nameof(request.BudgetBytes));

            return encoded;
        }
    }

    public PersonalMemoryExport Export(Caller caller)
    {
        lock (gate)
        {
            RequireActiveStore();
            PersonalValidation.ValidateOperator(caller);
            int today = TodayDayNumber();
            var consent = ReadConsentLocked(caller.ActorId);
            var disclosures = ListProviderDisclosuresLocked(caller.ActorId);
            var conflictMap = BuildConflictMapLocked(caller.ActorId, today);

            using var cmd = Command($"""
                SELECT {NoteSelectColumns("n")}
                FROM personal_notes n
                WHERE n.owner_operator_id = $owner
                  AND n.retain_day > $today
                ORDER BY n.id ASC
                """,
                ("$owner", caller.ActorId.ToString("D")),
                ("$today", today));

            var notes = ImmutableArray.CreateBuilder<PersonalNoteRecord>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var note = ReadNoteRow(reader, today, conflictMap);
                if (PersonalValidation.ContainsCredentialInNote(note))
                    continue;
                notes.Add(note);
            }

            return new PersonalMemoryExport(
                SchemaVersion: 1,
                Scope: "personal",
                OwnerOperatorId: caller.ActorId,
                Consent: consent,
                ExportedUtc: NowUtc(),
                Notes: notes.ToImmutable(),
                ProviderDisclosures: disclosures);
        }
    }

    public int Expire()
    {
        lock (gate)
        {
            RequireActiveStore();
            int today = TodayDayNumber();

            using var tx = Connection.BeginTransaction();
            using (var tombstone = Command("""
                INSERT OR IGNORE INTO retired(id, retired_day)
                SELECT id, $today FROM personal_notes WHERE retain_day <= $today
                """,
                ("$today", today)))
            {
                tombstone.Transaction = tx;
                tombstone.ExecuteNonQuery();
            }

            int expired;
            using (var deleteCmd = Command(
                "DELETE FROM personal_notes WHERE retain_day <= $today",
                ("$today", today)))
            {
                deleteCmd.Transaction = tx;
                expired = deleteCmd.ExecuteNonQuery();
            }
            int receipts;
            using (var orphans = Command("DELETE FROM idempotency_receipts WHERE note_id NOT IN (SELECT id FROM personal_notes)"))
            {
                orphans.Transaction = tx;
                receipts = orphans.ExecuteNonQuery();
            }

            CommitAndWipeLocked(tx, forgot: expired + receipts > 0);
            return expired;
        }
    }

    bool TryReplayReceiptLocked(
        SqliteTransaction tx,
        string owner,
        Guid key,
        string expectedOperation,
        string requestDigest,
        out Guid noteId)
    {
        using var checkReceipt = Command(
            "SELECT operation, note_id, request_digest FROM idempotency_receipts WHERE owner_operator_id = $owner AND idempotency_key = $key",
            ("$owner", owner),
            ("$key", key.ToString("D")));
        checkReceipt.Transaction = tx;
        using var receiptReader = checkReceipt.ExecuteReader();
        if (!receiptReader.Read())
        {
            noteId = Guid.Empty;
            return false;
        }

        string existingOp = receiptReader.GetString(0);
        string existingNoteId = receiptReader.GetString(1);
        string existingDigest = receiptReader.GetString(2);
        if (!string.Equals(existingOp, expectedOperation, StringComparison.Ordinal) ||
            !string.Equals(existingDigest, requestDigest, StringComparison.Ordinal))
            throw new ContractException(ErrorCode.Conflict);

        noteId = Guid.ParseExact(existingNoteId, "D");
        return true;
    }

    // A receipt holds a digest of the request's text. Whoever reads the file could use it to confirm a guess at text that
    // has since been changed or deleted, so it goes in the same transaction. A late retry then gets a conflict.
    void ForgetReceiptsLocked(SqliteTransaction tx, Guid noteId)
    {
        using var forget = Command("DELETE FROM idempotency_receipts WHERE note_id = $id", ("$id", noteId.ToString("D")));
        forget.Transaction = tx;
        forget.ExecuteNonQuery();
    }

    void RecordReceiptLocked(
        SqliteTransaction tx,
        string owner,
        Guid key,
        string operation,
        Guid noteId,
        string requestDigest,
        string nowIso)
    {
        using var saveReceipt = Command("""
            INSERT INTO idempotency_receipts(owner_operator_id, idempotency_key, operation, note_id, request_digest, created_utc)
            VALUES($owner, $key, $op, $noteId, $digest, $now)
            """,
            ("$owner", owner),
            ("$key", key.ToString("D")),
            ("$op", operation),
            ("$noteId", noteId.ToString("D")),
            ("$digest", requestDigest),
            ("$now", nowIso));
        saveReceipt.Transaction = tx;
        saveReceipt.ExecuteNonQuery();
    }

    PersonalNoteRecord? InspectLocked(Guid ownerId, Guid noteId)
    {
        int today = TodayDayNumber();
        var conflictMap = BuildConflictMapLocked(ownerId, today);
        using var cmd = Command($"""
            SELECT {NoteSelectColumns("n")}
            FROM personal_notes n
            WHERE n.id = $id AND n.owner_operator_id = $owner AND n.retain_day > $today
            """,
            ("$id", noteId.ToString("D")),
            ("$owner", ownerId.ToString("D")),
            ("$today", today));
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;
        var note = ReadNoteRow(reader, today, conflictMap);
        if (PersonalValidation.ContainsCredentialInNote(note))
            return null;
        return note;
    }

    ProviderDisclosureRule? GetProviderDisclosureLocked(Guid ownerId, Guid providerId)
    {
        using var cmd = Command("""
            SELECT provider_id, allowed, max_classification, allowed_kinds, expires_day, revision, updated_utc
            FROM provider_disclosures
            WHERE owner_operator_id = $owner AND provider_id = $provider
            """,
            ("$owner", ownerId.ToString("D")),
            ("$provider", providerId.ToString("D")));
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadDisclosureRow(reader) : null;
    }

    ImmutableArray<ProviderDisclosureRule> ListProviderDisclosuresLocked(Guid ownerId)
    {
        using var cmd = Command("""
            SELECT provider_id, allowed, max_classification, allowed_kinds, expires_day, revision, updated_utc
            FROM provider_disclosures
            WHERE owner_operator_id = $owner
            ORDER BY provider_id ASC
            """,
            ("$owner", ownerId.ToString("D")));
        using var reader = cmd.ExecuteReader();
        var list = ImmutableArray.CreateBuilder<ProviderDisclosureRule>();
        while (reader.Read())
            list.Add(ReadDisclosureRow(reader));
        return list.ToImmutable();
    }

    Dictionary<string, List<Guid>> BuildConflictMapLocked(Guid ownerId, int today)
    {
        var map = new Dictionary<string, List<Guid>>(StringComparer.Ordinal);
        using var cmd = Command("""
            SELECT topic_key, id
            FROM personal_notes
            WHERE owner_operator_id = $owner
              AND topic_key IS NOT NULL
              AND superseded_by IS NULL
              AND retain_day > $today
            ORDER BY id ASC
            """,
            ("$owner", ownerId.ToString("D")),
            ("$today", today));
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            string topic = reader.GetString(0);
            Guid id = Guid.ParseExact(reader.GetString(1), "D");
            if (!map.TryGetValue(topic, out var list))
            {
                list = [];
                map[topic] = list;
            }
            list.Add(id);
        }
        return map;
    }

    static string NoteSelectColumns(string alias) => $"""
        {alias}.id, {alias}.owner_operator_id, {alias}.version, {alias}.kind, {alias}.title, {alias}.body,
        {alias}.topic_key, {alias}.clearance, {alias}.valid_day, {alias}.retain_day,
        {alias}.disclosure_mode, {alias}.allowed_providers,
        {alias}.prov_kind, {alias}.prov_approved_by, {alias}.prov_approved_utc,
        {alias}.prov_source_room, {alias}.prov_source_message,
        {alias}.superseded_by, {alias}.resolution_reason,
        {alias}.created_utc, {alias}.updated_utc
        """;

    static PersonalNoteRecord ReadNoteRow(SqliteDataReader r, int today, Dictionary<string, List<Guid>> conflictMap)
    {
        Guid noteId = Guid.ParseExact(r.GetString(0), "D");
        Guid ownerId = Guid.ParseExact(r.GetString(1), "D");
        long version = r.GetInt64(2);
        var kind = (PersonalNoteKind)r.GetInt32(3);
        string title = r.GetString(4);
        string body = r.GetString(5);
        string? topicKey = r.IsDBNull(6) ? null : r.GetString(6);
        var clearance = (Classification)r.GetInt32(7);
        int validDay = r.GetInt32(8);
        int retainDay = r.GetInt32(9);
        var disclosureMode = (PersonalDisclosureMode)r.GetInt32(10);
        var providerStrings = JsonSerializer.Deserialize<string[]>(r.GetString(11)) ?? [];
        var allowedProviders = providerStrings.Select(s => Guid.ParseExact(s, "D")).ToImmutableArray();

        var provenance = new PersonalProvenance(
            Kind: (PersonalProvenanceKind)r.GetInt32(12),
            ApprovedByOperatorId: Guid.ParseExact(r.GetString(13), "D"),
            ApprovedUtc: ParseIsoUtc(r.GetString(14)),
            ExplicitOperatorApproval: true,
            SourceRoomId: r.IsDBNull(15) ? null : Guid.ParseExact(r.GetString(15), "D"),
            SourceMessageId: r.IsDBNull(16) ? null : Guid.ParseExact(r.GetString(16), "D"));

        Guid? supersededBy = r.IsDBNull(17) ? null : Guid.ParseExact(r.GetString(17), "D");
        string? resolutionReason = r.IsDBNull(18) ? null : r.GetString(18);
        DateTimeOffset createdUtc = ParseIsoUtc(r.GetString(19));
        DateTimeOffset updatedUtc = ParseIsoUtc(r.GetString(20));

        ConflictState conflictState = ConflictState.None;
        ImmutableArray<Guid> conflicts = ImmutableArray<Guid>.Empty;
        if (supersededBy is not null)
        {
            conflictState = ConflictState.Superseded;
        }
        else if (topicKey is not null && conflictMap.TryGetValue(topicKey, out var siblings) && siblings.Count > 1)
        {
            conflictState = ConflictState.Conflicting;
            conflicts = siblings.Where(id => id != noteId).ToImmutableArray();
        }

        return new PersonalNoteRecord(
            NoteId: noteId,
            OwnerOperatorId: ownerId,
            Version: version,
            Kind: kind,
            Title: title,
            Body: body,
            TopicKey: topicKey,
            Classification: clearance,
            ValidUntil: DateOnly.FromDayNumber(validDay),
            RetainUntil: DateOnly.FromDayNumber(retainDay),
            DisclosureMode: disclosureMode,
            AllowedProviderIds: allowedProviders,
            Provenance: provenance,
            ConflictState: conflictState,
            ConflictingNoteIds: conflicts,
            SupersededByNoteId: supersededBy,
            ResolutionReason: resolutionReason,
            Stale: validDay <= today,
            CreatedUtc: createdUtc,
            UpdatedUtc: updatedUtc);
    }

    static ProviderDisclosureRule ReadDisclosureRow(SqliteDataReader r)
    {
        var kindInts = JsonSerializer.Deserialize<int[]>(r.GetString(3)) ?? [];
        return new ProviderDisclosureRule(
            ProviderId: Guid.ParseExact(r.GetString(0), "D"),
            Allowed: r.GetInt64(1) == 1,
            MaxClassification: (Classification)r.GetInt32(2),
            AllowedKinds: kindInts.Select(k => (PersonalNoteKind)k).ToImmutableArray(),
            ExpiresUtcDay: DateOnly.FromDayNumber(r.GetInt32(4)),
            Revision: r.GetInt64(5),
            UpdatedUtc: ParseIsoUtc(r.GetString(6)));
    }

    static string BuildFtsQuery(string keywords)
    {
        var words = Regex.Matches(keywords, @"[\p{L}\p{N}]+", RegexOptions.CultureInvariant)
            .Select(m => "\"" + m.Value + "\"")
            .ToArray();
        if (words.Length is < 1 or > 12)
            throw new ContractException(ErrorCode.InvalidInput);
        return string.Join(" AND ", words);
    }

    static string ComputeCreateDigest(PersonalNoteProposal proposal)
    {
        var normalizedProviders = proposal.AllowedProviderIds.IsDefault
            ? ImmutableArray<Guid>.Empty
            : proposal.AllowedProviderIds.Distinct().OrderBy(g => g).ToImmutableArray();
        // The approval time is stamped when a request arrives, so a retry carries a later one. It is not part of what was asked.
        var canonical = proposal with
        {
            AllowedProviderIds = normalizedProviders,
            Provenance = proposal.Provenance with { ApprovedUtc = DateTimeOffset.UnixEpoch }
        };
        return Convert.ToHexStringLower(SHA256.HashData(Wire.Encode(canonical)));
    }

    static string ComputeResolveDigest(ConflictResolutionRequest resolution)
    {
        var normalizedSuperseded = resolution.SupersededNotes
            .OrderBy(s => s.NoteId)
            .ToImmutableArray();
        var canonical = resolution with { SupersededNotes = normalizedSuperseded };
        return Convert.ToHexStringLower(SHA256.HashData(Wire.Encode(canonical)));
    }

    static string FormatIsoUtc(DateTimeOffset utc) =>
        utc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    static DateTimeOffset ParseIsoUtc(string value) =>
        DateTimeOffset.ParseExact(value, "O", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            db?.Dispose();
            directoryLease?.Dispose();
        }
    }
}
