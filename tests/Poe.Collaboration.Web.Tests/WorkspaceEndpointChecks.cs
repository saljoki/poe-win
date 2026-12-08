using System.Collections.Immutable;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Poe.Collaboration.Web;
using Poe.Contracts;

namespace Poe.Collaboration.Web.Tests;

internal static class WorkspaceEndpointChecks
{
    public static async Task<int> RunAsync()
    {
        int checks = 0;
        void Check(bool ok, string name)
        {
            if (!ok) throw new Exception("FAIL " + name);
            checks++;
        }

        var origin = new Uri("http://127.0.0.1:8299");
        var actor = new Caller(Guid.NewGuid());
        var decisionId = Guid.Parse("77000000-0000-4000-8000-000000000001");
        var provider = new FakeWorkspaceProvider(decisionId);

        // Non-loopback origin must be refused at mapping time (no public listener).
        bool rejectedPublic = false;
        try { WorkspaceEndpoints.ValidateLoopbackOrigin(new Uri("http://0.0.0.0:8299/")); }
        catch (ArgumentException) { rejectedPublic = true; }
        Check(rejectedPublic, "workspace refuses non-loopback origin");

        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        await using var app = builder.Build();
        var pipeline = new ApplicationBuilder(app.Services);
        pipeline.UseRouting();
        pipeline.UseEndpoints(routes =>
        {
            routes.MapWorkspace(origin, provider, h => ValueTask.FromResult<Caller?>(
                h.Request.Headers["Test-Operator"].ToString() switch
                {
                    "synthetic-operator" => actor,
                    "reserved-system" => new Caller(Message.SystemSenderId),
                    _ => null
                }));
        });
        var dispatch = pipeline.Build();

        async Task<byte[]> Send(
            string path,
            int expectedStatus,
            byte[]? body = null,
            string? identity = "synthetic-operator",
            string? from = "http://127.0.0.1:8299",
            string? control = "1",
            string host = "127.0.0.1:8299",
            bool local = true,
            string contentType = "application/json")
        {
            await using var scope = app.Services.CreateAsyncScope();
            var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
            context.Connection.RemoteIpAddress = local ? IPAddress.Loopback : IPAddress.Parse("192.0.2.10");
            var req = context.Request;
            req.Method = body is null ? "GET" : "POST";
            req.Scheme = "http";
            req.Host = new HostString(host);
            req.Path = path;
            if (identity is not null) req.Headers["Test-Operator"] = identity;
            if (from is not null) req.Headers.Origin = from;
            if (control is not null) req.Headers["X-Poe-Operator"] = control;
            if (body is not null)
            {
                req.Body = new MemoryStream(body);
                req.ContentLength = body.Length;
                req.ContentType = contentType;
            }
            using var ms = new MemoryStream();
            context.Response.Body = ms;
            await dispatch(context);
            if (context.Response.StatusCode != expectedStatus)
                throw new Exception($"{path} expected {expectedStatus}, got {context.Response.StatusCode}: {Encoding.UTF8.GetString(ms.ToArray())}");
            Check(context.Response.Headers.XFrameOptions == "DENY" &&
                  context.Response.Headers.CacheControl == "no-store" &&
                  context.Response.Headers["X-Content-Type-Options"] == "nosniff" &&
                  context.Response.Headers.ContentSecurityPolicy.ToString().Contains("default-src 'none'"),
                "workspace security headers present on " + path);
            return ms.ToArray();
        }

        // 1. Authorized GET overview returns all 5 surfaces, unknown usage label, disabled surfaces, and loopback-only Connect
        var overviewBytes = await Send(WorkspaceEndpoints.WorkspacePath, 200);
        using (var doc = JsonDocument.Parse(overviewBytes))
        {
            var data = doc.RootElement.GetProperty("data");
            var surfaces = data.GetProperty("surfaces").EnumerateArray().Select(s => s.GetProperty("id").GetString()).ToArray();
            Check(surfaces.SequenceEqual(WorkspaceSurfaces.All), "workspace exposes all five surfaces in stable order");
            Check(data.GetProperty("usage").GetProperty("state").GetString() == UsageStates.Unknown &&
                  data.GetProperty("usage").GetProperty("inputTokens").ValueKind == JsonValueKind.Null,
                "unknown usage remains explicitly unknown rather than zero");
            Check(!data.GetProperty("live").GetProperty("enabled").GetBoolean() &&
                  !data.GetProperty("memory").GetProperty("enabled").GetBoolean() &&
                  !data.GetProperty("connect").GetProperty("enabled").GetBoolean() &&
                  data.GetProperty("connect").GetProperty("loopbackOnly").GetBoolean() &&
                  !data.GetProperty("connect").GetProperty("publicListenerAllowed").GetBoolean(),
                "disabled surfaces and loopback-only remote boundary are reported honestly");
            Check(data.GetProperty("memory").GetProperty("mountId").GetString() == "surface-memory-mount" &&
                  data.GetProperty("memory").GetProperty("ownerTrack").GetString() == "C29",
                "memory surface exposes independent C29 mount metadata");
        }

        // 2. Auth, Origin, CSRF, Host, and loopback checks
        string decisionPath = $"{WorkspaceEndpoints.WorkspacePath}/decisions/{decisionId:D}";
        var validBody = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            data = new { idempotencyKey = Guid.NewGuid().ToString("D"), action = "approve" }
        }));

        await Send(WorkspaceEndpoints.WorkspacePath, 401, identity: null);
        await Send(WorkspaceEndpoints.WorkspacePath, 401, identity: "reserved-system");
        await Send(WorkspaceEndpoints.WorkspacePath, 403, local: false);
        await Send(WorkspaceEndpoints.WorkspacePath, 403, host: "attacker.invalid");
        await Send(decisionPath, 401, validBody, identity: null);
        await Send(decisionPath, 403, validBody, from: "http://127.0.0.1:9999");
        await Send(decisionPath, 403, validBody, control: null);
        await Send(decisionPath, 400, validBody, contentType: "text/plain");
        await Send(decisionPath, 400, Encoding.UTF8.GetBytes("""{"schemaVersion":2,"data":{}}"""));
        await Send(decisionPath, 400, Encoding.UTF8.GetBytes("""{"schemaVersion":1,"data":{"idempotencyKey":"77000000-0000-4000-8000-000000000009","action":"merge"}}"""));
        await Send($"{WorkspaceEndpoints.WorkspacePath}/decisions/not-a-guid", 400, validBody);
        Check(provider.DecisionCalls == 0, "rejected workspace requests never reach provider");

        // 3. Disabled engineering surface refuses decision with 403 Denied (no fake action!)
        provider.EngineeringEnabled = false;
        await Send(decisionPath, 403, validBody);
        Check(provider.AppliedDecisions == 0, "disabled surface refuses mutation without fake state change");

        // 4. Authorized decision succeeds when enabled, replays idempotently, and rejects conflicting key reuse
        provider.EngineeringEnabled = true;
        var ok1 = await Send(decisionPath, 200, validBody);
        var ok2 = await Send(decisionPath, 200, validBody);
        Check(ok1.SequenceEqual(ok2) && provider.AppliedDecisions == 1,
            "authorized decision applies once and replays idempotently");

        using var keyDoc = JsonDocument.Parse(validBody);
        var reusedKey = keyDoc.RootElement.GetProperty("data").GetProperty("idempotencyKey").GetString()!;
        var conflictBody = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            data = new { idempotencyKey = reusedKey, action = "reject" }
        }));
        await Send(decisionPath, 409, conflictBody);

        return checks;
    }

    sealed class FakeWorkspaceProvider(Guid decisionId) : IWorkspaceProvider
    {
        readonly Dictionary<Guid, (string Action, WorkspaceDecisionResult Result)> receipts = [];
        public bool EngineeringEnabled { get; set; }
        public int DecisionCalls { get; private set; }
        public int AppliedDecisions { get; private set; }

        public Task<WorkspaceOverview> GetOverviewAsync(Caller caller, CancellationToken cancellation) =>
            Task.FromResult(new WorkspaceOverview(
                SchemaVersion: 1,
                Surfaces:
                [
                    new(WorkspaceSurfaces.Collaborate, "Collaborate", true, "Local loopback Rooms active.", "/collaboration/"),
                    new(WorkspaceSurfaces.Engineering, "Engineering", EngineeringEnabled, EngineeringEnabled ? "Fixture enabled." : "Engineering workflow disabled."),
                    new(WorkspaceSurfaces.Live, "Live", false, "Live sessions disabled by default."),
                    new(WorkspaceSurfaces.Memory, "Memory", false, "C29 Memory UI not mounted."),
                    new(WorkspaceSurfaces.Connect, "Connect", false, "Loopback-only; remote access disabled.")
                ],
                Capabilities: [],
                EnabledModes: ["roundtable"],
                Agents:
                [
                    new(Guid.Parse("22000000-0000-4000-8000-000000000001"), "Atlas fixture", "synthetic", "ready", ["structuredResponse"], true, "permitted")
                ],
                Rooms: [],
                Usage: new(UsageStates.Unknown, null, null, 1, 1, "Provider usage unknown; never shown as zero."),
                Engineering: new(EngineeringEnabled, "Engineering workflow disabled.", [],
                    [new(decisionId, WorkspaceSurfaces.Engineering, "Approve synthetic plan digest", new string('a', 64), "pending", EngineeringEnabled)]),
                Live: new(false, "Live sessions disabled by default.", 0, new(UsageStates.Unknown, null, null, 0, 0, "Disabled.")),
                Memory: new(false, "C29 Memory UI not mounted.", "surface-memory-mount", false, "C29"),
                Connect: new(false, "Loopback-only; remote access disabled.", true, false, false, "http://127.0.0.1:8299",
                    ["Windows authorization design", "Explicit operator opt-in"], [])));

        public Task<WorkspaceDecisionResult> DecideAsync(Caller caller, Guid id, WorkspaceDecisionRequest request, CancellationToken cancellation)
        {
            DecisionCalls++;
            if (!EngineeringEnabled) throw new ContractException(ErrorCode.Denied);
            if (id != decisionId) throw new ContractException(ErrorCode.NotFound);
            if (receipts.TryGetValue(request.IdempotencyKey, out var existing))
            {
                if (existing.Action != request.Action) throw new ContractException(ErrorCode.Conflict);
                return Task.FromResult(existing.Result);
            }
            AppliedDecisions++;
            var result = new WorkspaceDecisionResult(id, request.Action == "approve" ? "approved" : "rejected", "operatorDecision");
            receipts[request.IdempotencyKey] = (request.Action, result);
            return Task.FromResult(result);
        }
    }
}
