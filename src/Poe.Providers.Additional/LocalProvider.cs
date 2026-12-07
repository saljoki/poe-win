using Poe.Contracts;

namespace Poe.Providers.Additional;

// Deliberately no socket implementation: tests supply a handler for the fixed synthetic model.
public abstract class LocalFixtureTransport : HttpMessageHandler {}
public enum Route { LocalFixture,GrokAcp,Antigravity,XaiApi,GeminiApi,Unsupported }
public sealed record LocalEnrollment(bool OwnerVerified,bool CloudDisabled,bool LicenseApproved,string InstalledDigest,
    string ApprovedDigest,string Endpoint,int ContextTokens);
public sealed record RoomGeneration(Guid RoomId,Guid ProviderId,int OutputTokens,bool ExportApproved);

public sealed class LocalProvider : IProviderAdapter
{
    public const string Endpoint="http://127.0.0.1:11434/api/chat";
    public const string InventoryEndpoint="http://127.0.0.1:11434/api/tags";
    public const string Model="fixture-local:checked";
    public const int MaxReplyBytes=32*1024;
    public const int MaxRetrySeconds=3600;
    public const int MaxOutputTokens=8192;
    const int TemplateReserve=128;
    // C04 guarantees at most 2 KiB of renderer framing above the v1 snapshot.
    public static int MinimumContextTokens => RoomLimits.Pilot.ContextBytes+2048+TemplateReserve+MaxOutputTokens;
    readonly Func<TurnRequest,string>? renderPrompt;
    readonly Func<string,bool>? containsCredential;
    readonly Route route;
    readonly AgentRegistration agent;
    readonly LocalEnrollment enrollment;
    readonly Func<Guid,RoomGeneration?> generation;
    readonly LocalFixtureTransport transport;
    readonly TimeProvider clock;
    readonly Action<Guid,TimeSpan>? retryHint;


    public LocalProvider(Route route,AgentRegistration registration,LocalEnrollment enrollment,Func<Guid,RoomGeneration?> generation,
        LocalFixtureTransport transport,TimeProvider? clock=null,Action<Guid,TimeSpan>? retryHint=null,
        Func<TurnRequest,string>? renderPrompt=null, Func<string,bool>? containsCredential=null)
    {
        registration.Validate();this.route=route;agent=registration;this.enrollment=enrollment;
        this.renderPrompt=renderPrompt;this.containsCredential=containsCredential;
        this.generation=generation;this.transport=transport;this.clock=clock??TimeProvider.System;this.retryHint=retryHint;
    }

    string? Refusal()
    {
        if (route!=Route.LocalFixture) return route switch {
            Route.GrokAcp=>"grok.verify-entitlement-and-permissions",Route.Antigravity=>"antigravity.await-review-and-policy",
            Route.XaiApi or Route.GeminiApi=>"paid.enroll-separately-and-set-cap",_=>"provider.unsupported"
        };
        if (!agent.Enabled || agent.PolicyStatus!=Entitlement.Permitted || agent.ExecutionProfile!="fixture.ollama")
            return "local.enable-explicitly";
        if (!enrollment.OwnerVerified || !enrollment.CloudDisabled || enrollment.Endpoint!=Endpoint)
            return "local.verify-listener-and-cloud-mode";
        if (!enrollment.LicenseApproved || agent.ModelId!=Model || enrollment.InstalledDigest!=enrollment.ApprovedDigest ||
            enrollment.ApprovedDigest is not {Length:64} || !enrollment.ApprovedDigest.All(char.IsAsciiHexDigit))
            return "local.approve-installed-model";
        if (enrollment.ContextTokens<MinimumContextTokens || enrollment.ContextTokens>131072) return "local.approve-context-window";
        return renderPrompt==null || containsCredential==null ? "local.configure-prompt-boundary" : null;
    }

    public Task<AgentRegistration> DiscoverAsync(CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();return Task.FromResult(agent with {Enabled=Refusal()==null,Capabilities=[]});
    }
    public Task<ProviderHealth> HealthAsync(CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();return Task.FromResult(Refusal()==null?ProviderHealth.Ready:ProviderHealth.Denied);
    }
    static TurnResult Stop(TurnStatus status,string code,TokenUsage? usage=null)=>new(status,null,usage,code,[]);

    public async Task<TurnResult> InvokeAsync(TurnRequest turn,CancellationToken cancellation)
    {
        if (turn==null) throw new ContractException(ErrorCode.InvalidInput);
        turn.Validate();
        if (Refusal() is {} why) return Stop(TurnStatus.Denied,why);
        if (turn.AgentId!=agent.AgentId || !turn.AllowedCapabilities.IsEmpty || turn.Mode!=RoomMode.Roundtable)
            return Stop(TurnStatus.Denied,"turn.not-exportable");
        var room=generation(turn.RoomId);
        if (room==null || room.RoomId!=turn.RoomId || room.ProviderId!=agent.ProviderId || !room.ExportApproved ||
            room.OutputTokens is <1 or >MaxOutputTokens) return Stop(TurnStatus.Denied,"turn.not-exportable");
        if (cancellation.IsCancellationRequested) return Stop(TurnStatus.Cancelled,"turn.cancelled");
        if (turn.DeadlineUtc <= clock.GetUtcNow()) return Stop(TurnStatus.TimedOut,"turn.timed-out");
        var refusal = OllamaChat.Prepare(turn, enrollment.ContextTokens, TemplateReserve, room.OutputTokens,
            renderPrompt!, containsCredential!, out var prompt);
        if (refusal != null) return refusal;
        var chat = new OllamaChat(transport, Model, enrollment.ApprovedDigest, enrollment.ContextTokens,
            containsCredential!, () => true, clock, retryHint);
        return await chat.InvokeAsync(turn, room.OutputTokens, prompt, cancellation);
    }
}
