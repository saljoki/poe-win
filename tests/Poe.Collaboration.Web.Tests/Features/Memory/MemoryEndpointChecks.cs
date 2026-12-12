using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Poe.Collaboration.Web;
using Poe.Collaboration.Web.Features.Memory;
using Poe.Contracts;

namespace Poe.Collaboration.Web.Tests.Features.Memory;

#if MEMORY_WEB_TESTS_RUNNER
public static class MemoryWebTestEntry
{
    public static async Task<int> Main()
    {
        return await MemoryEndpointChecks.RunAllAsync();
    }
}
#endif

public static class MemoryEndpointChecks
{
    public static async Task<int> RunAllAsync()
    {
        var tests = new (string Name, Func<Task> Run)[]
        {
            ("DefaultOffFeatureFailsClosedWithSecurityHeaders", DefaultOffFeatureFailsClosedWithSecurityHeadersAsync),
            ("AuthOriginCsrfDeleteConfirmAndBodyLimits", AuthOriginCsrfDeleteConfirmAndBodyLimitsAsync),
            ("ScopeIsolationRejectsPersonalCreateInProjectAndExternalAccounts", ScopeIsolationRejectsPersonalCreateInProjectAndExternalAccountsAsync),
            ("FullWorkflowCrudConflictDisclosureRevokeExportDeleteAndXssSafety", FullWorkflowCrudConflictDisclosureRevokeExportDeleteAndXssSafetyAsync),
        };

        int passed = 0;
        foreach (var (name, run) in tests)
        {
            try
            {
                await run();
                Console.WriteLine($"PASS {name}");
                passed++;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"FAIL {name}: {ex}");
                return 1;
            }
        }
        Console.WriteLine($"ALL {passed}/{tests.Length} Poe.Collaboration.Web.Memory.Tests PASSED");
        return 0;
    }

    static void Assert(bool cond, string msg)
    {
        if (!cond) throw new Exception("Assertion failed: " + msg);
    }

    static void AssertSecurityHeaders(HttpResponseMessage resp)
    {
        Assert(resp.Headers.CacheControl?.NoStore == true, "Cache-Control: no-store required");
        Assert(resp.Headers.TryGetValues("X-Frame-Options", out var xfo) && xfo.Contains("DENY"), "X-Frame-Options: DENY required");
        Assert(resp.Headers.TryGetValues("X-Content-Type-Options", out var xcto) && xcto.Contains("nosniff"), "nosniff required");
        Assert(resp.Headers.TryGetValues("Referrer-Policy", out var rp) && rp.Contains("no-referrer"), "no-referrer required");
        Assert(resp.Headers.TryGetValues("Content-Security-Policy", out var csp) &&
               csp.Any(v => v.Contains("default-src 'none'", StringComparison.Ordinal) && v.Contains("frame-ancestors 'none'", StringComparison.Ordinal)),
            "Strict CSP required");
    }

    static async Task<(WebApplication App, Uri Origin, HttpClient Client)> StartHostAsync(
        IMemoryManagementService service,
        Func<HttpContext, ValueTask<Caller?>> auth,
        MemoryFeatureOptions? options = null,
        Action<HttpContext>? mutateContext = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();

        // Bind first to discover ephemeral loopback port, then map with exact origin.
        Uri? boundOrigin = null;
        await app.StartAsync();
        try
        {
            var addr = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
            boundOrigin = new Uri(addr.EndsWith('/') ? addr : addr + "/");
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }

        // Start second app directly on the chosen free loopback port with routes mapped before start.
        var builder2 = WebApplication.CreateSlimBuilder();
        builder2.Logging.ClearProviders();
        builder2.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, boundOrigin.Port));
        var app2 = builder2.Build();
        if (mutateContext is not null)
        {
            app2.Use(async (ctx, next) =>
            {
                mutateContext(ctx);
                await next();
            });
        }
        app2.MapMemoryFeature(boundOrigin, service, auth, options);
        await app2.StartAsync();

        var client = new HttpClient { BaseAddress = boundOrigin };
        return (app2, boundOrigin, client);
    }

    static HttpRequestMessage JsonReq(HttpMethod method, string path, Uri origin, object? envelopeBody = null, bool withCsrf = true)
    {
        var req = new HttpRequestMessage(method, path);
        if (withCsrf)
        {
            req.Headers.Add("Origin", origin.GetLeftPart(UriPartial.Authority));
            req.Headers.Add("X-Poe-Operator", "1");
        }
        if (envelopeBody is not null)
        {
            req.Content = new StringContent(JsonSerializer.Serialize(envelopeBody), Encoding.UTF8, "application/json");
        }
        return req;
    }

    static async Task DefaultOffFeatureFailsClosedWithSecurityHeadersAsync()
    {
        var op = new Caller(Guid.NewGuid());
        var svc = new InMemoryManagementFixture(op);
        var (app, origin, client) = await StartHostAsync(svc, _ => ValueTask.FromResult<Caller?>(op), options: null);
        try
        {
            var resp = await client.GetAsync(MemoryEndpoints.MemoryApiPrefix + "/state");
            Assert(resp.StatusCode == HttpStatusCode.Forbidden, $"Expected 403 when disabled, got {resp.StatusCode}");
            AssertSecurityHeaders(resp);
            string body = await resp.Content.ReadAsStringAsync();
            Assert(body.Contains("memory.feature_disabled", StringComparison.Ordinal), "Expected memory.feature_disabled detail");
            Assert(svc.CallCount == 0, "Disabled feature must never invoke backing service");

            var post = JsonReq(HttpMethod.Post, MemoryEndpoints.MemoryApiPrefix + "/consent", origin,
                new { schemaVersion = 1, data = new { idempotencyKey = Guid.NewGuid().ToString("D"), granted = true } });
            var postResp = await client.SendAsync(post);
            Assert(postResp.StatusCode == HttpStatusCode.Forbidden, "Disabled feature must refuse mutations");
            Assert(svc.CallCount == 0, "Disabled feature must never mutate backing service");
        }
        finally
        {
            client.Dispose();
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    static async Task AuthOriginCsrfDeleteConfirmAndBodyLimitsAsync()
    {
        var op = new Caller(Guid.NewGuid());
        Caller? currentCaller = null;
        Action<HttpContext>? contextOverride = null;
        var svc = new InMemoryManagementFixture(op);
        var (app, origin, client) = await StartHostAsync(
            svc,
            _ => ValueTask.FromResult(currentCaller),
            new MemoryFeatureOptions(Enabled: true),
            mutateContext: ctx => contextOverride?.Invoke(ctx));
        try
        {
            // Unauthenticated -> 401
            var unauth = await client.GetAsync(MemoryEndpoints.MemoryApiPrefix + "/state");
            Assert(unauth.StatusCode == HttpStatusCode.Unauthorized, "Unauthenticated caller must be 401");
            AssertSecurityHeaders(unauth);

            // System caller -> 401
            currentCaller = new Caller(Message.SystemSenderId);
            var sysResp = await client.GetAsync(MemoryEndpoints.MemoryApiPrefix + "/state");
            Assert(sysResp.StatusCode == HttpStatusCode.Unauthorized, "System caller must be 401");

            // Guid.Empty caller -> 401 (kills Guid.Empty caller mutant)
            currentCaller = new Caller(Guid.Empty);
            var emptyResp = await client.GetAsync(MemoryEndpoints.MemoryApiPrefix + "/state");
            Assert(emptyResp.StatusCode == HttpStatusCode.Unauthorized, "Guid.Empty caller must be 401");

            // Authenticated operator
            currentCaller = op;

            // Non-loopback peer -> 403 (kills loopback peer check mutant)
            contextOverride = ctx => ctx.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.5");
            var nonLoopbackResp = await client.GetAsync(MemoryEndpoints.MemoryApiPrefix + "/state");
            contextOverride = null;
            Assert(nonLoopbackResp.StatusCode == HttpStatusCode.Forbidden, "Non-loopback RemoteIpAddress must be 403");

            // Wrong scheme -> 403 (kills scheme check mutant)
            contextOverride = ctx => ctx.Request.Scheme = "https";
            var badSchemeResp = await client.GetAsync(MemoryEndpoints.MemoryApiPrefix + "/state");
            contextOverride = null;
            Assert(badSchemeResp.StatusCode == HttpStatusCode.Forbidden, "Mismatched request scheme must be 403");

            // Wrong Host -> 403
            var badHost = new HttpRequestMessage(HttpMethod.Get, MemoryEndpoints.MemoryApiPrefix + "/state");
            badHost.Headers.Host = "evil.example:80";
            var badHostResp = await client.SendAsync(badHost);
            Assert(badHostResp.StatusCode == HttpStatusCode.Forbidden, "Mismatched Host must be 403");

            // Missing Origin / CSRF on POST, PUT, and DELETE -> 403
            var noCsrfPost = JsonReq(HttpMethod.Post, MemoryEndpoints.MemoryApiPrefix + "/consent", origin,
                new { schemaVersion = 1, data = new { idempotencyKey = Guid.NewGuid().ToString("D"), granted = true } }, withCsrf: false);
            Assert((await client.SendAsync(noCsrfPost)).StatusCode == HttpStatusCode.Forbidden, "POST without Origin/CSRF must be 403");

            var noCsrfPut = JsonReq(HttpMethod.Put, $"{MemoryEndpoints.MemoryApiPrefix}/notes/{Guid.NewGuid():D}", origin,
                new { schemaVersion = 1, data = new { expectedVersion = 1, title = "T", body = "B", classification = "private", validUntil = "2026-07-01", retainUntil = "2026-08-01", disclosureMode = "localOnly" } }, withCsrf: false);
            Assert((await client.SendAsync(noCsrfPut)).StatusCode == HttpStatusCode.Forbidden, "PUT without Origin/CSRF must be 403");

            var noCsrfDel = JsonReq(HttpMethod.Delete, $"{MemoryEndpoints.MemoryApiPrefix}/notes/{Guid.NewGuid():D}?expectedVersion=1", origin, withCsrf: false);
            noCsrfDel.Headers.Add("X-Poe-Confirm-Delete", "1");
            Assert((await client.SendAsync(noCsrfDel)).StatusCode == HttpStatusCode.Forbidden, "DELETE without Origin/CSRF must be 403");

            // Wrong X-Poe-Operator value (present but != "1") -> 403 (kills X-Poe-Operator value mutant)
            var badOperatorHeader = JsonReq(HttpMethod.Post, MemoryEndpoints.MemoryApiPrefix + "/consent", origin,
                new { schemaVersion = 1, data = new { idempotencyKey = Guid.NewGuid().ToString("D"), granted = true } }, withCsrf: false);
            badOperatorHeader.Headers.Add("Origin", origin.GetLeftPart(UriPartial.Authority));
            badOperatorHeader.Headers.Add("X-Poe-Operator", "0");
            Assert((await client.SendAsync(badOperatorHeader)).StatusCode == HttpStatusCode.Forbidden, "POST with X-Poe-Operator != 1 must be 403");

            // Cross-origin Origin header -> 403
            var badOrigin = JsonReq(HttpMethod.Post, MemoryEndpoints.MemoryApiPrefix + "/consent", origin,
                new { schemaVersion = 1, data = new { idempotencyKey = Guid.NewGuid().ToString("D"), granted = true } }, withCsrf: false);
            badOrigin.Headers.Add("Origin", "https://attacker.example");
            badOrigin.Headers.Add("X-Poe-Operator", "1");
            Assert((await client.SendAsync(badOrigin)).StatusCode == HttpStatusCode.Forbidden, "Cross-origin POST must be 403");

            // DELETE without X-Poe-Confirm-Delete: 1 -> 403
            var unconfirmedDel = JsonReq(HttpMethod.Delete, $"{MemoryEndpoints.MemoryApiPrefix}/notes/{Guid.NewGuid():D}?expectedVersion=1", origin);
            Assert((await client.SendAsync(unconfirmedDel)).StatusCode == HttpStatusCode.Forbidden, "DELETE without X-Poe-Confirm-Delete must be 403");

            // DELETE with wrong X-Poe-Confirm-Delete value (present but != "1") -> 403 (kills X-Poe-Confirm-Delete value mutant)
            var badConfirmDel = JsonReq(HttpMethod.Delete, $"{MemoryEndpoints.MemoryApiPrefix}/notes/{Guid.NewGuid():D}?expectedVersion=1", origin);
            badConfirmDel.Headers.Add("X-Poe-Confirm-Delete", "0");
            Assert((await client.SendAsync(badConfirmDel)).StatusCode == HttpStatusCode.Forbidden, "DELETE with X-Poe-Confirm-Delete != 1 must be 403");

            // Non-JSON content-type -> 400
            var plainText = new HttpRequestMessage(HttpMethod.Post, MemoryEndpoints.MemoryApiPrefix + "/consent");
            plainText.Headers.Add("Origin", origin.GetLeftPart(UriPartial.Authority));
            plainText.Headers.Add("X-Poe-Operator", "1");
            plainText.Content = new StringContent("{}", Encoding.UTF8, "text/plain");
            Assert((await client.SendAsync(plainText)).StatusCode == HttpStatusCode.BadRequest, "Non-JSON Content-Type must be 400");

            // Oversized (>64 KiB) body with Content-Length -> 413
            var huge = JsonReq(HttpMethod.Post, MemoryEndpoints.MemoryApiPrefix + "/consent", origin,
                new { schemaVersion = 1, data = new { idempotencyKey = Guid.NewGuid().ToString("D"), granted = true, pad = new string('A', 70000) } });
            Assert((await client.SendAsync(huge)).StatusCode == HttpStatusCode.RequestEntityTooLarge, "Oversized body must be 413");

            // Oversized (>64 KiB) chunked streaming body (no Content-Length) -> 413
            var chunked = new HttpRequestMessage(HttpMethod.Post, MemoryEndpoints.MemoryApiPrefix + "/consent");
            chunked.Headers.Add("Origin", origin.GetLeftPart(UriPartial.Authority));
            chunked.Headers.Add("X-Poe-Operator", "1");
            chunked.Headers.TransferEncodingChunked = true;
            chunked.Content = new PushStreamContent(async stream =>
            {
                byte[] block = Encoding.UTF8.GetBytes(new string('x', 8192));
                for (int i = 0; i < 10; i++) await stream.WriteAsync(block);
            });
            chunked.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            Assert((await client.SendAsync(chunked)).StatusCode == HttpStatusCode.RequestEntityTooLarge, "Chunked >64 KiB body must be 413");

            // Duplicate query parameters rejected -> 400
            Assert((await client.GetAsync(MemoryEndpoints.MemoryApiPrefix + "/notes?scope=personal&scope=project")).StatusCode == HttpStatusCode.BadRequest,
                "Duplicate scope query param must be 400");

            // Duplicate JSON properties rejected -> 400
            var dupJson = new HttpRequestMessage(HttpMethod.Post, MemoryEndpoints.MemoryApiPrefix + "/consent");
            dupJson.Headers.Add("Origin", origin.GetLeftPart(UriPartial.Authority));
            dupJson.Headers.Add("X-Poe-Operator", "1");
            dupJson.Content = new StringContent("{\"schemaVersion\":1,\"data\":{\"idempotencyKey\":\"11111111-1111-1111-1111-111111111111\",\"granted\":true,\"granted\":false}}", Encoding.UTF8, "application/json");
            Assert((await client.SendAsync(dupJson)).StatusCode == HttpStatusCode.BadRequest, "Duplicate JSON keys must be 400");

            // Unknown JSON properties rejected -> 400
            var unknownProp = JsonReq(HttpMethod.Post, MemoryEndpoints.MemoryApiPrefix + "/consent", origin,
                new { schemaVersion = 1, data = new { idempotencyKey = Guid.NewGuid().ToString("D"), granted = true, rogue = 1 } });
            Assert((await client.SendAsync(unknownProp)).StatusCode == HttpStatusCode.BadRequest, "Unknown JSON property must be 400");

            // Unsupported schemaVersion -> UnsupportedVersion status
            var badVer = JsonReq(HttpMethod.Post, MemoryEndpoints.MemoryApiPrefix + "/consent", origin,
                new { schemaVersion = 99, data = new { idempotencyKey = Guid.NewGuid().ToString("D"), granted = true } });
            var badVerResp = await client.SendAsync(badVer);
            Assert((int)badVerResp.StatusCode == RoomApi.HttpStatus(ErrorCode.UnsupportedVersion), "Unsupported schemaVersion must fail");
        }
        finally
        {
            client.Dispose();
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    static async Task ScopeIsolationRejectsPersonalCreateInProjectAndExternalAccountsAsync()
    {
        var op = new Caller(Guid.NewGuid());
        var svc = new InMemoryManagementFixture(op);
        var (app, origin, client) = await StartHostAsync(
            svc,
            _ => ValueTask.FromResult<Caller?>(op),
            new MemoryFeatureOptions(Enabled: true));
        try
        {
            // Grant consent first so endpoint-level guards (not fixture consent refusal!) are exercised and verified via CallCount.
            var grantResp = await client.SendAsync(JsonReq(HttpMethod.Post, MemoryEndpoints.MemoryApiPrefix + "/consent", origin,
                new { schemaVersion = 1, data = new { idempotencyKey = Guid.NewGuid().ToString("D"), granted = true } }));
            Assert(grantResp.StatusCode == HttpStatusCode.OK, "Consent grant must succeed before isolation checks");
            int baselineCalls = svc.CallCount;

            // Invalid scope query -> 400
            Assert((await client.GetAsync(MemoryEndpoints.MemoryApiPrefix + "/notes?scope=all")).StatusCode == HttpStatusCode.BadRequest,
                "Merged/unknown scope query must be 400");

            // Attempt creating personal note into project scope -> 403 at endpoint (kills scope != personal mutant)
            var projCreate = JsonReq(HttpMethod.Post, MemoryEndpoints.MemoryApiPrefix + "/notes", origin, new
            {
                schemaVersion = 1,
                data = new
                {
                    idempotencyKey = Guid.NewGuid().ToString("D"),
                    noteId = Guid.NewGuid().ToString("D"),
                    scope = "project",
                    kind = "note",
                    title = "Bleed",
                    body = "Should fail",
                    classification = "private",
                    validUntil = "2026-07-01",
                    retainUntil = "2026-09-01",
                    disclosureMode = "localOnly",
                    provenanceKind = "operatorDirect",
                    explicitOperatorApproval = true
                }
            });
            Assert((await client.SendAsync(projCreate)).StatusCode == HttpStatusCode.Forbidden, "Creating note in project scope must be 403");
            Assert(svc.CallCount == baselineCalls, "Project-scope create must be refused before reaching backing service");

            // Attempt external-account ingestion -> 403 at endpoint (kills externalAccountSource mutant)
            var extIngest = JsonReq(HttpMethod.Post, MemoryEndpoints.MemoryApiPrefix + "/notes", origin, new
            {
                schemaVersion = 1,
                data = new
                {
                    idempotencyKey = Guid.NewGuid().ToString("D"),
                    noteId = Guid.NewGuid().ToString("D"),
                    scope = "personal",
                    kind = "note",
                    title = "Auto",
                    body = "Imported from gmail",
                    classification = "private",
                    validUntil = "2026-07-01",
                    retainUntil = "2026-09-01",
                    disclosureMode = "localOnly",
                    provenanceKind = "operatorDirect",
                    explicitOperatorApproval = true,
                    externalAccountSource = "gmail"
                }
            });
            Assert((await client.SendAsync(extIngest)).StatusCode == HttpStatusCode.Forbidden, "Connected-account ingestion must be 403");
            Assert(svc.CallCount == baselineCalls, "External-account create must be refused before reaching backing service");

            // Attempt create with explicitOperatorApproval = false -> 400 at endpoint (kills explicitOperatorApproval mutant)
            var unapprovedCreate = JsonReq(HttpMethod.Post, MemoryEndpoints.MemoryApiPrefix + "/notes", origin, new
            {
                schemaVersion = 1,
                data = new
                {
                    idempotencyKey = Guid.NewGuid().ToString("D"),
                    noteId = Guid.NewGuid().ToString("D"),
                    scope = "personal",
                    kind = "note",
                    title = "Unapproved",
                    body = "Must fail",
                    classification = "private",
                    validUntil = "2026-07-01",
                    retainUntil = "2026-09-01",
                    disclosureMode = "localOnly",
                    provenanceKind = "operatorDirect",
                    explicitOperatorApproval = false
                }
            });
            Assert((await client.SendAsync(unapprovedCreate)).StatusCode == HttpStatusCode.BadRequest, "explicitOperatorApproval=false must be 400");
            Assert(svc.CallCount == baselineCalls, "Unapproved create must be refused before reaching backing service");

            // Attempt create with unknown JSON property -> 400 at endpoint (kills unknown-key on create mutant)
            var unknownKeyCreate = JsonReq(HttpMethod.Post, MemoryEndpoints.MemoryApiPrefix + "/notes", origin, new
            {
                schemaVersion = 1,
                data = new
                {
                    idempotencyKey = Guid.NewGuid().ToString("D"),
                    noteId = Guid.NewGuid().ToString("D"),
                    scope = "personal",
                    kind = "note",
                    title = "Unknown",
                    body = "Must fail",
                    classification = "private",
                    validUntil = "2026-07-01",
                    retainUntil = "2026-09-01",
                    disclosureMode = "localOnly",
                    provenanceKind = "operatorDirect",
                    explicitOperatorApproval = true,
                    rogueField = "nope"
                }
            });
            Assert((await client.SendAsync(unknownKeyCreate)).StatusCode == HttpStatusCode.BadRequest, "Unknown JSON key on create must be 400");
            Assert(svc.CallCount == baselineCalls, "Unknown-key create must be refused before reaching backing service");

            // Attempt project export via personal export endpoint -> 403
            var projExport = JsonReq(HttpMethod.Post, MemoryEndpoints.MemoryApiPrefix + "/export", origin,
                new { schemaVersion = 1, data = new { scope = "project" } });
            Assert((await client.SendAsync(projExport)).StatusCode == HttpStatusCode.Forbidden, "Project export via personal export route must be 403");
            Assert(svc.CallCount == baselineCalls, "Project export must be refused before reaching backing service");
        }
        finally
        {
            client.Dispose();
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    static async Task FullWorkflowCrudConflictDisclosureRevokeExportDeleteAndXssSafetyAsync()
    {
        var op = new Caller(Guid.NewGuid());
        var svc = new InMemoryManagementFixture(op);
        var (app, origin, client) = await StartHostAsync(
            svc,
            _ => ValueTask.FromResult<Caller?>(op),
            new MemoryFeatureOptions(Enabled: true));
        try
        {
            // 1. Grant consent
            var grantResp = await client.SendAsync(JsonReq(HttpMethod.Post, MemoryEndpoints.MemoryApiPrefix + "/consent", origin,
                new { schemaVersion = 1, data = new { idempotencyKey = Guid.NewGuid().ToString("D"), granted = true } }));
            Assert(grantResp.StatusCode == HttpStatusCode.OK, "Consent grant should succeed");
            AssertSecurityHeaders(grantResp);

            // 2. Create two conflicting notes on same topic with XSS payloads
            var n1Id = Guid.NewGuid();
            var n2Id = Guid.NewGuid();
            const string xss = "<img src=x onerror=\"window.__xss=1\">";

            var c1 = await client.SendAsync(JsonReq(HttpMethod.Post, MemoryEndpoints.MemoryApiPrefix + "/notes", origin, new
            {
                schemaVersion = 1,
                data = new
                {
                    idempotencyKey = Guid.NewGuid().ToString("D"),
                    noteId = n1Id.ToString("D"),
                    scope = "personal",
                    kind = "preference",
                    title = "Pref A " + xss,
                    body = "Body A " + xss,
                    topicKey = "pref.editor",
                    classification = "private",
                    validUntil = "2026-07-01",
                    retainUntil = "2026-09-01",
                    disclosureMode = "localOnly",
                    provenanceKind = "operatorDirect",
                    explicitOperatorApproval = true
                }
            }));
            Assert(c1.StatusCode == HttpStatusCode.Created, "Note 1 create should be 201");
            Assert(c1.Content.Headers.ContentType?.MediaType == "application/json", "Response must be application/json");

            var c2 = await client.SendAsync(JsonReq(HttpMethod.Post, MemoryEndpoints.MemoryApiPrefix + "/notes", origin, new
            {
                schemaVersion = 1,
                data = new
                {
                    idempotencyKey = Guid.NewGuid().ToString("D"),
                    noteId = n2Id.ToString("D"),
                    scope = "personal",
                    kind = "preference",
                    title = "Pref B",
                    body = "Body B",
                    topicKey = "pref.editor",
                    classification = "private",
                    validUntil = "2026-07-01",
                    retainUntil = "2026-09-01",
                    disclosureMode = "approvedProvidersOnly",
                    provenanceKind = "operatorDirect",
                    explicitOperatorApproval = true
                }
            }));
            Assert(c2.StatusCode == HttpStatusCode.Created, "Note 2 create should be 201");

            // 3. Conflicts filter returns both notes; project scope returns zero personal notes
            var conflictsJson = await (await client.GetAsync(MemoryEndpoints.MemoryApiPrefix + "/notes?scope=personal&conflictsOnly=true")).Content.ReadAsStringAsync();
            Assert(conflictsJson.Contains(n1Id.ToString("D"), StringComparison.Ordinal) && conflictsJson.Contains(n2Id.ToString("D"), StringComparison.Ordinal),
                "Conflicting notes query must return both notes");
            var projJson = await (await client.GetAsync(MemoryEndpoints.MemoryApiPrefix + "/notes?scope=project")).Content.ReadAsStringAsync();
            Assert(!projJson.Contains(n1Id.ToString("D"), StringComparison.Ordinal) && !projJson.Contains(n2Id.ToString("D"), StringComparison.Ordinal),
                "Project scope query must never include personal notes");

            // 4. Resolve conflict
            var resResp = await client.SendAsync(JsonReq(HttpMethod.Post, $"{MemoryEndpoints.MemoryApiPrefix}/notes/{n2Id:D}/resolve-conflict", origin, new
            {
                schemaVersion = 1,
                data = new
                {
                    idempotencyKey = Guid.NewGuid().ToString("D"),
                    winningExpectedVersion = 1,
                    supersededNotes = new[] { new { noteId = n1Id.ToString("D"), expectedVersion = 1 } },
                    reason = "Keep B",
                    updatedWinningBody = "Body B resolved"
                }
            }));
            Assert(resResp.StatusCode == HttpStatusCode.OK, "Resolve conflict should be 200");

            // 4b. Edit resolved note via PUT (version 2 -> 3)
            var editResp = await client.SendAsync(JsonReq(HttpMethod.Put, $"{MemoryEndpoints.MemoryApiPrefix}/notes/{n2Id:D}", origin, new
            {
                schemaVersion = 1,
                data = new
                {
                    expectedVersion = 2,
                    title = "Pref B edited",
                    body = "Body B edited",
                    topicKey = "pref.editor",
                    classification = "private",
                    validUntil = "2026-07-01",
                    retainUntil = "2026-09-01",
                    disclosureMode = "localOnly",
                    allowedProviderIds = Array.Empty<string>()
                }
            }));
            Assert(editResp.StatusCode == HttpStatusCode.OK, "PUT edit should be 200");

            // 5. Provider disclosure allow + GET disclosures + revoke + revoke-all
            var provId = Guid.NewGuid();
            var prov2Id = Guid.NewGuid();
            var discResp = await client.SendAsync(JsonReq(HttpMethod.Post, MemoryEndpoints.MemoryApiPrefix + "/disclosures", origin, new
            {
                schemaVersion = 1,
                data = new
                {
                    idempotencyKey = Guid.NewGuid().ToString("D"),
                    providerId = provId.ToString("D"),
                    allowed = true,
                    maxClassification = "private",
                    allowedKinds = new[] { "note", "preference" },
                    expiresUtcDay = "2026-07-01"
                }
            }));
            Assert(discResp.StatusCode == HttpStatusCode.OK, "Set disclosure should be 200");
            await client.SendAsync(JsonReq(HttpMethod.Post, MemoryEndpoints.MemoryApiPrefix + "/disclosures", origin, new
            {
                schemaVersion = 1,
                data = new
                {
                    idempotencyKey = Guid.NewGuid().ToString("D"),
                    providerId = prov2Id.ToString("D"),
                    allowed = true,
                    maxClassification = "private",
                    allowedKinds = new[] { "note" },
                    expiresUtcDay = "2026-07-01"
                }
            }));

            var listDiscResp = await client.GetAsync(MemoryEndpoints.MemoryApiPrefix + "/disclosures");
            Assert(listDiscResp.StatusCode == HttpStatusCode.OK, "GET /disclosures should be 200");
            string listDiscJson = await listDiscResp.Content.ReadAsStringAsync();
            Assert(listDiscJson.Contains(provId.ToString("D"), StringComparison.Ordinal) && listDiscJson.Contains(prov2Id.ToString("D"), StringComparison.Ordinal),
                "GET /disclosures must list both configured providers");

            var revResp = await client.SendAsync(JsonReq(HttpMethod.Post, $"{MemoryEndpoints.MemoryApiPrefix}/disclosures/{provId:D}/revoke", origin,
                new { schemaVersion = 1, data = new { idempotencyKey = Guid.NewGuid().ToString("D") } }));
            Assert(revResp.StatusCode == HttpStatusCode.OK, "Revoke disclosure should be 200");

            var revAllResp = await client.SendAsync(JsonReq(HttpMethod.Post, MemoryEndpoints.MemoryApiPrefix + "/disclosures/revoke-all", origin,
                new { schemaVersion = 1, data = new { idempotencyKey = Guid.NewGuid().ToString("D") } }));
            Assert(revAllResp.StatusCode == HttpStatusCode.OK, "Revoke-all disclosures should be 200");
            string revAllJson = await revAllResp.Content.ReadAsStringAsync();
            Assert(revAllJson.Contains("\"revokedCount\":1", StringComparison.Ordinal), "Revoke-all must report 1 remaining active provider revoked");

            // 6. Export personal memory
            var expResp = await client.SendAsync(JsonReq(HttpMethod.Post, MemoryEndpoints.MemoryApiPrefix + "/export", origin,
                new { schemaVersion = 1, data = new { scope = "personal" } }));
            Assert(expResp.StatusCode == HttpStatusCode.OK, "Export should be 200");
            string expJson = await expResp.Content.ReadAsStringAsync();
            Assert(expJson.Contains(n2Id.ToString("D"), StringComparison.Ordinal), "Export must include active personal note");

            // 7. Confirmed delete with expectedVersion=3
            var delReq = JsonReq(HttpMethod.Delete, $"{MemoryEndpoints.MemoryApiPrefix}/notes/{n2Id:D}?expectedVersion=3", origin);
            delReq.Headers.Add("X-Poe-Confirm-Delete", "1");
            var delResp = await client.SendAsync(delReq);
            Assert(delResp.StatusCode == HttpStatusCode.OK, "Confirmed delete should be 200");
            Assert((await client.GetAsync($"{MemoryEndpoints.MemoryApiPrefix}/notes/{n2Id:D}?scope=personal")).StatusCode == HttpStatusCode.NotFound,
                "Deleted note must return 404 on inspect");
        }
        finally
        {
            client.Dispose();
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    sealed class PushStreamContent(Func<Stream, Task> writer) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => writer(stream);
        protected override bool TryComputeLength(out long length) { length = -1; return false; }
    }

    sealed class InMemoryManagementFixture : IMemoryManagementService
    {
        readonly Caller owner;
        readonly Dictionary<Guid, MemoryNoteDto> notes = [];
        readonly Dictionary<Guid, MemoryDisclosureDto> disclosures = [];
        MemoryConsentDto consent;
        public int CallCount { get; private set; }

        public InMemoryManagementFixture(Caller owner)
        {
            this.owner = owner;
            consent = new MemoryConsentDto(owner.ActorId, false, 0, DateTimeOffset.UtcNow);
        }

        public Task<MemoryStateDto> GetStateAsync(Caller caller, CancellationToken ct)
        {
            CallCount++;
            var list = RecomputeConflicts();
            return Task.FromResult(new MemoryStateDto(
                true, consent, ["personal", "project"],
                list.Count(n => n.ConflictState == "conflicting"),
                [.. disclosures.Values]));
        }

        public Task<MemoryConsentDto> SetConsentAsync(Caller caller, MemoryConsentUpdateRequest req, CancellationToken ct)
        {
            CallCount++;
            consent = consent with { Granted = req.Granted, Revision = consent.Revision + 1, UpdatedUtc = DateTimeOffset.UtcNow };
            return Task.FromResult(consent);
        }

        public Task<ImmutableArray<MemoryNoteDto>> SearchNotesAsync(Caller caller, string scope, string? query, bool conflictsOnly, CancellationToken ct)
        {
            CallCount++;
            if (scope == "project") return Task.FromResult(ImmutableArray<MemoryNoteDto>.Empty);
            IEnumerable<MemoryNoteDto> seq = RecomputeConflicts().Where(n => n.SupersededByNoteId is null);
            if (!string.IsNullOrWhiteSpace(query))
                seq = seq.Where(n => n.Title.Contains(query, StringComparison.OrdinalIgnoreCase) || n.Body.Contains(query, StringComparison.OrdinalIgnoreCase));
            if (conflictsOnly)
                seq = seq.Where(n => n.ConflictState == "conflicting");
            return Task.FromResult(seq.ToImmutableArray());
        }

        public Task<MemoryNoteDto?> InspectNoteAsync(Caller caller, string scope, Guid noteId, CancellationToken ct)
        {
            CallCount++;
            if (scope == "project") return Task.FromResult<MemoryNoteDto?>(null);
            return Task.FromResult(RecomputeConflicts().FirstOrDefault(n => n.NoteId == noteId));
        }

        public Task<MemoryNoteDto> CreateNoteAsync(Caller caller, MemoryCreateNoteRequest req, CancellationToken ct)
        {
            CallCount++;
            if (!consent.Granted) throw new ContractException(ErrorCode.Denied);
            var now = DateTimeOffset.UtcNow;
            var dto = new MemoryNoteDto(
                req.NoteId, "personal", 1, req.Kind, req.Title, req.Body, req.TopicKey,
                req.Classification, req.ValidUntil, req.RetainUntil, req.DisclosureMode,
                req.AllowedProviderIds,
                new MemoryProvenanceDto(req.ProvenanceKind, caller.ActorId, now, req.ExplicitOperatorApproval, req.SourceRoomId, req.SourceMessageId),
                "none", [], null, null, false, now, now);
            notes[dto.NoteId] = dto;
            return Task.FromResult(RecomputeConflicts().First(n => n.NoteId == dto.NoteId));
        }

        public Task<MemoryNoteDto> UpdateNoteAsync(Caller caller, Guid noteId, MemoryUpdateNoteRequest req, CancellationToken ct)
        {
            CallCount++;
            if (!notes.TryGetValue(noteId, out var existing) || existing.Version != req.ExpectedVersion)
                throw new ContractException(ErrorCode.Conflict);
            var updated = existing with
            {
                Version = existing.Version + 1,
                Title = req.Title,
                Body = req.Body,
                TopicKey = req.TopicKey,
                Classification = req.Classification,
                ValidUntil = req.ValidUntil,
                RetainUntil = req.RetainUntil,
                DisclosureMode = req.DisclosureMode,
                AllowedProviderIds = req.AllowedProviderIds,
                UpdatedUtc = DateTimeOffset.UtcNow
            };
            notes[noteId] = updated;
            return Task.FromResult(RecomputeConflicts().First(n => n.NoteId == noteId));
        }

        public Task<MemoryDeleteResultDto> DeleteNoteAsync(Caller caller, Guid noteId, long expectedVersion, CancellationToken ct)
        {
            CallCount++;
            if (!notes.TryGetValue(noteId, out var existing) || existing.Version != expectedVersion)
                throw new ContractException(ErrorCode.Conflict);
            notes.Remove(noteId);
            return Task.FromResult(new MemoryDeleteResultDto(noteId, true));
        }

        public Task<MemoryNoteDto> ResolveConflictAsync(Caller caller, Guid winningNoteId, MemoryResolveConflictRequest req, CancellationToken ct)
        {
            CallCount++;
            if (!notes.TryGetValue(winningNoteId, out var winner) || winner.Version != req.WinningExpectedVersion)
                throw new ContractException(ErrorCode.Conflict);
            foreach (var sup in req.SupersededNotes)
            {
                if (!notes.TryGetValue(sup.NoteId, out var loser) || loser.Version != sup.ExpectedVersion || loser.TopicKey != winner.TopicKey)
                    throw new ContractException(ErrorCode.Conflict);
                notes[sup.NoteId] = loser with { Version = loser.Version + 1, SupersededByNoteId = winningNoteId, ResolutionReason = req.Reason };
            }
            notes[winningNoteId] = winner with
            {
                Version = winner.Version + 1,
                Body = req.UpdatedWinningBody ?? winner.Body,
                ResolutionReason = req.Reason
            };
            return Task.FromResult(RecomputeConflicts().First(n => n.NoteId == winningNoteId));
        }

        public Task<ImmutableArray<MemoryDisclosureDto>> ListDisclosuresAsync(Caller caller, CancellationToken ct)
        {
            CallCount++;
            return Task.FromResult(disclosures.Values.ToImmutableArray());
        }

        public Task<MemoryDisclosureDto> SetDisclosureAsync(Caller caller, MemoryDisclosureUpdateRequest req, CancellationToken ct)
        {
            CallCount++;
            long rev = disclosures.TryGetValue(req.ProviderId, out var prev) ? prev.Revision + 1 : 1;
            var dto = new MemoryDisclosureDto(req.ProviderId, req.Allowed, req.MaxClassification, req.AllowedKinds, req.ExpiresUtcDay, rev, DateTimeOffset.UtcNow);
            disclosures[req.ProviderId] = dto;
            return Task.FromResult(dto);
        }

        public Task<MemoryDisclosureDto> RevokeDisclosureAsync(Caller caller, Guid providerId, MemoryRevokeRequest req, CancellationToken ct)
        {
            CallCount++;
            long rev = disclosures.TryGetValue(providerId, out var prev) ? prev.Revision + 1 : 1;
            var dto = new MemoryDisclosureDto(providerId, false, "nonSensitive", [], "2026-06-01", rev, DateTimeOffset.UtcNow);
            disclosures[providerId] = dto;
            return Task.FromResult(dto);
        }

        public Task<MemoryRevokeAllResultDto> RevokeAllDisclosuresAsync(Caller caller, MemoryRevokeRequest req, CancellationToken ct)
        {
            CallCount++;
            int count = 0;
            foreach (var key in disclosures.Keys.ToArray())
            {
                if (disclosures[key].Allowed)
                {
                    disclosures[key] = disclosures[key] with { Allowed = false, Revision = disclosures[key].Revision + 1 };
                    count++;
                }
            }
            return Task.FromResult(new MemoryRevokeAllResultDto(count));
        }

        public Task<MemoryExportDto> ExportAsync(Caller caller, MemoryExportRequest req, CancellationToken ct)
        {
            CallCount++;
            return Task.FromResult(new MemoryExportDto(1, "personal", owner.ActorId, consent, DateTimeOffset.UtcNow, RecomputeConflicts(), [.. disclosures.Values]));
        }

        ImmutableArray<MemoryNoteDto> RecomputeConflicts()
        {
            var groups = notes.Values
                .Where(n => n.SupersededByNoteId is null && !string.IsNullOrWhiteSpace(n.TopicKey))
                .GroupBy(n => n.TopicKey!, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Select(x => x.NoteId).ToList(), StringComparer.Ordinal);

            return notes.Values.Select(n =>
            {
                if (n.SupersededByNoteId is not null)
                    return n with { ConflictState = "superseded", ConflictingNoteIds = [] };
                if (n.TopicKey is not null && groups.TryGetValue(n.TopicKey, out var list) && list.Count > 1)
                    return n with { ConflictState = "conflicting", ConflictingNoteIds = [.. list.Where(id => id != n.NoteId)] };
                return n with { ConflictState = "none", ConflictingNoteIds = [] };
            }).ToImmutableArray();
        }
    }
}
