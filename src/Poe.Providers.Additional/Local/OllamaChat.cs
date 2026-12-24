using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Poe.Contracts;
using static Poe.Providers.Additional.LocalProvider;

namespace Poe.Providers.Additional;

internal sealed class OllamaChat(HttpMessageHandler transport, string model, string approvedDigest, int contextTokens,
    Func<string,bool> containsCredential,
    Func<bool> stillAuthorized, TimeProvider clock, Action<Guid,TimeSpan>? retryHint = null)
{
    static TurnResult Stop(TurnStatus status,string code,TokenUsage? usage=null)=>new(status,null,usage,code,[]);
    // True once the client may have transmitted the excerpt, even if no reply was received.
    internal bool MayHaveSubmitted { get; private set; }
    // The usage that stands even if the reply is withheld. A complete report releases what it leaves of the reservation,
    // which is the context window, so counts that are not final are kept only if they use all of it.
    internal TokenUsage? WithheldUsage { get; private set; }

    internal static TurnResult? Prepare(TurnRequest turn, int contextTokens, int templateReserve, int outputTokens,
        Func<TurnRequest,string> render, Func<string,bool> screen, out string prompt)
    {
        prompt = "";
        if (outputTokens is < 1 or > MaxOutputTokens) return Stop(TurnStatus.Denied,"turn.context-budget");
        try { prompt=render(turn); }
        catch (ContractException error) when (error.Code==ErrorCode.Denied) { return Stop(TurnStatus.Denied,"turn.sensitive"); }
        catch (ContractException error) when (error.Code==ErrorCode.TooLarge) { return Stop(TurnStatus.Denied,"turn.context-budget"); }
        if (string.IsNullOrWhiteSpace(prompt) || screen(prompt)) return Stop(TurnStatus.Denied,"turn.not-exportable");
        // Enroll only a tokenizer for which one token per UTF-8 byte bounds the prompt.
        // The installation supplies the separately verified template allowance.
        if ((long)Encoding.UTF8.GetByteCount(prompt)+templateReserve+outputTokens>contextTokens)
            return Stop(TurnStatus.Denied,"turn.context-budget");
        return null;
    }

    internal async Task<TurnResult> InvokeAsync(TurnRequest turn, int outputTokens, string prompt, CancellationToken cancellation)
    {
        var remaining=turn.DeadlineUtc-clock.GetUtcNow();
        if (cancellation.IsCancellationRequested) return Stop(TurnStatus.Cancelled,"turn.cancelled");
        if (remaining<=TimeSpan.Zero) return Stop(TurnStatus.TimedOut,"turn.timed-out");
        var maximum=TimeSpan.FromSeconds(RoomLimits.Pilot.TurnTimeoutSeconds);
        using var deadline=new CancellationTokenSource(remaining<maximum?remaining:maximum,clock);
        using var stop=CancellationTokenSource.CreateLinkedTokenSource(cancellation,deadline.Token);
        try
        {
            using var client=new HttpClient(transport,disposeHandler:false){Timeout=Timeout.InfiniteTimeSpan};
            bool pinned=await VerifyModelAsync(client,stop.Token);
            stop.Token.ThrowIfCancellationRequested();
            if (clock.GetUtcNow()>=turn.DeadlineUtc) return Stop(TurnStatus.TimedOut,"turn.timed-out");
            if (!stillAuthorized()) return Stop(TurnStatus.Denied,"local.grant-revoked");
            if (!pinned) return Stop(TurnStatus.Denied,"local.verify-model-inventory");
            using var request=new HttpRequestMessage(HttpMethod.Post,Endpoint){Content=JsonContent.Create(new {
                model=model,messages=new[]{new {role="user",content=prompt}},stream=false,truncate=false,shift=false,
                options=new {num_ctx=contextTokens,num_predict=outputTokens}
            })};
            MayHaveSubmitted = true;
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
            var result=bytes.HasValue ? ReadReply(bytes.Value,outputTokens) : Stop(TurnStatus.Failed,"reply.too-large");
            stop.Token.ThrowIfCancellationRequested();
            if (clock.GetUtcNow()>=turn.DeadlineUtc) return Stop(TurnStatus.TimedOut,"turn.timed-out",WithheldUsage);
            return result;
        }
        catch(OperationCanceledException) when(cancellation.IsCancellationRequested) {return Stop(TurnStatus.Cancelled,"turn.cancelled",WithheldUsage);}
        catch(OperationCanceledException) when(deadline.IsCancellationRequested) {return Stop(TurnStatus.TimedOut,"turn.timed-out",WithheldUsage);}
        catch(Exception e) when(e is IOException or HttpRequestException or OperationCanceledException)
        {return Stop(TurnStatus.Unknown,"turn.unknown-no-retry",WithheldUsage);}
    }

    async Task<bool> VerifyModelAsync(HttpClient client,CancellationToken cancellation)
    {
        try
        {
            using var request=new HttpRequestMessage(HttpMethod.Get,InventoryEndpoint);
            using var response=await SendHeadersAsync(client,request,cancellation);
            if (response.StatusCode!=HttpStatusCode.OK) return false;
            var bytes=await ReadBoundedAsync(response.Content,cancellation);
            return bytes.HasValue && OllamaInventory.Matches(bytes.Value,model,approvedDigest);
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
        TokenUsage? known=null;
        TurnResult Invalid()=>Stop(TurnStatus.Failed,"reply.invalid-terminal",known);
        try
        {
            using var doc=JsonDocument.Parse(bytes,new JsonDocumentOptions{MaxDepth=16,AllowDuplicateProperties=false});
            var root=doc.RootElement;
            bool counted=TryCounter(root,"prompt_eval_count",out var input) & TryCounter(root,"eval_count",out var output);
            TokenUsage? usage=input!=null || output!=null?new(input,output):null;
            known=WithheldUsage=(input??0)+(output??0)<contextTokens?null:usage;
            if (root.GetProperty("model").GetString()!=model || root.GetProperty("done").ValueKind!=JsonValueKind.True ||
                root.TryGetProperty("error",out _)) return Invalid();
            // The enrolled model finished, so its counts are final even if the reply is refused below.
            known=usage;
            var message=root.GetProperty("message");
            if (message.GetProperty("role").GetString()!="assistant") return Invalid();
            if (message.TryGetProperty("tool_calls",out _)) return Stop(TurnStatus.Denied,"reply.tools-refused",usage);
            if (!counted) return Invalid();
            if (input>=contextTokens) return Stop(TurnStatus.Failed,"reply.context-truncated",usage);
            var reason=root.GetProperty("done_reason").GetString();
            if (reason=="length") return Stop(TurnStatus.Failed,"reply.output-truncated",usage);
            if (reason!="stop" || output>outputBudget) return Invalid();
            string? answer=message.GetProperty("content").GetString();
            if (string.IsNullOrWhiteSpace(answer) || Encoding.UTF8.GetByteCount(answer)>8192) return Invalid();
            if (containsCredential(answer)) return Stop(TurnStatus.Denied,"reply.sensitive",usage);
            var result=new TurnResult(TurnStatus.Success,answer,usage,null,[]);
            result.Validate();return result;
        }
        catch(Exception e) when(e is JsonException or InvalidOperationException or FormatException or OverflowException or KeyNotFoundException or ContractException)
        {return Invalid();}
    }

    // An absent count is null. One that is present but unusable is false and also null.
    static bool TryCounter(JsonElement root,string name,out long? count)
    {
        count=null;
        if (!root.TryGetProperty(name,out var field)) return true;
        if (field.ValueKind!=JsonValueKind.Number || !field.TryGetInt64(out long value) || value is <0 or >Wire.MaxExactInteger) return false;
        count=value;return true;
    }
}
