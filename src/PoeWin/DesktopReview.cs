using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using Poe.Contracts;
using Poe.Runtime.Windows.Collaboration;

namespace PoeWin;

internal enum DesktopSnapshotKind { TrackedWorkingTree, StagedChanges, LastCommit }
internal sealed record DesktopSnapshotSource(string RepositoryPath, DesktopSnapshotKind Kind, string Focus = "");

// The trusted local snapshot reader supplies a fingerprint that includes Git state relevant to the selection.
// Context is the exact reviewed outbound text, including any omission markers inserted by the snapshot reader.
internal sealed record DesktopSnapshot(DesktopSnapshotSource Source, string Fingerprint, string Context);
internal sealed record DesktopSeatEnrollment(INativeSeat Seat, AgentRegistration Approved, string EnrollmentFingerprint,
    Func<bool>? VerifyEnrollment = null);
internal sealed record DesktopReviewedSeat(Participant Participant, long Revision, Guid ProviderId, string ModelId,
    string ExecutionProfile, NativeSeatProvider Provider, Guid AccountId, string EnrollmentFingerprint);
internal sealed record DesktopReview(Guid RoomId, Guid OwnerId, string Title, string Brief, DesktopSnapshot Snapshot,
    ImmutableArray<DesktopReviewedSeat> Seats, int DeadlineMinutes, int RoundCount, int TurnCount, int TurnTimeoutSeconds,
    int ContextBytes, int MaxAttempts, string PeerSharing)
{
    internal const string PolicyVersion = "desktop.roundtable.v1";
    internal const string Sharing = "room-only-after-independent-assessments";
    internal const int Rounds = 2, Turns = 5, TurnSeconds = 45, Attempts = 8;
    internal string ConsentDigest => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(this)));
}

// The diagnostic is consumed only by the desktop session’s allow-listed status messages.
internal sealed record DesktopSeatView(Guid AgentId, Guid ProviderId, string ModelId, NativeSeatProvider Provider,
    long Revision, NativeSeatAvailability Availability, bool Held = false, string? Diagnostic = null, bool ChecksSignIn = false);
