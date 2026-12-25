using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Poe.Contracts;

namespace Poe.Memory;

// Single trusted host owner serializes calls (including revocation) and provides a protected SQLite path.
// Source excerpts and approval sessions are process-local. Only approved notes reach SQLite.
public sealed partial class ProjectMemory : IDisposable
{
    // SQLite application ID "PME1". Independently version the database schema below.
    const int ApplicationId=0x504d4531;
    // The UTF-8 text of all notes together. A wipe writes the whole file again while recalls wait for it (Wipe).
    public const long MaxStoredTextBytes=64L*1024*1024;
    static readonly int EmptyPacketBytes=Wire.Encode(new Packet([],false)).Length;
    readonly SqliteConnection db;
    readonly Func<DateOnly> utcDay;
    sealed record Session(Guid Project,Guid Room,Guid Actor,Guid? Provider,Classification Clearance,Guid[] Allowed);
    sealed record Source(Guid Project,Message Message,long Version,Classification Classification,bool Shareable);
    readonly Dictionary<Guid,Session> sessions=[];
    readonly Dictionary<Guid,Source> sources=[];
    readonly Dictionary<Guid,(Guid Operator,Guid Note,string Digest,int Expiry)> approvals=[];
    bool replaying;
    // Host operations use the same UTC day as their serialized retention sweep.
    internal DateOnly? HostDay { get; set; }
    int Today => (HostDay ?? utcDay()).DayNumber;
    static UnauthorizedAccessException Denied() => new("Memory operation refused");

    public ProjectMemory(string dataSource,Func<DateOnly>? utcDay=null) : this(dataSource, utcDay, false) { }

    internal ProjectMemory(string dataSource, Func<DateOnly>? utcDay, bool hostControlled, bool requireBinding = false)
    {
        this.utcDay=utcDay??(()=>DateOnly.FromDateTime(DateTime.UtcNow));
        db=new(new SqliteConnectionStringBuilder { DataSource=dataSource,Pooling=false }.ToString());
        db.Open();
        try
        {
            OverwriteFreed();
            using var tx=db.BeginTransaction();
            using var cmd=db.CreateCommand();
            cmd.Transaction=tx;
            long Number(string sql)
            {
                cmd.CommandText=sql;
                return Convert.ToInt64(cmd.ExecuteScalar());
            }
            if (!hostControlled && Number("SELECT count(*) FROM sqlite_schema WHERE name='host_binding'")!=0)
                throw new InvalidOperationException("Open a host-controlled memory database through ProjectMemoryHost");
            if (requireBinding && Number("SELECT count(*) FROM sqlite_schema WHERE type='table' AND name='host_binding'") != 1)
                throw new InvalidOperationException("Reopening project memory requires an enrolled content database");
            var version=Number("PRAGMA user_version");
            var owner=Number("PRAGMA application_id");
            if (version==0 && owner==0 && Number("SELECT count(*) FROM sqlite_schema")==0)
            {
                cmd.CommandText=$"""
                    CREATE TABLE heads(id TEXT PRIMARY KEY, project TEXT NOT NULL, room TEXT NOT NULL, revision INTEGER NOT NULL, fingerprint TEXT NOT NULL);
                    CREATE TABLE notes(entry INTEGER PRIMARY KEY,id TEXT UNIQUE NOT NULL, project TEXT, version INTEGER, kind INTEGER NOT NULL, body TEXT,
                        source TEXT, origin TEXT, revision INTEGER, clearance INTEGER, audience TEXT, provider TEXT, shared INTEGER,
                        valid INTEGER, retain INTEGER, artifactId TEXT, artifactHash TEXT, sourceAuthor TEXT, promotedBy TEXT, promotion INTEGER, sourceProvenance TEXT);
                    CREATE VIRTUAL TABLE words USING fts5(body);
                    CREATE TRIGGER add_words AFTER INSERT ON notes BEGIN INSERT INTO words(rowid,body) VALUES(new.entry,new.body); END;
                    CREATE TRIGGER remove_words AFTER DELETE ON notes BEGIN DELETE FROM words WHERE rowid=old.entry; END;
                    CREATE TRIGGER change_words AFTER UPDATE OF body ON notes BEGIN UPDATE words SET body=new.body WHERE rowid=new.entry; END;
                    CREATE TABLE retired(id TEXT PRIMARY KEY);
                    PRAGMA application_id={ApplicationId};
                    PRAGMA user_version=2;
                    """;
                cmd.ExecuteNonQuery();
            }
            else if (version==1 && owner==ApplicationId)
            {
                // V1 kept only a sender UUID. The origin of an existing excerpt cannot be inferred.
                cmd.CommandText="ALTER TABLE notes ADD COLUMN sourceProvenance TEXT; PRAGMA user_version=2;";
                cmd.ExecuteNonQuery();
            }
            else if (version!=2 || owner!=ApplicationId) throw new InvalidOperationException("Unsupported project memory schema");
            tx.Commit();
            // ProjectMemoryHost does both once its control store has accepted this one.
            if (!hostControlled) { RecordForgetting(); Wipe(); }
        }
        catch { db.Dispose(); throw; }
    }

    // #116: SQLite leaves the bytes of a deleted row in the file unless told to overwrite them. A wipe also copies every
    // live note, and that copy must not go to a temporary file outside the private directory. A change must not reach the
    // file before its commit: the host learns of an abandoned change only from the checkpoint that it reserves just before
    // that. These settings last for one connection, so every open sets them and refuses to go on without them.
    void OverwriteFreed()
    {
        using var cmd=Command("PRAGMA secure_delete=ON; PRAGMA temp_store=MEMORY; PRAGMA cache_spill=OFF");
        cmd.ExecuteNonQuery();
        cmd.CommandText="PRAGMA secure_delete";
        if (Convert.ToInt64(cmd.ExecuteScalar())!=1) throw new InvalidOperationException("Project memory requires SQLite secure_delete");
        cmd.CommandText="PRAGMA temp_store";
        if (Convert.ToInt64(cmd.ExecuteScalar())!=2) throw new InvalidOperationException("Project memory requires SQLite temp_store=MEMORY");
        cmd.CommandText="PRAGMA cache_spill";
        if (Convert.ToInt64(cmd.ExecuteScalar())!=0) throw new InvalidOperationException("Project memory requires SQLite cache_spill=OFF");
    }

    // secure_delete does not reach every copy of a note. SQLite can leave an older one in the unused part of a page when it
    // moves rows, and words_idx keeps a deleted word that marks where a page of the index begins. So the file records that a
    // wipe is owed, in the transaction that removes or replaces a text. The triggers are kept in the file, so an earlier
    // build that opens it records this too. A store without them may already hold such text and owes a wipe at once.
    void RecordForgetting()
    {
        using var cmd=Command("SELECT count(*) FROM main.sqlite_schema WHERE name='wipe'");
        if (Convert.ToInt64(cmd.ExecuteScalar())!=0) return;
        using var tx=db.BeginTransaction();
        cmd.Transaction=tx;
        cmd.CommandText="""
            CREATE TABLE main.wipe(owed INTEGER NOT NULL);
            INSERT INTO main.wipe VALUES(1);
            CREATE TRIGGER main.owe_removed AFTER DELETE ON notes BEGIN UPDATE wipe SET owed=1; END;
            CREATE TRIGGER main.owe_replaced AFTER UPDATE OF body ON notes BEGIN UPDATE wipe SET owed=1; END;
            INSERT INTO words(words,rank) VALUES('secure-delete',1);
            """;
        cmd.ExecuteNonQuery();
        tx.Commit();
    }

    // False while the file may still hold text that was deleted, expired or replaced, and when the file cannot be read.
    // A note past its retention day is hidden at once, but its text stays until a sweep succeeds. A sweep that fails takes
    // its own record of the wipe back with it, so the note counts here too.
    public bool ForgottenTextErased
    {
        get
        {
            int day=Math.Max(Today,utcDay().DayNumber);
            try
            {
                using var cmd=Command("SELECT NOT EXISTS(SELECT 1 FROM main.notes WHERE retain<=$day)",("$day",day));
                cmd.CommandTimeout=WipeSeconds;
                return !WipeOwed() && cmd.ExecuteScalar() is 1L;
            }
            catch (SqliteException) { return false; }
        }
    }

    // How long a wipe waits for another program. The change itself is made, so its caller does not wait longer.
    const int WipeSeconds=2;
    bool WipeOwed()
    {
        using var cmd=Command("SELECT owed FROM main.wipe");
        cmd.CommandTimeout=WipeSeconds;
        return cmd.ExecuteScalar() is not 0L;
    }

    // Writes the search index and then the whole file again from the notes that are left. The rebuild and VACUUM each take
    // the exclusive lock before they do any work, so a program that is reading the file is found first, however large the
    // file is. A crash or a refusal leaves the wipe owed. The next change, Expire or open tries again. Pages may go to the
    // file early here, or the whole file would have to fit in the page cache as well.
    internal bool Wipe()
    {
        try
        {
            if (!WipeOwed()) return true;
            using var cmd=Command("PRAGMA cache_spill=ON; BEGIN EXCLUSIVE; INSERT INTO words(words) VALUES('rebuild'); COMMIT; VACUUM main; UPDATE main.wipe SET owed=0;");
            cmd.CommandTimeout=WipeSeconds;
            cmd.ExecuteNonQuery();
            return true;
        }
        catch (SqliteException)
        {
            // SQLite does not end the transaction after every failure of the rebuild. When none is open this does nothing.
            _=SQLitePCL.raw.sqlite3_exec(db.Handle,"ROLLBACK");
            return false;
        }
        finally { _=SQLitePCL.raw.sqlite3_exec(db.Handle,"PRAGMA cache_spill=OFF"); }
    }

    SqliteCommand Command(string sql,params (string,object?)[] args)
    {
        var cmd=db.CreateCommand(); cmd.CommandText=sql;
        foreach (var (name,value) in args) cmd.Parameters.AddWithValue(name,value??DBNull.Value);
        return cmd;
    }
    Guid Register(Room room,Guid actor,Guid? provider,Classification clearance)
    {
        room.Validate();
        if (room.ProjectId is not {} project || actor==Guid.Empty || !Enum.IsDefined(clearance)) throw Denied();
        var handle=Guid.NewGuid();
        if (provider!=null && clearance>room.Classification) clearance=room.Classification;
        sessions.Add(handle,new(project,room.RoomId,actor,provider,clearance,[..room.AllowedProviderIds]));
        return handle;
    }
    public Guid RegisterOperator(Room room,Caller authenticatedOperator,Classification clearance) =>
        Register(room,authenticatedOperator.ActorId,null,clearance);

    public Guid RegisterAgent(Room room,AgentRegistration registration,Classification clearance)
    {
        RequirePermittedParticipant(room,registration);
        return Register(room,registration.AgentId,registration.ProviderId,clearance);
    }

    static Participant RequirePermittedParticipant(Room room,AgentRegistration registration)
    {
        room.Validate(); registration.Validate();
        var participant=room.Participants.FirstOrDefault(p=>p.AgentId==registration.AgentId);
        if (participant==null || !registration.Enabled || registration.PolicyStatus!=Entitlement.Permitted ||
            !room.AllowedProviderIds.Contains(registration.ProviderId)) throw Denied();
        return participant;
    }

    public void Revoke(Guid handle)
    {
        if (sessions.Remove(handle,out var session) && session.Provider==null)
            foreach (var key in approvals.Where(a=>a.Value.Operator==handle).Select(a=>a.Key).ToArray()) approvals.Remove(key);
    }
    Session Resolve(Guid handle) => sessions.TryGetValue(handle,out var actor)?actor:throw Denied();

    // C02/C05 supply an immutable transcript row and trusted revision/policy. An ineligible
    // revision still invalidates old evidence, without retaining its text or private reasoning.
    public void Observe(Room room,Message message,long revision,SourceChannel channel,bool allowProjectSharing=false)
    {
        room.Validate(); message.Validate();
        if (room.ProjectId is not {} project || message.RoomId!=room.RoomId || !Enum.IsDefined(channel) ||
            (message.SenderKind==SenderKind.Agent && !room.Participants.Any(p=>p.AgentId==message.SenderId)) ||
            message.RecipientIds.Any(id=>!room.Participants.Any(p=>p.AgentId==id)) ||
            revision is <1 or >Wire.MaxExactInteger) throw Denied();
        bool eligible=channel==SourceChannel.Visible && message.Visibility!=Visibility.Operator && !CredentialLike(message.Content);
        // An identical observation may hydrate the process-local cache after a restart.
        // A changed transcript or policy needs a new trusted revision, even at the same message ID.
        string fingerprint=eligible ? string.Join("/",Convert.ToHexStringLower(SHA256.HashData(Wire.Encode(message))),
            (int)room.Classification,allowProjectSharing) : "withheld";
        RecordHead(project,room.RoomId,message.MessageId,revision,fingerprint);
        if (!eligible) sources.Remove(message.MessageId);
        else sources[message.MessageId]=new(project,message,revision,room.Classification,allowProjectSharing);
    }

    // A deleted source has an authoritative revision but no message body to rehydrate.
    internal void Withdraw(Guid project,Guid room,Guid message,long revision)
    {
        if (project==Guid.Empty || room==Guid.Empty || message==Guid.Empty || revision is <1 or >Wire.MaxExactInteger)
            throw Denied();
        RecordHead(project,room,message,revision,"withheld");
        sources.Remove(message);
    }

    // The host publishes this instance only after every persisted head has been replayed or withdrawn.
    // SQLite holds the pending IDs, in memory (OverwriteFreed).
    internal void ReplaySources(Action replay)
    {
        using var begin=Command("CREATE TEMP TABLE pending_replay(id TEXT PRIMARY KEY); INSERT INTO pending_replay SELECT id FROM heads");
        begin.ExecuteNonQuery();
        replaying=true;
        try
        {
            replay();
            using var remaining=Command("SELECT EXISTS(SELECT 1 FROM pending_replay)");
            if ((long)remaining.ExecuteScalar()! != 0) throw new InvalidOperationException("Incomplete project memory source replay");
        }
        finally
        {
            replaying=false;
            using var end=Command("DROP TABLE pending_replay");
            end.ExecuteNonQuery();
        }
    }

    void RecordHead(Guid project,Guid room,Guid message,long revision,string fingerprint)
    {
        using var cmd=Command("""
            INSERT INTO heads VALUES ($id,$p,$room,$v,$fingerprint) ON CONFLICT(id) DO UPDATE SET revision=excluded.revision,fingerprint=excluded.fingerprint
            WHERE heads.project=excluded.project AND heads.room=excluded.room AND
                (heads.revision<excluded.revision OR (heads.revision=excluded.revision AND heads.fingerprint=excluded.fingerprint))
            """,("$id",message.ToString()),("$p",project.ToString()),("$room",room.ToString()),("$v",revision),("$fingerprint",fingerprint));
        if (cmd.ExecuteNonQuery()!=1) throw new InvalidOperationException("Invalid source revision");
        if (replaying)
        {
            using var hydrated=Command("DELETE FROM pending_replay WHERE id=$id",("$id",message.ToString()));
            hydrated.ExecuteNonQuery();
        }
    }

    public Guid Approve(Guid handle,Candidate proposal)
    {
        ValidatePromotion(Resolve(handle),proposal);
        var token=Guid.NewGuid();
        approvals.Add(token,(handle,proposal.Note,Digest(proposal),Today+1));
        return token;
    }
    Source ValidatePromotion(Session actor,Candidate p)
    {
        p.Validate();
        if (actor.Provider!=null || !sources.TryGetValue(p.Source,out var s) || s.Project!=actor.Project ||
            s.Message.RoomId!=actor.Room || s.Version!=p.SourceVersion || s.Classification>actor.Clearance ||
            (p.ProjectWide && (!s.Shareable || s.Message.Visibility!=Visibility.Room)) || !actor.Allowed.Contains(p.Provider) ||
            p.ValidUntil.DayNumber<=Today || !s.Message.Content.Contains(p.Excerpt,StringComparison.Ordinal) ||
            CredentialLike(p.Excerpt) || (p.Artifact!=null && !s.Message.Artifacts.Contains(p.Artifact))) throw Denied();
        return s;
    }
    static string Digest(Candidate p) => Convert.ToHexStringLower(SHA256.HashData(Wire.Encode(p)));
    static bool CredentialLike(string text) => Regex.IsMatch(text,
        @"\b(?:(?:gh[pousr]_|github_pat_|sk-|xai-)[A-Za-z0-9_-]{20,}|AIza[A-Za-z0-9_-]{35})|-----BEGIN (?:[A-Z0-9]+ )*PRIVATE KEY|\b(?:access_token|refresh_token|id_token)[""]?\s*[:=]",
        RegexOptions.CultureInvariant|RegexOptions.IgnoreCase|RegexOptions.NonBacktracking);

    // Keep only host-defined origins. Message content and arbitrary provenance strings are never labels.
    static string? Origin(Message m) => (m.SenderKind,m.Provenance) switch
    {
        (SenderKind.Agent,"engine.quoted-dissent") => "engine.quoted-dissent",
        (SenderKind.Agent,"provider") => "provider",
        (SenderKind.Operator,"operator") => "operator",
        (SenderKind.System,"system") => "system",
        _ => null
    };

    public void Promote(Guid handle,Guid token,Candidate p)
    {
        if (!approvals.TryGetValue(token,out var grant) || grant.Operator!=handle || grant.Digest!=Digest(p) ||
            grant.Expiry<=Today) throw Denied();
        var actor=Resolve(handle);
        var s=ValidatePromotion(actor,p);
        var m=s.Message;
        var audience=m.Visibility==Visibility.Recipients ? m.RecipientIds.AsEnumerable() : null;
        if (audience!=null && m.SenderKind==SenderKind.Agent) audience=audience.Append(m.SenderId);
        using var tx=db.BeginTransaction();
        // BeginTransaction takes the write lock, so nobody adds text between this sum and the commit. A note past its
        // retention day counts until a sweep removes it, because its text is still in the file.
        using var stored=Command("""
            SELECT coalesce(sum(length(CAST(body AS BLOB))),0),coalesce(sum(length(CAST(body AS BLOB))) FILTER (WHERE id=$id),0) FROM notes
            """,("$id",p.Note.ToString()));
        stored.Transaction=tx;
        long total,growth;
        using (var row=stored.ExecuteReader())
        {
            row.Read();
            total=row.GetInt64(0); growth=Encoding.UTF8.GetByteCount(p.Excerpt)-row.GetInt64(1);
        }
        using var cmd=Command("""
            INSERT INTO notes(id,project,version,kind,body,source,origin,revision,clearance,audience,provider,shared,
                valid,retain,artifactId,artifactHash,sourceAuthor,promotedBy,promotion,sourceProvenance)
            SELECT $id,$project,1,$kind,$body,$source,$room,$rev,$level,$audience,$provider,$shared,$valid,$retain,$artifact,$hash,
                $author,$actor,(SELECT coalesce(max(promotion),0)+1 FROM notes),$provenance
            WHERE NOT EXISTS (SELECT 1 FROM retired WHERE id=$id)
              AND ($expected=0 OR EXISTS (SELECT 1 FROM notes WHERE id=$id AND project=$project AND version=$expected))
            ON CONFLICT(id) DO UPDATE SET version=notes.version+1,kind=excluded.kind,body=excluded.body,
                source=excluded.source,revision=excluded.revision,clearance=excluded.clearance,audience=excluded.audience,
                provider=excluded.provider,shared=excluded.shared,valid=excluded.valid,retain=excluded.retain,
                artifactId=excluded.artifactId,artifactHash=excluded.artifactHash,sourceAuthor=excluded.sourceAuthor,
                promotedBy=excluded.promotedBy,promotion=excluded.promotion,sourceProvenance=excluded.sourceProvenance
            WHERE notes.version=$expected AND notes.project=excluded.project AND notes.origin=excluded.origin
              AND notes.retain>$today AND notes.clearance<=$operatorClearance
              AND (notes.kind!=$decision OR (excluded.kind=$decision AND notes.sourceAuthor=excluded.sourceAuthor))
            """,("$id",p.Note.ToString()),("$project",s.Project.ToString()),("$kind",(int)p.Kind),("$body",p.Excerpt),
            ("$source",m.MessageId.ToString()),("$room",m.RoomId.ToString()),("$rev",s.Version),("$level",(int)s.Classification),
            ("$audience",audience==null?null:JsonSerializer.Serialize(audience.Distinct())),("$provider",p.Provider.ToString()),
            ("$shared",p.ProjectWide),("$valid",p.ValidUntil.DayNumber),("$retain",p.RetainUntil.DayNumber),
            ("$artifact",p.Artifact?.ArtifactId.ToString()),("$hash",p.Artifact?.Sha256),("$author",m.SenderId.ToString()),
            ("$provenance",Origin(m)),("$actor",actor.Actor.ToString()),("$expected",p.ExpectedVersion),("$today",Today),("$decision",(int)NoteKind.Decision),
            ("$operatorClearance",(int)actor.Clearance));
        cmd.Transaction=tx;
        if (cmd.ExecuteNonQuery()!=1) throw new InvalidOperationException("Stale memory revision");
        // After the stale check, because deleting notes would not help a stale request. Nothing has reached the file yet
        // (OverwriteFreed), so the rollback leaves none of this text behind.
        if (growth>0 && total+growth>MaxStoredTextBytes) throw new MemoryFullException();
        CommitNotes(tx);
        approvals.Remove(token);
    }

    // The host supplies the live room, registration and clearance from its authority, and the engine's current turn.
    // Returning null omits the optional packet when even its empty envelope cannot fit.
    public byte[]? ContextForTurn(Guid handle,TurnRequest turn,Room currentRoom,AgentRegistration registration,
        Classification clearance,string keywords)
    {
        var session=Resolve(handle);
        var participant=RequirePermittedParticipant(currentRoom,registration);
        turn.Validate();
        if (!Enum.IsDefined(clearance) || currentRoom.State!=RoomState.Running || session.Project!=currentRoom.ProjectId ||
            session.Room!=currentRoom.RoomId || turn.RoomId!=currentRoom.RoomId || session.Actor!=turn.AgentId ||
            registration.AgentId!=turn.AgentId || session.Provider!=registration.ProviderId ||
            turn.Mode!=currentRoom.Mode || turn.Role!=participant.Role) throw Denied();
        if (clearance>session.Clearance) clearance=session.Clearance;
        if (clearance>currentRoom.Classification) clearance=currentRoom.Classification;

        // The engine measures the canonical ContextSnapshot data, independent of the v1 wire envelope.
        using var transcript=JsonDocument.Parse(Wire.Encode(turn.Context));
        int remaining=currentRoom.Limits.ContextBytes-Encoding.UTF8.GetByteCount(transcript.RootElement.GetProperty("data").GetRawText());
        if (remaining<0) throw new ContractException(ErrorCode.TooLarge);
        if (remaining<EmptyPacketBytes) return null;
        return ReadContext(session with { Clearance=clearance },keywords,remaining);
    }

    public byte[] Context(Guid handle,string keywords,int budget)
    {
        var s=Resolve(handle);
        if (s.Provider==null) throw Denied();
        return ReadContext(s,keywords,budget);
    }

    byte[] ReadContext(Session s,string keywords,int budget)
    {
        if (budget<1 || budget>RoomLimits.Pilot.ContextBytes || keywords.Length is <1 or >128) throw new ArgumentOutOfRangeException();
        var words=Regex.Matches(keywords,@"[\p{L}\p{N}]+").Select(m=>"\""+m.Value+"\"").ToArray();
        if (words.Length is <1 or >12) throw new ArgumentException("Invalid search");
        using var cmd=Command("""
            SELECT n.id,n.version,n.kind,n.body,n.source,n.origin,n.revision,n.sourceAuthor,n.promotedBy,n.artifactId,n.artifactHash,n.sourceProvenance
            FROM words JOIN notes n ON n.entry=words.rowid JOIN heads h ON h.id=n.source AND h.revision=n.revision
            WHERE words MATCH $query AND n.project=$project AND n.provider=$provider AND n.clearance<=$level
              AND (n.shared OR n.origin=$room) AND (n.audience IS NULL OR EXISTS (SELECT 1 FROM json_each(n.audience) WHERE value=$agent))
              AND n.valid>$now AND n.retain>$now ORDER BY n.promotion DESC LIMIT 33
            """,("$query",string.Join(" AND ",words)),("$project",s.Project.ToString()),("$provider",s.Provider.ToString()),
            ("$level",(int)s.Clearance),("$room",s.Room.ToString()),("$agent",s.Actor.ToString()),("$now",Today));
        using var rows=cmd.ExecuteReader();
        var items=new List<Snippet>();
        byte[] Encode(bool truncated) => Wire.Encode(new Packet([..items],truncated));
        if (EmptyPacketBytes>budget) throw new ArgumentOutOfRangeException(nameof(budget));
        while (rows.Read())
        {
            if (items.Count==32) return Encode(true);
            items.Add(new(rows.GetGuid(0),rows.GetInt64(1),(NoteKind)rows.GetInt32(2),rows.GetString(3),rows.GetGuid(4),
                rows.GetGuid(5),rows.GetInt64(6),rows.GetGuid(7),rows.GetGuid(8),
                rows.IsDBNull(9)?null:new(rows.GetGuid(9),rows.GetString(10)),
                SourceProvenance:rows.IsDBNull(11)?null:rows.GetString(11)));
            if (Encode(false).Length>budget) { items.RemoveAt(items.Count-1); return Encode(true); }
        }
        return Encode(false);
    }

    public string[] Export(Guid handle)
    {
        var s=Resolve(handle);
        if (s.Provider!=null) throw Denied();
        using var cmd=Command("""
            SELECT json_object('id',id,'version',version,'kind',CASE kind WHEN 0 THEN 'note' WHEN 1 THEN 'evidence'
                WHEN 2 THEN 'decision' WHEN 3 THEN 'artifact' END,'text',body,'source',source,'sourceRoom',origin,
                'sourceVersion',revision,'provider',provider,'classification',clearance,'audience',json(audience),'projectWide',shared,
                'validUntilUtcDay',valid,'retainUntilUtcDay',retain,'artifactId',artifactId,'artifactHash',artifactHash,'project',project,
                'sourceAuthor',sourceAuthor,'sourceProvenance',sourceProvenance,'promotedBy',promotedBy,
                'stale',valid<=$now OR revision<>(SELECT h.revision FROM heads h WHERE h.id=notes.source))
            FROM notes WHERE project=$p AND retain>$now AND clearance<=$level ORDER BY id
            """,("$p",s.Project.ToString()),("$now",Today),("$level",(int)s.Clearance));
        using var rows=cmd.ExecuteReader(); var result=new List<string>();
        while (rows.Read()) result.Add(rows.GetString(0));
        return result.ToArray();
    }

    public void Delete(Guid handle,Guid id,long expectedVersion)
    {
        var s=Resolve(handle);
        if (s.Provider!=null) throw Denied();
        using var tx=db.BeginTransaction();
        using var cmd=Command("DELETE FROM notes WHERE id=$id AND project=$p AND version=$v AND clearance<=$level",
            ("$id",id.ToString()),("$p",s.Project.ToString()),("$v",expectedVersion),("$level",(int)s.Clearance));
        cmd.Transaction=tx;
        if (cmd.ExecuteNonQuery()!=1 && (!noteControlsBound || !RetireAbsentNote(tx,id,expectedVersion,s)))
            throw new InvalidOperationException("Stale memory revision");
        using var tombstone=Command("INSERT INTO retired VALUES ($id)",("$id",id.ToString())); tombstone.Transaction=tx;
        tombstone.ExecuteNonQuery(); CommitNotes(tx);
        foreach (var key in approvals.Where(g=>g.Value.Note==id).Select(g=>g.Key).ToArray()) approvals.Remove(key);
    }
    public void Expire() => Expire(utcDay());
    internal void Expire(DateOnly day, long? verifiedGeneration = null, bool claimGenesis = false)
    {
        using var tx=db.BeginTransaction();
        int today=day.DayNumber;
        using var cmd=Command("INSERT INTO retired SELECT id FROM notes WHERE retain<=$now; DELETE FROM notes WHERE retain<=$now",("$now",today));
        cmd.Transaction=tx;
        cmd.ExecuteNonQuery();
        if (noteControlsBound)
        {
            ExpireAbsentNotes(tx,today);
            RecordSweptDay(tx,today,verifiedGeneration ?? throw new InvalidOperationException("Host checkpoint required"),claimGenesis);
        }
        CommitNotes(tx,allowUnchanged:true);
        foreach (var key in approvals.Where(g=>g.Value.Expiry<=today).Select(g=>g.Key).ToArray()) approvals.Remove(key);
    }
    public void Dispose() => db.Dispose();
}
