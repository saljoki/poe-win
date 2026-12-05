using Poe.Contracts;
using Poe.Providers;

namespace Poe.Runtime.Windows.Collaboration;

// One entry of a folder's discretionary ACL, with its ACE flags. An entry that is not a plain allow or deny
// entry is recorded as an allow entry for an unknown SID with every right, so it can only refuse.
internal sealed record FolderAce(bool Allow, string Sid, int Mask, bool InheritOnly, int Flags = 0);
internal sealed record FolderEvidence(bool Exists, bool PlainDirectory, string? OwnerSid, bool DaclPresent, IReadOnlyList<FolderAce> Aces);

// Decision 18, codex.system_config_parent: %ProgramData%\OpenAI must exist as a plain directory,
// be owned by Administrators, SYSTEM or TrustedInstaller, and grant nobody else a right to create,
// write, delete or change permissions. Only then does the absence of OpenAI\Codex mean anything.
internal static class ProgramDataAccess
{
    internal const string SystemSid = "S-1-5-18", Administrators = "S-1-5-32-544",
        TrustedInstaller = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
    // FILE_ADD_FILE, FILE_ADD_SUBDIRECTORY, FILE_WRITE_EA, FILE_DELETE_CHILD, FILE_WRITE_ATTRIBUTES,
    // DELETE, WRITE_DAC, WRITE_OWNER, MAXIMUM_ALLOWED, GENERIC_ALL and GENERIC_WRITE.
    internal const int WriteRights = 0x2 | 0x4 | 0x10 | 0x40 | 0x100 | 0x10000 | 0x40000 | 0x80000 | 0x02000000 | 0x10000000 | 0x40000000;

    internal static bool IsTrusted(string? sid) => sid is SystemSid or Administrators or TrustedInstaller;

    // Inherit-only entries count as well: they decide what a child created later would grant.
    internal static bool Safe(FolderEvidence evidence) =>
        evidence.Exists && evidence.PlainDirectory && IsTrusted(evidence.OwnerSid) && evidence.DaclPresent &&
        !evidence.Aces.Any(ace => ace.Allow && !IsTrusted(ace.Sid) && (ace.Mask & WriteRights) != 0);
}

internal sealed record SeatProcess(uint Pid, uint ParentPid, string Name, string? Sid);

// Lists every process on the machine with its owner where the observer can establish it.
internal interface ISeatProcessProbe
{
    IReadOnlyList<SeatProcess> List();
}

// Decision 19: before the job exists, nothing may run under the seat account except this worker
// and its own console host. A list that cannot be read refuses. A process whose owner cannot be
// established (the worker is not an administrator and may not open every token) is treated as not
// the seat's: this check catches left-over processes, not a hostile one.
internal static class SeatOccupancy
{
    internal const string Diagnostic = "runtime.seat_busy";

    internal static IReadOnlyList<SeatProcess> Others(IEnumerable<SeatProcess> processes, uint self, string seatSid) =>
        processes.Where(p => string.Equals(p.Sid, seatSid, StringComparison.OrdinalIgnoreCase) && p.Pid != self &&
            !(p.ParentPid == self && string.Equals(p.Name, "conhost.exe", StringComparison.OrdinalIgnoreCase))).ToList();

    // A process that is already exiting (a previous turn's console host, for example) gets a short
    // settling period. Anything still present afterwards refuses the turn.
    internal static async Task<TurnResult?> CheckAsync(ISeatProcessProbe probe, uint self, string seatSid, TimeSpan settle,
        Action<IReadOnlyList<SeatProcess>>? busy, CancellationToken cancel)
    {
        var until = DateTimeOffset.UtcNow + settle;
        while (true)
        {
            IReadOnlyList<SeatProcess> others;
            try { others = Others(probe.List(), self, seatSid); }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                busy?.Invoke([]);
                return WindowsTurnLauncher.Stop(TurnStatus.Denied, Diagnostic);
            }
            if (others.Count == 0) return null;
            if (DateTimeOffset.UtcNow >= until)
            {
                busy?.Invoke(others);
                return WindowsTurnLauncher.Stop(TurnStatus.Denied, Diagnostic);
            }
            await Task.Delay(TimeSpan.FromMilliseconds(200), cancel);
        }
    }
}

// The seat worker's checks before the client exists, in this order: decision 19 first, because it
// may wait for a settling process; then decisions 6a and 18, so a process that exits during that wait
// cannot have changed a source after it was checked; then start, with nothing that waits in between.
internal static class SeatPreflight
{
    internal static async Task<TurnResult> RunAsync(Func<Task<TurnResult?>> occupancy, NativeFamily family, IManagedPolicyProbe probe,
        Action<ManagedPolicyFinding>? refused, Func<Task<TurnResult>> start)
    {
        var busy = await occupancy();
        if (busy != null) return busy;
        return await ManagedPolicy.GuardAsync(family, probe, refused, start, ManagedPolicy.SeatSources);
    }
}

// One group or privilege of a token with its attribute bits. The rule below ignores the attributes:
// a deny-only group and a disabled privilege refuse as surely as enabled ones.
internal sealed record HostTokenEntry(string Name, uint Attributes);
internal sealed record HostTokenFacts(IReadOnlyList<HostTokenEntry> Groups, IReadOnlyList<HostTokenEntry> Privileges);

// Revision 3, decision 26 as amended after the audit: with Seats configured the host refuses to start if
// its own token carries the Administrators or Backup Operators group in any form, enabled or deny-only
// (a filtered administrator token lists Administrators as deny-only), or holds any privilege below,
// enabled or not. An ordinary account's token (SeChangeNotify, SeShutdown, SeUndock,
// SeIncreaseWorkingSet, SeTimeZone) passes. This closes the gap that enrolment checks direct membership only.
internal static class HostTokenRule
{
    internal const string BackupOperators = "S-1-5-32-551";
    internal static readonly string[] Groups = [ProgramDataAccess.Administrators, BackupOperators];
    internal static readonly string[] Privileges = [
        "SeTcbPrivilege", "SeCreateTokenPrivilege", "SeAssignPrimaryTokenPrivilege", "SeLoadDriverPrivilege", "SeDebugPrivilege",
        "SeBackupPrivilege", "SeRestorePrivilege", "SeTakeOwnershipPrivilege", "SeImpersonatePrivilege"];

    static string GroupName(string sid) => sid == BackupOperators ? "Backup Operators" : "Administrators";

    // The reason the host refuses, or null when the token passes.
    internal static string? Refusal(HostTokenFacts token)
    {
        foreach (var group in token.Groups)
            if (Groups.FirstOrDefault(g => string.Equals(g, group.Name, StringComparison.OrdinalIgnoreCase)) is { } sid)
                return $"carries the {GroupName(sid)} group (enabled or deny-only)";
        foreach (var privilege in token.Privileges)
            if (Privileges.FirstOrDefault(p => string.Equals(p, privilege.Name, StringComparison.OrdinalIgnoreCase)) is { } name)
                return $"holds {name} (enabled or not)";
        return null;
    }
}
