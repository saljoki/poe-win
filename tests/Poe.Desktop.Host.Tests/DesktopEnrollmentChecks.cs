using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using Poe.Providers;
using Poe.Runtime.Windows.Collaboration;
using PoeWin;

static class DesktopEnrollmentChecks
{
    internal static void Run()
    {
        const string Valid = """{"executable":"C:\\Programs\\Claude\\claude.exe","modelId":"client-default","authorization":null}""";
        var parsed = DesktopProviderEnrollment.Parse(System.Text.Encoding.UTF8.GetBytes(Valid), NativeFamily.Claude);
        Check(parsed is { ModelId: "client-default", Authorization: null }, "an executable selection grants no provider authorization");

        foreach (var bad in new[]
        {
            Valid.Replace("client-default", "named-model", StringComparison.Ordinal),
            Valid.Replace("authorization", "apiKey", StringComparison.Ordinal),
            Valid.Replace("""null""", """null,"authorization":null""", StringComparison.Ordinal),
            Valid.Replace(""","authorization":null""", "", StringComparison.Ordinal),
            Valid.Replace("""C:\\Programs""", """\\\\server\\Programs""", StringComparison.Ordinal),
            Valid.Replace("""Programs\\Claude""", """Programs\\..\\Claude""", StringComparison.Ordinal),
            Valid.Replace("""Claude\\claude.exe""", """Claude:secret\\claude.exe""", StringComparison.Ordinal),
            Valid.Replace("claude.exe", "codex.exe", StringComparison.Ordinal),
            Valid.Replace("client-default", new string('x', 16 * 1024), StringComparison.Ordinal)
        })
        {
            bool refused = false;
            try { _ = DesktopProviderEnrollment.Parse(System.Text.Encoding.UTF8.GetBytes(bad), NativeFamily.Claude); }
            catch (Exception error) when (error is InvalidDataException or JsonException) { refused = true; }
            Check(refused, "invalid enrollment is refused");
        }

        string app = DesktopSession.PrivateChild(Path.GetTempPath(), "PoeEnrollmentTest-" + Guid.NewGuid().ToString("N"));
        try
        {
            var source = new DesktopProviderEnrollment(app, "S-1-5-21-100-200-300-1001");
            var missing = source.Load((_, _) => throw new InvalidOperationException("Status must never request approval."));
            Check(missing.Seats.Length == 0 && missing.Notices.Length == 2 && missing.Notices.All(n => n.CanEnroll),
                "both missing slots offer create-only enrollment");
            string file = Path.Combine(missing.Directory!, "claude.json");
            string staged = file + ".test";
            var notice = new DesktopProviderNotice("Claude", "Correct", true, path => File.ReadAllText(path) == Valid);
            File.WriteAllText(file, Valid);
            File.WriteAllText(staged, "new");
            DesktopSession.StoreSelection(staged, file, notice);
            Check(File.ReadAllText(file) == "new" && !File.Exists(staged + ".prior"), "unchanged unapproved path can be corrected");

            File.WriteAllText(staged, "other");
            foreach (var test in new[] { notice, notice with { CanCorrect = path => path == file } })
            {
                bool denied = false;
                try { DesktopSession.StoreSelection(staged, file, test); }
                catch (InvalidDataException) { denied = true; }
                Check(denied && File.ReadAllText(file) == "new" && File.ReadAllText(staged) == "other",
                    "changed owner record survives a stale correction before or during replacement");
            }
            File.WriteAllText(file, Valid.Replace("authorization", "apiKey", StringComparison.Ordinal));
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            var rejected = source.Load((_, _) => throw new InvalidOperationException("A refused enrollment must never request approval."));
            Check(rejected.Seats.Length == 0 && rejected.Notices is
                [{ Provider: "Claude", CanEnroll: false }, { Provider: "Codex", CanEnroll: true }],
                "a malformed record is refused independently and can never be silently replaced");
            // The real seat is built on Windows only. Without the folder of its hold record, no hold of it could ever be released.
            if (OperatingSystem.IsWindows())
            {
                using var user = WindowsIdentity.GetCurrent();
                File.WriteAllText(file, Valid);
                // The files of an elevated account can belong to its administrators group.
                var owned = new FileSecurity();
                owned.SetOwner(user.User!);
                new FileInfo(file).SetAccessControl(owned);
                var enrolled = new DesktopProviderEnrollment(app, user.User!.Value)
                    .Load((_, _) => throw new InvalidOperationException("Opening Poe must never request approval."));
                Check(enrolled.Seats is [{ HoldDirectory: { } records } seat] && File.Exists(Path.Combine(records, seat.Seat.HoldKey.Id + ".hold.json")),
                    "an enrolled reviewer names the folder that has its hold record");
            }
        }
        finally { Directory.Delete(app, recursive: true); }
    }

    static void Check(bool value, string what)
    {
        if (!value) throw new InvalidOperationException("FAIL enrollment " + what);
        Console.WriteLine("PASS enrollment " + what);
    }
}
