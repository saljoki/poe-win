using System.Text;
using Microsoft.Data.Sqlite;
using Poe.Contracts;
using Poe.Memory;
using static MemoryScenarios.MemoryFixture;

namespace MemoryScenarios;

// #116: a deleted, replaced or expired note must not stay readable in the closed database file, neither as a row in a freed
// page nor as a term in the search index. Each case reads the file's raw bytes, and first shows that the same search finds
// the note while it is live.
internal static class DeletedContent
{
    // Words that share no prefix, so the index stores each one whole: the first is searched for in the rows, both in the index.
    const string Kept="kestrelkeptword", Gone="zanzibargoneword", Filler="mulberryfillerword";
    static readonly Session Owner=new("alpha","room-1","owner","",2,true);

    static string Connection(string path) => new SqliteConnectionStringBuilder { DataSource=path,Pooling=false }.ToString();

    static void Raw(string path,Action<Func<string,object?>> work)
    {
        using var db=new SqliteConnection(Connection(path)); db.Open();
        using var cmd=db.CreateCommand();
        work(sql=>{ cmd.CommandText=sql; return cmd.ExecuteScalar(); });
    }

    // Every place the word is found in the file's raw bytes. The index drops a prefix shared with the term before it, so the
    // word is searched for without its first letters.
    internal static int Residue(string path,string word)
    {
        ReadOnlySpan<byte> file=File.ReadAllBytes(path), wanted=Encoding.UTF8.GetBytes(word[3..]);
        int found=0;
        for (int at; (at=file.IndexOf(wanted))>=0; file=file[(at+wanted.Length)..]) found++;
        return found;
    }

    static Candidate Publish(MemoryFixture memory,Guid owner,string id,string text,Guid? note=null,long expected=0,int retain=20)
    {
        var source=new Source(id,"alpha","room-1",1,text,SourceChannel.Visible,1,AllowProjectSharing:true);
        memory.Observe(source);
        var candidate=new Candidate(note??Guid.NewGuid(),NoteKind.Note,Id(id),1,expected,text,Id("mock-a"),false,
            DateOnly.FromDayNumber(2),DateOnly.FromDayNumber(retain));
        memory.Service.Promote(owner,memory.Service.Approve(owner,candidate),candidate);
        return candidate;
    }

    // Enough notes around the one removed that its row and its terms share pages with live ones.
    static void Fill(MemoryFixture memory,Guid owner,string prefix,int count)
    {
        for (int i=0;i<count;i++) Publish(memory,owner,prefix+i,$"{Filler} {prefix}{i} "+new string('m',300));
    }

    internal static void Run(Action<bool,string> check)
    {
        foreach (var how in new[]{"deleted","replaced","expired"})
        {
            using var memory=new MemoryFixture();
            var owner=memory.Register(Owner);
            Publish(memory,owner,"kept",Kept+" stays");
            Fill(memory,owner,"before",12);
            var gone=Publish(memory,owner,"gone",Gone+" goes",retain:3);
            Fill(memory,owner,"after",12);
            memory.Close();
            check(Residue(memory.PathToDb,Gone)>=2,$"deleted content: the live note is in the file's rows and its index before it is {how}");
            memory.Reopen(); owner=memory.Register(Owner);
            if (how=="deleted") memory.Service.Delete(owner,gone.Note,1);
            if (how=="replaced") Publish(memory,owner,"next","quincereplacement text",gone.Note,1);
            if (how=="expired") { memory.Today=3; memory.Service.Expire(); }
            memory.Close();
            check(Residue(memory.PathToDb,Gone)==0 && Residue(memory.PathToDb,Kept)>=2,
                $"deleted content: nothing of the {how} note stays in the closed file, and a live note stays");
        }
        Existing(check);
    }

    // A store written before this rule: its index keeps the terms of deleted notes and its freed pages keep their rows.
    static void Existing(Action<bool,string> check)
    {
        using var memory=new MemoryFixture();
        var owner=memory.Register(Owner);
        Publish(memory,owner,"kept",Kept+" stays");
        var gone=Publish(memory,owner,"gone",Gone+" goes "+string.Join(' ',Enumerable.Repeat(Gone,200)));
        Fill(memory,owner,"note",12);
        memory.Close();
        Raw(memory.PathToDb,run=>
        {
            run("PRAGMA secure_delete=OFF");
            run("DELETE FROM words_config WHERE k='secure-delete'");
        });
        Raw(memory.PathToDb,run=>
        {
            run("PRAGMA secure_delete=OFF");
            run($"DELETE FROM notes WHERE id='{gone.Note}'");
            run($"INSERT INTO retired VALUES('{gone.Note}')");
        });
        check(Residue(memory.PathToDb,Gone)>0,"deleted content: a store written without the rule keeps a deleted note's bytes");
        memory.Reopen(); owner=memory.Register(Owner);
        check(memory.Service.Export(owner).Length==13 && memory.IndexedMatches(Kept)==1 && memory.IndexedMatches(Filler)==12 && memory.IndexedMatches(Gone)==0,
            "deleted content: opening that store keeps every live note and its search terms");
        memory.Close();
        check(Residue(memory.PathToDb,Gone)==0 && Residue(memory.PathToDb,Kept)>=2,"deleted content: opening that store once clears what was left behind");
        byte[] cleared=File.ReadAllBytes(memory.PathToDb);
        memory.Reopen(); memory.Close();
        check(cleared.AsSpan().SequenceEqual(File.ReadAllBytes(memory.PathToDb)),"deleted content: a cleared store is not rewritten on the next open");
        memory.Reopen();
    }
}
