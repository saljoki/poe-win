using System.Text;
using Microsoft.Data.Sqlite;
using Poe.Memory;
using Poe.Memory.Host;

// #116: after a stop, neither store file still holds a retired note: its excerpt in the content file, or the project the
// control file recorded for it. A pair written before that rule is cleared when the host next accepts it.
internal static class ClearedFiles
{
    static int Count(string path, string text)
    {
        using var open = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var bytes = new byte[open.Length];
        open.ReadExactly(bytes);
        ReadOnlySpan<byte> file = bytes, wanted = Encoding.UTF8.GetBytes(text);
        int found = 0;
        for (int at; (at = file.IndexOf(wanted)) >= 0; file = file[(at + wanted.Length)..]) found++;
        return found;
    }

    static bool Holds(string path, string text) => Count(path, text) > 0;

    static void Raw(string path, params string[] statements)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        foreach (var sql in statements) { cmd.CommandText = sql; cmd.ExecuteNonQuery(); }
    }

    internal static void Run(Action<bool, string> check)
    {
        foreach (bool earlier in new[] { false, true })
        {
            using var f = new Fixture();
            string content = Path.Combine(f.DirectoryPath, MemoryDirectory.Database), control = Path.Combine(f.ControlDirectory, MemoryDirectory.ControlDatabase);
            string excerpt = f.Candidate.Excerpt, project = f.Origin.ProjectId!.Value.ToString();
            // A second note in the same project stays live beside the deleted one, so the control file names the project once more.
            var kept = f.Candidate with { Note = Guid.NewGuid(), Excerpt = "survey" };
            using (var host = f.Start(f.Source)) { f.Publish(host, f.Candidate); f.Publish(host, kept); }
            check(Holds(content, excerpt) && Count(control, project) == 2, "a live note is in both store files" + (earlier ? " of an earlier build" : ""));
            if (earlier)
            {
                // What an earlier build left behind: no index setting, and a note's row in a page that was freed as it was.
                Raw(content, "PRAGMA secure_delete=OFF", "DELETE FROM words_config WHERE k='secure-delete'",
                    "CREATE TABLE left_behind(body TEXT)", $"INSERT INTO left_behind VALUES('{excerpt} from an earlier deletion')", "DROP TABLE left_behind");
                check(Holds(content, "from an earlier deletion"), "an earlier build's freed page keeps a deleted note's text");
            }
            using (var host = f.Start(f.Source))
            {
                check(host.Export(f.Session).Length == 2 && f.Recall(host).Items.Single().Text == excerpt, "a restart keeps both live notes" + (earlier ? " of an earlier build" : ""));
                host.Delete(f.Session, f.Candidate.Note, 1);
            }
            check(!Holds(content, excerpt) && Count(control, project) == 1, "a deleted note stays in neither store file" + (earlier ? " of an earlier build" : ""));
            check(!Holds(content, "from an earlier deletion"), "no text of an earlier deletion stays" + (earlier ? " after the host accepts the pair" : ""));
            using var again = f.Start(f.Source);
            check(f.Recall(again).Items.Count == 0 && again.Export(f.Session).Length == 1, "the cleared pair reopens with the other note, and the deleted one stays retired");
        }
        foreach (string how in new[] { "deletion", "replacement", "explicit sweep", "midnight sweep", "sweep at a start", "restore" }) Wiped(check, how);
        OutsideATurn(check);
        RefusedWipe(check);
        UnpublishedDeletion(check);
        FailedSweep(check);
        AbandonedPromotion(check);
    }

    // Seventeen notes of alike words. The search index marks where its pages begin with some of them, and the sixth note
    // owns one of those, so an ordinary deletion alone leaves that word in the content file.
    sealed class Alike : IDisposable
    {
        internal readonly Fixture F = new();
        internal readonly MemoryRevision[] Sources;
        readonly Candidate[] notes;
        internal Candidate Gone => notes[6];
        internal string Content => Path.Combine(F.DirectoryPath, MemoryDirectory.Database);

        internal Alike()
        {
            var observed = Enumerable.Range(0, 17).Select(n => F.Source with
            {
                Message = F.Source.Message with { MessageId = Guid.NewGuid(), Sequence = n + 2, Content = string.Join(' ', Enumerable.Range(0, 200).Select(i => $"salary{n + 17 * i:00000}")) }
            }).ToArray();
            notes = [.. observed.Select((o, n) => F.Candidate with
            {
                Note = Guid.NewGuid(), Source = o.Message.MessageId, Excerpt = o.Message.Content, RetainUntil = n == 6 ? F.Candidate.ValidUntil : F.Candidate.RetainUntil
            })];
            Sources = [F.Source, .. observed];
            using var host = Start();
            foreach (var note in notes) F.Publish(host, note);
        }

        internal ProjectMemoryHost Start() => F.Start(Sources);
        // Every file in the content directory, also while the host has it open.
        internal bool Holds() => Directory.GetFiles(F.DirectoryPath).Where(f => !f.EndsWith(".lock", StringComparison.Ordinal)).Any(f =>
        {
            using var file = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var bytes = new byte[file.Length];
            file.ReadExactly(bytes);
            var text = Encoding.Latin1.GetString(bytes);
            return Gone.Excerpt.Split(' ').Any(word => text.Contains(word, StringComparison.Ordinal));
        });
        public void Dispose() => F.Dispose();
    }

    static void Wiped(Action<bool, string> check, string how)
    {
        using var a = new Alike();
        using var backup = new Fixture();
        RestoreControls.CopyClosed(a.F.DirectoryPath, backup.DirectoryPath);
        var host = a.Start();
        try
        {
            check(a.Holds() && host.ForgottenTextErased, "a live note is in the content file before its " + how);
            if (how is "deletion" or "restore") host.Delete(a.F.Session, a.Gone.Note, 1);
            if (how == "replacement") a.F.Publish(host, a.Gone with { Source = a.F.Candidate.Source, Excerpt = a.F.Candidate.Excerpt, ExpectedVersion = 1 });
            if (how.Contains("sweep", StringComparison.Ordinal)) a.F.Clock.Now = a.F.Clock.Now.AddDays(5);
            if (how == "explicit sweep") host.ExpireRetainedNotes();
            if (how == "midnight sweep") a.F.Clock.Timer!.FireQueued();
            if (how is "sweep at a start" or "restore")
            {
                host.Dispose();
                if (how == "restore")
                {
                    foreach (var file in Directory.GetFiles(a.F.DirectoryPath)) File.Delete(file);
                    RestoreControls.CopyClosed(backup.DirectoryPath, a.F.DirectoryPath);
                }
                check(a.Holds(), "the content file holds the note again before the " + how);
                host = a.Start();
            }
            check(!a.Holds() && host.ForgottenTextErased && host.Export(a.F.Session).Length == (how == "replacement" ? 17 : 16),
                "no word of a note stays in the content folder after its " + how + ", and the other notes stay");
        }
        finally { host.Dispose(); }
        using var again = a.Start();
        check(again.Export(a.F.Session).Length == (how == "replacement" ? 17 : 16), "the control file and the witness accept the wiped file after a " + how);
    }

    // The first use on a later day removes the notes that are due. That use may be a turn, so the timer does the wipe.
    static void OutsideATurn(Action<bool, string> check)
    {
        using var a = new Alike();
        using var host = a.Start();
        var timer = a.F.Clock.Timer!;
        a.F.Clock.Now = a.F.Clock.Now.AddDays(5);
        _ = a.F.Recall(host);
        check(!host.ForgottenTextErased && timer.Due == TimeSpan.Zero, "a recall that sweeps leaves the wipe to the timer, at once");
        timer.FireQueued();
        check(host.ForgottenTextErased && !a.Holds() && timer.Due == TimeSpan.FromDays(1), "the timer wipes the file and waits for midnight again");
    }

    // SQLite cannot rewrite the file, here because of an index that it cannot sort.
    static void RefusedWipe(Action<bool, string> check)
    {
        using var a = new Alike();
        using var host = a.Start();
        var timer = a.F.Clock.Timer!;
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = a.Content, Pooling = false }.ToString());
        db.Open();
        db.CreateCollation("ELSEWHERE", string.CompareOrdinal);
        using var block = db.CreateCommand();
        block.CommandText = "CREATE TABLE blocker(text TEXT); CREATE INDEX blocker_text ON blocker(text COLLATE ELSEWHERE)";
        block.ExecuteNonQuery();
        host.Delete(a.F.Session, a.Gone.Note, 1);
        check(!host.ForgottenTextErased && !host.Completion.IsCompleted && host.Export(a.F.Session).Length == 16, "a refused wipe does not stop the host, and the host says so");
        check(timer.Due == TimeSpan.FromHours(1), "a refused wipe is tried again after an hour");
        a.F.Clock.Now = a.F.Clock.Now.AddHours(23.5);
        timer.FireQueued();
        check(!host.ForgottenTextErased && timer.Due == TimeSpan.FromMinutes(30), "a refused wipe does not put off the sweep at midnight");
        block.CommandText = "DROP TABLE blocker";
        block.ExecuteNonQuery();
        timer.FireQueued();
        check(host.ForgottenTextErased && !a.Holds() && timer.Due == TimeSpan.FromMinutes(30), "the next try wipes the file");
    }

    // The sweep rolls back whole. The host stops, so nothing claims that the text of the hidden note is erased.
    static void FailedSweep(Action<bool, string> check)
    {
        using var a = new Alike();
        void Raw(string sql) => ClearedFiles.Raw(a.Content, sql);
        using (var host = a.Start())
        {
            a.F.Clock.Now = a.F.Clock.Now.AddDays(5);
            check(!host.ForgottenTextErased, "a note past its retention day by the trusted clock counts as not erased before the sweep");
            Raw("CREATE TRIGGER refuse_sweep BEFORE DELETE ON notes BEGIN SELECT RAISE(ABORT,'refused'); END");
            a.F.Clock.Timer!.FireQueued();
            check(host.Completion.IsFaulted && a.Holds(), "a sweep that fails stops the host with the text still in the file");
            RetentionLifecycle.Refuses<ObjectDisposedException>(() => _ = host.ForgottenTextErased, check, "a host stopped by a failed sweep does not say that the text is erased");
        }
        RetentionLifecycle.Refuses<SqliteException>(() => a.Start().Dispose(), check, "a start whose sweep fails refuses");
        Raw("DROP TRIGGER refuse_sweep");
        using var next = a.Start();
        check(next.ForgottenTextErased && !a.Holds() && next.Export(a.F.Session).Length == 16, "the next start that succeeds erases the text");
    }

    // SQLite does not keep the old content of a free page that a change reuses, so a rollback leaves the new text there. A
    // tiny page cache that may spill makes it write such pages before the commit, as a commit does that fails part way.
    static void AbandonedPromotion(Action<bool, string> check)
    {
        using var a = new Alike();
        void FreePages() => ClearedFiles.Raw(a.Content, "CREATE TABLE filler(data BLOB)", "INSERT INTO filler VALUES(zeroblob(200000))", "DROP TABLE filler");
        FreePages();
        int Cookie()
        {
            using var file = new FileStream(a.Content, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var header = new byte[100];
            file.ReadExactly(header);
            return System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(40));
        }
        int before = Cookie();
        a.Start().Dispose();
        using (var ordinary = a.Start()) check(ordinary.ForgottenTextErased && Cookie() == before, "an ordinary start owes nothing and rewrites nothing");

        const string word = "quillworkrefusedword";
        var source = a.F.Source with { Message = a.F.Source.Message with { MessageId = Guid.NewGuid(), Sequence = 40, Content = string.Join(' ', Enumerable.Repeat(word, 380)) } };
        ProjectMemoryHost Start() => a.F.Start([.. a.Sources, source]);
        void Inside(ProjectMemoryHost host, string sql)
        {
            const System.Reflection.BindingFlags hidden = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
            var store = typeof(ProjectMemoryHost).GetField("store", hidden)!.GetValue(host)!;
            using var run = ((SqliteConnection)typeof(ProjectMemory).GetField("db", hidden)!.GetValue(store)!).CreateCommand();
            run.CommandText = sql;
            run.ExecuteNonQuery();
        }
        var refused = a.F.Candidate with { Note = Guid.NewGuid(), Source = source.Message.MessageId, Excerpt = source.Message.Content };

        // Refused before the checkpoint is reserved. The next start cannot know of this one, so its text must never reach the
        // file. This start wipes the file first, because a wipe changes the setting that keeps the text out and must put it back.
        ClearedFiles.Raw(a.Content, "UPDATE wipe SET owed=1");
        using (var host = Start())
        {
            check(host.ForgottenTextErased && Cookie() != before, "a start pays a wipe that is owed");
            FreePages();
            before = Cookie();
            Inside(host, "PRAGMA main.cache_size=1; CREATE TEMP TRIGGER refuse AFTER INSERT ON main.notes BEGIN SELECT RAISE(ABORT,'refused'); END");
            var receipt = host.Approve(a.F.Session, refused);
            RetentionLifecycle.Refuses<SqliteException>(() => host.Promote(a.F.Session, receipt, refused), check, "a promotion that SQLite refuses is refused");
        }
        check(!Holds(a.Content, word), "a promotion refused before its reservation wrote none of its text, however small the page cache is");

        using (var host = Start())
        {
            Inside(host, "PRAGMA cache_spill=ON; PRAGMA main.cache_size=1");
            var receipt = host.Approve(a.F.Session, refused);
            a.F.Freshness.LoseReply = true;
            RetentionLifecycle.Refuses<IOException>(() => host.Promote(a.F.Session, receipt, refused), check, "a promotion whose reservation is not confirmed is refused");
            a.F.Freshness.LoseReply = false;
        }
        check(Holds(a.Content, word) && Cookie() == before, "the refused note's text is in a free page of the content file");
        using var next = Start();
        check(next.ForgottenTextErased && !Holds(a.Content, word) && next.Export(a.F.Session).Length == 17, "the next start abandons the promotion and wipes its text too");
    }

    // The deletion is made and its checkpoint is not confirmed. The host stops, and nothing rewrites the file before the next start.
    static void UnpublishedDeletion(Action<bool, string> check)
    {
        using var a = new Alike();
        using (var host = a.Start())
        {
            a.F.Freshness.FailFinalize = true;
            RetentionLifecycle.Refuses<IOException>(() => host.Delete(a.F.Session, a.Gone.Note, 1), check, "a deletion whose checkpoint is not confirmed is not acknowledged");
            RetentionLifecycle.Refuses<ObjectDisposedException>(() => _ = host.ForgottenTextErased, check, "a stopped host does not say that the text is erased");
        }
        check(a.Holds(), "its text is still in the content file");
        a.F.Freshness.FailFinalize = false;
        using var next = a.Start();
        check(next.ForgottenTextErased && !a.Holds() && next.Export(a.F.Session).Length == 16, "the next start confirms the deletion and then wipes the file");
    }
}
