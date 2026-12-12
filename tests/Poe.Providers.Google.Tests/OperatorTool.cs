using System.Collections;
using System.Text;
using Poe.Providers.Google;

namespace GoogleProviderChecks;

// Operator commands, run on the seat machine as the operator (never in CI). They are read-only: they do not start the CLI,
// read a credential or change a file, and what they print is for a human reviewer.
//   dotnet run --project tests/Poe.Providers.Google.Tests -c Release -- pin-candidate <agy.exe> <version-output.txt> [<windows_amd64.json>]
//   dotnet run --project tests/Poe.Providers.Google.Tests -c Release -- enrollment-check <seat profile directory>
//   dotnet run --project tests/Poe.Providers.Google.Tests -c Release -- draft-record <seat profile directory> <plan> <login method> <credit overages>
//   dotnet run --project tests/Poe.Providers.Google.Tests -c Release -- record-sha256 <enrollment record>
// C27 may mount the same library calls as PoeWin.exe commands (google.md, C27 interface).
internal static class OperatorTool
{
    internal static bool Run(string[] args)
    {
        switch (args)
        {
            case ["pin-candidate", var exe, var versionFile, .. var rest] when rest.Length <= 1:
            {
                var candidate = AntigravityPinCandidate.Inspect(exe, File.ReadAllText(versionFile, Encoding.UTF8),
                    rest.Length == 1 ? File.ReadAllBytes(rest[0]) : null, DateTimeOffset.UtcNow);
                Console.WriteLine(candidate.ToJson());
                Environment.ExitCode = candidate.ReadyForReview ? 0 : 2;
                return true;
            }
            case ["enrollment-check", var home]:
            {
                var report = AntigravityEnrollmentCheck.Inspect(home, AccountVariables());
                Console.WriteLine(report.ToJson());
                Environment.ExitCode = report.NoFailures ? 0 : 2;
                return true;
            }
            case ["draft-record", var home, var plan, var login, var overages]:
            {
                var report = AntigravityEnrollmentCheck.Inspect(home, AccountVariables());
                string? draft = AntigravityEnrollmentCheck.DraftRecord(report, plan, login, overages, DateTimeOffset.UtcNow);
                Console.WriteLine(draft ?? report.ToJson());
                Environment.ExitCode = draft is null ? 2 : 0;
                return true;
            }
            case ["record-sha256", var path]:
            {
                // Only a record that parses strictly has a digest worth reviewing.
                Console.WriteLine(AntigravityEnrollmentRecord.Load(path).Sha256);
                return true;
            }
            default:
                return false;
        }
    }

    // Names are what the check uses; values are passed only because the dictionary shape needs them and are never printed.
    static Dictionary<string, string?> AccountVariables()
    {
        var names = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (DictionaryEntry entry in System.Environment.GetEnvironmentVariables()) names[(string)entry.Key] = null;
        return names;
    }
}
