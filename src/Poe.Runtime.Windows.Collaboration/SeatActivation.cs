using System.Collections.Immutable;
using System.Text.RegularExpressions;
using Poe.Providers;

namespace Poe.Runtime.Windows.Collaboration;

// Decision 17: the open risks that the owner must accept, in writing, before the host starts with a seat.
public static class SeatRisks
{
    public const string CodexApplyPatchReads = "codex.apply_patch_reads";

    public static ImmutableArray<string> Required(NativeFamily family) => family switch {
        NativeFamily.Claude => [],
        NativeFamily.Codex => [CodexApplyPatchReads],
        _ => throw new ArgumentOutOfRangeException(nameof(family))
    };

    // Every code on the family's list must be present, and no other code may be.
    public static void Check(NativeFamily family, IReadOnlyCollection<string>? accepted)
    {
        var codes = accepted ?? [];
        var required = Required(family);
        foreach (var code in codes)
        {
            if (code is null || !required.Contains(code, StringComparer.Ordinal))
                throw new InvalidDataException($"Rooms seat {Name(family)} lists accepted risk {code ?? "null"}, which is not a risk of that family.");
            if (codes.Count(c => c == code) > 1)
                throw new InvalidDataException($"Rooms seat {Name(family)} lists accepted risk {code} more than once.");
        }
        foreach (var code in required)
            if (!codes.Contains(code, StringComparer.Ordinal))
                throw new InvalidDataException($"Rooms seat {Name(family)} requires the owner to accept risk {code} in AcceptedRisks.");
    }

    internal static string Name(NativeFamily family) => family switch {
        NativeFamily.Claude => "claude", NativeFamily.Codex => "codex", _ => throw new ArgumentOutOfRangeException(nameof(family))
    };
}

// Decision 15: how the host reaches a seat. TaskName is the on-demand task that runs the installed
// PoeWin.exe rooms-seat <family> as the seat account; TicketDirectory holds the seat's enrolment
// record and the host's ticket; BrokerImage is the installed, versioned PoeWin.exe that must be
// the pipe client; HostSid is the ordinary account that runs the host.
public sealed record SeatActivationSettings(string TaskName, string TicketDirectory, string BrokerImage, string HostSid);

// Decision 14: the only public route to a launch. It holds a validated seat with operator consent,
// the family's complete accepted-risk set and the host's activation settings.
public sealed class SeatActivation
{
    public WindowsSeat Seat { get; }
    public ImmutableArray<string> AcceptedRisks { get; }
    public SeatActivationSettings Settings { get; }

    SeatActivation(WindowsSeat seat, ImmutableArray<string> risks, SeatActivationSettings settings)
    {
        Seat = seat; AcceptedRisks = risks; Settings = settings;
    }

    public static SeatActivation Create(WindowsSeat seat, IEnumerable<string>? acceptedRisks, SeatActivationSettings settings, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(seat);
        ArgumentNullException.ThrowIfNull(settings);
        seat.Validate((clock ?? TimeProvider.System).GetUtcNow());
        var risks = (acceptedRisks ?? []).ToImmutableArray();
        SeatRisks.Check(seat.Family, risks);
        CheckSettings(seat, settings);
        return new(seat, risks, settings);
    }

    static readonly Regex LocalSid = new(@"\AS-1-5-21-(?:[1-9][0-9]{0,9}-){3}[1-9][0-9]{0,9}\z", RegexOptions.CultureInvariant);
    static readonly Regex Installed = new(@"\A(?<root>[A-Za-z]:\\(?:[^\\/:*?""<>|\x00-\x1f]+\\)*PoeWin)\\[0-9A-Fa-f]{64}\\PoeWin\.exe\z",
        RegexOptions.CultureInvariant);

    internal static void CheckSettings(WindowsSeat seat, SeatActivationSettings settings)
    {
        string family = seat.FamilyName;
        string task = "PoeRooms-Seat-" + (seat.Family == NativeFamily.Claude ? "Claude" : "Codex");
        var image = Installed.Match(settings.BrokerImage ?? "");
        if (settings.TaskName != task)
            throw new ArgumentException("The seat task must be " + task + ".");
        if (!image.Success || settings.BrokerImage!.Contains(@"\..\", StringComparison.Ordinal) || settings.BrokerImage.Contains(@"\.\", StringComparison.Ordinal))
            throw new ArgumentException("The seat broker must be the installed, versioned PoeWin.exe.");
        if (!string.Equals(settings.TicketDirectory, image.Groups["root"].Value + @"\rooms-seat-" + family, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The seat ticket directory must be rooms-seat-" + family + " in the installation.");
        if (settings.HostSid is null || !LocalSid.IsMatch(settings.HostSid) || string.Equals(settings.HostSid, seat.AccountSid, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The Rooms host must be a local account other than the seat.");
    }
}
