using Poe.Providers.Additional;
namespace AdditionalProviderFixtures;
internal static class BudgetChecks
{
    public static async Task Run(Action<bool,string> Check)
    {
        var budget = new PaidBudget(100);
        var turn = Guid.NewGuid();
        Check(budget.Begin(turn, "xai-api", false, 1) == "paid.opt-in-required", "paid route requires explicit opt-in");
        Check(budget.Begin(turn, "local", true, 1) == "paid.opt-in-required", "an opted-in budget cannot convert a local turn");
        Check(budget.Begin(turn, "xai-api", true, null) == "paid.bounded-price-required" &&
            budget.Begin(turn, "xai-api", true, 0) == "paid.bounded-price-required", "unknown or zero price ceiling refused");
        Check(budget.Begin(turn, "xai-api", true, 101) == "paid.cap-reached" && budget.Committed == 0, "one micro-USD over cap refused");
        Check(budget.Begin(turn, "xai-api", true, 100) == "paid.reserved" && budget.Committed == 100, "exact hard cap reserved before dispatch");
        Check(budget.Begin(turn, "xai-api", true, 100) == "turn.already-reserved" &&
            budget.Begin(turn, "gemini-api", true, 100) == "turn.provider-mismatch", "same turn never redispatched or moved to another provider");
        Check(budget.Settle(turn, null) == "paid.hold-reservation" && budget.Committed == 100, "unknown cost retains complete reservation");
        Check(budget.Settle(turn, 40) == "paid.settled" && budget.Committed == 40 && budget.Settle(turn, 40) == "paid.settled" && budget.Committed==40 && budget.Settle(turn, 0) == "turn.settlement-conflict",
            "verified usage releases only unused balance once");
        var competing = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ =>
            Task.Run(() => budget.Begin(Guid.NewGuid(), "gemini-api", true, 60))));
        Check(competing.Count(s => s == "paid.reserved") == 1 && competing.Count(s => s == "paid.cap-reached") == 11 &&
            budget.Committed == 100, "concurrent admissions cannot exceed the shared cap");
        var anomaly = new PaidBudget(long.MaxValue);
        Check(anomaly.Begin(turn, "xai-api", true, long.MaxValue - 1) == "paid.reserved" &&
            anomaly.Begin(Guid.NewGuid(), "xai-api", true, 2) == "paid.cap-reached", "cap comparison cannot overflow");
        Check(anomaly.Settle(turn, long.MaxValue) == "paid.reconcile" && anomaly.Begin(Guid.NewGuid(), "xai-api", true, 1) == "paid.reconcile",
            "billing anomaly freezes further admissions");
    }
}
