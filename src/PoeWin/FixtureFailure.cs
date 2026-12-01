using System.ComponentModel;

namespace PoeWin;

internal enum FixtureStage { Paths=1, Credential, Ledger, Canary, Child, Readiness }

internal static class FixtureFailure
{
    // Preserve the stage and low error word through GetExitCodeProcess. The prefix
    // distinguishes fixture diagnostics from CLR, Win32 and NTSTATUS exit codes.
    const int Prefix = 0x46000000;
    internal static int Code(FixtureStage stage, Exception? error = null)
    {
        int detail = error is Win32Exception native ? native.NativeErrorCode : error?.HResult ?? 0;
        return Prefix | (int)stage << 16 | (detail & 0xffff);
    }

    internal static string Describe(uint code)
    {
        if ((code >> 24) != Prefix >> 24) return $"Fixture exited with code {code} (0x{code:X8})";
        uint detail = code & 0xffff;
        string cause = (FixtureStage)((code >> 16) & 0xff) switch {
            FixtureStage.Paths => "Fixture could not resolve its installation or workspace",
            FixtureStage.Credential => detail == 0 ? "Fixture could read the worker credential" : "Fixture could not verify worker credential denial",
            FixtureStage.Ledger => detail == 0 ? "Fixture could write the ledger" : "Fixture could not verify ledger write denial",
            FixtureStage.Canary => detail == 0 ? "Fixture could write the ordinary worker canary" : "Fixture could not verify canary write denial",
            FixtureStage.Child => "Fixture could not start its child",
            FixtureStage.Readiness => "Fixture could not write its ready marker",
            _ => $"Unknown fixture exit 0x{code:X8}"
        };
        return detail == 0 ? cause : $"{cause} (error 0x{detail:X4})";
    }
}
