using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using Poe.Collaboration.Engine.Peer;
using Poe.Contracts;
using Poe.Runtime.Windows.Collaboration;

namespace PoeWin;

internal enum DesktopSnapshotKind { TrackedWorkingTree, StagedChanges, LastCommit }
internal sealed record DesktopSnapshotSource(string RepositoryPath, DesktopSnapshotKind Kind, string Focus = "");

// The trusted local snapshot reader supplies a fingerprint that includes Git state relevant to the selection.
// Context is the exact reviewed outbound text, including any omission markers inserted by the snapshot reader.
internal sealed record DesktopSnapshot(DesktopSnapshotSource Source, string Fingerprint, string Context);
// HoldDirectory has the seat's own hold record. Without it no hold of the seat can be released.
internal sealed record DesktopSeatEnrollment(INativeSeat Seat, AgentRegistration Approved, string EnrollmentFingerprint,
    Func<bool>? VerifyEnrollment = null, string? HoldDirectory = null, ISeatProcessProbe? Processes = null);
internal sealed record DesktopReviewedSeat(Participant Participant, long Revision, Guid ProviderId, string ModelId,
    string ExecutionProfile, NativeSeatProvider Provider, Guid AccountId, string EnrollmentFingerprint);
// The approved shape of a review by its number of reviewers. The consent stores the numbers and the sharing rule, so
// changing the two-reviewer row would invalidate every saved two-reviewer review.
internal sealed record DesktopReviewPlan(string Mode, int Rounds, int Turns, int Attempts, string Sharing)
{
    static readonly DesktopReviewPlan
        Single = new(AlphaRoomCreate.SingleMode, 2, 2, 5, "single-reviewer"),
        Pair = new(AlphaRoomCreate.RoundtableMode, 2, 5, 8, "room-only-after-independent-assessments");

    internal static DesktopReviewPlan For(int reviewers) => reviewers switch
    {
        1 => Single, 2 => Pair, _ => throw new ContractException(ErrorCode.InvalidInput)
    };
}

internal sealed record DesktopReview(Guid RoomId, Guid OwnerId, string Title, string Brief, DesktopSnapshot Snapshot,
    ImmutableArray<DesktopReviewedSeat> Seats, int DeadlineMinutes, int RoundCount, int TurnCount, int TurnTimeoutSeconds,
    int ContextBytes, int MaxAttempts, string PeerSharing)
{
    internal const string PolicyVersion = "desktop.roundtable.v1";
    internal const int TurnSeconds = 45;
    internal string ConsentDigest => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(this)));
}

// The diagnostic is consumed only by the desktop session’s allow-listed status messages. ReleasableHold is the one hold that
// the owner may release now, by the confirmation that its reason needs.
internal sealed record DesktopSeatView(Guid AgentId, Guid ProviderId, string ModelId, NativeSeatProvider Provider,
    long Revision, NativeSeatAvailability Availability, bool Held = false, string? Diagnostic = null, bool ChecksSignIn = false,
    AlphaAccountHold? ReleasableHold = null);
