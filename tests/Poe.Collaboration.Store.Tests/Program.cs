using System.Diagnostics;
using Microsoft.Data.Sqlite;

if (args is ["--crash-fixture",var path,var stage])
{
    var candidate=new DirectoryInfo(path);
    const string prefix="poe-store-fixture-";
    if (candidate.Parent?.FullName!=Path.TrimEndingDirectorySeparator(Path.GetTempPath()) ||
        !candidate.Name.StartsWith(prefix,StringComparison.Ordinal) ||
        !Guid.TryParseExact(candidate.Name[prefix.Length..],"N",out _) || !File.Exists(Path.Combine(path,"fixture.sqlite")))
        return 2;
    using var writer=new DatabaseFixture(path);
    if (stage=="after-claim")
    {
        if (!writer.Claim("A","interrupted")) return 2;
        Hold();
    }
    else if (stage=="before-commit")
        writer.InTransaction(tx => { writer.Event("A",writer.Version("A",tx),"partial","discard",tx); Hold(); return 0; });
    return 2;
}
if (args.Length!=0) return 2;

void Check(bool value,string name)
{
    if (!value) throw new Exception("FAIL "+name);
    Console.WriteLine("PASS "+name);
}
void Refuses<T>(Action action,Func<T,bool> matches,string name) where T:Exception
{
    try { action(); } catch (T e) when (matches(e)) { Check(true,name); return; }
    throw new Exception("Expected refusal: "+name);
}
var directory=FixtureDirectory.Create();
try
{
    using var db=new DatabaseFixture(directory.FullName);
    db.Initialize(); db.Initialize();
    db.Create("A","running"); db.Create("B");
    Refuses<SqliteException>(()=>db.Create("C","running"),e=>e.SqliteErrorCode==19,"a second active room is rejected atomically");
    Check(db.Number("SELECT count(*) FROM rooms")==2,"failed create left no room");

    using var ready=new CountdownEvent(2);
    using var start=new ManualResetEventSlim(false);
    async Task<long[]> Race()
    {
        Task<long> Writer(string key) => Task.Run(()=>{
            using var connection=new DatabaseFixture(directory.FullName);
            ready.Signal();
            if (!start.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            try { return connection.Post("A","operator",key,1,key); }
            catch (InvalidOperationException e) when (e.Message=="staleVersion") { return -1L; }
        });
        var first=Writer("first"); var second=Writer("second");
        try { if (!ready.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException(); }
        finally { start.Set(); }
        return await Task.WhenAll(first,second);
    }
    long[] outcomes=await Race();
    Check(outcomes.Order().SequenceEqual([-1L,2L]),"independent writers yield one committed version and one stale conflict");
    var winner=db.Page("A",1,1).Single().Body;
    db.Post("A","operator","another",2,"next");
    Check(db.Post("A","operator",winner,1,winner)==2 && db.Version("A")==3,"identical replay returns original receipt after later writes");
    Refuses<InvalidOperationException>(()=>db.Post("A","operator",winner,1,"different"),e=>e.Message=="conflict","key reuse with changed content conflicts");
    Refuses<InvalidOperationException>(()=>db.Post("A","stranger",winner,1,winner),e=>e.Message=="staleVersion","another actor cannot collect the replay receipt");
    Check(db.Page("A",1,1).Select(row=>row.Seq).SequenceEqual([2L]) && db.Page("A",2,1).Single().Body=="next","bounded exclusive cursor preserves ordering");
    Check(db.Page("B",0,100).Length==1 && db.Version("B")==1,"cursor reads are scoped to one room");
    Refuses<ArgumentOutOfRangeException>(()=>db.Page("A",0,101),_=>true,"a page cannot exceed 100 rows");
    Refuses<SqliteException>(()=>db.Execute("UPDATE events SET payload='overwrite' WHERE room='A'"),e=>e.SqliteErrorCode==19,"existing audit rows cannot be amended");
    Refuses<SqliteException>(()=>db.Execute("DELETE FROM events WHERE room='A'"),e=>e.SqliteErrorCode==19,"existing audit rows cannot be removed by normal mutations");

    long before=db.Version("A");
    await KillAtBoundary(directory.FullName,"before-commit");
    Check(db.Version("A")==before && db.Page("A",before,10).Length==0,"process death rolls back partial version and event together");
    await KillAtBoundary(directory.FullName,"after-claim");
    Check(db.Recover()==1 && db.Number("SELECT count(*) FROM rooms WHERE id='A' AND state='paused'")==1 &&
        db.Number("SELECT count(*) FROM claims WHERE room='A' AND disposition='unknown'")==1,"abandoned committed claim becomes Unknown and its room is paused");
    long recovered=db.Version("A");
    Check(db.Recover()==0 && !db.Claim("A","interrupted") && db.Version("A")==recovered,"reopening cannot replay an unknown turn");
    Refuses<InvalidOperationException>(()=>db.Complete("A","interrupted","late"),e=>e.Message=="conflict","late completion cannot overwrite Unknown");
    Check(db.Claim("B","interrupted"),"same turn key in another room has independent identity");
    db.Complete("B","interrupted","answer");
    long complete=db.Version("B"); db.Complete("B","interrupted","answer");
    Check(db.Version("B")==complete && !db.Claim("B","interrupted") &&
        db.Page("B",2,10).Select(r=>r.Body).SequenceEqual(["answer","interrupted"]),"duplicate completion has one answer and one terminal event");
    Refuses<InvalidOperationException>(()=>db.Complete("B","interrupted","changed"),e=>e.Message=="conflict","changed completion cannot replace original result");

    VerifyDecision(db,Check);
    db.Create("cancelled-case");
    db.Claim("cancelled-case","pending");
    db.InTransaction(tx=>{
        db.Event("cancelled-case",db.Version("cancelled-case",tx),"stateChanged","cancelled",tx);
        return db.Execute("UPDATE rooms SET state='cancelled' WHERE id='cancelled-case'",tx);
    });
    using (var recovery=new DatabaseFixture(directory.FullName))
    {
        Check(recovery.Recover()==1 && recovery.Number("SELECT count(*) FROM claims WHERE room='cancelled-case' AND disposition='unknown'")==1 &&
            recovery.Number("SELECT count(*) FROM rooms WHERE id='cancelled-case' AND state='cancelled'")==1,
            "a durable cancellation survives recovery of an abandoned turn");
        Check(!recovery.Claim("cancelled-case","new-turn") && recovery.Version("cancelled-case")==4 && recovery.Recover()==0,
            "recovery preserves the cancellation event and never dispatches another turn");
    }
    Refuses<SqliteException>(()=>db.Execute("UPDATE decisions SET digest='replacement'"),e=>e.SqliteErrorCode==19,"recorded approval is immutable");
    VerifyExportSnapshot(db,directory.FullName,Check);
    var cold=FixtureDirectory.Create();
    try
    {
        using (var setup=new DatabaseFixture(cold.FullName)) { setup.Initialize(); setup.Create("A","running"); }
        await KillAtBoundary(cold.FullName,"after-claim");
        using var restart=new DatabaseFixture(cold.FullName);
        restart.Initialize();
        Check(restart.Recover()==1 && restart.Version("A")==4 && !restart.Claim("A","interrupted") && restart.Recover()==0,
            "cold coordinator restart recovers the only writer's committed WAL claim exactly once");
    }
    finally { cold.Delete(true); }
    try
    {
        db.InTransaction<int>(tx=>{ db.Execute("CREATE TABLE candidate(id INTEGER); PRAGMA user_version=2",tx); throw new InvalidDataException("injected migration failure"); });
    }
    catch (InvalidDataException e) when (e.Message=="injected migration failure") { }
    Check(db.Number("PRAGMA user_version")==1 && db.Number("SELECT count(*) FROM sqlite_master WHERE name='candidate'")==0,"failed migration preserves the prior schema");
    db.Execute("PRAGMA user_version=2");
    Refuses<InvalidDataException>(db.Initialize,e=>e.Message=="Unknown schema","future schema is refused");
    Check(db.Number("PRAGMA user_version")==2 && db.Version("A")==recovered,"refusing a future schema preserves data");
    var weak=FixtureDirectory.Create();
    try
    {
        FixtureDirectory.GrantOtherRead(weak);
        Refuses<UnauthorizedAccessException>(()=>{using var refused=new DatabaseFixture(weak.FullName);},_=>true,
            "a shared directory is refused before opening SQLite");
        Check(!File.Exists(Path.Combine(weak.FullName,"fixture.sqlite")),"no database is created on a permission refusal");
    }
    finally { weak.Delete(true); }
}
finally { directory.Delete(recursive:true); }
return 0;

static void Hold()
{
    Console.WriteLine("boundary");
    Console.Out.Flush();
    Thread.Sleep(Timeout.Infinite);
}

static async Task KillAtBoundary(string directory,string stage)
{
    var start=new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute=false,RedirectStandardOutput=true };
    if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet",StringComparison.OrdinalIgnoreCase))
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory,"Poe.Collaboration.Store.Tests.dll"));
    foreach (var arg in new[]{"--crash-fixture",directory,stage}) start.ArgumentList.Add(arg);
    using var process=Process.Start(start) ?? throw new IOException("Fixture did not start");
    try
    {
        string? signal=await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15));
        if (signal!="boundary") throw new IOException("Fixture did not reach "+stage);
    }
    finally
    {
        if (!process.HasExited) process.Kill(entireProcessTree:true);
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
    }
}

static void VerifyDecision(DatabaseFixture db,Action<bool,string> check)
{
    // Consuming a synthetic approval is the entire fixture effect. No tool executes.
    db.InTransaction(tx=>{
        long version=db.Event("B",db.Version("B",tx),"actionDecided","read-demo",tx);
        return db.Execute("INSERT INTO decisions VALUES ('B','request','fixture-digest',$v)",tx,("$v",version));
    });
    bool Take(string room,string digest) => db.InTransaction(tx=>db.Execute("""
        INSERT INTO consumed SELECT d.room,d.request FROM decisions d JOIN rooms r ON r.id=d.room
        WHERE d.room=$r AND d.request='request' AND d.digest=$d AND r.version=d.approval_seq
        ON CONFLICT(room,request) DO NOTHING
        """,tx,("$r",room),("$d",digest))==1);
    check(!Take("A","fixture-digest") && !Take("B","altered"),"an approval cannot transfer to another room or input");
    check(Take("B","fixture-digest") && !Take("B","fixture-digest"),"the same approval cannot produce two claims");
}

static void VerifyExportSnapshot(DatabaseFixture db,string directory,Action<bool,string> check)
{
    byte[] content="synthetic evidence"u8.ToArray();
    string hash=Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(content));
    long artifact=db.InTransaction(tx=>{
        var seq=db.Event("B",db.Version("B",tx),"artifactAdded",hash,tx);
        db.Execute("INSERT INTO artifacts VALUES ('B',$s,$hash)",tx,("$s",seq),("$hash",hash));
        return seq;
    });
    db.InTransaction(tx=>{
        long at=db.Version("B",tx); // Establish the deferred reader's WAL snapshot.
        using var writer=new DatabaseFixture(directory);
        writer.Post("B","operator","later",at,"after export started");
        check(at==artifact && db.Version("B",tx)==at &&
            db.Number("SELECT count(*) FROM events WHERE room='B' AND seq>$s",tx,("$s",at))==0,
            "a room export can hold a consistent snapshot across a concurrent write");
        check(db.Number("SELECT count(*) FROM artifacts WHERE room='B' AND seq=$s AND sha256=$h",tx,("$s",at),("$h",hash))==1 &&
            db.Number("SELECT count(*) FROM artifacts WHERE room='A' AND sha256=$h",tx,("$h",hash))==0,
            "artifact manifest binds a content hash to its room and event sequence");
        return 0;
    },deferred:true);
    check(db.Version("B")==artifact+1,"ending the snapshot exposes the later commit");
}
