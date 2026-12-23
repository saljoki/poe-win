using System.Globalization;

namespace Poe.GitHub.Identity;

// What the owner approved one agent to do. A builder works on an issue and a branch (or on an existing pull request); a
// reviewer works on one pull request. The agent names an assignment, never a repository, number or branch, so there is
// nothing for it to get wrong or to widen.
public sealed record Assignment(
    Guid AssignmentId,
    Guid AgentId,
    long EnrolmentRevision,
    AgentRoles Role,
    long RepositoryId,
    string Repository,
    int? Issue,
    string? Branch,
    string? BaseBranch,
    int? PullRequest,
    string PlanDigest,          // the approved plan this belongs to (for example an Engineering plan digest)
    int MaxWrites,
    DateTimeOffset ExpiresUtc)
{
    internal const int WriteCeiling = 20;
    internal static readonly TimeSpan LongestLife = TimeSpan.FromDays(7);

    // The digest the owner approves and the agent's host presents with every write. It covers every field.
    public string Digest => Identity.Digest.Of("poe.github.assignment.v1",
        AssignmentId.ToString("D"), AgentId.ToString("D"), Identity.Digest.Text(EnrolmentRevision), Identity.Digest.Text((int)Role),
        Identity.Digest.Text(RepositoryId), Repository, Identity.Digest.Text(Issue), Branch, BaseBranch, Identity.Digest.Text(PullRequest),
        PlanDigest, Identity.Digest.Text(MaxWrites), ExpiresUtc.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));

    internal void Validate()
    {
        bool shape = Role switch
        {
            AgentRoles.Builder => Issue is not null || PullRequest is not null || Branch is not null,
            AgentRoles.Reviewer => PullRequest is not null && Issue is null && Branch is null,
            _ => false
        };
        // The base only says where the owner may merge later. Nothing here can write to it, or to the branch.
        bool branches = Branch is null ? BaseBranch is null : Names.AgentBranch(Branch) && Names.Branch(BaseBranch) && Branch != BaseBranch && PullRequest is null;
        if (!shape || !branches || AssignmentId == Guid.Empty || AgentId == Guid.Empty || EnrolmentRevision < 1 || RepositoryId < 1 ||
            !Names.Repository(Repository) || Issue is < 1 || PullRequest is < 1 || !Names.Digest(PlanDigest) ||
            MaxWrites is < 1 or > WriteCeiling || ExpiresUtc.Offset != TimeSpan.Zero)
            throw new Refusal(Codes.AssignmentInvalid);
        // The claim publishes both names, and the store and its audit keep them.
        if (Branch is not null && (TextRules.LooksSecret(Branch) || TextRules.LooksSecret(BaseBranch!))) throw new Refusal(Codes.TextCredential);
    }
}

// The owner's single-use decision on one exact assignment. ApprovalId is spent when the assignment is stored.
public sealed record AssignmentApproval(Guid ApprovalId, string AssignmentDigest, DateTimeOffset ApprovedUtc)
{
    internal static readonly TimeSpan Life = TimeSpan.FromHours(1);
}

public enum CommentTarget { Issue = 1, PullRequest = 2 }
public enum ReviewVerdict { Approve = 1, RequestChanges = 2, Comment = 3 }

// ApprovalDigest is the assignment digest the owner approved. HeadSha is the exact commit the agent built or reviewed.
public sealed record ClaimRequest(Guid AssignmentId, string ApprovalDigest);
public sealed record CommentRequest(Guid AssignmentId, string ApprovalDigest, CommentTarget On, string Text);
public sealed record DraftPullRequest(Guid AssignmentId, string ApprovalDigest, string HeadSha, string Title, string Body);
public sealed record ReviewRequest(Guid AssignmentId, string ApprovalDigest, string HeadSha, ReviewVerdict Verdict, string Body);

public enum OperationState
{
    Intended = 1,       // written before the send; still this after a crash
    Done = 2,
    Refused = 3,        // GitHub rejected this exact content
    Unknown = 4,        // sent, result not known
    NotPerformed = 5,   // known not to have happened; may be submitted again
    Mismatched = 6      // happened, but not as asked
}

public enum HeadCheck { None = 0, Unverified = 1, Unchanged = 2, Moved = 3 }

public sealed record OperationReceipt(string OperationId, string Action, OperationState State, int? Number, long? GitHubId, string? HeadSha, HeadCheck Head);

internal enum OperationKind { Claim = 1, IssueComment = 2, PullComment = 3, DraftPull = 4, Review = 5 }

// One write, fully described. Everything reconciliation needs is stored; the text is not, only its digest.
internal sealed record Operation(OperationKind Kind, string Text)
{
    public int? Number { get; init; }           // the issue or pull request; none yet for a new pull request
    public string? Branch { get; init; }
    public string? BaseBranch { get; init; }
    public string? HeadSha { get; init; }
    public ReviewVerdict? Verdict { get; init; }
    public string? Title { get; init; }

    string Content => Digest.Of("poe.github.content.v1", Kind.ToString(), Digest.Text(Number), Branch, BaseBranch, HeadSha, Verdict?.ToString(), Title, Text);

    // What an assignment may do once: one claim, one pull request, one review of each head. Comments may repeat, but not the
    // same comment. A different request for a slot already used is a conflict, not a second write.
    public string Slot => Kind switch
    {
        OperationKind.Claim => "claim",
        OperationKind.DraftPull => "pull",
        OperationKind.Review => "review:" + HeadSha,
        // GitHub has one list of comments for an issue and the pull request of the same number, so the name does not count.
        _ => "comment:" + Digest.Of("poe.github.comment.v1", Digest.Text(Number), Text)
    };

    // The same request always has the same id. The id goes into the published text, so a write whose answer was lost can be
    // found on GitHub again.
    public string Id(Guid assignment) => Digest.Of("poe.github.operation.v1", assignment.ToString("D"), Slot, Content)[..32];

    public static PermissionSet Needs(OperationKind kind) => kind switch
    {
        OperationKind.Claim or OperationKind.IssueComment => PermissionSet.Of("issues:write"),
        OperationKind.DraftPull => PermissionSet.Of("contents:read", "pull_requests:write"),
        _ => PermissionSet.Of("pull_requests:write")
    };

    public static PermissionSet NeedsToFind(OperationKind kind) => kind is OperationKind.Claim or OperationKind.IssueComment
        ? PermissionSet.Of("issues:read") : PermissionSet.Of("pull_requests:read");

    public static string Action(OperationKind kind) => kind switch
    {
        OperationKind.Claim => "claim",
        OperationKind.IssueComment or OperationKind.PullComment => "comment",
        OperationKind.DraftPull => "draft_pull",
        _ => "review"
    };
}
