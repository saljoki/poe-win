using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AdditionalProviderFixtures;

int passes = 0;
void Check(bool good, string name)
{
    if (!good) throw new InvalidOperationException(name);
    passes++;
    Console.WriteLine("PASS " + name);
}

var digest = new string('a', 64);
var approved = new LocalEnrollment(true, true, true, true, digest, digest, LocalProtocol.Endpoint, LocalProtocol.Model);
var visible = new VisibleTurn("Approved room excerpt — test only", true);
const string secret = "FIXTURE-PRIVATE-DO-NOT-EXPORT";
const string terminal = """{"model":"fixture-local:checked","done":true,"done_reason":"stop","message":{"role":"assistant","content":"answer","thinking":"FIXTURE-PRIVATE-DO-NOT-EXPORT"}}""";
static HttpResponseMessage Response(HttpStatusCode status, string body) =>
    new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

using var happy = new FakeTransport(async (request, token) =>
{
    Check(request.Method == HttpMethod.Post && request.RequestUri?.OriginalString == LocalProtocol.Endpoint, "fixed chat endpoint only");
    Check(!request.Headers.Any() && request.Content!.Headers.ContentType?.MediaType == "application/json",
        "no auth, cookies or other ambient headers");
    var wire = await request.Content!.ReadAsStringAsync(token);
    using var document = JsonDocument.Parse(wire);
    var root = document.RootElement;
    Check(root.EnumerateObject().Select(x => x.Name).Order().SequenceEqual(new[] { "messages", "model", "options", "stream" }),
        "request field allowlist excludes tools, thinking and session handles");
    var msg = root.GetProperty("messages").EnumerateArray().Single();
    Check(msg.EnumerateObject().Count() == 2 && msg.GetProperty("role").GetString() == "user" &&
        msg.GetProperty("content").GetString() == visible.Text && !wire.Contains(secret, StringComparison.Ordinal),
        "only approved excerpt crosses the transport");
    Check(root.GetProperty("model").GetString() == LocalProtocol.Model && !root.GetProperty("stream").GetBoolean() &&
        root.GetProperty("options").EnumerateObject().Single().Name == "num_predict" &&
        root.GetProperty("options").GetProperty("num_predict").GetInt32() == 256, "model, output budget and terminal mode pinned");
    return Response(HttpStatusCode.OK, terminal);
});
var reply = await LocalProtocol.Turn("local", approved, visible, happy);
Check(reply == new Outcome("ok", "answer") && happy.Sends == 1, "only terminal answer returned; private reasoning discarded");

using var unreachable = new FakeTransport((_, _) => throw new Exception("unapproved transport reached"));
foreach (var (route, status) in new[] { ("grok-acp", "grok.verify-entitlement-and-permissions"),
    ("antigravity", "antigravity.await-review-and-policy"), ("xai-api", "paid.enroll-separately-and-set-cap"),
    ("gemini-api", "paid.enroll-separately-and-set-cap"), ("unknown", "provider.unsupported") })
    Check((await LocalProtocol.Turn(route, approved, visible, unreachable)).Status == status, route + " explains its refusal");
foreach (var (e, status, name) in new[]
{
    (approved with { Enabled = false }, "local.enable-explicitly", "disabled enrollment"),
    (approved with { OwnerVerified = false }, "local.verify-listener-and-cloud-mode", "unknown listener owner"),
    (approved with { CloudDisabled = false }, "local.verify-listener-and-cloud-mode", "cloud-enabled daemon"),
    (approved with { Endpoint = "http://localhost:11434/api/chat" }, "local.verify-listener-and-cloud-mode", "alternate host"),
    (approved with { Endpoint = "https://ollama.com/api/chat" }, "local.verify-listener-and-cloud-mode", "remote service"),
    (approved with { Model = "fixture:cloud" }, "local.approve-installed-model", "cloud model"),
    (approved with { ApprovedDigest = new string('b', 64) }, "local.approve-installed-model", "swapped weights"),
    (approved with { ApprovedDigest = "bad", InstalledDigest = "bad" }, "local.approve-installed-model", "invalid digest"),
    (approved with { LicenseApproved = false }, "local.approve-installed-model", "unreviewed weight license")
})
    Check((await LocalProtocol.Turn("local", e, visible, unreachable)).Status == status, name + " stops before transport");
Check((await LocalProtocol.Turn("local", approved, new(secret, false), unreachable)).Status == "turn.not-exportable",
    "unapproved private turn denied before transport");
Check((await LocalProtocol.Turn("local", approved, new(new string('é', 4097), true), unreachable)).Status == "turn.not-exportable",
    "input cap counts UTF-8 bytes");
using (var cancel = new CancellationTokenSource())
{
    cancel.Cancel();
    Check((await LocalProtocol.Turn("local", approved, visible, unreachable, cancel.Token)).Status == "turn.cancelled",
        "pre-cancelled turn sends nothing");
}
Check(unreachable.Sends == 0, "denials never attempt local or paid transport");

foreach (var (body, status, name) in new[]
{
    (terminal.Replace("true", "false"), "reply.invalid-terminal", "unfinished response"),
    (terminal.Replace("\"stop\"", "\"length\""), "reply.invalid-terminal", "truncated response"),
    (terminal.Replace("\"content\"", "\"tool_calls\":[],\"content\""), "reply.tools-refused", "tool call field"),
    (terminal.Replace("\"assistant\"", "\"system\""), "reply.invalid-terminal", "unexpected role"),
    (terminal.Replace("\"content\":", "\"content\":\"one\",\"content\":"), "reply.invalid-terminal", "duplicate payload"),
    (terminal.Replace("fixture-local:checked", "other-model"), "reply.invalid-terminal", "unexpected model"),
    (terminal.Replace("\"done\":", "\"error\":\"private\",\"done\":"), "reply.invalid-terminal", "error in final frame"),
    ("{", "reply.invalid-terminal", "malformed JSON"),
    (new string('x', LocalProtocol.MaxReplyBytes + 1), "reply.too-large", "oversized response")
})
{
    using var transport = new FakeTransport((_, _) => Task.FromResult(Response(HttpStatusCode.OK, body)));
    Check(await LocalProtocol.Turn("local", approved, visible, transport) == new Outcome(status) && transport.Sends == 1,
        name + " has bounded public status and no fallback");
}
using (var transport = new FakeTransport((_, _) =>
{
    var malformed = Encoding.UTF8.GetBytes(terminal);
    malformed[Array.IndexOf(malformed, (byte)'a', terminal.IndexOf("answer", StringComparison.Ordinal))] = 0xff;
    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(malformed) });
}))
    Check(await LocalProtocol.Turn("local", approved, visible, transport) == new Outcome("reply.invalid-terminal"),
        "malformed UTF-8 answer cannot reach the room");
foreach (var (fields, expected) in new[] {
    ("\"prompt_eval_count\":3,", new Outcome("ok", "answer", InputTokens: 3)),
    ("\"eval_count\":2,", new Outcome("ok", "answer", OutputTokens: 2)),
    ("\"prompt_eval_count\":-1,", new Outcome("reply.invalid-terminal")),
    ("\"eval_count\":9007199254740992,", new Outcome("reply.invalid-terminal"))
})
{
    using var transport = new FakeTransport((_, _) => Task.FromResult(Response(HttpStatusCode.OK, terminal.Insert(1, fields))));
    Check(await LocalProtocol.Turn("local", approved, visible, transport) == expected, "measured usage handled independently: " + fields);
}
foreach (var (size, status) in new[] { (LocalProtocol.MaxReplyBytes, "ok"), (LocalProtocol.MaxReplyBytes + 1, "reply.too-large") })
{
    using var transport = new FakeTransport((_, _) =>
    {
        var body = Encoding.UTF8.GetBytes(terminal.PadRight(size));
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) {
            Content = new StreamContent(new UncountedStream(body))
        });
    });
    Check((await LocalProtocol.Turn("local", approved, visible, transport)).Status == status,
        $"unannounced response length {size} honors exact byte boundary");
}
foreach (var (http, status) in new[] { (401, "auth.verify-local-server"), (403, "auth.verify-local-server"),
    (302, "local.refused-redirect"), (500, "turn.unknown-no-retry"), (404, "turn.unknown-no-retry") })
{
    using var transport = new FakeTransport((_, _) =>
    {
        var response = Response((HttpStatusCode)http, secret);
        response.Headers.Location = new Uri("https://private.invalid");
        return Task.FromResult(response);
    });
    Check(await LocalProtocol.Turn("local", approved, visible, transport) == new Outcome(status) && transport.Sends == 1,
        $"HTTP {http} with private body produces one request and safe status");
}
using (var transport = new FakeTransport((_, _) =>
{
    var response = Response(HttpStatusCode.TooManyRequests, secret);
    response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(17));
    return Task.FromResult(response);
}))
    Check(await LocalProtocol.Turn("local", approved, visible, transport) == new Outcome("limit.wait-for-operator-retry",
        RetryAfter: TimeSpan.FromSeconds(17)) && transport.Sends == 1, "429 reports retry delay without retrying or billing");
foreach (bool timedOut in new[] { false, true })
{
    using var cancel = new CancellationTokenSource();
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var transport = new FakeTransport(async (_, token) =>
    {
        entered.SetResult();
        await Task.Delay(Timeout.Infinite, token);
        throw new InvalidOperationException("unreachable");
    });
    var pending = LocalProtocol.Turn("local", approved, visible, transport,
        cancellation: timedOut ? default : cancel.Token, deadline: timedOut ? cancel.Token : default);
    await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
    cancel.Cancel();
    Check(await pending.WaitAsync(TimeSpan.FromSeconds(5)) == new Outcome(timedOut ? "turn.timed-out" : "turn.cancelled") &&
        transport.Sends == 1, timedOut ? "deadline stops in-flight IO without replay" : "operator cancellation stops in-flight IO without replay");
}
using (var transport = new FakeTransport((_, _) => throw new HttpRequestException(secret)))
    Check(await LocalProtocol.Turn("local", approved, visible, transport) == new Outcome("turn.unknown-no-retry") && transport.Sends == 1,
        "lost reply redacts error and does not fall back");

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
Check(budget.Settle(turn, 40) == "paid.settled" && budget.Committed == 40 && budget.Settle(turn, 0) == "turn.no-open-reservation",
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
Console.WriteLine($"{passes} offline additional-provider checks passed");

internal sealed class UncountedStream(byte[] bytes) : MemoryStream(bytes)
{
    public override bool CanSeek => false;
}
