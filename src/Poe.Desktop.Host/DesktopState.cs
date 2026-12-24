using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace PoeWin;

// Do not let a packaged process open an unpackaged database. Windows may redirect a new WAL
// to the package even when the existing database file is opened in the user's real AppData.
internal static class DesktopState
{
    const int NoPackage = 15700; // APPMODEL_ERROR_NO_PACKAGE

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern int GetCurrentPackageFamilyName(ref uint capacity, StringBuilder family);

    [DllImport("shell32.dll", ExactSpelling = true)]
    static extern int SHGetKnownFolderPath(in Guid id, uint flags, IntPtr token,
        [MarshalAs(UnmanagedType.LPWStr)] out string path);

    static string StoreRoot()
    {
        // FOLDERID_LocalAppData, KF_FLAG_FORCE_APP_DATA_REDIRECTION | KF_FLAG_CREATE.
        // Ask Windows for ApplicationData.LocalFolder, even when the package is on another drive.
        var id = new Guid("F1B32785-6FBA-4FCF-9D55-7B8E7F157091");
        if (SHGetKnownFolderPath(in id, 0x80000 | 0x8000, IntPtr.Zero, out var path) != 0)
            throw new UnauthorizedAccessException();
        return path;
    }

    internal static string Open()
    {
        var expected = typeof(DesktopState).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .SingleOrDefault(a => a.Key == "PoeStoreFamily")?.Value;
        var family = new StringBuilder(128);
        uint capacity = (uint)family.Capacity;
        int result = GetCurrentPackageFamilyName(ref capacity, family);
        return Open(expected, result, family.ToString(),
            () => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), StoreRoot);
    }

    internal static string Open(string? expected, int result, string actual, Func<string> zipRoot, Func<string> storeRoot)
    {
        string root;
        if (expected is null && result == NoPackage && actual.Length == 0)
            root = zipRoot();
        else if (result == 0 && expected == actual &&
                 Regex.IsMatch(actual, @"\A[A-Za-z0-9.-]{3,50}_[a-z0-9]{13}\z"))
        {
            root = storeRoot();
            var suffix = Path.Combine("Packages", actual, "LocalState");
            if (!Path.TrimEndingDirectorySeparator(root).EndsWith(Path.DirectorySeparatorChar + suffix,
                    StringComparison.OrdinalIgnoreCase))
                throw new UnauthorizedAccessException();
        }
        else throw new UnauthorizedAccessException();

        if (!Path.IsPathFullyQualified(root) || root.StartsWith(@"\\", StringComparison.Ordinal))
            throw new UnauthorizedAccessException();
        // Keep the existing protected DACL and reparse checks below the OS-managed parent.
        return DesktopSession.PrivateChild(root, "PoeDesktop");
    }
}
