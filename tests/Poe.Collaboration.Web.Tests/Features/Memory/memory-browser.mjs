// Real headless Chromium browser acceptance fixture for C29 Personal & Project Memory UI
// mounted inside C24's persistent #surface-memory-mount slot via registerMemoryFeature().
// Uses Node 22 built-in HTTP server + WebSocket CDP (zero external downloads).
import assert from 'node:assert/strict';
import http from 'node:http';
import { spawn } from 'node:child_process';
import { existsSync, mkdtempSync, readFileSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { fileURLToPath } from 'node:url';
import path from 'node:path';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const repoRoot = path.resolve(__dirname, '../../../..');
const webRoot = path.join(repoRoot, 'src/Poe.Collaboration.Web/wwwroot');
const memoryUiPath = path.join(repoRoot, 'src/Poe.Collaboration.Web/Features/Memory/memory-ui.mjs');

const chromePath = process.env.CHROMIUM_EXECUTABLE
  || ['/usr/bin/google-chrome', '/usr/bin/chromium', '/usr/bin/chromium-browser'].find(existsSync);

if (!chromePath) {
  console.error('No local Chromium/Chrome binary found.');
  process.exit(1);
}

const XSS_PAYLOAD = '<img src=x onerror="document.body.dataset.xss=\'pwned\'">';
const PROVIDER_A = 'aaaaaaaa-1111-4222-8333-444444444444';

function createFixtureServer() {
  const operatorId = '11111111-2222-4333-8444-555555555555';
  let memoryEnabled = false;
  let consent = { operatorId, granted: false, revision: 0, updatedUtc: '2026-06-01T12:00:00Z' };
  let dropNextCreateResponse = false;
  let personalNotesDelayMs = 0;
  const createRequests = [];
  const notes = new Map();
  const idempotencyReceipts = new Map();
  const disclosures = new Map();

  const projectNotes = [
    {
      noteId: '99999999-9999-4999-8999-999999999999',
      scope: 'project',
      version: 1,
      kind: 'decision',
      title: 'Project Decision (C14)',
      body: 'Shared project architecture note.',
      topicKey: null,
      classification: 'private',
      validUntil: '2026-08-01',
      retainUntil: '2026-10-01',
      disclosureMode: 'localOnly',
      allowedProviderIds: [],
      provenance: { kind: 'approvedDecision', approvedByOperatorId: operatorId, approvedUtc: '2026-06-01T12:00:00Z', explicitOperatorApproval: true },
      conflictState: 'none',
      conflictingNoteIds: [],
      supersededByNoteId: null,
      resolutionReason: null,
      stale: false,
      createdUtc: '2026-06-01T12:00:00Z',
      updatedUtc: '2026-06-01T12:00:00Z'
    }
  ];

  function computePersonalNotes() {
    const activeByTopic = new Map();
    for (const n of notes.values()) {
      if (!n.supersededByNoteId && n.topicKey) {
        if (!activeByTopic.has(n.topicKey)) activeByTopic.set(n.topicKey, []);
        activeByTopic.get(n.topicKey).push(n.noteId);
      }
    }
    return [...notes.values()].map(n => {
      if (n.supersededByNoteId) return { ...n, conflictState: 'superseded', conflictingNoteIds: [] };
      const group = n.topicKey ? activeByTopic.get(n.topicKey) || [] : [];
      if (group.length > 1) {
        return { ...n, conflictState: 'conflicting', conflictingNoteIds: group.filter(id => id !== n.noteId) };
      }
      return { ...n, conflictState: 'none', conflictingNoteIds: [] };
    });
  }

  function makeOverview() {
    return {
      schemaVersion: 1,
      surfaces: [
        { id: 'collaborate', label: 'Collaborate', enabled: true, reason: 'Local loopback Rooms active.', consoleLink: '/collaboration/' },
        { id: 'engineering', label: 'Engineering', enabled: false, reason: 'Disabled.', consoleLink: null },
        { id: 'live', label: 'Live', enabled: false, reason: 'Disabled.', consoleLink: null },
        { id: 'memory', label: 'Memory', enabled: memoryEnabled, reason: memoryEnabled ? 'C29 personal memory enabled.' : 'Memory management disabled by default.', consoleLink: null },
        { id: 'connect', label: 'Connect', enabled: false, reason: 'Disabled.', consoleLink: null }
      ],
      capabilities: ['turn.text', 'turn.structured'],
      enabledModes: ['roundtable'],
      agents: [],
      rooms: [],
      usage: { state: 'unknown', inputTokens: null, outputTokens: null, activeRooms: 0, maxRooms: 1, note: 'Fixture.' },
      engineering: { enabled: false, disabledReason: 'Disabled.', artifacts: [], decisions: [] },
      live: { enabled: false, disabledReason: 'Disabled.', activeSessions: 0, usage: { state: 'unknown', inputTokens: null, outputTokens: null, activeRooms: 0, maxRooms: 1, note: 'Disabled.' } },
      memory: { enabled: memoryEnabled, disabledReason: 'Memory feature disabled by default.', mountId: 'surface-memory-mount', componentMounted: memoryEnabled, ownerTrack: 'C29' },
      connect: { enabled: false, disabledReason: 'Disabled.', loopbackOnly: true, publicListenerAllowed: false, remoteAccessEnabled: false, boundOrigin: 'http://127.0.0.1', requiredGates: [], configuredConnectors: [] }
    };
  }

  function sendJson(res, status, data) {
    const body = JSON.stringify({ schemaVersion: 1, data });
    res.writeHead(status, {
      'Content-Type': 'application/json; charset=utf-8',
      'Cache-Control': 'no-store',
      'X-Content-Type-Options': 'nosniff',
      'X-Frame-Options': 'DENY',
      'Referrer-Policy': 'no-referrer',
      'Content-Security-Policy': "default-src 'none'; script-src 'self'; style-src 'self'; connect-src 'self'; base-uri 'none'; frame-ancestors 'none'; form-action 'self'"
    });
    res.end(body);
  }

  async function readBody(req) {
    const chunks = [];
    for await (const c of req) chunks.push(c);
    return JSON.parse(Buffer.concat(chunks).toString('utf8'));
  }

  const server = http.createServer(async (req, res) => {
    const url = new URL(req.url, 'http://127.0.0.1');
    const pathname = url.pathname;

    // Serve C24 shell + C29 memory-ui.mjs under same-origin strict CSP
    if (pathname === '/collaboration/' || pathname === '/collaboration/index.html') {
      res.writeHead(200, {
        'Content-Type': 'text/html; charset=utf-8',
        'Cache-Control': 'no-store',
        'X-Content-Type-Options': 'nosniff',
        'Content-Security-Policy': "default-src 'none'; script-src 'self'; style-src 'self'; connect-src 'self'; base-uri 'none'; frame-ancestors 'none'; form-action 'self'"
      });
      res.end(readFileSync(path.join(webRoot, 'index.html'), 'utf8'));
      return;
    }

    if (pathname === '/collaboration/features/memory/memory-ui.mjs') {
      res.writeHead(200, {
        'Content-Type': 'application/javascript; charset=utf-8',
        'Cache-Control': 'no-store',
        'X-Content-Type-Options': 'nosniff'
      });
      res.end(readFileSync(memoryUiPath, 'utf8'));
      return;
    }

    if (pathname.startsWith('/collaboration/') && !pathname.startsWith('/collaboration/api/')) {
      const name = pathname.slice('/collaboration/'.length);
      const filePath = path.join(webRoot, name);
      if (existsSync(filePath)) {
        const ct = name.endsWith('.css') ? 'text/css; charset=utf-8' : 'application/javascript; charset=utf-8';
        res.writeHead(200, { 'Content-Type': ct, 'Cache-Control': 'no-store', 'X-Content-Type-Options': 'nosniff' });
        res.end(readFileSync(filePath, 'utf8'));
        return;
      }
    }

    // Minimal v1 + C24 workspace fixture endpoints
    if (pathname === '/api/v1/collaboration/rooms' || pathname === '/api/v1/collaboration/agents') {
      return sendJson(res, 200, []);
    }
    if (pathname === '/api/v1/collaboration/workspace') {
      return sendJson(res, 200, makeOverview());
    }

    // C29 Memory endpoints
    if (pathname.startsWith('/api/v1/collaboration/memory')) {
      if (req.method !== 'GET' && req.headers['x-poe-operator'] !== '1') {
        return sendJson(res, 403, { code: 'denied', detail: 'missing csrf header' });
      }
      if (!memoryEnabled) {
        return sendJson(res, 403, { code: 'denied', detail: 'memory.feature_disabled' });
      }

      if (pathname === '/api/v1/collaboration/memory/state' && req.method === 'GET') {
        const all = computePersonalNotes();
        return sendJson(res, 200, {
          enabled: true,
          consent,
          scopes: ['personal', 'project'],
          conflictCount: all.filter(n => n.conflictState === 'conflicting').length,
          disclosures: [...disclosures.values()]
        });
      }

      if (pathname === '/api/v1/collaboration/memory/consent' && req.method === 'POST') {
        const env = await readBody(req);
        consent = { ...consent, granted: Boolean(env.data.granted), revision: consent.revision + 1 };
        return sendJson(res, 200, consent);
      }

      if (pathname === '/api/v1/collaboration/memory/notes' && req.method === 'GET') {
        const scope = url.searchParams.get('scope');
        const q = (url.searchParams.get('q') || '').toLowerCase();
        const conflictsOnly = url.searchParams.get('conflictsOnly') === 'true';
        if (scope === 'project') {
          let rows = projectNotes;
          if (q) rows = rows.filter(n => n.title.toLowerCase().includes(q) || n.body.toLowerCase().includes(q));
          if (conflictsOnly) rows = [];
          return sendJson(res, 200, rows);
        }
        if (personalNotesDelayMs > 0) {
          await new Promise(r => setTimeout(r, personalNotesDelayMs));
        }
        let rows = computePersonalNotes().filter(n => !n.supersededByNoteId);
        if (q) rows = rows.filter(n => n.title.toLowerCase().includes(q) || n.body.toLowerCase().includes(q) || (n.topicKey || '').toLowerCase().includes(q));
        if (conflictsOnly) rows = rows.filter(n => n.conflictState === 'conflicting');
        return sendJson(res, 200, rows);
      }

      if (pathname === '/api/v1/collaboration/memory/notes' && req.method === 'POST') {
        const env = await readBody(req);
        const d = env.data;
        createRequests.push({ idempotencyKey: d.idempotencyKey, noteId: d.noteId, title: d.title });
        if (!consent.granted) return sendJson(res, 403, { code: 'denied', detail: 'consent required' });
        if (d.scope !== 'personal') return sendJson(res, 403, { code: 'denied', detail: 'scope must be personal' });

        let created;
        if (idempotencyReceipts.has(d.idempotencyKey)) {
          created = computePersonalNotes().find(n => n.noteId === idempotencyReceipts.get(d.idempotencyKey));
        } else {
          const item = {
            noteId: d.noteId,
            scope: 'personal',
            version: 1,
            kind: d.kind,
            title: d.title,
            body: d.body,
            topicKey: d.topicKey,
            classification: d.classification,
            validUntil: d.validUntil,
            retainUntil: d.retainUntil,
            disclosureMode: d.disclosureMode,
            allowedProviderIds: d.disclosureMode === 'approvedProvidersOnly' ? [PROVIDER_A] : (d.allowedProviderIds || []),
            provenance: { kind: d.provenanceKind, approvedByOperatorId: operatorId, approvedUtc: '2026-06-01T12:00:00Z', explicitOperatorApproval: true },
            conflictState: 'none',
            conflictingNoteIds: [],
            supersededByNoteId: null,
            resolutionReason: null,
            stale: false,
            createdUtc: '2026-06-01T12:00:00Z',
            updatedUtc: '2026-06-01T12:00:00Z'
          };
          notes.set(item.noteId, item);
          idempotencyReceipts.set(d.idempotencyKey, item.noteId);
          created = computePersonalNotes().find(n => n.noteId === item.noteId);
        }

        if (dropNextCreateResponse) {
          dropNextCreateResponse = false;
          // Simulate a truncated/lost response after server already committed!
          res.writeHead(200, { 'Content-Type': 'application/json; charset=utf-8', 'Cache-Control': 'no-store' });
          res.end('{"schemaVersion":1,"data":');
          return;
        }
        return sendJson(res, 201, created);
      }

      const resolveMatch = pathname.match(/^\/api\/v1\/collaboration\/memory\/notes\/([^/]+)\/resolve-conflict$/);
      if (resolveMatch && req.method === 'POST') {
        const winId = resolveMatch[1];
        const env = await readBody(req);
        const winner = notes.get(winId);
        if (!winner || winner.version !== env.data.winningExpectedVersion) {
          return sendJson(res, 409, { code: 'conflict', detail: 'stale version' });
        }
        for (const sup of env.data.supersededNotes) {
          const loser = notes.get(sup.noteId);
          if (!loser || loser.version !== sup.expectedVersion) {
            return sendJson(res, 409, { code: 'conflict', detail: 'stale superseded' });
          }
          notes.set(sup.noteId, { ...loser, version: loser.version + 1, supersededByNoteId: winId, resolutionReason: env.data.reason });
        }
        notes.set(winId, { ...winner, version: winner.version + 1, body: env.data.updatedWinningBody || winner.body, resolutionReason: env.data.reason });
        return sendJson(res, 200, computePersonalNotes().find(n => n.noteId === winId));
      }

      const noteMatch = pathname.match(/^\/api\/v1\/collaboration\/memory\/notes\/([^/]+)$/);
      if (noteMatch && req.method === 'GET') {
        const id = noteMatch[1];
        const scope = url.searchParams.get('scope');
        if (scope !== 'personal') return sendJson(res, 404, { code: 'notFound', detail: 'not found' });
        const found = computePersonalNotes().find(n => n.noteId === id);
        if (!found) return sendJson(res, 404, { code: 'notFound', detail: 'not found' });
        return sendJson(res, 200, found);
      }

      if (noteMatch && req.method === 'PUT') {
        const id = noteMatch[1];
        const env = await readBody(req);
        if (env.data.disclosureMode === 'localOnly' && Array.isArray(env.data.allowedProviderIds) && env.data.allowedProviderIds.length > 0) {
          return sendJson(res, 400, { code: 'invalidInput', detail: 'localOnly cannot carry allowedProviderIds' });
        }
        const existing = notes.get(id);
        if (!existing || existing.version !== env.data.expectedVersion) {
          return sendJson(res, 409, { code: 'conflict', detail: 'stale version' });
        }
        notes.set(id, {
          ...existing,
          version: existing.version + 1,
          title: env.data.title,
          body: env.data.body,
          topicKey: env.data.topicKey,
          validUntil: env.data.validUntil,
          retainUntil: env.data.retainUntil,
          disclosureMode: env.data.disclosureMode,
          allowedProviderIds: env.data.allowedProviderIds || []
        });
        return sendJson(res, 200, computePersonalNotes().find(n => n.noteId === id));
      }

      if (noteMatch && req.method === 'DELETE') {
        if (req.headers['x-poe-confirm-delete'] !== '1') {
          return sendJson(res, 403, { code: 'denied', detail: 'delete confirmation required' });
        }
        const id = noteMatch[1];
        const ver = Number(url.searchParams.get('expectedVersion'));
        const existing = notes.get(id);
        if (!existing || existing.version !== ver) {
          return sendJson(res, 409, { code: 'conflict', detail: 'stale version' });
        }
        notes.delete(id);
        return sendJson(res, 200, { noteId: id, deleted: true });
      }

      if (pathname === '/api/v1/collaboration/memory/disclosures' && req.method === 'POST') {
        const env = await readBody(req);
        const d = env.data;
        const prev = disclosures.get(d.providerId);
        const rule = {
          providerId: d.providerId,
          allowed: Boolean(d.allowed),
          maxClassification: d.maxClassification,
          allowedKinds: d.allowedKinds,
          expiresUtcDay: d.expiresUtcDay,
          revision: (prev?.revision ?? 0) + 1,
          updatedUtc: '2026-06-01T12:00:00Z'
        };
        disclosures.set(d.providerId, rule);
        return sendJson(res, 200, rule);
      }

      if (pathname === '/api/v1/collaboration/memory/disclosures/revoke-all' && req.method === 'POST') {
        let count = 0;
        for (const [pid, rule] of disclosures.entries()) {
          if (rule.allowed) {
            disclosures.set(pid, { ...rule, allowed: false, revision: rule.revision + 1 });
            count++;
          }
        }
        return sendJson(res, 200, { revokedCount: count });
      }

      const revokeMatch = pathname.match(/^\/api\/v1\/collaboration\/memory\/disclosures\/([^/]+)\/revoke$/);
      if (revokeMatch && req.method === 'POST') {
        const pid = revokeMatch[1];
        const prev = disclosures.get(pid);
        const rule = {
          providerId: pid,
          allowed: false,
          maxClassification: 'nonSensitive',
          allowedKinds: [],
          expiresUtcDay: '2026-06-01',
          revision: (prev?.revision ?? 0) + 1,
          updatedUtc: '2026-06-01T12:00:00Z'
        };
        disclosures.set(pid, rule);
        return sendJson(res, 200, rule);
      }

      if (pathname === '/api/v1/collaboration/memory/export' && req.method === 'POST') {
        return sendJson(res, 200, {
          schemaVersion: 1,
          scope: 'personal',
          ownerOperatorId: operatorId,
          consent,
          exportedUtc: '2026-06-01T12:00:00Z',
          notes: computePersonalNotes(),
          disclosures: [...disclosures.values()]
        });
      }
    }

    res.writeHead(404);
    res.end('Not found');
  });

  return {
    server,
    setEnabled(val) { memoryEnabled = val; },
    setDropNextCreate(val) { dropNextCreateResponse = val; },
    setPersonalNotesDelay(ms) { personalNotesDelayMs = ms; },
    getCreateRequests: () => [...createRequests],
    getNotesCount: () => notes.size
  };
}

async function launchChrome() {
  // Chrome 136 and later ignore the debugging port on the default profile.
  const profile = mkdtempSync(path.join(tmpdir(), 'poe-browser-'));
  const proc = spawn(chromePath, [
    '--headless=new',
    '--no-sandbox',
    '--disable-gpu',
    '--disable-dev-shm-usage',
    '--remote-debugging-port=0',
    '--user-data-dir=' + profile,
    'about:blank'
  ], { stdio: ['ignore', 'pipe', 'pipe'] });

  const wsUrl = await new Promise((resolve, reject) => {
    let stderr = '';
    const timer = setTimeout(() => reject(new Error('Chrome startup timeout: ' + stderr)), 15000);
    proc.stderr.on('data', chunk => {
      stderr += chunk.toString();
      const match = stderr.match(/DevTools listening on (ws:\/\/[^\s]+)/);
      if (match) { clearTimeout(timer); resolve(match[1]); }
    });
    proc.once('exit', code => { clearTimeout(timer); reject(new Error(`Chrome exited ${code}: ${stderr}`)); });
  });

  const targets = await (await fetch(wsUrl.replace(/^ws:/, 'http:').replace(/\/devtools\/browser\/.*/, '/json/list'))).json();
  const pageTarget = targets.find(t => t.type === 'page') ?? targets[0];
  const ws = new WebSocket(pageTarget.webSocketDebuggerUrl);
  await new Promise((resolve, reject) => { ws.onopen = resolve; ws.onerror = reject; });

  let nextId = 1;
  const inflight = new Map();
  const exceptions = [];
  ws.onmessage = ev => {
    const msg = JSON.parse(ev.data);
    if (msg.id && inflight.has(msg.id)) {
      const { resolve, reject } = inflight.get(msg.id);
      inflight.delete(msg.id);
      if (msg.error) reject(new Error(msg.error.message));
      else resolve(msg.result);
    } else if (msg.method === 'Runtime.exceptionThrown') {
      exceptions.push(msg.params?.exceptionDetails?.text || 'exception');
    }
  };

  const send = (method, params = {}) => new Promise((resolve, reject) => {
    const id = nextId++;
    inflight.set(id, { resolve, reject });
    ws.send(JSON.stringify({ id, method, params }));
  });

  const evalJs = async expression => {
    const res = await send('Runtime.evaluate', { expression, awaitPromise: true, returnByValue: true });
    if (res.exceptionDetails) throw new Error(res.exceptionDetails.text + ': ' + JSON.stringify(res.exceptionDetails.exception));
    return res.result?.value;
  };

  await send('Page.enable');
  await send('Runtime.enable');

  return {
    send,
    evalJs,
    exceptions,
    async close() {
      try { ws.close(); } catch {}
      proc.kill('SIGTERM');
      await new Promise(r => proc.once('exit', r));
      rmSync(profile, { recursive: true, force: true, maxRetries: 10 });
    }
  };
}

async function waitFor(fn, label, timeoutMs = 8000) {
  const start = Date.now();
  while (Date.now() - start < timeoutMs) {
    const v = await fn();
    if (v) return v;
    await new Promise(r => setTimeout(r, 50));
  }
  throw new Error('Timed out waiting for: ' + label);
}

const fixture = createFixtureServer();
await new Promise(r => fixture.server.listen(0, '127.0.0.1', r));
const { port } = fixture.server.address();
const baseUrl = `http://127.0.0.1:${port}/collaboration/#surface=memory`;

const chrome = await launchChrome();
try {
  // Desktop viewport 1280x900
  await chrome.send('Emulation.setDeviceMetricsOverride', { width: 1280, height: 900, deviceScaleFactor: 1, mobile: false });
  await chrome.send('Page.navigate', { url: baseUrl });
  await waitFor(() => chrome.evalJs(`Boolean(document.getElementById('surface-memory-mount'))`), 'memory mount slot');

  // Register C29 memory feature into C24 workspace while feature is DISABLED by default
  await chrome.evalJs(`(async () => {
    const ws = await import('/collaboration/workspace.mjs');
    const mem = await import('/collaboration/features/memory/memory-ui.mjs');
    window.__c29Unregister = ws.registerMemoryFeature(mem.createMemoryFeature());
    return true;
  })()`);

  // Disabled by default -> mount slot MUST remain hidden and unmounted!
  const disabledState = await chrome.evalJs(`(() => {
    const slot = document.getElementById('surface-memory-mount');
    return { hidden: slot.hidden, hasC29: Boolean(slot.querySelector('[data-memory-ui="c29"]')) };
  })()`);
  assert.equal(disabledState.hidden, true, 'Memory slot must stay hidden when feature disabled');
  assert.equal(disabledState.hasC29, false, 'C29 UI must not mount when feature disabled');

  // Enable memory feature and trigger workspace refresh -> mounts C29 inside #surface-memory-mount
  fixture.setEnabled(true);
  await chrome.evalJs(`(async () => {
    const ws = await import('/collaboration/workspace.mjs');
    await ws.getWorkspaceInstance().refreshOverview();
  })()`);
  await waitFor(() => chrome.evalJs(`document.querySelector('[data-consent-status]')?.dataset.consentStatus === 'revoked'`), 'C29 state loaded');

  // Grant personal consent
  await chrome.evalJs(`document.querySelector('[data-action="grant-consent"]').click()`);
  await waitFor(() => chrome.evalJs(`document.querySelector('[data-consent-status]')?.dataset.consentStatus === 'granted'`), 'consent granted');

  // Test lost POST response retry: create Note 1 with XSS payload, drop first HTTP response, retry -> MUST send ONE idempotency key and store ONE note!
  fixture.setDropNextCreate(true);
  await chrome.evalJs(`(() => {
    const form = document.querySelector('[data-create-note-form]');
    const inputs = form.querySelectorAll('input, textarea, select');
    const [titleIn, topicIn, kindSel, discSel, bodyIn, approveChk] = inputs;
    titleIn.value = ${JSON.stringify('Editor A ' + XSS_PAYLOAD)};
    titleIn.dispatchEvent(new Event('input'));
    topicIn.value = 'pref.editor';
    topicIn.dispatchEvent(new Event('input'));
    bodyIn.value = ${JSON.stringify('Prefer Vim ' + XSS_PAYLOAD)};
    bodyIn.dispatchEvent(new Event('input'));
    approveChk.checked = true;
    approveChk.dispatchEvent(new Event('change'));
    form.querySelector('button[type="submit"]').click();
  })()`);
  await waitFor(() => chrome.evalJs(`document.querySelector('[data-memory-status]')?.dataset.memoryStatus === 'error'`), 'lost POST error shown');

  // Retry submit without changing form -> reuses exact same idempotencyKey!
  await chrome.evalJs(`document.querySelector('[data-create-note-form] button[type="submit"]').click()`);
  await waitFor(() => chrome.evalJs(`document.querySelectorAll('[data-select-note]').length === 1`), 'note 1 created after retry');

  const createReqs = fixture.getCreateRequests();
  assert.equal(createReqs.length, 2, 'Expected 2 POST attempts for lost-response retry');
  assert.equal(createReqs[0].idempotencyKey, createReqs[1].idempotencyKey, 'Retry MUST reuse exact original idempotencyKey');
  assert.equal(createReqs[0].noteId, createReqs[1].noteId, 'Retry MUST reuse exact original noteId');
  assert.equal(fixture.getNotesCount(), 1, 'Server must contain exactly ONE created note');

  // Verify XSS payload rendered verbatim as text, never executed!
  const xssCheck1 = await chrome.evalJs(`({ xss: document.body.dataset.xss || '', text: document.querySelector('[data-note-body]')?.textContent || '' })`);
  assert.equal(xssCheck1.xss, '', 'XSS payload must never execute');
  assert.ok(xssCheck1.text.includes(XSS_PAYLOAD), 'XSS payload must be safely rendered via textContent');

  // Verify background C24 workspace refresh does NOT steal focus from form input!
  await chrome.evalJs(`(() => {
    const titleIn = document.querySelector('[data-create-note-form] input');
    titleIn.focus();
  })()`);
  await chrome.evalJs(`(async () => {
    const ws = await import('/collaboration/workspace.mjs');
    await ws.getWorkspaceInstance().refreshOverview();
  })()`);
  const focusPreserved = await chrome.evalJs(`document.activeElement === document.querySelector('[data-create-note-form] input')`);
  assert.equal(focusPreserved, true, 'Unchanged C24 background refresh must not clobber C29 form input focus');

  // Create conflicting Note 2 on same topicKey "pref.editor" with approvedProvidersOnly (server pins PROVIDER_A)
  await chrome.evalJs(`(() => {
    const form = document.querySelector('[data-create-note-form]');
    const [titleIn, topicIn, , discSel, bodyIn, approveChk] = form.querySelectorAll('input, textarea, select');
    titleIn.value = 'Editor B';
    titleIn.dispatchEvent(new Event('input'));
    topicIn.value = 'pref.editor';
    topicIn.dispatchEvent(new Event('input'));
    discSel.value = 'approvedProvidersOnly';
    discSel.dispatchEvent(new Event('change'));
    bodyIn.value = 'Prefer VS Code';
    bodyIn.dispatchEvent(new Event('input'));
    approveChk.checked = true;
    approveChk.dispatchEvent(new Event('change'));
    form.querySelector('button[type="submit"]').click();
  })()`);
  await waitFor(() => chrome.evalJs(`document.querySelectorAll('[data-conflict-state="conflicting"]').length === 2`), '2 conflicting notes displayed');

  // Async scope-switch race test (Audit Finding #1):
  // Trigger slow 250ms personal search, IMMEDIATELY click Project tab -> personal notes must NEVER render in Project tab!
  fixture.setPersonalNotesDelay(250);
  await chrome.evalJs(`(() => {
    document.querySelector('[data-memory-search-form] button[type="submit"]').click();
    document.querySelector('[data-scope-tab="project"]').click();
  })()`);
  // Immediately after clicking Project tab, zero personal rows may be present (synchronously cleared!)
  const immediateBleed = await chrome.evalJs(`document.querySelectorAll('[data-note-scope="personal"]').length`);
  assert.equal(immediateBleed, 0, 'Switching to Project tab must synchronously clear personal notes');
  await waitFor(() => chrome.evalJs(`document.querySelector('[data-active-scope]')?.dataset.activeScope === 'project' && document.querySelectorAll('[data-note-scope="project"]').length === 1`), 'project scope loaded');
  // Wait beyond the 250ms stale personal response window -> still ZERO personal notes in Project tab!
  await new Promise(r => setTimeout(r, 350));
  fixture.setPersonalNotesDelay(0);
  const projectIsolation = await chrome.evalJs(`({
    activeScope: document.querySelector('[data-active-scope]')?.dataset.activeScope,
    personalRowsInProject: document.querySelectorAll('[data-note-scope="personal"]').length,
    projectRows: document.querySelectorAll('[data-note-scope="project"]').length,
    createFormInProject: Boolean(document.querySelector('[data-create-note-form]'))
  })`);
  assert.equal(projectIsolation.activeScope, 'project', 'Must stay on Project tab');
  assert.equal(projectIsolation.personalRowsInProject, 0, 'Late personal response must NEVER overwrite Project tab');
  assert.equal(projectIsolation.projectRows, 1, 'Project note must remain rendered');
  assert.equal(projectIsolation.createFormInProject, false, 'Personal create form must not appear in Project tab');

  // Switch back to Personal tab, filter search to ONLY "VS Code" (hiding Editor A), and resolve conflict!
  // UI must fetch hidden sibling Editor A via GET /notes/{id}?scope=personal instead of dropping it!
  await chrome.evalJs(`document.querySelector('[data-scope-tab="personal"]').click()`);
  await waitFor(() => chrome.evalJs(`document.querySelectorAll('[data-conflict-state="conflicting"]').length === 2`), 'personal conflicts restored');
  await chrome.evalJs(`(() => {
    const form = document.querySelector('[data-memory-search-form]');
    const inp = form.querySelector('input[type="search"]');
    inp.value = 'VS Code';
    inp.dispatchEvent(new Event('input'));
    form.querySelector('button[type="submit"]').click();
  })()`);
  await waitFor(() => chrome.evalJs(`document.querySelectorAll('[data-select-note]').length === 1`), 'filtered to Editor B only');
  await chrome.evalJs(`document.querySelector('[data-select-note]').click()`);
  await waitFor(() => chrome.evalJs(`Boolean(document.querySelector('[data-conflict-panel]'))`), 'conflict resolution panel visible');
  await chrome.evalJs(`(() => {
    const inp = document.querySelector('[data-conflict-panel] input');
    inp.value = 'Standardized on VS Code';
    inp.dispatchEvent(new Event('input'));
    document.querySelector('[data-action="resolve-conflict"]').click();
  })()`);
  await waitFor(() => chrome.evalJs(`document.querySelectorAll('[data-conflict-state="conflicting"]').length === 0 && document.querySelector('[data-memory-status]')?.textContent.includes('Conflict resolved')`), 'filtered conflict resolved completely');

  // Clear search and test editing provider-pinned Editor B to downgrade back to localOnly (Audit Finding #6)!
  await chrome.evalJs(`(() => {
    const form = document.querySelector('[data-memory-search-form]');
    const inp = form.querySelector('input[type="search"]');
    inp.value = '';
    inp.dispatchEvent(new Event('input'));
    form.querySelector('button[type="submit"]').click();
  })()`);
  await waitFor(() => chrome.evalJs(`Boolean(document.querySelector('[data-edit-note-form]'))`), 'edit form visible');
  await chrome.evalJs(`(() => {
    const form = document.querySelector('[data-edit-note-form]');
    const disc = form.querySelector('[data-edit-field="disclosureMode"]');
    disc.value = 'localOnly';
    disc.dispatchEvent(new Event('change'));
    form.querySelector('button[type="submit"]').click();
  })()`);
  await waitFor(() => chrome.evalJs(`document.querySelector('[data-memory-status]')?.textContent.includes('Updated personal note to v3')`), 'downgrade to localOnly succeeded');

  // Allow provider disclosure, then instantly revoke it
  await chrome.evalJs(`(() => {
    const form = document.querySelector('[data-disclosure-form]');
    const inp = form.querySelector('input');
    inp.value = ${JSON.stringify(PROVIDER_A)};
    inp.dispatchEvent(new Event('input'));
    form.querySelector('button[type="submit"]').click();
  })()`);
  await waitFor(() => chrome.evalJs(`Boolean(document.querySelector('[data-revoke-provider="${PROVIDER_A}"]'))`), 'provider disclosure added');
  await chrome.evalJs(`document.querySelector('[data-revoke-provider="${PROVIDER_A}"]').click()`);
  await waitFor(() => chrome.evalJs(`!document.querySelector('[data-revoke-provider="${PROVIDER_A}"]') && document.querySelector('[data-provider-id="${PROVIDER_A}"]')?.textContent.includes('Revoked')`), 'provider disclosure revoked');

  // Export personal memory JSON
  await chrome.evalJs(`document.querySelector('[data-action="export-personal"]').click()`);
  await waitFor(() => chrome.evalJs(`Boolean(document.querySelector('[data-export-output]'))`), 'export output displayed');
  const exportedText = await chrome.evalJs(`document.querySelector('[data-export-output]').textContent`);
  assert.ok(exportedText.includes('Editor B') && !exportedText.includes('Project Decision (C14)'), 'Export must contain personal notes and zero project notes');

  // Two-step confirmed delete -> also clears stale export output from DOM!
  await chrome.evalJs(`document.querySelector('[data-action="request-delete"]').click()`);
  await waitFor(() => chrome.evalJs(`Boolean(document.querySelector('[data-action="confirm-delete"]'))`), 'confirm delete button shown');
  await chrome.evalJs(`document.querySelector('[data-action="confirm-delete"]').click()`);
  await waitFor(() => chrome.evalJs(`document.querySelectorAll('[data-select-note]').length === 0`), 'note permanently deleted');
  const exportCleared = await chrome.evalJs(`!document.querySelector('[data-export-output]')`);
  assert.equal(exportCleared, true, 'Stale export JSON must be cleared from DOM after deleting a note');

  // Narrow mobile viewport 390x844 overflow check
  await chrome.send('Emulation.setDeviceMetricsOverride', { width: 390, height: 844, deviceScaleFactor: 1, mobile: true });
  const overflow = await chrome.evalJs(`document.documentElement.scrollWidth <= window.innerWidth + 1`);
  assert.equal(overflow, true, 'Narrow 390px viewport should not overflow horizontally');

  // Disable feature -> C29 unmounts cleanly and hides slot
  fixture.setEnabled(false);
  await chrome.evalJs(`(async () => {
    const ws = await import('/collaboration/workspace.mjs');
    await ws.getWorkspaceInstance().refreshOverview();
  })()`);
  const afterDisable = await chrome.evalJs(`(() => {
    const slot = document.getElementById('surface-memory-mount');
    return { hidden: slot.hidden, children: slot.children.length, xss: document.body.dataset.xss || '' };
  })()`);
  assert.equal(afterDisable.hidden, true, 'Memory slot must hide when feature disabled');
  assert.equal(afterDisable.children, 0, 'C29 unmount must clear mount slot');
  assert.equal(afterDisable.xss, '', 'Zero XSS across full browser lifecycle');
  assert.equal(chrome.exceptions.length, 0, `Zero browser runtime exceptions expected, got: ${chrome.exceptions.join('; ')}`);

  console.log('ALL C29 Chromium memory-browser.mjs checks PASSED (1280px & 390px)');
} finally {
  await chrome.close();
  fixture.server.close();
}
