using System.Collections;
using System.Text;
using Poe.Providers.Grok;

// Operator commands, run on the seat machine as the operator (never in CI). They are read-only: they do not start the CLI,
// open a credential or change a file, and what they print is for a human reviewer.
//   dotnet run --project tests/Poe.Providers.Grok.Tests -c Release -- pin-candidate <grok.exe> <version-output.txt> <reported model> [<published .sha256>]
//   dotnet run --project tests/Poe.Providers.Grok.Tests -c Release -- enrollment-check <seat profile directory>
//   dotnet run --project tests/Poe.Providers.Grok.Tests -c Release -- draft-record <seat profile directory> <plan> <login method>
//       <extraUsageCredits true|false> <autoTopUp true|false> <prepaid balance in cents> <monthly limit in cents | unset>
//   dotnet run --project tests/Poe.Providers.Grok.Tests -c Release -- record-sha256 <enrollment record>
// C27 may mount the same library calls as PoeWin.exe commands (grok.md, C27 interface).
internal static class OperatorTool
{
    internal static bool Run(string[] args)
    {
        switch (args)
        {
            case ["pin-candidate", var exe, var versionFile, var model, .. var rest] when rest.Length <= 1:
            {
                var candidate = GrokPinCandidate.Inspect(exe, File.ReadAllText(versionFile, Encoding.UTF8), model,
                    rest.Length == 1 ? File.ReadAllBytes(rest[0]) : null, DateTimeOffset.UtcNow);
                Console.WriteLine(candidate.ToJson());
                Environment.ExitCode = candidate.ReadyForReview ? 0 : 2;
                return true;
            }
            case ["enrollment-check", var home]:
            {
                var report = GrokEnrollmentCheck.Inspect(home, AccountVariables());
                Console.WriteLine(report.ToJson());
                Environment.ExitCode = report.NoFailures ? 0 : 2;
                return true;
            }
            case ["draft-record", var home, var plan, var login, var extra, var topUp, var balance, var limit]:
            {
                var report = GrokEnrollmentCheck.Inspect(home, AccountVariables());
                string? draft = bool.TryParse(extra, out bool e) && bool.TryParse(topUp, out bool t) && long.TryParse(balance, out long b) &&
                    (limit == "unset" || long.TryParse(limit, out _))
                    ? GrokEnrollmentCheck.DraftRecord(report, plan, login, e, t, b, limit == "unset" ? null : long.Parse(limit), DateTimeOffset.UtcNow)
                    : null;
                Console.WriteLine(draft ?? report.ToJson());
                Environment.ExitCode = draft is null ? 2 : 0;
                return true;
            }
            case ["record-sha256", var path]:
                Console.WriteLine(GrokEnrollmentRecord.Load(path).Sha256);
                return true;
            default:
                return false;
        }
    }

    // Names only: values are never kept or printed.
    static Dictionary<string, string?> AccountVariables()
    {
        var names = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (DictionaryEntry entry in System.Environment.GetEnvironmentVariables()) names[(string)entry.Key] = null;
        return names;
    }
}
