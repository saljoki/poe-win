using System.Text;
using System.Text.RegularExpressions;

namespace Poe.Alpha.Onboarding;

/// <summary>
/// Cleans free text before it enters evidence. Evidence is built from a fixed list of fields; this
/// is the second line for the few free-text details (exception messages, paths). It removes
/// e-mail addresses, the signed-in user and machine names, user-profile paths, bearer and
/// key-like tokens, secret-named assignments, URL query strings and control or bidi characters,
/// then bounds the length. Bare 40- or 64-digit hex values (commit IDs, SHA-256 digests) stay,
/// because evidence needs them; a secret that is exactly such a value is not recognised.
/// </summary>
public static partial class Sanitizer
{
    public const int MaxLength = 240;

    [GeneratedRegex(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}", RegexOptions.CultureInvariant)]
    private static partial Regex Email();

    [GeneratedRegex(@"(?i)(?<![A-Za-z0-9])(?:[A-Z]:)?[\\/](?:Users|home|Documents and Settings)[\\/][^\\/\s""']+", RegexOptions.CultureInvariant)]
    private static partial Regex Profile();

    [GeneratedRegex(@"(?i)\bbearer\s+[A-Za-z0-9._~+/\-]+=*", RegexOptions.CultureInvariant)]
    private static partial Regex Bearer();

    [GeneratedRegex(@"(?i)\b(password|passwd|pwd|secret|token|api[_-]?key|access[_-]?key|client[_-]?secret|cookie|authorization|credential)s?\s*[:=]\s*(""[^""]*""|'[^']*'|\S+)", RegexOptions.CultureInvariant)]
    private static partial Regex Assignment();

    [GeneratedRegex(@"\b(?:sk-[A-Za-z0-9_\-]{8,}|eyJ[A-Za-z0-9_\-]{4,}\.[A-Za-z0-9_\-]{4,}\.?[A-Za-z0-9_\-]*|gh[pousr]_[A-Za-z0-9_.\-]{16,}|AIza[0-9A-Za-z_\-]{20,}|xox[abpr]-[A-Za-z0-9\-]{8,})", RegexOptions.CultureInvariant)]
    private static partial Regex KnownToken();

    [GeneratedRegex(@"[A-Za-z0-9+/_\-]{32,}={0,2}", RegexOptions.CultureInvariant)]
    private static partial Regex LongRun();

    [GeneratedRegex(@"\A(?:[0-9a-fA-F]{40}|[0-9a-fA-F]{64})\z", RegexOptions.CultureInvariant)]
    private static partial Regex Digest();

    [GeneratedRegex(@"(https?://[^\s?#]+)[?#]\S*", RegexOptions.CultureInvariant)]
    private static partial Regex Query();

    public static string Clean(string? text, IEnumerable<string?>? identities = null)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var sb = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            bool control = category is System.Globalization.UnicodeCategory.Control or System.Globalization.UnicodeCategory.Format
                or System.Globalization.UnicodeCategory.Surrogate or System.Globalization.UnicodeCategory.PrivateUse
                or System.Globalization.UnicodeCategory.LineSeparator or System.Globalization.UnicodeCategory.ParagraphSeparator;
            sb.Append(control ? " " : rune.ToString());
        }
        string s = sb.ToString();
        s = Query().Replace(s, "$1?<query>");
        s = Bearer().Replace(s, "Bearer <redacted>");
        s = Assignment().Replace(s, m => m.Groups[1].Value + "=<redacted>");
        s = KnownToken().Replace(s, "<token>");
        s = Email().Replace(s, "<email>");
        s = Profile().Replace(s, m => m.Value[..(m.Value.Length - m.Value.Split('\\', '/')[^1].Length)] + "<user>");
        foreach (var identity in identities ?? [])
        {
            if (string.IsNullOrWhiteSpace(identity) || identity.Length < 2) continue;
            s = Regex.Replace(s, @"(?<![A-Za-z0-9])" + Regex.Escape(identity) + @"(?![A-Za-z0-9])", "<name>",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }
        s = LongRun().Replace(s, m => Digest().IsMatch(m.Value) ? m.Value : "<redacted>");
        if (s.Length > MaxLength) s = s[..MaxLength] + "...";
        return s;
    }
}
