using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Poe.Alpha.Onboarding;

/// <summary>
/// Writes a sanitised evidence bundle: a fixed set of fields (OS, statuses, hashes, codes), every
/// free-text detail cleaned by <see cref="Sanitizer"/>, and a last scan that refuses to write if the
/// signed-in user or machine name still appears anywhere. It reads no seat profile, capture,
/// pilot.json value, certificate key or credential.
/// </summary>
public static class Evidence
{
    public const string Schema = "poe-alpha-evidence/1";

    public sealed record Bundle(string Json, string Summary);

    public static Bundle Build(IReadOnlyList<Finding> findings, CandidatePackage.Result? package, DateTimeOffset now,
        string osDescription, IReadOnlyList<string?> identities)
    {
        var list = new JsonArray();
        foreach (var f in findings)
            list.Add(new JsonObject { ["id"] = Code(f.Id), ["status"] = Code(f.Status), ["detail"] = Sanitizer.Clean(f.Detail, identities) });
        var root = new JsonObject
        {
            ["schema"] = Schema,
            ["createdUtc"] = now.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture),
            ["os"] = Sanitizer.Clean(osDescription, identities),
            ["x64"] = Environment.Is64BitOperatingSystem,
            ["findings"] = list,
            ["verdict"] = Verdict(findings),
        };
        if (package is not null)
            root["package"] = new JsonObject
            {
                ["trusted"] = package.Trusted,
                ["code"] = Code(package.Code),
                ["revision"] = CandidatePackage.IsRevision(package.Revision) ? package.Revision : null,
                ["version"] = CandidatePackage.IsVersion(package.Version) ? package.Version : null,
                ["payloadSha256"] = CandidatePackage.IsSha256(package.PayloadSha256) ? package.PayloadSha256 : null,
                ["perFileList"] = package.PerFileList,
                ["files"] = package.Files,
            };
        string json = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });

        var summary = new StringBuilder();
        summary.Append(Verdict(findings)).Append('\n');
        if (package is not null) summary.Append($"package {(package.Trusted ? "TRUSTED" : "NOT TRUSTED")} {Code(package.Code)}\n");
        foreach (var f in findings) summary.Append($"{Code(f.Status)} {Code(f.Id)} {Sanitizer.Clean(f.Detail, identities)}\n");
        string text = summary.ToString();

        foreach (var identity in identities)
            if (!string.IsNullOrWhiteSpace(identity) && identity.Length >= 2 &&
                (Contains(json, identity) || Contains(text, identity)))
                throw new InvalidOperationException("Evidence still names this user or machine; nothing was written.");
        return new(json, text);
    }

    public static string Verdict(IReadOnlyList<Finding> findings) =>
        findings.Any(f => f.Status == "FAIL") ? "FAIL: fix each FAIL line, then run again"
        : findings.Any(f => f.Status == "OWNER") ? "READY SO FAR: owner steps still open (OWNER lines)"
        : "PASS";

    /// <summary>Writes into a new folder only; refuses an existing folder so earlier evidence is never overwritten or mixed.</summary>
    public static string Write(string folder, Bundle bundle)
    {
        if (!Path.IsPathFullyQualified(folder)) throw new ArgumentException("Give a full path for the evidence folder.");
        if (Directory.Exists(folder) || File.Exists(folder)) throw new IOException("The evidence folder already exists. Choose a new one.");
        var parent = Path.GetDirectoryName(folder) ?? throw new ArgumentException("Give a full path for the evidence folder.");
        Directory.CreateDirectory(parent);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "evidence.json"), bundle.Json, new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(folder, "summary.txt"), bundle.Summary, new UTF8Encoding(false));
        return folder;
    }

    static bool Contains(string haystack, string identity) =>
        System.Text.RegularExpressions.Regex.IsMatch(haystack,
            @"(?<![A-Za-z0-9])" + System.Text.RegularExpressions.Regex.Escape(identity) + @"(?![A-Za-z0-9])",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    static string Code(string value) =>
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_') && value.Length <= 64 ? value : "invalid";
}
