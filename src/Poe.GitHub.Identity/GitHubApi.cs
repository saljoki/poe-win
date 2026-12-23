using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Poe.GitHub.Identity;

internal sealed record Actor(long Id, string Login, bool Bot);
internal sealed record Pull(int Number, long BaseRepository, long? HeadRepository, string HeadBranch, string HeadSha, string BaseBranch, bool Open, bool Draft,
    DateTimeOffset CreatedUtc, DateTimeOffset? MergedUtc, Actor? Author, string Title, string Body);
internal sealed record Review(long Id, Actor? Author, string State, string? Commit, DateTimeOffset? SubmittedUtc, string Body);
internal sealed record Comment(long Id, Actor? Author, string Body);

// Every request the broker can make, one method each. A caller supplies checked values (a number, a commit, an enrolled
// repository), never a path, a method or a host. There is no request here that merges, moves or creates a ref, writes a
// file, or touches settings, protection, workflows, deployments or secrets, and there is no general one to reach them with.
internal sealed class GitHubApi(HttpMessageHandler transport, TimeSpan timeout, TimeProvider clock) : IDisposable
{
    internal const string Origin = "https://api.github.com";
    const int MaxResponse = 2 * 1024 * 1024, PageSize = 50, MaxPages = 20;
    static readonly TimeSpan ShortestHold = TimeSpan.FromMinutes(1), LongestHold = TimeSpan.FromHours(1);
    static readonly JsonDocumentOptions Strict = new() { MaxDepth = 32, AllowDuplicateProperties = false };

    readonly HttpMessageInvoker http = new(transport, disposeHandler: false);
    // Per agent, because GitHub counts per installation: while an agent is held it makes no request at all.
    readonly ConcurrentDictionary<Guid, DateTimeOffset> held = new();

    // Set by the broker: a 401 means every credential held for the agent is worthless.
    public Action<Guid> OnUnauthorised { get; set; } = _ => { };

    // A handler for live use, with everything that could move a credential elsewhere switched off.
    public static SocketsHttpHandler LiveHandler() => new()
    {
        AllowAutoRedirect = false, UseCookies = false, Credentials = null, PreAuthenticate = false,
        ConnectTimeout = TimeSpan.FromSeconds(10), PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    };

    // A handler that follows redirects or adds credentials of its own would undo the checks below before they run.
    public static bool Acceptable(HttpMessageHandler handler)
    {
        while (handler is DelegatingHandler { InnerHandler: { } inner }) handler = inner;
        return handler switch
        {
            SocketsHttpHandler s => !s.AllowAutoRedirect && !s.UseCookies && s.Credentials is null,
            HttpClientHandler c => !c.AllowAutoRedirect && !c.UseCookies && c.Credentials is null && !c.UseDefaultCredentials,
            _ => true
        };
    }

    // ---- As the app (JWT) ----

    // The installation must belong to the enrolled app and account, cover selected repositories only, be live, and hold no
    // permission above the enrolled ceiling. An app the owner has since given more to is refused until that is put right.
    public async Task VerifyInstallationAsync(Enrolment agent, SecretValue jwt, CancellationToken cancellation)
    {
        using var body = await GetAsync(agent, jwt, $"/app/installations/{Digest.Text(agent.InstallationId)}", cancellation).ConfigureAwait(false);
        var root = body.RootElement;
        if (Long(root, "id") != agent.InstallationId || Long(root, "app_id") != agent.AppId ||
            Text(root, "app_slug") + "[bot]" != agent.BotLogin ||
            TextOrNull(root, "client_id") is { } client && client != agent.ClientId ||
            !Text(Object(root, "account"), "login").Equals(agent.Owner, StringComparison.OrdinalIgnoreCase))
            throw new Refusal(Codes.InstallationMismatch);
        if (!root.TryGetProperty("suspended_at", out var suspended)) throw new Refusal(Codes.Malformed);
        if (suspended.ValueKind != JsonValueKind.Null) throw new Refusal(Codes.InstallationSuspended);
        if (Text(root, "repository_selection") != "selected" || !PermissionSet.Within(Object(root, "permissions"), agent.Ceiling))
            throw new Refusal(Codes.InstallationTooWide);
    }

    // Asks for one repository and one operation's permissions, then checks that this is what came back. GitHub leaves out
    // of the token only what the app does not have, so a wider token would be a fault and a narrower one of no use.
    public async Task<(SecretValue Token, DateTimeOffset ExpiresUtc)> ExchangeAsync(Enrolment agent, PermissionSet needs, SecretValue jwt,
        CancellationToken cancellation)
    {
        using var body = await PostAsync(agent, jwt, $"/app/installations/{Digest.Text(agent.InstallationId)}/access_tokens",
            new { repository_ids = new[] { agent.RepositoryId }, permissions = needs.Wire }, HttpStatusCode.Created, cancellation).ConfigureAwait(false);
        var root = body.RootElement;
        if (Text(root, "repository_selection") != "selected" ||
            !root.TryGetProperty("repositories", out var list) || list.ValueKind != JsonValueKind.Array || list.GetArrayLength() != 1 ||
            Long(list[0], "id") != agent.RepositoryId ||
            !Text(list[0], "full_name").Equals(agent.Repository, StringComparison.OrdinalIgnoreCase))
            throw new Refusal(Codes.TokenRepository);
        if (!needs.Matches(Object(root, "permissions"))) throw new Refusal(Codes.TokenPermissions);
        var expires = Time(root, "expires_at");
        var now = clock.GetUtcNow();
        // GitHub's tokens last one hour. Five minutes either way allows for clocks that differ.
        if (expires <= now + TimeSpan.FromMinutes(5) || expires > now + TimeSpan.FromMinutes(65)) throw new Refusal(Codes.TokenExpiry);
        string token = Text(root, "token");
        return SecretValue.Usable(token) ? (new(token), expires) : throw new Refusal(Codes.Malformed);
    }

    // ---- As the installation ----

    // The bot account behind the app: its numeric id is what every author and reviewer check compares.
    public async Task VerifyBotAsync(Enrolment agent, SecretValue token, CancellationToken cancellation)
    {
        using var body = await GetAsync(agent, token, "/users/" + Uri.EscapeDataString(agent.BotLogin), cancellation).ConfigureAwait(false);
        if (ActorOf(body.RootElement) is not { Bot: true } actor || actor.Id != agent.BotUserId || actor.Login != agent.BotLogin)
            throw new Refusal(Codes.BotMismatch);
    }

    public async Task<string> BranchHeadAsync(Enrolment agent, SecretValue token, string branch, CancellationToken cancellation)
    {
        using var body = await GetAsync(agent, token, $"{Repo(agent)}/git/ref/heads/{branch}", cancellation).ConfigureAwait(false);
        var target = Object(body.RootElement, "object");
        if (Text(body.RootElement, "ref") != "refs/heads/" + branch || Text(target, "type") != "commit") throw new Refusal(Codes.Malformed);
        return Sha(target, "sha");
    }

    public async Task<Pull> PullAsync(Enrolment agent, SecretValue token, int number, CancellationToken cancellation)
    {
        using var body = await GetAsync(agent, token, $"{Repo(agent)}/pulls/{number}", cancellation).ConfigureAwait(false);
        var pull = PullOf(body.RootElement);
        if (pull.Number != number) throw new Refusal(Codes.Malformed);
        // The number was read inside the enrolled repository, but a renamed or recreated one could answer for it.
        if (pull.BaseRepository != agent.RepositoryId) throw new Refusal(Codes.PullWrongRepository);
        return pull;
    }

    // Every pull request ever opened from this branch into this base. One short page: the caller needs one of a very few.
    public async Task<List<Pull>> PullsFromAsync(Enrolment agent, SecretValue token, string branch, string baseBranch, CancellationToken cancellation)
    {
        string head = agent.Owner + ":" + Uri.EscapeDataString(branch), into = Uri.EscapeDataString(baseBranch);
        using var body = await GetAsync(agent, token, $"{Repo(agent)}/pulls?state=all&head={head}&base={into}&per_page={PageSize}", cancellation).ConfigureAwait(false);
        var rows = Rows(body.RootElement).Select(PullOf).ToList();
        return rows.Count < PageSize ? rows : throw new Refusal(Codes.TooLarge);
    }

    public Task<List<Review>> ReviewsAsync(Enrolment agent, SecretValue token, int number, CancellationToken cancellation) =>
        PagesAsync(agent, token, $"{Repo(agent)}/pulls/{number}/reviews?per_page={PageSize}", ReviewOf, cancellation);

    public Task<List<Comment>> CommentsAsync(Enrolment agent, SecretValue token, int number, DateTimeOffset since, CancellationToken cancellation)
    {
        string from = since.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        return PagesAsync(agent, token, $"{Repo(agent)}/issues/{number}/comments?per_page={PageSize}&since={from}", CommentOf, cancellation);
    }

    public async Task<(int Total, int Passed, int Failed, bool Complete)> ChecksAsync(Enrolment agent, SecretValue token, string sha, CancellationToken cancellation)
    {
        int total = 0, passed = 0, failed = 0, seen = 0;
        using (var status = await GetAsync(agent, token, $"{Repo(agent)}/commits/{sha}/status?per_page=100", cancellation).ConfigureAwait(false))
        {
            if (Sha(status.RootElement, "sha") != sha) throw new Refusal(Codes.Malformed);
            total += Int(status.RootElement, "total_count");
            foreach (var row in Rows(status.RootElement, "statuses"))
            {
                seen++;
                if (Text(row, "state") is var state && state == "success") passed++;
                else if (state is "failure" or "error") failed++;
            }
        }
        using var checks = await GetAsync(agent, token, $"{Repo(agent)}/commits/{sha}/check-runs?per_page=100", cancellation).ConfigureAwait(false);
        total += Int(checks.RootElement, "total_count");
        foreach (var row in Rows(checks.RootElement, "check_runs"))
        {
            seen++;
            if (Text(row, "status") != "completed") continue;
            if (Text(row, "conclusion") is "success" or "neutral" or "skipped") passed++; else failed++;
        }
        return (total, passed, failed, seen == total);
    }

    // ---- The three writes ----

    public async Task<Comment> CreateCommentAsync(Enrolment agent, SecretValue token, int number, string text)
    {
        using var body = await PostAsync(agent, token, $"{Repo(agent)}/issues/{number}/comments", new { body = text }, HttpStatusCode.Created).ConfigureAwait(false);
        return Written(() => CommentOf(body.RootElement));
    }

    public async Task<Pull> CreateDraftPullAsync(Enrolment agent, SecretValue token, string branch, string baseBranch, string title, string text)
    {
        using var body = await PostAsync(agent, token, $"{Repo(agent)}/pulls",
            new { title, head = branch, @base = baseBranch, body = text, draft = true, maintainer_can_modify = false }, HttpStatusCode.Created).ConfigureAwait(false);
        return Written(() => PullOf(body.RootElement));
    }

    public async Task<Review> CreateReviewAsync(Enrolment agent, SecretValue token, int number, string sha, ReviewVerdict verdict, string text)
    {
        string @event = verdict switch { ReviewVerdict.Approve => "APPROVE", ReviewVerdict.RequestChanges => "REQUEST_CHANGES", _ => "COMMENT" };
        using var body = await PostAsync(agent, token, $"{Repo(agent)}/pulls/{number}/reviews",
            new { commit_id = sha, body = text, @event }, HttpStatusCode.OK).ConfigureAwait(false);
        return Written(() => ReviewOf(body.RootElement));
    }

    // GitHub accepted the write, so an answer that cannot be read leaves the result unknown, not failed.
    static T Written<T>(Func<T> read)
    {
        try { return read(); }
        catch (Refusal refusal) { throw new Refusal(refusal.Code, uncertain: true); }
    }

    // ---- One way out ----

    async Task<List<T>> PagesAsync<T>(Enrolment agent, SecretValue token, string path, Func<JsonElement, T> read, CancellationToken cancellation)
    {
        var all = new List<T>();
        for (int page = 1; page <= MaxPages; page++)
        {
            using var body = await GetAsync(agent, token, $"{path}&page={page}", cancellation).ConfigureAwait(false);
            int before = all.Count;
            all.AddRange(Rows(body.RootElement).Select(read));
            if (all.Count - before < PageSize) return all;
        }
        throw new Refusal(Codes.TooLarge);      // a partial list must not pass for the whole one
    }

    static string Repo(Enrolment agent) => "/repos/" + agent.Repository;

    Task<JsonDocument> GetAsync(Enrolment agent, SecretValue credential, string path, CancellationToken cancellation) =>
        SendAsync(agent, credential, HttpMethod.Get, path, null, HttpStatusCode.OK, cancellation);

    // A write is not given the caller's cancellation: once it may have left, its result is waited for.
    Task<JsonDocument> PostAsync(Enrolment agent, SecretValue credential, string path, object content, HttpStatusCode expected,
        CancellationToken cancellation = default) =>
        SendAsync(agent, credential, HttpMethod.Post, path, content, expected, cancellation);

    async Task<JsonDocument> SendAsync(Enrolment agent, SecretValue credential, HttpMethod method, string path, object? content, HttpStatusCode expected,
        CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        bool write = method != HttpMethod.Get;
        if (held.TryGetValue(agent.AgentId, out var until))
        {
            if (until > clock.GetUtcNow()) throw new Refusal(Codes.RateLimited, retryAfterUtc: until);
            held.TryRemove(new(agent.AgentId, until));
        }
        // If the address does not come out exactly as written, something in it was read as part of the address.
        var target = new Uri(Origin + path, UriKind.Absolute);
        if (target.GetLeftPart(UriPartial.Authority) != Origin || target.PathAndQuery != path) throw new Refusal(Codes.Unexpected);

        using var request = new HttpRequestMessage(method, target);
        credential.Authorise(request);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.UserAgent.ParseAdd("poe-github-identity");
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        if (content is not null)
            request.Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(content)) { Headers = { ContentType = new("application/json") } };

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(timeout);
        HttpResponseMessage response;
        try { response = await http.SendAsync(request, deadline.Token).ConfigureAwait(false); }
        catch (Exception)
        {
            cancellation.ThrowIfCancellationRequested();
            throw new Refusal(deadline.IsCancellationRequested ? Codes.TimedOut : Codes.Unavailable, uncertain: write);
        }
        using (response)
        {
            if (response.RequestMessage?.RequestUri is { } answered && answered != target) throw new Refusal(Codes.Redirected, uncertain: write);
            if (response.StatusCode != expected) throw await FailureAsync(agent, response, write, deadline.Token).ConfigureAwait(false);
            byte[] bytes;
            try { bytes = await ReadAsync(response.Content, MaxResponse, deadline.Token).ConfigureAwait(false); }
            catch (Refusal) { throw new Refusal(Codes.TooLarge, uncertain: write); }
            catch (Exception)
            {
                cancellation.ThrowIfCancellationRequested();
                throw new Refusal(deadline.IsCancellationRequested ? Codes.TimedOut : Codes.Unavailable, uncertain: write);
            }
            try { return JsonDocument.Parse(bytes, Strict); }
            catch (JsonException) { throw new Refusal(Codes.Malformed, uncertain: write); }
        }
    }

    // What an answer other than success means. A 4xx is GitHub saying it did nothing. Anything else after a write is not
    // known to have done nothing.
    async Task<Refusal> FailureAsync(Enrolment agent, HttpResponseMessage response, bool write, CancellationToken cancellation)
    {
        int status = (int)response.StatusCode;
        if (status is 403 or 429 && await HoldAsync(response, status, cancellation).ConfigureAwait(false) is { } until)
        {
            held[agent.AgentId] = until;
            return new(Codes.RateLimited, retryAfterUtc: until);
        }
        if (status == 401) OnUnauthorised(agent.AgentId);
        return status switch
        {
            >= 300 and < 400 => new(Codes.Redirected),
            401 => new(Codes.Unauthorised),
            403 => new(Codes.Forbidden),
            404 or 410 => new(Codes.NotFound),
            400 or 422 => new(Codes.Rejected),
            >= 500 => new(Codes.Unavailable, uncertain: write),
            _ => new(Codes.Unexpected, uncertain: write)
        };
    }

    // GitHub's rules: wait for Retry-After; else, with nothing remaining, for the reset time; else at least a minute. A 403
    // with neither header is a limit only if it says so.
    async Task<DateTimeOffset?> HoldAsync(HttpResponseMessage response, int status, CancellationToken cancellation)
    {
        var now = clock.GetUtcNow();
        DateTimeOffset? until = null;
        if (response.Headers.RetryAfter is { } after) until = after.Date ?? now + (after.Delta ?? ShortestHold);
        else if (Header(response, "x-ratelimit-remaining") == "0")
            until = long.TryParse(Header(response, "x-ratelimit-reset"), NumberStyles.None, CultureInfo.InvariantCulture, out long epoch) &&
                epoch <= DateTimeOffset.MaxValue.ToUnixTimeSeconds() ? DateTimeOffset.FromUnixTimeSeconds(epoch) : now + ShortestHold;
        else if (status == 429 || await SaysLimitAsync(response, cancellation).ConfigureAwait(false)) until = now + ShortestHold;
        if (until is not { } hold) return null;
        var (soonest, latest) = (now + TimeSpan.FromSeconds(1), now + LongestHold);
        return hold < soonest ? soonest : hold > latest ? latest : hold;
    }

    static string? Header(HttpResponseMessage response, string name) => response.Headers.TryGetValues(name, out var values) ? values.First().Trim() : null;

    static async Task<bool> SaysLimitAsync(HttpResponseMessage response, CancellationToken cancellation)
    {
        try
        {
            byte[] body = await ReadAsync(response.Content, 16 * 1024, cancellation).ConfigureAwait(false);
            return Encoding.UTF8.GetString(body).Contains("rate limit", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception) { return false; }
    }

    static async Task<byte[]> ReadAsync(HttpContent content, int limit, CancellationToken cancellation)
    {
        if (content.Headers.ContentLength > limit) throw new Refusal(Codes.TooLarge);
        using var input = await content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
        using var memory = new MemoryStream();
        var buffer = new byte[32 * 1024];
        for (int n; (n = await input.ReadAsync(buffer, cancellation).ConfigureAwait(false)) > 0;)
        {
            if (memory.Length + n > limit) throw new Refusal(Codes.TooLarge);
            memory.Write(buffer, 0, n);
        }
        return memory.ToArray();
    }

    // ---- Reading GitHub's JSON: a missing or misshapen field is an answer that cannot be trusted ----

    static Pull PullOf(JsonElement e)
    {
        JsonElement head = Object(e, "head"), into = Object(e, "base");
        return new(Int(e, "number"), Long(Object(into, "repo"), "id"),
            head.TryGetProperty("repo", out var repo) && repo.ValueKind == JsonValueKind.Object ? Long(repo, "id") : null,      // null once a fork is deleted
            Text(head, "ref"), Sha(head, "sha"), Text(into, "ref"), Text(e, "state") == "open",
            e.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True, Time(e, "created_at"), TimeOrNull(e, "merged_at"),
            Author(e), Text(e, "title"), TextOrNull(e, "body") ?? "");
    }

    static Review ReviewOf(JsonElement e) => new(Long(e, "id"), Author(e), Text(e, "state"), TextOrNull(e, "commit_id") is null ? null : Sha(e, "commit_id"),
        TimeOrNull(e, "submitted_at"), TextOrNull(e, "body") ?? "");

    static Comment CommentOf(JsonElement e) => new(Long(e, "id"), Author(e), TextOrNull(e, "body") ?? "");

    // GitHub gives no user once an account is deleted.
    static Actor? Author(JsonElement e) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty("user", out var user) ? ActorOf(user) : null;
    static Actor? ActorOf(JsonElement e) => e.ValueKind == JsonValueKind.Null ? null : new(Long(e, "id"), Text(e, "login"), Text(e, "type") == "Bot");

    static JsonElement? Member(JsonElement e, string name, JsonValueKind kind)
    {
        if (e.ValueKind != JsonValueKind.Object) throw new Refusal(Codes.Malformed);
        if (!e.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null) return null;
        return value.ValueKind == kind ? value : throw new Refusal(Codes.Malformed);
    }

    static JsonElement Required(JsonElement e, string name, JsonValueKind kind) => Member(e, name, kind) ?? throw new Refusal(Codes.Malformed);
    static JsonElement Object(JsonElement e, string name) => Required(e, name, JsonValueKind.Object);
    static IEnumerable<JsonElement> Rows(JsonElement e, string name) => Required(e, name, JsonValueKind.Array).EnumerateArray();
    static IEnumerable<JsonElement> Rows(JsonElement e) => e.ValueKind == JsonValueKind.Array ? e.EnumerateArray() : throw new Refusal(Codes.Malformed);
    static string? TextOrNull(JsonElement e, string name) => Member(e, name, JsonValueKind.String)?.GetString();
    static string Text(JsonElement e, string name) => TextOrNull(e, name) ?? throw new Refusal(Codes.Malformed);
    static long Long(JsonElement e, string name) =>
        Required(e, name, JsonValueKind.Number).TryGetInt64(out long number) && number >= 0 ? number : throw new Refusal(Codes.Malformed);
    static int Int(JsonElement e, string name) => Long(e, name) is <= int.MaxValue and var number ? (int)number : throw new Refusal(Codes.Malformed);
    static string Sha(JsonElement e, string name) => Text(e, name) is var sha && Names.Sha(sha) ? sha : throw new Refusal(Codes.Malformed);
    static DateTimeOffset Time(JsonElement e, string name) => TimeOrNull(e, name) ?? throw new Refusal(Codes.Malformed);
    static DateTimeOffset? TimeOrNull(JsonElement e, string name)
    {
        if (TextOrNull(e, name) is not { } text) return null;
        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var time)
            ? time : throw new Refusal(Codes.Malformed);
    }

    public void Dispose() => http.Dispose();
}
