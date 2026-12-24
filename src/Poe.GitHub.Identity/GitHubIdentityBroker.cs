using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Globalization;
using Poe.Contracts;

namespace Poe.GitHub.Identity;

public sealed record PullRequestView(int Number, bool Open, bool Draft, bool Merged, DateTimeOffset CreatedUtc, DateTimeOffset? MergedUtc,
    string HeadBranch, string HeadSha, string BaseBranch, long? AuthorId, Guid? AuthorAgentId, string UntrustedTitle, string UntrustedBody)
{
    // GitHub has more of the title, the body or a branch name than is given here.
    public bool TextCut { get; init; }
}
public sealed record ReviewView(long Id, long? ReviewerId, Guid? ReviewerAgentId, string State, string? CommitSha, bool OnCurrentHead,
    DateTimeOffset SubmittedUtc, string UntrustedBody)
{
    public bool TextCut { get; init; }
}
public sealed record PullReviews(int Number, string HeadSha, ImmutableArray<ReviewView> Reviews);
// Complete is false when GitHub has more checks than one page shows, so nobody reads a partial list as a pass.
public sealed record PullStatus(int Number, string HeadSha, bool Open, bool Draft, bool Merged, int Checks, int Passed, int Failed, int Pending, bool Complete);
// PullRequest is the one assigned, or the one opened under the assignment. Null when there is none yet.
public sealed record AssignedWork(Assignment Assignment, int? PullRequest, BotCommitIdentity CommitAs);

// Marks a transport that cannot reach GitHub. It is internal, so that only the tests can write one.
internal interface IOfflineTransport;

// Performs a short, fixed list of GitHub actions for enrolled agents, each under its own app, and hands out no credential.
// The host authenticates the Caller before calling, as for the other modules here; a Caller is an identity, not a proof.
// Off by default: a disabled broker opens no file, reads no key and makes no request.
public sealed class GitHubIdentityBroker : IDisposable
{
    readonly GitHubIdentityOptions options;
    readonly TimeProvider clock;
    readonly IAppKeyStore? keys;
    readonly IdentityStore? store;
    readonly GitHubApi? api;
    readonly InstallationTokens? tokens;
    // One write at a time per agent. Duplicates arriving together meet here, and GitHub asks clients to write serially.
    readonly ConcurrentDictionary<Guid, SemaphoreSlim> writers = new();

    GitHubIdentityBroker(GitHubIdentityOptions options, TimeProvider clock) => (this.options, this.clock) = (options, clock);

    GitHubIdentityBroker(GitHubIdentityOptions options, IdentityStore store, IAppKeyStore keys, HttpMessageHandler transport, TimeProvider clock)
        : this(options, clock)
    {
        this.store = store;
        this.keys = keys;
        api = new(transport, options.Timeout, clock);
        tokens = new(api, keys, store.IsCurrent, clock);
        api.OnUnauthorised = tokens.Drop;
    }

    // The store belongs in a folder no agent account can reach: whoever can write to it can approve assignments.
    public static GitHubIdentityBroker Open(GitHubIdentityOptions options, string storePath, IAppKeyStore keys, HttpMessageHandler transport,
        TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        clock ??= TimeProvider.System;
        if (!options.Enabled) return new(options, clock);
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(transport);
        options.Validate();
        if (!GitHubApi.Acceptable(transport))
            throw new ArgumentException("The transport must not follow redirects, keep cookies or add credentials.", nameof(transport));
        return new(options, IdentityStore.Open(storePath, clock.GetUtcNow()), keys, transport, clock) { Offline = transport is IOfflineTransport };
    }

    // True only for a marked stand-in. Any other transport may reach GitHub, whatever it looks like.
    public bool Offline { get; private init; }

    // The transport for live use: no redirects, cookies or ambient credentials.
    public static HttpMessageHandler CreateLiveTransport() => GitHubApi.LiveHandler();

    DateTimeOffset Now => clock.GetUtcNow();

    // ---- The owner ----

    // Revision 1 enrols an agent; the next revision changes its installation, key, ceiling, roles or names. Assignments of
    // an earlier revision stop working.
    public BrokerResult<Enrolment> Enrol(Caller owner, Enrolment enrolment) => AsOwner("enrol", owner, enrolment?.AgentId, db =>
    {
        if (enrolment is null) throw new Refusal(Codes.EnrolmentInvalid);
        enrolment.Validate();
        if (options.OwnerActorIds.Contains(enrolment.AgentId)) throw new Refusal(Codes.EnrolmentInvalid);     // an agent that could approve its own work
        AppJwt.Open(enrolment, keys!);
        db.Enrol(enrolment, owner.ActorId, Now);
        tokens!.Drop(enrolment.AgentId);
        return enrolment;
    });

    public BrokerResult<Enrolment> Revoke(Caller owner, Guid agentId) => AsOwner("revoke", owner, agentId, db =>
    {
        db.Revoke(agentId, owner.ActorId, Now);
        tokens!.Drop(agentId);
        return db.Current(agentId)!.Value.Enrolment;
    });

    public BrokerResult<Assignment> Assign(Caller owner, Assignment assignment, AssignmentApproval approval) => AsOwner("assign", owner, assignment?.AgentId, db =>
    {
        if (assignment is null) throw new Refusal(Codes.AssignmentInvalid);
        assignment.Validate();
        if (approval is null || approval.ApprovalId == Guid.Empty || approval.ApprovedUtc > Now) throw new Refusal(Codes.ApprovalInvalid);
        if (!Digest.Same(approval.AssignmentDigest, assignment.Digest)) throw new Refusal(Codes.ApprovalMismatch);
        if (approval.ApprovedUtc + AssignmentApproval.Life <= Now) throw new Refusal(Codes.ApprovalExpired);
        if (assignment.ExpiresUtc <= Now) throw new Refusal(Codes.AssignmentExpired);
        if (assignment.ExpiresUtc > Now + Assignment.LongestLife) throw new Refusal(Codes.AssignmentInvalid);
        db.Assign(assignment, approval, owner.ActorId, Now);
        return assignment;
    });

    public BrokerResult<Assignment> Withdraw(Caller owner, Guid assignmentId) => AsOwner("withdraw", owner, null, db =>
    {
        db.Withdraw(assignmentId, owner.ActorId, Now);
        return db.Find(assignmentId)!.Value.Assignment;
    });

    // The owner has looked at a write that GitHub shows differently from what was asked, and another assignment may make it
    // again. The record stays as it is. A review is not cleared, because its commit has had this agent's verdict.
    public BrokerResult<OperationReceipt> ClearMismatch(Caller owner, string operationId) => AsOwner("clear_mismatch", owner, null, db =>
        Receipt(db.Clear(operationId, owner.ActorId, Now)));

    public BrokerResult<AttributionReport> Report(Caller owner, long repositoryId) => AsOwner("report", owner, null, db =>
    {
        var (pulls, reviews) = db.Evidence(repositoryId);
        return Attribution.Compute(repositoryId, pulls, reviews, db.Bots());
    });

    public ImmutableArray<AuditRecord> ReadAudit(Caller owner, long after = 0, int limit = 500) =>
        store is null || !IsOwner(owner) ? [] : store.ReadAudit(after, limit);

    // ---- Agents: writes ----

    // Says on the assigned issue who is working on it and until when. The text is the broker's own.
    public Task<BrokerResult<OperationReceipt>> ClaimAsync(Caller agent, ClaimRequest request, CancellationToken cancellation = default) =>
        SubmitAsync("claim", agent, request?.AssignmentId, request?.ApprovalDigest, (assignment, enrolment) =>
        {
            Require(assignment, AgentRoles.Builder);
            if (assignment.Issue is not { } issue) throw new Refusal(Codes.WrongTarget);
            string branch = assignment.Branch is null ? "" : $" Branch `{assignment.Branch}` into `{assignment.BaseBranch}`.";
            string until = assignment.ExpiresUtc.UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);
            return new(OperationKind.Claim, $"Claimed by {enrolment.BotLogin} until {until}.{branch}") { Number = issue, Branch = assignment.Branch };
        }, cancellation);

    public Task<BrokerResult<OperationReceipt>> CommentAsync(Caller agent, CommentRequest request, CancellationToken cancellation = default) =>
        SubmitAsync("comment", agent, request?.AssignmentId, request?.ApprovalDigest, (assignment, _) =>
        {
            int? number = request!.On switch
            {
                CommentTarget.Issue => assignment.Issue,
                CommentTarget.PullRequest => assignment.PullRequest ?? store!.PullOf(assignment.AssignmentId),
                _ => throw new Refusal(Codes.RequestInvalid)
            };
            if (number is null) throw new Refusal(Codes.WrongTarget);
            var kind = request.On == CommentTarget.Issue ? OperationKind.IssueComment : OperationKind.PullComment;
            return new(kind, TextRules.Body(request.Text, required: true)) { Number = number };
        }, cancellation);

    public Task<BrokerResult<OperationReceipt>> CreateDraftPullRequestAsync(Caller agent, DraftPullRequest request, CancellationToken cancellation = default) =>
        SubmitAsync("draft_pull", agent, request?.AssignmentId, request?.ApprovalDigest, (assignment, _) =>
        {
            Require(assignment, AgentRoles.Builder);
            if (assignment.Branch is null) throw new Refusal(Codes.WrongTarget);
            if (!Names.Sha(request!.HeadSha)) throw new Refusal(Codes.RequestInvalid);
            return new(OperationKind.DraftPull, TextRules.Body(request.Body, required: false))
            {
                Branch = assignment.Branch, BaseBranch = assignment.BaseBranch, HeadSha = request.HeadSha, Title = TextRules.Title(request.Title)
            };
        }, cancellation);

    public Task<BrokerResult<OperationReceipt>> SubmitReviewAsync(Caller agent, ReviewRequest request, CancellationToken cancellation = default) =>
        SubmitAsync("review", agent, request?.AssignmentId, request?.ApprovalDigest, (assignment, _) =>
        {
            Require(assignment, AgentRoles.Reviewer);
            if (!Names.Sha(request!.HeadSha) || !Enum.IsDefined(request.Verdict)) throw new Refusal(Codes.RequestInvalid);
            return new(OperationKind.Review, TextRules.Body(request.Body, required: request.Verdict != ReviewVerdict.Approve))
            {
                Number = assignment.PullRequest, HeadSha = request.HeadSha, Verdict = request.Verdict
            };
        }, cancellation);

    // Looks on GitHub for a write whose result was lost. It only reads.
    public Task<BrokerResult<OperationReceipt>> ReconcileAsync(Caller agent, string operationId, CancellationToken cancellation = default) =>
        LookAsync(agent, null, operationId, cancellation);

    // The same, for the writes of one assignment only.
    public Task<BrokerResult<OperationReceipt>> ReconcileAsync(Caller agent, Guid assignmentId, string operationId, CancellationToken cancellation = default) =>
        LookAsync(agent, assignmentId, operationId, cancellation);

    Task<BrokerResult<OperationReceipt>> LookAsync(Caller agent, Guid? assignmentId, string operationId, CancellationToken cancellation) =>
        AsAgent<OperationReceipt>("reconcile", agent, null, async enrolment =>
        {
            var gate = Writer(enrolment.AgentId);
            await gate.WaitAsync(cancellation).ConfigureAwait(false);
            try
            {
                NotRevoked(enrolment.AgentId);
                if (operationId is null || store!.Get(operationId) is not { } op || op.AgentId != enrolment.AgentId ||
                    assignmentId is { } only && op.AssignmentId != only) throw new Refusal(Codes.OperationUnknownId);
                return await SettledAsync(enrolment, op, cancellation).ConfigureAwait(false);
            }
            finally { gate.Release(); }
        }, cancellation);

    // For a front end that is asked to push, merge, deploy, change settings or anything else that is not a method here. The
    // broker has no such operation; this only records that an agent asked.
    public BrokerResult<OperationReceipt> RefuseProhibited(Caller agent)
    {
        if (store is null) return new(BrokerStatus.Refused, Codes.Disabled);
        TryAudit(agent?.ActorId, agent?.ActorId, "prohibited", null, null, Codes.OperationProhibited);
        return new(BrokerStatus.Refused, Codes.OperationProhibited);
    }

    // ---- Agents: reads, always of the enrolled repository ----

    // What the agent was given to do, for as long as it may do it. Only the store is read.
    public Task<BrokerResult<AssignedWork>> ReadAssignmentAsync(Caller agent, Guid assignmentId, string approvalDigest, CancellationToken cancellation = default) =>
        AsAgent("read_assignment", agent, null, enrolment =>
        {
            var assignment = Given(enrolment, assignmentId, approvalDigest);
            store!.Live(assignmentId, enrolment.AgentId, Now);
            return Task.FromResult(Done(new AssignedWork(assignment, assignment.PullRequest ?? store.PullOf(assignmentId), BotCommitIdentity.For(enrolment))));
        }, cancellation);

    public Task<BrokerResult<PullRequestView>> ReadPullRequestAsync(Caller agent, int number, CancellationToken cancellation = default) =>
        AsAgent("read_pull", agent, PullTarget(number), async enrolment =>
        {
            var token = await tokens!.AcquireAsync(enrolment, PermissionSet.Of("pull_requests:read"), cancellation).ConfigureAwait(false);
            var pull = await api!.PullAsync(enrolment, token, Positive(number), cancellation).ConfigureAwait(false);
            bool cut = false;
            return Done(new PullRequestView(pull.Number, pull.Open, pull.Draft, pull.MergedUtc is not null, pull.CreatedUtc, pull.MergedUtc,
                TextRules.Inbound(pull.HeadBranch, ref cut), pull.HeadSha, TextRules.Inbound(pull.BaseBranch, ref cut), pull.Author?.Id,
                AgentOf(pull.Author, store!.Bots()), TextRules.Inbound(pull.Title, ref cut), TextRules.Inbound(pull.Body, ref cut)) { TextCut = cut });
        }, cancellation);

    public Task<BrokerResult<PullReviews>> ReadReviewsAsync(Caller agent, int number, CancellationToken cancellation = default) =>
        AsAgent("read_reviews", agent, PullTarget(number), async enrolment =>
        {
            var token = await tokens!.AcquireAsync(enrolment, PermissionSet.Of("pull_requests:read"), cancellation).ConfigureAwait(false);
            var pull = await api!.PullAsync(enrolment, token, Positive(number), cancellation).ConfigureAwait(false);
            var bots = store!.Bots();
            var reviews = await api.ReviewsAsync(enrolment, token, number, cancellation).ConfigureAwait(false);
            ReviewView View(Review r)
            {
                bool cut = false;
                return new(r.Id, r.Author?.Id, AgentOf(r.Author, bots), TextRules.Inbound(r.State, ref cut), r.Commit,
                    r.Commit == pull.HeadSha, r.SubmittedUtc!.Value, TextRules.Inbound(r.Body, ref cut)) { TextCut = cut };
            }
            return Done(new PullReviews(number, pull.HeadSha, [.. reviews.Where(r => r.SubmittedUtc is not null).Select(View)]));
        }, cancellation);

    public Task<BrokerResult<PullStatus>> ReadStatusAsync(Caller agent, int number, CancellationToken cancellation = default) =>
        AsAgent("read_status", agent, PullTarget(number), async enrolment =>
        {
            var needs = PermissionSet.Of("checks:read", "pull_requests:read", "statuses:read");
            var token = await tokens!.AcquireAsync(enrolment, needs, cancellation).ConfigureAwait(false);
            var pull = await api!.PullAsync(enrolment, token, Positive(number), cancellation).ConfigureAwait(false);
            var (total, passed, failed, complete) = await api.ChecksAsync(enrolment, token, pull.HeadSha, cancellation).ConfigureAwait(false);
            return Done(new PullStatus(number, pull.HeadSha, pull.Open, pull.Draft, pull.MergedUtc is not null, total, passed, failed,
                Pending: total - passed - failed, complete));
        }, cancellation);

    // Reads a pull request and its reviews into the store, where Report computes from them.
    public Task<BrokerResult<PullReviews>> RecordEvidenceAsync(Caller agent, int number, CancellationToken cancellation = default) =>
        AsAgent("evidence", agent, PullTarget(number), async enrolment =>
        {
            var token = await tokens!.AcquireAsync(enrolment, PermissionSet.Of("pull_requests:read"), cancellation).ConfigureAwait(false);
            var pull = await api!.PullAsync(enrolment, token, Positive(number), cancellation).ConfigureAwait(false);
            var reviews = await api.ReviewsAsync(enrolment, token, number, cancellation).ConfigureAwait(false);
            store!.Record(enrolment.RepositoryId, pull, reviews, Now);
            return Done(new PullReviews(number, pull.HeadSha, []));
        }, cancellation);

    // ---- One path for every write ----

    Task<BrokerResult<OperationReceipt>> SubmitAsync(string action, Caller agent, Guid? assignmentId, string? approvalDigest,
        Func<Assignment, Enrolment, Operation> describe, CancellationToken cancellation) =>
        AsAgent<OperationReceipt>(action, agent, null, async enrolment =>
        {
            if (assignmentId is not { } wanted || approvalDigest is null) throw new Refusal(Codes.RequestInvalid);
            var gate = Writer(enrolment.AgentId);
            await gate.WaitAsync(cancellation).ConfigureAwait(false);
            try
            {
                NotRevoked(enrolment.AgentId);
                var assignment = Given(enrolment, wanted, approvalDigest);
                var operation = describe(assignment, enrolment);
                string id = operation.Id(wanted);

                // The same request again is answered from the record, or by looking on GitHub. Neither writes anything, so
                // neither needs the assignment to be live still.
                var earlier = store!.Get(id);
                if (earlier is not null && earlier.State != OperationState.NotPerformed)
                    return await SettledAsync(enrolment, earlier, cancellation).ConfigureAwait(false) with { Repeated = true };

                store.Live(wanted, enrolment.AgentId, Now);
                store.Free(assignment, operation);
                var token = await tokens!.AcquireAsync(enrolment, Operation.Needs(operation.Kind), cancellation).ConfigureAwait(false);
                // Look once more for an attempt that was given up: it may have arrived late.
                foreach (var attempt in store.GivenUp(enrolment.AgentId, operation))
                    if (await FindAsync(enrolment, token, attempt, cancellation).ConfigureAwait(false) is { } late)
                    {
                        var settled = await CheckHeadAsync(enrolment, Settle(attempt, late), token).ConfigureAwait(false);
                        return attempt.Id == id ? Answer(settled) with { Repeated = true } : throw new Refusal(Codes.OperationConflict);
                    }
                int? builds = await CheckAsync(enrolment, token, operation, cancellation).ConfigureAwait(false);
                cancellation.ThrowIfCancellationRequested();

                store.Begin(id, assignment, operation, builds, Now);
                // From here the caller can no longer cancel: stopping halfway would leave a result nobody knows.
                try { return await SendAsync(enrolment, token, id, operation).ConfigureAwait(false); }
                catch (Exception)
                {
                    // Sent, but the result could not be written down. The intent stands, so the next call looks on GitHub.
                    var receipt = new OperationReceipt(id, action, OperationState.Intended, operation.Number, null, operation.HeadSha, HeadCheck.None);
                    return new(BrokerStatus.Unknown, Codes.OperationUnknown, receipt);
                }
            }
            finally { gate.Release(); }
        }, cancellation);

    // The assignment, if it is this agent's and exactly what the owner approved.
    Assignment Given(Enrolment agent, Guid assignmentId, string? approvalDigest)
    {
        if (store!.Find(assignmentId) is not { } found) throw new Refusal(Codes.AssignmentUnknown);
        if (found.Assignment.AgentId != agent.AgentId) throw new Refusal(Codes.WrongAgent);
        if (!Digest.Same(approvalDigest, found.Assignment.Digest)) throw new Refusal(Codes.ApprovalMismatch);
        return found.Assignment;
    }

    // What must be true on GitHub before the write. For a review, returns how many build assignments the answer covers, so
    // that one given in the meantime is noticed.
    async Task<int?> CheckAsync(Enrolment agent, SecretValue token, Operation op, CancellationToken cancellation)
    {
        if (op.Kind == OperationKind.DraftPull)
        {
            string head = await api!.BranchHeadAsync(agent, token, op.Branch!, cancellation).ConfigureAwait(false);
            if (head != op.HeadSha) throw new Refusal(Codes.StaleHead);
        }
        if (op.Kind != OperationKind.Review) return null;
        // Everything the owner ever gave this agent to build. This very number needs no answer from GitHub, whichever name it
        // was given under: GitHub numbers issues and pull requests together.
        var builds = store!.Builds(agent.AgentId);
        if (builds.Any(b => b.Pull == op.Number || b.Issue == op.Number)) throw new Refusal(Codes.SelfReview);
        var pull = await api!.PullAsync(agent, token, op.Number!.Value, cancellation).ConfigureAwait(false);
        if (pull.HeadRepository != agent.RepositoryId) throw new Refusal(Codes.PullWrongRepository);     // from a fork
        if (!pull.Open) throw new Refusal(Codes.PullNotOpen);
        // Who opened it is GitHub's word, not the request's. A deleted author cannot be shown to be someone else.
        if (pull.Author is null) throw new Refusal(Codes.AuthorUnknown);
        if (pull.Author.Id == agent.BotUserId || pull.Author.Login.Equals(agent.BotLogin, StringComparison.OrdinalIgnoreCase))
            throw new Refusal(Codes.SelfReview);
        // Someone else may have opened a pull request for a branch this agent was given to build.
        if (builds.Any(b => b.Branch == pull.HeadBranch)) throw new Refusal(Codes.SelfReview);
        // Or the agent was given an earlier pull request from this branch by its number. GitHub lists every pull request ever
        // opened from a branch, so one question covers all the numbers, whatever each of them turned out to be. A list that
        // cannot be read to the end, or that lacks the one under review, is no answer.
        if (builds.Any(b => (b.Pull ?? b.Issue) is not null))
        {
            var siblings = await api.PullsFromAsync(agent, token, pull.HeadBranch, cancellation).ConfigureAwait(false);
            if (siblings.All(s => s.Number != pull.Number)) throw new Refusal(Codes.BuiltUnverified);
            if (siblings.Any(s => s.HeadRepository == pull.HeadRepository && builds.Any(b => b.Pull == s.Number || b.Issue == s.Number)))
                throw new Refusal(Codes.SelfReview);
        }
        if (pull.HeadSha != op.HeadSha) throw new Refusal(Codes.StaleHead);
        return builds.Count;
    }

    async Task<BrokerResult<OperationReceipt>> SendAsync(Enrolment agent, SecretValue token, string id, Operation op)
    {
        Effect effect;
        try
        {
            string text = TextRules.Mark(op.Text, id);
            switch (op.Kind)
            {
                case OperationKind.DraftPull:
                    var pull = await api!.CreateDraftPullAsync(agent, token, op.Branch!, op.BaseBranch!, op.Title!, text).ConfigureAwait(false);
                    effect = Judge(agent, op.Branch!, op.BaseBranch!, op.HeadSha!, pull);
                    break;
                case OperationKind.Review:
                    var review = await api!.CreateReviewAsync(agent, token, op.Number!.Value, op.HeadSha!, op.Verdict!.Value, text).ConfigureAwait(false);
                    effect = Judge(agent, op.Number.Value, op.HeadSha!, op.Verdict.Value, review);
                    break;
                default:
                    var comment = await api!.CreateCommentAsync(agent, token, op.Number!.Value, text).ConfigureAwait(false);
                    effect = Judge(agent, op.Number.Value, comment);
                    break;
            }
        }
        catch (Refusal refusal) when (!refusal.Uncertain)
        {
            // GitHub said no. Only a rejection of the content itself is final; the rest can be put right and tried again.
            var state = refusal.Code == Codes.Rejected ? OperationState.Refused : OperationState.NotPerformed;
            return Answer(store!.Settle(id, state, refusal.Code, Now), refusal.RetryAfterUtc);
        }
        catch (Exception e)
        {
            return Answer(store!.Settle(id, OperationState.Unknown, (e as Refusal)?.Code ?? Codes.Unexpected, Now));
        }
        return Answer(await CheckHeadAsync(agent, Settle(store!.Get(id)!, effect), token).ConfigureAwait(false));
    }

    // An operation already on record, unless the agent was revoked while GitHub was asked. What was found stays recorded.
    async Task<BrokerResult<OperationReceipt>> SettledAsync(Enrolment agent, StoredOperation op, CancellationToken cancellation)
    {
        var answer = await FoundAsync(agent, op, cancellation).ConfigureAwait(false);
        NotRevoked(agent.AgentId);
        return answer;
    }

    // Its result, or for an operation without one, what GitHub shows.
    async Task<BrokerResult<OperationReceipt>> FoundAsync(Enrolment agent, StoredOperation op, CancellationToken cancellation)
    {
        if (op.State == OperationState.Done) return Answer(await CheckHeadAsync(agent, op, null).ConfigureAwait(false));
        if (op.State is not (OperationState.Intended or OperationState.Unknown)) return Answer(op);
        DateTimeOffset? retry = null;
        try
        {
            var token = await tokens!.AcquireAsync(agent, Operation.NeedsToFind(op.Kind), cancellation).ConfigureAwait(false);
            if (await FindAsync(agent, token, op, cancellation).ConfigureAwait(false) is { } found)
                return Answer(await CheckHeadAsync(agent, Settle(op, found), token).ConfigureAwait(false));
            // A complete list without it, long enough after the send, means it did not happen. It is still not sent again
            // here: the agent has to submit it again, through every check.
            if (Now - op.SentUtc >= options.Settle)
                return Answer(store!.Settle(op.Id, OperationState.NotPerformed, Codes.OperationNotPerformed, Now));
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
        catch (Exception e) { retry = (e as Refusal)?.RetryAfterUtc; }      // could not look, so nothing more is known
        return Answer(op, retry);
    }

    // Problem is set when GitHub has the write but it is not the one asked for.
    sealed record Effect(int? Number, long Id, HeadCheck Head, string? Problem);

    StoredOperation Settle(StoredOperation op, Effect effect)
    {
        string code = effect.Problem ?? effect.Head switch { HeadCheck.Moved => Codes.HeadMoved, HeadCheck.Unverified => Codes.HeadUnverified, _ => Codes.Ok };
        var state = effect.Problem is null ? OperationState.Done : OperationState.Mismatched;
        return store!.Settle(op.Id, state, code, Now, effect.Id, effect.Number, effect.Head);
    }

    static Effect Judge(Enrolment agent, int number, Comment comment) =>
        new(number, comment.Id, HeadCheck.None, comment.Author?.Id == agent.BotUserId ? null : Codes.EffectMismatch);

    static Effect Judge(Enrolment agent, string branch, string baseBranch, string head, Pull pull)
    {
        bool asked = pull.Author?.Id == agent.BotUserId && pull.HeadBranch == branch && pull.BaseBranch == baseBranch &&
            pull.BaseRepository == agent.RepositoryId && pull.HeadRepository == agent.RepositoryId;
        string? problem = !asked ? Codes.EffectMismatch : pull.Draft ? null : Codes.PullNotDraft;
        return new(pull.Number, pull.Number, pull.HeadSha == head ? HeadCheck.Unchanged : HeadCheck.Moved, problem);
    }

    static Effect Judge(Enrolment agent, int number, string head, ReviewVerdict verdict, Review review)
    {
        // Without a time of submission it may still be pending, which is no verdict.
        bool asked = review.Author?.Id == agent.BotUserId && review.Commit == head && review.State == State(verdict) && review.SubmittedUtc is not null;
        return new(number, review.Id, HeadCheck.Unverified, asked ? null : Codes.EffectMismatch);
    }

    static string State(ReviewVerdict verdict) => verdict switch
    {
        ReviewVerdict.Approve => "APPROVED",
        ReviewVerdict.RequestChanges => "CHANGES_REQUESTED",
        _ => "COMMENTED"
    };

    // The write on GitHub that carries this operation's marker and was made by this agent's own app.
    async Task<Effect?> FindAsync(Enrolment agent, SecretValue token, StoredOperation op, CancellationToken cancellation)
    {
        bool Ours(Actor? author, string body) => author?.Id == agent.BotUserId && TextRules.Marked(body, op.Id);
        switch (op.Kind)
        {
            case OperationKind.DraftPull:
                var pulls = await api!.PullsFromAsync(agent, token, op.Branch!, cancellation).ConfigureAwait(false);
                var pull = pulls.FirstOrDefault(p => Ours(p.Author, p.Body));
                // It was created as a draft; that the owner has since marked it ready is no fault of the write.
                return pull is null ? null : Judge(agent, op.Branch!, op.BaseBranch!, op.HeadSha!, pull with { Draft = true });
            case OperationKind.Review:
                var reviews = await api!.ReviewsAsync(agent, token, op.Number!.Value, cancellation).ConfigureAwait(false);
                if (reviews.FirstOrDefault(r => Ours(r.Author, r.Body)) is not { } review) return null;
                // Dismissing a review hides its verdict, not that it was made.
                if (review.State == "DISMISSED") review = review with { State = State(op.Verdict!.Value) };
                return Judge(agent, op.Number.Value, op.HeadSha!, op.Verdict!.Value, review);
            default:
                // A margin for a local clock ahead of GitHub's.
                var since = op.FirstUtc - TimeSpan.FromMinutes(10);
                var comments = await api!.CommentsAsync(agent, token, op.Number!.Value, since, cancellation).ConfigureAwait(false);
                var comment = comments.FirstOrDefault(c => Ours(c.Author, c.Body));
                return comment is null ? null : Judge(agent, op.Number.Value, comment);
        }
    }

    // After a review, whether the commit it names is still the head. The review stays on its commit either way; what
    // matters is that nobody takes it for a review of what the branch holds now.
    async Task<StoredOperation> CheckHeadAsync(Enrolment agent, StoredOperation op, SecretValue? token)
    {
        if (op.State != OperationState.Done || op.Head != HeadCheck.Unverified) return op;
        try
        {
            token ??= await tokens!.AcquireAsync(agent, Operation.NeedsToFind(op.Kind), default).ConfigureAwait(false);
            var pull = await api!.PullAsync(agent, token, op.Number!.Value, default).ConfigureAwait(false);
            bool moved = pull.HeadSha != op.HeadSha;
            return store!.HeadChecked(op, moved ? HeadCheck.Moved : HeadCheck.Unchanged, moved ? Codes.HeadMoved : Codes.Ok, Now);
        }
        catch (Refusal) { return op; }      // the review is recorded; asking again checks again
    }

    // ---- Callers ----

    static void Require(Assignment assignment, AgentRoles role)
    {
        if (assignment.Role != role) throw new Refusal(Codes.WrongRole);
    }

    static int Positive(int number) => number > 0 ? number : throw new Refusal(Codes.RequestInvalid);
    static string? PullTarget(int number) => number > 0 ? "pr:" + Digest.Text(number) : null;
    static Guid? AgentOf(Actor? actor, Dictionary<long, BotAccount> bots) => actor is not null && bots.TryGetValue(actor.Id, out var bot) ? bot.Agent : null;
    static BrokerResult<T> Done<T>(T value) where T : class => new(BrokerStatus.Done, Codes.Ok, value);

    static OperationReceipt Receipt(StoredOperation op) =>
        new(op.Id, Operation.Action(op.Kind), op.State, op.ResultNumber ?? op.Number, op.GitHubId, op.HeadSha, op.Head);

    static BrokerResult<OperationReceipt> Answer(StoredOperation op, DateTimeOffset? retryAfter = null)
    {
        var receipt = Receipt(op);
        return op.State switch
        {
            OperationState.Done => new(BrokerStatus.Done, op.Code, receipt),
            OperationState.Mismatched => new(BrokerStatus.Mismatched, op.Code, receipt),
            OperationState.Intended or OperationState.Unknown => new(BrokerStatus.Unknown, Codes.OperationUnknown, receipt, retryAfter),
            _ => new(BrokerStatus.Refused, op.Code, receipt, retryAfter)
        };
    }

    // Asked again after each wait: for the agent's turn and for GitHub. An agent enrolled again meanwhile may go on: its old writes are still
    // its own, and a new one needs an assignment for the new enrolment.
    void NotRevoked(Guid agent)
    {
        if (store!.Current(agent) is not { Revoked: false }) throw new Refusal(Codes.Revoked);
    }

    SemaphoreSlim Writer(Guid agent) => writers.GetOrAdd(agent, _ => new(1, 1));
    bool IsOwner(Caller? caller) => caller is not null && options.OwnerActorIds.Contains(caller.ActorId);

    BrokerResult<T> AsOwner<T>(string action, Caller? caller, Guid? agent, Func<IdentityStore, T> work) where T : class
    {
        if (store is null) return new(BrokerStatus.Refused, Codes.Disabled);
        string code;
        string? target = null;
        try
        {
            if (!IsOwner(caller)) throw new Refusal(Codes.NotOwner);
            return new(BrokerStatus.Done, Codes.Ok, work(store));
        }
        catch (Refusal refusal) { code = refusal.Code; }
        catch (Exception e) { (code, target) = (Codes.Failed, e.GetType().Name); }       // the message could hold anything; the type cannot
        TryAudit(caller?.ActorId, agent, action, null, target, code);
        return new(BrokerStatus.Refused, code);
    }

    async Task<BrokerResult<T>> AsAgent<T>(string action, Caller? caller, string? target, Func<Enrolment, Task<BrokerResult<T>>> work,
        CancellationToken cancellation) where T : class
    {
        if (store is null) return new(BrokerStatus.Refused, Codes.Disabled);
        BrokerResult<T> result;
        try
        {
            if (caller is null || store.Current(caller.ActorId) is not { } current) throw new Refusal(Codes.UnknownAgent);
            if (current.Revoked) throw new Refusal(Codes.Revoked);
            result = await work(current.Enrolment).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }      // only before anything was sent
        catch (Refusal refusal) { result = new(BrokerStatus.Refused, refusal.Code, RetryAfterUtc: refusal.RetryAfterUtc); }
        catch (Exception e) { (result, target) = (new(BrokerStatus.Refused, Codes.Failed), e.GetType().Name); }
        TryAudit(caller?.ActorId, caller?.ActorId, action, (result.Value as OperationReceipt)?.OperationId, target, result.Code);
        return result;
    }

    // The intent and the result of a write are audited with the write itself. This is the caller's side of it, and a full
    // disk must not turn a refusal into something else.
    void TryAudit(Guid? actor, Guid? agent, string action, string? operation, string? target, string code)
    {
        try { store!.Audit(actor, agent, action, operation, target, code, Now); }
        catch (Exception) { }
    }

    public void Dispose()
    {
        tokens?.Clear();
        api?.Dispose();
        store?.Dispose();
    }
}
