using System.Collections.Immutable;

namespace Poe.GitHub.Identity;

// Off unless the host says otherwise. Owners are the operators who may enrol agents and approve assignments; an empty
// list means nobody can, so a half-configured broker still does nothing useful.
public sealed record GitHubIdentityOptions(
    bool Enabled = false,
    ImmutableArray<Guid> OwnerActorIds = default,
    TimeSpan? RequestTimeout = null,
    TimeSpan? SettleTime = null)
{
    internal TimeSpan Timeout => RequestTimeout ?? TimeSpan.FromSeconds(20);
    // How long after a send GitHub is given before "not there" is believed. Longer than any request can live, so a
    // request that is still on its way is never mistaken for one that never happened.
    internal TimeSpan Settle => SettleTime ?? TimeSpan.FromMinutes(2);

    internal void Validate()
    {
        if (Timeout <= TimeSpan.Zero || Timeout > TimeSpan.FromSeconds(30) || Settle < TimeSpan.FromMinutes(1) || Settle > TimeSpan.FromHours(1) ||
            OwnerActorIds.IsDefaultOrEmpty || OwnerActorIds.Contains(Guid.Empty))
            throw new ArgumentException("Invalid GitHub identity options.");
    }
}

public enum BrokerStatus
{
    Done = 1,
    Refused = 2,        // GitHub was not changed
    Unknown = 3,        // a write was sent and its result is not known; reconcile, never resend
    Mismatched = 4      // GitHub has a result that is not what was asked for; the owner has to look
}

// Code is always one of Codes. Nothing GitHub, a signer or the transport said is ever copied into it.
public sealed record BrokerResult<T>(BrokerStatus Status, string Code, T? Value = null, DateTimeOffset? RetryAfterUtc = null) where T : class
{
    // The agent made this same request before. Nothing was posted for this one, and the result is that of the earlier one.
    public bool Repeated { get; init; }
}

// Every refusal and outcome the broker can report. Fixed text only, so no message can carry a secret or untrusted text.
public static class Codes
{
    public const string Ok = "ok";
    public const string Disabled = "broker.disabled";
    public const string Failed = "broker.failed";
    public const string StoreInUse = "store.in_use";

    public const string NotOwner = "caller.not_owner";
    public const string UnknownAgent = "caller.unknown_agent";
    public const string Revoked = "agent.revoked";

    public const string EnrolmentInvalid = "enrolment.invalid";
    public const string RepositoryForbidden = "enrolment.repository_forbidden";
    public const string RevisionStale = "enrolment.revision_stale";
    public const string EnrolmentImmutable = "enrolment.immutable";
    public const string AppTaken = "enrolment.app_taken";
    public const string InstallationTaken = "enrolment.installation_taken";
    public const string BotTaken = "enrolment.bot_taken";
    public const string KeyTaken = "enrolment.key_taken";

    public const string KeyMissing = "key.missing";
    public const string KeyMismatch = "key.mismatch";
    public const string KeyFailed = "key.failed";

    public const string InstallationMismatch = "installation.mismatch";
    public const string InstallationSuspended = "installation.suspended";
    public const string InstallationTooWide = "installation.too_wide";
    public const string BotMismatch = "identity.bot_mismatch";
    public const string TokenRepository = "token.repository_mismatch";
    public const string TokenPermissions = "token.permissions_mismatch";
    public const string TokenExpiry = "token.expiry_invalid";
    public const string CeilingExceeded = "permission.above_ceiling";

    public const string AssignmentInvalid = "assignment.invalid";
    public const string AssignmentDuplicate = "assignment.duplicate";
    public const string AssignmentUnknown = "assignment.unknown";
    public const string AssignmentExpired = "assignment.expired";
    public const string AssignmentWithdrawn = "assignment.withdrawn";
    public const string AssignmentSuperseded = "assignment.enrolment_changed";
    public const string AssignmentSpent = "assignment.budget_spent";
    public const string BranchTaken = "assignment.branch_taken";
    public const string WrongAgent = "assignment.wrong_agent";
    public const string WrongRole = "assignment.wrong_role";
    public const string WrongRepository = "assignment.wrong_repository";
    public const string WrongTarget = "assignment.wrong_target";
    public const string ApprovalInvalid = "approval.invalid";
    public const string ApprovalMismatch = "approval.mismatch";
    public const string ApprovalExpired = "approval.expired";
    public const string ApprovalReplayed = "approval.replayed";

    public const string RequestInvalid = "request.invalid";
    public const string TextCredential = "text.credential";
    public const string TextMarker = "text.marker_forged";

    public const string SelfReview = "review.self";
    public const string BuiltUnverified = "review.built_unverified";
    public const string BuiltChanged = "review.built_changed";
    public const string AuthorUnknown = "review.author_unknown";
    public const string StaleHead = "head.stale";
    public const string HeadMoved = "head.moved";
    public const string HeadUnverified = "head.unverified";
    public const string PullWrongRepository = "pull.wrong_repository";
    public const string PullNotOpen = "pull.not_open";
    public const string PullNotDraft = "pull.not_draft";
    public const string EffectMismatch = "effect.mismatch";

    public const string OperationProhibited = "operation.prohibited";
    public const string OperationUnknownId = "operation.not_found";
    public const string OperationConflict = "operation.conflict";
    public const string OperationUnknown = "operation.unknown";
    public const string OperationNotPerformed = "operation.not_performed";
    public const string OperationIntent = "operation.intent";
    public const string OperationInterrupted = "operation.interrupted";

    public const string RateLimited = "github.rate_limited";
    public const string Unauthorised = "github.unauthorised";
    public const string Forbidden = "github.forbidden";
    public const string NotFound = "github.not_found";
    public const string Rejected = "github.rejected";
    public const string Redirected = "github.redirected";
    public const string Unavailable = "github.unavailable";
    public const string TimedOut = "github.timed_out";
    public const string Malformed = "github.malformed";
    public const string TooLarge = "github.too_large";
    public const string Unexpected = "github.unexpected";
}

// The only exception the broker throws internally. It holds a fixed code and never an inner exception: a transport or
// signer exception can carry the request, and the request carries the credential.
// Uncertain means a write may have reached GitHub, so nobody may treat it as not done.
internal sealed class Refusal(string code, bool uncertain = false, DateTimeOffset? retryAfterUtc = null) : Exception(code)
{
    public string Code { get; } = code;
    public bool Uncertain { get; } = uncertain;
    public DateTimeOffset? RetryAfterUtc { get; } = retryAfterUtc;
}
