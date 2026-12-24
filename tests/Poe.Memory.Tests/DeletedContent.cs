using System.Buffers.Binary;
using System.Reflection;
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

    // Also reads a file that SQLite holds open.
    static byte[] Bytes(string path)
    {
        using var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
        var bytes=new byte[file.Length]; file.ReadExactly(bytes);
        return bytes;
    }

    // Every place the word is found in the file's raw bytes. The index drops a prefix shared with the term before it, so the
    // word is searched for without its first letters.
    internal static int Residue(string path,string word)
    {
        ReadOnlySpan<byte> file=Bytes(path), wanted=Encoding.UTF8.GetBytes(word[3..]);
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
        Histories(check);
        EarlierBuild(check);
        Interrupted(check);
        Refused(check);
        Reader(check);
        FailedRebuild(check);
        FailedSweep(check);
        Rewrites(check);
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

    // Which of the words are still in the store's file or in any file beside it.
    static string[] Left(string path,IEnumerable<string> forgotten)
    {
        var files=Directory.GetFiles(Path.GetDirectoryName(path)!).Select(f=>Encoding.Latin1.GetString(Bytes(f))).ToArray();
        return forgotten.Where(word=>files.Any(f=>f.Contains(word,StringComparison.Ordinal))).ToArray();
    }

    // A history creates or replaces a note with put, and returns the words that were replaced or deleted.
    delegate string[] History(Action<int,string> put,Action<int> delete);

    static string Repeat(string word,int length) => string.Concat(Enumerable.Repeat(word+" ",length/(word.Length+1)+1))[..length].TrimEnd();

    // SQLite moves rows between the pages of words_content, and leaves an older copy of note 3 in the unused part of one.
    static string[] MovedRows(Action<int,string> put,Action<int> delete)
    {
        var forgotten=new List<string>(); var version=new Dictionary<int,int>();
        string Word(int note) => $"word{note:00}x{version[note]}forget";
        foreach (var (note,length) in new[]{(1,1931),(2,909),(3,1133),(4,2393),(2,391),(1,0),(5,1371),(6,923),(7,1595),
            (8,2127),(9,1175),(8,895),(10,1245),(11,601),(5,27),(3,0)})
        {
            if (version.ContainsKey(note)) forgotten.Add(Word(note));
            version[note]=version.GetValueOrDefault(note)+1;
            if (length==0) delete(note); else put(note,Repeat(Word(note),length));
        }
        return [..forgotten];
    }

    // The words are alike. words_idx marks where each page of the index begins with a whole word, and keeps a deleted one.
    static History AlikeWords(int notes) => (put,delete)=>
    {
        IEnumerable<string> Words(int note) => Enumerable.Range(0,200).Select(i=>$"salary{note+notes*i:00000}");
        for (int note=0;note<notes;note++) put(note,string.Join(' ',Words(note)));
        var deleted=Enumerable.Range(0,notes).Where(note=>note%4!=0).ToArray();
        foreach (int note in deleted) delete(note);
        return [..deleted.SelectMany(Words)];
    };

    // Any mix of new, replaced and deleted notes. after() runs behind each step with the words forgotten so far.
    static History Mixed(int seed,Action<List<string>> after) => (put,delete)=>
    {
        var random=new Random(seed); var live=new List<(int Note,string Word)>(); var forgotten=new List<string>();
        for (int step=0;step<30;step++)
        {
            int what=live.Count==0 ? 0 : random.Next(10), at=random.Next(Math.Max(live.Count,1)); string word=$"w{step:000}forgetme";
            string text=Repeat(word,random.Next(20,2500));
            if (what<6) { live.Add((step,word)); put(step,text); }
            else
            {
                var (note,old)=live[at]; forgotten.Add(old);
                if (what<8) { live[at]=(note,word); put(note,text); } else { live.RemoveAt(at); delete(note); }
            }
            after(forgotten);
        }
        return [..forgotten];
    };

    // Plays a history through the store, with one source per version of a note.
    static string[] Play(MemoryFixture memory,Guid owner,History history)
    {
        var notes=new Dictionary<int,(Guid Id,long Version)>(); int sources=0;
        return history((note,text)=>
            {
                var (id,version)=notes.GetValueOrDefault(note,(Id("note"+note),0L));
                Publish(memory,owner,"history"+sources++,text,id,version);
                notes[note]=(id,version+1);
            },
            note=>{ memory.Service.Delete(owner,notes[note].Id,notes[note].Version); notes.Remove(note); });
    }

    static bool Sound(string path)
    {
        bool sound=false;
        Raw(path,run=>{ run("INSERT INTO words(words) VALUES('integrity-check')"); sound=Equals(run("PRAGMA integrity_check"),"ok"); });
        return sound;
    }

    static void Histories(Action<bool,string> check)
    {
        foreach (var (history,name) in new (History,string)[]{(MovedRows,"moved rows"),(AlikeWords(17),"17 notes of alike words"),(AlikeWords(20),"20 notes of alike words")})
        {
            using var memory=new MemoryFixture();
            var owner=memory.Register(Owner);
            var forgotten=Play(memory,owner,history);
            var left=Left(memory.PathToDb,forgotten);
            check(left.Length==0,$"deleted content: {name} leave nothing in any file of the open store"+(left.Length==0?"":": "+string.Join(' ',left)));
            memory.Close();
            check(Left(memory.PathToDb,forgotten).Length==0 && Sound(memory.PathToDb),$"deleted content: {name} leave nothing after a stop, and the file and its index are sound");
            memory.Reopen();
        }
        int steps=0;
        // Two of these, 676 and 679, need the wipe. Each history has its own store, so they run side by side: one after
        // another they take two minutes on Windows.
        Parallel.For(660,700,seed=>
        {
            using var memory=new MemoryFixture();
            var owner=memory.Register(Owner);
            Play(memory,owner,Mixed(seed,forgotten=>
            {
                var left=Left(memory.PathToDb,forgotten);
                if (left.Length!=0) throw new InvalidOperationException($"deleted content: random history {seed} left {string.Join(' ',left)}");
                Interlocked.Increment(ref steps);
            }));
        });
        check(steps==1200,"deleted content: nothing is left behind any step of 40 random histories");
    }

    // Every row that a wipe must leave as it was, with the attribution, the source heads and the tombstones.
    static string[] Rows(string path)
    {
        using var db=new SqliteConnection(Connection(path)); db.Open();
        using var cmd=db.CreateCommand(); var rows=new List<string>();
        foreach (var table in new[]{"notes","heads","retired"})
        {
            cmd.CommandText=$"SELECT * FROM {table} ORDER BY 1";
            using var reader=cmd.ExecuteReader();
            while (reader.Read()) rows.Add(table+": "+string.Join('|',Enumerable.Range(0,reader.FieldCount).Select(reader.GetValue)));
        }
        return [..rows];
    }

    static bool Owed(string path)
    {
        object? owed=null;
        Raw(path,run=>owed=run("SELECT owed FROM wipe"));
        return Equals(owed,1L);
    }

    // The statements that an earlier build ran, with its settings.
    static string[] PlayEarlier(string path,History history)
    {
        string[] forgotten=[];
        Raw(path,run=>
        {
            run("PRAGMA secure_delete=ON");
            forgotten=history((note,text)=>
                {
                    run($"INSERT OR REPLACE INTO heads VALUES('{Id("source"+note)}','{Id("alpha")}','{Id("room-1")}',1,'fingerprint{note}')");
                    run($"""
                        INSERT INTO notes(id,project,version,kind,body,source,origin,revision,clearance,provider,shared,valid,retain,sourceAuthor,promotedBy,promotion,sourceProvenance)
                        VALUES('{Id("note"+note)}','{Id("alpha")}',1,0,'{text}','{Id("source"+note)}','{Id("room-1")}',1,1,'{Id("mock-a")}',0,10,20,'{Id("alice")}','{Id("owner")}',{note},'provider')
                        ON CONFLICT(id) DO UPDATE SET version=notes.version+1,body=excluded.body
                        """);
                },
                note=>run($"DELETE FROM notes WHERE id='{Id("note"+note)}'; INSERT INTO retired VALUES('{Id("note"+note)}')"));
        });
        return forgotten;
    }

    // An earlier build knows nothing of the wipe. It wrote the store before this one did, or opens it again afterwards.
    static void EarlierBuild(Action<bool,string> check)
    {
        foreach (bool before in new[]{true,false})
            foreach (var (history,name) in new (History,string)[]{(MovedRows,"moved rows"),(AlikeWords(17),"alike words")})
            {
                string when=before ? "before this one" : "after this one";
                using var memory=new MemoryFixture();
                memory.Close();
                if (before) Raw(memory.PathToDb,run=>run("DROP TRIGGER owe_removed; DROP TRIGGER owe_replaced; DROP TABLE wipe"));
                var forgotten=PlayEarlier(memory.PathToDb,history);
                check(Left(memory.PathToDb,forgotten).Length>0,$"deleted content: an earlier build {when} leaves words behind ({name})");
                var rows=Rows(memory.PathToDb);
                check(before || Owed(memory.PathToDb),$"deleted content: the file itself records what an earlier build {when} removed ({name})");
                memory.Reopen();
                check(memory.Service.ForgottenTextErased && Left(memory.PathToDb,forgotten).Length==0,
                    $"deleted content: the next open wipes what an earlier build {when} left ({name})");
                memory.Close();
                check(rows.SequenceEqual(Rows(memory.PathToDb)) && Sound(memory.PathToDb),
                    $"deleted content: that wipe keeps every live note, its attribution, the source heads and the tombstones ({name})");
                memory.Reopen();
            }
    }

    static SqliteConnection Inside(MemoryFixture memory) =>
        (SqliteConnection)typeof(ProjectMemory).GetField("db",BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(memory.Service)!;

    static string Copy(string path)
    {
        string copy=Directory.CreateTempSubdirectory("poe-memory-stopped-").FullName;
        foreach (var file in Directory.GetFiles(Path.GetDirectoryName(path)!)) File.WriteAllBytes(Path.Combine(copy,Path.GetFileName(file)),Bytes(file));
        return Path.Combine(copy,Path.GetFileName(path));
    }

    // The files as a process leaves them that stops after the change is made: before the wipe, inside it, or before it is noted.
    static void Interrupted(Action<bool,string> check)
    {
        string[] stops=["'rebuild'","VACUUM main","UPDATE main.wipe"];
        using var memory=new MemoryFixture();
        var owner=memory.Register(Owner); var copies=new Dictionary<string,string>();
        try
        {
            string[] words=[];
            AlikeWords(17)((note,text)=>{ if (note==6) words=(text+=" "+Gone).Split(' '); Publish(memory,owner,"note"+note,text,Id("note"+note)); },_=>{});
            SQLitePCL.raw.sqlite3_trace(Inside(memory).Handle,(_,sql)=>
            {
                foreach (var stop in stops) if (sql.Contains(stop,StringComparison.Ordinal)) copies.TryAdd(stop,Copy(memory.PathToDb));
            },null);
            memory.Service.Delete(owner,Id("note6"),1);
            check(copies.Count==3 && Left(copies[stops[0]],words).Length>0,"deleted content: a stop between a deletion and its wipe leaves words of the note in the file");
            check(Residue(copies[stops[0]],Gone)==0,"deleted content: a word that marks no page is overwritten at once, in the rows and in the index");
            foreach (var stop in stops)
            {
                check(Owed(copies[stop]),$"deleted content: a stop before {stop} leaves the wipe owed");
                using (var next=new ProjectMemory(copies[stop],()=>DateOnly.FromDayNumber(1)))
                    check(next.ForgottenTextErased && Left(copies[stop],words).Length==0,$"deleted content: the next start pays it after a stop before {stop}");
                check(Sound(copies[stop]) && Rows(copies[stop]).SequenceEqual(Rows(memory.PathToDb)),$"deleted content: nothing else is lost after a stop before {stop}");
            }
        }
        finally { foreach (var copy in copies.Values) Directory.Delete(Path.GetDirectoryName(copy)!,true); }
    }

    // SQLite cannot rewrite the file, here because of an index that it cannot sort. The note is gone all the same.
    static void Refused(Action<bool,string> check)
    {
        foreach (var finish in new[]{"deletion","replacement","new note","sweep","open"})
        {
            using var memory=new MemoryFixture();
            var owner=memory.Register(Owner);
            var first=Publish(memory,owner,"first",Gone+" goes"); var second=Publish(memory,owner,"second",Kept+" stays");
            using (var db=new SqliteConnection(Connection(memory.PathToDb)))
            {
                db.Open(); db.CreateCollation("ELSEWHERE",string.CompareOrdinal);
                using var block=db.CreateCommand();
                block.CommandText="CREATE TABLE blocker(text TEXT); CREATE INDEX blocker_text ON blocker(text COLLATE ELSEWHERE)";
                block.ExecuteNonQuery();
                check(memory.Service.ForgottenTextErased,"deleted content: nothing is owed before a note is deleted");
                memory.Service.Delete(owner,first.Note,1);
                check(!memory.Service.ForgottenTextErased && memory.Service.Export(owner).Length==1,"deleted content: a refused wipe leaves the note deleted and says that its text may still be there");
                memory.Service.Expire();
                check(!memory.Service.ForgottenTextErased,"deleted content: a sweep that is refused too still says so");
                memory.Close(); memory.Reopen(); owner=memory.Register(Owner);
                check(!memory.Service.ForgottenTextErased && memory.Service.Export(owner).Length==1,"deleted content: a store that cannot be wiped still opens, and says so");
                block.CommandText="DROP TABLE blocker"; block.ExecuteNonQuery();
            }
            if (finish=="deletion") memory.Service.Delete(owner,second.Note,1);
            if (finish=="replacement") Publish(memory,owner,"next","quincereplacement text",second.Note,1);
            if (finish=="new note") Publish(memory,owner,"next","quincereplacement text");
            if (finish=="sweep") memory.Service.Expire();
            if (finish=="open") { memory.Close(); memory.Reopen(); }
            check(memory.Service.ForgottenTextErased && Residue(memory.PathToDb,Gone)==0,$"deleted content: the next {finish} pays the wipe that is owed");
        }
    }

    // Another connection starts to read the file once the note is deleted: before the wipe, or between two of its steps.
    static void Reader(Action<bool,string> check)
    {
        foreach (var (at,when) in new[]{("SELECT owed","before the wipe"),("VACUUM main","in the middle of it")})
        {
            using var memory=new MemoryFixture();
            var owner=memory.Register(Owner);
            var gone=Publish(memory,owner,"gone",Gone+" goes");
            using var other=new SqliteConnection(new SqliteConnectionStringBuilder { DataSource=memory.PathToDb,Mode=SqliteOpenMode.ReadOnly,Pooling=false }.ToString());
            other.Open();
            using var query=other.CreateCommand(); query.CommandText="SELECT name FROM sqlite_schema";
            SqliteDataReader? row=null; var ran=new List<string>();
            SQLitePCL.raw.sqlite3_trace(Inside(memory).Handle,(_,sql)=>{ ran.Add(sql); if (row is null && sql.Contains(at,StringComparison.Ordinal)) (row=query.ExecuteReader()).Read(); },null);
            memory.Service.Delete(owner,gone.Note,1);
            check(row is not null && !memory.Service.ForgottenTextErased && memory.Service.Export(owner).Length==0,
                $"deleted content: a reader that starts {when} keeps the file from being wiped, and the store says so");
            // In a large store the rebuild takes seconds, so a reader must be found before it starts.
            int Ran(string step) => ran.Count(sql=>sql.Contains(step,StringComparison.Ordinal));
            check(at=="VACUUM main" ? Ran("'rebuild'")==1 && Ran("SET owed=0")==0 : Ran("'rebuild'")==0 && Ran("VACUUM")==0,
                $"deleted content: a reader that starts {when} stops it there, and no later step runs");
            row!.Dispose();
            memory.Service.Expire();
            check(memory.Service.ForgottenTextErased && Residue(memory.PathToDb,Gone)==0,$"deleted content: the next sweep wipes the file once nobody reads it, after a reader {when}");
        }
    }

    // The rebuild itself fails and SQLite leaves its transaction open. Here a trigger refuses it when one table of the index is empty.
    static void FailedRebuild(Action<bool,string> check)
    {
        using var memory=new MemoryFixture();
        var owner=memory.Register(Owner);
        var gone=Publish(memory,owner,"gone",Gone+" goes"); Publish(memory,owner,"kept",Kept+" stays");
        Raw(memory.PathToDb,run=>run("CREATE TRIGGER refuse_rebuild AFTER DELETE ON words_docsize WHEN NOT EXISTS(SELECT 1 FROM words_docsize) BEGIN SELECT RAISE(ABORT,'refused'); END"));
        memory.Service.Delete(owner,gone.Note,1);
        check(!memory.Service.ForgottenTextErased && Owed(memory.PathToDb),"deleted content: a rebuild that fails leaves the wipe owed");
        Publish(memory,owner,"later",Filler+" stays");
        check(memory.Service.Export(owner).Length==2 && memory.IndexedMatches(Kept)==1 && memory.IndexedMatches(Filler)==1,
            "deleted content: a rebuild that fails leaves no transaction open, and the store and its index still work");
        Raw(memory.PathToDb,run=>run("DROP TRIGGER refuse_rebuild"));
        memory.Service.Expire();
        check(memory.Service.ForgottenTextErased && Residue(memory.PathToDb,Gone)==0 && memory.Service.Export(owner).Length==2,"deleted content: the next sweep pays it");
        memory.Close(); check(Sound(memory.PathToDb),"deleted content: the file and its index are sound after a rebuild that failed"); memory.Reopen();
    }

    // A sweep that another program refuses rolls back whole. The note is hidden and all of its text is still in the file.
    static void FailedSweep(Action<bool,string> check)
    {
        using var memory=new MemoryFixture();
        var owner=memory.Register(Owner);
        Publish(memory,owner,"kept",Kept+" stays"); Publish(memory,owner,"gone",Gone+" goes",retain:3);
        check(memory.Service.ForgottenTextErased,"deleted content: nothing is owed before a retention day");
        memory.Today=3;
        check(memory.Service.Export(owner).Length==1 && !memory.Service.ForgottenTextErased,"deleted content: a note past its retention day is hidden, and its text counts as not erased before the sweep");
        using (var other=new SqliteConnection(new SqliteConnectionStringBuilder { DataSource=memory.PathToDb,Pooling=false }.ToString()))
        {
            other.Open(); Inside(memory).DefaultTimeout=1;
            using var hold=other.CreateCommand(); hold.CommandText="SELECT name FROM sqlite_schema";
            using (var row=hold.ExecuteReader())
            {
                row.Read(); bool refused=false;
                try { memory.Service.Expire(); } catch (SqliteException) { refused=true; }
                check(refused && !memory.Service.ForgottenTextErased,"deleted content: a sweep that a reader refuses does not count as erased");
            }
            check(!Owed(memory.PathToDb) && !memory.Service.ForgottenTextErased && Residue(memory.PathToDb,Gone)>=2,
                "deleted content: the failed sweep left no record of a wipe, and the store still says that the text is there");
            hold.CommandText="BEGIN EXCLUSIVE"; hold.ExecuteNonQuery();
            check(!memory.Service.ForgottenTextErased,"deleted content: a file that cannot be read does not count as erased");
            hold.CommandText="ROLLBACK"; hold.ExecuteNonQuery();
        }
        memory.Service.Expire();
        check(memory.Service.ForgottenTextErased && Residue(memory.PathToDb,Gone)==0 && Residue(memory.PathToDb,Kept)>=2,"deleted content: the next sweep that succeeds erases it");
    }

    // Every VACUUM raises the schema cookie, bytes 40 to 43 of the header. Nothing else here does.
    static void Rewrites(Action<bool,string> check)
    {
        using var memory=new MemoryFixture();
        var owner=memory.Register(Owner); Candidate first=null!;
        int Cookie() => BinaryPrimitives.ReadInt32BigEndian(Bytes(memory.PathToDb).AsSpan(40));
        void Expect(int times,string what,Action act)
        {
            int before=Cookie(); act();
            check(Cookie()==before+times && memory.Service.ForgottenTextErased,$"deleted content: {what} rewrites the file {times} time(s)");
        }
        Expect(0,"a new note",()=>first=Publish(memory,owner,"first",Kept+" stays",retain:3));
        Expect(0,"another new note",()=>Publish(memory,owner,"second",Filler+" stays"));
        Expect(0,"an export",()=>memory.Service.Export(owner));
        Expect(0,"a sweep with nothing to remove",()=>memory.Service.Expire());
        Expect(0,"a restart",()=>{ memory.Close(); memory.Reopen(); owner=memory.Register(Owner); });
        Expect(0,"a refused deletion",()=>{ try { memory.Service.Delete(owner,first.Note,9); } catch (InvalidOperationException) { } });
        Expect(1,"a replacement",()=>Publish(memory,owner,"next","quincereplacement text",first.Note,1,retain:3));
        Expect(1,"a sweep that removes a note",()=>{ memory.Today=3; memory.Service.Expire(); });
        check(Equals(new Func<object?>(()=>{ using var cmd=Inside(memory).CreateCommand(); cmd.CommandText="PRAGMA temp_store"; return cmd.ExecuteScalar(); })(),2L),
            "deleted content: the copy that a wipe makes stays in memory, not in a temporary file");
    }
}
