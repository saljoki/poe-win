using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Poe.Alpha.Onboarding;

/// <summary>
/// Verifies a Poe Windows package folder against its <c>SHA256SUMS</c> file and the SHA-256 of
/// that file, which the owner copies from the trusted release page (never from the package itself).
/// Fails closed: an unknown line, a duplicate or unsafe path, a link, a missing, extra or changed
/// file, a framework-dependent payload or an unconfirmed package identity all refuse.
/// </summary>
public static partial class PackageSums
{
    public const string SumsFile = "SHA256SUMS";
    public const int MaxSumsBytes = 64 * 1024;
    public const int MaxEntries = 512;

    public sealed record Result(bool Trusted, string Code, string Detail, string? SumsSha256, int Files);

    [GeneratedRegex(@"\A([0-9a-f]{64}) [ *]([A-Za-z0-9][A-Za-z0-9._\-]*(?:/[A-Za-z0-9][A-Za-z0-9._\-]*)*)\z", RegexOptions.CultureInvariant)]
    private static partial Regex Line();

    [GeneratedRegex(@"\A[0-9a-fA-F]{64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Hex64();

    public static bool IsSha256(string? value) => value is not null && Hex64().IsMatch(value);

    public static Result Verify(string folder, string? expectedSumsSha256)
    {
        if (!Path.IsPathFullyQualified(folder)) return Refuse("package.path", "Give the full path of the unpacked package folder.");
        var root = new DirectoryInfo(folder);
        if (!root.Exists) return Refuse("package.missing", "The package folder does not exist.");
        if (IsLink(root)) return Refuse("package.link", "The package folder is a link. Unpack the package into an ordinary folder.");
        var sumsInfo = new FileInfo(Path.Combine(root.FullName, SumsFile));
        if (!sumsInfo.Exists) return Refuse("sums.missing", "The package has no SHA256SUMS file. Use a package from the trusted release page.");
        if (IsLink(sumsInfo)) return Refuse("sums.link", "SHA256SUMS is a link.");
        if (sumsInfo.Length is 0 or > MaxSumsBytes) return Refuse("sums.size", "SHA256SUMS is empty or too large.");
        byte[] sumsBytes = File.ReadAllBytes(sumsInfo.FullName);
        string sumsHash = Convert.ToHexString(SHA256.HashData(sumsBytes)).ToLowerInvariant();

        string text;
        try { text = new UTF8Encoding(false, true).GetString(sumsBytes); }
        catch (DecoderFallbackException) { return Refuse("sums.encoding", "SHA256SUMS is not valid UTF-8."); }
        if (text.Length > 0 && text[0] == '\uFEFF') return Refuse("sums.encoding", "SHA256SUMS starts with a byte-order mark.");

        var lines = text.Split('\n');
        if (lines[^1].Length != 0) return Refuse("sums.format", "SHA256SUMS must end with a newline.");
        var entries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < lines.Length - 1; i++)
        {
            var match = Line().Match(lines[i]);
            if (!match.Success) return Refuse("sums.format", $"SHA256SUMS line {i + 1} is not '<64 lowercase hex>  <relative path>'.");
            string path = match.Groups[2].Value;
            if (path.Split('/').Any(part => part is "." or ".." || part.EndsWith('.') || part.Contains("..")))
                return Refuse("sums.path", $"SHA256SUMS line {i + 1} names an unsafe path.");
            if (string.Equals(path, SumsFile, StringComparison.OrdinalIgnoreCase))
                return Refuse("sums.path", "SHA256SUMS lists itself.");
            if (!entries.TryAdd(path, match.Groups[1].Value)) return Refuse("sums.duplicate", $"SHA256SUMS lists {path} twice.");
            if (entries.Count > MaxEntries) return Refuse("sums.size", "SHA256SUMS lists too many files.");
        }
        var listed = new HashSet<string>(entries.Keys, StringComparer.Ordinal);
        if (!listed.Contains("PoeWin.exe")) return Refuse("payload.exe", "The package has no PoeWin.exe.");
        foreach (var refused in new[] { "PoeWin.dll", "PoeWin.runtimeconfig.json" })
            if (entries.ContainsKey(refused) || File.Exists(Path.Combine(root.FullName, refused)))
                return Refuse("payload.framework", "Framework-dependent payload refused. The installer accepts only the single-file PoeWin.exe.");

        // Every file on disk must be listed with its exact name, and nothing on disk may be a link.
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Stack<DirectoryInfo>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var dir = pending.Pop();
            foreach (var entry in dir.EnumerateFileSystemInfos())
            {
                if (IsLink(entry)) return Refuse("package.link", $"{Relative(root, entry)} is a link.");
                if (entry is DirectoryInfo sub) { pending.Push(sub); continue; }
                string rel = Relative(root, entry);
                if (string.Equals(rel, SumsFile, StringComparison.Ordinal)) continue;
                if (!listed.Contains(rel)) return Refuse("package.extra", $"{rel} is not listed in SHA256SUMS.");
                seen.Add(rel); // bounded: every file on disk is one of at most MaxEntries listed files
            }
        }
        foreach (var (path, expected) in entries)
        {
            if (!seen.Contains(path)) return Refuse("package.missing-file", $"{path} is listed but missing.");
            string actual = Sha256File(Path.Combine(root.FullName, path.Replace('/', Path.DirectorySeparatorChar)));
            if (!string.Equals(actual, expected, StringComparison.Ordinal))
                return Refuse("package.hash", $"{path} does not match SHA256SUMS. Delete the package and download it again.");
        }

        if (expectedSumsSha256 is null)
            return new(false, "identity.unconfirmed",
                "Files match SHA256SUMS, but the package identity is unconfirmed. Copy the SHA256SUMS hash from the trusted release page and rerun with it.",
                sumsHash, entries.Count);
        if (!IsSha256(expectedSumsSha256)) return Refuse("identity.format", "The expected SHA256SUMS hash must be 64 hex digits.", sumsHash);
        if (!string.Equals(sumsHash, expectedSumsSha256, StringComparison.OrdinalIgnoreCase))
            return Refuse("identity.mismatch", "SHA256SUMS does not match the hash on the trusted release page. Do not install this package.", sumsHash);
        return new(true, "trusted", "Package identity confirmed and every file matches.", sumsHash, entries.Count);
    }

    public static string Sha256File(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    // Any reparse point (symbolic link, junction, mount point or other) is refused. .NET reports
    // Unix symbolic links with this attribute as well.
    static bool IsLink(FileSystemInfo info) => (info.Attributes & FileAttributes.ReparsePoint) != 0;

    static string Relative(DirectoryInfo root, FileSystemInfo entry) =>
        Path.GetRelativePath(root.FullName, entry.FullName).Replace(Path.DirectorySeparatorChar, '/');

    static Result Refuse(string code, string detail, string? sums = null) => new(false, code, detail, sums, 0);
}
