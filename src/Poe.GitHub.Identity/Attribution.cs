using System.Collections.Immutable;

namespace Poe.GitHub.Identity;

// A round is one reviewed head: every review of the same commit belongs to the same round, however many there are.
//   As author:   ReviewRounds counts distinct commits of the agent's pull requests that another enrolled agent reviewed.
//                FirstPassAccepted counts pull requests whose first reviewed commit was approved with no change request on it.
//                ChangeRequests counts rounds that ended in a change request.
//   As reviewer: Reviews counts reviews submitted, Rounds distinct commits reviewed, Supplementary the difference.
// A reviewer's verdict on a commit is its last approval or change request there; earlier ones are superseded.
public sealed record AgentAttribution(
    Guid AgentId,
    string BotLogin,
    int PullsSubmitted,
    int PullsMerged,
    int PullsReviewed,
    int ReviewRounds,
    int FirstPassAccepted,
    int ChangeRequests,
    TimeSpan? MedianToFirstReview,
    TimeSpan? MedianToMerge,
    int Reviews,
    int Rounds,
    int Supplementary,
    int Approved,
    int RequestedChanges);

// Unattributable is work under an account that no enrolled app owns: the owner's own reviews, and everything agents posted
// through the owner's account before they had apps. Text claiming to be from an agent does not change that.
public sealed record AttributionReport(
    long RepositoryId,
    ImmutableArray<AgentAttribution> Agents,
    int PullsObserved,
    int UnattributablePulls,
    int ReviewsObserved,
    int UnattributableReviews,
    int DismissedWithoutVerdict);

internal static class Attribution
{
    const string Approved = "APPROVED", Changes = "CHANGES_REQUESTED";

    public static AttributionReport Compute(long repository, IReadOnlyList<PullEvidence> pulls, IReadOnlyList<ReviewEvidence> reviews,
        IReadOnlyDictionary<long, BotAccount> bots)
    {
        Guid? AgentOf(long? account) => account is { } id && bots.TryGetValue(id, out var bot) && bot.Repository == repository ? bot.Agent : null;
        var authors = pulls.ToDictionary(p => p.Number, p => AgentOf(p.AuthorId));
        // An agent commenting on its own pull request is answering a review, not making one.
        var counted = reviews.Where(r => AgentOf(r.AuthorId) is { } by && by != authors.GetValueOrDefault(r.Number) && r.Commit is not null)
            .Select(r => (Review: r, By: AgentOf(r.AuthorId)!.Value)).ToList();
        // One verdict per pull request, commit and reviewer. The list is in time order.
        var verdicts = counted.GroupBy(x => (x.Review.Number, Commit: x.Review.Commit!, x.By))
            .ToDictionary(g => g.Key, g => g.LastOrDefault(x => x.Review.Verdict is Approved or Changes).Review?.Verdict);

        var agents = bots.Where(b => b.Value.Repository == repository).OrderBy(b => b.Value.Login, StringComparer.Ordinal).Select(b =>
        {
            var agent = b.Value.Agent;
            var own = pulls.Where(p => authors[p.Number] == agent).ToList();
            var firsts = own.Select(p => (Pull: p, First: counted.FirstOrDefault(x => x.Review.Number == p.Number).Review))
                .Where(x => x.First is not null).ToList();
            var numbers = own.Select(p => p.Number).ToHashSet();
            var rounds = verdicts.Where(v => numbers.Contains(v.Key.Number)).GroupBy(v => (v.Key.Number, v.Key.Commit))
                .ToDictionary(g => g.Key, g => g.Select(v => v.Value).ToHashSet());
            bool Accepted(PullEvidence pull, ReviewEvidence first) =>
                rounds[(pull.Number, first.Commit!)] is var said && said.Contains(Approved) && !said.Contains(Changes);
            var given = counted.Where(x => x.By == agent).ToList();
            var decided = verdicts.Where(v => v.Key.By == agent).ToList();
            return new AgentAttribution(agent, b.Value.Login,
                PullsSubmitted: own.Count,
                PullsMerged: own.Count(p => p.MergedUtc is not null),
                PullsReviewed: firsts.Count,
                ReviewRounds: rounds.Count,
                FirstPassAccepted: firsts.Count(x => Accepted(x.Pull, x.First!)),
                ChangeRequests: rounds.Values.Count(v => v.Contains(Changes)),
                MedianToFirstReview: Median(firsts.Select(x => x.First!.SubmittedUtc - x.Pull.CreatedUtc)),
                MedianToMerge: Median(own.Where(p => p.MergedUtc is not null).Select(p => p.MergedUtc!.Value - p.CreatedUtc)),
                Reviews: given.Count,
                Rounds: decided.Count,
                Supplementary: given.Count - decided.Count,
                Approved: decided.Count(v => v.Value == Approved),
                RequestedChanges: decided.Count(v => v.Value == Changes));
        }).ToImmutableArray();

        return new(repository, agents,
            PullsObserved: pulls.Count,
            UnattributablePulls: pulls.Count(p => authors[p.Number] is null),
            ReviewsObserved: reviews.Count,
            UnattributableReviews: reviews.Count(r => AgentOf(r.AuthorId) is null),
            DismissedWithoutVerdict: reviews.Count(r => r.Verdict == "DISMISSED"));
    }

    static TimeSpan? Median(IEnumerable<TimeSpan> values)
    {
        var sorted = values.Order().ToArray();
        int middle = sorted.Length / 2;
        return sorted.Length == 0 ? null : sorted.Length % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2;
    }
}
