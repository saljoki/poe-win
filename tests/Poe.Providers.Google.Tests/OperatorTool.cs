using Poe.Providers.Google;

namespace GoogleProviderChecks;

// The operator commands from a checkout, for trying a change to them without publishing PoeWin.exe:
//   dotnet run --project tests/Poe.Providers.Google.Tests -c Release -- pin-candidate ...
// This is the code the exe runs (AntigravityOperatorCommands). Never run in CI. Arguments that name no command run the checks.
internal static class OperatorTool
{
    internal static bool Run(string[] args)
    {
        if (args is not ["pin-candidate" or "enrollment-check" or "draft-record" or "record-sha256", ..]) return false;
        Environment.ExitCode = AntigravityOperatorCommands.Run(args, Console.Out, Console.Error);
        return true;
    }
}
