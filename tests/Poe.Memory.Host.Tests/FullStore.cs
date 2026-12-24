using System.Reflection;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Poe.Memory;
using Poe.Memory.Host;

// #116: a promotion that the full store refuses is an ordinary answer. The host goes on, its checkpoint and both store files
// stay as they were, and the next start finds nothing to recover.
internal static class FullStore
{
    static readonly Guid Large = Guid.NewGuid();

    // Runs on the host's own connection, so its triggers record what the statement changes in the control file too. The
    // next change that the host publishes brings the checkpoint up to date.
    static void Inside(ProjectMemoryHost host, string sql)
    {
        const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Instance;
        var store = typeof(ProjectMemoryHost).GetField("store", hidden)!.GetValue(host)!;
        using var run = ((SqliteConnection)typeof(ProjectMemory).GetField("db", hidden)!.GetValue(store)!).CreateCommand();
        run.CommandText = sql;
        run.ExecuteNonQuery();
    }

    // One note that leaves this many bytes below the limit, or goes over it by as many when the number is negative.
    static void Fill(Fixture f, ProjectMemoryHost host, long spare)
    {
        long bytes = ProjectMemory.MaxStoredTextBytes - spare;
        Inside(host, $"""
            INSERT INTO main.notes(id,project,version,kind,body,source,origin,revision,clearance,provider,shared,valid,retain,sourceAuthor,promotedBy,promotion)
            VALUES('{Large}','{f.Origin.ProjectId}',1,0,substr(hex(zeroblob({bytes / 2 + 1})),1,{bytes}),'{f.Candidate.Source}','{f.Origin.RoomId}',1,0,
                '{f.Candidate.Provider}',0,{f.Candidate.ValidUntil.DayNumber},{f.Candidate.ValidUntil.DayNumber},'{f.Source.Message.SenderId}','{f.Owner.Operator.ActorId}',0)
            """);
    }

    // Every file of both stores with its content. Nobody but the host may open its lease files.
    static string Files(Fixture f) => string.Join('\n', new[] { f.DirectoryPath, f.ControlDirectory }.SelectMany(Directory.GetFiles).Order(StringComparer.Ordinal).Select(path =>
    {
        if (path.EndsWith(".lock", StringComparison.Ordinal)) return path;
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return path + " " + Convert.ToHexString(SHA256.HashData(file));
    }));

    internal static void Run(Action<bool, string> check)
    {
        Refused(check);
        OverTheLimit(check);
    }

    static void Refused(Action<bool, string> check)
    {
        using var f = new Fixture();
        const string word = "quillworkrefusedword";
        var source = f.Source with { Message = f.Source.Message with { MessageId = Guid.NewGuid(), Sequence = 2, Content = string.Join(' ', Enumerable.Repeat(word, 380)) } };
        var late = f.Candidate with { Note = Guid.NewGuid(), Source = source.Message.MessageId, Excerpt = source.Message.Content };
        using (var host = f.Start(f.Source, source))
        {
            Fill(f, host, 100);
            f.Publish(host, f.Candidate);
            // Free pages to reuse and hardly any page cache. That is where SQLite would write a change before its commit.
            Inside(host, "CREATE TABLE main.filler(data BLOB); INSERT INTO filler VALUES(zeroblob(200000)); DROP TABLE main.filler; PRAGMA main.cache_size=1");
            var receipt = host.Approve(f.Session, late);
            var (files, checkpoint, due) = (Files(f), f.Freshness.Current, f.Clock.Timer!.Due);
            f.Freshness.BeforeAdvance = (_, _) => throw new Exception("FAIL a refused note reserved a checkpoint");
            for (int attempt = 0; attempt < 2; attempt++)
                RetentionLifecycle.Refuses<MemoryFullException>(() => host.Promote(f.Session, receipt, late), check, "a full store refuses a note through the host with its own reason");
            f.Freshness.BeforeAdvance = null;
            check(!host.Completion.IsCompleted && f.Recall(host).Items.Single().Text == f.Candidate.Excerpt, "the host goes on after it refused a note for a full store");
            check(f.Freshness.Current == checkpoint && Files(f) == files, "a note refused for a full store reserves no checkpoint and changes neither store file");
            check(host.ForgottenTextErased && f.Clock.Timer!.Due == due, "a note refused for a full store owes no wipe");
        }
        var stopped = Files(f);
        using (var host = f.Start(f.Source, source))
        {
            check(Files(f) == stopped && f.Recall(host).Items.Count == 1, "the next start after such a refusal has nothing to recover or wipe");
            var receipt = host.Approve(f.Session, late);
            RetentionLifecycle.Refuses<MemoryFullException>(() => host.Promote(f.Session, receipt, late), check, "the store is still full after a restart");
            host.Delete(f.Session, Large, 1);
            host.Promote(f.Session, receipt, late);
            check(host.Export(f.Session).Length == 2 && f.Freshness.Current!.Phase == MemoryCheckpointPhase.Committed, "a deletion makes room, and the approval of the refused note still counts");
        }
        using var again = f.Start(f.Source, source);
        check(again.Export(f.Session).Length == 2, "both notes are there after another restart");
    }

    // An earlier build had no limit, so its store can hold more.
    static void OverTheLimit(Action<bool, string> check)
    {
        using var f = new Fixture();
        var other = f.Candidate with { Note = Guid.NewGuid() };
        using (var host = f.Start(f.Source))
        {
            f.Publish(host, f.Candidate);
            f.Publish(host, other);
            Fill(f, host, -1000);
            host.Delete(f.Session, other.Note, 1);
            check(!host.Completion.IsCompleted, "a store over the limit accepts a deletion");
        }
        using var next = f.Start(f.Source);
        check(f.Recall(next).Items.Single().Note == f.Candidate.Note, "a store over the limit starts and can be read");
        var note = f.Candidate with { Note = Guid.NewGuid() };
        var receipt = next.Approve(f.Session, note);
        RetentionLifecycle.Refuses<MemoryFullException>(() => next.Promote(f.Session, receipt, note), check, "a store over the limit refuses a new note through the host");
        f.Publish(next, f.Candidate with { Excerpt = "cedar", ExpectedVersion = 1 });
        check(f.Recall(next).Items.Single() is { Version: 2, Text: "cedar" }, "a store over the limit accepts a shorter replacement");
        next.Observe(new MemoryRevision.Withdrawn(f.Origin.ProjectId!.Value, f.Origin.RoomId, f.Source.Message.MessageId, 2));
        check(f.Recall(next).Items.Count == 0, "a store over the limit accepts a withdrawal");
        f.Clock.Now = f.Clock.Now.AddDays(4);
        f.Clock.Timer!.FireQueued();
        check(!next.Completion.IsCompleted && next.ForgottenTextErased && next.Export(f.Session).Length == 1, "a store over the limit removes a note at midnight on its retention day");
    }
}
