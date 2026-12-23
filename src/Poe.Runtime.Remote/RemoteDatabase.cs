using Microsoft.Data.Sqlite;
using Poe.Contracts;

namespace Poe.Runtime.Remote;

// One SQLite file in a directory the operator has already protected, held exclusively while it is open. Recovery settles
// every open row as abandoned, so a second process on the same file would settle work that is still running.
internal sealed class RemoteDatabase : IDisposable
{
    const int Format = 1;
    readonly SqliteConnection connection;
    readonly object gate = new();
    bool disposed;

    RemoteDatabase(SqliteConnection connection) => this.connection = connection;

    internal static RemoteDatabase Open(string path, int applicationId, string schema)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) throw new ArgumentException("A protected absolute database path is required.");
        var directory = new FileInfo(path).Directory!;
        for (var part = directory; part is not null; part = part.Parent)
            if ((part.Attributes & FileAttributes.ReparsePoint) != 0) throw new UnauthorizedAccessException("Linked database directory.");
        // Windows inherits the protected directory's rules, which the host's own private-directory check verifies.
        if (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(directory.FullName) & (UnixFileMode)0x3f) != 0)
            throw new UnauthorizedAccessException("Shared database directory.");
        foreach (string name in new[] { path, path + "-wal", path + "-shm", path + "-journal" })
            if (new FileInfo(name) is { LinkTarget: not null }) throw new UnauthorizedAccessException("Linked database file.");
        if (!File.Exists(path))
        {
            var create = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) create.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (new FileStream(path, create)) { }
        }

        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = path, Mode = SqliteOpenMode.ReadWrite, Pooling = false, ForeignKeys = true, DefaultTimeout = 1 }.ToString());
        try
        {
            connection.Open();
            // FULL: a commit must be on the disk before a grant is sent or a provider started. The exclusive lock is taken by
            // the first transaction and kept until the connection closes.
            using (var settings = connection.CreateCommand())
            {
                settings.CommandText = "PRAGMA locking_mode=EXCLUSIVE; PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL;";
                settings.ExecuteNonQuery();
            }
            var database = new RemoteDatabase(connection);
            database.Write(q =>
            {
                long application = q.Number("PRAGMA application_id"), format = q.Number("PRAGMA user_version");
                if (application == 0 && format == 0 && q.Number("SELECT count(*) FROM sqlite_schema") == 0)
                    q.Execute(schema + $"PRAGMA application_id={applicationId}; PRAGMA user_version={Format};");
                else if (application != applicationId || format != Format || Definition(q) != Expected(schema))
                    throw new ContractException(ErrorCode.UnsupportedVersion);
                return true;
            });
            return database;
        }
        catch (Exception e)
        {
            connection.Dispose();
            if (e is SqliteException error) throw Refused(error);
            throw;
        }
    }

    // 26 is SQLITE_NOTADB. Everything else, a second process holding the file included, may be tried again later.
    static ContractException Refused(SqliteException error) =>
        new(error.SqliteErrorCode == 26 ? ErrorCode.UnsupportedVersion : ErrorCode.Unavailable);

    // The triggers carry the settle-once and revoke-forever rules, so a database without them is not one of ours. The schema
    // text has the line endings of the checkout it was built from, which do not count.
    static string Definition(Rows q) =>
        string.Join('\n', q.All("SELECT sql FROM sqlite_schema WHERE sql IS NOT NULL ORDER BY type,name").Select(r => ((string)r[0]).ReplaceLineEndings("\n")));

    static string Expected(string schema)
    {
        using var memory = new SqliteConnection("Data Source=:memory:");
        memory.Open();
        using var transaction = memory.BeginTransaction();
        var q = new Rows(transaction);
        q.Execute(schema);
        return Definition(q);
    }

    // The action's writes and its answer stand or fall together.
    internal T Write<T>(Func<Rows, T> action)
    {
        lock (gate)
        {
            if (disposed) throw new ContractException(ErrorCode.Unavailable);
            try
            {
                using var transaction = connection.BeginTransaction(deferred: false);
                T result = action(new Rows(transaction));
                transaction.Commit();
                return result;
            }
            catch (SqliteException error) { throw Refused(error); }
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            connection.Dispose();
        }
    }

    internal sealed class Rows(SqliteTransaction transaction)
    {
        SqliteCommand Command(string sql, object?[] args)
        {
            var command = transaction.Connection!.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            for (int i = 0; i < args.Length; i++)
                command.Parameters.AddWithValue("$" + (i + 1), args[i] is Guid id ? id.ToString("D") : args[i] ?? DBNull.Value);
            return command;
        }

        internal int Execute(string sql, params object?[] args) { using var command = Command(sql, args); return command.ExecuteNonQuery(); }
        internal long Number(string sql, params object?[] args) { using var command = Command(sql, args); return (long)command.ExecuteScalar()!; }
        internal List<object[]> All(string sql, params object?[] args)
        {
            using var command = Command(sql, args);
            using var reader = command.ExecuteReader();
            var rows = new List<object[]>();
            while (reader.Read()) { var row = new object[reader.FieldCount]; reader.GetValues(row); rows.Add(row); }
            return rows;
        }
    }
}
