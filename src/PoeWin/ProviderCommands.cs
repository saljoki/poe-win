using Poe.Providers.Google;
using Poe.Providers.Grok;

namespace PoeWin;

// PoeWin.exe rooms-provider ...: the operator's read-only steps for enrolling a Grok or Antigravity seat. Each provider's
// package holds its own commands (grok.md and google.md, Operator runbook).
internal static class ProviderCommands
{
    internal static int Run(string[] args, TextWriter output, TextWriter error)
    {
        if (args is ["grok", .. var grok]) return GrokOperatorCommands.Run(grok, output, error);
        if (args is ["antigravity", .. var antigravity]) return AntigravityOperatorCommands.Run(antigravity, output, error);
        error.WriteLine(GrokOperatorCommands.Usage);
        error.WriteLine(AntigravityOperatorCommands.Usage);
        return 2;
    }
}
