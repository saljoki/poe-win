using PoeWin;

internal static class AtomicFileChecks
{
    internal static void Run(string dir, Action<bool, string> check)
    {
        if (!OperatingSystem.IsWindows()) return;

        string path = Path.Combine(dir, "replace.json");
        File.WriteAllText(path, "first");
        int waits = 0;
        using (var reader = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            RunStore.Atomic(path, "second", _ =>
            {
                if (++waits != 1 || File.ReadAllText(path) != "first")
                    throw new Exception("Old state must remain intact until the reader releases it");
                reader.Dispose();
            });
        }
        check(waits == 1 && File.ReadAllText(path) == "second",
            "atomic replacement succeeds after the Windows reader releases its handle");

        waits = 0;
        using (var reader = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            try
            {
                RunStore.Atomic(path, "third", _ =>
                {
                    if (++waits > 20) throw new Exception("Unbounded atomic replacement retries");
                });
                throw new Exception("Replaced state while its reader still denied delete sharing");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException &&
                (uint)ex.HResult is 0x80070005 or 0x80070020 or 0x80070021) { }
        }
        check(waits > 0 && File.ReadAllText(path) == "second" &&
            !Directory.EnumerateFiles(dir, "replace.json.*.tmp").Any(),
            "persistent Windows reader contention returns the native error and preserves the previous state");

        File.SetAttributes(path, FileAttributes.ReadOnly);
        waits = 0;
        try
        {
            RunStore.Atomic(path, "third", _ =>
            {
                if (++waits != 1) throw new Exception("Read-only attribute was already cleared");
                File.SetAttributes(path, FileAttributes.Normal);
            });
        }
        finally { File.SetAttributes(path, FileAttributes.Normal); }
        check(waits == 1 && File.ReadAllText(path) == "third",
            "atomic replacement retries Windows access denied after the destination becomes writable");
    }
}
