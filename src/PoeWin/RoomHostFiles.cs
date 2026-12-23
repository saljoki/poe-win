using Microsoft.Data.Sqlite;

namespace PoeWin;

internal static class RoomHostFiles
{
    internal static SqliteConnection OpenPrivateDatabase(string directory, string name)
    {
        var database = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = PreparePrivateDatabasePath(directory, name), Pooling = false, DefaultTimeout = 5
        }.ToString());
        try { database.Open(); return database; }
        catch { database.Dispose(); throw; }
    }

    internal static string PreparePrivateDatabasePath(string directory, string name)
    {
        foreach (string suffix in new[] { "", "-wal", "-shm", "-journal" })
        {
            var file = new FileInfo(Path.Combine(directory, name + suffix));
            try
            {
                if ((File.GetAttributes(file.FullName) & FileAttributes.Directory) != 0)
                    throw new UnauthorizedAccessException("Unexpected Rooms data entry.");
                RoomsPilot.CheckPrivate(file);
                SyntheticReport.RequireSingleLink(file.FullName);
            }
            catch (FileNotFoundException) { }
        }
        string path = Path.Combine(directory, name);
        if (!OperatingSystem.IsWindows() && !File.Exists(path))
        {
            using var privateFile = new FileStream(path, new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
            });
        }
        return path;
    }
}
