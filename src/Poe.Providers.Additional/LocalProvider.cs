using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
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
        var remaining=turn.DeadlineUtc-clock.GetUtcNow();
        if (cancellation.IsCancellationRequested) return Stop(TurnStatus.Cancelled,"turn.cancelled");
        if (remaining<=TimeSpan.Zero) return Stop(TurnStatus.TimedOut,"turn.timed-out");

        string prompt;
        try { prompt=renderPrompt!(turn); }
        catch (ContractException error) when (error.Code==ErrorCode.Denied) { return Stop(TurnStatus.Denied,"turn.sensitive"); }
        catch (ContractException error) when (error.Code==ErrorCode.TooLarge) { return Stop(TurnStatus.Denied,"turn.context-budget"); }
        if (string.IsNullOrWhiteSpace(prompt) || containsCredential!(prompt)) return Stop(TurnStatus.Denied,"turn.not-exportable");
        // Conservative fixture estimate: one token per serialized prompt byte plus a
        // 128-token allowance for the enrolled template. Reserve generation space too.
        if ((long)Encoding.UTF8.GetByteCount(prompt)+TemplateReserve+room.OutputTokens>enrollment.ContextTokens)
            return Stop(TurnStatus.Denied,"turn.context-budget");
        var maximum=TimeSpan.FromSeconds(RoomLimits.Pilot.TurnTimeoutSeconds);
        using var deadline=new CancellationTokenSource(remaining<maximum?remaining:maximum,clock);
        using var stop=CancellationTokenSource.CreateLinkedTokenSource(cancellation,deadline.Token);
        try
        {
            using var client=new HttpClient(transport,disposeHandler:false){Timeout=Timeout.InfiniteTimeSpan};
            bool pinned=await VerifyModelAsync(client,stop.Token);
            stop.Token.ThrowIfCancellationRequested();
            if (clock.GetUtcNow()>=turn.DeadlineUtc) return Stop(TurnStatus.TimedOut,"turn.timed-out");
            if (!pinned) return Stop(TurnStatus.Denied,"local.verify-model-inventory");
            using var request=new HttpRequestMessage(HttpMethod.Post,Endpoint){Content=JsonContent.Create(new {
                model=Model,messages=new[]{new {role="user",content=prompt}},stream=false,truncate=false,shift=false,
                options=new {num_ctx=enrollment.ContextTokens,num_predict=room.OutputTokens}
            })};
            using var response=await SendHeadersAsync(client,request,stop.Token);
            stop.Token.ThrowIfCancellationRequested();
            if (response.StatusCode==HttpStatusCode.TooManyRequests)
            {
                var retry=response.Headers.RetryAfter;
                var delay=retry?.Delta ?? retry?.Date-clock.GetUtcNow();
                if (delay.HasValue && delay.Value>TimeSpan.Zero)
                    retryHint?.Invoke(turn.TurnId,TimeSpan.FromSeconds(Math.Min(MaxRetrySeconds,delay.Value.TotalSeconds)));
                return Stop(TurnStatus.UsageLimited,"limit.wait-for-operator-retry");
            }
            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized) return Stop(TurnStatus.AuthRequired,"auth.verify-local-server");
            if ((int)response.StatusCode is >=300 and <400) return Stop(TurnStatus.Denied,"local.refused-redirect");
            if (response.StatusCode!=HttpStatusCode.OK) return Stop(TurnStatus.Unknown,"turn.unknown-no-retry");
            var bytes=await ReadBoundedAsync(response.Content,stop.Token);
            var result=bytes.HasValue ? ReadReply(bytes.Value,room.OutputTokens) : Stop(TurnStatus.Failed,"reply.too-large");
            stop.Token.ThrowIfCancellationRequested();
            if (clock.GetUtcNow()>=turn.DeadlineUtc) return Stop(TurnStatus.TimedOut,"turn.timed-out");
            return result;
        }
        catch(OperationCanceledException) when(cancellation.IsCancellationRequested) {return Stop(TurnStatus.Cancelled,"turn.cancelled");}
        catch(OperationCanceledException) when(deadline.IsCancellationRequested) {return Stop(TurnStatus.TimedOut,"turn.timed-out");}
        catch(Exception e) when(e is IOException or HttpRequestException or OperationCanceledException)
        {return Stop(TurnStatus.Unknown,"turn.unknown-no-retry");}
    }

    async Task<bool> VerifyModelAsync(HttpClient client,CancellationToken cancellation)
    {
        try
        {
            using var request=new HttpRequestMessage(HttpMethod.Get,InventoryEndpoint);
            using var response=await SendHeadersAsync(client,request,cancellation);
            if (response.StatusCode!=HttpStatusCode.OK) return false;
            var bytes=await ReadBoundedAsync(response.Content,cancellation);
            return bytes.HasValue && OllamaInventory.Matches(bytes.Value,Model,enrollment.ApprovedDigest);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { return false; }
        catch (Exception e) when (e is IOException or HttpRequestException) { return false; }
    }

    static async Task<HttpResponseMessage> SendHeadersAsync(HttpClient client,HttpRequestMessage request,CancellationToken cancellation)
    {
        var send=client.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,cancellation);
        try { return await send.WaitAsync(cancellation); }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // A fixture transport may ignore cancellation. Dispose any eventual
            // response without delaying settlement of the operator's turn.
            _=ReleaseLateResponse(send);
            throw;
        }
    }

    static async Task<ReadOnlyMemory<byte>?> ReadBoundedAsync(HttpContent content,CancellationToken cancellation)
    {
        if (content.Headers.ContentLength>MaxReplyBytes) return null;
        await using var body=await content.ReadAsStreamAsync(cancellation).WaitAsync(cancellation);
        byte[] bytes=new byte[MaxReplyBytes+1];
        int length=await body.ReadAtLeastAsync(bytes,bytes.Length,false,cancellation).AsTask().WaitAsync(cancellation);
        if (length>MaxReplyBytes) return null;
        return bytes.AsMemory(0,length);
    }

    static async Task ReleaseLateResponse(Task<HttpResponseMessage> send)
    {
        try { (await send).Dispose(); }
        catch (Exception e) when (e is not OutOfMemoryException) { /* Already settled; no raw transport details. */ }
    }

    TurnResult ReadReply(ReadOnlyMemory<byte> bytes,int outputBudget)
    {
        TurnResult Invalid()=>Stop(TurnStatus.Failed,"reply.invalid-terminal");
        try
        {
            using var doc=JsonDocument.Parse(bytes,new JsonDocumentOptions{MaxDepth=16,AllowDuplicateProperties=false});
            var root=doc.RootElement;
            if (root.GetProperty("model").GetString()!=Model || root.GetProperty("done").ValueKind!=JsonValueKind.True ||
                root.TryGetProperty("error",out _)) return Invalid();
            var message=root.GetProperty("message");
            if (message.GetProperty("role").GetString()!="assistant") return Invalid();
            if (message.TryGetProperty("tool_calls",out _)) return Stop(TurnStatus.Denied,"reply.tools-refused");
            long? Counter(string name)
            {
                if (!root.TryGetProperty(name,out var field)) return null;
                long count=field.GetInt64();
                return count is >=0 and <=Wire.MaxExactInteger ? count : throw new FormatException();
            }
            var input=Counter("prompt_eval_count");var output=Counter("eval_count");
            TokenUsage? usage=input!=null || output!=null?new(input,output):null;
            if (input>=enrollment.ContextTokens) return Stop(TurnStatus.Failed,"reply.context-truncated",usage);
            var reason=root.GetProperty("done_reason").GetString();
            if (reason=="length") return Stop(TurnStatus.Failed,"reply.output-truncated",usage);
            if (reason!="stop" || output>outputBudget) return Invalid();
            string? answer=message.GetProperty("content").GetString();
            if (string.IsNullOrWhiteSpace(answer) || Encoding.UTF8.GetByteCount(answer)>8192) return Invalid();
            if (containsCredential!(answer)) return Stop(TurnStatus.Denied,"reply.sensitive",usage);
            var result=new TurnResult(TurnStatus.Success,answer,usage,null,[]);
            result.Validate();return result;
        }
        catch(Exception e) when(e is JsonException or InvalidOperationException or FormatException or OverflowException or KeyNotFoundException or ContractException)
        {return Invalid();}
    }
}
