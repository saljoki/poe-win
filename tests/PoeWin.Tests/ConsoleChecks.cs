using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Http;
using PoeWin;

static class ConsoleChecks
{
    public static void Run(string home)
    {
        string view=Path.Combine(home,"operator-view"),controls=Path.Combine(home,"operator-controls");
        Directory.CreateDirectory(view); Directory.CreateDirectory(controls);
        const string id="build-fixture-20261122-0100-1abc";
        File.WriteAllText(Path.Combine(view,"overview.json"),"{\"systemPaused\":false,\"current\":\""+id+"\",\"runs\":[],\"queue\":[]}");
        using var key=RSA.Create(2048);
        var req=new CertificateRequest("CN=operator",key,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection {new("1.3.6.1.5.5.7.3.2")},true));
        using var cert=req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1),DateTimeOffset.UtcNow.AddDays(1));
        var cfg=new ConsoleOptions("100.64.0.42",8443,"poe.test","",cert.GetCertHashString(HashAlgorithmName.SHA256));
        DefaultHttpContext Request(string path,string method="GET")
        {
            var ctx=new DefaultHttpContext(); ctx.Connection.ClientCertificate=cert;
            ctx.Connection.RemoteIpAddress=IPAddress.Parse("100.127.255.255"); ctx.Request.Host=new HostString("poe.test",8443);
            ctx.Request.Path=path;ctx.Request.Method=method;ctx.Response.Body=new MemoryStream();return ctx;
        }
        void Check(DefaultHttpContext ctx,int expected,string name)
        {
            OperatorConsole.Handle(ctx,home,cfg).GetAwaiter().GetResult();
            if (ctx.Response.StatusCode!=expected) throw new Exception(name+" returned "+ctx.Response.StatusCode);
            Console.WriteLine("PASS "+name);
        }
        var missing=Request("/");missing.Connection.ClientCertificate=null;Check(missing,403,"console denies missing client certificate");
        var wrong=Request("/");cfg=cfg with {OperatorCertificate=new string('a',64)};Check(wrong,403,"console rejects wrong pin");
        cfg=cfg with {OperatorCertificate=cert.GetCertHashString(HashAlgorithmName.SHA256)};
        var outside=Request("/");outside.Connection.RemoteIpAddress=IPAddress.Parse("100.128.0.0");Check(outside,403,"console rejects non-tailnet peer");
        var host=Request("/");host.Request.Host=new HostString("elsewhere.test",8443);Check(host,403,"console rejects unexpected Host");
        using var expired=req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-3),DateTimeOffset.UtcNow.AddDays(-1));
        if (OperatorConsole.Authorized(expired,expired.GetCertHashString(HashAlgorithmName.SHA256))) throw new Exception("Accepted expired client");
        var serverReq=new CertificateRequest("CN=server",key,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        serverReq.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection {new("1.3.6.1.5.5.7.3.1")},true));
        using var server=serverReq.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1),DateTimeOffset.UtcNow.AddDays(1));
        if (OperatorConsole.Authorized(server,server.GetCertHashString(HashAlgorithmName.SHA256))) throw new Exception("Accepted server-only cert");
        Console.WriteLine("PASS expired and wrong-EKU certificate rejection");
        Check(Request("/overview"),200,"authorized dashboard snapshot");
        Check(Request("/api/scorecard"),503,"scorecard reports an unpublished snapshot");
        var scoreState = Directory.CreateDirectory(Path.Combine(home,"state")).FullName;
        var scoreRows = Enumerable.Range(1,61).Select(n => System.Text.Json.JsonSerializer.Serialize(
            new { id = "score-" + n, job = "build", status = "ok", started = DateTimeOffset.Now.AddDays(-1), duration_s = 120, mode = "new" }));
        File.WriteAllLines(Path.Combine(scoreState,"ledger.jsonl"), scoreRows);
        new RunStore(scoreState).ExportOverview();
        var historical = Request("/api/scorecard"); historical.Request.QueryString = new QueryString("?days=2");
        Check(historical,200,"authenticated historical scorecard");
        historical.Response.Body.Position = 0;
        using (var score = System.Text.Json.JsonDocument.Parse(historical.Response.Body))
        {
            var data = score.RootElement;
            if (data.GetProperty("days").GetInt32()!=2 || data.GetProperty("nights").GetArrayLength()!=2 ||
                data.GetProperty("nights")[0].GetProperty("builds_ok").GetInt32()!=61 ||
                data.GetProperty("totals").GetProperty("median_build_minutes").GetDouble()!=2 ||
                data.GetProperty("totals").GetProperty("approve_rate_first_pass").ValueKind!=System.Text.Json.JsonValueKind.Null)
                throw new Exception("Scorecard did not preserve history beyond the recent runs drawer");
        }
        // Restore the active-run fixture for control tests after the coordinator export.
        File.WriteAllText(Path.Combine(view,"overview.json"),"{\"systemPaused\":false,\"current\":\""+id+"\",\"runs\":[],\"queue\":[]}");
        var locked = Request("/api/scorecard"); locked.Connection.ClientCertificate=null; Check(locked,403,"scorecard requires the pinned operator certificate");
        var css=Request("/console.css");Check(css,200,"dashboard stylesheet is served");
        if (!css.Response.Headers.ContentSecurityPolicy.ToString().Contains("style-src 'self'") || css.Response.Headers["Referrer-Policy"]!="no-referrer")
            throw new Exception("Missing CSP style-src or Referrer-Policy");
        Check(Request("/pause","POST"),403,"cross-origin or headerless control refused");
        DefaultHttpContext Post(string route)
        {
            var ctx=Request(route,"POST");ctx.Request.Headers.Origin="https://poe.test:8443";ctx.Request.Headers["X-Poe-Operator"]="1";return ctx;
        }
        var cross=Post("/pause");cross.Request.Headers.Origin="https://other.test";Check(cross,403,"foreign origin with correct control header refused");
        var header=Post("/pause");header.Request.Headers.Remove("X-Poe-Operator");Check(header,403,"same origin without control header refused");
        Check(Post("/pause"),204,"operator pauses jobs");
        if (!File.Exists(Path.Combine(controls,"PAUSE"))) throw new Exception("Pause not recorded");
        Check(Post("/resume"),204,"operator clears own pause");
        var state=Directory.CreateDirectory(Path.Combine(home,"state")).FullName;
        File.WriteAllText(Path.Combine(state,"hard-pause"),"operator");
        if (!new OperatorReports(state).Paused) throw new Exception("Remote resume cleared hard pause");
        Console.WriteLine("PASS dashboard resume preserves hard pause");
        var stale=Post("/cancel");stale.Request.QueryString=new QueryString("?id=stale");Check(stale,409,"stale run cannot be cancelled");
        var cancel=Post("/cancel");cancel.Request.QueryString=new QueryString("?id="+id);Check(cancel,204,"operator cancels displayed run");
        if (!File.Exists(Path.Combine(controls,"cancel-"+id))) throw new Exception("Cancellation not recorded");
        string planId=new string('c',64);
        File.WriteAllText(Path.Combine(view,"overview.json"),"{\"systemPaused\":false,\"current\":null,\"runs\":[],\"queue\":[{\"spec\":\"specs/a.md\",\"state\":\"awaiting_plan\",\"plan\":{\"id\":\""+planId+"\",\"text\":\"p\"}}]}");
        var unseen=Post("/approve-plan");unseen.Request.QueryString=new QueryString("?id="+new string('d',64));Check(unseen,409,"unseen plan cannot be approved");
        var bad=Post("/reject-plan");bad.Request.QueryString=new QueryString("?id=..%5Cstate");Check(bad,409,"malformed plan id refused");
        var noHeader=Post("/approve-plan");noHeader.Request.Headers.Remove("X-Poe-Operator");noHeader.Request.QueryString=new QueryString("?id="+planId);
        Check(noHeader,403,"plan approval requires the control header");
        var approve=Post("/approve-plan");approve.Request.QueryString=new QueryString("?id="+planId);Check(approve,204,"operator approves displayed plan");
        var bare=Post("/reject-plan");bare.Request.QueryString=new QueryString("?id="+planId);Check(bare,400,"requesting plan changes needs a note");
        var hidden=Post("/reject-plan");hidden.Request.QueryString=new QueryString("?id="+planId);
        hidden.Request.Body=new MemoryStream(System.Text.Encoding.UTF8.GetBytes("{\"note\":\"a\u202Eb\"}"));Check(hidden,400,"a note with hidden characters is refused");
        var reject=Post("/reject-plan");reject.Request.QueryString=new QueryString("?id="+planId);
        reject.Request.Body=new MemoryStream(System.Text.Encoding.UTF8.GetBytes("{\"note\":\"Split it in two\"}"));Check(reject,204,"operator requests plan changes with a note");
        if (File.ReadAllText(Path.Combine(controls,"reject-plan-"+planId))!="Split it in two") throw new Exception("Note not recorded");
        if (!File.Exists(Path.Combine(controls,"approve-plan-"+planId)) || !File.Exists(Path.Combine(controls,"reject-plan-"+planId)))
            throw new Exception("Plan decision not recorded");
        Check(Request("/state/worker.dpapi"),404,"console exposes only explicit resources");
    }
}
