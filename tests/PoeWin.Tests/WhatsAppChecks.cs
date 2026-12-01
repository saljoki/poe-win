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
        check(WhatsApp.ScheduledExit(0)==1067,"a clean end of a scheduled chat asks Task Scheduler to restart it");
        check(WhatsApp.ScheduledExit(17)==17 && unchecked((uint)WhatsApp.ScheduledExit(0xc0000142))==0xc0000142,
            "a failed chat preserves the original process exit code for scheduler diagnostics");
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
