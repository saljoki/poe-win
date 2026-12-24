using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Poe.GitHub.Identity;

// Screens the text an agent wants published and the text GitHub hands back. It catches accidental leaks; a model that
// encodes a secret on purpose is out of its reach, as for the other credential scans in this repository.
internal static class TextRules
{
    // What one agent may write, another can read whole, with the marker that Mark puts under it.
    internal const int MaxTitle = 256, MaxText = 32 * 1024, MaxInbound = MaxText + 64;
    const string MarkerName = "poe-gh-op";
    internal const string Withheld = "[withheld: credential-like text]";

    // GitHub tokens may hold '_', '.' and '-' after the prefix: installation tokens are ghs_APPID_JWT now.
    static readonly Regex Credential = new(
        @"gh[pousr]_[A-Za-z0-9_.-]{16,}|github_pat_[A-Za-z0-9_]{16,}|glpat-[A-Za-z0-9_-]{16,}|xox[abprs]-[A-Za-z0-9-]{10,}|npm_[A-Za-z0-9]{20,}" +
        @"|(?:^|[^A-Za-z0-9_-])sk-[A-Za-z0-9_-]{16,}|(?:^|[^A-Za-z0-9])(?:xai-[A-Za-z0-9_-]{20,}|AIza[A-Za-z0-9_-]{30,}|A(?:KIA|SIA)[A-Z0-9]{16})" +
        @"|eyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}|-----BEGIN [A-Z0-9 ]*PRIVATE KEY|(?i:bearer)\s+[A-Za-z0-9._~+/=-]{16,}" +
        @"|[A-Za-z][A-Za-z0-9+.-]*://[^/\s:@]*:[^/\s@]+@" +
        @"|(?i:(?:access|refresh|id|auth)[_-]?token|client[_-]?secret|(?:private|api)[_-]?key|password)[""']?\s*[:=]\s*[""']?[A-Za-z0-9._/+~=-]{16,}",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public static string Marker(string operationId) => "<!-- " + MarkerName + ":" + operationId + " -->";
    public static string Mark(string text, string operationId) => (text.Length == 0 ? "" : text + "\n\n") + Marker(operationId);
    // At the very end, so quoting an old comment inside a new one does not make it look like the old write.
    public static bool Marked(string body, string operationId) => body.TrimEnd().EndsWith(Marker(operationId), StringComparison.Ordinal);

    public static string Title(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > MaxTitle || text.Contains('\n') || text.Contains('\t')) throw new Refusal(Codes.RequestInvalid);
        return Outbound(text);
    }

    public static string Body(string? text, bool required)
    {
        if (text is null || text.Length > MaxText || required && string.IsNullOrWhiteSpace(text)) throw new Refusal(Codes.RequestInvalid);
        return Outbound(text.Replace("\r\n", "\n"));
    }

    static string Outbound(string text)
    {
        // Invisible characters could show a reader something other than what was approved or reviewed.
        if (text.EnumerateRunes().Any(Hidden) || !Whole(text)) throw new Refusal(Codes.RequestInvalid);
        if (LooksSecret(text)) throw new Refusal(Codes.TextCredential);
        // Reconciliation finds a lost write by its marker, so no text may carry one of its own.
        if (text.Contains(MarkerName, StringComparison.OrdinalIgnoreCase)) throw new Refusal(Codes.TextMarker);
        return text;
    }

    // Untrusted text for a reader: bounded, printable, and withheld altogether when it looks like it holds a credential.
    // Sets cut when the reader does not get all of it, and otherwise leaves it alone.
    public static string Inbound(string? text, ref bool cut)
    {
        if (string.IsNullOrEmpty(text)) return "";
        if (LooksSecret(text)) return Withheld;
        var clean = new StringBuilder(Math.Min(text.Length, MaxInbound));
        foreach (var rune in text.EnumerateRunes())
        {
            if (Hidden(rune)) continue;
            if (clean.Length + rune.Utf16SequenceLength > MaxInbound) { cut = true; break; }
            clean.Append(rune.ToString());
        }
        return clean.ToString();
    }

    public static bool LooksSecret(string text) =>
        Credential.IsMatch(text) || Credential.IsMatch(string.Concat(text.EnumerateRunes().Where(r => !Hidden(r)).Select(r => r.ToString())));

    // The zero-width joiner stays: emoji are built with it.
    static bool Hidden(Rune rune) => rune.Value is not ('\n' or '\t' or 0x200D) && Rune.GetUnicodeCategory(rune) is
        UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned;

    static readonly UTF8Encoding Strict = new(false, true);
    static bool Whole(string text)
    {
        try { Strict.GetByteCount(text); return true; }
        catch (EncoderFallbackException) { return false; }      // half a surrogate pair
    }
}
