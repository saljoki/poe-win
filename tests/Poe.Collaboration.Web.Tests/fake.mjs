// A disposable demo backend. It holds only synthetic, in-memory operator data.
import {randomUUID} from 'node:crypto';
import {prefix,validId} from '../../src/Poe.Collaboration.Web/wwwroot/api.mjs';

export const roomId='12000000-0000-4000-8000-000000000001';
const ids=['22000000-0000-4000-8000-000000000001','22000000-0000-4000-8000-000000000002'];
const system='7a1e4d2c-0b9f-4c6e-9d3a-5e8f1b2c3d4e';
const operator='42000000-0000-4000-8000-000000000001';
const limits={maxRounds:3,maxTurns:7,turnTimeoutSeconds:720,roomTimeoutSeconds:3600,contextBytes:65536};
const envelope=(status,data)=>Response.json({schemaVersion:1,data},{status});
const fail=(status,code)=>envelope(status,{code,detail:code});
const exact=(obj,keys)=>obj && typeof obj==='object' && !Array.isArray(obj) && Object.keys(obj).length===keys.length && keys.every(k=>Object.hasOwn(obj,k));
const bounded=(s,max)=>typeof s==='string' && s.trim().length>0 && Buffer.byteLength(s)<=max;

// Synthetic wire examples follow the .NET 10 escaping rules for these text classes.
// The mounted API always calls Wire.Decode<PostMessage> for authoritative validation.
function encodedMessageBytes(value) {
  let bytes=0;
  for(const char of value) {
    if ('"\\\b\t\n\f\r'.includes(char)) bytes+=2;
    else if (char.length===2) bytes+=12;
    else if (char!==' ' && /[\p{Cc}\p{Cs}\p{Co}\p{Cn}\p{Z}\uFEFF]/u.test(char)) bytes+=6;
    else bytes+=Buffer.byteLength(char);
  }
  return bytes;
}

export function fakeRoomService(origin) {
  const agents=ids.map((agentId,i)=>({agentId,providerId:'32000000-0000-4000-8000-00000000000'+(i+1),modelId:['Atlas fixture','Finch fixture'][i],
    capabilities:['structuredResponse'],executionProfile:'fixture',enabled:true,policyStatus:'permitted'}));
  const people=ids.map((agentId,i)=>({agentId,role:['Planner','Reviewer'][i]}));
  const rooms=new Map(), receipts=new Map();
  function event(record,kind,fields={}) {
    const sequence=++record.room.version;
    record.events.push({roomId:record.room.roomId,sequence,createdUtc:new Date().toISOString(),kind,message:null,state:null,turn:null,reason:null,...fields});
  }
  function room(id,title,mode,participants,config) {
    const record={room:{roomId:id,projectId:null,title,mode,state:'draft',version:0,createdUtc:new Date().toISOString(),participants,limits:config,classification:'nonSensitive',
      policyVersion:'fixture-v1',visibility:'room',allowedProviderIds:agents.map(a=>a.providerId)},messages:[],events:[]};
    rooms.set(id,record);event(record,'roomCreated',{state:'draft',reason:'created'});return record;
  }
  function message(record,senderId,kind,content,recipientIds=[],replyTo=null,provenance=senderId===operator?'operator':'fixture') {
    const row={messageId:randomUUID(),roomId:record.room.roomId,sequence:record.room.version+1,senderKind:senderId===operator?'operator':senderId===system?'system':'agent',senderId,recipientIds,kind,replyTo,
      turnId:null,createdUtc:new Date().toISOString(),content,artifacts:[],provenance,
      visibility:recipientIds.length?'recipients':'room'};
    event(record,'messagePosted',{message:row});record.messages.push(row);
  }
  const first=room(roomId,'A durable handoff','roundtable',people,limits);
  message(first,operator,'question','How should we record a handoff?');
  first.room.state='running';event(first,'stateChanged',{state:'running',reason:'operatorStart'});
  message(first,ids[0],'proposal','Keep each room decision with its evidence and the version it applies to.');
  message(first,ids[1],'challenge','What should a returning reviewer see when two sources disagree?');
  const turn={turnId:randomUUID(),agentId:ids[1],round:1,status:'success',diagnosticCode:null,usage:{inputTokens:72,outputTokens:null},
    disagreements:['The participants disagree on whether to retain superseded sources.']};
  event(first,'turnCompleted',{turn});
  const done=room('12000000-0000-4000-8000-000000000002','Release checklist','roundtable',people,limits);
  message(done,system,'system','The operator opened a release discussion.');
  done.room.state='running';event(done,'stateChanged',{state:'running',reason:'operatorStart'});
  // The same words appear in a C03 provider message and in its engine-written Review row.
  const quote='Unresolved positions from this participant:\nCheck <img src=x onerror=alert(1)> before release.';
  message(done,ids[0],'review',quote,[],null,'provider');
  message(done,ids[0],'review',quote,[],null,'engine.quoted-dissent');
  message(done,system,'system','Earlier quoted positions.',[],null,'engine.quoted-dissent');
  message(done,ids[1],'synthesis','Keep the release checklist short and assign an owner to each check.');
  done.room.state='completed';event(done,'stateChanged',{state:'completed',reason:'synthesisRecorded'});

  return async function handle(req,authorized) {
    const url=new URL(req.url);
    if (url.origin!==origin || !authorized) return fail(401,'unauthorized');
    const path=url.pathname.slice(prefix.length), parts=path.split('/').filter(Boolean);
    if (!url.pathname.startsWith(prefix+'/')) return fail(404,'notFound');
    const record=parts[0]==='rooms' && parts[1] ? rooms.get(parts[1]) : null;
    if (parts.length>1 && !record) return fail(404,'notFound');
    if (req.method==='GET') {
      const limit=Number(url.searchParams.get('limit') ?? '50');
      if (!Number.isSafeInteger(limit) || limit<1 || limit>100) return fail(400,'invalidInput');
      if (path==='/agents' || path==='/rooms') {
        const after=url.searchParams.get('afterId'), key=path==='/rooms'?'roomId':'agentId';
        if (after!==null && !validId(after)) return fail(400,'invalidInput');
        const items=path==='/rooms'?[...rooms.values()].map(r=>r.room):agents;
        return envelope(200,{items:items.filter(r=>!after || r[key]>after).sort((a,b)=>a[key].localeCompare(b[key])).slice(0,limit)});
      }
      if (record && parts.length===2) return envelope(200,record.room);
      if (record && parts.length===3 && ['messages','events'].includes(parts[2])) {
        const after=Number(url.searchParams.get('after') ?? '0');
        if (!Number.isSafeInteger(after) || after<0) return fail(400,'invalidInput');
        const rows=record[parts[2]].filter(m=>m.sequence>after).slice(0,limit);
        return envelope(200,{items:rows,nextCursor:rows.length===limit?rows.at(-1).sequence:Math.max(after,record.room.version)});
      }
      return fail(404,'notFound');
    }
    if (req.method!=='POST') return fail(404,'notFound');
    if (req.headers.get('Origin')!==origin || req.headers.get('X-Poe-Operator')!=='1') return fail(403,'denied');
    if ((req.headers.get('Content-Type')??'').split(';')[0]!=='application/json') return fail(400,'invalidInput');
    const bytes=await req.arrayBuffer();if(bytes.byteLength>1048576) return fail(413,'tooLarge');
    let body;try {body=JSON.parse(new TextDecoder('utf-8',{fatal:true}).decode(bytes));} catch {return fail(400,'invalidInput');}
    if (!exact(body,['schemaVersion','data']) || !Number.isSafeInteger(body.schemaVersion)) return fail(400,'invalidInput');
    if (body.schemaVersion!==1) return fail(400,'unsupportedVersion');
    if (!validId(body.data?.idempotencyKey)) return fail(400,'invalidInput');
    const data=body.data, fingerprint=JSON.stringify([path,data]), receipt=receipts.get(data.idempotencyKey);
    if (receipt) return receipt.fingerprint===fingerprint?envelope(receipt.status,receipt.room):fail(409,'conflict');
    let updated;
    if (path==='/rooms') {
      if (!exact(data,['idempotencyKey','projectId','title','mode','participants','limits','classification']) || data.projectId!==null ||
        !bounded(data.title,256) || !['roundtable','debate','leadSpecialists'].includes(data.mode) || data.classification!=='nonSensitive' ||
        !Array.isArray(data.participants) || data.participants.length!==2 || new Set(data.participants.map(p=>p?.agentId)).size!==2 ||
        !data.participants.every(p=>exact(p,['agentId','role']) && ids.includes(p.agentId) && bounded(p.role,128)) ||
        !exact(data.limits,Object.keys(limits)) || !Object.entries(limits).every(([k,v])=>Number.isInteger(data.limits[k]) && data.limits[k]>0 && data.limits[k]<=v) ||
        data.limits.maxTurns<2 || data.limits.contextBytes<32768 || data.limits.turnTimeoutSeconds>data.limits.roomTimeoutSeconds) return fail(400,'invalidInput');
      if (data.mode!=='roundtable') return fail(403,'denied');
      updated=room(randomUUID(),data.title,data.mode,data.participants,data.limits).room;
    } else {
      if (!record || parts.length!==3) return fail(404,'notFound');
      if (data.expectedVersion!==record.room.version) return fail(409,'staleVersion');
      const action=parts[2], state=record.room.state;
      if (action==='messages') {
        if (typeof data.content==='string' && encodedMessageBytes(data.content)>16384) return fail(413,'tooLarge');
        if (!exact(data,['idempotencyKey','expectedVersion','recipientIds','kind','replyTo','content']) || !bounded(data.content,16384) ||
          !Array.isArray(data.recipientIds) || data.recipientIds.length>2 || new Set(data.recipientIds).size!==data.recipientIds.length ||
          !data.recipientIds.every(id=>ids.includes(id)) || !['proposal','question','challenge','evidence','review'].includes(data.kind) ||
          (data.replyTo!==null && !record.messages.some(m=>m.messageId===data.replyTo))) return fail(400,'invalidInput');
        if (['completed','cancelled','failed'].includes(state)) return fail(409,'invalidState');
        message(record,operator,data.kind,data.content,data.recipientIds,data.replyTo);
      } else {
        if (!exact(data,['idempotencyKey','expectedVersion'])) return fail(400,'invalidInput');
        const next={start:['draft','paused'].includes(state)?'running':null,pause:['running','waitingApproval'].includes(state)?'paused':null,
          cancel:['draft','running','waitingApproval','paused'].includes(state)?'cancelled':null}[action];
        if (!next || (action==='start' && state==='draft' && !record.messages.length)) return fail(409,'invalidState');
        if (next==='running' && [...rooms.values()].some(r=>r!==record && ['running','waitingApproval'].includes(r.room.state))) return fail(409,'hostBusy');
        record.room.state=next;event(record,'stateChanged',{state:next,reason:{start:'operatorStart',pause:'operatorPause',cancel:'operatorCancel'}[action]});
      }
      updated=record.room;
    }
    const status=path==='/rooms'?201:200;
    receipts.set(data.idempotencyKey,{fingerprint,room:structuredClone(updated),status});
    return envelope(status,updated);
  };
}
