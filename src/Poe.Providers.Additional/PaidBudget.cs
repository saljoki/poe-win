namespace Poe.Providers.Additional;

// A fake reservation ledger in integer micro-USD. There is deliberately no vendor API client.
public sealed class PaidBudget(long cap)
{
    private sealed record Reservation(string Provider, long Reserved);
    private readonly Dictionary<Guid, Reservation> seen = [];
    private readonly object gate = new();
    private long committed;
    private bool frozen;
    public long Committed { get { lock (gate) return committed; } }

    public string Begin(Guid turn, string provider, bool operatorOptIn, long? worstCase)
    {
        lock (gate)
        {
            if (provider is not ("xai-api" or "gemini-api") || !operatorOptIn) return "paid.opt-in-required";
            if (frozen) return "paid.reconcile";
            if (turn == Guid.Empty || worstCase is null or <= 0) return "paid.bounded-price-required";
            if (seen.TryGetValue(turn, out var old))
                return old.Provider == provider ? "turn.already-reserved" : "turn.provider-mismatch";
            if (cap <= 0 || worstCase.Value > cap - committed) return "paid.cap-reached";
            seen.Add(turn, new(provider, worstCase.Value));
            committed += worstCase.Value;
            return "paid.reserved";
        }
    }

    private readonly Dictionary<Guid,long> settled = [];
    public string Settle(Guid turn, long? actual)
    {
        lock (gate)
        {
            if (!seen.TryGetValue(turn, out var old)) return "turn.no-open-reservation";
            if (settled.TryGetValue(turn,out long agreed)) return actual==agreed ? "paid.settled" : "turn.settlement-conflict";
            if (actual is null) return "paid.hold-reservation";
            if (actual < 0 || actual > old.Reserved)
            {
                frozen = true;
                return "paid.reconcile";
            }
            settled.Add(turn,actual.Value);
            committed -= old.Reserved - actual.Value;
            return "paid.settled";
        }
    }
}
