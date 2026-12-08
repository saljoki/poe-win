using System.Text;
using Microsoft.Extensions.Hosting;
using Poe.Runtime.Linux;

namespace Poe.Host.Linux;

internal static class Program
{
    internal const string SelfCheckBanner = "poe-rooms-host self-check v1";

    internal static async Task<int> Main(string[] args)
    {
        if (!OperatingSystem.IsLinux()) { Console.Error.WriteLine("The Rooms host supports Linux only."); return 2; }
        switch (args)
        {
            case ["--self-check"]:
                // The installer runs this as the host account to prove the payload starts on this machine,
                // including Ubuntu's SQLite. It reads and writes no state.
                try { LinuxRoomsHost.EnsureSqlite(); }
                catch (Exception e) when (e is DllNotFoundException or InvalidDataException or TypeInitializationException)
                {
                    Console.Error.WriteLine("Self-check failed: " + e.Message);
                    return 3;
                }
                Console.WriteLine(SelfCheckBanner);
                return 0;
            case ["--serve", var root]:
                return await Guarded(() => ServeAsync(root));
            default:
                Console.Error.WriteLine("Usage: host --serve /var/lib/poe-rooms | --self-check");
                return 2;
        }
    }

    // A refusal is a message and exit code 3, never an unhandled exception.
    internal static async Task<int> Guarded(Func<Task<int>> serve)
    {
        try { return await serve(); }
        catch (Exception e) when (e is UnauthorizedAccessException or InvalidDataException or PlatformNotSupportedException or
            System.Security.Cryptography.CryptographicException or IOException)
        {
            Console.Error.WriteLine("Rooms host refused to start: " + e.Message);
            return 3;
        }
    }

    // Every check runs before the store or a listener opens. None of them degrades to a weaker mode.
    internal static Task<int> ServeAsync(string root)
    {
        uint euid = Posix.geteuid();
        HostIdentity.Require(euid, File.ReadAllLines("/proc/self/status"));
        Egress.Require(Egress.Send);
        return ServeStoreAsync(new ProtectedStore(root, euid), LauncherProtocol.SocketPath);
    }

    internal static async Task<int> ServeStoreAsync(ProtectedStore store, string launcherSocket)
    {
        if (!store.CheckConfigured()) { Console.WriteLine("Rooms host not configured."); return 0; }
        var options = HostOptions.Parse(store.ReadPrivate(store.Config, HostOptions.MaxBytes));
        if (!options.Enabled) { Console.WriteLine("Rooms host disabled."); return 0; }
        using var server = Certificates.LoadServer(Encoding.ASCII.GetString(store.ReadPrivate(store.ServerKey, 64 * 1024)));
        string data = store.PrepareData();
        await using var host = await LinuxRoomsHost.BuildAsync(options, server, data, new LauncherClient(launcherSocket));
        await host.RunAsync();
        return 0;
    }
}
