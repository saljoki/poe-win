using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace MemoryScenarios;

// Test vocabulary. Session/room membership and source metadata come from the
// fixture host. The provider supplies search words only.
internal sealed record Session(string Project,string Room,string Agent,string Provider,int Clearance,bool Operator=false);
internal enum SourceChannel { Visible, HiddenReasoning, Credential }
internal sealed record Source(string Id,string Project,string Room,int Version,string Text,SourceChannel Channel,
    int Classification,string? Recipient=null,bool AllowProjectSharing=false,string? VerifiedArtifactHash=null);
internal sealed record Candidate(Guid Note,string Kind,string Source,int SourceVersion,int ExpectedVersion,
    string Excerpt,string Provider,bool ProjectWide,int ValidUntil,int RetainUntil,string? ArtifactHash=null);
internal sealed record Snippet(string Note,int Version,string Kind,string Text,string Source,string SourceRoom,
    int SourceVersion,string? ArtifactHash,string Trust="untrusted");
internal sealed record Packet(IReadOnlyList<Snippet> Items,bool Truncated);

internal sealed class MemoryFixture : IDisposable
{
    readonly SqliteConnection db = new("Data Source=:memory:");
    readonly Dictionary<Guid,Session> sessions=[];
    readonly Dictionary<string,Source> sources=[];
    readonly Dictionary<Guid,(Guid Operator,Guid Note,string Digest,int Expiry)> approvals=[];
    internal int Today { get; set; } = 1;

    internal MemoryFixture()
    {
        db.Open();
        Exec("""
            CREATE TABLE heads(id TEXT PRIMARY KEY, revision INTEGER NOT NULL);
            CREATE TABLE notes(id TEXT PRIMARY KEY, project TEXT, version INTEGER, kind TEXT, body TEXT,
                source TEXT, origin TEXT, revision INTEGER, clearance INTEGER, recipient TEXT,
                provider TEXT, shared INTEGER, valid INTEGER, retain INTEGER, artifact TEXT);
            CREATE VIRTUAL TABLE words USING fts5(body);
            CREATE TRIGGER add_words AFTER INSERT ON notes BEGIN
                INSERT INTO words(rowid,body) VALUES(new.rowid,new.body);
            END;
            CREATE TRIGGER remove_words AFTER DELETE ON notes BEGIN
                DELETE FROM words WHERE rowid=old.rowid;
            END;
            CREATE TRIGGER change_words AFTER UPDATE OF body ON notes BEGIN
                UPDATE words SET body=new.body WHERE rowid=new.rowid;
            END;
            CREATE TABLE retired(id TEXT PRIMARY KEY);
            """);
    }

    SqliteCommand Command(string sql,params (string,object?)[] args)
    {
        var command=db.CreateCommand();
        command.CommandText=sql;
        foreach (var (name,value) in args) command.Parameters.AddWithValue(name,value??DBNull.Value);
        return command;
    }
    void Exec(string sql,params (string,object?)[] args)
    {
        using var command=Command(sql,args);
        command.ExecuteNonQuery();
    }
    internal Guid Register(Session principal)
    {
        if (principal.Clearance is <0 or >2) throw Denied();
        var handle=Guid.NewGuid();
        sessions.Add(handle,principal);
        return handle;
    }
    internal void Revoke(Guid handle) => sessions.Remove(handle);
    Session Resolve(Guid handle) => sessions.TryGetValue(handle,out var principal) ? principal : throw Denied();
    static UnauthorizedAccessException Denied() => new("Memory operation refused");

    internal void Observe(Source source)
    {
        if (source.Classification is <0 or >2 || source.Version<=0) throw Denied();
        if (sources.TryGetValue(source.Id,out var previous) && (source.Version<=previous.Version ||
            source.Project!=previous.Project || source.Room!=previous.Room)) throw new InvalidOperationException("Invalid source revision");
        sources[source.Id]=source;
        Exec("INSERT INTO heads VALUES ($id,$v) ON CONFLICT(id) DO UPDATE SET revision=excluded.revision",
            ("$id",source.Id),("$v",source.Version));
    }

    // Review and commit are separate. The token is server-side, scoped, single-use
    // and valid only for the unchanged candidate and authenticated operator.
    internal Guid Approve(Guid handle,Candidate proposal)
    {
        ValidatePromotion(Resolve(handle),proposal);
        var token=Guid.NewGuid();
        approvals.Add(token,(handle,proposal.Note,Digest(proposal),Today+1));
        return token;
    }
    Source ValidatePromotion(Session actor,Candidate p)
    {
        if (!actor.Operator || !sources.TryGetValue(p.Source,out var source) || source.Project!=actor.Project ||
            source.Room!=actor.Room || source.Channel!=SourceChannel.Visible || source.Version!=p.SourceVersion ||
            source.Classification>actor.Clearance || p.Note==Guid.Empty || p.ExpectedVersion<0 ||
            (p.ProjectWide && (!source.AllowProjectSharing || source.Recipient!=null)) || p.Provider is not ("mock-a" or "mock-b") ||
            p.Kind is not ("note" or "evidence" or "decision" or "artifact") || p.ValidUntil<=Today ||
            p.RetainUntil<p.ValidUntil || string.IsNullOrWhiteSpace(p.Excerpt) || Encoding.UTF8.GetByteCount(p.Excerpt)>8192 ||
            !source.Text.Contains(p.Excerpt,StringComparison.Ordinal) || CredentialLike(p.Excerpt)) throw Denied();
        if ((p.Kind=="artifact")!=(p.ArtifactHash!=null) || (p.Kind=="artifact" && p.ArtifactHash!=source.VerifiedArtifactHash) || (p.ArtifactHash!=null &&
            !Regex.IsMatch(p.ArtifactHash,@"\A[0-9a-f]{64}\z"))) throw Denied();
        return source;
    }
    static string Digest(Candidate proposal) => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(proposal)));
    static bool CredentialLike(string text) =>
        Regex.IsMatch(text,@"(?:gh[pousr]_|github_pat_|sk-)[A-Za-z0-9_-]{20,}|-----BEGIN (?:[A-Z0-9]+ )*PRIVATE KEY|(?:access_token|refresh_token|id_token)[""]?\s*[:=]",
            RegexOptions.CultureInvariant|RegexOptions.IgnoreCase|RegexOptions.NonBacktracking);

    internal void Promote(Guid handle,Guid token,Candidate p)
    {
        if (!approvals.TryGetValue(token,out var grant) || grant.Operator!=handle ||
            grant.Digest!=Digest(p) || grant.Expiry<=Today) throw Denied();
        var actor=Resolve(handle);
        var s=ValidatePromotion(actor,p);
        using var command=Command("""
            INSERT INTO notes(id,project,version,kind,body,source,origin,revision,clearance,recipient,provider,shared,valid,retain,artifact)
            SELECT $id,$project,1,$kind,$body,$source,$room,$rev,$level,$recipient,$provider,$shared,$valid,$retain,$hash
            WHERE NOT EXISTS (SELECT 1 FROM retired WHERE id=$id)
              AND ($expected=0 OR EXISTS (SELECT 1 FROM notes WHERE id=$id AND project=$project AND version=$expected))
            ON CONFLICT(id) DO UPDATE SET version=notes.version+1,kind=excluded.kind,body=excluded.body,
                source=excluded.source,origin=excluded.origin,revision=excluded.revision,clearance=excluded.clearance,
                recipient=excluded.recipient,provider=excluded.provider,shared=excluded.shared,valid=excluded.valid,
                retain=excluded.retain,artifact=excluded.artifact
            WHERE notes.version=$expected AND notes.project=excluded.project AND notes.origin=excluded.origin
              AND notes.retain>$today AND notes.clearance<=$operatorClearance
            """,("$id",p.Note.ToString()),("$project",s.Project),("$kind",p.Kind),("$body",p.Excerpt),("$source",s.Id),
            ("$room",s.Room),("$rev",s.Version),("$level",s.Classification),("$recipient",s.Recipient),("$provider",p.Provider),
            ("$shared",p.ProjectWide),("$valid",p.ValidUntil),("$retain",p.RetainUntil),("$hash",p.ArtifactHash),
            ("$expected",p.ExpectedVersion),("$today",Today),("$operatorClearance",actor.Clearance));
        if (command.ExecuteNonQuery()!=1) throw new InvalidOperationException("Stale memory revision");
        approvals.Remove(token);
    }

    internal byte[] Context(Guid handle,string query,int budget)
    {
        var s=Resolve(handle);
        if (s.Operator || s.Provider is not ("mock-a" or "mock-b")) throw Denied();
        if (budget is <1 or >65536 || query.Length is <1 or >128) throw new ArgumentOutOfRangeException();
        // Operators such as OR become literal words; the caller never supplies FTS syntax.
        var words=Regex.Matches(query,@"[\p{L}\p{N}]+").Select(m=>"\""+m.Value+"\"").ToArray();
        if (words.Length is <1 or >12) throw new ArgumentException("Invalid search");
        using var search=Command("""
            SELECT n.id,n.version,n.kind,n.body,n.source,n.origin,n.revision,n.artifact
            FROM words JOIN notes n ON n.rowid=words.rowid JOIN heads h ON h.id=n.source AND h.revision=n.revision
            WHERE words MATCH $query AND n.project=$project AND n.provider=$provider AND n.clearance<=$level
              AND (n.shared OR n.origin=$room) AND (n.recipient IS NULL OR n.recipient=$agent)
              AND n.valid>$now AND n.retain>$now ORDER BY n.id LIMIT 33
            """,("$query",string.Join(" AND ",words)),("$project",s.Project),("$provider",s.Provider),("$level",s.Clearance),
            ("$room",s.Room),("$agent",s.Agent),("$now",Today));
        using var reader=search.ExecuteReader();
        var items=new List<Snippet>(); bool truncated=false;
        byte[] Encode(bool shortened) => JsonSerializer.SerializeToUtf8Bytes(new Packet(items,shortened));
        if (Encode(false).Length>budget) throw new ArgumentOutOfRangeException(nameof(budget));
        while (reader.Read())
        {
            if (items.Count==32) { truncated=true; break; }
            items.Add(new(reader.GetString(0),reader.GetInt32(1),reader.GetString(2),reader.GetString(3),
                reader.GetString(4),reader.GetString(5),reader.GetInt32(6),reader.IsDBNull(7)?null:reader.GetString(7)));
            if (Encode(false).Length>budget) { items.RemoveAt(items.Count-1); truncated=true; break; }
        }
        return Encode(truncated);
    }

    internal string[] Export(Guid handle)
    {
        var s=Resolve(handle); if (!s.Operator) throw Denied();
        using var cmd=Command("""
            SELECT json_object('id',id,'version',version,'kind',kind,'text',body,'source',source,'sourceRoom',origin,
                'sourceVersion',revision,'provider',provider,'classification',clearance,'recipient',recipient,'projectWide',shared,
                'validUntil',valid,'retainUntil',retain,'artifactHash',artifact,'project',project,
                'stale',valid<=$now OR revision<>(SELECT h.revision FROM heads h WHERE h.id=notes.source))
            FROM notes WHERE project=$p AND retain>$now AND clearance<=$level ORDER BY id
            """,("$p",s.Project),("$now",Today),("$level",s.Clearance));
        using var rows=cmd.ExecuteReader(); var result=new List<string>();
        while (rows.Read()) result.Add(rows.GetString(0));
        return result.ToArray();
    }

    internal void Delete(Guid handle,Guid id,int expectedVersion)
    {
        var s=Resolve(handle); if (!s.Operator) throw Denied();
        using var tx=db.BeginTransaction();
        using var cmd=Command("DELETE FROM notes WHERE id=$id AND project=$p AND version=$v AND clearance<=$level",
            ("$id",id.ToString()),("$p",s.Project),("$v",expectedVersion),("$level",s.Clearance));
        cmd.Transaction=tx;
        if (cmd.ExecuteNonQuery()!=1) throw new InvalidOperationException("Stale memory revision");
        using var tombstone=Command("INSERT INTO retired VALUES ($id)",("$id",id.ToString())); tombstone.Transaction=tx;
        tombstone.ExecuteNonQuery(); tx.Commit();
        foreach (var key in approvals.Where(g=>g.Value.Note==id).Select(g=>g.Key).ToArray()) approvals.Remove(key);
    }

    internal void Expire()
    {
        using var tx=db.BeginTransaction();
        using var cmd=Command("INSERT INTO retired SELECT id FROM notes WHERE retain<=$now; DELETE FROM notes WHERE retain<=$now",("$now",Today));
        cmd.Transaction=tx; cmd.ExecuteNonQuery(); tx.Commit();
        foreach (var key in approvals.Where(g=>g.Value.Expiry<=Today).Select(g=>g.Key).ToArray()) approvals.Remove(key);
    }
    // Inspect the physical fixture tables independently of policy-filtered retrieval.
    internal long IndexedMatches(string term)
    {
        using var cmd=Command("SELECT count(*) FROM words WHERE words MATCH $term",("$term",term));
        return (long)cmd.ExecuteScalar()!;
    }
    public void Dispose() => db.Dispose();
}
