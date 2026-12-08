using System.Net;
using System.Text;
using System.Text.Json;
using Poe.Contracts;
using Poe.Providers.Additional;

namespace AdditionalProviderFixtures;

internal static class InventoryChecks
{
    static HttpResponseMessage Reply(string text)=>new(HttpStatusCode.OK) {Content=new StringContent(text)};
    static readonly string Digest=new('a',64);
    static string Entry(string tag,string sha)=>JsonSerializer.Serialize(new{name=tag,model=tag,digest=sha});
    static string Inventory(params string[] rows)=>"{\"models\":["+string.Join(',',rows)+"]}";

    internal static async Task Run(Func<FakeTransport,LocalProvider> adapter,TurnRequest turn,FixtureClock clock,Action<bool,string> check)
    {
        const string tag="fixture-local:checked";
        const string terminal="""{"model":"fixture-local:checked","done":true,"done_reason":"stop","message":{"role":"assistant","content":"answer"}}""";
        var entry=Entry(tag,Digest);
        var listed=Inventory(Entry("fixture-other:tag",new string('c',64)),entry);
        var calls=new List<string>();
        using var sequenced=new FakeTransport((req,_)=>{
            calls.Add("chat");
            check(req.Method==HttpMethod.Post && req.RequestUri!.OriginalString=="http://127.0.0.1:11434/api/chat",
                "successful inventory check posts only to the fixed chat endpoint");
            return Task.FromResult(Reply(terminal));
        },(req,_)=>{
            calls.Add("inventory");
            check(req.RequestUri!.OriginalString=="http://127.0.0.1:11434/api/tags" && req.Method==HttpMethod.Get &&
                req.Content==null && !req.Headers.Any(),"inventory probe is a fixed loopback GET without prompt, credentials or other headers");
            return Task.FromResult(Reply(listed));
        });
        var provider=adapter(sequenced);
        check((await provider.InvokeAsync(turn,default)).Status==TurnStatus.Success,"correct current pin permits chat");
        listed=Inventory(Entry(tag,new string('b',64)));
        var changed=await provider.InvokeAsync(turn with{TurnId=Guid.NewGuid()},default);
        check(changed is {Status:TurnStatus.Denied,Answer:null,DiagnosticCode:"local.verify-model-inventory"} &&
            calls.SequenceEqual(["inventory","chat","inventory"]),"the next turn rechecks a replaced tag and sends no room content");

        async Task Refusal(string label,Func<HttpRequestMessage,CancellationToken,Task<HttpResponseMessage>> verify)
        {
            using var transport=new FakeTransport((_,_)=>throw new Exception(label+": unexpected chat"),verify);
            var result=await adapter(transport).InvokeAsync(turn,default);
            check(transport.Sends==1 && result is {Status:TurnStatus.Denied,Answer:null,DiagnosticCode:"local.verify-model-inventory"},label);
        }
        foreach(var (label,body) in new[]{
            ("missing tag",Inventory(Entry("another:tag",Digest))),("duplicate tag",Inventory(entry,entry)),
            ("case variant",Inventory(entry,Entry(tag.ToUpperInvariant(),Digest))),
            ("default registry alias",Inventory(entry,Entry("registry.ollama.ai/library/"+tag,Digest))),
            ("HTTPS alias with conflicting digest",Inventory(entry,Entry("https://registry.ollama.ai/library/"+tag,new string('b',64)))),
            ("HTTP alias with conflicting digest",Inventory(entry,Entry("http://registry.ollama.ai/library/"+tag,new string('b',64)))),
            ("URL with explicit port",Inventory(entry,Entry("https://registry.ollama.ai:443/library/"+tag,new string('b',64)))),
            ("URL in unrelated inventory entry",Inventory(entry,Entry("https://example.invalid/library/other:tag",Digest))),
            ("model/name mismatch",Inventory(entry.Replace("\"model\":\"fixture-local:checked\"","\"model\":\"other\""))),
            ("ambiguous digest",Inventory(entry.Insert(1,"\"digest\":\""+Digest+"\","))),
            ("malformed digest",Inventory(Entry(tag,new string('z',64)))),
            ("missing digest",Inventory("""{"name":"fixture-local:checked","model":"fixture-local:checked"}""")),
            ("remote host",Inventory(entry.Insert(1,"\"remote_host\":\"https://example.invalid\","))),
            ("remote model",Inventory(entry.Insert(1,"\"remote_model\":\"cloud-model\","))),
            ("malformed inventory","{\"models\":[}"),("announced oversized inventory",Inventory(entry).PadRight(LocalProvider.MaxReplyBytes+1))
        }) await Refusal(label+" denies without chat",(_,_)=>Task.FromResult(Reply(body)));

        await Refusal("inventory redirect never follows Location or sends chat",(_,_)=>{
            var response=new HttpResponseMessage(HttpStatusCode.Redirect);
            response.Headers.Location=new Uri("https://example.invalid/");
            return Task.FromResult(response);
        });
        await Refusal("inventory HTTP failure denies before chat",(_,_)=>Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable){Content=new StringContent(Inventory(entry))}));
        await Refusal("inventory transport failure denies before chat",(_,_)=>throw new HttpRequestException("private inventory failure"));
        await Refusal("invalid UTF-8 in unused inventory metadata denies before chat",(_,_)=>{
            var invalid=Encoding.UTF8.GetBytes(Inventory(entry).Insert(1,"\"metadata\":\"?\","));
            invalid[Array.IndexOf(invalid,(byte)'?')]=0xff;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new ByteArrayContent(invalid)});
        });

        foreach(int length in new[]{LocalProvider.MaxReplyBytes,LocalProvider.MaxReplyBytes+1})
        {
            using var transport=new FakeTransport((_,_)=>Task.FromResult(Reply(terminal)),(_,_)=>Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK){Content=new StreamContent(new UncountedStream(Encoding.UTF8.GetBytes(Inventory(entry).PadRight(length))))}));
            bool fits=length==LocalProvider.MaxReplyBytes;
            var result=await adapter(transport).InvokeAsync(turn,default);
            check(transport.Sends==(fits?2:1) && result.Status==(fits?TurnStatus.Success:TurnStatus.Denied),
                "inventory stream with no Content-Length bounded at "+length+" bytes");
        }
        foreach(bool timeout in new[]{false,true})
        {
            using var stop=new CancellationTokenSource();
            var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var late=new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var transport=new FakeTransport((_,_)=>throw new Exception("unexpected chat"),(_,_)=>{entered.SetResult();return late.Task;});
            var pending=adapter(transport).InvokeAsync(turn,stop.Token);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            if(timeout)clock.Expire!();else stop.Cancel();
            try
            {
                var result=await pending.WaitAsync(TimeSpan.FromSeconds(3));
                check(transport.Sends==1 && result.Status==(timeout?TurnStatus.TimedOut:TurnStatus.Cancelled),
                    "uncooperative inventory cannot delay "+(timeout?"deadline":"cancellation")+" or release the prompt");
            }
            finally { late.SetResult(Reply(Inventory(entry))); }
        }

        var before=clock.Now;
        try
        {
            using var transport=new FakeTransport((_,_)=>throw new Exception("unexpected chat"),(_,_)=>{
                clock.Now=turn.DeadlineUtc;
                return Task.FromResult(Reply(Inventory(entry)));
            });
            var late=await adapter(transport).InvokeAsync(turn,default);
            check(late.Status==TurnStatus.TimedOut && transport.Sends==1,"expired verified inventory never sends a prompt before the timer callback fires");
        }
        finally { clock.Now=before; }
    }
}
