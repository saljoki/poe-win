using Microsoft.Data.Sqlite;
using Poe.Contracts;
using Poe.Memory;
using Poe.Memory.Host;

internal static class RestoreControls
{
    internal static void CopyClosed(string from, string to)
    {
        foreach (var entry in Directory.GetFiles(from)) File.Copy(entry, Path.Combine(to, Path.GetFileName(entry)));
    }

    internal static void CloneEnrolled(Fixture original, Fixture clone)
    {
        CopyClosed(original.DirectoryPath, clone.DirectoryPath);
        CopyClosed(original.ControlDirectory, clone.ControlDirectory);
        // A clone on another machine can retain the identical absolute path. Here the two
        // private fixture roots share a machine, so translate just the machine-local path.
        using (var db = Open(clone.DirectoryPath, "project-memory.sqlite"))
        using (var bind = db.CreateCommand())
        {
            bind.CommandText = "UPDATE host_binding SET authority_path=$path WHERE singleton=1";
            bind.Parameters.AddWithValue("$path", Path.Combine(clone.ControlDirectory, "project-memory-control.sqlite"));
            if (bind.ExecuteNonQuery() != 1) throw new Exception("Missing fixture binding");
        }
    }

    static void Refuses<T>(Action action, Action<bool, string> check, string name) where T : Exception
    {
        try { action(); } catch (T) { check(true, name); return; }
        throw new Exception("FAIL " + name);
    }

    internal static SqliteConnection Open(string directory, string database)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(directory, database),
            Mode = SqliteOpenMode.ReadWrite, Pooling = false, DefaultTimeout = 1 }.ToString());
        db.Open();
        return db;
    }

    internal static void ExpireAbsent(Action<bool, string> check)
    {
        using var live = new Fixture();
        using var early = new Fixture();
        var kept = live.Candidate with { Note = Guid.NewGuid(), ValidUntil = live.Candidate.ValidUntil.AddDays(10),
            RetainUntil = live.Candidate.RetainUntil.AddDays(10) };
        using (var h = live.Start(live.Source)) live.Publish(h, kept);
        CopyClosed(live.DirectoryPath, early.DirectoryPath);
        using (var h = live.Start(live.Source))
        {
            live.Publish(h, live.Candidate with { RetainUntil = kept.RetainUntil });
            live.Publish(h, live.Candidate with { ExpectedVersion = 1 });
        }
        long Scalar(string dir, string file, string sql)
        {
            using var db = Open(dir, file);
            using var statement = db.CreateCommand();
            statement.CommandText = sql;
            if (sql.Contains("$id")) statement.Parameters.AddWithValue("$id", live.Candidate.Note.ToString());
            return (long)statement.ExecuteScalar()!;
        }
        const string controls = "project-memory-control.sqlite", content = "project-memory.sqlite";
        const string generation = "SELECT generation FROM note_authority";
        long before = Scalar(live.ControlDirectory, controls, generation);
        var now = live.Clock.Now;
        live.Clock.Now = now.AddDays(7);
        using (var earlyHost = ProjectMemoryHost.Start(true, early.DirectoryPath, live.ControlDirectory, () => [live.Source], live, live.Freshness, live.Clock)!)
        {
            Refuses<InvalidOperationException>(() => earlyHost.Delete(live.Session, live.Candidate.Note, 1), check,
                "operator recovery deletion requires the current revision even when content is absent");
            earlyHost.ExpireRetainedNotes();
            earlyHost.ExpireRetainedNotes();
            check(live.Recall(earlyHost).Items.Single().Note == kept.Note, "expiry on an early backup preserves the retained note");
        }
        live.Clock.Now = now;
        Refuses<InvalidOperationException>(() => live.Start(live.Source).Dispose(), check, "restart before the persisted sweep day refuses");
        live.Clock.Now = now.AddDays(7);
        using var restored = live.Start(live.Source);
        check(live.Recall(restored).Items.Select(i => i.Note).ToHashSet().SetEquals([kept.Note]) &&
            restored.Export(live.Session) is [var keptExport] && keptExport.Contains(kept.Note.ToString()),
            "authority-only expiry survives restoring complete content and moving the clock back");
        check(Scalar(early.DirectoryPath, content, "SELECT EXISTS(SELECT 1 FROM retired WHERE id=$id)") == 1 &&
            Scalar(live.ControlDirectory, controls, "SELECT retired=1 AND project IS NULL AND clearance IS NULL FROM note_controls WHERE id=$id") == 1 &&
            Scalar(live.ControlDirectory, controls, generation) == before + 1 &&
            Scalar(early.DirectoryPath, content, "SELECT generation FROM host_binding") == before + 1,
            "repeated authority-only expiry retires both IDs and advances both generations once");
    }

    internal static void Run(Action<bool, string> check)
    {
        using var live = new Fixture();
        using var copy = new Fixture();
        var deleted = live.Candidate;
        var narrowed = deleted with { Note = Guid.NewGuid() };
        var kept = deleted with { Note = Guid.NewGuid() };
        var expired = deleted with { Note = Guid.NewGuid(), ValidUntil = deleted.ValidUntil.AddDays(-3), RetainUntil = deleted.ValidUntil.AddDays(-3) };
        ProjectMemoryHost Start(string content, string authority) =>
            ProjectMemoryHost.Start(true, content, authority, () => [live.Source], live, live.Freshness, live.Clock)!;

        using (var h = live.Start(live.Source))
        {
            foreach (var note in new[] { deleted, narrowed, kept, expired }) live.Publish(h, note);
            check(live.Recall(h).Items.Count == 4, "backup begins with all four project-wide notes available to a second room");
        }
        CopyClosed(live.DirectoryPath, copy.DirectoryPath);
        CopyClosed(live.ControlDirectory, copy.ControlDirectory);
        // Every note keeps revision 1 of precisely the same source through every restore.
        using (var h = live.Start(live.Source))
        {
            h.Delete(live.Session, deleted.Note, 1);
            check(!live.Recall(h).Items.Any(i => i.Note == deleted.Note) && !h.Export(live.Session).Any(r => r.Contains(deleted.Note.ToString())),
                "explicit deletion removes recall and export");
            live.Publish(h, narrowed with { ExpectedVersion = 1, ProjectWide = false });
            var day = live.Clock.Now;
            live.Clock.Now = day.AddDays(1);
            h.ExpireRetainedNotes();
            live.Clock.Now = day; // a wall clock rollback cannot undo an acknowledged retirement.
            check(live.Recall(h).Items.Single().Note == kept.Note && h.Export(live.Session).Length == 2,
                "live delete, narrowing and expiration take effect before restoring");
            Refuses<IOException>(() => Start(copy.DirectoryPath, live.ControlDirectory).Dispose(), check, "a live authority cannot serve two content copies concurrently");
        }
        live.Clock.Now = live.Clock.Now.AddDays(1);
        // Incorrect, missing and older control stores are all tested independently of source replay.
        var authorityFile = Path.Combine(live.ControlDirectory, "project-memory-control.sqlite");
        File.Move(authorityFile, authorityFile + ".current");
        try
        {
            File.Copy(Path.Combine(copy.ControlDirectory, "project-memory-control.sqlite"), authorityFile);
            Refuses<InvalidOperationException>(() => Start(live.DirectoryPath, live.ControlDirectory).Dispose(), check,
                "older controls at the enrolled path cannot certify newer content");
        }
        finally { File.Move(authorityFile + ".current", authorityFile, overwrite: true); }
        Refuses<InvalidOperationException>(() => Start(copy.DirectoryPath, copy.ControlDirectory).Dispose(), check,
            "restoring both matching old files to a different control path cannot create a second authority");
        using var legacy = new Fixture();
        using (var previous = new ProjectMemory(Path.Combine(legacy.DirectoryPath, "project-memory.sqlite")))
            previous.Observe(live.Origin, live.Source.Message, 1, SourceChannel.Visible, true);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(Path.Combine(legacy.DirectoryPath, "project-memory.sqlite"), UnixFileMode.UserRead | UnixFileMode.UserWrite);
        Refuses<InvalidOperationException>(() => Start(legacy.DirectoryPath, legacy.ControlDirectory).Dispose(), check,
            "a populated pre-control store cannot bootstrap its own approval history from an unverified snapshot");
        using var foreign = new Fixture();
        Refuses<InvalidOperationException>(() => Start(copy.DirectoryPath, foreign.ControlDirectory).Dispose(), check, "missing controls cannot be recreated from a backup");
        using (foreign.Start(foreign.Source)) { }
        Refuses<InvalidOperationException>(() => Start(copy.DirectoryPath, foreign.ControlDirectory).Dispose(), check, "another valid lineage cannot certify this backup");
        Refuses<ArgumentException>(() => Start(live.DirectoryPath, live.DirectoryPath).Dispose(), check, "controls outside the content backup are required");
        Refuses<ArgumentException>(() => Start(live.DirectoryPath, Path.Combine(live.DirectoryPath, "nested")).Dispose(), check, "nested control directories cannot be included in a content backup");
        Refuses<InvalidOperationException>(() => new ProjectMemory(Path.Combine(copy.DirectoryPath, "project-memory.sqlite")).Dispose(),
            check, "a host-managed backup cannot be opened through the unprotected C08 path");

        foreach (var (dir, file) in new[] { (copy.DirectoryPath, "project-memory.sqlite"), (live.ControlDirectory, "project-memory-control.sqlite") })
        {
            void Journal(string mode)
            {
                using var db = Open(dir, file);
                using var cmd = db.CreateCommand();
                cmd.CommandText = "PRAGMA journal_mode=" + mode;
                if (!Equals(cmd.ExecuteScalar(), mode)) throw new Exception("Failed to set fixture journal mode");
            }
            Journal("wal");
            Refuses<InvalidOperationException>(() => Start(copy.DirectoryPath, live.ControlDirectory).Dispose(), check,
                "cross-database writes refuse WAL for " + file);
            Journal("delete");
        }
        for (int i = 0; i < 2; i++)
        {
            using var restored = Start(copy.DirectoryPath, live.ControlDirectory);
            var recalled = live.Recall(restored).Items.Select(item => item.Note).ToHashSet();
            check(!recalled.Contains(deleted.Note), "backup plus identical source cannot re-serve an operator-deleted note");
            check(!recalled.Contains(narrowed.Note), "backup plus identical source cannot widen an operator-narrowed note");
            check(!recalled.Contains(expired.Note), "backup plus identical source cannot restore an expired retirement");
            check(recalled.SetEquals([kept.Note]), "restored copy retains the current unrelated note on open " + (i + 1));
            check(restored.Export(live.Session) is [var exported] && exported.Contains(kept.Note.ToString()),
                "export excludes stale copies while retaining the unchanged note on open " + (i + 1));
            Refuses<InvalidOperationException>(() => live.Publish(restored, deleted), check, "retired ID cannot be approved again from a backup");
            Refuses<InvalidOperationException>(() => live.Publish(restored, narrowed), check, "stale content cannot restart a narrowed note at version one");
        }
        using (var intact = live.Start(live.Source))
        {
            live.Current = live.Current with { Room = live.Origin, Turn = live.Current.Turn with { RoomId = live.Origin.RoomId } };
            check(live.Recall(intact).Items.Any(i => i.Note == narrowed.Note && i.Version == 2),
                "reconciling the old copy leaves the current narrowed note valid in its origin room");
        }
    }
}
