using System.Text;
using Microsoft.Extensions.Hosting;
using Poe.Contracts;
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
            case ["--seat-login", var provider]:
                return SeatLogin(provider);
            default:
                Console.Error.WriteLine("Usage: host --serve /var/lib/poe-rooms | --self-check | --seat-login <provider>");
                return 2;
        }
    }

    // The owner runs this as root to ask whether a seat could be signed in. It reads only the owner's record, the
    // client's bytes and account and directory metadata; it never runs a client or reads a login. Refusal: exit 3.
    internal static int SeatLogin(string provider, SeatMachine? machine = null, uint? euid = null,
        IReadOnlyDictionary<SeatProvider, string>? decisions = null, IReadOnlyDictionary<SeatProvider, string>? pins = null)
    {
        if ((euid ?? Posix.geteuid()) != 0) { Console.Error.WriteLine("Seat login checks run as root."); return 2; }
        var spec = SeatCatalog.Find(provider);
        if (spec == null)
        {
            Console.Error.WriteLine("Unknown seat provider. Known: " + string.Join(", ", SeatCatalog.All.Select(s => s.Id)) + ".");
            return 2;
        }
        SeatLoginDecision decision;
        try
        {
            if (machine == null)
            {
                var host = File.ReadAllLines("/etc/passwd").Select(l => l.Split(':')).Single(f => f.Length == 7 && f[0] == LauncherProtocol.HostUser);
                machine = SeatMachine.Real(uint.Parse(host[2], System.Globalization.CultureInfo.InvariantCulture),
                    uint.Parse(host[3], System.Globalization.CultureInfo.InvariantCulture));
            }
            // Tests may supply references to reach the route switch; the switch itself is always the compiled one.
            decision = SeatLoginGate.Evaluate(spec, machine, DateTimeOffset.UtcNow, decisions ?? SeatApprovals.OwnerDecisions,
                pins ?? SeatApprovals.ClientPins, SeatApprovals.LoginRouteEnabled);
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException or FormatException or OverflowException)
        {
            Console.Error.WriteLine("Seat login refused: the host account or machine state could not be read.");
            return 3;
        }
        if (!decision.Permitted) { Console.Error.WriteLine("Seat login refused: " + decision.Reason); return 3; }
        Console.WriteLine(decision.Reason);
        return 0;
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
        // The store's own refusal, for example because another process has held the database for more than five seconds.
        catch (ContractException e)
        {
            Console.Error.WriteLine($"Rooms host refused to start: the Rooms database answered {e.Code}.");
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
        return await LinuxRoomsHost.RunAsync(host);
    }
}
