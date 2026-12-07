namespace Poe.Providers.Google;

// Everything a seat launcher needs for one Antigravity turn, produced only after the per-launch checks pass.
public sealed record AntigravityLaunchPlan(string Executable, string WorkingDirectory, IReadOnlyList<string> Arguments, string StdinLine)
{
    // Applied to the child's environment by the launcher: only the native login profile, OS paths and locale remain.
    public void FilterEnvironment(IDictionary<string, string?> environment) => AntigravityInvocation.FilterEnvironment(environment);
}

// The single call C27's seat runtime makes immediately before each Antigravity launch, so no check can be skipped or
// reordered: the executable against the reviewed pin (the CLI updates itself), then the dedicated profile (no paid
// route, no MCP, hooks or credits), then a fresh empty turn directory. Any refusal is a fixed code; nothing is launched.
public static class AntigravityLaunch
{
    public static AntigravityLaunchPlan? Prepare(string executable, string home, string turnDirectory, string prompt,
        AntigravityClientPin? pin, out string? refusal)
    {
        refusal = AntigravityClientPin.CheckExecutable(executable, pin)
            ?? AntigravityInvocation.CheckProfile(home, turnDirectory);
        if (refusal is not null) return null;
        return new(executable, turnDirectory, AntigravityInvocation.Arguments(), AntigravityInvocation.StdinLine(prompt));
    }
}
