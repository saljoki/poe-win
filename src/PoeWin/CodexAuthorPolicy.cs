using Poe.Providers;
using Poe.Runtime.Windows.Collaboration;

namespace PoeWin;

// #72: Codex reads its system config folder (config.toml, requirements.toml, hooks.json), the machine policy keys and the
// .env in its home even with --ignore-user-config, and no command-line switch turns them off. The overnight author's turn is
// tool-free only while none of them exists, so the author refuses to start Codex otherwise. The sources are the Rooms seat
// list, including the guard that only administrators can create %ProgramData%\OpenAI. A setup stop defers the provider and
// uses no attempt.
internal static class CodexAuthorPolicy
{
    internal static void Check(IManagedPolicyProbe probe)
    {
        var finding = ManagedPolicy.Inspect(NativeFamily.Codex, probe, ManagedPolicy.SeatSources);
        if (finding != null) throw new ProviderStop("codex", "setup", "policy:" + finding.Source.Reason);
    }
}
