using System.Runtime.InteropServices;

namespace Poe.Alpha.Onboarding;

/// <summary>
/// Alpha onboarding helper (#178). With no arguments it runs the offline self-tests (CI).
/// Operator commands, run from the checkout in elevated Windows PowerShell:
///   dotnet run --project tests/Poe.Alpha.Onboarding.Tests -c Release -- verify-package &lt;extracted folder&gt; &lt;revision&gt; &lt;version&gt;
///   dotnet run --project tests/Poe.Alpha.Onboarding.Tests -c Release -- check-certificate &lt;.cer file&gt; &lt;sha-256 from the creating session&gt;
///   dotnet run --project tests/Poe.Alpha.Onboarding.Tests -c Release -- trust-certificate &lt;.cer file&gt; &lt;sha-256 from the creating session&gt;
///   dotnet run --project tests/Poe.Alpha.Onboarding.Tests -c Release -- preflight [--expect-exe &lt;sha-256&gt;]
///   dotnet run --project tests/Poe.Alpha.Onboarding.Tests -c Release -- collect-evidence [--out &lt;new folder&gt;] [--package &lt;folder&gt; --revision &lt;sha&gt; --version &lt;v&gt;] [--expect-exe &lt;sha-256&gt;]
/// Exit codes: 0 pass (or only owner steps open for preflight), 1 a check failed, 2 the command could not run.
/// </summary>
internal static class Program
{
    static int Main(string[] args)
    {
        if (args.Length == 0) return SelfTests.Run();
        try
        {
            return args[0] switch
            {
                "verify-package" => VerifyPackage(args[1..]),
                "check-certificate" => CheckCertificate(args[1..]),
                "trust-certificate" => TrustCertificate(args[1..]),
                "preflight" => RunPreflight(args[1..]),
                "collect-evidence" => CollectEvidence(args[1..]),
                _ => Usage(),
            };
        }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Console.Error.WriteLine("Could not run: " + Sanitizer.Clean(e.Message, Identities()));
            return 2;
        }
    }

    static int Usage()
    {
        Console.Error.WriteLine("Usage: verify-package <extracted folder> <revision> <version> | check-certificate <.cer file> <sha-256> | trust-certificate <.cer file> <sha-256> | preflight [--expect-exe <sha-256>] | collect-evidence [--out <new folder>] [--package <folder> --revision <sha> --version <v>] [--expect-exe <sha-256>]");
        return 2;
    }

    static int VerifyPackage(string[] args)
    {
        if (args.Length != 3) return Usage();
        var result = CandidatePackage.Verify(Path.GetFullPath(args[0]), args[1], args[2]);
        // Fixed messages only; still cleaned, so nothing package-controlled can reach the terminal.
        Console.WriteLine($"{(result.Trusted ? "TRUSTED" : "NOT TRUSTED")} {result.Code}: {Sanitizer.Clean(result.Detail, Identities())}");
        if (result.PayloadSha256 is { } exe) Console.WriteLine($"payload/PoeWin.exe SHA-256: {exe}");
        return result.Trusted ? 0 : 1;
    }

    static int CheckCertificate(string[] args)
    {
        if (args.Length != 2) return Usage();
        var r = CertificateTrust.Check(Path.GetFullPath(args[0]), args[1]);
        Console.WriteLine($"{(r.Match ? "MATCH" : "STOP")} {r.Code}: {r.Detail}");
        return r.Match ? 0 : 1;
    }

    static int TrustCertificate(string[] args)
    {
        if (args.Length != 2) return Usage();
        var r = CertificateTrust.Trust(Path.GetFullPath(args[0]), args[1], new CertificateTrust.CurrentUserRoot());
        Console.WriteLine($"{(r.Match ? "TRUSTED" : "STOP")} {r.Code}: {r.Detail}");
        return r.Match ? 0 : 1;
    }

    static Dictionary<string, string> Flags(string[] args, params string[] allowed)
    {
        var flags = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 0; i < args.Length; i += 2)
        {
            if (!allowed.Contains(args[i]) || i + 1 >= args.Length || !flags.TryAdd(args[i], args[i + 1]))
                throw new ArgumentException("Unknown, repeated or incomplete option.");
        }
        return flags;
    }

    static PreflightOptions Options(Dictionary<string, string> flags)
    {
        string? exe = flags.GetValueOrDefault("--expect-exe");
        if (exe is not null && !CandidatePackage.IsSha256(exe)) throw new ArgumentException("--expect-exe needs 64 hex digits.");
        string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (string.IsNullOrEmpty(pf)) pf = Path.GetTempPath();
        return new(Path.Combine(pf, "PoeWin"), Path.Combine(pf, "PoeClients"), exe, Elevated: Preflight.IsElevated());
    }

    static int RunPreflight(string[] args)
    {
        var findings = Preflight.Run(Options(Flags(args, "--expect-exe")), DateTimeOffset.UtcNow);
        var ids = Identities();
        foreach (var f in findings) Console.WriteLine($"{f.Status,-5} {f.Id,-16} {Sanitizer.Clean(f.Detail, ids)}");
        Console.WriteLine(Evidence.Verdict(findings));
        return findings.Any(f => f.Status == "FAIL") ? 1 : 0;
    }

    static int CollectEvidence(string[] args)
    {
        var flags = Flags(args, "--out", "--package", "--revision", "--version", "--expect-exe");
        bool pkg = flags.ContainsKey("--package");
        if (flags.ContainsKey("--revision") != pkg || flags.ContainsKey("--version") != pkg)
            throw new ArgumentException("--package, --revision and --version go together.");
        var now = DateTimeOffset.UtcNow;
        var findings = Preflight.Run(Options(flags), now);
        CandidatePackage.Result? package = flags.TryGetValue("--package", out var folder)
            ? CandidatePackage.Verify(Path.GetFullPath(folder), flags["--revision"], flags["--version"]) : null;
        var bundle = Evidence.Build(findings, package, now, RuntimeInformation.OSDescription, Identities());
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string outDir = flags.TryGetValue("--out", out var o) ? Path.GetFullPath(o)
            : Path.Combine(local, "PoeAlpha", "evidence", now.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", System.Globalization.CultureInfo.InvariantCulture));
        Evidence.Write(outDir, bundle);
        Console.Write(bundle.Summary);
        Console.WriteLine("Evidence written to your profile (evidence.json, summary.txt). Read summary.txt before sharing it.");
        return findings.Any(f => f.Status == "FAIL") || package is { Trusted: false } ? 1 : 0;
    }

    internal static IReadOnlyList<string?> Identities() =>
        [Environment.UserName, Environment.MachineName, Environment.UserDomainName];
}
