using System.Collections.Concurrent;

namespace Poe.GitHub.Identity;

// Installation tokens, in memory only, one per agent, enrolment revision and permission set. A token leaves here only as a
// SecretValue for GitHubApi. isCurrent asks the store whether an enrolment still stands, so a revoked agent's token can
// neither be handed out nor put back by an exchange that was already running.
internal sealed class InstallationTokens(GitHubApi api, IAppKeyStore keys, Func<Enrolment, bool> isCurrent, TimeProvider clock)
{
    static readonly TimeSpan RenewBefore = TimeSpan.FromMinutes(5);
    readonly record struct Key(Guid Agent, long Revision, string Permissions);
    sealed record Held(SecretValue Token, DateTimeOffset ExpiresUtc);

    readonly object gate = new();
    readonly Dictionary<Key, Held> held = [];
    readonly Dictionary<Key, Task<Held>> exchanges = [];
    readonly ConcurrentDictionary<(Guid Agent, long Revision), bool> verifiedBots = new();

    public async Task<SecretValue> AcquireAsync(Enrolment agent, PermissionSet needs, CancellationToken cancellation)
    {
        if (!agent.Ceiling.Covers(needs)) throw new Refusal(Codes.CeilingExceeded);
        var key = new Key(agent.AgentId, agent.Revision, needs.ToString());
        Task<Held> exchange;
        lock (gate)
        {
            if (!isCurrent(agent)) throw new Refusal(Codes.Revoked);
            if (held.TryGetValue(key, out var token) && token.ExpiresUtc - clock.GetUtcNow() > RenewBefore) return token.Token;
            held.Remove(key);
            // Callers that arrive together wait for the same exchange. It runs on its own timeout, so one caller giving up
            // does not fail the others.
            if (!exchanges.TryGetValue(key, out exchange!)) exchanges[key] = exchange = Task.Run(() => ExchangeAsync(key, agent, needs), CancellationToken.None);
        }
        return (await exchange.WaitAsync(cancellation).ConfigureAwait(false)).Token;
    }

    async Task<Held> ExchangeAsync(Key key, Enrolment agent, PermissionSet needs)
    {
        try
        {
            var jwt = await AppJwt.CreateAsync(agent, keys, clock.GetUtcNow(), default).ConfigureAwait(false);
            await api.VerifyInstallationAsync(agent, jwt, default).ConfigureAwait(false);
            var (token, expires) = await api.ExchangeAsync(agent, needs, jwt, default).ConfigureAwait(false);
            if (!verifiedBots.ContainsKey((agent.AgentId, agent.Revision)))
            {
                await api.VerifyBotAsync(agent, token, default).ConfigureAwait(false);
                verifiedBots[(agent.AgentId, agent.Revision)] = true;
            }
            var result = new Held(token, expires);
            lock (gate)
            {
                if (!isCurrent(agent)) throw new Refusal(Codes.Revoked);
                held[key] = result;
            }
            return result;
        }
        finally { lock (gate) exchanges.Remove(key); }
    }

    // On revocation, a new enrolment revision, or a 401.
    public void Drop(Guid agent)
    {
        lock (gate)
            foreach (var key in held.Keys.Where(k => k.Agent == agent).ToArray()) held.Remove(key);
    }

    public void Clear() { lock (gate) held.Clear(); }
}
