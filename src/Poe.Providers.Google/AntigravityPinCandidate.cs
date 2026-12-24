using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Poe.Providers.Google;

// Operator pin tooling. The operator installs the official client on the seat machine and inspects it here; the result is a
// candidate for human review, never a pin. Nothing in this package turns a candidate into an AntigravityClientPin: the
// only effective pin is AntigravityClientPin.Pinned, compiled in and changed by a reviewed commit (google.md, Operator runbook, step 2).
//
// What a candidate establishes, from one held handle (write and delete sharing denied, which Windows enforces):
// - the exact executable path (absolute, a regular file, no link) and its length;
// - its SHA-256 and SHA-512;
// - the version the operator read with `agy --version`, reduced to exactly one version number;
// - agreement with Google's auto-updater manifest for that build (version and SHA-512), which the operator saved;
// - the Authenticode result on Windows (offline: no revocation or network retrieval), and that the signer is Google LLC.
// Any failure is a fixed refusal code; a candidate with any refusal has no pin source to paste.
public sealed partial record AntigravityPinCandidate(
    string ExecutablePath,
    long Length,
    string? Version,
    string Sha256,
    string Sha512,
    // "matched", "not-supplied", "invalid", "version-mismatch", "hash-mismatch", or "not-checked" for one supplied with an
    // executable that was never read.
    string Manifest,
    AuthenticodeResult Signature,
    DateTimeOffset InspectedUtc,
    ImmutableArray<string> Refusals)
{
    // The signer the reviewer expects on agy.exe. Google's pages do not state it; a third-party analysis reports a valid
    // signature by Google LLC (google.md, Operator runbook, step 2). A different signer is refused, and the reviewer decides.
    public const string ExpectedPublisher = "Google LLC";
    public const int MaxManifestBytes = 64 * 1024, MaxVersionOutput = 256;

    public bool ReadyForReview => Refusals.IsEmpty;

    // The exact line a reviewed change puts in AntigravityClientPin, or null while anything is refused.
    public string? PinSource() => ReadyForReview
        ? $"public static readonly AntigravityClientPin? Pinned = new(\"{Version}\", \"{Sha256}\", \"{Sha512}\");"
        : null;

    static readonly JsonSerializerOptions Output = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };

    // The candidate for the review PR. It holds no credential: a path, hashes, a version and a signer name.
    public string ToJson() => JsonSerializer.Serialize(new {
        kind = "antigravity-pin-candidate", ExecutablePath, Length, Version, Sha256, Sha512, Manifest,
        Signature = new { Signature.Status, Signature.Publisher, Signature.Thumbprint, Signature.Subject, Signature.Timestamped }, InspectedUtc, Refusals,
        ReadyForReview, PinSource = PinSource() }, Output);

    public static AntigravityPinCandidate Inspect(string executable, string versionOutput, byte[]? manifest, DateTimeOffset now) =>
        Inspect(executable, versionOutput, manifest, now, Authenticode.Verify);

    internal static AntigravityPinCandidate Inspect(string executable, string versionOutput, byte[]? manifest, DateTimeOffset now,
        Func<FileStream, string, AuthenticodeResult> verify)
    {
        ArgumentNullException.ThrowIfNull(executable);
        var refusals = ImmutableArray.CreateBuilder<string>();
        string? version = ParseVersion(versionOutput);
        if (version is null) refusals.Add("candidate.version-unreadable");
        // On Windows also a drive-letter path, so that nothing below looks for a file on the network.
        bool canonical = Path.IsPathFullyQualified(executable) && Path.GetFullPath(executable) == executable && (!OperatingSystem.IsWindows() || executable[1] == ':');
        string uncompared = manifest is null ? "not-supplied" : "not-checked";
        if (!canonical || !AntigravityClientPin.CanonicalUnlinked(executable))
        {
            refusals.Add(!canonical ? "candidate.path-not-absolute" : Linked(executable) ? "candidate.path-linked" : "candidate.unreadable");
            return new(executable, 0, version, "", "", uncompared, AuthenticodeResult.NotAvailable, now, refusals.ToImmutable());
        }
        FileStream held;
        try { held = Reused.OperatorFile.OpenRead(executable, FileShare.Read); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            refusals.Add("candidate.unreadable");
            return new(executable, 0, version, "", "", uncompared, AuthenticodeResult.NotAvailable, now, refusals.ToImmutable());
        }
        using (held)
        {
            using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var sha512 = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
            var buffer = new byte[81920];
            long length = 0;
            int read;
            while ((read = held.Read(buffer, 0, buffer.Length)) > 0) { sha256.AppendData(buffer, 0, read); sha512.AppendData(buffer, 0, read); length += read; }
            byte[] hash512 = sha512.GetHashAndReset();
            string hex256 = Convert.ToHexStringLower(sha256.GetHashAndReset()), hex512 = Convert.ToHexStringLower(hash512);
            if (length == 0) refusals.Add("candidate.empty");

            string manifestState = CheckManifest(manifest, version, hash512);
            if (manifestState != "matched") refusals.Add("candidate.manifest-" + manifestState);

            var signature = verify(held, executable);
            if (signature.Status == "not-available") refusals.Add("candidate.signature-not-available");
            else if (signature.Status != "valid") refusals.Add("candidate.signature-" + (signature.Status == "unsigned" ? "unsigned" : "invalid"));
            else if (signature.Publisher != ExpectedPublisher) refusals.Add("candidate.publisher-unexpected");

            var candidate = new AntigravityPinCandidate(executable, length, version, hex256, hex512, manifestState, signature, now, refusals.ToImmutable());
            // A candidate is only ready if it would also be a well-formed pin.
            if (candidate.ReadyForReview && !new AntigravityClientPin(version!, hex256, hex512).WellFormed())
                candidate = candidate with { Refusals = ["candidate.pin-malformed"] };
            return candidate;
        }
    }

    // A link somewhere above the file, as opposed to a folder that is missing or closed to this account.
    static bool Linked(string path)
    {
        for (string? dir = Path.GetDirectoryName(path); dir is not null; dir = Path.GetDirectoryName(dir))
            try { if (File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint)) return true; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return false;
    }

    // `agy --version` output, reduced to exactly one dotted version number. Anything longer, multi-line, or holding no
    // version or two different ones is unreadable: the operator re-runs the command rather than the tool guessing.
    internal static string? ParseVersion(string? output)
    {
        if (output is null || output.Length > MaxVersionOutput) return null;
        string text = output.Trim();
        if (text.Length == 0 || text.Contains('\n') || text.Contains('\r')) return null;
        var found = VersionToken().Matches(text).Select(m => m.Value).Distinct(StringComparer.Ordinal).ToArray();
        return found.Length == 1 ? found[0] : null;
    }

    [GeneratedRegex(@"(?<![0-9.])[0-9]{1,6}(?:\.[0-9]{1,6}){1,3}(?![0-9.])")]
    private static partial Regex VersionToken();

    // Google's auto-updater manifest (`windows_amd64.json`) as the operator saved it: an object with "version" and "sha512"
    // (hex, or base64 of the 64-byte digest). Other members are Google's and ignored; duplicates are refused.
    internal static string CheckManifest(byte[]? manifest, string? version, byte[] sha512)
    {
        if (manifest is null) return "not-supplied";
        if (manifest.Length is 0 or > MaxManifestBytes) return "invalid";
        string? manifestVersion = null, manifestHash = null;
        try
        {
            using var document = JsonDocument.Parse(manifest, new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 8 });
            if (document.RootElement.ValueKind != JsonValueKind.Object) return "invalid";
            foreach (var member in document.RootElement.EnumerateObject())
            {
                if (member.Name == "version" && member.Value.ValueKind == JsonValueKind.String) manifestVersion = member.Value.GetString();
                if (member.Name == "sha512" && member.Value.ValueKind == JsonValueKind.String) manifestHash = member.Value.GetString();
            }
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { return "invalid"; }
        byte[]? digest = Digest(manifestHash);
        if (manifestVersion is null || digest is null) return "invalid";
        if (version is null || manifestVersion.TrimStart('v') != version) return "version-mismatch";
        return CryptographicOperations.FixedTimeEquals(digest, sha512) ? "matched" : "hash-mismatch";
    }

    static byte[]? Digest(string? text)
    {
        if (text is null) return null;
        if (text.Length == 128 && text.All(char.IsAsciiHexDigit)) return Convert.FromHexString(text);
        // Exactly the canonical base64 of 64 bytes: 86 base64 characters and "==" padding, nothing else.
        if (!System.Text.RegularExpressions.Regex.IsMatch(text, @"\A[A-Za-z0-9+/]{86}==\z")) return null;
        return Convert.FromBase64String(text);
    }
}
