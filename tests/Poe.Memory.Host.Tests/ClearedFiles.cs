using System.Text;
using Microsoft.Data.Sqlite;
using Poe.Memory.Host;

// #116: after a stop, neither store file still holds a retired note: its excerpt in the content file, or the project the
// control file recorded for it. A pair written before that rule is cleared when the host next accepts it.
internal static class ClearedFiles
{
    static int Count(string path, string text)
    {
        ReadOnlySpan<byte> file = File.ReadAllBytes(path), wanted = Encoding.UTF8.GetBytes(text);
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
    }
}
