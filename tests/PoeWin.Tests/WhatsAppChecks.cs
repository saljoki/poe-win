using System.Net;
using System.Text.Json;
using PoeWin;

internal static class WhatsAppChecks
{
    sealed class Sink(int status, string body) : HttpMessageHandler
    {
        public int Calls;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken token)
        {
            using var payload = JsonDocument.Parse(await r.Content!.ReadAsStringAsync(token));
            if (r.Method != HttpMethod.Post || r.RequestUri!.AbsoluteUri != "https://api.whatsapp.com/agent/v1/messages" ||
                r.Headers.Authorization?.Parameter != "fake-key" || payload.RootElement.GetProperty("to").GetString() != "user:1")
                throw new Exception("Unexpected route, credential, recipient or poll in notifier");
            Calls++;
            return new HttpResponseMessage(Calls==1?(HttpStatusCode)status:HttpStatusCode.OK) {Content=new StringContent(body)};
        }
    }
    internal static void Run(Action<bool,string> check)
    {
        int starts=0,stops=0;
        var elapsed=TimeSpan.Zero;
        var waits=new List<TimeSpan>();
        int outcome=WhatsApp.Supervise(()=>{
            starts++;
            if(starts==4) elapsed+=TimeSpan.FromMinutes(11);
            return starts==9?0xc0000142u:0u;
        },()=>elapsed,t=>{elapsed+=t;waits.Add(t);},()=>stops++);
        check(starts==9 && stops==1 && waits.Count==8 && waits.All(t=>t==TimeSpan.FromSeconds(30)) &&
            unchecked((uint)outcome)==0xc0000142u,"chat retries clean exits, resets its budget after a healthy session, and retains the final error code");
        starts=0;elapsed=TimeSpan.Zero;
        outcome=WhatsApp.Supervise(()=>{starts++;return 0;},()=>elapsed,t=>elapsed+=t,()=>{});
        check(starts==6 && outcome==1067 && WhatsApp.Health(null,1000,restartLimited:true)=="WhatsApp chat restart limit reached",
            "chat stops after five restarts in ten minutes and reports its exhausted budget");
        string dir=Directory.CreateTempSubdirectory("poe-chat-restart-").FullName;
        try
        {
            var receipt=Path.Combine(dir,"status.json");
            File.WriteAllText(receipt,"{\"creator\":\"user:1\",\"last_poll_at\":1000}");
            var marker=Path.Combine(dir,"restart.status");
            File.WriteAllBytes(marker,[0]);
            WhatsApp.SetRestartLimit(dir,true);
            check(WhatsApp.RestartLimited(dir) && WhatsApp.Status(dir)?.creator=="user:1","restart warning preserves the confirmed recipient");
            WhatsApp.SetRestartLimit(dir,false);
            check(!WhatsApp.RestartLimited(dir),"manual restart clears its old warning");
            File.Delete(marker);
            elapsed=TimeSpan.Zero;
            int code=WhatsApp.Supervise(()=>0xc0000142u,()=>elapsed,t=>elapsed+=t,()=>WhatsApp.SetRestartLimit(dir,true));
            check(unchecked((uint)code)==0xc0000142u && WhatsApp.Status(dir)?.creator=="user:1",
                "a failed advisory write preserves the native exit code and existing receipt");
        }
        finally {Directory.Delete(dir,true);}
        foreach (var (status,body,expected) in new[]{(429,"{}",2),(503,"{\"error\":{\"code\":131016}}",2),
            (500,"{}",1),(503,"{\"error\":{\"code\":999}}",1),(403,"{}",1)})
        {
            using var http=new Sink(status,body);
            bool sent=WhatsApp.Send("fake-key","user:1","Ready",http,()=>{});
            check(http.Calls==expected && sent==(expected==2),$"WhatsApp send retry policy for {status} {body}");
        }
        using var noRecipient=new Sink(200,"{}");
        check(!WhatsApp.Send("fake-key","user:1 x","Ready",noRecipient) && noRecipient.Calls==0,"WhatsApp requires a confirmed recipient");
        check(WhatsApp.Health(new("user:1",900,null),1000)==null && WhatsApp.Health(null,1000)=="WhatsApp poll stale" &&
            WhatsApp.Health(new(null,999,"untrusted content"),1000)==null,"WhatsApp health exports only fixed diagnostics");
    }
}
