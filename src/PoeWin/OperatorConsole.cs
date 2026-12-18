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
        ctx.Response.Headers["Referrer-Policy"]="no-referrer";
        ctx.Response.Headers["Content-Security-Policy"]="default-src 'none'; script-src 'self'; style-src 'self'; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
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
                case "/console.css":
                    ctx.Response.ContentType="text/css; charset=utf-8"; await ctx.Response.WriteAsync(Css); return;
                case "/console.js":
                    ctx.Response.ContentType="text/javascript; charset=utf-8"; await ctx.Response.WriteAsync(Script); return;
                case "/api/scorecard":
                    try
                    {
                        using var input = OperatorFile.OpenRead(Path.Combine(view, "scorecard.json"), FileShare.Read | FileShare.Delete);
                        var history = JsonSerializer.Deserialize<Scorecard>(input, Scorecard.Json);
                        if (history is not { Nights.Length: Scorecard.MaxDays, Totals.Length: Scorecard.MaxDays })
                            throw new InvalidDataException("Incomplete scorecard");
                        int days = Scorecard.Days(ctx.Request.Query["days"].ToString());
                        ctx.Response.ContentType = "application/json";
                        await ctx.Response.WriteAsync(JsonSerializer.Serialize(history.Window(days), Scorecard.Json));
                    }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
                    { ctx.Response.StatusCode = 503; }
                    return;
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
    <!doctype html><html lang="en"><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
    <title>Poe operator console</title><link rel="stylesheet" href="/console.css">
    <header><h1>Poe</h1><p id="status" role="status">Loading…</p><p id="pausereason" hidden></p>
    <div class="actions"><button id="pause">Pause</button> <button id="resume">Resume dashboard pause</button>
    <button id="cancel" disabled>Cancel current run</button></div></header>
    <nav><a href="#overview">Overview</a><a href="#pipeline">Pipeline</a><a href="#runs">Runs</a><a href="#scorecard">Scorecard</a><a href="#health">Health</a></nav>
    <main>
    <section id="overview"><h2 tabindex="-1">Needs you</h2><ul id="needs"></ul><h2 id="plans-title" tabindex="-1">Plans awaiting approval</h2><p id="decision" role="status"></p><div id="plans"></div>
      <h2>Health</h2><div id="strip" class="strip"></div><h2>Scheduled tasks</h2><ul id="schedule"></ul></section>
    <section id="pipeline"><h2 tabindex="-1">Pipeline</h2><div id="board" class="board"></div></section>
    <section id="runs"><h2>Recent runs</h2><label>Repository <select id="runrepo"><option value="">All repositories</option></select></label><div class="scroll"><table><thead><tr><th>Run</th><th>Repository</th><th>Status</th><th>Summary</th><th>Diff</th><th>PR</th></tr></thead><tbody id="runrows"></tbody></table></div></section>
    <dialog id="runlog" aria-labelledby="runname"><form method="dialog"><button autofocus>Close</button></form>
      <h2 id="runname"></h2><h3>Coordinator log</h3><ol id="runevents"></ol></dialog>
    <section id="scorecard"><h2>Last 14 days</h2><dl id="totals" class="metrics"></dl>
      <h3>Nightly builds</h3><div id="bars" class="bars" aria-hidden="true"></div>
      <p class="muted"><span class="ok">Passed</span> · <span class="bad">Failed</span></p>
      <details><summary>Nightly breakdown</summary><div class="scroll"><table><thead><tr><th>Date</th><th>Passed</th><th>Failed</th>
        <th>Reviews</th><th>PRs opened</th></tr></thead><tbody id="nightrows"></tbody></table></div></details></section>
    <section id="health"><h2>Health details</h2><dl id="healthlist"></dl></section>
    </main><script src="/console.js" defer></script></html>
    """;
    const string Css="""
    :root{--bg:#171717;--panel:#2C2C2A;--line:#5F5E5A;--text:#D3D1C7;--muted:#9C9A92;--purple:#AFA9EC;--teal:#5DCAA5;--coral:#F0997B;--gray:#B4B2A9}
    *{box-sizing:border-box}body{margin:0;background:var(--bg);color:var(--text);font:15px/1.45 'Anthropic Sans',Inter,system-ui,sans-serif}
    header,main,nav{padding:0 14px}header{padding-top:10px}h1{margin:0;color:#CECBF6;font-size:22px}h2{color:#9FE1CB;font-size:16px;margin:18px 0 8px}
    h3{font-size:14px;margin:6px 0}nav{display:flex;gap:14px;overflow-x:auto;border-bottom:1px solid var(--line);padding-bottom:8px;margin-top:8px}
    a{color:var(--purple)}button{background:var(--panel);color:var(--text);border:1px solid var(--line);border-radius:8px;padding:6px 10px;font:inherit}
    button:disabled{opacity:.5}textarea{width:100%;background:var(--bg);color:var(--text);border:1px solid var(--line);border-radius:6px;font:inherit}
    .actions{margin:8px 0;display:flex;flex-wrap:wrap;gap:6px}.muted{color:var(--muted)}
    .strip{display:flex;flex-wrap:wrap;gap:6px}.pill{background:var(--panel);border:1px solid var(--line);border-radius:999px;padding:2px 10px;font-size:13px}
    .ok{color:var(--teal)}.bad{color:var(--coral)}.board{display:grid;grid-template-columns:repeat(auto-fill,minmax(210px,1fr));gap:10px}
    .col,.card,section.plan{background:var(--panel);border:1px solid var(--line);border-radius:10px;padding:8px}.card{background:var(--bg);margin-top:6px;font-size:13px}
    pre{white-space:pre-wrap;background:var(--bg);border:1px solid var(--line);border-radius:6px;padding:8px;max-height:50vh;overflow:auto}
    .scroll{overflow-x:auto}table{border-collapse:collapse;width:100%;font-size:13px}td,th{border-bottom:1px solid var(--line);padding:4px 6px;text-align:left;vertical-align:top}
    #runlog{background:var(--panel);color:var(--text);border:1px solid var(--line);border-radius:8px;max-width:min(90vw,42rem)}
    #runlog::backdrop{background:rgb(0 0 0 / 65%)}#runlog form{float:right}#runevents li{margin:.5rem 0}
    .bars{display:flex;align-items:flex-end;gap:4px;height:120px;border-bottom:1px solid var(--line)}.bar{flex:1;display:flex;flex-direction:column-reverse;height:100%}
    dl.metrics{display:grid;grid-template-columns:repeat(auto-fit,minmax(125px,1fr));gap:8px}.metrics div{padding:8px;background:var(--panel);border-radius:8px}.metrics dd{margin:3px 0;font-size:18px}
    #pausereason,li,.card,td,dd,h3{overflow-wrap:anywhere}.stale{color:var(--coral);font-weight:600}
    @media (max-width:560px){dl{grid-template-columns:1fr}dt{margin-top:6px}}
    .seg-ok{background:var(--teal)}.seg-fail{background:var(--coral)}dl{display:grid;grid-template-columns:max-content 1fr;gap:4px 12px}dt{color:var(--muted)}
    """;
    const string Script="""
    const el=id=>document.getElementById(id);
    const make=(tag,text,cls)=>{const n=document.createElement(tag);if(text!=null)n.textContent=String(text);if(cls)n.className=cls;return n;};
    const gh=u=>typeof u==='string'&&/^https:\/\/github\.com\/[A-Za-z0-9_.-]+\/[A-Za-z0-9_.-]+\/pull\/[0-9]+$/.test(u);
    const link=u=>{if(!gh(u))return make('span','');const a=make('a','#'+u.split('/').pop());a.href=u;a.rel='noreferrer';a.target='_blank';return a;};
    let current=null;
    const LABELS={ready:'Ready',awaiting_plan:'Plan review',building:'Building',review:'Review',revise:'Revise',awaiting_human:'Awaiting you',failed:'Failed',held:'Held',done:'Done',closed:'Closed',withdrawn:'Withdrawn'};
    function queueView(id,items){
      const host=el(id),active=document.activeElement;
      const href=host.contains(active)?active.href:null;
      if(host.childNodes.length===items.length&&items.every((node,i)=>node.isEqualNode(host.childNodes[i])))return;
      host.replaceChildren(...items);
      if(href)([...host.querySelectorAll('a')].find(a=>a.href===href)||host.previousElementSibling).focus();
    }
    function needs(q){
      const items=q.filter(x=>['awaiting_human','failed','held','awaiting_plan'].includes(x.state)).map(x=>{
        const li=make('li');li.append(make('span',(LABELS[x.state]||x.state)+' · '+(x.repo?x.repo+' · ':'')+x.spec+' '),link(x.pr));return li;});
      queueView('needs',items.length?items:[make('li','Nothing here','muted')]);
    }
    function unavailableQueue(){
      queueView('needs',[make('li','Queue unavailable','stale')]);
      queueView('board',[make('p','Queue unavailable','stale')]);
    }
    function board(q){const week=Date.now()-7*864e5;queueView('board',Object.keys(LABELS).map(state=>{
      const items=q.filter(x=>x.state===state&&(!['done','closed','withdrawn'].includes(state)||Date.parse(x.updated)>week));
      const col=make('div',null,'col');col.append(make('h3',LABELS[state]+' ('+items.length+')'+(['done','closed','withdrawn'].includes(state)?' · last 7 days':'')));
      for(const x of items){const c=make('div',null,'card');c.append(make('div',(x.repo?x.repo+' · ':'')+x.spec),make('div','attempts '+x.attempts+(x.verdict?' · '+x.verdict:''),'muted'),link(x.pr));col.append(c);}
      return col;}));}
    function runButton(id){
      const cell=make('td'),button=make('button',id);button.type='button';button.setAttribute('aria-haspopup','dialog');
      button.dataset.runId=id;
      button.onclick=()=>{
        const x=latestRuns.find(run=>run.id===id);
        if(!x)return;
        el('runname').textContent=id;
        const events=Array.isArray(x.events)?x.events:[];
        el('runevents').replaceChildren(...(events.length?events.map(e=>{
          const line=make('li'),time=make('time',new Date(e.at).toLocaleString());time.dateTime=e.at;
          line.append(time,document.createTextNode(' — '+e.message));return line;
        }):[make('li','No coordinator events were recorded for this run.')]));
        el('runlog').showModal();
      };
      cell.append(button);return cell;
    }
    let latestRuns=[];
    function focusRun(id){
      const button=[...el('runrows').querySelectorAll('button[data-run-id]')].find(b=>b.dataset.runId===id);
      (button||el('runrepo')).focus({preventScroll:!!button});
    }
    function runs(r){latestRuns=r;const select=el('runrepo'),selected=select.value;
      const rows=el('runrows'),active=document.activeElement;
      const focusedRow=rows.contains(active)?active.closest('tr'):null;
      const names=[...new Set(r.map(x=>x.repo).filter(Boolean))].sort();
      const option=(name,value)=>{const o=make('option',name);o.value=value;return o;};
      select.replaceChildren(option('All repositories',''),...names.map(n=>option(n,n)));
      if(names.includes(selected))select.value=selected;
      // Keep controls mounted across polls. Insert new rows around the focused row.
      const existing=new Map([...rows.children].map(row=>[row.dataset.id,row]));
      const visible=r.filter(x=>!select.value||x.repo===select.value);
      const wanted=new Set(visible.map(x=>x.id));
      for(const [id,row] of existing)if(!wanted.has(id))row.remove();
      let next=rows.firstElementChild;
      for(const x of visible){
        let tr=existing.get(x.id);
        if(!tr){
          tr=make('tr');tr.dataset.id=x.id;
          tr.append(runButton(x.id),...Array.from({length:5},()=>make('td')));
        }
        const [,repo,status,summary,diff,pr]=tr.cells;
        repo.textContent=x.repo||'—';
        status.textContent=x.status+(x.verdict?' · '+x.verdict:'');
        status.className=x.status==='ok'?'ok':x.status==='fail'?'bad':'';
        summary.textContent=x.summary||'';
        diff.textContent=x.diff&&Number.isFinite(x.diff.insertions)&&Number.isFinite(x.diff.deletions)?('+'+x.diff.insertions+' −'+x.diff.deletions):'';
        if(pr.firstChild?.href!==(gh(x.pr)?x.pr:undefined))pr.replaceChildren(link(x.pr));
        if(tr!==next)rows.insertBefore(tr,next);
        next=tr.nextElementSibling;
      }
      if(focusedRow&&active!==document.activeElement){
        const target=active.tagName==='A'&&focusedRow.isConnected&&focusedRow.querySelector('a');
        if(target)target.focus();else focusRun(focusedRow.dataset.id);
      }
    }
    el('runrepo').onchange=()=>runs(latestRuns);
    el('runlog').addEventListener('close',()=>{
      const active=document.activeElement;
      if(active===document.body||el('runlog').contains(active))focusRun(el('runname').textContent);
    });
    function scorecard(v){const n=v.scorecard||[],t=v.scorecard_totals||{};const max=Math.max(1,...n.map(x=>x.builds_ok+x.builds_fail));
      el('bars').replaceChildren(...n.map(x=>{const b=make('div',null,'bar');b.setAttribute('aria-label',x.date+': '+x.builds_ok+' ok, '+x.builds_fail+' failed');b.title=x.date+': '+x.builds_ok+' ok, '+x.builds_fail+' failed, '+x.reviews+' reviews';
        for(const [k,c] of [['builds_ok','seg-ok'],['builds_fail','seg-fail']]){const s=make('div',null,c);s.style.height=(100*x[k]/max)+'%';b.append(s);}return b;}));
      const percent=x=>Number.isFinite(x)?new Intl.NumberFormat(undefined,{style:'percent',maximumFractionDigits:1}).format(x):null;
      const metrics=[['Build success',percent(t.build_success_rate)??(t.build_success_rate===null?'No completed builds':'Unavailable')],['Review approval',percent(t.approve_rate_first_pass)??(t.approve_rate_first_pass===null?'No decisions':'Unavailable')],
        ['Auto-revisions',t.auto_revisions??'Unavailable'],['PRs merged',t.prs_merged??'Unavailable'],
        ['Median successful build',Number.isFinite(t.median_build_minutes)?new Intl.NumberFormat(undefined,{maximumFractionDigits:2}).format(t.median_build_minutes)+' min':t.median_build_minutes===null?'No durations':'Unavailable']];
      el('totals').replaceChildren(...metrics.map(([label,value])=>{const group=make('div');group.append(make('dt',label),make('dd',value));return group;}));
      el('nightrows').replaceChildren(...[...n].reverse().map(x=>{const tr=make('tr');tr.append(make('th',x.date),...['builds_ok','builds_fail','reviews','prs_opened'].map(k=>make('td',x[k]??'—')));return tr;}));}
    function health(h){const pills=[];const dl=[];
      const tasks=Array.isArray(h?.schedule)?h.schedule:null;
      const when=x=>new Date(x).toLocaleString();
      el('schedule').replaceChildren(...(tasks?.length?tasks.map(task=>make('li',task.name+' · '+
        (!task.enabled?'Disabled':task.next?'Next '+when(task.next):'No scheduled time')+
        (task.last?' · Last '+when(task.last):''))):[make('li',tasks?'No scheduled tasks':'Schedule unavailable')]));
      if(!h){el('strip').replaceChildren(make('span','No health report yet','pill'));el('healthlist').replaceChildren();return;}
      for(const [k,v] of Object.entries(h.net||{}))pills.push(make('span',k,'pill '+(v?'ok':'bad')));
      if(h.power)pills.push(make('span',(h.power.ac_online?'AC':'Battery')+(h.power.battery_pct!=null?' '+h.power.battery_pct+'%':''),'pill '+(h.power.ac_online?'ok':'bad')));
      if(h.disk)pills.push(make('span',h.disk.free_gb+' GB free','pill '+(h.disk.free_gb<10?'bad':'')));
      for(const [k,v] of Object.entries(h.auth||{}))pills.push(make('span',k+' '+v,'pill '+(v==='ok'?'ok':'bad')));
      for(const [k,v] of Object.entries(h.limits||{}))if(v)pills.push(make('span',k.replace('_until','')+' limited until '+v,'pill bad'));
      for(const [repo,row] of Object.entries(h.live||{}))pills.push(make('span',repo+' live: '+row.state,'pill '+(row.state==='running'?'ok':'bad')));
      if(h.issue)pills.push(make('span',h.issue,'pill bad'));
      el('strip').replaceChildren(...pills);
      for(const [k,v] of Object.entries(h)){dl.push(make('dt',k),make('dd',typeof v==='object'?JSON.stringify(v):v));}
      el('healthlist').replaceChildren(...dl);}
    let refreshVersion=0,appliedRefreshVersion=0;
    async function refresh(){
      if(document.visibilityState==='hidden')return;
      const version=++refreshVersion;
      try {
        const r=await fetch('/overview',{cache:'no-store'}); if(!r.ok)throw Error('Overview unavailable ('+r.status+')');
        const v=await r.json();
        if(version<appliedRefreshVersion)return;
        appliedRefreshVersion=version;
        current=v.current;el('cancel').disabled=!current;
        const t=Date.parse(v.updated),age=isNaN(t)?null:Math.round((Date.now()-t)/60000);
        el('status').replaceChildren(make('span',(v.paused?'Paused':'Running')+' · '+(current||'Idle')+' · '+
          (age==null?'update time unknown':age<1?'updated just now':'updated '+age+' min ago')));
        if(age==null||age>15)el('status').append(make('span',' · stale: the coordinator may not be running','stale'));
        const reason=el('pausereason');reason.textContent=v.hardPauseReason||'';reason.hidden=!reason.textContent;
        const queueReadable=v.queueOk===true&&Array.isArray(v.queue);
        if(queueReadable){
          for(const [id,until] of pendingDecisions)if(version>until)pendingDecisions.delete(id);
          plans(v.queue.filter(x=>x.state==='awaiting_plan'&&x.plan));
          setPlanDecisionsEnabled(true);
        }else{
          el('status').append(make('span',' · queue unreadable','stale'));
          setPlanDecisionsEnabled(false);
          unavailableQueue();
        }
        if(queueReadable){needs(v.queue);board(v.queue);}
        for(const [f,arg] of [[runs,v.runs||[]],[scorecard,v],[health,v.health]]){
          try{f(arg);}catch(e){console.error(e);}
        }
      } catch(e){
        if(version<appliedRefreshVersion)return;
        appliedRefreshVersion=version;
        el('status').textContent=e.message;el('cancel').disabled=true;
        setPlanDecisionsEnabled(false);
        unavailableQueue();
      }
    }
    // Infinity during submission, then the last poll that could predate the reply.
    const pendingDecisions=new Map();
    function setPlanDecisionsEnabled(enabled,host=el('plans')){
      for(const button of host.querySelectorAll('button')){
        const box=button.closest('section.plan');
        const blocked=!enabled||pendingDecisions.has(box.dataset.id);
        if(blocked&&document.activeElement===button)box.querySelector('textarea').focus({preventScroll:true});
        button.disabled=blocked;
      }
    }
    // Reconciled per plan digest, so a refresh never wipes a note that is being typed.
    function plans(items){
      const host=el('plans'),want=new Map(items.map(x=>[x.plan.id,x]));
      const before=[...host.querySelectorAll('section.plan')];
      const lost=before.findIndex(box=>!want.has(box.dataset.id)&&box.contains(document.activeElement));
      const existing=new Set();
      for(const box of before){
        if(want.has(box.dataset.id))existing.add(box.dataset.id);
        else box.remove();
      }
      for(const [id,x] of want){
        if(existing.has(id))continue;
        const box=make('section',null,'plan');box.dataset.id=id;
        const pre=make('pre',x.plan.text);
        const note=document.createElement('textarea');note.maxLength=4000;note.rows=3;note.placeholder='What should change? (required to request changes)';
        const buttons=['approve','reject'].map(kind=>{const b=make('button',kind==='approve'?'Approve plan':'Request changes');
          b.onclick=async()=>{
            if(b.disabled||!box.isConnected)return;
            const result=el('decision'),submitted=note.value;
            if(kind==='reject'&&!submitted.trim()){result.textContent='Write what should change first';note.focus();return;}
            const init={method:'POST',headers:{'X-Poe-Operator':'1'}};
            if(kind==='reject'){init.headers['Content-Type']='application/json';init.body=JSON.stringify({note:submitted});}
            pendingDecisions.set(id,Infinity);
            setPlanDecisionsEnabled(false,box);
            result.textContent='Sending decision…';
            let recorded=false;
            try{
              const r=await fetch('/'+kind+'-plan?id='+encodeURIComponent(id),init);
              recorded=r.ok;
              result.textContent=recorded?'Plan decision recorded; applied on the next run':'Request refused ('+r.status+')';
              if(recorded&&note.value===submitted)note.value='';
            }catch{
              result.textContent='Could not confirm the decision. Check the queue before retrying.';
            }finally{
              pendingDecisions.set(id,refreshVersion);
            }
            if(!recorded)await refresh();
          };return b;});
        box.append(make('h3',x.repo?x.repo+' · '+x.spec:x.spec),pre,note,...buttons);host.append(box);
      }
      if(lost>=0){
        const notes=host.querySelectorAll('textarea');
        (notes[Math.min(lost,notes.length-1)]||el('plans-title')).focus();
      }
      const none=host.querySelector('p.none');
      if(!want.size&&!none)host.append(make('p','None','none muted'));else if(want.size&&none)none.remove();
    }
    for(const id of ['pause','resume','cancel']) el(id).onclick=async()=>{
      const path='/'+id+(id==='cancel'?'?id='+encodeURIComponent(current):'');
      const r=await fetch(path,{method:'POST',headers:{'X-Poe-Operator':'1'}});
      el('status').textContent=r.ok?'Request recorded':'Request refused ('+r.status+')';
    };
    document.addEventListener('visibilitychange',refresh);
    refresh();setInterval(refresh,10000);
    """;
}
