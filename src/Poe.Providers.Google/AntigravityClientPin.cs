using System.Security.Cryptography;

namespace Poe.Providers.Google;

// The Antigravity client build this adapter's vector and stream rules were verified against. Version is the output of
// `agy --version` on the enrolled install; Sha256 is the hash of that agy.exe (the seat enrolment and drill capture use
// SHA-256, as for Claude and Codex); ManifestSha512 is the SHA-512 Google's official CLI auto-updater manifest publishes
// for that Windows x64 build, recorded so the file is traceable to Google's release rather than only to one machine.
public sealed record AntigravityClientPin(string Version, string Sha256, string ManifestSha512)
{
    // No pin yet. A pin is added here only after an operator has verified an install (google.md, Enrollment) and the
    // change has been reviewed. Until then no enrollment can name a verified client and the native route stays off.
    public static readonly AntigravityClientPin? Pinned = null;

    internal bool WellFormed() =>
        Version is { Length: > 0 and <= 32 } && Version.All(c => char.IsAsciiDigit(c) || c == '.') && Version[0] != '.' && Version[^1] != '.' &&
        Hex(Sha256, 64) && Hex(ManifestSha512, 128);

    static bool Hex(string? value, int length) => value is not null && value.Length == length && value.All(char.IsAsciiHexDigitLower);

    // The CLI updates itself in the background, so the file must be checked immediately before every launch: a build that
    // no longer matches refuses until an operator re-verifies and the pin is reviewed. Returns null, or a fixed code.
    public static string? CheckExecutable(string path, AntigravityClientPin? pin)
    {
        if (pin is null || !pin.WellFormed()) return "antigravity.client-not-verified";
        try
        {
            // The same handle-validated open the overnight adapter uses for operator files: a regular file, no link.
            using var stream = PoeWin.OperatorFile.OpenRead(path);
            using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var sha512 = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
            var buffer = new byte[81920];
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0) { sha256.AppendData(buffer, 0, read); sha512.AppendData(buffer, 0, read); }
            bool same = CryptographicOperations.FixedTimeEquals(Convert.FromHexString(pin.Sha256), sha256.GetHashAndReset()) &&
                CryptographicOperations.FixedTimeEquals(Convert.FromHexString(pin.ManifestSha512), sha512.GetHashAndReset());
            return same ? null : "antigravity.client-unrecognised";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return "antigravity.client-unreadable"; }
    }
}
