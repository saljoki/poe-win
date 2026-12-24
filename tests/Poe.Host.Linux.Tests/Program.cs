using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Poe.Contracts;
using Poe.Runtime.Linux;

// Every call below the platform check in Main runs on Linux x86-64 only.
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
internal static partial class HostChecks
{
    static int passed;

    internal static void Check(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException("FAIL " + description);
        Interlocked.Increment(ref passed);
        Console.WriteLine("PASS " + description);
    }

    internal static void Refuses<T>(Action action, string description) where T : Exception
    {
        try { action(); }
        catch (T) { Check(true, description); return; }
        throw new InvalidOperationException("FAIL " + description + " (accepted)");
    }

    static async Task<int> Main(string[] args)
    {
        if (args.Length != 0) { Console.Error.WriteLine("No options."); return 2; }
        // The host, its launcher and its store are Linux x86-64 only. Other runners report the skip explicitly.
        if (!OperatingSystem.IsLinux() || System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture != System.Runtime.InteropServices.Architecture.X64)
        {
            Console.WriteLine("SKIP Poe.Host.Linux.Tests: Linux x86-64 only (" + System.Runtime.InteropServices.RuntimeInformation.OSDescription + ")");
            return 0;
        }
        Options();
        LoopbackPeers();
        Identity();
        EgressProbe();
        StoreRules();
        RealStore();
        CertificatePins();
        await Policy();
        Accounts();
        SeatLogin();
        await LauncherServerChecks();
        await Regressions();
        await LauncherClientChecks();
        await EntryPoint();
        await EndToEnd();
        await HostStop();
        Console.WriteLine($"Poe.Host.Linux.Tests: {passed} checks passed");
        return 0;
    }

    internal static TurnRequest Request(Guid? room = null, TurnPurpose purpose = TurnPurpose.InitialAssessment) =>
        new(room ?? Guid.NewGuid(), Guid.NewGuid(), LauncherProtocol.Registration.AgentId, 1, purpose, RoomMode.Roundtable, "Reviewer",
            new([], false, null), DateTimeOffset.UtcNow.AddMinutes(3), [Capability.StructuredResponse]);

    internal static string TempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "poe-host-linux-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    internal static X509Certificate2 Certificate(string usage, bool loopbackSan = true, int expiresMinutes = 120)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Poe Linux host fixture", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new(usage) }, true));
        var san = new SubjectAlternativeNameBuilder();
        if (loopbackSan) san.AddIpAddress(IPAddress.Loopback); else san.AddDnsName("localhost");
        request.CertificateExtensions.Add(san.Build());
        var notAfter = DateTimeOffset.UtcNow.AddMinutes(expiresMinutes);
        using var created = request.CreateSelfSigned(notAfter.AddHours(-3), notAfter);
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.EphemeralKeySet);
    }

    internal const string ServerAuth = "1.3.6.1.5.5.7.3.1", ClientAuth = "1.3.6.1.5.5.7.3.2";
    internal static string Pin(X509Certificate2 cert) => Convert.ToHexStringLower(cert.GetCertHash(HashAlgorithmName.SHA256));

    internal static HttpClient Client(Uri origin, X509Certificate2 server, X509Certificate2? peer, bool anyName = false)
    {
        var handler = new HttpClientHandler { UseProxy = false, ClientCertificateOptions = ClientCertificateOption.Manual,
            ServerCertificateCustomValidationCallback = (_, cert, _, errors) =>
                (errors & ~SslPolicyErrors.RemoteCertificateChainErrors & ~(anyName ? SslPolicyErrors.RemoteCertificateNameMismatch : 0)) == 0 && cert != null && Pin(cert) == Pin(server) };
        if (peer != null) handler.ClientCertificates.Add(peer);
        var client = new HttpClient(handler) { BaseAddress = origin, Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.Add("Origin", origin.GetLeftPart(UriPartial.Authority));
        client.DefaultRequestHeaders.Add("X-Poe-Operator", "1");
        return client;
    }
}
