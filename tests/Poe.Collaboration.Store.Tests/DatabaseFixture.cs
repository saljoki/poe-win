using System.Globalization;
using Microsoft.Data.Sqlite;

// Kept private to this executable. Inputs are synthetic; no Rooms API/DTO is copied.
internal sealed class DatabaseFixture : IDisposable
{
    readonly SqliteConnection connection;
    public DatabaseFixture(string directory)
    {
        FixtureDirectory.RequirePrivate(directory);
        connection=new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource=Path.Combine(directory,"fixture.sqlite"), Pooling=false, ForeignKeys=true, DefaultTimeout=5
        }.ToString());
        try
        {
            connection.Open();
            using var settings=Command("PRAGMA synchronous=FULL");
            settings.ExecuteNonQuery();
        }
        catch { connection.Dispose(); throw; }
    }

    public void Initialize()
    {
        // Detect the future version before changing journal mode or schema.
        if (Number("PRAGMA user_version")>1) throw new InvalidDataException("Unknown schema");
        using var wal=Command("PRAGMA journal_mode=WAL");
        if (!Equals(wal.ExecuteScalar(),"wal")) throw new IOException("Fixture requires WAL");
        InTransaction(tx => {
            if (Number("PRAGMA user_version",tx)==0)
            {
                using var source=typeof(DatabaseFixture).Assembly.GetManifestResourceStream("Poe.Collaboration.Store.Tests.fixture.sql")!;
                using var reader=new StreamReader(source);
                Execute(reader.ReadToEnd(),tx);
            }
            return 0;
        });
    }
    public T InTransaction<T>(Func<SqliteTransaction,T> work,bool deferred=false)
    {
        using var tx=connection.BeginTransaction(deferred);
        T value=work(tx);
        tx.Commit();
        return value;
    }
    SqliteCommand Command(string sql,SqliteTransaction? tx=null,params (string Name,object Value)[] args)
    {
        var command=connection.CreateCommand();
        command.Transaction=tx; command.CommandText=sql;
        foreach (var (name,value) in args) command.Parameters.AddWithValue(name,value);
        return command;
    }
    public int Execute(string sql,SqliteTransaction? tx=null,params (string,object)[] args)
    {
        using var command=Command(sql,tx,args);
        return command.ExecuteNonQuery();
    }
    public long Number(string sql,SqliteTransaction? tx=null,params (string,object)[] args)
    {
        using var command=Command(sql,tx,args);
        return Convert.ToInt64(command.ExecuteScalar(),CultureInfo.InvariantCulture);
    }
    public long Version(string room,SqliteTransaction? tx=null) =>
        Number("SELECT version FROM rooms WHERE id=$r",tx,("$r",room));
    public void Create(string room,string state="draft") => InTransaction(tx => {
        Execute("INSERT INTO rooms VALUES ($r,1,$s)",tx,("$r",room),("$s",state));
        return Execute("INSERT INTO events VALUES ($r,1,'roomCreated','')",tx,("$r",room));
    });
    public long Event(string room,long version,string kind,string payload,SqliteTransaction tx)
    {
        int changed=Execute("UPDATE rooms SET version=version+1 WHERE id=$r AND version=$v",tx,("$r",room),("$v",version));
        if (changed!=1) throw new InvalidOperationException("staleVersion");
        Execute("INSERT INTO events VALUES ($r,$s,$kind,$body)",tx,("$r",room),("$s",version+1),("$kind",kind),("$body",payload));
        return version+1;
    }
    public long Post(string room,string actor,string key,long expected,string message) => InTransaction(tx => {
        string digest=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new {method="post",expected,message})));
        using (var receipt=Command("SELECT digest,version FROM receipts WHERE room=$r AND actor=$a AND key=$k",tx,("$r",room),("$a",actor),("$k",key)))
        using (var rows=receipt.ExecuteReader())
        {
            if (rows.Read())
            {
                if (rows.GetString(0)!=digest) throw new InvalidOperationException("conflict");
                return rows.GetInt64(1);
            }
        }
        long version=Event(room,expected,"messagePosted",message,tx);
        Execute("INSERT INTO receipts VALUES ($r,$a,$k,$d,$v)",tx,("$r",room),("$a",actor),("$k",key),("$d",digest),("$v",version));
        return version;
    });
    public bool Claim(string room,string turn) => InTransaction(tx => {
        if (Execute("INSERT INTO claims SELECT id,$t,'acquired',NULL FROM rooms WHERE id=$r AND state!='cancelled' ON CONFLICT(room,turn) DO NOTHING",tx,("$r",room),("$t",turn))==0) return false;
        Event(room,Version(room,tx),"turnClaimed",turn,tx); return true;
    });
    public void Complete(string room,string turn,string answer) => InTransaction(tx => {
        using var claim=Command("SELECT disposition,outcome FROM claims WHERE room=$r AND turn=$t",tx,("$r",room),("$t",turn));
        using (var rows=claim.ExecuteReader())
        {
            if (!rows.Read()) throw new InvalidOperationException("missingClaim");
            switch (rows.GetString(0))
            {
                case "completed" when rows.GetString(1)==answer: return 0;
                case "acquired": break;
                default: throw new InvalidOperationException("conflict");
            }
        }
        Execute("UPDATE claims SET disposition='completed',outcome=$a WHERE room=$r AND turn=$t",tx,("$r",room),("$t",turn),("$a",answer));
        long version=Event(room,Version(room,tx),"messagePosted",answer,tx);
        Event(room,version,"turnCompleted",turn,tx);
        return 1;
    });
    public int Recover() => InTransaction(tx => {
        var pending=new List<(string Room,string Turn)>();
        using (var command=Command("SELECT room,turn FROM claims WHERE disposition='acquired' ORDER BY room,turn",tx))
        using (var rows=command.ExecuteReader())
            while (rows.Read()) pending.Add((rows.GetString(0),rows.GetString(1)));
        foreach (var group in pending.GroupBy(p=>p.Room))
        {
            long version=Version(group.Key,tx);
            foreach (var item in group)
            {
                Execute("UPDATE claims SET disposition='unknown' WHERE room=$r AND turn=$t",tx,("$r",item.Room),("$t",item.Turn));
                version=Event(item.Room,version,"turnUnknown",item.Turn,tx);
            }
            // A committed operator cancellation remains terminal across a restart.
            if (Execute("UPDATE rooms SET state='paused' WHERE id=$r AND state IN ('draft','running')",tx,("$r",group.Key))==1)
                Event(group.Key,version,"stateChanged","paused",tx);
        }
        return pending.Count;
    });
    public (long Seq,string Body)[] Page(string room,long after,int limit)
    {
        if (after<0 || limit is <1 or >100) throw new ArgumentOutOfRangeException();
        using var query=Command("SELECT seq,payload FROM events WHERE room=$r AND seq>$s ORDER BY seq LIMIT $n",null,("$r",room),("$s",after),("$n",limit));
        using var rows=query.ExecuteReader();
        var result=new List<(long,string)>();
        while (rows.Read()) result.Add((rows.GetInt64(0),rows.GetString(1)));
        return result.ToArray();
    }
    public void Dispose() => connection.Dispose();
}
