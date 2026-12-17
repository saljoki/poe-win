using Poe.Contracts;
using Poe.Providers;

namespace Poe.Runtime.Windows.Collaboration;

internal enum AttendedLaunchKind { Probe, Turn }

// One process start of an attended seat: the operator's own executable, which must hash to one of Digests under the runner's
// pin, a fixed argument vector and, for a turn, the rendered prompt on stdin. Nothing in it comes from a request:
// AttendedLauncher builds it from the seat's enrolment.
internal sealed record AttendedLaunch(AttendedLaunchKind Kind, NativeFamily Family, string Executable,
    System.Collections.Immutable.ImmutableArray<string> Digests, string OperatorSid, IReadOnlyList<string> Arguments, byte[] Input);

// A probe's bounded output, or the runner's own stop (Denied before start, Cancelled, Unknown after unverified cleanup).
internal sealed record AttendedProbeOutput(TurnResult? Stop, int ExitCode, byte[] Stdout, byte[] Stderr, bool Overflow)
{
    internal static AttendedProbeOutput Stopped(TurnResult stop) => new(stop, -1, [], [], false);
}

// Starts the process. The Windows runner verifies the operator token and the executable digest under an open pin before it
// creates the process suspended in a kill-on-close job, and terminates the whole tree after exit, deadline or cancellation.
internal interface IAttendedRunner
{
    Task<AttendedProbeOutput> ProbeAsync(AttendedLaunch launch, CancellationToken cancellation);
    Task<TurnResult> TurnAsync(AttendedLaunch launch, CancellationToken cancellation);
}

internal sealed record AttendedToken(string? Sid, bool Elevated, bool FullAdministrator);

// What the seat checks about the machine without starting anything.
internal interface IAttendedPlatform
{
    bool Contained { get; }
    AttendedToken Token();
    ManagedPolicyFinding? Policy(NativeFamily family, string operatorSid);
    // SHA-256 of the file, lower-case hex, or null when it cannot be read. Used by status; a launch re-hashes under its pin.
    string? Digest(string path);
}

// The child's whole environment. An allow-list: the operator's own profile folders, so the client finds its own sign-in,
// a private scratch for TEMP, the fixed variables of SeatEnvironment and the attended-only ones below. No host variable is
// inherited, so no API key, token, base URL, profile selector, config directory or proxy reaches the client
// (desktop-providers.md, Environment).
internal static class AttendedEnvironment
{
    // Decision 28 applied to the attended seat only: documented, fixed values. An isolated seat's profile is empty, so it needs
    // neither; here the profile is the operator's, and its CLAUDE.md, rules and auto memory (and any CLAUDE.md in a parent of
    // the scratch, such as the profile root) would otherwise enter every turn as instructions.
    internal static IReadOnlyDictionary<string, string> Fixed(NativeFamily family) => family switch {
        NativeFamily.Claude => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) {
            ["CLAUDE_CODE_DISABLE_CLAUDE_MDS"] = "1", ["CLAUDE_CODE_DISABLE_AUTO_MEMORY"] = "1" },
        NativeFamily.Codex => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
        _ => throw new ArgumentOutOfRangeException(nameof(family))
    };

    internal static Dictionary<string, string> Build(NativeFamily family, string windows, string profile, string roaming, string local, string scratch)
    {
        foreach (var path in new[] { windows, profile, roaming, local, scratch })
            if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path) || path.Contains('\0') || path.Contains('='))
                throw new InvalidDataException("Invalid attended environment folder");
        var values = SeatEnvironment.Build(family, windows, profile, roaming, local, scratch);
        foreach (var (key, value) in Fixed(family)) values.Add(key, value);
        return values;
    }

    internal static string Block(IReadOnlyDictionary<string, string> values) =>
        string.Join('\0', values.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase).Select(pair => pair.Key + "=" + pair.Value)) + "\0\0";
}
