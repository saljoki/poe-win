import test from 'node:test';
import assert from 'node:assert/strict';
import {randomUUID} from 'node:crypto';
import {readFile} from 'node:fs/promises';
import {Feed, inventory, prefix, request, reasonLabel, roomPath} from '../../src/Poe.Collaboration.Web/wwwroot/api.mjs';
import {fakeRoomService,roomId} from './fake.mjs';
const origin='http://127.0.0.1:12345';
function fixture() {
  const handle=fakeRoomService(origin);
  const call=(path,body,{auth=true,from=origin,csrf='1'}={})=>handle(new Request(origin+prefix+path,body===undefined?{}:{
    method:'POST',headers:{Origin:from,'X-Poe-Operator':csrf,'Content-Type':'application/json'},body:JSON.stringify({schemaVersion:1,data:body})}),auth);
  const read=async(path)=>(await (await call(path)).json()).data;
  return {call,read};
}
test('only denied create and post explain how to edit the text without echoing server details',async()=>{
  const refused=async()=>Response.json({schemaVersion:1,data:{code:'denied',detail:'private fixture text'}},{status:403});
  for(const [path,body,hint] of [['/rooms',{},true],['/rooms/'+roomId+'/messages',{},true],
      ['/rooms/'+roomId+'/messages',undefined,false],['/rooms/'+roomId+'/start',{},false],['/rooms',undefined,false]]) {
    await assert.rejects(request(path,body,refused),error=>
      error.code==='denied' && error.message.includes('key or token')===hint && !error.message.includes('private fixture text'));
  }
});
test('all reads and writes require the demo operator; mutations also require the exact origin and control header',async()=>{
  const {call}=fixture(), path=roomPath(roomId);
  assert.equal((await call(path,undefined,{auth:false})).status,401);
  for (const [options,status] of [[{auth:false},401],[{from:'https://other.invalid'},403],[{csrf:''},403]]) {
    assert.equal((await call(path+'/pause',{idempotencyKey:randomUUID(),expectedVersion:1},options)).status,status);
  }
});
test('browser issues same-origin requests with a version envelope and ignores backend detail in visible errors',async()=>{
  await request('/rooms',{},async(path,options)=>{
    assert.equal(path,prefix+'/rooms');assert.equal(options.credentials,'same-origin');assert.equal(options.redirect,'error');
    assert.equal(options.headers['X-Poe-Operator'],'1');assert.deepEqual(JSON.parse(options.body),{schemaVersion:1,data:{}});
    return Response.json({schemaVersion:1,data:{}});
  });
  await assert.rejects(request('/rooms',undefined,async()=>Response.json({schemaVersion:1,data:{code:'denied',detail:'sensitive text'}},{status:403})), e=>e.code==='denied' && !e.message.includes('sensitive'));
  assert.throws(()=>roomPath('../secrets'));
});
test('direct messages have server-assigned identity, stale requests refuse and exact retries append once',async()=>{
  const {call,read}=fixture(), path=roomPath(roomId), current=await read(path), sender=current.participants[0].agentId;
  const body={expectedVersion:current.version,idempotencyKey:randomUUID(),recipientIds:[sender],kind:'question',replyTo:null,content:'<img src=x onerror=alert(1)>'};
  assert.equal((await call(path+'/messages',{...body,senderId:sender})).status,400);
  assert.equal((await call(path+'/messages',{...body,kind:'system'})).status,400);
  assert.equal((await call(path+'/messages',{...body,content:'🗒'.repeat(17000)})).status,413);
  const first=await call(path+'/messages',body);
  assert.equal(first.status,200);assert.deepEqual(await first.json(),await (await call(path+'/messages',body)).json());
  const rows=(await read(path+'/messages?after='+current.version)).items;
  assert.equal(rows.length,1);assert.notEqual(rows[0].senderId,sender);assert.equal(rows[0].senderKind,'operator');assert.equal(rows[0].visibility,'recipients');assert.equal(rows[0].content,body.content);
  const stale=await call(path+'/pause',{expectedVersion:current.version,idempotencyKey:randomUUID()});
  assert.equal(stale.status,409);assert.equal((await stale.json()).data.code,'staleVersion');
});
test('cursor resumes after an interrupted request, accepts invisible events, rejects cross-room or unordered rows atomically',async()=>{
  const feed=new Feed(), rows=[];
  const pages=[{items:[{roomId,sequence:2}],nextCursor:3},new Error('disconnected'),{items:[],nextCursor:7},
    {items:[{roomId,sequence:8},{roomId:randomUUID(),sequence:9}],nextCursor:9},
    {items:[{roomId,sequence:8},{roomId,sequence:8}],nextCursor:9},{items:[{roomId,sequence:9}],nextCursor:9}];
  const seen=[];const next=()=>feed.read('/events',roomId,e=>rows.push(e.sequence),async path=>{seen.push(path);const p=pages.shift();if(p instanceof Error)throw p;return p;});
  await next();await assert.rejects(next());await next();await assert.rejects(next());await assert.rejects(next());await next();
  assert.deepEqual(rows,[2,9]);assert.deepEqual(seen.map(p=>new URL(p,origin).searchParams.get('after')),['0','3','3','7','7','7']);
});
test('local assets have no network dependencies, HTML interpreters or inline handlers',async()=>{
  for(const file of ['rooms.js','api.mjs','index.html','rooms.css','design.js','design-side-by-side.css','design-native.css','design-ledger.css']){
    const source=await readFile(new URL('../../src/Poe.Collaboration.Web/wwwroot/'+file,import.meta.url),'utf8');
    assert.doesNotMatch(source,/https?:\/\/|\.innerHTML|insertAdjacentHTML|document\.write|\beval\s*\(|<[^>]+\son\w+=/i);
  }
});

test('bounded inventory pages resume by canonical UUID and reject duplicates',async()=>{
  const all=Array.from({length:53},(_,i)=>({roomId:'55000000-0000-4000-8000-'+String(i+1).padStart(12,'0')}));
  const paths=[];
  const get=async path=>{paths.push(path);return {items:paths.length===1?all.slice(0,50):all.slice(50)};};
  const result=await inventory('/rooms','roomId',2,get);
  assert.equal(result.items.length,53);assert.equal(result.more,false);assert.ok(paths[1].endsWith('afterId='+all[49].roomId));
  await assert.rejects(inventory('/rooms','roomId',1,async()=>({items:[all[0],all[0]]})));
});

test('creation returns 201, unsupported wire version is typed, and a second active room is refused',async()=>{
  const service=fakeRoomService(origin);
  const send=(path,data,schemaVersion=1)=>service(new Request(origin+prefix+path,{method:'POST',headers:{
    Origin:origin,'X-Poe-Operator':'1','Content-Type':'application/json'},body:JSON.stringify({schemaVersion,data})}),true);
  const {read}=fixture(), current=await read(roomPath(roomId));
  const create={idempotencyKey:randomUUID(),projectId:null,title:'Second discussion',mode:'roundtable',classification:'nonSensitive',participants:current.participants,limits:current.limits};
  const wrong=await send('/rooms',create,2);
  assert.equal(wrong.status,400);assert.equal((await wrong.json()).data.code,'unsupportedVersion');
  for (const mode of ['debate','leadSpecialists']) {
    const denied=await send('/rooms',{...create,mode});
    assert.equal(denied.status,403);assert.equal((await denied.json()).data.code,'denied');
  }
  const response=await send('/rooms',create);
  assert.equal(response.status,201);const created=(await response.json()).data;
  assert.equal((await (await send('/rooms',create)).json()).data.roomId,created.roomId);
  let version=created.version;
  const command=()=>({idempotencyKey:randomUUID(),expectedVersion:version});
  const start=()=>send(roomPath(created.roomId)+'/start',command());
  assert.equal((await (await start()).json()).data.code,'invalidState');
  const brief=await send(roomPath(created.roomId)+'/messages',{...command(),kind:'question',replyTo:null,recipientIds:[],content:'First brief'});
  version=(await brief.json()).data.version;
  assert.equal((await (await start()).json()).data.code,'hostBusy');
  assert.equal((await send(roomPath(roomId)+'/pause',{idempotencyKey:randomUUID(),expectedVersion:current.version})).status,200);
  assert.equal((await start()).status,200);
});

test('demo enforces canonical escaped message limits for quotes, controls and supplementary text',async()=>{
  for(const [unit,width] of [['"',2],['\u0001',6],['😀',12],['中',3]]){
    const {call,read}=fixture(), path=roomPath(roomId);
    let expectedVersion=(await read(path)).version;
    const exact=unit.repeat(Math.floor(16384/width))+'a'.repeat(16384%width);
    const post=(content)=>call(path+'/messages',{expectedVersion,idempotencyKey:randomUUID(),recipientIds:[],kind:'review',replyTo:null,content});
    const accepted=await post(exact);assert.equal(accepted.status,200);expectedVersion=(await accepted.json()).data.version;
    assert.equal((await post(exact+'a')).status,413);
  }
});

test('the event feed distinguishes host shutdown from an unknown provider result',()=>{
  assert.equal(reasonLabel('hostStopped'),'Host stopped during the turn');
  assert.equal(reasonLabel('turnUnknown'),'Provider reported an unknown turn outcome');
});
import './alpha.test.mjs';
