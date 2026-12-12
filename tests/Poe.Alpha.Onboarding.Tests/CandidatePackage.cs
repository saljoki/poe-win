using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Poe.Alpha.Onboarding;

/// <summary>
/// Re-checks a candidate folder extracted by A06's <c>AlphaReleaseVerify.ps1</c> (#180) just before
/// the elevated install. Trust comes from that verifier (ZIP SHA-256, revision and version from the
/// reviewed evidence); this check adds no trust format of its own. It confirms the folder still has
/// #180's layout: <c>release.json</c> for the expected revision and version, <c>payload/PoeWin.exe</c>
/// matching <c>payloadSha256</c> and alone in <c>payload</c>, the installer scripts, and no link or
/// reparse point anywhere. If <c>release.json</c> carries a per-file <c>files</c> map, every file must be
/// listed and match. Messages are fixed text and never contain package-controlled names.
/// </summary>
public static partial class CandidatePackage
{
    public const string Manifest = "release.json";
    public const int MaxManifestBytes = 256 * 1024;
    public const int MaxFiles = 1024;
    static readonly string[] Versions = ["0.1-preview", "0.1-alpha"];
    static readonly string[] Members = ["schemaVersion", "version", "status", "revision", "runtime", "sdkVersion", "packagingPowerShell", "payloadSha256", "files"];
    static readonly string[] RequiredFiles = ["payload/PoeWin.exe", "install/Install.ps1", "install/Uninstall.ps1"];

    public sealed record Result(bool Trusted, string Code, string Detail, string? Revision, string? Version, string? PayloadSha256, bool PerFileList, int Files);

    [GeneratedRegex(@"\A[0-9a-fA-F]{64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Hex64();

    [GeneratedRegex(@"\A[0-9a-f]{64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex LowerHex64();

    [GeneratedRegex(@"\A[0-9a-f]{40}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Revision40();

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9._\-]*(?:/[A-Za-z0-9][A-Za-z0-9._\-]*)*\z", RegexOptions.CultureInvariant)]
    private static partial Regex SafePath();

    public static bool IsSha256(string? value) => value is not null && Hex64().IsMatch(value);
    public static bool IsRevision(string? value) => value is not null && Revision40().IsMatch(value);
    public static bool IsVersion(string? value) => value is not null && Versions.Contains(value, StringComparer.Ordinal);

    public static Result Verify(string folder, string expectedRevision, string expectedVersion)
    {
        if (!IsRevision(expectedRevision)) return Refuse("expected.revision", "The expected revision must be the full 40-character lowercase commit from the reviewed evidence.");
        if (!IsVersion(expectedVersion)) return Refuse("expected.version", "The expected version must be 0.1-preview or 0.1-alpha.");
        if (!Path.IsPathFullyQualified(folder)) return Refuse("package.path", "Give the full path of the folder AlphaReleaseVerify.ps1 extracted.");
        var root = new DirectoryInfo(folder);
        if (!root.Exists) return Refuse("package.missing", "The candidate folder does not exist.");
        if (IsLink(root)) return Refuse("package.link", "The candidate folder is a link. Extract again into a new folder under your profile.");

        // Inventory first: no link anywhere, bounded, exact relative names.
        var onDisk = new Dictionary<string, FileInfo>(StringComparer.Ordinal);
        var pending = new Stack<DirectoryInfo>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            foreach (var entry in pending.Pop().EnumerateFileSystemInfos())
            {
                if (IsLink(entry)) return Refuse("package.link", "The candidate folder contains a link or reparse point. Extract again into a new folder.");
                if (entry is DirectoryInfo sub) { pending.Push(sub); continue; }
                onDisk[Path.GetRelativePath(root.FullName, entry.FullName).Replace(Path.DirectorySeparatorChar, '/')] = (FileInfo)entry;
                if (onDisk.Count > MaxFiles) return Refuse("package.size", "The candidate folder holds too many files.");
            }
        }

        if (!onDisk.TryGetValue(Manifest, out var manifestInfo)) return Refuse("manifest.missing", "The folder has no release.json. Use the folder AlphaReleaseVerify.ps1 created.");
        if (manifestInfo.Length is 0 or > MaxManifestBytes) return Refuse("manifest.size", "release.json is empty or too large.");
        JsonDocument doc;
        try { doc = JsonDocument.Parse(File.ReadAllBytes(manifestInfo.FullName), new JsonDocumentOptions { AllowDuplicateProperties = false }); }
        catch (JsonException) { return Refuse("manifest.json", "release.json is not valid JSON or repeats a member."); }
        using (doc)
        {
            var m = doc.RootElement;
            if (m.ValueKind != JsonValueKind.Object) return Refuse("manifest.json", "release.json must be one JSON object.");
            foreach (var p in m.EnumerateObject())
                if (!Members.Contains(p.Name, StringComparer.Ordinal)) return Refuse("manifest.member", "release.json has a member this check does not know.");
            if (!(m.TryGetProperty("schemaVersion", out var schema) && schema.ValueKind == JsonValueKind.Number && schema.TryGetInt32(out int s) && s == 1))
                return Refuse("manifest.schema", "release.json schemaVersion must be the number 1.");
            if (Str(m, "status") != "candidate") return Refuse("manifest.status", "release.json status must be candidate.");
            if (Str(m, "runtime") != "win-x64") return Refuse("manifest.runtime", "release.json runtime must be win-x64.");
            if (Str(m, "revision") is not { } revision || !IsRevision(revision) || revision != expectedRevision)
                return Refuse("manifest.revision", "release.json is not for the expected revision. Do not install.");
            if (Str(m, "version") is not { } version || version != expectedVersion)
                return Refuse("manifest.version", "release.json is not for the expected version. Do not install.");
            if (Str(m, "payloadSha256") is not { } payloadSha || !LowerHex64().IsMatch(payloadSha))
                return Refuse("manifest.payload", "release.json payloadSha256 must be 64 lowercase hex digits.");

            foreach (var required in RequiredFiles)
                if (!onDisk.ContainsKey(required)) return Refuse("package.required", "A required candidate file (payload or installer script) is missing. Extract again.");
            if (onDisk.Keys.Any(k => k.StartsWith("payload/", StringComparison.Ordinal) && k != "payload/PoeWin.exe"))
                return Refuse("payload.extra", "The payload folder must hold only PoeWin.exe. Extract again.");
            if (Sha256File(onDisk["payload/PoeWin.exe"].FullName) != payloadSha)
                return Refuse("payload.hash", "payload/PoeWin.exe does not match release.json. Do not install; extract again from the verified ZIP.");

            bool perFile = m.TryGetProperty("files", out var files) && files.ValueKind != JsonValueKind.Null;
            if (perFile)
            {
                if (files.ValueKind != JsonValueKind.Object) return Refuse("files.format", "release.json files must map relative paths to SHA-256 values.");
                var listed = new HashSet<string>(StringComparer.Ordinal);
                var folded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var f in files.EnumerateObject())
                {
                    if (!SafePath().IsMatch(f.Name) || f.Name.Split('/').Any(part => part.Contains("..") || part.EndsWith('.')) || f.Name == Manifest)
                        return Refuse("files.path", "release.json files names an unsafe path.");
                    if (!folded.Add(f.Name)) return Refuse("files.duplicate", "release.json files lists a path twice.");
                    if (f.Value.ValueKind != JsonValueKind.String || !LowerHex64().IsMatch(f.Value.GetString()!))
                        return Refuse("files.format", "release.json files values must be 64 lowercase hex digits.");
                    listed.Add(f.Name);
                    if (!onDisk.TryGetValue(f.Name, out var info)) return Refuse("files.missing", "A file listed in release.json is missing. Extract again.");
                    if (Sha256File(info.FullName) != f.Value.GetString()) return Refuse("files.hash", "A candidate file does not match release.json. Do not install; extract again.");
                }
                if (onDisk.Keys.Any(k => k != Manifest && !listed.Contains(k)))
                    return Refuse("files.extra", "The candidate folder holds a file release.json does not list. Extract again into a new folder.");
            }
            return new(true, perFile ? "trusted" : "trusted.payload",
                perFile ? "Candidate layout, revision, version and every listed file match release.json."
                        : "Candidate layout, revision, version and payload match release.json. Installer scripts are covered by the ZIP digest AlphaReleaseVerify.ps1 checked; install from this folder at once.",
                revision, version, payloadSha, perFile, onDisk.Count);
        }
    }

    public static string Sha256File(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    /// <summary>
    /// Compares an exported certificate (.cer, DER or PEM) with the SHA-256 the owner wrote down in the
    /// creating session. The digest is over the DER bytes, the same value the Rooms host pins.
    /// </summary>
    public static (bool Match, string Code, string Detail) CheckCertificate(string path, string expectedSha256)
    {
        if (!IsSha256(expectedSha256)) return (false, "cert.expected", "The expected value must be the 64 hex digits shown in the creating session.");
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path)) return (false, "cert.missing", "Give the full path of the exported .cer file.");
        var info = new FileInfo(path);
        if (IsLink(info) || info.Length is 0 or > 64 * 1024) return (false, "cert.file", "The certificate file is a link, empty or too large. Delete it and export again.");
        byte[] der;
        try
        {
            using var cert = X509CertificateLoaderCompat(File.ReadAllBytes(path));
            der = cert.RawData;
        }
        catch (System.Security.Cryptography.CryptographicException) { return (false, "cert.format", "The file is not a single certificate. Delete it and export again."); }
        string actual = Convert.ToHexString(SHA256.HashData(der));
        return string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase)
            ? (true, "cert.match", "The exported certificate matches the value from the creating session. You may import it.")
            : (false, "cert.mismatch", "The exported certificate does NOT match the value from the creating session. Do not import it; follow the mismatch steps.");
    }

    static System.Security.Cryptography.X509Certificates.X509Certificate2 X509CertificateLoaderCompat(byte[] bytes) =>
        System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadCertificate(bytes);

    static string? Str(JsonElement m, string name) =>
        m.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    // Any reparse point (symbolic link, junction, mount point or other) is refused. .NET reports
    // Unix symbolic links with this attribute as well.
    static bool IsLink(FileSystemInfo info) => (info.Attributes & FileAttributes.ReparsePoint) != 0;

    static Result Refuse(string code, string detail) => new(false, code, detail, null, null, null, false, 0);
}
