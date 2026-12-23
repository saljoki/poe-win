using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Poe.Contracts;

namespace Poe.GitHub.Identity.Tests;

internal static class Check
{
    public static void That([System.Diagnostics.CodeAnalysis.DoesNotReturnIf(false)] bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    public static void Code<T>(BrokerResult<T> result, string code, BrokerStatus status = BrokerStatus.Refused) where T : class =>
        That(result.Code == code && result.Status == status, $"expected {status} {code}, got {result.Status} {result.Code}");

    public static T Done<T>(BrokerResult<T> result, string code = Codes.Ok) where T : class
    {
        Code(result, code, BrokerStatus.Done);
        return result.Value ?? throw new InvalidOperationException("no value");
    }
}

internal sealed class FakeKeys : IAppKeyStore
{
    public Dictionary<Guid, IAppKeySigner> Signers { get; } = [];
    public Func<Guid, IAppKeySigner?>? Override { get; set; }
    public IAppKeySigner? Find(Guid agentId) => Override is not null ? Override(agentId) : Signers.GetValueOrDefault(agentId);
}

internal sealed class FakeSigner(string publicKey, Func<ReadOnlyMemory<byte>, byte[]> sign) : IAppKeySigner
{
    public string PublicKey => publicKey;
    public ValueTask<byte[]> SignAsync(ReadOnlyMemory<byte> data, CancellationToken cancellation) => new(sign(data));
}

// One repository, a builder app and a reviewer app, each with its own key, and a broker in front of them.
internal sealed class World : IDisposable
{
    // Made here at run time and never written anywhere. One set for the whole run, because making them is slow.
    static readonly RSA[] Keys = [.. Enumerable.Range(0, 3).Select(_ => RSA.Create(2048))];
    public const string Repo = "acme/widgets";
    public const long RepoId = 501, OtherRepoId = 502;
    public static readonly string Plan = Convert.ToHexStringLower(SHA256.HashData("plan"u8));
    public static readonly string Head1 = FakeGitHub.Sha("head-1"), Head2 = FakeGitHub.Sha("head-2"), Main = FakeGitHub.Sha("main");
    public static readonly Account Human = new(77, "owner-person", "User");
    public static readonly Caller Owner = new(Guid.Parse("11111111-1111-1111-1111-111111111111"));
    public static readonly Caller Codex = new(Guid.Parse("22222222-2222-2222-2222-222222222222"));
    public static readonly Caller Claude = new(Guid.Parse("33333333-3333-3333-3333-333333333333"));
    public static readonly Caller Third = new(Guid.Parse("44444444-4444-4444-4444-444444444444"));

    public FakeClock Clock { get; } = new(new(2026, 12, 20, 9, 0, 0, TimeSpan.Zero));
    public FakeGitHub GitHub { get; }
    public FakeKeys Store { get; } = new();
    public string Folder { get; } = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "poe-gh-identity-" + Guid.NewGuid().ToString("N"))).FullName;
    public string Database => Path.Combine(Folder, "identity.db");
    public GitHubIdentityBroker Broker { get; private set; }
    public FakeRepository Widgets { get; }
    public FakeApp CodexApp { get; }
    public FakeApp ClaudeApp { get; }
    public FakeApp ThirdApp { get; }
    public GitHubIdentityOptions Options { get; set; } = new(Enabled: true, OwnerActorIds: [Owner.ActorId]);

    public World(bool enrol = true)
    {
        GitHub = new(Clock);
        Widgets = new() { Id = RepoId, FullName = Repo };
        Widgets.Branches["main"] = Main;
        Widgets.Branches["feature/x"] = Head1;
        GitHub.Repositories.Add(Widgets);
        GitHub.Repositories.Add(new() { Id = OtherRepoId, FullName = "acme/other" });
        CodexApp = App(0, 9001, "poe-codex");
        ClaudeApp = App(1, 9002, "poe-claude");
        ThirdApp = App(2, 9003, "poe-antigravity");
        Broker = GitHubIdentityBroker.Open(Options, Database, Store, GitHub, Clock);
        if (!enrol) return;
        Check.Done(Broker.Enrol(Owner, Enrolment(Codex, CodexApp, AgentRoles.Builder)));
        Check.Done(Broker.Enrol(Owner, Enrolment(Claude, ClaudeApp, AgentRoles.Reviewer)));
    }

    FakeApp App(int key, long id, string slug)
    {
        var app = new FakeApp { Id = id, ClientId = "Iv23li" + slug.Replace("-", "") + id, Slug = slug, PublicKey = Keys[key], Bot = new(id * 10, slug + "[bot]", "Bot") };
        GitHub.Apps.Add(app);
        GitHub.Installations.Add(new()
        {
            Id = id + 100, App = app, Account = "acme", Repositories = [RepoId],
            Permissions = new() { ["metadata"] = "read", ["contents"] = "read", ["issues"] = "write", ["pull_requests"] = "write", ["statuses"] = "read", ["checks"] = "read" }
        });
        return app;
    }

    public static RSA Key(int index) => Keys[index];
    public FakeInstallation InstallationOf(FakeApp app) => GitHub.Installations.Single(i => i.App == app);

    public Enrolment Enrolment(Caller agent, FakeApp app, AgentRoles roles, long revision = 1, bool addKey = true)
    {
        var signer = new RsaAppKeySigner(app.PublicKey);
        if (addKey) Store.Signers[agent.ActorId] = signer;
        return new(agent.ActorId, revision, app.Id, app.ClientId, InstallationOf(app).Id, app.Bot.Id, app.Bot.Login, RepoId, Repo,
            PermissionSet.Of("contents:read", "issues:write", "pull_requests:write", "statuses:read", "checks:read"), roles, signer.PublicKey);
    }

    public Assignment Builder(Caller? agent = null, string? branch = "feature/x", int? issue = 7, int writes = 10, TimeSpan? life = null, long revision = 1) =>
        new(Guid.NewGuid(), (agent ?? Codex).ActorId, revision, AgentRoles.Builder, RepoId, Repo, issue, branch, branch is null ? null : "main", null, Plan, writes,
            Clock.GetUtcNow() + (life ?? TimeSpan.FromHours(8)));
    public Assignment Reviewer(int pull, Caller? agent = null, int writes = 10, TimeSpan? life = null, long revision = 1) =>
        new(Guid.NewGuid(), (agent ?? Claude).ActorId, revision, AgentRoles.Reviewer, RepoId, Repo, null, null, null, pull, Plan, writes,
            Clock.GetUtcNow() + (life ?? TimeSpan.FromHours(8)));

    public AssignmentApproval Approve(Assignment a) => new(Guid.NewGuid(), a.Digest, Clock.GetUtcNow());
    public Assignment Assign(Assignment a) { Check.Done(Broker.Assign(Owner, a, Approve(a))); return a; }

    public Task<BrokerResult<OperationReceipt>> Comment(Assignment a, string text, CommentTarget on = CommentTarget.Issue, Caller? agent = null) =>
        Broker.CommentAsync(agent ?? new(a.AgentId), new(a.AssignmentId, a.Digest, on, text));
    public Task<BrokerResult<OperationReceipt>> Draft(Assignment a, string? head = null, string title = "Add x", string body = "Adds x.", Caller? agent = null) =>
        Broker.CreateDraftPullRequestAsync(agent ?? new(a.AgentId), new(a.AssignmentId, a.Digest, head ?? Head1, title, body));
    public Task<BrokerResult<OperationReceipt>> Review(Assignment a, ReviewVerdict verdict, string? head = null, string body = "Looks right.", Caller? agent = null) =>
        Broker.SubmitReviewAsync(agent ?? new(a.AgentId), new(a.AssignmentId, a.Digest, head ?? Head1, verdict, body));

    // A pull request the reviewer may review: opened by a person, or by the builder's own app.
    public FakePull Pull(Account? author = null, string head = "feature/x", string? sha = null) => GitHub.AddPull(Widgets, author ?? CodexApp.Bot, head, "main", sha ?? Head1);

    public void Reopen()
    {
        Broker.Dispose();
        Broker = GitHubIdentityBroker.Open(Options, Database, Store, GitHub, Clock);
    }

    // Closes the broker for good, for tests that go on to damage its store.
    string? audited;
    public void Close()
    {
        audited ??= string.Concat(Broker.ReadAudit(Owner));
        Broker.Dispose();
    }

    public void Raw(string sql)
    {
        using var raw = new SqliteConnection("Data Source=" + Database + ";Pooling=False");
        raw.Open();
        using var command = raw.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    // What the broker may ask GitHub for, written out here independently of the broker.
    static readonly Regex[] Allowed =
    [
        new(@"^GET /app/installations/\d+$"), new(@"^POST /app/installations/\d+/access_tokens$"), new(@"^GET /users/poe-[a-z]+%5Bbot%5D$"),
        new(@"^GET /repos/acme/widgets/git/ref/heads/[a-z]+/[A-Za-z0-9._/-]+$"), new(@"^GET /repos/acme/widgets/pulls/\d+$"), new(@"^GET /repos/acme/widgets/pulls/\d+/reviews\?per_page=50&page=\d+$"),
        new(@"^GET /repos/acme/widgets/pulls\?state=all&head=acme:feature%2F[a-z0-9]+(?:&base=main)?&per_page=50(?:&page=\d+)?$"),
        new(@"^GET /repos/acme/widgets/issues/\d+/comments\?per_page=50&since=[0-9TZ:-]+&page=\d+$"),
        new(@"^GET /repos/acme/widgets/commits/[0-9a-f]{40}/(?:status|check-runs)\?per_page=100$"),
        new(@"^POST /repos/acme/widgets/issues/\d+/comments$"), new(@"^POST /repos/acme/widgets/pulls$"), new(@"^POST /repos/acme/widgets/pulls/\d+/reviews$")
    ];

    // Holds for every test, whatever it was about: only listed requests, every token asked for one repository and never a
    // forbidden permission, nothing protected touched, and no secret in anything the broker wrote to disk.
    public void Dispose()
    {
        try
        {
            foreach (var seen in GitHub.Requests)
            {
                Check.That(Allowed.Any(a => a.IsMatch(seen.Method + " " + seen.Path)), $"the broker made a request outside its list: {seen.Method} {seen.Path}");
                if (!seen.Path.EndsWith("/access_tokens", StringComparison.Ordinal)) continue;
                var body = JsonNode.Parse(seen.Body)!.AsObject();
                Check.That(body["repository_ids"]!.AsArray().Select(i => i!.GetValue<long>()).SequenceEqual([RepoId]) && body.Count == 2, "a token was asked for more than the one repository");
                Check.That(body["permissions"]!.AsObject().All(p => (p.Key, p.Value!.GetValue<string>())
                    is ("metadata" or "contents" or "checks" or "statuses" or "issues" or "pull_requests", "read") or ("issues" or "pull_requests", "write")),
                    "a token was asked for a forbidden permission");
            }
            Check.That(!GitHub.Writes.Any(w => w.StartsWith("PROTECTED", StringComparison.Ordinal)), "something protected was changed");
            Close();
            string stored = string.Concat(Directory.GetFiles(Folder).Select(f => Encoding.Latin1.GetString(File.ReadAllBytes(f)))) + audited;
            foreach (string secret in GitHub.Secrets.Where(s => s.Length >= 20)) Check.That(!stored.Contains(secret, StringComparison.Ordinal), "a credential reached the store");
            Check.That(!stored.Contains("PRIVATE KEY", StringComparison.Ordinal), "a private key reached the store");
        }
        finally
        {
            Broker.Dispose();
            Directory.Delete(Folder, recursive: true);
        }
    }
}
