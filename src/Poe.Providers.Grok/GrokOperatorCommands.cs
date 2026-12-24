using System.Collections;
using System.Globalization;
using System.Text;

namespace Poe.Providers.Grok;

// The operator's read-only commands (grok.md, Operator runbook). PoeWin.exe mounts them as `rooms-provider grok`, and the
// test project runs this same code from a checkout. They never start the CLI, open a credential or change a file.
// Exit codes: 0 done, 1 refused or failed, 2 wrong arguments, in which case nothing has been read.
// Poe.Providers.Google has the same shape for Antigravity: change the two together.
public static class GrokOperatorCommands
{
    public const string Usage = """
        Usage: PoeWin rooms-provider grok pin-candidate <grok.exe> <version-output.txt> <reported model> [<published .sha256>]
               PoeWin rooms-provider grok enrollment-check <seat profile directory>
               PoeWin rooms-provider grok draft-record <seat profile directory> <plan> <login method>
                   <extra usage credits true|false> <auto top-up true|false> <prepaid balance in cents> <monthly limit in cents|unset>
               PoeWin rooms-provider grok record-sha256 <enrollment record>
        """;

    // Far more than GrokPinCandidate.MaxVersionOutput characters take in any encoding a redirect writes.
    const int MaxVersionBytes = 4096;

    public static int Run(string[] args, TextWriter output, TextWriter error) =>
        Run(args, output, error, GrokClientPin.Pinned, GrokApprovals.Current, GrokAuthenticode.Verify,
            Environment.GetEnvironmentVariables(), Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    // For the offline checks: a synthetic pin, approvals, signature and account. The exe reaches only the overload above.
    internal static int Run(string[] args, TextWriter output, TextWriter error, GrokClientPin? pin, GrokApprovals approvals,
        Func<FileStream, string, GrokAuthenticodeResult> verify, IDictionary environment, string profile)
    {
        string reading = "";
        try
        {
            switch (args)
            {
                case ["pin-candidate", var exe, var versionFile, var model, .. { Length: <= 1 } rest]:
                    reading = "the version output";
                    string version = Text(Read(versionFile, MaxVersionBytes));
                    reading = "the published .sha256";
                    byte[]? published = rest is [var digest] ? Read(digest, GrokPinCandidate.MaxPublishedBytes) : null;
                    reading = "grok.exe";
                    var candidate = GrokPinCandidate.Inspect(exe, version, model, published, DateTimeOffset.UtcNow, verify);
                    Print(candidate.ToJson());
                    return candidate.ReadyForReview ? 0 : 1;

                case ["enrollment-check", var home]:
                    if (Check(home) is not { } check) return 1;
                    Print(check.ToJson());
                    return check.NoFailures ? 0 : 1;

                case ["draft-record", var home, var plan, var login, var extra, var topUp, var balance, var limit]
                    when bool.TryParse(extra, out bool extraOn) && bool.TryParse(topUp, out bool topUpOn) &&
                        Cents(balance) is { } prepaid && (limit == "unset" || Cents(limit) is not null):
                    if (Check(home) is not { } report) return 1;
                    if (GrokEnrollmentCheck.DraftRecord(report, plan, login, extraOn, topUpOn, prepaid, Cents(limit), DateTimeOffset.UtcNow, pin, approvals) is { } draft)
                    {
                        Print(draft);
                        return 0;
                    }
                    // Not on the standard output, which the operator is saving as the record.
                    if (!report.NoFailures) error.WriteLine(report.ToJson());
                    error.WriteLine(!report.NoFailures ? "No record: the enrollment check failed."
                        : approvals.PolicyReview is null || approvals.RuntimeReview is null ? "No record: this build does not bind both approved reviews. Install a build of the main that does."
                        : "No record: an answer is not the subscription-only value the runbook gives.");
                    return 1;

                case ["record-sha256", var path]:
                    reading = "the enrollment record";
                    Print(GrokEnrollmentRecord.Load(path).Sha256!);
                    return 0;

                default:
                    error.WriteLine(Usage);
                    return 2;
            }
        }
        // Never the exception's own text: it can hold a path or file content.
        catch (Exception e)
        {
            error.WriteLine(e switch
            {
                _ when reading.Length == 0 => "Cannot write the output.",
                InvalidDataException => "Invalid enrollment record.",
                IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException =>
                    $"Cannot read {reading}: it is missing, in use, a link, not a regular file or closed to this account.",
                _ => $"Failed on {reading} ({e.GetType().Name})."
            });
            return 1;
        }

        // An empty name: the inputs were read, and what fails now is the output.
        void Print(string text)
        {
            reading = "";
            output.WriteLine(text);
        }

        // Only this process's own profile and variables are examined, so a run in another account's window would call the seat
        // clean without looking at it. The typed directory shows which account the operator means. The variables' own
        // USERPROFILE shows whose they are: `runas /env` gives the seat's process its caller's.
        GrokEnrollmentReport? Check(string home)
        {
            reading = "the seat profile";
            string? refusal = !Own(home) ? "Run this as the seat account, with that account's own profile directory."
                : environment.Keys.Cast<string>().Any(name => name.Equals("USERPROFILE", StringComparison.OrdinalIgnoreCase) && !Own((string?)environment[name] ?? ""))
                    ? "These are another account's variables. Open the seat account's window without its caller's environment." : null;
            // The directory is named here only: the JSON and the record go into a pull request.
            error.WriteLine(refusal ?? $"Examining {profile}. This must be the seat account's profile.");
            // Names only: no other value is read, kept or printed.
            return refusal is null ? GrokEnrollmentCheck.Inspect(home, environment.Keys.Cast<string>().ToDictionary(name => name, _ => (string?)null), pin) : null;
        }

        bool Own(string path) => string.Equals(Path.TrimEndingDirectorySeparator(path), Path.TrimEndingDirectorySeparator(profile),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    static long? Cents(string text) => long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out long cents) ? cents : null;

    // One byte past the limit at most: enough for the library to refuse a longer file without reading all of it.
    static byte[] Read(string path, int limit)
    {
        using var file = Reused.OperatorFile.OpenRead(path);
        var bytes = new byte[limit + 1];
        return bytes[..file.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false)];
    }

    // Windows PowerShell 5.1 redirects as UTF-16 with a byte order mark.
    static string Text(byte[] bytes)
    {
        using var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }
}
