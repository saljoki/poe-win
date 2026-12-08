using System.Diagnostics;
using Poe.Contracts;

namespace Poe.Runtime.Linux;

internal static class Program
{
    internal static async Task<int> Main(string[] args)
    {
        if (OperatingSystem.IsLinux() && args is [ "--launcher" ]) return await LauncherService.RunAsync();
        if (!OperatingSystem.IsLinux() || args is not ([ "--fixture" ] or [ "--hold-fixture" ] or [ "--child-fixture" ])) return 2;
        try
        {
            VerifyBoundary();
            if (args[0] == "--child-fixture") { await Task.Delay(Timeout.Infinite); return 1; }
            using var output = Console.OpenStandardOutput();
            output.WriteByte(Sandbox.Ready);
            await output.FlushAsync();
            using var input = Console.OpenStandardInput();
            var request = await TurnFrame.ReadAsync<TurnRequest>(input, default);
            if (args[0] == "--hold-fixture")
            {
                using var scratch = new FileStream("/tmp/turn.scratch", FileMode.CreateNew, FileAccess.Write, FileShare.None);
                using var child = Process.Start(new ProcessStartInfo("/worker", "--child-fixture") { UseShellExecute = false })!;
                // A supervisor crash closes stdin even while the fixture is busy; the unit owns the whole process tree.
                int trailing = await input.ReadAsync(new byte[1]);
                if (trailing != 0) throw new InvalidDataException("Unexpected fixture input");
                return 1;
            }
            var answer = request.Purpose switch {
                TurnPurpose.InitialAssessment => "Synthetic Linux assessment.",
                TurnPurpose.PeerReply => "Synthetic Linux peer reply.",
                TurnPurpose.Synthesis => "Synthetic Linux synthesis.",
                _ => throw new ContractException(ErrorCode.InvalidInput)
            };
            await TurnFrame.WriteAsync(output, new TurnResult(TurnStatus.Success, answer, null, null, []), default);
            return 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ContractException or InvalidOperationException)
        { return 1; }
    }

    static void VerifyBoundary()
    {
        var status = File.ReadAllLines("/proc/self/status");
        var ids = status.Single(l => l.StartsWith("Uid:", StringComparison.Ordinal)).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (Environment.MachineName != Sandbox.Hostname || ids.Length != 5 || ids.Skip(1).Any(id => !uint.TryParse(id, out uint value) || value == 0) ||
            !status.Contains("NoNewPrivs:\t1") || !status.Contains("CapEff:\t0000000000000000"))
            throw new UnauthorizedAccessException();
        if (new[] { "/etc", "/var", "/home", "/root", "/run", "/sys", "/mnt" }.Any(Directory.Exists) ||
            File.ReadAllLines("/proc/net/dev").Skip(2).Any(s => s.Split(':')[0].Trim() != "lo"))
            throw new UnauthorizedAccessException();
        // Opening the fixed world-readable host canary also catches a mount exposing host state.
        foreach (string path in new[] { "/srv/poe-rooms-linux-public.canary", "/var/lib/poe-rooms-linux-drill/credential.canary" })
        {
            try { using var readable = File.OpenRead(path); }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException) { continue; }
            throw new UnauthorizedAccessException();
        }
        foreach (string fd in Directory.EnumerateFileSystemEntries("/proc/self/fd"))
            if (new FileInfo(fd).LinkTarget?.Contains("poe-rooms-linux-drill", StringComparison.Ordinal) == true)
                throw new UnauthorizedAccessException();
    }
}
