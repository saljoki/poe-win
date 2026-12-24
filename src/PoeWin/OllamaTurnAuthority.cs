using Poe.Contracts;
using Poe.Providers.Additional;

namespace PoeWin;

// Opens one connection to the enrolled daemon. The broker keeps the listener, its access policy and the model files
// unchanged until the connection's stream is closed. The host has no broker, so it has no live route.
internal delegate Task<OllamaConnection> OllamaBroker(OllamaInstallation pin, CancellationToken cancellation);

// Joins the C17A adapter to the host's claim, policy and ledger for one dispatch of one claimed turn.
internal sealed class OllamaTurnAuthority(OllamaTurnAdmission admission, OllamaBroker? broker, TurnRequest turn,
    TimeProvider clock) : IOllamaAuthority
{
    // Grants, claims and records send no revocation signal, so a lease checks them at this interval.
    static readonly TimeSpan RevocationCheck = TimeSpan.FromSeconds(1);
    OllamaAdmission? inspected;
    Lease? lease;

    internal static async Task<TurnResult> InvokeAsync(OllamaTurnAdmission admission, OllamaBroker? broker,
        AgentRegistration agent, TurnRequest turn, TimeProvider clock, CancellationToken cancellation)
    {
        var authority = new OllamaTurnAuthority(admission, broker, turn, clock);
        var adapter = new EnrolledOllamaProvider(agent, authority, admission.Prompt.Render, admission.Prompt.ContainsCredential, clock);
        var result = await adapter.InvokeAsync(turn, cancellation);
        // Only the dispatch that took the lease may settle it. A refused replay must not close another one's charge.
        if (authority.lease is { } spent) admission.SettleFixtureDispatch(spent.Admitted, result.Usage);
        return result;
    }

    // Under a lease the whole admission must still hold, not only the enrolment. A revoked lease is not asked about again.
    public OllamaInstallation? Resolve(Guid agentId)
    {
        if (broker is null) return null;
        if (lease is null) return admission.Inspect(agentId, turn.TurnId, OllamaPermit.Digest(turn))?.Installation;
        return agentId == lease.Permit.AgentId && !lease.Revoked.IsCancellationRequested && admission.IsCurrent(lease.Admitted)
            ? lease.Admitted.Installation : null;
    }

    public OllamaPermit? Inspect(Guid enrollmentId, long revision, Guid turnId, string requestSha256)
    {
        inspected = admission.Inspect(turn.AgentId, turnId, requestSha256);
        return Selects(inspected?.Permit, enrollmentId, revision, turnId, requestSha256) ? inspected!.Permit : null;
    }

    // Reserve exactly what was inspected. Anything changed since then is refused before the ledger is charged.
    public IOllamaTurnLease? TryReserve(Guid enrollmentId, long revision, Guid turnId, string requestSha256)
    {
        if (broker is null || inspected is null || !Selects(inspected.Permit, enrollmentId, revision, turnId, requestSha256) ||
            !admission.ReserveFixtureDispatch(inspected)) return null;
        return lease = new Lease(admission, inspected, broker, clock);
    }

    static bool Selects(OllamaPermit? permit, Guid enrollmentId, long revision, Guid turnId, string requestSha256) =>
        permit is not null && permit.EnrollmentId == enrollmentId && permit.Revision == revision &&
        permit.TurnId == turnId && permit.RequestSha256 == requestSha256;

    sealed class Lease : IOllamaTurnLease
    {
        internal readonly OllamaAdmission Admitted;
        readonly OllamaBroker broker;
        readonly CancellationTokenSource revoked = new();
        readonly ITimer check;

        internal Lease(OllamaTurnAdmission admission, OllamaAdmission admitted, OllamaBroker broker, TimeProvider clock)
        {
            (Admitted, this.broker) = (admitted, broker);
            // CancelAsync keeps a callback's failure off the timer thread. A last check can finish after Dispose, so the
            // source is left undisposed.
            check = clock.CreateTimer(_ =>
            {
                if (!revoked.IsCancellationRequested && !admission.IsCurrent(admitted, running: true)) _ = revoked.CancelAsync();
            }, null, RevocationCheck, RevocationCheck);
        }

        public OllamaPermit Permit => Admitted.Permit;
        public CancellationToken Revoked => revoked.Token;
        public Task<OllamaConnection> OpenAsync(CancellationToken cancellation) => broker(Admitted.Installation, cancellation);
        public void Dispose() => check.Dispose();
    }
}
