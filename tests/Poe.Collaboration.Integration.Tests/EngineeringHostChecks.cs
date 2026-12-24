using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Poe.Collaboration.Web;
using Poe.Contracts;
using Poe.Engineering.Collaboration;
using PoeWin;

// The host's engineering plan (#122, #126), with simulated authorities: no repository, worktree, overnight queue or pull request.
internal static class EngineeringHostChecks
{
    const int Port = 18741;

    static void Check(bool value, string name)
    {
        if (!value) throw new InvalidOperationException("FAIL engineering: " + name);
        Console.WriteLine("PASS engineering: " + name);
    }

    static async Task<(int Status, JsonElement Body)> Decide(WebApplication host, X509Certificate2? certificate, Guid id, Guid key, string action,
        string origin = "https://127.0.0.1:18741", string? header = "1")
    {
        var endpoint = ((IEndpointRouteBuilder)host).DataSources.SelectMany(s => s.Endpoints).OfType<RouteEndpoint>()
            .Single(r => r.RoutePattern.RawText == WorkspaceEndpoints.WorkspacePath + "/decisions/{id}");
        var context = new DefaultHttpContext { RequestServices = host.Services };
        context.Connection.RemoteIpAddress = System.Net.IPAddress.Loopback;
        context.Connection.ClientCertificate = certificate;
        context.Request.Method = "POST";
        context.Request.Scheme = "https";
        context.Request.Host = new("127.0.0.1", Port);
        context.Request.RouteValues = new() { ["id"] = id.ToString("D") };
        context.Request.Headers.Origin = origin;
        if (header is not null) context.Request.Headers["X-Poe-Operator"] = header;
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(new { schemaVersion = 1, data = new { idempotencyKey = key, action } });
        context.Request.ContentType = "application/json";
        context.Request.ContentLength = body.Length;
        context.Request.Body = new MemoryStream(body);
        using var output = new MemoryStream();
        context.Response.Body = output;
        await endpoint.RequestDelegate!(context);
        using var json = JsonDocument.Parse(output.ToArray());
        return (context.Response.StatusCode, json.RootElement.GetProperty("data").Clone());
    }

    internal static async Task Run(X509Certificate2 server, X509Certificate2 peer, X509Certificate2 stranger)
    {
        string root = Integration.PrivateDirectory();
        var pin = peer.GetCertHashString(HashAlgorithmName.SHA256);
        var owner = new Caller(new Guid(Convert.FromHexString(pin).AsSpan(0, 16)));
        async Task<(WebApplication Host, SyntheticWorkspace Workspace)> Start(string folder, RoomsPilot.FeatureOptions features, Action? beforeReport = null)
        {
            var host = await RoomsPilot.BuildAsync(new(true, Port, server.GetCertHashString(HashAlgorithmName.SHA256), pin, ConfigVersion: 2,
                Features: features), server, Path.Combine(root, folder), syntheticHooks: new(BeforeReportRead: beforeReport));
            return (host, (SyntheticWorkspace)host.Services.GetRequiredService<IWorkspaceProvider>());
        }
        string[] Files(string folder) => [.. Directory.EnumerateFiles(Path.Combine(root, folder)).Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal)];
        static SurfaceDescriptor Surface(WorkspaceOverview overview) => overview.Surfaces.Single(s => s.Id == WorkspaceSurfaces.Engineering);
        try
        {
            var (off, plain) = await Start("off", new(SyntheticRoom: true));
            await using (off)
            {
                var overview = await plain.GetOverviewAsync(owner, default);
                Check(overview.Engineering is { Enabled: false, Decisions.Length: 0 } && !Surface(overview).Enabled && plain.Engineering is null,
                    "without the flag there is no plan");
                Check((await Decide(off, peer, Guid.NewGuid(), Guid.NewGuid(), "approve")).Status == 403, "without the flag every decision is refused");
            }

            var features = new RoomsPilot.FeatureOptions(SyntheticRoom: true, Engineering: true);
            var (host, workspace) = await Start("on", features);
            await using (host)
            {
                var plan = workspace.Engineering!.Plan;
                var overview = await workspace.GetOverviewAsync(owner, default);
                var waiting = overview.Engineering.Decisions.Single();
                Check(overview.Engineering is { Enabled: true, Artifacts.Length: 0 } && Surface(overview).Enabled &&
                    waiting is { Surface: "engineering", Status: "pending", ActionAllowed: true } && waiting.DecisionId == plan.PlanId &&
                    waiting.Digest == plan.PlanDigest && waiting.Title.Contains("simulated", StringComparison.Ordinal),
                    "the plan waits for the operator under its exact digest and is named as simulated");
                Check(plan.RoomId == overview.Rooms.Single().RoomId && plan.OwnerOperatorId == owner.ActorId &&
                    plan.BuilderActorId == overview.Agents[0].AgentId && plan.IndependentReviewerId == overview.Agents[1].AgentId &&
                    plan.SpecMarkdown.Contains("Synthetic synthesis.", StringComparison.Ordinal) && plan.Target.FullName == "synthetic/exercise",
                    "the plan carries this room's synthesis, with separate owner, builder and reviewer and no real repository");
                Check(workspace.Engineering.Describe(owner).Contains(plan.PlanDigest, StringComparison.Ordinal) &&
                    workspace.Engineering.Describe(owner).Contains(plan.SpecMarkdown, StringComparison.Ordinal), "the console shows the whole plan with its digest");

                var key = Guid.NewGuid();
                Check((await Decide(host, stranger, plan.PlanId, key, "approve")).Status == 401 && (await Decide(host, null, plan.PlanId, key, "approve")).Status == 401,
                    "a decision without the operator's certificate is refused");
                Check((await Decide(host, peer, plan.PlanId, key, "approve", origin: "https://example.invalid")).Status == 403 &&
                    (await Decide(host, peer, plan.PlanId, key, "approve", header: null)).Status == 403, "a decision from another page is refused");
                Check((await Decide(host, peer, Guid.NewGuid(), key, "approve")).Status == 404, "an unknown decision is refused");
                Check((await Decide(host, peer, plan.PlanId, key, "merge")).Status == 400, "an unknown action is refused");
                Check(await Unauthorized(() => workspace.Engineering.DecideAsync(new(Guid.NewGuid()), plan.PlanId, new(key, "approve"), default)) &&
                    await Unauthorized(() => Task.FromResult(workspace.Engineering.Describe(new(Guid.NewGuid())))), "another caller can neither decide nor read the plan");
                Check(workspace.Engineering.Plan is { State: EngineeringPlanState.Draft, Revision: 1 }, "no refused decision changed the plan");

                var both = await Task.WhenAll(Decide(host, peer, plan.PlanId, key, "approve"), Decide(host, peer, plan.PlanId, key, "approve"));
                Check(both.All(b => b.Status == 200 && b.Body.GetProperty("status").GetString() == "approved" &&
                    b.Body.GetProperty("decisionId").GetGuid() == plan.PlanId), "approval succeeds, and a repeated request gets the same answer");
                var queued = workspace.Engineering.Plan;
                Check(queued is { State: EngineeringPlanState.Queued, QueueEntryId: "synthetic/exercise:specs/synthetic-exercise.md", DraftPrNumber: null, DraftPrUrl: null } &&
                    queued.PlanDigest == plan.PlanDigest, "the approved plan reaches the simulated queue once, unchanged and with no pull request");
                Check((await Decide(host, peer, plan.PlanId, Guid.NewGuid(), "approve")).Status == 409 &&
                    (await Decide(host, peer, plan.PlanId, Guid.NewGuid(), "reject")).Status == 409 &&
                    (await Decide(host, peer, plan.PlanId, key, "reject")).Status == 409 && workspace.Engineering.Plan is { State: EngineeringPlanState.Queued } same && same.Revision == queued.Revision,
                    "a decided plan takes no second decision");
                var after = (await workspace.GetOverviewAsync(owner, default)).Engineering.Decisions.Single();
                Check(after is { Status: "approved", ActionAllowed: false } && after.DecisionId == plan.PlanId, "the workspace shows the decision and offers no other");
            }
            Check(Files("on").SequenceEqual(Files("off")), "the plan writes no file");

            (host, workspace) = await Start("on", features);
            await using (host)
            {
                var plan = workspace.Engineering!.Plan;
                Check((await workspace.GetOverviewAsync(owner, default)).Engineering.Decisions.Single().Status == "pending", "a restart brings a new plan and a new decision");
                Check((await Decide(host, peer, plan.PlanId, Guid.NewGuid(), "reject")) is { Status: 200 } answer && answer.Body.GetProperty("status").GetString() == "rejected" &&
                    workspace.Engineering.Plan is { State: EngineeringPlanState.Rejected, QueueEntryId: null }, "a rejected plan is never queued");
                Check((await Decide(host, peer, plan.PlanId, Guid.NewGuid(), "approve")).Status == 409, "a rejected plan cannot be approved");
            }

            bool lost = false;
            (host, workspace) = await Start("report", features with { Artifacts = true }, () => { if (lost) throw new IOException("fixture"); });
            await using (host)
            {
                var overview = await workspace.GetOverviewAsync(owner, default);
                Check(overview.Engineering is { Enabled: true, DisabledReason: "", Artifacts.Length: 1, Decisions.Length: 2 } && overview.Rooms.Single().ArtifactCount == 1,
                    "the plan and the report share the surface");
                var planId = workspace.Engineering!.Plan.PlanId;
                var exportId = overview.Engineering.Decisions.Single(d => d.DecisionId != planId).DecisionId;
                Check((await Decide(host, peer, exportId, Guid.NewGuid(), "approve")).Status == 200 &&
                    workspace.Engineering.Summary.Status == "pending", "approving export leaves engineering pending");
                lost = true;
                overview = await workspace.GetOverviewAsync(owner, default);
                Check(overview.Engineering is { Enabled: true, Artifacts.Length: 0, Decisions.Length: 1 } && overview.Rooms.Single().ArtifactCount == 0 &&
                    Surface(overview) is { Enabled: true } surface && surface.Reason.Contains("could not be verified", StringComparison.Ordinal) &&
                    overview.Engineering.DisabledReason == surface.Reason, "a lost report clears its card, gives the page the reason and leaves the plan to decide");
                Check((await Decide(host, peer, planId, Guid.NewGuid(), "reject")).Status == 200 &&
                    workspace.Engineering.Summary.Status == "rejected", "remaining plan decision still works");
            }
        }
        finally { Directory.Delete(root, true); }
    }

    static async Task<bool> Unauthorized<T>(Func<Task<T>> action)
    {
        try { await action(); return false; }
        catch (ContractException error) { return error.Code == ErrorCode.Unauthorized; }
    }
}
