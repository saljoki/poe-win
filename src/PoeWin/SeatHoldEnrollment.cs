using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Poe.Providers;
using Poe.Runtime.Windows.Collaboration;

namespace PoeWin;

// PoeWin.exe rooms-seat-hold <family> <seat SID> <host SID>. install\Enable-RoomSeats.ps1 runs it for each seat, under the
// installer's lock, after it created the hold folder. It adds a clear usage hold record the first time a seat is enrolled and
// never changes a record: only the owner's release does. SeatUsageHoldFile stays the one definition of the record.
internal static class SeatHoldEnrollment
{
    internal enum Outcome { Created, Kept, Missing, Unreadable }
    internal const int MissingExitCode = 3, UnreadableExitCode = 4;

    internal static string Folder
    {
        get
        {
            string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "PoeWin", "seat-holds");
            return Path.IsPathFullyQualified(folder) ? folder : throw new InvalidDataException("Missing ProgramData for native seat holds.");
        }
    }

    [SupportedOSPlatform("windows")]
    internal static int Run(string state, string family, string seat, string host)
    {
        if (!ChannelFiles.Elevated()) throw new UnauthorizedAccessException("Run rooms-seat-hold from an elevated console.");
        var key = SeatHoldKey.Create(family == "claude" ? NativeSeatProvider.Claude : NativeSeatProvider.Codex, seat);
        string folder = Folder;
        CheckFolder(folder, host);
        var outcome = Enroll(folder, state, key);
        CorrectOwners(folder);
        Console.WriteLine($"Usage hold {key.Id}: " + outcome switch
        {
            Outcome.Created => "record created.",
            Outcome.Kept => "existing record kept.",
            Outcome.Missing => "the record is missing and was not created again. The seat stays held.",
            _ => "the record cannot be read and was not changed. The seat stays held."
        });
        return outcome switch { Outcome.Missing => MissingExitCode, Outcome.Unreadable => UnreadableExitCode, _ => 0 };
    }

    // PoeWin.exe rooms-seat-hold-move <old host SID> <new host SID> <stage folder>, for Enable-RoomSeats.ps1 -MoveSeatHolds.
    [SupportedOSPlatform("windows")]
    internal static int RunMove(string state, string from, string host, string stageName)
    {
        if (!ChannelFiles.Elevated()) throw new UnauthorizedAccessException("Run rooms-seat-hold-move from an elevated console.");
        string folder = Folder, stage = Path.Combine(Path.GetDirectoryName(folder)!, stageName);
        if (!stageName.StartsWith("seat-holds.new-", StringComparison.Ordinal) || Path.GetFileName(stageName) != stageName)
            throw new ArgumentException("Invalid stage folder.");
        CheckFolder(Present(folder) ? folder : Aside(folder), from);
        CheckFolder(stage, host);
        var (retired, left) = Move(folder, stage, state, host);
        CorrectOwners(folder);
        foreach (var key in left) Console.WriteLine($"Usage hold {key.Id}: the record cannot be read and stays in {retired}.");
        Console.WriteLine($"Usage holds moved. The original records stay in {retired}.");
        return 0;
    }

    // The access rules themselves are checked by the installer before its first change (Assert-PoeSeatHoldLocation), because
    // CheckPrivate also trusts the account that runs it: here the operator, which the host does not trust.
    [SupportedOSPlatform("windows")]
    static void CheckFolder(string folder, string host)
    {
        RoomsPilot.CheckPrivate(new DirectoryInfo(folder), host);
        foreach (string file in Directory.GetFiles(folder)) RoomsPilot.CheckPrivate(new FileInfo(file), host);
    }

    // The host refuses a file that the operator's own account owns, so what this command created goes to Administrators.
    // A file that the host wrote stays the host's: its content must not pass for an administrator's.
    [SupportedOSPlatform("windows")]
    static void CorrectOwners(string folder)
    {
        using var user = WindowsIdentity.GetCurrent();
        foreach (string file in Directory.GetFiles(folder))
            if (user.User!.Equals(new FileInfo(file).GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier))))
                ChannelFiles.OwnByAdministrators(file);
    }

    // A record that is gone after an enrolment may have held the seat, so it is reported and never replaced by a clear one.
    // Every use of a hold leaves its lock file, so a lock or temporary file alone is a sign of a lost record too.
    internal static Outcome Enroll(string folder, string state, SeatHoldKey key)
    {
        string record = Record(folder, key);
        bool recorded = Present(record), used = Present(Marker(state, key)) || Present(record + ".lock") || Present(record + ".tmp");
        // First in every case: whatever happens to the hold folder later, this seat never counts as new again.
        Mark(state, key);
        if (recorded) return Readable(folder, key) ? Outcome.Kept : Outcome.Unreadable;
        if (used) return Outcome.Missing;
        SeatUsageHoldFile.Initialize(folder, key);
        return Outcome.Created;
    }

    // The marker is with the installer's state, not beside the record, so losing the whole hold folder is noticed.
    static void Mark(string state, SeatHoldKey key)
    {
        if (Present(Marker(state, key))) return;
        using var file = new FileStream(Marker(state, key), FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.WriteThrough);
        file.Flush(true);
    }

    // Moves the records from the folder of one Rooms host account to stage, a new folder for another. Returns where the
    // original folder is now, and the seats whose record cannot be read and was left there. Every seat it knows is marked
    // while it is still in place, so an interrupted move never makes one look new. The records are read only after the
    // folder has its other name: from then on the old host finds no record, launches nothing and changes none.
    internal static (string Retired, SeatHoldKey[] Left) Move(string folder, string stage, string state, string host)
    {
        string aside = Aside(folder);
        bool first = Present(folder);
        if (first && Present(aside)) throw new IOException($"{aside} exists from an earlier move.");
        var keys = Keys(first ? folder : aside);
        // The new host may change every record, so it cannot be a seat that they hold.
        if (keys.FirstOrDefault(key => key.AccountSid.Equals(host, StringComparison.OrdinalIgnoreCase)) is { } seat)
            throw new UnauthorizedAccessException($"The usage hold records name the new Rooms host as a seat ({seat.Id}).");
        foreach (var key in keys) Mark(state, key);
        if (first) Directory.Move(folder, aside);
        var recorded = keys.Where(key => Present(Record(aside, key))).ToLookup(key => Readable(aside, key));
        foreach (var key in recorded[true]) SeatUsageHoldFile.Copy(aside, stage, key);
        // Before the new folder is in use. A later move must never go on from these records, which then lack newer holds.
        string retired = $"{folder}.moved-{DateTime.UtcNow:yyyyMMdd'T'HHmmssfff'Z'}";
        Directory.Move(aside, retired);
        Directory.Move(stage, folder);
        return (retired, [.. recorded[false]]);
    }

    internal static string Aside(string folder) => folder + ".old";

    // An entry that names no seat stops the move: it may be the only sign of one.
    static SeatHoldKey[] Keys(string folder)
    {
        static SeatHoldKey? Key(string id)
        {
            try
            {
                return id.Split('-', 2) is [var name, var sid] && Enum.TryParse<NativeSeatProvider>(name, true, out var provider) &&
                    SeatHoldKey.Create(provider, sid) is var key && key.Id == id ? key : null;
            }
            catch (ArgumentException) { return null; }
        }
        return [.. new DirectoryInfo(folder).EnumerateFileSystemInfos().Select(entry =>
            entry is FileInfo && entry.Name.Split(".hold.json") is [var id, "" or ".lock" or ".tmp"] && Key(id) is { } key
                ? key : throw new InvalidDataException($"{entry.FullName} does not belong to a seat.")).Distinct()];
    }

    static bool Readable(string folder, SeatHoldKey key)
    {
        try { SeatUsageHoldFile.Open(folder, key).Read(); return true; }
        catch (InvalidDataException) { return false; }
    }

    static string Marker(string state, SeatHoldKey key) => Path.Combine(state, "seat-hold-" + key.Id);
    static string Record(string folder, SeatHoldKey key) => Path.Combine(folder, key.Id + ".hold.json");

    // Not File.Exists: an entry that cannot be read must stop enrolment instead of counting as absent.
    static bool Present(string path)
    {
        try { _ = File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
    }
}
