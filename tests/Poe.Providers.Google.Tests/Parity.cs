using System.Diagnostics;
using System.Reflection;
using System.Text;
using Poe.Contracts;
using Poe.Providers.Google;

namespace GoogleProviderChecks;

// Both the overnight adapter and the Rooms transcript read the CLI through AntigravityStream. These checks keep the
// two hosts' decisions aligned end to end: the overnight adapter runs, through reflection, against the stub process,
// and the Rooms transcript must decide every scenario the same way (a session with no result is Unknown in Rooms
// and a failed turn overnight).
internal static class Parity
{
    static readonly Assembly Overnight = typeof(PoeWin.ProviderStop).Assembly;
    static readonly Type Cli = Overnight.GetType("PoeWin.AntigravityCli", throwOnError: true)!;

    internal static void Run(string root, Action<bool, string> check)
    {
        check((string)Cli.GetField("Model", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)! == AntigravityInvocation.Model,
            "parity: the Rooms model is the overnight adapter's model");
        check((string)Cli.GetField("Settings", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)! == AntigravityInvocation.Settings,
            "parity: the Rooms --settings document is byte-for-byte the overnight adapter's");
        var run = Cli.GetMethod("Run", BindingFlags.NonPublic | BindingFlags.Static)!;
        string stubDir = Directory.CreateDirectory(Path.Combine(root, "stub")).FullName;
        string executable = Scenarios.StubExecutable(stubDir);
        foreach (string name in Scenarios.Names)
        {
            string cwd = Directory.CreateDirectory(Path.Combine(root, "turn-" + name)).FullName;
            string overnight = OvernightOutcome(run, executable, cwd, name);
            var rooms = RoomsOutcome(name, cwd);
            check(Agrees(overnight, rooms), $"parity: '{name}' overnight {overnight}, Rooms {rooms.Status}/{rooms.DiagnosticCode ?? rooms.Answer}");
            // No per-scenario delete: on Windows a stub the adapter has just ended can still hold its directory briefly.
            // The run's root is removed at the end, tolerating such a holder.
        }
    }

    internal static TurnResult RoomsOutcome(string name, string cwd)
    {
        var data = Scenarios.For(name, cwd);
        var exit = Task.FromResult<int?>(data.Exit);
        return AntigravityTranscript.CaptureAsync(new MemoryStream(data.Stdout), new MemoryStream(Encoding.UTF8.GetBytes(data.Stderr)), exit, cwd,
            CancellationToken.None).GetAwaiter().GetResult();
    }

    static string OvernightOutcome(MethodInfo run, string executable, string cwd, string name)
    {
        var start = new ProcessStartInfo(executable) { WorkingDirectory = cwd, UseShellExecute = false, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true, StandardInputEncoding = new UTF8Encoding(false) };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            var text = ((Task<string>)run.Invoke(null, [start, name, timeout.Token])!).GetAwaiter().GetResult();
            return "text:" + text;
        }
        catch (PoeWin.ProviderStop stop) { return "stop:" + stop.Status + ":" + (stop.Reason ?? ""); }
        catch (InvalidDataException) { return "failed"; }
    }

    static bool Agrees(string overnight, TurnResult rooms)
    {
        if (overnight.StartsWith("text:")) return rooms.Status == TurnStatus.Success && rooms.Answer == overnight[5..];
        if (overnight == "stop:auth:") return rooms.Status == TurnStatus.AuthRequired;
        if (overnight == "stop:limit:") return rooms.Status == TurnStatus.UsageLimited;
        if (overnight.StartsWith("stop:setup:")) return rooms.Status == TurnStatus.Failed &&
            rooms.DiagnosticCode == "antigravity.setup." + overnight["stop:setup:".Length..];
        // A turn failure after the session started. Rooms reports Unknown where no result arrived.
        if (overnight == "failed") return rooms.Status is TurnStatus.Failed or TurnStatus.Unknown &&
            rooms.DiagnosticCode is { } failure && !failure.StartsWith("antigravity.setup.") &&
            (rooms.Status != TurnStatus.Unknown || failure == "antigravity.no-result");
        return false;
    }
}
