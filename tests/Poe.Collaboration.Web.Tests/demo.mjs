import {createServer} from 'node:http';
import {readFile} from 'node:fs/promises';
import {randomUUID} from 'node:crypto';
import {pathToFileURL} from 'node:url';
import {fakeRoomService} from './fake.mjs';

const assets=new Map([['/collaboration/',['index.html','text/html']],['/collaboration/rooms.css',['rooms.css','text/css']],
  ['/collaboration/rooms.js',['rooms.js','text/javascript']],['/collaboration/api.mjs',['api.mjs','text/javascript']],
  ['/collaboration/workspace.mjs',['workspace.mjs','text/javascript']],['/collaboration/surfaces.mjs',['surfaces.mjs','text/javascript']],
  ['/collaboration/alpha.mjs',['alpha.mjs','text/javascript']],['/collaboration/alpha-ui.mjs',['alpha-ui.mjs','text/javascript']],
  ['/collaboration/design.js',['design.js','text/javascript']],
  ...['side-by-side','native','ledger'].map(name=>['/collaboration/design-'+name+'.css',['design-'+name+'.css','text/css']])]);
export async function demo(options={}) {
  const session=randomUUID(); let login=randomUUID(), origin, handle;
  const server=createServer(async (req,res)=>{
    try {
      const headers={'Cache-Control':'no-store','Referrer-Policy':'no-referrer','X-Content-Type-Options':'nosniff','X-Frame-Options':'DENY',
        'Content-Security-Policy':"default-src 'none'; script-src 'self'; style-src 'self'; connect-src 'self'; base-uri 'none'; frame-ancestors 'none'; form-action 'self'"};
      if (req.headers.host!==new URL(origin).host) {res.writeHead(403,headers).end();return;}
      if (login && req.method==='GET' && req.url==='/demo/'+login) {
        login=null;res.writeHead(303,{...headers,Location:'/collaboration/','Set-Cookie':'poe-demo='+session+'; HttpOnly; SameSite=Strict; Path=/'}).end();return;
      }
      const auth=(req.headers.cookie??'').split(/;\s*/).includes('poe-demo='+session), url=new URL(req.url,origin);
      if (url.origin!==origin) {res.writeHead(403,headers).end();return;}
      const asset=assets.get(url.pathname);
      if (asset && req.method==='GET') {
        if (!auth) {res.writeHead(401,headers).end();return;}
        const bytes=await readFile(new URL('../../src/Poe.Collaboration.Web/wwwroot/'+asset[0],import.meta.url));
        res.writeHead(200,{...headers,'Content-Type':asset[1]+'; charset=utf-8'}).end(bytes);return;
      }
      const extra=options.extraAssets?.get(url.pathname);
      if (extra && req.method==='GET') {
        if (!auth) {res.writeHead(401,headers).end();return;}
        res.writeHead(200,{...headers,'Content-Type':extra[1]+'; charset=utf-8'}).end(extra[0]);return;
      }
      if ((options.onWorkspaceOverview || options.workspaceOverview) && url.pathname==='/api/v1/collaboration/workspace' && req.method==='GET') {
        if (!auth) {res.writeHead(401,headers).end();return;}
        if (options.onWorkspaceOverview) {
          const custom=await options.onWorkspaceOverview({req,res,headers});
          if (custom===null || res.destroyed || res.headersSent) return;
          if (custom && typeof custom.status==='number') {
            res.writeHead(custom.status,{...headers,'Content-Type':'application/json'}).end(typeof custom.body==='string'?custom.body:JSON.stringify(custom.body));return;
          }
          res.writeHead(200,{...headers,'Content-Type':'application/json'}).end(JSON.stringify({schemaVersion:1,data:custom}));return;
        }
        const overview=typeof options.workspaceOverview==='function' ? options.workspaceOverview() : options.workspaceOverview;
        res.writeHead(200,{...headers,'Content-Type':'application/json'}).end(JSON.stringify({schemaVersion:1,data:overview}));return;
      }
      const decisionMatch=url.pathname.match(/^\/api\/v1\/collaboration\/workspace\/decisions\/([0-9a-f-]{36})$/i);
      if (options.onDecision && decisionMatch && req.method==='POST') {
        if (!auth) {res.writeHead(401,headers).end();return;}
        if (req.headers.origin!==origin || req.headers['x-poe-operator']!=='1') {res.writeHead(403,headers).end();return;}
        const chunks=[];let n=0;
        for await (const part of req) {n+=part.length;if (n>65536) {res.writeHead(413,headers).end();return;} chunks.push(part);}
        const parsed=JSON.parse(Buffer.concat(chunks).toString('utf8'));
        const outcome=await options.onDecision({decisionId:decisionMatch[1],body:parsed,req,res});
        if (outcome===null || res.destroyed || res.headersSent) return;
        res.writeHead(outcome.status??200,{...headers,'Content-Type':'application/json'}).end(JSON.stringify(outcome.payload));return;
      }
      const chunks=[];let n=0;
      for await (const part of req) {n+=part.length;if (n>1048576) {res.writeHead(413,headers).end();return;} chunks.push(part);}
      const request=new Request(url,{method:req.method,headers:req.headers,body:n?Buffer.concat(chunks):undefined});
      const response=options.alpha && url.pathname.startsWith('/api/v2/collaboration/') ? await options.alpha(request,auth) : await handle(request,auth);
      res.writeHead(response.status,{...headers,'Content-Type':'application/json'}).end(await response.text());
    } catch { if (!res.headersSent) res.writeHead(400);res.end(); }
  });
  await new Promise((resolve,reject)=>{server.once('error',reject);server.listen(0,'127.0.0.1',resolve);});
  origin='http://127.0.0.1:'+server.address().port;handle=fakeRoomService(origin);
  return {origin,url:origin+'/demo/'+login,close:()=>new Promise(resolve=>{server.close(resolve);server.closeAllConnections();})};
}
if (process.argv[1] && pathToFileURL(process.argv[1]).href===import.meta.url) {
  const fixture=await demo();console.log('Open the one-use synthetic operator session at '+fixture.url);
}
