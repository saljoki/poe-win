import { ApiError, Feed, inventory, request, reasonLabel, roomPath, validId } from './api.mjs';
import { initWorkspace } from './workspace.mjs';
import { bootAlpha } from './alpha-ui.mjs';

const el = id => document.getElementById(id);
const text = (name, value, css) => {
  const node = document.createElement(name);
  node.textContent = value ?? '';
  if (css) node.className = css;
  return node;
};
const label = value => typeof value === 'string' ? value.replace(/([a-z])([A-Z])/g, '$1 $2').replace(/^./, c=>c.toUpperCase()) : 'Unknown';
const time = value => {
  const date = new Date(value);
  return Number.isFinite(date.valueOf()) ? date.toLocaleTimeString([], {hour:'2-digit', minute:'2-digit'}) : 'Unknown time';
};
const notice = message => { el('notice').textContent = message; el('notice').hidden = !message; };
const failure = error => error instanceof ApiError ? error.message : 'Connection interrupted. Reconnecting to the room service.';
let rooms = [], agents = [], selected = null, pending = false, listStamp = '', busy = false;
let autoSelect = true;
let roomPages=1, agentPages=1;
const attempts=new Map();
let alpha = null, v1Active = false;
// Only a phone folds the room's facts. A wider window shows no control to open them again.
const phone = window.matchMedia('(max-width:46rem)');
phone.addEventListener('change',()=>{if (v1Active && !phone.matches) el('room-facts').open=true;});
const workspace = initWorkspace({ getSelectedRoomId: () => alpha?.active ? alpha.selectedId : selected?.id ?? null });
const closed = state => ['completed','cancelled','failed'].includes(state);
const agent = id => agents.find(a => a.agentId === id);
function fresh(id) {
  return {id, room:null, messageFeed:new Feed(), eventFeed:new Feed(), messages:[], events:[], turns:new Map(), synthesis:null, stamp:'', history:0};
}
function select(id) {
  if (!validId(id) || id === selected?.id) return;
  workspace?.selectSurface('collaborate', false);
  selected = fresh(id); el('message').value = ''; el('recipient').value=''; notice('');
  el('room-content').hidden = true; el('room-title').textContent = 'Loading room…'; el('actions').replaceChildren();
  el('room-mode').textContent = ''; el('room-state').hidden = true; el('empty').hidden = true;
  history.replaceState(null,'','#'+id); listStamp = ''; renderList();
  void refresh();
}
function forgetOlderAttempts(room) {
  for (const [signature, attempt] of attempts) {
    if (attempt.roomId === room.roomId && attempt.body.expectedVersion < room.version) attempts.delete(signature);
  }
}
function showList() {
  autoSelect=false; selected=null; listStamp='';
  history.replaceState(null,'',location.pathname+location.search);
  el('room-title').textContent='Your workspace'; el('room-mode').textContent='';
  el('room-state').hidden=true; el('room-content').hidden=true; el('actions').replaceChildren();
  el('empty').hidden=false; renderList();
}
function renderList() {
  const signature = JSON.stringify([selected?.id,rooms]);
  if (signature === listStamp) return;
  listStamp = signature;
  const buttons = rooms.map(room => {
    const button = text('button','','room-link'); button.type = 'button';
    button.setAttribute('aria-current',selected?.id===room.roomId ? 'page' : 'false'); button.append(text('strong',room.title,'room-name'),' ',text('small',label(room.state),'room-result'));
    button.onclick = () => select(room.roomId); return button;
  });
  el('room-list').replaceChildren(...buttons);
}
function people(room) {
  const previous = el('recipient').value;
  el('recipient').replaceChildren(new Option('Everyone',''));
  el('participants').replaceChildren(...room.participants.map(person => {
    const registration = agent(person.agentId);
    const item = text('li',person.role);
    item.append(text('small',[registration?.modelId ?? 'Unavailable agent',...(registration?.capabilities ?? []).map(label)].join(' · ')));
    el('recipient').add(new Option(person.role,person.agentId));
    return item;
  }));
  if (room.participants.some(p=>p.agentId===previous)) el('recipient').value = previous;
}
function renderRoom(view) {
  const room = view.room;
  if (!room || view !== selected) return;
  el('room-content').hidden = false; el('empty').hidden = true;
  const stamp = JSON.stringify([room, agents]);
  if (view.stamp !== stamp) {
    view.stamp = stamp;
    el('room-title').textContent = room.title; el('room-mode').textContent = label(room.mode);
    el('room-state').textContent = label(room.state); el('room-state').dataset.state = room.state; el('room-state').hidden = false;
    people(room);
    const allowed = {draft:['start','cancel'],running:['pause','cancel'],waitingApproval:['pause','cancel'],paused:['start','cancel']}[room.state] ?? [];
    el('actions').replaceChildren(...allowed.map(action => {
      const button = text('button',action==='start' && room.state==='paused' ? 'Resume' : label(action));
      button.type = 'button'; if (action==='start') button.className='primary';
      button.onclick = () => { void change(roomPath(room.roomId)+'/'+action,{},room); }; return button;
    }));
  }
  el('compose-state').textContent = closed(room.state) ? 'Conversation closed' : '';
  toggle();
  const feedStamp=[view.room.version,view.messageFeed.after,view.eventFeed.after,view.stamp].join('|');
  if (feedStamp===view.feedStamp) return;
  view.feedStamp=feedStamp;
  const name = id => room.participants.find(p=>p.agentId===id)?.role ?? 'Unknown participant';
  function sender(message) {
    if (message.senderKind==='agent' && message.provenance==='engine.quoted-dissent')
      return 'Engine-assembled quotation from '+name(message.senderId);
    if (message.senderKind==='operator') return 'Operator';
    if (message.senderKind==='agent') return name(message.senderId);
    if (message.senderKind==='system' && message.senderId==='7a1e4d2c-0b9f-4c6e-9d3a-5e8f1b2c3d4e') return 'System';
    return 'Unknown sender';
  }
  const rows = view.messages.map(m => {
    const article = document.createElement('article'); article.setAttribute('role','listitem');
    const byline = text('div','','byline'); byline.append(text('strong',sender(m)));
    if (m.recipientIds.length) byline.append(text('small','to '+m.recipientIds.map(name).join(', ')));
    byline.append(text('small','Message '+m.sequence+' · '+label(m.kind)+' · '+time(m.createdUtc)));
    article.append(byline,text('p',m.content,'body')); return article;
  });
  const count=view.history===1 ? '1 message' : view.history+' messages';
  if (el('count').textContent!==count) el('count').textContent=count;
  el('messages-note').textContent=!rows.length ? 'No messages yet.' : view.history>rows.length ? 'Showing the latest '+rows.length+' messages.' : '';
  el('messages').replaceChildren(...rows);
  const limits = room.limits, turns = [...view.turns.values()];
  const values = [['Rounds',Math.max(0,...turns.map(t=>t.round))+' / '+limits.maxRounds], ['Turns',turns.length+' / '+limits.maxTurns],
    ['Per turn',limits.turnTimeoutSeconds+' s'],['Room deadline',limits.roomTimeoutSeconds+' s'],['Context limit',limits.contextBytes+' bytes']];
  for (const [field,title] of [['inputTokens','Input tokens'],['outputTokens','Output tokens']]) {
    const measured = turns.map(t=>t.usage?.[field]);
    const total = measured.reduce((sum,n)=>sum+(Number.isSafeInteger(n)?n:0),0);
    values.push([title, !measured.some(Number.isSafeInteger) ? 'Unknown' : (measured.every(Number.isSafeInteger) ? String(total) : total+' reported · partial')]);
  }
  el('budget').replaceChildren(...values.flatMap(([key,value])=>[text('dt',key),text('dd',value)]));
  el('events').replaceChildren(...view.events.slice(-8).reverse().map(e=>text('li',[label(e.kind), e.turn && label(e.turn.status),e.turn?.diagnosticCode,reasonLabel(e.reason)].filter(Boolean).join(' · '))));
  const disagreements = turns.flatMap(t=>t.disagreements ?? []);
  el('outcome').hidden = !view.synthesis && !disagreements.length;
  el('synthesis').textContent = view.synthesis?.content ?? 'No synthesis recorded.';
  el('disagreements').replaceChildren(...(disagreements.length ? disagreements.map(d=>text('li',d)) : [text('li','None recorded.','none')]));
}
function toggle() {
  const disabled = pending || !selected?.room || closed(selected.room.state);
  el('compose').querySelectorAll('button,textarea,select').forEach(n=>n.disabled=disabled);
  el('actions').querySelectorAll('button').forEach(n=>n.disabled=pending);
  el('create').querySelector('button[type=submit]').disabled=pending;
}
async function refresh() {
  if (busy) return;
  busy = true;
  const view = selected;
  try {
    const [registry,list] = await Promise.all([inventory('/agents','agentId',agentPages),inventory('/rooms','roomId',roomPages)]);
    agents = registry.items; rooms = list.items; rooms.forEach(forgetOlderAttempts); el('more-rooms').hidden=!list.more; el('more-agents').hidden=!registry.more; renderList();
    if (!view) {
      const fromUrl = location.hash.slice(1);
      const onOtherSurface = (workspace && workspace.getActiveSurface() !== 'collaborate') || fromUrl.startsWith('surface=');
      if (validId(fromUrl)) { select(fromUrl); }
      else if (!onOtherSurface && autoSelect && rooms.length) { select(rooms[0].roomId); }
      else { el('empty').hidden=false; el('room-title').textContent='Your workspace'; }
    } else {
      const path = roomPath(view.id);
      let room;
      try { room=await request(path); }
      catch (error) {
        if (view===selected && error instanceof ApiError && error.code==='notFound') showList();
        throw error;
      }
      if (room.roomId !== view.id) throw new ApiError('invalidResponse');
      if (!view.room || room.version >= view.room.version) { view.room = room; forgetOlderAttempts(room); }
      await view.messageFeed.read(path+'/messages',view.id,m=>{
        view.history++; view.messages.push(m); if (view.messages.length>150) view.messages.shift();
        if (m.kind==='synthesis') view.synthesis=m;
      });
      await view.eventFeed.read(path+'/events',view.id,e=>{
        view.events.push(e); if (view.events.length>8) view.events.shift();
        if (e.turn) view.turns.set(e.turn.turnId,e.turn);
      });
      renderRoom(view);
    }
    if (el('notice').textContent==='Connection interrupted. Reconnecting to the room service.') notice('');
    el('connection').textContent='Connected'; el('connection').dataset.online='true';
  } catch (error) {
    const connected=error instanceof ApiError;
    el('connection').textContent=connected?'Connected':'Disconnected'; el('connection').dataset.online=String(connected); notice(failure(error));
  } finally {
    busy=false;
    if (selected!==view) void refresh();
  }
}
async function change(path, fields, room) {
  if (pending) return false;
  const view=selected;
  const signature=JSON.stringify([path,fields]);
  let body=attempts.get(signature)?.body;
  if (!body || (room && body.expectedVersion!==room.version)) {
    body={...fields,idempotencyKey:crypto.randomUUID()};
    if (room) body.expectedVersion=room.version;
    attempts.set(signature,{roomId:room?.roomId,body});
  }
  pending=true; toggle();
  try {
    const updated=await request(path,body);
    if (!Number.isSafeInteger(updated.version) || updated.version<1 || !validId(updated.roomId) || (room && room.roomId!==updated.roomId)) throw new ApiError('invalidResponse');
    attempts.delete(signature);
    forgetOlderAttempts(updated);
    if (view===selected) {
      notice('');
      if (room) { if (updated.version>=view.room.version) view.room=updated; renderRoom(view); } else select(updated.roomId);
    }
    void refresh(); return true;
  } catch (error) {
    if (error instanceof ApiError && !['invalidResponse','unavailable'].includes(error.code)) attempts.delete(signature);
    const message=path.endsWith('/messages') && error instanceof ApiError && error.code==='tooLarge'
      ? 'Shorten your message and send it again. Message text can use up to 16,384 UTF-8 bytes after JSON escaping.'
      : failure(error);
    notice(message); el('create-error').textContent=message;
    if (error.code==='staleVersion') await refresh();
    return false;
  } finally { pending=false; toggle(); }
}
el('compose').onsubmit=async event=>{
  event.preventDefault();
  const view=selected, content=el('message').value, recipient=el('recipient').value;
  if (!view?.room || !content.trim()) return;
  const ok=await change(roomPath(view.id)+'/messages',{recipientIds:recipient?[recipient]:[],kind:el('message-kind').value,replyTo:null,content},view.room);
  if (ok && selected===view && el('message').value===content) el('message').value='';
};
el('dismiss').onclick=()=>el('create-dialog').close();
el('more-rooms').onclick=()=>{roomPages++;void refresh();};
function showAgents() {
  const existing=new Set([...el('agent-options').querySelectorAll('input[type=checkbox]')].map(n=>n.value));
  el('agent-options').append(...agents.filter(a=>a.enabled && a.policyStatus==='permitted' && !existing.has(a.agentId)).map(a=>{
    const wrap=text('div','','agent-option'), choice=document.createElement('input'); choice.type='checkbox'; choice.value=a.agentId;
    const name=text('label',''); name.append(choice,document.createTextNode(a.modelId));
    const role=document.createElement('input'); role.className='participant-role'; role.type='text'; role.maxLength=128;
    role.placeholder='Room role'; role.setAttribute('aria-label','Room role for '+a.modelId); role.disabled=true;
    choice.onchange=()=>{role.disabled=!choice.checked; role.required=choice.checked;};
    wrap.append(name,role); return wrap;
  }));
}
el('more-agents').onclick=async()=>{
  agentPages++;const button=el('more-agents');button.disabled=true;
  try {
    const registry=await inventory('/agents','agentId',agentPages);agents=registry.items;button.hidden=!registry.more;showAgents();
  } catch (error) {el('create-error').textContent=failure(error);} finally {button.disabled=false;}
};
el('new-room').onclick=()=>{
  el('create-error').textContent='';el('agent-options').replaceChildren();showAgents();
  if (el('agent-options').children.length<2) el('create-error').textContent='Two enabled, permitted agents are required.';
  el('create-dialog').showModal(); el('title').focus();
};
el('create').onsubmit=async event=>{
  event.preventDefault();
  const participants=[...el('agent-options').querySelectorAll('input:checked')].map(input=>({agentId:input.value,role:input.closest('div').querySelector('.participant-role').value.trim()}));
  if (participants.length!==2 || participants.some(p=>!p.role)) {el('create-error').textContent='Choose two participants and enter a role for each.';return;}
  if (participants.some(p=>new TextEncoder().encode(p.role).length>128)) {el('create-error').textContent='Each role must fit in 128 UTF-8 bytes. Shorten the role and try again.';return;}
  const limits={maxRounds:el('rounds').valueAsNumber,maxTurns:el('turns').valueAsNumber,turnTimeoutSeconds:el('turn-seconds').valueAsNumber,roomTimeoutSeconds:el('room-seconds').valueAsNumber,contextBytes:el('context-bytes').valueAsNumber};
  if (limits.turnTimeoutSeconds>limits.roomTimeoutSeconds) {el('create-error').textContent='A turn cannot exceed the room deadline.';return;}
  if (await change('/rooms',{projectId:null,title:el('title').value.trim(),mode:el('mode').value,participants,limits,classification:'nonSensitive'},null)) {
    el('create-dialog').close(); el('create').reset();
  }
};
// The link is not an address: following it as one would leave the open room, or the surface on show.
document.querySelector('.skip').addEventListener('click',event=>{event.preventDefault();
  const surface=workspace?.getActiveSurface() ?? 'collaborate',panel=el('panel-'+surface);
  const title=surface==='collaborate' ? el('room-title') : [...panel.querySelectorAll('h1,h2,h3')].find(h=>h.checkVisibility()) ?? panel;
  title.tabIndex=-1;title.focus();});
window.addEventListener('hashchange',()=>{if (!v1Active) return;const id=location.hash.slice(1);if (validId(id)) select(id); else if (!id) showList();});
// The v1 controller runs only when the host does not mount the alpha routes (GET /alpha/status is 404).
function startV1() {
  if (v1Active) return;
  el('room-facts').open=!phone.matches;
  v1Active=true; void refresh();
  setInterval(()=>{if(!document.hidden) void refresh();},3000);
}
setInterval(()=>{if(!document.hidden) void workspace?.refreshOverview();},3000);
alpha=await bootAlpha({workspace,startV1});
