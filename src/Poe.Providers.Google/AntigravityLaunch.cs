namespace Poe.Providers.Google;

// Everything a seat launcher needs for one Antigravity turn, produced only after the per-launch checks pass. It holds the
// checked executable open (write and delete sharing denied, which Windows enforces) until it is disposed, so the CLI's
// background updater cannot replace the file between the check and process creation. Dispose it after the child starts.
public sealed class AntigravityLaunchPlan : IDisposable
{
    readonly FileStream held;
    readonly AntigravityClientPin pin;
    bool disposed;
    public string Executable { get; }
    public string Home { get; }
    public string WorkingDirectory { get; }
    public IReadOnlyList<string> Arguments { get; }
    public string StdinLine { get; }

    internal AntigravityLaunchPlan(FileStream held, AntigravityClientPin pin, string executable, string home, string workingDirectory,
        IReadOnlyList<string> arguments, string stdinLine)
    {
        this.held = held; this.pin = pin;
        Executable = executable; Home = home; WorkingDirectory = workingDirectory; Arguments = arguments; StdinLine = stdinLine;
    }

    // The child's environment: only the native login profile, OS paths and locale remain, and the profile variables are
    // set to the home that passed the profile check, so the child cannot run under a different account profile.
    public void ApplyEnvironment(IDictionary<string, string?> environment)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        AntigravityInvocation.FilterEnvironment(environment);
        environment.Remove("HOMEDRIVE"); environment.Remove("HOMEPATH");
        environment["USERPROFILE"] = Home;
        environment["HOME"] = Home;
        environment["APPDATA"] = Path.Combine(Home, "AppData", "Roaming");
        environment["LOCALAPPDATA"] = Path.Combine(Home, "AppData", "Local");
    }

    // Immediately before process creation, everything Prepare checked still holds: the file at the path is the pinned
    // build (portable detection where the OS does not enforce the held handle's sharing), the profile is still clean and
    // the turn directory is still empty. A disposed plan never confirms. Returns null, or a refusal code.
    public string? Confirm()
    {
        if (disposed) return "antigravity.plan-disposed";
        using var again = AntigravityClientPin.Hold(Executable, pin, out var refusal);
        return refusal ?? AntigravityInvocation.CheckProfile(Home, WorkingDirectory);
    }

    public void Dispose() { disposed = true; held.Dispose(); }
}

// The single call C27's seat runtime makes immediately before each Antigravity launch, so no check can be skipped or
// reordered: the executable against the reviewed pin (the CLI updates itself), then the dedicated profile (no paid
// route, no MCP, hooks or credits), then a fresh empty turn directory. Any refusal is a fixed code; nothing is launched.
public static class AntigravityLaunch
{
    // Always against the reviewed, compiled-in pin (AntigravityClientPin.Pinned): a pin is never supplied at runtime, so a
    // candidate from the operator's pin tooling cannot launch anything until a reviewed commit makes it the pin.
    public static AntigravityLaunchPlan? Prepare(string executable, string home, string turnDirectory, string prompt, out string? refusal) =>
        Prepare(executable, home, turnDirectory, prompt, AntigravityClientPin.Pinned, out refusal);

    // Offline checks only, against a synthetic pin.
    internal static AntigravityLaunchPlan? Prepare(string executable, string home, string turnDirectory, string prompt,
        AntigravityClientPin? pin, out string? refusal)
    {
        var held = AntigravityClientPin.Hold(executable, pin, out refusal);
        if (held is null) return null;
        refusal = AntigravityInvocation.CheckProfile(home, turnDirectory);
        if (refusal is not null) { held.Dispose(); return null; }
        return new(held, pin!, executable, Path.GetFullPath(home), turnDirectory, AntigravityInvocation.Arguments(), AntigravityInvocation.StdinLine(prompt));
    }
}
