using System.Diagnostics;
using Microsoft.Data.Sqlite;
using Poe.Collaboration.Store;
using PoeWin;

// Only the package identity and OS directory lookups are simulated. The stores, locks,
// SQLite WAL, process death and subsequent recovery use the normal file system.
static class DesktopStateChecks
{
    const string Family = "PoeDesktop.Fixture_8wekyb3d8bbwe";
    const string Foreign = "PoeDesktop.Fixture_abcdefgh12345";

    static string LocalState(string local) => Path.Combine(local, "Packages", Family, "LocalState");
    static string Store(string local) => DesktopState.Open(Family, 0, Family, WrongRoot, () => LocalState(local));
    static string WrongRoot() => throw new InvalidOperationException("Consulted an unauthorized root.");

    static void Refuse(string? expected, int status, string actual, Func<string>? path = null)
    {
        try { DesktopState.Open(expected, status, actual, WrongRoot, path ?? WrongRoot); }
        catch (UnauthorizedAccessException) { return; }
        throw new InvalidOperationException("Invalid package or root accepted.");
    }

    static SqliteConnection Connect(string rooms)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource = Path.Combine(rooms, "rooms.sqlite"), Pooling = false, Mode = SqliteOpenMode.ReadWrite
        }.ToString());
        db.Open();
        return db;
    }

    internal static int WriteUntilKilled(string local)
    {
        RoomsPilot.SelectHostSqlite();
        string rooms = DesktopSession.PrivateChild(Store(local), "Rooms");
        using var store = new SqliteRoomStore(rooms);
        using var db = Connect(rooms);
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            BEGIN;
            CREATE TABLE fixture_hold(value INTEGER);
            INSERT INTO fixture_hold VALUES(1);
            CREATE TABLE fixture_message(id INTEGER);
            WITH RECURSIVE seq(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM seq WHERE n<50)
            INSERT INTO fixture_message SELECT n FROM seq;
            COMMIT;
            """;
        cmd.ExecuteNonQuery();
        Console.WriteLine("committed");
        Console.Out.Flush();
        Thread.Sleep(60000);
        return 1;
    }

    internal static void Run()
    {
        Refuse(Family, 15700, ""); // Missing identity on a Store build.
        Refuse(null, 0, Family);   // A packaged caller running the ZIP host.
        Refuse(Family, 0, Foreign);
        Refuse(Family, 0, "");
        Refuse(Family, 122, Family);
        Refuse(null, 5, "");
        Refuse(null, 15700, Family);
        Refuse("", 0, "");
        Refuse("../escape", 0, "../escape");
        Console.WriteLine("PASS missing, foreign, malformed and failed package identity refused before root lookup");

        RoomsPilot.SelectHostSqlite();
        var root = Directory.CreateTempSubdirectory("Poe state ");
        try
        {
            string local = root.FullName;
            Refuse(Family, 0, Family, () => local);
            Refuse(Family, 0, Family, () => Path.Combine(local, "Packages", Foreign, "LocalState"));
            if (root.EnumerateFileSystemInfos().Any()) throw new Exception("State created before validation.");

            string zip = DesktopState.Open(null, 15700, "", () => local, WrongRoot);
            if (zip != Path.Combine(local, "PoeDesktop")) throw new Exception("ZIP location moved.");
            string oldRooms = DesktopSession.PrivateChild(zip, "Rooms");
            using (new SqliteRoomStore(oldRooms)) { }
            string oldFile = Path.Combine(oldRooms, "rooms.sqlite");
            byte[] original = File.ReadAllBytes(oldFile);

            Directory.CreateDirectory(LocalState(local));
            string app = Store(local);
            if (app != Path.Combine(LocalState(local), "PoeDesktop")) throw new Exception("Wrong package state.");
            string rooms = DesktopSession.PrivateChild(app, "Rooms");
            var info = new ProcessStartInfo(Environment.ProcessPath!) {
                UseShellExecute = false, RedirectStandardOutput = true,
                ArgumentList = { "--fixture-state-writer", local }
            };
            using var child = Process.Start(info)!;
            try
            {
                if (child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult() != "committed")
                    throw new Exception("No SQLite commit.");
                foreach (string suffix in new[] { "", "-wal", "-shm" })
                    if (new FileInfo(Path.Combine(rooms, "rooms.sqlite" + suffix)).Length == 0)
                        throw new Exception("Missing database or WAL sidecar.");
                using var other = new SqliteRoomStore(oldRooms);
                if (File.Exists(oldFile + "-wal")) throw new Exception("Store WAL leaked to ZIP directory.");
            }
            finally
            {
                if (!child.HasExited) child.Kill(entireProcessTree: true);
                child.WaitForExit();
            }
            if (!File.ReadAllBytes(oldFile).SequenceEqual(original)) throw new Exception("ZIP database changed.");
            using var reopened = new SqliteRoomStore(DesktopSession.PrivateChild(Store(local), "Rooms"));
            using var db = Connect(rooms);
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT (SELECT sum(value) FROM fixture_hold) = 1 AND (SELECT count(*) FROM fixture_message) = 50";
            if (!Equals(cmd.ExecuteScalar(), 1L)) throw new Exception("Committed fixture data lost.");
            cmd.CommandText = "PRAGMA integrity_check";
            if (!Equals(cmd.ExecuteScalar(), "ok")) throw new Exception("Corrupt fixture database.");
            Console.WriteLine("PASS separate ZIP and Store roots, co-located WAL/SHM, one fixture hold and 50 messages recovered after kill");
        }
        finally { root.Delete(recursive: true); }
    }
}
