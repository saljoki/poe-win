using System.Text.RegularExpressions;

namespace PoeWin;

public sealed class CredentialRefused(string message) : IOException(message);

// Credential patterns from Linux Poe spec §8 and the Rooms provider contract. They catch
// accidental leaks only; deliberate exfiltration (encoded or split tokens) is out of reach.
// Each token needs a left boundary so kebab-case text is not a match; an escape such as \n,
// a URL escape (%3D) or \x3d before the token counts as a boundary. GitHub tokens may hold _, . and -
// after the prefix: app installation tokens, including the Actions one, are ghs_APPID_JWT since 2026.
public static class SecretScan
{
    const string B = @"(?:^|[^A-Za-z0-9]|\\[nrt]|%[0-9A-Fa-f]{2}|\\x[0-9A-Fa-f]{2})";
    const string BSk = @"(?:^|[^A-Za-z0-9_-]|\\[nrt]|%[0-9A-Fa-f]{2}|\\x[0-9A-Fa-f]{2})";
    static readonly Regex Pattern = new(
        B + @"gh[pousr]_[A-Za-z0-9_.-]{20,}" +
        "|" + B + @"github_pat_[A-Za-z0-9_]{20,}" +
        "|" + BSk + @"sk-[A-Za-z0-9_-]{20,}" +
        "|" + B + @"(?:xai-[A-Za-z0-9_-]{20,}|AIza[A-Za-z0-9_-]{35})" +
        @"|-----BEGIN (?:[A-Z0-9]+ )*PRIVATE KEY(?: BLOCK)?-----" +
        @"|\\?""(?:access_token|refresh_token|id_token)\\?""\s*:\s*\\?""[^""\\]{20,}",
        RegexOptions.CultureInvariant | RegexOptions.Compiled, TimeSpan.FromSeconds(2));

    public enum Result { Clean, Match, Unfinished }

    // Scanned line by line, like Linux grep, so a match never spans lines.
    public static Result Scan(string text)
    {
        try
        {
            foreach (string line in Lines(text))
                if (Pattern.IsMatch(line)) return Result.Match;
            return Result.Clean;
        }
        catch (RegexMatchTimeoutException) { return Result.Unfinished; }
    }
    // A scan that cannot finish never passes.
    public static bool Matches(string text) => Scan(text) != Result.Clean;

    // Linux refuses a whole comment on any match: redacting only the matched span would
    // still publish, for example, the body of a private key after its header.
    public static string Withhold(string reviewText, string verdict) => Matches(reviewText)
        ? "Review text withheld because it contained credential-like text. Verdict: " + verdict + "."
        : reviewText;

    // Scans only what an edit adds: whole new files, and lines that a changed file did not
    // already contain. Refusals name the file, never the match, and withhold a path whose own
    // name looks like a credential.
    public static void Check(Snapshot parent, Edit[] edits)
    {
        foreach (var edit in edits)
        {
            if (Matches(edit.Path)) throw new CredentialRefused("Edit refused: a path name looks like a credential");
            if (edit.Content == null) continue;
            var existing = parent.Files.TryGetValue(edit.Path, out var old)
                ? new HashSet<string>(NativeLines(old), StringComparer.Ordinal) : [];
            string added = string.Join("\n", Lines(edit.Content).Where(line => !existing.Contains(line)));
            switch (Scan(added))
            {
                case Result.Match: throw new CredentialRefused("Edit refused: " + edit.Path + " adds credential-like content");
                case Result.Unfinished: throw new CredentialRefused("Edit refused: the credential scan of " + edit.Path + " did not finish; split very long lines");
            }
        }
    }

    static IEnumerable<string> NativeLines(Source file)
    {
        string text;
        try { text = ProjectFiles.Utf8.GetString(file.Bytes); }
        catch (System.Text.DecoderFallbackException) { return []; }
        return Lines(text);
    }
    static string[] Lines(string text) => text.Replace("\r\n", "\n").Split('\n');
}
