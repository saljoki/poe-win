using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;

namespace Poe.Alpha.Onboarding;

public sealed record Finding(string Id, string Status, string Detail);

public sealed record PreflightOptions(string InstallRoot, string ClientsRoot, string? ExpectedExeSha256, int DefaultPort = 8741, bool Elevated = true);

/// <summary>
/// Read-only machine check before and after installation. It never starts PoeWin or a client,
/// never reads a credential, password, token or certificate private key, and prints no value from
/// pilot.json. Statuses: PASS, FAIL (fix before going on), WARN (read the detail), OWNER (a step only
/// the owner can do is still open), SKIP (not applicable on this machine, or needs an elevated window).
/// </summary>
public static class Preflight
{
    // Pinned client builds recorded in docs/collaboration/release.md (Live pilot, step 3) at f555f73.
    public static readonly (string Family, string RelativeExe, string Sha256)[] PinnedClients =
    [
        ("claude", @"claude-code-2.1.335\package\claude.exe", "4aae08c238a535bc3671ef0d0745a18dafe5f237c008b33bbb48b7b27bfecd49"),
        ("codex", @"codex-0.173.0\package\vendor\x86_64-pc-windows-msvc\bin\codex.exe", "ca2ad541683b3743e62bc3fb8b4d226bb4b88b555314e902a9851b45dd5fcaf7"),
    ];

    // Variable names that select an API-key, cloud or proxy route instead of the owner's subscription sign-in.
    static readonly string[] RiskyExact = ["ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN", "ANTHROPIC_BASE_URL", "CLAUDE_CODE_USE_BEDROCK",
        "CLAUDE_CODE_USE_VERTEX", "OPENAI_API_KEY", "OPENAI_BASE_URL", "CODEX_API_KEY", "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY"];
    static readonly string[] RiskyPrefix = ["GEMINI_", "GOOGLE_", "AGY_", "ANTIGRAVITY_"];

    // state and rooms admit only administrators, SYSTEM and the host account. To anyone else File.Exists says that a file in them is absent.
    const string NotElevated = "Not checked: this needs a window opened with 'Run as administrator'.";

    public static bool IsElevated()
    {
        if (!OperatingSystem.IsWindows()) return true;
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    public static IReadOnlyList<Finding> Run(PreflightOptions options, DateTimeOffset now)
    {
        var findings = new List<Finding>();
        findings.AddRange(Machine(options));
        findings.AddRange(Installation(options));
        var config = Config(options, now, findings, out int? port);
        findings.Add(port is { } known ? Port(known) : new("rooms.port", "SKIP", "Not checked: no port was read from rooms\\pilot.json."));
        findings.Add(OperatorCertificate(config, now));
        findings.Add(ServerTrust(config));
        findings.AddRange(Clients(options.ClientsRoot));
        findings.Add(EnvironmentNames(EnvironmentVariableNames()));
        return findings;
    }

    static IEnumerable<Finding> Machine(PreflightOptions options)
    {
        if (!OperatingSystem.IsWindows())
        {
            yield return new("os.windows", "SKIP", "Not Windows: only the offline parts of this check ran.");
            yield break;
        }
        string edition = "";
        int build = Environment.OSVersion.Version.Build;
        using (var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
            edition = key?.GetValue("EditionID") as string ?? "";
        bool ok = edition is "Professional" or "ProfessionalN" && build >= 22000 && Environment.Is64BitProcess &&
                  System.Runtime.InteropServices.RuntimeInformation.OSArchitecture == System.Runtime.InteropServices.Architecture.X64;
        yield return new("os.windows", ok ? "PASS" : "FAIL",
            ok ? $"Windows 11 Pro x64, build {build}." : $"Needs Windows 11 Pro x64 (found edition '{edition}', build {build}). Use a disposable Windows 11 Pro VM.");
        yield return new("os.elevated", options.Elevated ? "PASS" : "FAIL",
            options.Elevated ? "Running as administrator." : "Open Windows PowerShell with 'Run as administrator' and run the check again.");
    }

    public static IEnumerable<Finding> Installation(PreflightOptions options)
    {
        string root = options.InstallRoot, state = Path.Combine(root, "state");
        if (!Directory.Exists(root))
        {
            yield return new("install.present", "OWNER", "PoeWin is not installed yet. Guide: Part B, Install.");
            yield break;
        }
        if (!options.Elevated)
        {
            yield return new("install.present", "SKIP", NotElevated);
            yield break;
        }
        string id = Path.Combine(state, "installation.id");
        if (!File.Exists(id) || File.ReadAllText(id) != "PoeWin-v1")
        {
            yield return new("install.present", "FAIL", "An unrecognised folder is at the install location. Do not install over it; use a fresh disposable machine.");
            yield break;
        }
        string versionFile = Path.Combine(state, "version");
        string version = File.Exists(versionFile) ? File.ReadAllText(versionFile) : "";
        if (!CandidatePackage.IsSha256(version))
        {
            yield return new("install.version", "FAIL", "The installation has no valid version record. Run Install.ps1 again with the trusted package.");
            yield break;
        }
        string exe = Path.Combine(root, version, "PoeWin.exe");
        if (!File.Exists(exe))
        {
            yield return new("install.version", "FAIL", "The installed version folder has no PoeWin.exe. Run Install.ps1 again with the trusted package.");
            yield break;
        }
        string hash = CandidatePackage.Sha256File(exe);
        yield return new("install.version", "PASS", $"Installed version {version[..12]}..., PoeWin.exe SHA-256 {hash}.");
        if (options.ExpectedExeSha256 is { } expected)
            yield return string.Equals(hash, expected, StringComparison.OrdinalIgnoreCase)
                ? new("install.trusted", "PASS", "Installed PoeWin.exe matches the trusted package.")
                : new("install.trusted", "FAIL", "Installed PoeWin.exe does not match the trusted package. Reinstall from the verified package (Guide: Part B).");
        else
            yield return new("install.trusted", "OWNER", "Run again with --expect-exe <payload/PoeWin.exe SHA-256 that verify-package printed> (Guide: B1).");
    }

    // port is the default without a pilot.json, the file's own if it was read, also from a refused file, and otherwise null.
    static PilotConfigReport.Report? Config(PreflightOptions options, DateTimeOffset now, List<Finding> findings, out int? port)
    {
        port = null;
        if (!options.Elevated && Directory.Exists(options.InstallRoot))
        {
            findings.Add(new("rooms.config", "SKIP", NotElevated));
            return null;
        }
        string file = Path.Combine(options.InstallRoot, "rooms", "pilot.json");
        if (!File.Exists(file))
        {
            port = options.DefaultPort;
            findings.Add(new("rooms.config", "OWNER", "No rooms\\pilot.json: Rooms is off. Guide: Part C."));
            return null;
        }
        byte[] bytes;
        try { bytes = File.ReadAllBytes(file); }
        catch (UnauthorizedAccessException)
        {
            findings.Add(new("rooms.config", "FAIL", "Cannot read rooms\\pilot.json. Run this check as administrator."));
            return null;
        }
        var report = PilotConfigReport.Read(bytes, now);
        port = report.Port;
        findings.Add(new("rooms.config", report.Valid ? "PASS" : "FAIL", report.Detail));
        return report.Valid && report.Enabled ? report : null;
    }

    public static Finding Port(int port)
    {
        var listener = new TcpListener(IPAddress.Loopback, port);
        try
        {
            listener.Start();
            return new("rooms.port", "PASS", "The Rooms port on 127.0.0.1 is free.");
        }
        catch (SocketException)
        {
            return new("rooms.port", "WARN", "The Rooms port on 127.0.0.1 is in use. If the Rooms host is already running this is expected; otherwise see Troubleshooting: Port.");
        }
        finally { listener.Stop(); }
    }

    static Finding OperatorCertificate(PilotConfigReport.Report? config, DateTimeOffset now)
    {
        if (config?.OperatorPin is not { } pin) return new("cert.operator", "SKIP", "No enabled Rooms configuration was read to check the operator certificate against.");
        if (!OperatingSystem.IsWindows()) return new("cert.operator", "SKIP", "Certificate stores are checked on Windows only.");
        using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
        foreach (var cert in store.Certificates)
            using (cert)
                if (cert.GetCertHashString(System.Security.Cryptography.HashAlgorithmName.SHA256).Equals(pin, StringComparison.OrdinalIgnoreCase))
                    return Operator(cert, now);
        return Operator(null, now);
    }

    public static Finding Operator(X509Certificate2? cert, DateTimeOffset now)
    {
        const string again = " Create it again (Guide: C3) and update the pin.";
        if (cert is null) return new("cert.operator", "FAIL", "No certificate in your Personal store matches OperatorCertificate. Run this from your own account." + again);
        bool clientAuth = cert.Extensions.OfType<X509EnhancedKeyUsageExtension>()
            .Any(e => e.EnhancedKeyUsages.Cast<System.Security.Cryptography.Oid>().Any(o => o.Value == "1.3.6.1.5.5.7.3.2"));
        bool dated = cert.NotBefore.ToUniversalTime() <= now.UtcDateTime && now.UtcDateTime < cert.NotAfter.ToUniversalTime();
        if (!cert.HasPrivateKey) return new("cert.operator", "FAIL", "Your operator certificate has no private key in your store." + again);
        if (!clientAuth) return new("cert.operator", "FAIL", "Your operator certificate lacks Client Authentication." + again);
        if (!dated) return new("cert.operator", "FAIL", "Your operator certificate is expired or not yet valid." + again);
        return new("cert.operator", "PASS", $"Your operator certificate is in your store, valid until {cert.NotAfter.ToUniversalTime():yyyy-MM-dd}.");
    }

    /// <summary>The certificate you trusted for the dashboard must be the one the host pins, found by its SHA-256 only.</summary>
    static Finding ServerTrust(PilotConfigReport.Report? config)
    {
        if (config?.ServerPin is not { } pin) return new("cert.server-trust", "SKIP", "No enabled Rooms configuration was read to check the trusted server certificate against.");
        if (!OperatingSystem.IsWindows()) return new("cert.server-trust", "SKIP", "Certificate stores are checked on Windows only.");
        using var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
        bool found = false;
        foreach (var cert in store.Certificates)
            using (cert) found |= cert.GetCertHashString(System.Security.Cryptography.HashAlgorithmName.SHA256).Equals(pin, StringComparison.OrdinalIgnoreCase);
        return found
            ? new("cert.server-trust", "PASS", "The server certificate the host pins is in your Trusted Root store.")
            : new("cert.server-trust", "FAIL", "The certificate the host pins is not in your Trusted Root store. Repeat the checked import (Guide: C3).");
    }

    public static IEnumerable<Finding> Clients(string clientsRoot)
    {
        if (!Directory.Exists(clientsRoot))
        {
            yield return new("clients.pinned", "OWNER", "The pinned clients are not installed yet. Guide: Part E, step 3.");
            yield break;
        }
        foreach (var (family, rel, sha) in PinnedClients)
        {
            string exe = Path.Combine(clientsRoot, rel.Replace('\\', Path.DirectorySeparatorChar));
            if (!File.Exists(exe)) { yield return new($"clients.{family}", "OWNER", $"The pinned {family} client is not unpacked yet. Guide: Part E, step 3."); continue; }
            bool match = string.Equals(CandidatePackage.Sha256File(exe), sha, StringComparison.OrdinalIgnoreCase);
            yield return new($"clients.{family}", match ? "PASS" : "FAIL",
                match ? $"The {family} client is the pinned build." : $"The {family} client is not the pinned build. Delete its folder and repeat the guide's Part E, step 3; never run it.");
        }
    }

    public static IEnumerable<string> EnvironmentVariableNames()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables()) names.Add((string)e.Key);
        if (OperatingSystem.IsWindows())
            foreach (var target in new[] { EnvironmentVariableTarget.User, EnvironmentVariableTarget.Machine })
                foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables(target)) names.Add((string)e.Key);
        return names;
    }

    /// <summary>Reports names only. Values are never read into the finding.</summary>
    public static Finding EnvironmentNames(IEnumerable<string> names)
    {
        var risky = names.Where(n => RiskyExact.Contains(n, StringComparer.OrdinalIgnoreCase) ||
                                     RiskyPrefix.Any(p => n.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
                         .Select(n => n.ToUpperInvariant()).Distinct().Order(StringComparer.Ordinal).ToList();
        return risky.Count == 0
            ? new("env.routes", "PASS", "No API-key, cloud-route or proxy variables are set for this account or machine.")
            : new("env.routes", "WARN", "Set here (names only): " + string.Join(", ", risky) +
                ". Remove them from machine-wide settings; seat accounts must not inherit them (Troubleshooting: Paid route).");
    }
}
