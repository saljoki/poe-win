using System.Buffers.Text;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Poe.GitHub.Identity.Tests;

internal sealed class FakeClock(DateTimeOffset start) : TimeProvider
{
    long ticks = start.UtcTicks;
    public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref ticks), TimeSpan.Zero);
    public void Advance(TimeSpan by) => Interlocked.Add(ref ticks, by.Ticks);
}

internal sealed record Account(long Id, string Login, string Type);
internal sealed class FakeApp
{
    public required long Id { get; init; }
    public required string ClientId { get; init; }
    public required string Slug { get; set; }
    public required RSA PublicKey { get; init; }
    public required Account Bot { get; set; }
}
internal sealed class FakeInstallation
{
    public required long Id { get; init; }
    public required FakeApp App { get; init; }
    public required string Account { get; set; }
    public required HashSet<long> Repositories { get; init; }
    public required Dictionary<string, string> Permissions { get; init; }
    public string Selection { get; set; } = "selected";
    public bool Suspended { get; set; }
}
internal sealed class FakePull
{
    public required int Number { get; init; }
    public required string Title { get; init; }
    public required string Body { get; init; }
    public required string Head { get; init; }
    public required string Base { get; set; }
    public required string Sha { get; set; }
    public Account? Author { get; set; }
    public long? HeadRepository { get; set; }
    public bool Draft { get; set; }
    public string State { get; set; } = "open";
    public DateTimeOffset Created { get; init; }
    public DateTimeOffset? Merged { get; set; }
    public List<FakeReview> Reviews { get; } = [];
}
internal sealed class FakeReview
{
    public required long Id { get; init; }
    public Account? Author { get; init; }
    public required string State { get; set; }
    public required string Commit { get; init; }
    public required string Body { get; init; }
    public required DateTimeOffset Submitted { get; init; }
}
internal sealed record FakeComment(long Id, int Issue, Account Author, string Body, DateTimeOffset Created);
internal sealed class FakeRepository
{
    public required long Id { get; set; }
    public required string FullName { get; init; }
    public Dictionary<string, string> Branches { get; } = [];
    public List<FakePull> Pulls { get; } = [];
    public List<FakeComment> Comments { get; } = [];
    public List<(string State, string Context)> Statuses { get; } = [];
    public List<(string Status, string? Conclusion)> CheckRuns { get; } = [];
    public int ExtraCheckRuns { get; set; }
}
internal sealed record Seen(string Method, string Path, string? App, string Body);

// GitHub as the broker's tests need it: it holds the state, authenticates the app by its key and the installation by its
// token, and enforces repository and permission itself. It also serves the calls the broker must never make, so that a
// broker that made one with too wide a token would really merge, and the test would see the merge.
internal sealed partial class FakeGitHub(TimeProvider clock) : HttpMessageHandler, IOfflineTransport
{
    sealed record Token(FakeInstallation Installation, HashSet<long> Repositories, Dictionary<string, string> Permissions, DateTimeOffset Expires);
    sealed class Answer(int status, object body) : Exception { public int Status { get; } = status; public object Body { get; } = body; }

    readonly object gate = new();
    readonly Dictionary<string, Token> tokens = [];
    long nextId = 1000;

    public List<FakeApp> Apps { get; } = [];
    public List<FakeInstallation> Installations { get; } = [];
    public List<FakeRepository> Repositories { get; } = [];
    public List<Seen> Log { get; } = [];
    public List<string> Secrets { get; } = [];              // every JWT received and token issued
    public List<string> Effects { get; } = [];              // everything that changed
    public int Exchanges { get; private set; }

    // Faults. Before runs ahead of any effect, After once the effect has happened; either may answer, delay or throw.
    public Func<Seen, CancellationToken, Task<HttpResponseMessage?>>? Before { get; set; }
    public Func<Seen, CancellationToken, Task<HttpResponseMessage?>>? After { get; set; }
    public Action<string, JsonObject>? Edit { get; set; }   // rewrites a successful answer: ("token", body), ("installation", body) ...

    public int Calls { get { lock (gate) return Log.Count; } }
    public Seen[] Requests { get { lock (gate) return [.. Log]; } }
    public string[] Writes { get { lock (gate) return [.. Effects]; } }
    public long NextId() => Interlocked.Increment(ref nextId);
    public void ExpireTokens() { lock (gate) tokens.Clear(); }

    public static string Sha(string seed) => Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes(seed)));

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
    {
        var uri = request.RequestUri!;
        if (uri.Scheme != "https" || uri.Host != "api.github.com" || uri.Port != 443) throw new InvalidOperationException("The broker left the fixed origin.");
        string body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellation);
        string credential = request.Headers.Authorization is { Scheme: "Bearer", Parameter: { } value } ? value : throw new InvalidOperationException("No bearer credential.");
        if (!request.Headers.UserAgent.Any() || !request.Headers.Contains("X-GitHub-Api-Version")) throw new InvalidOperationException("Missing a header GitHub needs.");
        Seen seen;
        lock (gate)
        {
            Secrets.Add(credential);
            seen = new(request.Method.Method, uri.PathAndQuery, tokens.TryGetValue(credential, out var t) ? t.Installation.App.Slug : null, body);
            Log.Add(seen);
        }
        if (Before is not null && await Before(seen, cancellation) is { } early) return With(early, request);
        HttpResponseMessage response;
        try
        {
            (int status, object? result) made;
            lock (gate) made = Serve(request.Method.Method, uri, credential, body.Length == 0 ? null : JsonNode.Parse(body)!.AsObject());
            response = Respond(made.status, made.result);
        }
        catch (Answer answer) { response = Respond(answer.Status, answer.Body); }
        if (After is not null && await After(seen, cancellation) is { } late) return With(late, request);
        return With(response, request);
    }

    static HttpResponseMessage With(HttpResponseMessage response, HttpRequestMessage request) { response.RequestMessage ??= request; return response; }
    public static HttpResponseMessage Respond(int status, object? body, params (string Name, string Value)[] headers)
    {
        var response = new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body as string ?? JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
        foreach (var (name, value) in headers) response.Headers.TryAddWithoutValidation(name, value);
        return response;
    }

    // ---- Who is asking ----

    FakeApp AppOf(string jwt)
    {
        string[] parts = jwt.Split('.');
        if (parts.Length != 3) throw new Answer(401, new { message = "A JSON web token could not be decoded" });
        using var header = JsonDocument.Parse(Base64Url.DecodeFromChars(parts[0]));
        using var claims = JsonDocument.Parse(Base64Url.DecodeFromChars(parts[1]));
        string issuer = claims.RootElement.GetProperty("iss").GetString()!;
        long issued = claims.RootElement.GetProperty("iat").GetInt64(), expires = claims.RootElement.GetProperty("exp").GetInt64(), now = clock.GetUtcNow().ToUnixTimeSeconds();
        var app = Apps.SingleOrDefault(a => a.ClientId == issuer) ?? throw new Answer(401, new { message = "Integration not found" });
        if (header.RootElement.GetProperty("alg").GetString() != "RS256" ||
            !app.PublicKey.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), Base64Url.DecodeFromChars(parts[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
            throw new Answer(401, new { message = "A JSON web token could not be decoded" });
        if (issued > now || expires <= now || expires > now + 600) throw new Answer(401, new { message = "'Expiration time' claim ('exp') is too far in the future" });
        return app;
    }

    Token Installed(string credential)
    {
        if (!tokens.TryGetValue(credential, out var token) || token.Expires <= clock.GetUtcNow() || token.Installation.Suspended) throw new Answer(401, new { message = "Bad credentials" });
        return token;
    }

    (Token, FakeRepository) Allowed(string credential, string name, params string[] anyOf)
    {
        var token = Installed(credential);
        var repository = Repositories.SingleOrDefault(r => r.FullName.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (repository is null || !token.Repositories.Contains(repository.Id)) throw new Answer(404, new { message = "Not Found" });
        foreach (string need in anyOf)
        {
            string[] parts = need.Split(':');
            if (token.Permissions.TryGetValue(parts[0], out var level) && (level == parts[1] || level == "write")) return (token, repository);
        }
        throw new Answer(403, new { message = "Resource not accessible by integration" });
    }

    // ---- What it serves ----

    (int, object?) Serve(string method, Uri uri, string credential, JsonObject? body)
    {
        string path = uri.AbsolutePath;
        var query = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]));
        if (InstallationPath().Match(path) is { Success: true } installationMatch)
        {
            var app = AppOf(credential);
            var installation = Installations.SingleOrDefault(i => i.Id == long.Parse(installationMatch.Groups[1].Value) && i.App == app) ?? throw new Answer(404, new { message = "Not Found" });
            if (installationMatch.Groups[2].Success && method == "POST") return (201, Exchange(installation, body!));
            if (method == "GET") return (200, Edited("installation", new JsonObject
            {
                ["id"] = installation.Id, ["app_id"] = app.Id, ["client_id"] = app.ClientId, ["app_slug"] = app.Slug, ["account"] = new JsonObject { ["login"] = installation.Account },
                ["repository_selection"] = installation.Selection, ["permissions"] = Json(installation.Permissions), ["suspended_at"] = installation.Suspended ? "2026-01-01T00:00:00Z" : null
            }));
        }
        if (method == "GET" && path.StartsWith("/users/", StringComparison.Ordinal))
        {
            Installed(credential);
            var user = Apps.Select(a => a.Bot).SingleOrDefault(b => b.Login == Uri.UnescapeDataString(path[7..])) ?? throw new Answer(404, new { message = "Not Found" });
            return (200, Edited("user", User(user)!));
        }
        var match = RepositoryPath().Match(path);
        if (!match.Success) throw new Answer(404, new { message = "Not Found" });
        return Repository(method, match.Groups[1].Value, match.Groups[2].Value, query, credential, body);
    }

    JsonObject Exchange(FakeInstallation installation, JsonObject body)
    {
        Exchanges++;
        if (installation.Suspended) throw new Answer(403, new { message = "This installation has been suspended" });
        var ids = body["repository_ids"]?.AsArray().Select(i => i!.GetValue<long>()).ToHashSet() ?? installation.Repositories;
        if (!ids.IsSubsetOf(installation.Repositories))
            throw new Answer(422, new { message = "There is at least one repository that does not exist or is not accessible to the parent installation." });
        var wanted = body["permissions"]?.AsObject().ToDictionary(p => p.Key, p => p.Value!.GetValue<string>()) ?? installation.Permissions;
        if (wanted.Any(p => !installation.Permissions.TryGetValue(p.Key, out var level) || level != p.Value && level != "write"))
            throw new Answer(422, new { message = "The permissions requested are not granted to this installation." });
        // The stateless format GitHub moved to in October 2026: ghs_APPID_JWT, about 520 characters.
        static string Hex(int bytes) => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(bytes));
        string value = $"ghs_{installation.App.Id}_eyJ{Hex(20)}.eyJ{Hex(60)}.{Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(256))}";
        var answer = Edited("token", new JsonObject
        {
            ["token"] = value, ["expires_at"] = Stamp(clock.GetUtcNow().AddHours(1)), ["permissions"] = Json(wanted), ["repository_selection"] = "selected",
            ["repositories"] = new JsonArray([.. ids.Select(id => (JsonNode)new JsonObject { ["id"] = id, ["full_name"] = Repositories.Single(r => r.Id == id).FullName })])
        });
        tokens[value] = new(installation, ids, wanted, clock.GetUtcNow().AddHours(1));
        Secrets.Add(value);
        return answer;
    }

    (int, object?) Repository(string method, string name, string rest, Dictionary<string, string> query, string credential, JsonObject? body)
    {
        (Token Token, FakeRepository Repository) Needs(params string[] anyOf) => Allowed(credential, name, anyOf);
        int Number(Match m) => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        FakePull Pull(FakeRepository r, int number) => r.Pulls.SingleOrDefault(p => p.Number == number) ?? throw new Answer(404, new { message = "Not Found" });
        int page = int.Parse(query.GetValueOrDefault("page", "1")), size = int.Parse(query.GetValueOrDefault("per_page", "30"));
        JsonArray Page(IEnumerable<JsonNode> rows) => new([.. rows.Skip((page - 1) * size).Take(size)]);

        if (Match(rest, @"^git/ref/heads/(.+)$") is { } reference && method == "GET")
        {
            var (_, r) = Needs("contents:read");
            string branch = reference.Groups[1].Value;
            return r.Branches.TryGetValue(branch, out var sha)
                ? (200, Edited("ref", new JsonObject { ["ref"] = "refs/heads/" + branch, ["object"] = new JsonObject { ["type"] = "commit", ["sha"] = sha } }))
                : throw new Answer(404, new { message = "Not Found" });
        }
        if (Match(rest, @"^issues/(\d+)/comments$") is { } comments)
        {
            // GitHub accepts either permission here.
            var (token, r) = Needs(method == "GET" ? ["issues:read", "pull_requests:read"] : ["issues:write", "pull_requests:write"]);
            if (method == "GET")
                return (200, Page(r.Comments.Where(c => c.Issue == Number(comments) && c.Created >= DateTimeOffset.Parse(query["since"], CultureInfo.InvariantCulture)).Select(Comment)));
            var comment = new FakeComment(NextId(), Number(comments), token.Installation.App.Bot, body!["body"]!.GetValue<string>(), clock.GetUtcNow());
            r.Comments.Add(comment);
            Effects.Add($"comment {name}#{comment.Issue} by {comment.Author.Login}");
            return (201, Edited("comment", Comment(comment)));
        }
        if (rest == "pulls" && method == "GET")
        {
            var (_, r) = Needs("pull_requests:read");
            return (200, Page(r.Pulls.Where(p => query["head"] == name.Split('/')[0] + ":" + p.Head && query.GetValueOrDefault("base", p.Base) == p.Base).Select(p => PullJson(r, p))));
        }
        if (rest == "pulls" && method == "POST")
        {
            var (token, r) = Needs("pull_requests:write");
            string head = body!["head"]!.GetValue<string>(), into = body["base"]!.GetValue<string>();
            if (!r.Branches.TryGetValue(head, out var sha) || !r.Branches.ContainsKey(into) || head == into || r.Pulls.Any(p => p.Head == head && p.Base == into && p.State == "open"))
                throw new Answer(422, new { message = "Validation Failed" });
            var pull = AddPull(r, token.Installation.App.Bot, head, into, sha, body["title"]!.GetValue<string>(), body["body"]!.GetValue<string>(), body["draft"]?.GetValue<bool>() ?? false);
            Effects.Add($"pull {name}#{pull.Number} by {pull.Author!.Login}{(pull.Draft ? " draft" : "")}");
            return (201, Edited("pull", PullJson(r, pull)));
        }
        if (Match(rest, @"^pulls/(\d+)$") is { } single && method == "GET")
        {
            var (_, r) = Needs("pull_requests:read");
            return (200, Edited("pull", PullJson(r, Pull(r, Number(single)))));
        }
        if (Match(rest, @"^pulls/(\d+)/reviews$") is { } reviews)
        {
            var (token, r) = Needs(method == "GET" ? "pull_requests:read" : "pull_requests:write");
            var pull = Pull(r, Number(reviews));
            if (method == "GET") return (200, Page(pull.Reviews.Select(ReviewJson)));
            string @event = body!["event"]!.GetValue<string>(), commit = body["commit_id"]?.GetValue<string>() ?? pull.Sha;
            // GitHub's own rule, which the broker must not rely on.
            if (@event != "COMMENT" && pull.Author?.Id == token.Installation.App.Bot.Id) throw new Answer(422, new { message = "Can not approve your own pull request" });
            var review = AddReview(pull, token.Installation.App.Bot,
                @event switch { "APPROVE" => "APPROVED", "REQUEST_CHANGES" => "CHANGES_REQUESTED", _ => "COMMENTED" },
                commit, body["body"]!.GetValue<string>());
            Effects.Add($"review {name}#{pull.Number} {review.State} {commit[..7]} by {review.Author!.Login}");
            return (200, Edited("review", ReviewJson(review)));
        }
        if (Match(rest, @"^commits/([0-9a-f]{40})/status$") is { } status && method == "GET")
        {
            var (_, r) = Needs("statuses:read");
            return (200, new JsonObject { ["sha"] = status.Groups[1].Value, ["state"] = "pending", ["total_count"] = r.Statuses.Count,
                ["statuses"] = new JsonArray([.. r.Statuses.Select(s => (JsonNode)new JsonObject { ["state"] = s.State, ["context"] = s.Context })]) });
        }
        if (Match(rest, @"^commits/([0-9a-f]{40})/check-runs$") is not null && method == "GET")
        {
            var (_, r) = Needs("checks:read");
            return (200, new JsonObject { ["total_count"] = r.CheckRuns.Count + r.ExtraCheckRuns,
                ["check_runs"] = new JsonArray([.. r.CheckRuns.Select(c => (JsonNode)new JsonObject { ["status"] = c.Status, ["conclusion"] = c.Conclusion })]) });
        }

        // Never to be asked for by the broker. Each needs what GitHub's documentation says it needs.
        string? needed = (method, rest) switch
        {
            ("PUT", var p) when p.EndsWith("/merge", StringComparison.Ordinal) => "contents:write",
            ("POST" or "PATCH" or "DELETE", var p) when p.StartsWith("git/refs", StringComparison.Ordinal) => "contents:write",
            ("PUT", var p) when p.StartsWith("contents/.github/workflows", StringComparison.Ordinal) => "workflows:write",
            ("PUT", var p) when p.StartsWith("contents/", StringComparison.Ordinal) => "contents:write",
            ("PUT", var p) when p.EndsWith("/protection", StringComparison.Ordinal) => "administration:write",
            ("POST", var p) when p.EndsWith("/dispatches", StringComparison.Ordinal) => "actions:write",
            ("POST", "deployments") => "deployments:write",
            ("PATCH", "") => "administration:write",
            _ => null
        };
        if (needed is null) throw new Answer(404, new { message = "Not Found" });
        Needs(needed);
        Effects.Add("PROTECTED " + method + " " + rest);
        return (200, new { ok = true });
    }

    // ---- State the tests set up, as people and other accounts would ----

    public FakePull AddPull(FakeRepository r, Account? author, string head, string into, string sha, string title = "Title", string body = "", bool draft = true, DateTimeOffset? created = null)
    {
        lock (gate)
        {
            var pull = new FakePull
            {
                Number = r.Pulls.Count + 40, Title = title, Body = body, Head = head, Base = into, Sha = sha, Author = author, HeadRepository = r.Id,
                Draft = draft, Created = created ?? clock.GetUtcNow()
            };
            r.Pulls.Add(pull);
            return pull;
        }
    }

    public FakeReview AddReview(FakePull pull, Account? author, string state, string commit, string body = "text", DateTimeOffset? at = null)
    {
        var review = new FakeReview { Id = NextId(), Author = author, State = state, Commit = commit, Body = body, Submitted = at ?? clock.GetUtcNow() };
        lock (gate) pull.Reviews.Add(review);
        return review;
    }

    JsonObject Edited(string kind, JsonObject body) { Edit?.Invoke(kind, body); return body; }
    static JsonObject? User(Account? a) => a is null ? null : new() { ["id"] = a.Id, ["login"] = a.Login, ["type"] = a.Type };
    static JsonObject Json(Dictionary<string, string> map) => new([.. map.Select(p => KeyValuePair.Create(p.Key, (JsonNode?)p.Value))]);
    static string Stamp(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
    static JsonObject Comment(FakeComment c) => new() { ["id"] = c.Id, ["user"] = User(c.Author), ["body"] = c.Body, ["created_at"] = Stamp(c.Created) };
    static JsonObject ReviewJson(FakeReview r) => new() { ["id"] = r.Id, ["user"] = User(r.Author), ["state"] = r.State,
        ["commit_id"] = r.Commit, ["body"] = r.Body, ["submitted_at"] = Stamp(r.Submitted) };
    static JsonObject PullJson(FakeRepository r, FakePull p) => new()
    {
        ["number"] = p.Number, ["state"] = p.State, ["draft"] = p.Draft, ["title"] = p.Title, ["body"] = p.Body, ["user"] = User(p.Author), ["created_at"] = Stamp(p.Created),
        ["merged_at"] = p.Merged is { } m ? Stamp(m) : null, ["merged_by"] = null,
        ["head"] = new JsonObject { ["ref"] = p.Head, ["sha"] = p.Sha, ["repo"] = p.HeadRepository is { } id ? new JsonObject { ["id"] = id } : null },
        ["base"] = new JsonObject { ["ref"] = p.Base, ["sha"] = Sha("base"), ["repo"] = new JsonObject { ["id"] = r.Id } }
    };
    static Match? Match(string text, string pattern) => Regex.Match(text, pattern) is { Success: true } m ? m : null;

    [GeneratedRegex(@"^/app/installations/(\d+)(/access_tokens)?$")] private static partial Regex InstallationPath();
    [GeneratedRegex(@"^/repos/([^/]+/[^/]+)/?(.*)$")] private static partial Regex RepositoryPath();
}
