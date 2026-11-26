using System.Net;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace PoeWin;

public sealed record ConsoleOptions(string Address,int Port,string DnsName,string ServerCertificate,string OperatorCertificate);

public static class OperatorConsole
{
    public static bool Tailnet(IPAddress address)
    {
        byte[] bytes=address.GetAddressBytes();
        return bytes.Length==4 && bytes[0]==100 && (bytes[1]&192)==64;
    }

    public static bool Authorized(X509Certificate2? cert,string pin)
    {
        if (cert==null || !Regex.IsMatch(pin,@"\A[0-9a-fA-F]{64}\z") ||
            cert.NotBefore.ToUniversalTime()>DateTime.UtcNow || cert.NotAfter.ToUniversalTime()<DateTime.UtcNow) return false;
        return CryptographicOperations.FixedTimeEquals(cert.GetCertHash(HashAlgorithmName.SHA256),Convert.FromHexString(pin)) &&
            cert.Extensions.OfType<X509EnhancedKeyUsageExtension>().Any(ext=>ext.EnhancedKeyUsages.Cast<Oid>().Any(o=>o.Value=="1.3.6.1.5.5.7.3.2"));
    }

    public static void Serve(string home)
    {
        string view=Path.Combine(home,"operator-view");
        var cfg=JsonSerializer.Deserialize<ConsoleOptions>(File.ReadAllText(Path.Combine(view,"console.json")))!;
        var ip=IPAddress.Parse(cfg.Address);
        if (!Tailnet(ip) || cfg.Port is <1024 or >65535 || Uri.CheckHostName(cfg.DnsName)!=UriHostNameType.Dns ||
            !Regex.IsMatch(cfg.ServerCertificate,@"\A[a-fA-F0-9]{64}\z") || !Regex.IsMatch(cfg.OperatorCertificate,@"\A[a-fA-F0-9]{64}\z"))
            throw new InvalidDataException("Invalid tailnet endpoint or certificate pin");
        using var store=new X509Store(StoreName.My,StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadOnly);
        using var cert=store.Certificates.Cast<X509Certificate2>().Single(c=>
            c.HasPrivateKey && c.GetCertHashString(HashAlgorithmName.SHA256).Equals(cfg.ServerCertificate,StringComparison.OrdinalIgnoreCase) &&
            c.NotBefore.ToUniversalTime()<=DateTime.UtcNow && c.NotAfter.ToUniversalTime()>DateTime.UtcNow);
        var builder=WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args=[],ContentRootPath=view });
        builder.Configuration.Sources.Clear();
        builder.WebHost.ConfigureKestrel(k=>
        {
            k.AddServerHeader=false; k.Limits.MaxRequestBodySize=MaxNoteBytes;
            k.Listen(ip,cfg.Port,l=>l.UseHttps(new HttpsConnectionAdapterOptions {
                ServerCertificate=cert,ClientCertificateMode=ClientCertificateMode.RequireCertificate,
                SslProtocols=SslProtocols.Tls12|SslProtocols.Tls13,
                ClientCertificateValidation=(peer,_,_)=>Authorized(peer,cfg.OperatorCertificate)
            }));
        });
        var app=builder.Build();
        app.Run(ctx=>Handle(ctx,home,cfg));
        app.Run();
    }

    internal static async Task Handle(HttpContext ctx,string home,ConsoleOptions cfg)
    {
        string view=Path.Combine(home,"operator-view");
        string authority=$"{cfg.DnsName}:{cfg.Port}";
        ctx.Response.Headers.CacheControl="no-store";
        ctx.Response.Headers["X-Frame-Options"]="DENY";
        ctx.Response.Headers["X-Content-Type-Options"]="nosniff";
        ctx.Response.Headers["Content-Security-Policy"]="default-src 'none'; script-src 'self'; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
        if (ctx.Connection.RemoteIpAddress==null || !Tailnet(ctx.Connection.RemoteIpAddress) ||
            !string.Equals(ctx.Request.Host.Value,authority,StringComparison.OrdinalIgnoreCase) ||
            !Authorized(ctx.Connection.ClientCertificate,cfg.OperatorCertificate))
        { ctx.Response.StatusCode=403; return; }
        string path=ctx.Request.Path.Value ?? "/";
        if (HttpMethods.IsGet(ctx.Request.Method))
        {
            switch (path)
            {
                case "/":
                    ctx.Response.ContentType="text/html; charset=utf-8";
                    await ctx.Response.WriteAsync(Page); return;
                case "/console.js":
                    ctx.Response.ContentType="text/javascript; charset=utf-8"; await ctx.Response.WriteAsync(Script); return;
                case "/overview":
                    using (var snapshot=ReadView(view))
                    {
                        var data=System.Text.Json.Nodes.JsonNode.Parse(snapshot)!.AsObject();
                        data["paused"]=data["systemPaused"]!.GetValue<bool>() || Present(Path.Combine(home,"operator-controls","PAUSE"));
                        ctx.Response.ContentType="application/json"; await ctx.Response.WriteAsync(data.ToJsonString());
                    }
                    return;
            }
        }
        if (HttpMethods.IsPost(ctx.Request.Method) && path is "/pause" or "/resume" or "/cancel" or "/approve-plan" or "/reject-plan")
        {
            if (ctx.Request.Headers.Origin.ToString()!="https://"+authority || ctx.Request.Headers["X-Poe-Operator"].ToString()!="1")
            { ctx.Response.StatusCode=403; return; }
            try
            {
                string? run=null, note=null;
                if (path=="/cancel")
                {
                    using var input=ReadView(view);
                    using var snapshot=JsonDocument.Parse(input);
                    run=snapshot.RootElement.GetProperty("current").GetString();
                    if (run==null || ctx.Request.Query["id"].ToString()!=run) { ctx.Response.StatusCode=409; return; }
                }
                else if (path is "/approve-plan" or "/reject-plan")
                {
                    // Only a plan digest currently displayed as awaiting approval can be decided.
                    string id=ctx.Request.Query["id"].ToString();
                    using var input=ReadView(view);
                    using var snapshot=JsonDocument.Parse(input);
                    bool shown=snapshot.RootElement.TryGetProperty("queue",out var queue) && queue.ValueKind==JsonValueKind.Array &&
                        queue.EnumerateArray().Any(q=>q.TryGetProperty("state",out var st) && st.GetString()=="awaiting_plan" &&
                            q.TryGetProperty("plan",out var plan) && plan.ValueKind==JsonValueKind.Object &&
                            plan.TryGetProperty("id",out var pid) && pid.ValueKind==JsonValueKind.String && pid.GetString()==id);
                    if (!ValidPlan(id) || !shown) { ctx.Response.StatusCode=409; return; }
                    run=id;
                    if (path=="/reject-plan")
                    {
                        note=await ReadNote(ctx);
                        if (note==null) { ctx.Response.StatusCode=400; return; }
                    }
                }
                Control(home,path,run,note);
                ctx.Response.StatusCode=204;
            }
            catch (IOException) { ctx.Response.StatusCode=409; }
            return;
        }
        ctx.Response.StatusCode=404;
    }

    static FileStream ReadView(string view) => new(Path.Combine(view,"overview.json"),FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete);
    internal static bool Present(string file)
    {
        try { _=File.GetAttributes(file); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }
    public const int MaxNoteBytes=16*1024, MaxNote=4000;
    // A request-changes note: JSON {"note": "..."}, 1..4000 visible characters (Linux §10 decision body).
    static async Task<string?> ReadNote(HttpContext ctx)
    {
        try
        {
            using var doc=await JsonDocument.ParseAsync(ctx.Request.Body);
            if (doc.RootElement.ValueKind!=JsonValueKind.Object || !doc.RootElement.TryGetProperty("note",out var n) || n.ValueKind!=JsonValueKind.String) return null;
            return ValidNote(n.GetString()) ? n.GetString() : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or InvalidOperationException or Microsoft.AspNetCore.Http.BadHttpRequestException) { return null; }
    }
    public static bool ValidNote(string? note) =>
        note!=null && note.Trim().Length is > 0 and <= MaxNote && WellFormed(note) && Pipeline.PlanTextSafe(note.Replace("\r\n","\n"));
    static bool WellFormed(string s)
    {
        for (int i=0;i<s.Length;i++)
        {
            if (char.IsHighSurrogate(s[i]) && i+1<s.Length && char.IsLowSurrogate(s[i+1])) { i++; continue; }
            if (char.IsSurrogate(s[i])) return false;
        }
        return true;
    }
    public static bool ValidPlan(string? id) => id!=null && Regex.IsMatch(id,@"\A[0-9a-f]{64}\z");
    public static bool ValidRun(string? id) => id!=null && Regex.IsMatch(id,@"\A(?:build|review|plan)-[a-z0-9-]+-[0-9]{8}-[0-9]{4}-[a-z0-9]{4}\z");
    public static void Control(string home,string path,string? run=null,string? note=null)
    {
        string controls=Path.Combine(home,"operator-controls");
        string pause=Path.Combine(controls,"PAUSE");
        switch (path)
        {
            case "/pause": using (File.Open(pause,FileMode.OpenOrCreate,FileAccess.Write,FileShare.Read)) { } break;
            case "/resume": File.Delete(pause); break;
            case "/cancel" when ValidRun(run):
                using (File.Open(Path.Combine(controls,"cancel-"+run),FileMode.OpenOrCreate,FileAccess.Write,FileShare.Read)) { } break;
            case "/approve-plan" when ValidPlan(run):
                using (File.Open(Path.Combine(controls,"approve-plan-"+run),FileMode.OpenOrCreate,FileAccess.Write,FileShare.Read|FileShare.Delete)) { } break;
            case "/reject-plan" when ValidPlan(run) && ValidNote(note):
                // Written whole, then renamed, so the coordinator never sees a marker without its note.
                string temp=Path.Combine(controls,".tmp-"+Guid.NewGuid().ToString("N"));
                File.WriteAllBytes(temp,ProjectFiles.Utf8.GetBytes(note!));
                File.Move(temp,Path.Combine(controls,"reject-plan-"+run),true); break;
            default: throw new InvalidDataException("Unknown operator control or invalid run ID");
        }
    }
    const string Page="""
    <!doctype html><html lang="en"><meta charset="utf-8"><meta name="viewport" content="width=device-width">
    <title>Poe operator console</title><h1>Poe operator console</h1>
    <p id="status" role="status"></p><button id="pause">Pause</button> <button id="resume">Resume dashboard pause</button>
    <button id="cancel" disabled>Cancel current run</button>
    <h2>Plans awaiting approval</h2><div id="plans"><p>None</p></div>
    <h2>Queue</h2><ul id="queue"></ul><h2>Recent runs</h2><ul id="runs"></ul>
    <script src="/console.js" defer></script></html>
    """;
    const string Script="""
    const el=id=>document.getElementById(id);
    let current=null;
    function list(id, lines) { el(id).replaceChildren(...lines.map(line=>{const item=document.createElement('li');item.textContent=line;return item;})); }
    async function refresh(){
      try {
        const r=await fetch('/overview',{cache:'no-store'}); if(!r.ok)throw Error('Overview unavailable');
        const v=await r.json();current=v.current;el('cancel').disabled=!current;
        el('status').textContent=(v.paused?'Paused':'Running')+' · '+(current||'Idle')+' · Updated '+v.updated;
        list('queue',v.queue.map(x=>x.spec+' — '+x.state));list('runs',v.runs.map(x=>x.id+' — '+x.status+' — '+x.summary));
        plans(v.queue.filter(x=>x.state==='awaiting_plan'&&x.plan));
      } catch(e){el('status').textContent=e.message;el('cancel').disabled=true;}
    }
    function plans(items){
      const shown=items.map(x=>x.plan.id).join(','); if(el('plans').dataset.shown===shown)return; el('plans').dataset.shown=shown;
      if(!items.length){const p=document.createElement('p');p.textContent='None';el('plans').replaceChildren(p);return;}
      el('plans').replaceChildren(...items.map(x=>{
        const box=document.createElement('section'),h=document.createElement('h3'),pre=document.createElement('pre');
        h.textContent=x.spec;pre.textContent=x.plan.text;pre.style.whiteSpace='pre-wrap';
        const note=document.createElement('textarea');note.maxLength=4000;note.rows=3;note.placeholder='What should change? (required to request changes)';
        const buttons=['approve','reject'].map(kind=>{const b=document.createElement('button');
          b.textContent=kind==='approve'?'Approve plan':'Request changes';
          b.onclick=async()=>{
            if(kind==='reject'&&!note.value.trim()){el('status').textContent='Write what should change first';return;}
            const init={method:'POST',headers:{'X-Poe-Operator':'1'}};
            if(kind==='reject'){init.headers['Content-Type']='application/json';init.body=JSON.stringify({note:note.value});}
            const r=await fetch('/'+kind+'-plan?id='+encodeURIComponent(x.plan.id),init);
            el('status').textContent=r.ok?'Plan decision recorded; applied on the next run':'Request refused ('+r.status+')';};return b;});
        box.append(h,pre,note,...buttons);return box;}));
    }
    for(const id of ['pause','resume','cancel']) el(id).onclick=async()=>{
      const path='/'+id+(id==='cancel'?'?id='+encodeURIComponent(current):'');
      const r=await fetch(path,{method:'POST',headers:{'X-Poe-Operator':'1'}});
      el('status').textContent=r.ok?'Request recorded':'Request refused ('+r.status+')';
    };
    refresh();setInterval(refresh,10000);
    """;
}
