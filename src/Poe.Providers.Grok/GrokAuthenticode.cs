// The same offline Authenticode check as Poe.Providers.Google (C17C), under Grok-specific names so a file that imports
// both namespaces is never ambiguous. Each provider package keeps its own copy in its own
// namespace until a shared operator library exists (requested on #126); keep the two identical.
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Poe.Providers.Grok;

// The Authenticode signature of an executable, as Windows reports it, for the operator's pin candidate. Evidence for the
// reviewer only: a pin is the file's hashes, and nothing at runtime trusts a publisher name in place of them.
// Status is one of "valid", "unsigned", "invalid" or "not-available" (no WinVerifyTrust outside Windows).
public sealed record GrokAuthenticodeResult(string Status, string? Publisher, string? Thumbprint)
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
        int status = WinVerify(held, path);
        if (status is NoSignature or SubjectFormUnknown or ProviderUnknown) return new("unsigned", null, null);
        if (status != 0) return new("invalid", null, null);
        try
        {
#pragma warning disable SYSLIB0057 // The signer certificate embedded in a signed file; WinVerifyTrust above verified it.
            using var signer = new X509Certificate2(X509Certificate.CreateFromSignedFile(path));
#pragma warning restore SYSLIB0057
            return new("valid", signer.GetNameInfo(X509NameType.SimpleName, false), signer.Thumbprint);
        }
        catch (Exception e) when (e is CryptographicException or IOException or UnauthorizedAccessException)
        {
            return new("invalid", null, null);
        }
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

    // The raw WinVerifyTrust result, for diagnostics in the offline checks.
    internal static int WinVerify(FileStream held, string path)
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
            data.StateAction = 2; // WTD_STATEACTION_CLOSE
            WinVerifyTrust(IntPtr.Zero, ref action, ref data);
            return result;
        }
        finally
        {
            if (fileInfo != IntPtr.Zero) Marshal.FreeCoTaskMem(fileInfo);
            Marshal.FreeCoTaskMem(pathText);
            if (added) handle.DangerousRelease();
        }
    }
}
