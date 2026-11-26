using System.Text.RegularExpressions;

namespace PoeWin;

public sealed class CredentialRefused(string message) : IOException(message);

// Credential patterns from Linux Poe spec §8 (libexec/poe-gh-priv SECRET_RE). They catch
// accidental leaks only; deliberate exfiltration (encoded or split tokens) is out of reach.
// Each token needs a left boundary so kebab-case text is not a match; an escape such as \n,
// a URL escape (%3D) or \x3d before the token counts as a boundary.
public static class SecretScan
{
    const string B = @"(?:^|[^A-Za-z0-9]|\\[nrt]|%[0-9A-Fa-f]{2}|\\x[0-9A-Fa-f]{2})";
    const string BSk = @"(?:^|[^A-Za-z0-9_-]|\\[nrt]|%[0-9A-Fa-f]{2}|\\x[0-9A-Fa-f]{2})";
    static readonly Regex Pattern = new(
        B + @"gh[pousr]_[A-Za-z0-9]{20,}" +
        "|" + B + @"github_pat_[A-Za-z0-9_]{20,}" +
        "|" + BSk + @"sk-[A-Za-z0-9_-]{20,}" +
        @"|-----BEGIN (?:[A-Z0-9]+ )*PRIVATE KEY(?: BLOCK)?-----" +
        @"|\\?""(?:access_token|refresh_token|id_token)\\?""\s*:\s*\\?""[^""\\]{20,}",
        RegexOptions.Multiline | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));

    // A regex timeout counts as a match: a scan that cannot finish never passes.
    public static bool Matches(string text)
    {
        try { return Pattern.IsMatch(text); }
        catch (RegexMatchTimeoutException) { return true; }
    }

    public static string Redact(string text)
    {
        try { return Pattern.Replace(text, "[redacted credential-like text]"); }
        catch (RegexMatchTimeoutException) { return "[review text withheld: credential scan did not finish]"; }
    }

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
            if (Matches(added)) throw new CredentialRefused("Edit refused: " + edit.Path + " adds credential-like content");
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
