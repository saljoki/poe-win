using System.Text;
using PoeWin;

// Text that an operator reads before deciding: a plan, a note on it, or the reason for a pause.
internal static class VisibleTextChecks
{
    static readonly string[] Unseen = ["\u034F", "\u115F", "\u1160", "\u17B4", "\u17B5", "\u180B", "\u180C", "\u180D", "\u180F", "\u2028", "\u2029", "\u2800", "\u3164", "\uFFA0",
        "\U00013441", "\U00013442", "\U00016FE4", "\U0001D159", "\U000E0100", "\U000E01EF", .. Enumerable.Range(0xFE00, 16).Select(c => ((char)c).ToString())];

    internal static readonly string[] Hiding = [
        .. Unseen.SelectMany(c => new[] { "Build" + c + "passed", c + "Build passed", "Build " + c + "passed", "Build passed.\n" + c + "Ship it", "Build" + c + c + c }),
        // One selector picks the emoji form of a symbol. A second one, or one on anything else, only hides.
        "\u26A0\uFE0F\uFE0F Check", "\u26A0\uFE0E\uFE0F Check", "\u26A0\n\uFE0F Check", "\u26A0 \uFE0F Check", "\u26A0\uFE00 Check", "\u26A0\U000E0100 Check", "\u845B\U000E0100",
        "Step 1\uFE0F", "Step 1\uFE0F2", "Step #\uFE0F", "a +\uFE0F b", "a |\uFE0E b", "caf\u0065\u0301\uFE0F", "\u4E2D\uFE0F", "a\u00A0\uFE0F"];

    internal static readonly string[] Ordinary = [
        "\u26A0\uFE0F Check the migration first", "\u2714\uFE0F done, \u274C not done, \u27A1\uFE0F next, \u2764\uFE0F", "Read this \u2139\uFE0F and stop\u203C\uFE0F Really\u2049\uFE0F",
        "\u2194\uFE0F \u25B6\uFE0F \u2934\uFE0F \u24C2\uFE0F \u00A9\uFE0F \u2122\uFE0F \u3030\uFE0F \u303D\uFE0F \u3297\uFE0F \U0001F6E0\uFE0F \U0001F170\uFE0F", "\u2714\uFE0E as text",
        "1\uFE0F\u20E3 Test\n2\uFE0F\u20E3 Build\n#\uFE0F\u20E3 *\uFE0F\u20E3", "\U0001F44D\U0001F3FD \U0001F1EB\U0001F1EE \U0001F642", "a < b && c > d | e ~ f ^ g `h` \u2248 \u2260",
        "مُحَمَّد يكتب الخطة", "یہ منصوبہ ٹھیک ہے۔", "שָׁלוֹם, התוכנית מוכנה", "योजना ठीक है, क्षमा कीजिए", "ที่นี่มีแผนใหม่", "先写测试，再改代码。", "テストを直す", "계획을 고친다", "계획을 고친다".Normalize(NormalizationForm.FormD),
        "ខ្មែរ", "ဗုဒ္ဓ", "Café naïve, cafe\u0301 nai\u0308ve", "Việt Nam".Normalize(NormalizationForm.FormD), "a\u00A0b 10\u202F000 a\u2009b 全\u3000角", "\tindented\n\n- list"];

    internal static void Run(Action<bool, string> check)
    {
        static string Code(string text) => string.Concat(text.EnumerateRunes().Select(r => r.IsAscii && r.Value > ' ' ? r.ToString() : $"<{r.Value:X4}>"));
        void All(string[] texts, Func<string, bool> good, string name)
        {
            string[] wrong = [.. texts.Where(t => !good(t)).Select(Code)];
            check(wrong.Length == 0, $"{name}. {wrong.Length} of {texts.Length} are wrong. {string.Join(" ", wrong.Take(8))}".TrimEnd());
        }
        All(Hiding, t => !Pipeline.PlanTextSafe(t), "a plan with characters that show nothing is refused");
        All(Ordinary, Pipeline.PlanTextSafe, "a plan with emoji, or in any language, is accepted");
        All(Hiding, t => !OperatorConsole.ValidNote(t), "a note with characters that show nothing is refused");
        All(Ordinary, OperatorConsole.ValidNote, "a note with emoji, or in any language, is accepted");

        string dir = Directory.CreateTempSubdirectory().FullName, note = Path.Combine(dir, "note"), pause = Path.Combine(dir, "hard-pause");
        try
        {
            string? Read(string text) { File.WriteAllBytes(note, ProjectFiles.Utf8.GetBytes(text)); return Pipeline.MarkerNote(note); }
            All(Hiding, t => Read(t) is null, "a recorded note with characters that show nothing is discarded");
            All(Ordinary, t => Read(t) == t.Trim(), "a recorded note with emoji, or in any language, is read as written");
            string? Reason(string text) { File.WriteAllBytes(pause, ProjectFiles.Utf8.GetBytes(text)); return new OperatorReports(dir).PauseDetails().Reason; }
            All(Hiding, t => Reason(t) == "Administrator pause: reason unavailable", "a pause reason with characters that show nothing is not shown");
            All([.. Ordinary.Where(t => !t.Any(char.IsControl))], t => Reason(t) == t, "a pause reason with emoji, or in any language, is shown");
        }
        finally { Directory.Delete(dir, true); }
    }
}
