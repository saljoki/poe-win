using System.Runtime.Versioning;
using Poe.Providers;
using Poe.Runtime.Windows.Collaboration;

namespace PoeWin;

// PoeWin.exe rooms-seat-hold <family> <seat SID> <host SID>. install\Enable-RoomSeats.ps1 runs it for each seat, under the
// installer's lock, after it created the hold folder. It adds a clear usage hold record the first time a seat is enrolled and
// never changes a record: only the owner's release does. SeatUsageHoldFile stays the one definition of the record.
internal static class SeatHoldEnrollment
{
    internal enum Outcome { Created, Kept, Missing }
    internal const int MissingExitCode = 3;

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
        string[] Files() => [.. new[] { Record(folder, key), Record(folder, key) + ".lock" }.Where(Present)];
        // The host's own start-up checks, so an enrolment that succeeds is one the host accepts.
        RoomsPilot.CheckPrivate(new DirectoryInfo(folder), host);
        foreach (string file in Files()) RoomsPilot.CheckPrivate(new FileInfo(file), host);
        var outcome = Enroll(folder, state, key);
        // The host refuses a file that the administrator's own account owns.
        foreach (string file in Files()) ChannelFiles.OwnByAdministrators(file);
        Console.WriteLine($"Usage hold {key.Id}: " + outcome switch
        {
            Outcome.Created => "record created.",
            Outcome.Kept => "existing record kept.",
            _ => "the record is missing and was not created again. The seat stays held."
        });
        return outcome == Outcome.Missing ? MissingExitCode : 0;
    }

    // A record that is gone after an enrolment may have held the seat, so it is reported and never replaced by a clear one.
    internal static Outcome Enroll(string folder, string state, SeatHoldKey key)
    {
        string record = Record(folder, key), marker = Path.Combine(state, "seat-hold-" + key.Id);
        bool recorded = Present(record), enrolled = Present(marker);
        // Every use of a hold leaves its lock file, so a lock file alone is a sign of a lost record too.
        if (!recorded && (enrolled || Present(record + ".lock") || Present(record + ".tmp"))) return Outcome.Missing;
        // Mark first, as the desktop does: an interrupted enrolment then leaves the seat held. The marker is with the
        // installer's state, not beside the record, so losing the whole hold folder is noticed as well.
        if (!enrolled)
            using (var file = new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.WriteThrough))
                file.Flush(true);
        if (recorded) return Outcome.Kept;
        SeatUsageHoldFile.Initialize(folder, key);
        return Outcome.Created;
    }

    static string Record(string folder, SeatHoldKey key) => Path.Combine(folder, key.Id + ".hold.json");

    // Not File.Exists: an entry that cannot be read must stop enrolment instead of counting as absent.
    static bool Present(string path)
    {
        try { _ = File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
    }
}
