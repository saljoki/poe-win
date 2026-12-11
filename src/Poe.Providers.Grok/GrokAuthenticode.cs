// The same offline Authenticode check as Poe.Providers.Google (C17C), under Grok-specific names so a file that imports
// both namespaces is never ambiguous. Keep the two identical until a shared operator library exists (requested on #126).
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Poe.Providers.Grok;

// The Authenticode signature of an executable, as Windows reports it, for the operator's pin candidate. Evidence for the
// reviewer only: a pin is the file's hashes, and nothing at runtime trusts a publisher name in place of them.
// Status is one of "valid", "unsigned", "invalid" or "not-available" (no WinVerifyTrust outside Windows). Publisher,
// Thumbprint and Subject (the signer's distinguished name as a sorted set of TYPE=value parts) are read from the signer
// of that same verification, on the same open handle the hashes were read from, before its state is closed; Timestamped
// says whether that signature carries a timestamp countersignature.
public sealed record GrokAuthenticodeResult(string Status, string? Publisher, string? Thumbprint, string? Subject = null, bool Timestamped = false)
{
    public static readonly GrokAuthenticodeResult NotAvailable = new("not-available", null, null);
}

internal static class GrokAuthenticode
{
    // Verifies the signature of the file behind an open handle (the same handle the hashes were read from), offline: no
    // revocation check and no network retrieval, so the result is what the machine itself can establish.
    internal static GrokAuthenticodeResult Verify(FileStream held, string path)
    {
        if (!OperatingSystem.IsWindows()) return GrokAuthenticodeResult.NotAvailable;
        var (status, signer, timestamped) = WinVerifySigner(held, path);
        using (signer)
        {
            if (status is NoSignature or SubjectFormUnknown or ProviderUnknown) return new("unsigned", null, null);
            if (status != 0 || signer is null) return new("invalid", null, null);
            return new("valid", signer.GetNameInfo(X509NameType.SimpleName, false), signer.Thumbprint, RdnSet(signer.SubjectName), timestamped);
        }
    }

    // The distinguished name as a sorted, comma-separated set of TYPE=value (C, ST, L, O, OU, CN, or the OID), so two names
    // compare equal whatever their order, as xAI's installer compares its accepted signer.
    internal static string? RdnSet(X500DistinguishedName name)
    {
        var parts = new List<string>();
        foreach (var rdn in name.EnumerateRelativeDistinguishedNames())
        {
            if (rdn.HasMultipleElements) return null;
            string type = rdn.GetSingleElementType().Value switch {
                "2.5.4.6" => "C", "2.5.4.8" => "ST", "2.5.4.7" => "L", "2.5.4.10" => "O", "2.5.4.11" => "OU", "2.5.4.3" => "CN", var oid => oid ?? "?" };
            parts.Add(type + "=" + Escape(rdn.GetSingleElementValue() ?? ""));
        }
        parts.Sort(StringComparer.Ordinal);
        return string.Join(", ", parts);
    }

    // RFC 4514 escaping of an attribute value, so a value holding a separator ("X Corp., ST=Texas") can never read as two
    // parts: the joined set stays an exact structural comparison of type/value pairs.
    static string Escape(string value)
    {
        var text = new System.Text.StringBuilder(value.Length);
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c is ',' or '+' or '"' or '\\' or '<' or '>' or ';' or '=' || (c is ' ' or '#' && i == 0) || (c == ' ' && i == value.Length - 1))
                text.Append('\\');
            if (char.IsControl(c)) text.Append('\\').Append(((int)c).ToString("x2")); else text.Append(c);
        }
        return text.ToString();
    }

    const int NoSignature = unchecked((int)0x800B0100), SubjectFormUnknown = unchecked((int)0x800B0003), ProviderUnknown = unchecked((int)0x800B0001);
    static readonly Guid GenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

    [StructLayout(LayoutKind.Sequential)]
    struct FileInfo { public uint Size; public IntPtr Path; public IntPtr File; public IntPtr KnownSubject; }

    [StructLayout(LayoutKind.Sequential)]
    struct TrustData
    {
        public uint Size; public IntPtr PolicyCallbackData, SipClientData; public uint UiChoice, RevocationChecks, UnionChoice;
        public IntPtr File; public uint StateAction; public IntPtr StateData, UrlReference; public uint ProviderFlags, UiContext;
        public IntPtr SignatureSettings;
    }

    [DllImport("wintrust.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    static extern int WinVerifyTrust(IntPtr window, ref Guid action, ref TrustData data);
    [DllImport("wintrust.dll", ExactSpelling = true)]
    static extern IntPtr WTHelperProvDataFromStateData(IntPtr stateData);
    [DllImport("wintrust.dll", ExactSpelling = true)]
    static extern IntPtr WTHelperGetProvSignerFromChain(IntPtr providerData, uint signer, [MarshalAs(UnmanagedType.Bool)] bool counterSigner, uint counterSignerIndex);
    [DllImport("wintrust.dll", ExactSpelling = true)]
    static extern IntPtr WTHelperGetProvCertFromChain(IntPtr signer, uint certificate);

    // The raw WinVerifyTrust result, for diagnostics in the offline checks.
    internal static int WinVerify(FileStream held, string path) { var (status, signer, _) = WinVerifySigner(held, path); signer?.Dispose(); return status; }

    // WinVerifyTrust on the held handle, and, while its state is still open, the leaf certificate of the signer it verified
    // (CRYPT_PROVIDER_CERT.pCert of signer 0, certificate 0) and whether that signer has a countersignature (a timestamp).
    static (int Status, X509Certificate2? Signer, bool Timestamped) WinVerifySigner(FileStream held, string path)
    {
        IntPtr pathText = Marshal.StringToCoTaskMemUni(path), fileInfo = IntPtr.Zero;
        bool added = false;
        var handle = held.SafeFileHandle;
        try
        {
            handle.DangerousAddRef(ref added);
            var info = new FileInfo { Size = (uint)Marshal.SizeOf<FileInfo>(), Path = pathText, File = handle.DangerousGetHandle() };
            fileInfo = Marshal.AllocCoTaskMem(Marshal.SizeOf<FileInfo>());
            Marshal.StructureToPtr(info, fileInfo, false);
            var action = GenericVerifyV2;
            // WTD_UI_NONE, WTD_REVOKE_NONE, WTD_CHOICE_FILE, WTD_STATEACTION_VERIFY; WTD_REVOCATION_CHECK_NONE | WTD_CACHE_ONLY_URL_RETRIEVAL.
            var data = new TrustData { Size = (uint)Marshal.SizeOf<TrustData>(), UiChoice = 2, RevocationChecks = 0, UnionChoice = 1,
                File = fileInfo, StateAction = 1, ProviderFlags = 0x10 | 0x1000 };
            int result = WinVerifyTrust(IntPtr.Zero, ref action, ref data);
            X509Certificate2? signer = null;
            bool timestamped = false;
            try
            {
                if (result == 0 && data.StateData != IntPtr.Zero)
                {
                    IntPtr provider = WTHelperProvDataFromStateData(data.StateData);
                    IntPtr signerData = provider == IntPtr.Zero ? IntPtr.Zero : WTHelperGetProvSignerFromChain(provider, 0, false, 0);
                    IntPtr leaf = signerData == IntPtr.Zero ? IntPtr.Zero : WTHelperGetProvCertFromChain(signerData, 0);
                    // CRYPT_PROVIDER_CERT { DWORD cbStruct; PCCERT_CONTEXT pCert; ... }: pCert follows the size, pointer-aligned.
                    IntPtr context = leaf == IntPtr.Zero ? IntPtr.Zero : Marshal.ReadIntPtr(leaf, IntPtr.Size);
                    if (context != IntPtr.Zero) signer = new X509Certificate2(context);
                    timestamped = provider != IntPtr.Zero && WTHelperGetProvSignerFromChain(provider, 0, true, 0) != IntPtr.Zero;
                }
            }
            catch (CryptographicException) { signer?.Dispose(); signer = null; }
            finally
            {
                data.StateAction = 2; // WTD_STATEACTION_CLOSE
                WinVerifyTrust(IntPtr.Zero, ref action, ref data);
            }
            return (result, signer, timestamped);
        }
        finally
        {
            if (fileInfo != IntPtr.Zero) Marshal.FreeCoTaskMem(fileInfo);
            Marshal.FreeCoTaskMem(pathText);
            if (added) handle.DangerousRelease();
        }
    }
}
