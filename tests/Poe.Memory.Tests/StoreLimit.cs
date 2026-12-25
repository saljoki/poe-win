using Microsoft.Data.Sqlite;
using Poe.Contracts;
using Poe.Memory;
using static MemoryScenarios.DeletedContent;
using static MemoryScenarios.MemoryFixture;

namespace MemoryScenarios;

// #116: the text of all notes together stays within ProjectMemory.MaxStoredTextBytes. The checks use that limit itself.
// One large note, written to the file as a build without a limit could leave it, takes up all but the last few bytes.
internal static class StoreLimit
{
    static readonly Guid Large=Id("large note");
    static int sources;

    // Leaves this many bytes below the limit, or goes over it by as many when the number is negative.
    static void Fill(MemoryFixture memory,long spare,int retain=20,string project="alpha",string room="room-1")
    {
        Raw(memory.PathToDb,run=>
        {
            long bytes=ProjectMemory.MaxStoredTextBytes-(long)run("SELECT coalesce(sum(length(CAST(body AS BLOB))),0) FROM notes")!-spare;
            run($"""
                INSERT INTO notes(id,project,version,kind,body,source,origin,revision,clearance,provider,shared,valid,retain,sourceAuthor,promotedBy,promotion)
                VALUES('{Large}','{Id(project)}',1,0,substr(hex(zeroblob({bytes/2+1})),1,{bytes}),'{Id("large source")}','{Id(room)}',1,1,'{Id("mock-a")}',0,2,{retain},'{Id("alice")}','{Id("owner")}',0)
                """);
        });
    }

    static long Stored(MemoryFixture memory)
    {
        long total=0;
        Raw(memory.PathToDb,run=>total=(long)run("SELECT coalesce(sum(length(CAST(body AS BLOB))),0) FROM notes")!);
        return total;
    }

    static (Candidate Note,Guid Receipt) Approve(MemoryFixture memory,Guid owner,string text,Guid? note=null,long expected=0,int retain=20)
    {
        string id="limit source "+sources++;
        memory.Observe(new Source(id,"alpha","room-1",1,text,SourceChannel.Visible,1,AllowProjectSharing:true));
        var candidate=new Candidate(note??Guid.NewGuid(),NoteKind.Note,Id(id),1,expected,text,Id("mock-a"),false,DateOnly.FromDayNumber(Math.Min(retain,10)),DateOnly.FromDayNumber(retain));
        return (candidate,memory.Service.Approve(owner,candidate));
    }

    // Null when the note is stored.
    static Exception? Try(MemoryFixture memory,Guid owner,(Candidate Note,Guid Receipt) approved)
    {
        try { memory.Service.Promote(owner,approved.Receipt,approved.Note); return null; } catch (Exception e) { return e; }
    }

    static bool Full(Exception? refusal) => refusal is MemoryFullException { Message:"Project memory is full. Delete notes to make room." };

    internal static void Run(Action<bool,string> check)
    {
        check(ProjectMemory.MaxStoredTextBytes==67_108_864,"store limit: 64 MB of note text");
        AtTheLimit(check);
        OverTheLimit(check);
        Overdue(check);
        OneWriter(check);
    }

    static void AtTheLimit(Action<bool,string> check)
    {
        using var memory=new MemoryFixture();
        var owner=memory.Register(new("alpha","room-1","owner","",2,true));
        Exception? Put(string text,Guid? note=null,long expected=0) => Try(memory,owner,Approve(memory,owner,text,note,expected));

        Fill(memory,100);
        const string word="quincerefusedword";
        var refused=Approve(memory,owner,word+new string('r',101-word.Length)); var wide=Approve(memory,owner,new string('ا',51));
        var before=Bytes(memory.PathToDb);
        check(Full(Try(memory,owner,refused)),"store limit: a note one byte too long for the space left is refused with its own message");
        check(Full(Try(memory,owner,wide)),"store limit: the length of a note counts in bytes, not characters");
        check(before.AsSpan().SequenceEqual(Bytes(memory.PathToDb)) && Residue(memory.PathToDb,word)==0 && Directory.GetFiles(Path.GetDirectoryName(memory.PathToDb)!).Length==1,
            "store limit: a refused note changes no byte of the content file and leaves no file beside it");

        var exact=Approve(memory,owner,new string('ا',50));
        check(Try(memory,owner,exact) is null && Stored(memory)==ProjectMemory.MaxStoredTextBytes,"store limit: a note that fills the last byte is stored");
        check(Full(Put("x")),"store limit: a full store refuses one more byte, and counts the bytes of the notes it holds");

        var id=exact.Note.Note;
        check(Put(new string('a',100),id,1) is null,"store limit: a full store accepts a replacement of the same length in bytes");
        check(Full(Put(new string('b',101),id,2)),"store limit: a full store refuses a longer replacement");
        check(Put("short cedar",id,2) is null && Stored(memory)==ProjectMemory.MaxStoredTextBytes-89,"store limit: a full store accepts a shorter replacement, and the refused one left the note as it was");
        check(Put("longer cedar",id,3) is null,"store limit: a longer replacement that fits is stored");

        // Deleting notes would not help these.
        check(Put(new string('c',200),id,3) is InvalidOperationException { Message:"Stale memory revision" },"store limit: a stale replacement stays stale in a store without room for it");
        memory.Service.Delete(owner,id,4);
        check(Full(Try(memory,owner,refused)),"store limit: 101 bytes still do not fit in the 100 that a deletion left");
        check(Put(new string('d',200),id) is InvalidOperationException { Message:"Stale memory revision" },"store limit: a retired ID stays refused as stale in a store without room for it");

        memory.Service.Delete(owner,Large,1);
        check(Try(memory,owner,refused) is null && Stored(memory)==101,"store limit: a deletion makes room, and the approval of the refused note still counts");
        check(Try(memory,owner,refused) is UnauthorizedAccessException,"store limit: that approval is used once");
    }

    static void OverTheLimit(Action<bool,string> check)
    {
        using var memory=new MemoryFixture();
        var owner=memory.Register(new("alpha","room-1","owner","",2,true));
        var kept=Approve(memory,owner,"cedar survey evidence"); var due=Approve(memory,owner,"birch",retain:3);
        check(Try(memory,owner,kept) is null && Try(memory,owner,due) is null,"store limit: two short notes are stored");
        // The limit is for the whole store, so the large note belongs to another project.
        memory.Close(); Fill(memory,-1000,project:"beta",room:"room-2"); memory.Reopen();
        owner=memory.Register(new("alpha","room-1","owner","",2,true));
        var otherOwner=memory.Register(new("beta","room-2","owner","",2,true));
        var agent=memory.Register(new("alpha","room-1","alice","mock-a",1));
        memory.Observe(new Source("limit source "+(sources-2),"alpha","room-1",1,kept.Note.Excerpt,SourceChannel.Visible,1,AllowProjectSharing:true));
        Exception? Put(string text,Guid? note=null,long expected=0) => Try(memory,owner,Approve(memory,owner,text,note,expected));

        check(Stored(memory)==ProjectMemory.MaxStoredTextBytes+1000 && Wire.Decode<Packet>(memory.Service.Context(agent,"cedar",65536)).Items.Single().Text==kept.Note.Excerpt,
            "store limit: a store over the limit opens with every note and can be read");
        check(Full(Put("x")),"store limit: a store over the limit refuses a new note, also when the text belongs to another project");
        check(Full(Put(kept.Note.Excerpt+"!",kept.Note.Note,1)),"store limit: a store over the limit refuses a longer replacement");
        check(Put(kept.Note.Excerpt.ToUpperInvariant(),kept.Note.Note,1) is null && Put("cedar",kept.Note.Note,2) is null && Stored(memory)>ProjectMemory.MaxStoredTextBytes,
            "store limit: a store over the limit accepts replacements that are no longer than the note, also when it stays over");
        memory.Today=3; memory.Service.Expire();
        check(Stored(memory)==ProjectMemory.MaxStoredTextBytes+1000-5-(kept.Note.Excerpt.Length-5),"store limit: a store over the limit removes a note on its retention day");
        memory.Service.Delete(owner,kept.Note.Note,3); memory.Service.Delete(otherOwner,Large,1);
        check(Stored(memory)==0 && Put("x") is null,"store limit: a store over the limit accepts deletions, and then a new note");
    }

    static void Overdue(Action<bool,string> check)
    {
        using var memory=new MemoryFixture();
        var owner=memory.Register(new("alpha","room-1","owner","",2,true));
        Fill(memory,0,retain:3); memory.Today=3;
        var note=Approve(memory,owner,"cedar survey evidence");
        check(memory.Service.Export(owner).Length==0 && Full(Try(memory,owner,note)),"store limit: a note past its retention day is hidden, and counts while its text is in the file");
        memory.Service.Expire();
        check(Try(memory,owner,note) is null,"store limit: the sweep makes room");
    }

    // Another writer cannot add a note between the sum and the commit.
    static void OneWriter(Action<bool,string> check)
    {
        using var memory=new MemoryFixture();
        var owner=memory.Register(new("alpha","room-1","owner","",2,true));
        var note=Approve(memory,owner,"cedar survey evidence");
        using var other=new SqliteConnection(new SqliteConnectionStringBuilder { DataSource=memory.PathToDb,Pooling=false }.ToString());
        other.Open();
        int sums=0,refused=0;
        SQLitePCL.raw.sqlite3_trace(Inside(memory).Handle,(_,sql)=>
        {
            if (!sql.Contains("sum(length(",StringComparison.Ordinal)) return;
            sums++;
            if (SQLitePCL.raw.sqlite3_exec(other.Handle,"BEGIN IMMEDIATE")==SQLitePCL.raw.SQLITE_BUSY) refused++;
        },null);
        check(Try(memory,owner,note) is null && sums==1 && refused==1,"store limit: the text is counted under the write lock, so two writers cannot pass together");
    }
}
