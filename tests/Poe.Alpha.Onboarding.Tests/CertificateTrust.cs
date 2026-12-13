using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Poe.Alpha.Onboarding;

/// <summary>Where a verified certificate is trusted. Tests use a recording sink; Windows uses CurrentUser\Root.</summary>
public interface ITrustSink { void Add(X509Certificate2 certificate); }

/// <summary>
/// Checks an exported server certificate against the SHA-256 the owner wrote down in the creating
/// session, and trusts exactly the certificate whose bytes were checked. The file is read once into
/// memory; the object built from those bytes is the one handed to the trust store, so a file swapped
/// after the check (for example in C:\Users\Public) is never what gets trusted.
/// </summary>
public static class CertificateTrust
{
    public const int MaxBytes = 64 * 1024;

    public sealed record Outcome(bool Match, string Code, string Detail);

    /// <summary>Read-only check (no trust change).</summary>
    public static Outcome Check(string path, string expectedSha256)
    {
        var (outcome, cert) = LoadVerified(path, expectedSha256);
        cert?.Dispose();
        return outcome;
    }

    /// <summary>Verify, then add the verified in-memory certificate to the sink. <paramref name="afterVerify"/> is a test seam.</summary>
    public static Outcome Trust(string path, string expectedSha256, ITrustSink sink, Action? afterVerify = null)
    {
        var (outcome, cert) = LoadVerified(path, expectedSha256);
        if (cert is null) return outcome;
        using (cert)
        {
            afterVerify?.Invoke();
            sink.Add(cert);
        }
        return new(true, "cert.trusted", "The checked certificate (from the bytes read once) is now trusted for your account. Delete the exported file.");
    }

    static (Outcome, X509Certificate2?) LoadVerified(string path, string expectedSha256)
    {
        if (!CandidatePackage.IsSha256(expectedSha256)) return (new(false, "cert.expected", "The expected value must be the 64 hex digits shown in the creating session."), null);
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path)) return (new(false, "cert.missing", "Give the full path of the exported .cer file."), null);
        byte[] bytes;
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var info = new FileInfo(path);
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || stream.Length is 0 or > MaxBytes)
                return (new(false, "cert.file", "The certificate file is a link, empty or too large. Delete it and export again."), null);
            bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
        }
        X509Certificate2 cert;
        try { cert = X509CertificateLoader.LoadCertificate(bytes); }
        catch (CryptographicException) { return (new(false, "cert.format", "The file is not a single certificate. Delete it and export again."), null); }
        if (!string.Equals(Convert.ToHexString(SHA256.HashData(cert.RawData)), expectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            cert.Dispose();
            return (new(false, "cert.mismatch", "The exported certificate does NOT match the value from the creating session. Do not trust it; follow the mismatch steps."), null);
        }
        return (new(true, "cert.match", "The exported certificate matches the value from the creating session."), cert);
    }

    /// <summary>The operator's own Trusted Root store. Windows asks the operator to confirm the addition.</summary>
    public sealed class CurrentUserRoot : ITrustSink
    {
        public void Add(X509Certificate2 certificate)
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Trusting a certificate is done on Windows only.");
            using var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
            store.Open(OpenFlags.ReadWrite | OpenFlags.OpenExistingOnly);
            store.Add(certificate);
        }
    }
}
