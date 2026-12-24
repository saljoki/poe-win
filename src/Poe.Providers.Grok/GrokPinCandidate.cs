using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Poe.Providers.Grok;

// Operator pin tooling. The operator installs Grok Build with xAI's official installer on the seat machine and inspects
// the installed grok.exe here; the result is a candidate for human review, never a pin. Nothing in this package turns a
// candidate into a GrokClientPin: the only effective pin is GrokClientPin.Pinned, changed by a reviewed commit.
//
// What a candidate establishes, from one held handle (write and delete sharing denied, which Windows enforces):
// - the exact executable path (absolute, a regular file, no link) and its length, and its SHA-256;
// - the version the operator read with `grok version`, reduced to exactly one x.y.z;
// - the model the operator saw the client report, in the pin's model shape;
// - optionally, agreement with the SHA-256 xAI publishes beside the build (the installer's `.sha256` file);
// - the Authenticode result on Windows (offline), and that the signer is X Corp., the one signer xAI's own Windows
//   installer accepts (https://x.ai/cli/unified/install.ps1: 'C=US, ST=Texas, L=Bastrop, O=X Corp., CN=X Corp.').
public sealed partial record GrokPinCandidate(
    string ExecutablePath,
    long Length,
    string? Version,
    string? Model,
    string Sha256,
    // "matched", "not-supplied", "invalid", "hash-mismatch", or "not-checked" for one supplied with an executable that was never read.
    string PublishedSha256,
    GrokAuthenticodeResult Signature,
    DateTimeOffset InspectedUtc,
    ImmutableArray<string> Refusals)
{
    public const string ExpectedPublisher = "X Corp.";
    // install.ps1 $acceptedSigners 'C=US, ST=Texas, L=Bastrop, O=X Corp., CN=X Corp.', as a sorted set (GrokAuthenticode.RdnSet).
    public const string ExpectedSigner = "C=US, CN=X Corp., L=Bastrop, O=X Corp., ST=Texas";
    public const int MaxVersionOutput = 256, MaxPublishedBytes = 1024;

    public bool ReadyForReview => Refusals.IsEmpty;

    // The exact line a reviewed change puts in GrokClientPin, or null while anything is refused.
    public string? PinSource() => ReadyForReview ? $"public static readonly GrokClientPin? Pinned = new(\"{Version}\", \"{Sha256}\", \"{Model}\");" : null;

    static readonly JsonSerializerOptions Output = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };

    public string ToJson() => JsonSerializer.Serialize(new {
        kind = "grok-pin-candidate", ExecutablePath, Length, Version, Model, Sha256, PublishedSha256,
        Signature = new { Signature.Status, Signature.Publisher, Signature.Thumbprint, Signature.Subject, Signature.Timestamped }, InspectedUtc, Refusals,
        ReadyForReview, PinSource = PinSource() }, Output);

    public static GrokPinCandidate Inspect(string executable, string versionOutput, string reportedModel, byte[]? publishedSha256, DateTimeOffset now) =>
        Inspect(executable, versionOutput, reportedModel, publishedSha256, now, GrokAuthenticode.Verify);

    internal static GrokPinCandidate Inspect(string executable, string versionOutput, string reportedModel, byte[]? publishedSha256, DateTimeOffset now,
        Func<FileStream, string, GrokAuthenticodeResult> verify)
    {
        ArgumentNullException.ThrowIfNull(executable);
        var refusals = ImmutableArray.CreateBuilder<string>();
        string? version = ParseVersion(versionOutput);
        if (version is null) refusals.Add("candidate.version-unreadable");
        string? model = reportedModel is { } m && ModelShape().IsMatch(m) ? m : null;
        if (model is null) refusals.Add("candidate.model-unreadable");
        // On Windows also a drive-letter path, so that nothing below looks for a file on the network.
        bool canonical = Path.IsPathFullyQualified(executable) && Path.GetFullPath(executable) == executable && (!OperatingSystem.IsWindows() || executable[1] == ':');
        string uncompared = publishedSha256 is null ? "not-supplied" : "not-checked";
        if (!canonical || !GrokClientPin.CanonicalUnlinked(executable))
        {
            refusals.Add(!canonical ? "candidate.path-not-absolute" : Linked(executable) ? "candidate.path-linked" : "candidate.unreadable");
            return new(executable, 0, version, model, "", uncompared, GrokAuthenticodeResult.NotAvailable, now, refusals.ToImmutable());
        }
        FileStream held;
        try { held = Reused.OperatorFile.OpenRead(executable, FileShare.Read); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            refusals.Add("candidate.unreadable");
            return new(executable, 0, version, model, "", uncompared, GrokAuthenticodeResult.NotAvailable, now, refusals.ToImmutable());
        }
        using (held)
        {
            using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[81920];
            long length = 0;
            int read;
            while ((read = held.Read(buffer, 0, buffer.Length)) > 0) { sha256.AppendData(buffer, 0, read); length += read; }
            byte[] hash = sha256.GetHashAndReset();
            if (length == 0) refusals.Add("candidate.empty");

            string published = CheckPublished(publishedSha256, hash);
            if (published is "invalid" or "hash-mismatch") refusals.Add("candidate.published-" + published);

            var signature = verify(held, executable);
            if (signature.Status == "not-available") refusals.Add("candidate.signature-not-available");
            else if (signature.Status != "valid") refusals.Add("candidate.signature-" + (signature.Status == "unsigned" ? "unsigned" : "invalid"));
            else if (signature.Publisher != ExpectedPublisher) refusals.Add("candidate.publisher-unexpected");
            // As xAI's installer requires (Get-SignatureRefusal): the signature is timestamped and the signer's whole
            // distinguished name, as a set, is exactly the accepted signer. Both read from the same verification.
            else if (!signature.Timestamped) refusals.Add("candidate.signature-not-timestamped");
            else if (signature.Subject != ExpectedSigner) refusals.Add("candidate.signer-unexpected");

            string hex = Convert.ToHexStringLower(hash);
            var candidate = new GrokPinCandidate(executable, length, version, model, hex, published, signature, now, refusals.ToImmutable());
            if (candidate.ReadyForReview && !new GrokClientPin(version!, hex, model!).WellFormed())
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

    // `grok version` output, reduced to exactly one x.y.z (the pin's version shape). Anything longer than a few lines, or
    // holding no version or two different ones, is unreadable: the operator re-runs the command rather than the tool guessing.
    internal static string? ParseVersion(string? output)
    {
        if (output is null || output.Length > MaxVersionOutput) return null;
        var found = VersionToken().Matches(output).Select(m => m.Value).Distinct(StringComparer.Ordinal).ToArray();
        return found.Length == 1 ? found[0] : null;
    }

    // The published `.sha256` file: a 64-hex digest, optionally followed by whitespace and a file name. It is optional
    // because the installer may hash the compressed download rather than the installed file; a supplied one must match.
    internal static string CheckPublished(byte[]? published, byte[] sha256)
    {
        if (published is null) return "not-supplied";
        if (published.Length is 0 or > MaxPublishedBytes) return "invalid";
        string text;
        try { text = new System.Text.UTF8Encoding(false, true).GetString(published).Trim(); }
        catch (System.Text.DecoderFallbackException) { return "invalid"; }
        string digest = text.Split((char[])[' ', '\t', '\r', '\n'], 2)[0];
        if (digest.Length != 64 || !digest.All(char.IsAsciiHexDigit)) return "invalid";
        return CryptographicOperations.FixedTimeEquals(Convert.FromHexString(digest), sha256) ? "matched" : "hash-mismatch";
    }

    [GeneratedRegex(@"(?<![0-9.])[0-9]{1,6}\.[0-9]{1,6}\.[0-9]{1,6}(?![0-9.])")] private static partial Regex VersionToken();
    [GeneratedRegex(@"\A[a-z0-9][a-z0-9.\-]{0,63}\z")] private static partial Regex ModelShape();
}
