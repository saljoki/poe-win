using System.Security.Cryptography;

namespace Poe.Providers.Google;

// The Antigravity client build this adapter's vector and stream rules were verified against. Version is the output of
// `agy --version` on the enrolled install; Sha256 is the hash of that agy.exe (the seat enrolment and drill capture use
// SHA-256, as for Claude and Codex); ManifestSha512 is the SHA-512 Google's official CLI auto-updater manifest publishes
// for that Windows x64 build, recorded so the file is traceable to Google's release rather than only to one machine.
public sealed record AntigravityClientPin(string Version, string Sha256, string ManifestSha512)
{
    // No pin yet. A pin is added here only after an operator has verified an install (google.md, Operator runbook, step 2) and the
    // change has been reviewed. Until then no enrollment can name a verified client and the native route stays off.
    public static readonly AntigravityClientPin? Pinned = null;

    internal bool WellFormed() =>
        Version is { Length: > 0 and <= 32 } && Version.All(c => char.IsAsciiDigit(c) || c == '.') && Version[0] != '.' && Version[^1] != '.' &&
        Hex(Sha256, 64) && Hex(ManifestSha512, 128);

    static bool Hex(string? value, int length) => value is not null && value.Length == length && value.All(char.IsAsciiHexDigitLower);

    // The CLI updates itself in the background, so the file must be checked immediately before every launch: a build that
    // no longer matches refuses until an operator re-verifies and the pin is reviewed. Returns null, or a fixed code.
    public static string? CheckExecutable(string path) => CheckExecutable(path, Pinned);

    // Offline checks only, against a synthetic pin. C27 and operators use the overload above (the compiled-in pin).
    internal static string? CheckExecutable(string path, AntigravityClientPin? pin)
    {
        using var held = Hold(path, pin, out var refusal);
        return refusal;
    }

    // Opens the executable, checks it against the pin and returns the open handle, or null with a refusal code. The handle
    // denies write and delete sharing, which Windows enforces, so the checked file cannot be replaced while it is held.
    internal static FileStream? Hold(string path, AntigravityClientPin? pin, out string? refusal) => Hold(path, pin, out refusal, null);

    // afterOpen runs once the file is open and before the route to it is re-checked: an offline-check seam that changes the
    // path's ancestors at exactly that moment. Production callers pass null.
    internal static FileStream? Hold(string path, AntigravityClientPin? pin, out string? refusal, Action? afterOpen)
    {
        refusal = "antigravity.client-not-verified";
        if (pin is null || !pin.WellFormed()) return null;
        // The exact file to hash and launch: fully qualified, canonical and reached through no link, so the path cannot
        // name a different file later (relative to another directory, or through a retargeted junction or symlink).
        refusal = "antigravity.client-path";
        if (!CanonicalUnlinked(path)) return null;
        FileStream? stream = null;
        try
        {
            // The same handle-validated open the overnight adapter uses for operator files: a regular file, no link.
            stream = Reused.OperatorFile.OpenRead(path, FileShare.Read);
            afterOpen?.Invoke();
            using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var sha512 = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
            var buffer = new byte[81920];
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0) { sha256.AppendData(buffer, 0, read); sha512.AppendData(buffer, 0, read); }
            bool same = CryptographicOperations.FixedTimeEquals(Convert.FromHexString(pin.Sha256), sha256.GetHashAndReset()) &&
                CryptographicOperations.FixedTimeEquals(Convert.FromHexString(pin.ManifestSha512), sha512.GetHashAndReset());
            if (!same) { refusal = "antigravity.client-unrecognised"; stream.Dispose(); return null; }
            // The handle is open: re-check the route to it, so a link swapped in while the file was opened is caught.
            if (!CanonicalUnlinked(path)) { refusal = "antigravity.client-path"; stream.Dispose(); return null; }
            refusal = null;
            return stream;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            stream?.Dispose();
            refusal = "antigravity.client-unreadable";
            return null;
        }
    }

    // Fully qualified (a drive-letter path on Windows), equal to its canonical form, and every ancestor a plain directory:
    // no reparse point (junction, symlink, mount) anywhere above the file. The file itself is checked by OperatorFile.
    internal static bool CanonicalUnlinked(string path)
    {
        try
        {
            if (!Path.IsPathFullyQualified(path) || Path.GetFullPath(path) != path || Path.EndsInDirectorySeparator(path)) return false;
            if (OperatingSystem.IsWindows() && (path.Length < 4 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\')) return false;
            for (var dir = new DirectoryInfo(Path.GetDirectoryName(path)!); dir != null; dir = dir.Parent)
                if ((File.GetAttributes(dir.FullName) & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != FileAttributes.Directory)
                    return false;
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }
    }
}
