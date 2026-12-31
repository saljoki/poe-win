import test from 'node:test';
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import {
  SURFACES,
  defaultOverview,
  formatUsageSummary,
  renderSurfaceTabs,
  syncMemoryPanel,
  unavailableOverview
} from '../../src/Poe.Collaboration.Web/wwwroot/surfaces.mjs';
import {
  DecisionAttemptTracker,
  fetchWorkspaceOverview,
  hasExplicitSurfaceHash,
  parseSurfaceFromHash,
  registerMemoryFeature,
  submitWorkspaceDecision,
  syncModeOptions
} from '../../src/Poe.Collaboration.Web/wwwroot/workspace.mjs';
import { fakeRoomService } from './fake.mjs';

test('all C24 web assets have no external URLs, HTML interpreters, eval, or inline handlers', async () => {
  for (const file of ['rooms.js', 'api.mjs', 'index.html', 'rooms.css', 'workspace.mjs', 'surfaces.mjs', 'alpha.mjs', 'alpha-ui.mjs', 'design.js',
    'design-side-by-side.css', 'design-native.css', 'design-ledger.css']) {
    const source = await readFile(new URL('../../src/Poe.Collaboration.Web/wwwroot/' + file, import.meta.url), 'utf8');
    assert.doesNotMatch(source, /https?:\/\/|\.innerHTML|insertAdjacentHTML|document\.write|\beval\s*\(|<[^>]+\son\w+=/i, `forbidden pattern in ${file}`);
  }
});

test('workspace defines all five required surfaces with Collaborate enabled and v2 surfaces disabled by default', () => {
  assert.deepEqual(SURFACES.map(s => s.id), ['collaborate', 'engineering', 'live', 'memory', 'connect']);
  const overview = defaultOverview();
  assert.equal(overview.surfaces.find(s => s.id === 'collaborate').enabled, true);
  for (const id of ['engineering', 'live', 'memory', 'connect']) {
    assert.equal(overview.surfaces.find(s => s.id === id).enabled, false, `${id} must default disabled`);
  }
  assert.equal(overview.connect.loopbackOnly, true);
  assert.equal(overview.connect.publicListenerAllowed, false);
  assert.equal(overview.connect.remoteAccessEnabled, false);
  assert.equal(overview.memory.mountId, 'surface-memory-mount');
  assert.equal(overview.memory.ownerTrack, 'C29');
});

test('usage formatter keeps unknown, partial, and measured usage strictly distinguishable', () => {
  const unknown = formatUsageSummary({ state: 'unknown', inputTokens: 0, outputTokens: 0, activeRooms: 1, maxRooms: 1, note: 'Unreported' });
  assert.equal(unknown.stateLabel, 'Unknown');
  assert.equal(unknown.inputLabel, 'Unknown');
  assert.equal(unknown.outputLabel, 'Unknown');

  const partial = formatUsageSummary({ state: 'partial', inputTokens: 72, outputTokens: null, activeRooms: 1, maxRooms: 2, note: 'Partial' });
  assert.equal(partial.stateLabel, 'Partial (incomplete)');
  assert.equal(partial.inputLabel, '72 reported · partial');
  assert.equal(partial.outputLabel, 'Unknown');

  const measured = formatUsageSummary({ state: 'measured', inputTokens: 120, outputTokens: 45, activeRooms: 1, maxRooms: 2, note: 'Complete' });
  assert.equal(measured.stateLabel, 'Measured');
  assert.equal(measured.inputLabel, '120');
  assert.equal(measured.outputLabel, '45');
});

test('hash routing is stable for all five surfaces and distinguishes explicit surface hashes from room UUIDs', () => {
  for (const id of ['collaborate', 'engineering', 'live', 'memory', 'connect']) {
    assert.equal(parseSurfaceFromHash(`#surface=${id}`), id);
    assert.equal(hasExplicitSurfaceHash(`#surface=${id}`), true);
  }
  assert.equal(parseSurfaceFromHash('#12000000-0000-4000-8000-000000000001'), 'collaborate');
  assert.equal(hasExplicitSurfaceHash('#12000000-0000-4000-8000-000000000001'), false);
  assert.equal(parseSurfaceFromHash('#surface=../../admin'), 'collaborate');
  assert.equal(hasExplicitSurfaceHash('#surface=../../admin'), false);
  assert.equal(parseSurfaceFromHash(''), 'collaborate');
  assert.equal(hasExplicitSurfaceHash(''), false);
});

test('tabs: only surfaces that are on, plus the open one; one tab shows no bar; an unread overview keeps them', () => {
  const saved = globalThis.document;
  globalThis.document = createFakeDocument();
  try {
    const bar = document.createElement('div');
    const on = (...ids) => ({ surfaces: SURFACES.map(s => ({ id: s.id, enabled: s.id === 'collaborate' || ids.includes(s.id), reason: '' })) });
    const shown = (overview, active = 'collaborate') => {
      renderSurfaceTabs(bar, overview, active, () => {});
      return [bar.hidden, ...bar.children.filter(b => !b.hidden).map(b => b.id.slice(4))];
    };
    assert.deepEqual(shown(defaultOverview()), [true, 'collaborate']);
    assert.deepEqual(shown(unavailableOverview('x')), [true, 'collaborate'], 'a lost connection adds no tab');
    assert.deepEqual(shown(on('memory')), [false, 'collaborate', 'memory']);
    const first = [...bar.children];
    assert.deepEqual(shown(unavailableOverview('x')), [false, 'collaborate', 'memory'], 'nor does it take one away');
    assert.deepEqual(shown(on('memory', 'engineering')), [false, 'collaborate', 'engineering', 'memory']);
    assert.deepEqual(shown(on(), 'live'), [false, 'collaborate', 'live'], 'a link to a surface that is off shows its tab');
    assert.deepEqual(shown(on()), [true, 'collaborate'], 'and leaving it takes the tab away');
    assert.deepEqual([...bar.children], first, 'the buttons are the same ones throughout, so the keyboard stays where it is');
  } finally { globalThis.document = saved; }
});

test('no text on a page speaks of build tracks', () => {
  const text = JSON.stringify([defaultOverview(), unavailableOverview()], (k, v) => k === 'ownerTrack' ? undefined : v);
  assert.doesNotMatch(text, /\bC\d\d\b/);
});

test('mode dropdown stays Roundtable-only for v1 POST /rooms even when rooms.strategies is advertised, and every option creates a room', async () => {
  const options = [];
  const fakeSelect = {
    options,
    value: 'roundtable',
    replaceChildren(...nodes) { options.length = 0; options.push(...nodes); }
  };
  globalThis.Option = function Option(text, value) { return { text, value }; };
  try {
    syncModeOptions(fakeSelect, { capabilities: [], enabledModes: ['roundtable', 'debate', 'red-team'] });
    assert.deepEqual(options.map(o => o.value), ['roundtable']);

    // Even when host advertises rooms.strategies, v1 POST /rooms only accepts roundtable.
    syncModeOptions(fakeSelect, { capabilities: ['rooms.strategies'], enabledModes: ['roundtable', 'debate', 'lead-specialists', 'research', 'red-team'] });
    assert.deepEqual(options.map(o => o.value), ['roundtable']);

    const origin = 'http://127.0.0.1:4321';
    const service = fakeRoomService(origin);
    for (const opt of options) {
      const res = await service(new Request(origin + '/api/v1/collaboration/rooms', {
        method: 'POST',
        headers: { Origin: origin, 'X-Poe-Operator': '1', 'Content-Type': 'application/json' },
        body: JSON.stringify({
          schemaVersion: 1,
          data: {
            idempotencyKey: crypto.randomUUID(),
            projectId: null,
            title: 'Create check ' + opt.value,
            mode: opt.value,
            participants: [
              { agentId: '22000000-0000-4000-8000-000000000001', role: 'Lead' },
              { agentId: '22000000-0000-4000-8000-000000000002', role: 'Reviewer' }
            ],
            limits: { maxRounds: 3, maxTurns: 7, turnTimeoutSeconds: 720, roomTimeoutSeconds: 3600, contextBytes: 65536 },
            classification: 'nonSensitive'
          }
        })
      }), true);
      assert.equal(res.status, 201, `advertised mode ${opt.value} must succeed on POST /rooms`);
    }
  } finally {
    delete globalThis.Option;
  }
});

test('workspace overview degrades cleanly on v1-only 404 and decisions enforce CSRF header and valid UUID/action', async () => {
  const missing = await fetchWorkspaceOverview(async () => new Response('', { status: 404 }));
  assert.equal(missing, null);

  await assert.rejects(submitWorkspaceDecision('not-a-uuid', 'approve', async () => { throw new Error('must not fetch'); }));
  await assert.rejects(submitWorkspaceDecision('77000000-0000-4000-8000-000000000001', 'merge', async () => { throw new Error('must not fetch'); }));

  let captured = null;
  const result = await submitWorkspaceDecision('77000000-0000-4000-8000-000000000001', 'approve', async (url, init) => {
    captured = { url, init };
    return Response.json({ schemaVersion: 1, data: { decisionId: '77000000-0000-4000-8000-000000000001', status: 'approved', reason: 'operatorDecision' } });
  });
  assert.equal(result.status, 'approved');
  assert.equal(captured.init.method, 'POST');
  assert.equal(captured.init.credentials, 'same-origin');
  assert.equal(captured.init.redirect, 'error');
  assert.equal(captured.init.headers['X-Poe-Operator'], '1');
  const sent = JSON.parse(captured.init.body);
  assert.equal(sent.schemaVersion, 1);
  assert.equal(sent.data.action, 'approve');
});

test('DecisionAttemptTracker reuses exact idempotencyKey after dropped response, blocks double-clicks, and reconciles settled decisions', async () => {
  const decisionId = '77000000-0000-4000-8000-000000000001';
  const seenKeys = [];
  const receipts = new Map();
  let appliedCount = 0;
  let dropNext = true;

  const countingFetcher = async (_url, init) => {
    const body = JSON.parse(init.body).data;
    seenKeys.push(body.idempotencyKey);
    if (!receipts.has(body.idempotencyKey)) {
      appliedCount++;
      receipts.set(body.idempotencyKey, { decisionId, status: 'approved', reason: 'operatorDecision' });
    }
    if (dropNext) {
      dropNext = false;
      throw new TypeError('network drop after server applied decision');
    }
    return Response.json({ schemaVersion: 1, data: receipts.get(body.idempotencyKey) });
  };

  const tracker = new DecisionAttemptTracker(countingFetcher);

  // First click applies on server then drops reply.
  await assert.rejects(tracker.submit(decisionId, 'approve'), TypeError);
  assert.equal(appliedCount, 1);
  assert.equal(seenKeys.length, 1);

  // Retry sends the EXACT same idempotency key so server does not apply a second time.
  const retry = await tracker.submit(decisionId, 'approve');
  assert.equal(retry.skipped, false);
  assert.equal(retry.result.status, 'approved');
  assert.equal(seenKeys.length, 2);
  assert.equal(seenKeys[0], seenKeys[1], 'retry after dropped response must reuse the exact idempotencyKey');
  assert.equal(appliedCount, 1, 'idempotent retry must apply decision once');

  // Double-click while in flight is skipped and issues only one POST.
  let releaseInflight;
  let inflightCalls = 0;
  const slowTracker = new DecisionAttemptTracker(async () => {
    inflightCalls++;
    await new Promise(resolve => { releaseInflight = resolve; });
    return Response.json({ schemaVersion: 1, data: { decisionId, status: 'approved', reason: 'operatorDecision' } });
  });
  const first = slowTracker.submit(decisionId, 'approve');
  const second = await slowTracker.submit(decisionId, 'approve');
  assert.equal(second.skipped, true, 'concurrent duplicate click must be skipped');
  releaseInflight();
  const firstResult = await first;
  assert.equal(firstResult.skipped, false);
  assert.equal(inflightCalls, 1);

  // Reconciliation removes stale keys when overview marks decision settled.
  const dropTracker = new DecisionAttemptTracker(async () => { throw new TypeError('offline'); });
  await assert.rejects(dropTracker.submit(decisionId, 'reject'), TypeError);
  assert.equal(dropTracker.attempts.size, 1);
  dropTracker.reconcile({ engineering: { decisions: [{ decisionId, status: 'approved', actionAllowed: false }] } });
  assert.equal(dropTracker.attempts.size, 0, 'reconcile must drop attempts for externally settled decisions');

  // Settled receipt survives stale pending overview reads and blocks duplicate submissions.
  let staleCalls = 0;
  const staleTracker = new DecisionAttemptTracker(async () => {
    staleCalls++;
    return Response.json({ schemaVersion: 1, data: { decisionId, status: 'approved', reason: 'operatorDecision' } });
  });
  const approved = await staleTracker.submit(decisionId, 'approve');
  assert.equal(approved.skipped, false);
  assert.equal(approved.result.status, 'approved');
  const staleOverview = { engineering: { enabled: true, decisions: [{ decisionId, status: 'pending', actionAllowed: true }] } };
  const projected = staleTracker.applyToOverview(staleOverview);
  assert.equal(projected.engineering.decisions[0].status, 'approved');
  assert.equal(projected.engineering.decisions[0].actionAllowed, false);
  const secondAfterStale = await staleTracker.submit(decisionId, 'approve');
  assert.equal(secondAfterStale.skipped, true, 'settled decision must never issue a second POST after stale overview');
  assert.equal(staleCalls, 1);
});

test('DecisionAttemptTracker retains externally observed terminal decision across lost POST -> approved overview -> stale pending overview', async () => {
  const decisionId = '77000000-0000-4000-8000-000000000005';
  const keys = [];
  let applied = 0;
  const tracker = new DecisionAttemptTracker(async (_url, init) => {
    const body = JSON.parse(init.body);
    keys.push(body.data.idempotencyKey);
    applied++;
    throw new TypeError('connection dropped after server commit');
  });

  // 1. First approval commits on server and its response is lost.
  await assert.rejects(tracker.submit(decisionId, 'approve'), TypeError);
  assert.equal(applied, 1);
  assert.equal(keys.length, 1);
  assert.equal(tracker.attempts.size, 1);

  // 2. Next overview explicitly reports decision approved and non-actionable.
  const approvedOverview = {
    engineering: { enabled: true, decisions: [{ decisionId, status: 'approved', actionAllowed: false }] }
  };
  tracker.reconcile(approvedOverview);
  const afterApproved = tracker.applyToOverview(approvedOverview);
  assert.equal(tracker.attempts.size, 0);
  assert.equal(afterApproved.engineering.decisions[0].status, 'approved');
  assert.equal(afterApproved.engineering.decisions[0].actionAllowed, false);

  // 3. Later stale overview reports same decision pending and actionable -> must stay settled with 1 application, 1 key, no controls.
  const stalePendingOverview = {
    engineering: { enabled: true, decisions: [{ decisionId, status: 'pending', actionAllowed: true }] }
  };
  tracker.reconcile(stalePendingOverview);
  const afterStale = tracker.applyToOverview(stalePendingOverview);
  assert.equal(afterStale.engineering.decisions[0].status, 'approved');
  assert.equal(afterStale.engineering.decisions[0].actionAllowed, false);

  const retry = await tracker.submit(decisionId, 'approve');
  assert.equal(retry.skipped, true, 'settled overview observation must block subsequent POST');
  assert.equal(applied, 1);
  assert.equal(keys.length, 1);
});

test('DecisionAttemptTracker rejects mismatched-ID and nonterminal HTTP 200 receipts while preserving the original idempotencyKey', async () => {
  const decision2 = '77000000-0000-4000-8000-000000000002';
  const decision4 = '77000000-0000-4000-8000-000000000004';

  // Case A: HTTP 200 with wrong decisionId must reject, settle neither decision, and preserve key for retry.
  const mismatchKeys = [];
  let mismatchAttempt = 0;
  const mismatchTracker = new DecisionAttemptTracker(async (_url, init) => {
    const body = JSON.parse(init.body);
    mismatchKeys.push(body.data.idempotencyKey);
    mismatchAttempt++;
    if (mismatchAttempt === 1) {
      return Response.json({ schemaVersion: 1, data: { decisionId: decision4, status: 'approved', reason: 'operatorDecision' } });
    }
    return Response.json({ schemaVersion: 1, data: { decisionId: decision2, status: 'approved', reason: 'operatorDecision' } });
  });

  await assert.rejects(
    mismatchTracker.submit(decision2, 'approve'),
    err => err?.code === 'invalidResponse'
  );
  assert.equal(mismatchTracker.settled.has(decision2), false, 'mismatched receipt must not settle requested decision');
  assert.equal(mismatchTracker.settled.has(decision4), false, 'mismatched receipt must not settle foreign decision');
  assert.equal(mismatchTracker.attempts.size, 1, 'original attempt key must be preserved after mismatched receipt');

  const mismatchRetry = await mismatchTracker.submit(decision2, 'approve');
  assert.equal(mismatchRetry.skipped, false);
  assert.equal(mismatchRetry.result.decisionId, decision2);
  assert.equal(mismatchKeys.length, 2);
  assert.equal(mismatchKeys[0], mismatchKeys[1], 'retry after mismatched-ID HTTP 200 must reuse original idempotencyKey');

  // Case B: HTTP 200 with nonterminal status 'pending' must reject, not settle, and preserve key for retry.
  const pendingKeys = [];
  let pendingAttempt = 0;
  const pendingTracker = new DecisionAttemptTracker(async (_url, init) => {
    const body = JSON.parse(init.body);
    pendingKeys.push(body.data.idempotencyKey);
    pendingAttempt++;
    if (pendingAttempt === 1) {
      return Response.json({ schemaVersion: 1, data: { decisionId: decision2, status: 'pending', reason: 'stillPending' } });
    }
    return Response.json({ schemaVersion: 1, data: { decisionId: decision2, status: 'approved', reason: 'operatorDecision' } });
  });

  await assert.rejects(
    pendingTracker.submit(decision2, 'approve'),
    err => err?.code === 'invalidResponse'
  );
  assert.equal(pendingTracker.settled.has(decision2), false, 'nonterminal pending receipt must not settle decision');
  assert.equal(pendingTracker.attempts.size, 1, 'original attempt key must be preserved after nonterminal receipt');

  const pendingRetry = await pendingTracker.submit(decision2, 'approve');
  assert.equal(pendingRetry.skipped, false);
  assert.equal(pendingRetry.result.status, 'approved');
  assert.equal(pendingKeys.length, 2);
  assert.equal(pendingKeys[0], pendingKeys[1], 'retry after nonterminal HTTP 200 must reuse original idempotencyKey');
});

test('DecisionAttemptTracker preserves original retry key across temporary read-only and temporarily omitted overviews', async () => {
  for (const [label, intermediateOverview] of [
    ['pending with actionAllowed: false', {
      engineering: { enabled: true, decisions: [{ decisionId: '77000000-0000-4000-8000-000000000008', status: 'pending', actionAllowed: false }] }
    }],
    ['temporarily omitted from overview', {
      engineering: { enabled: true, decisions: [] }
    }]
  ]) {
    const decisionId = '77000000-0000-4000-8000-000000000008';
    const seenKeys = [];
    const receipts = new Map();
    let applied = 0;
    let dropFirst = true;
    const tracker = new DecisionAttemptTracker(async (_url, init) => {
      const body = JSON.parse(init.body);
      const key = body.data.idempotencyKey;
      seenKeys.push(key);
      if (!receipts.has(key)) {
        applied++;
        receipts.set(key, { decisionId, status: 'approved', reason: 'operatorDecision' });
      }
      if (dropFirst) {
        dropFirst = false;
        throw new TypeError('lost response after commit');
      }
      return Response.json({ schemaVersion: 1, data: receipts.get(key) });
    });

    await assert.rejects(tracker.submit(decisionId, 'approve'), TypeError);
    assert.equal(applied, 1);
    assert.equal(seenKeys.length, 1);

    tracker.reconcile(intermediateOverview);
    assert.equal(tracker.attempts.size, 1, `key must survive ${label}`);
    assert.equal(tracker.settled.has(decisionId), false, `${label} must not mark decision settled`);

    const actionableAgain = {
      engineering: { enabled: true, decisions: [{ decisionId, status: 'pending', actionAllowed: true }] }
    };
    tracker.reconcile(actionableAgain);
    const retry = await tracker.submit(decisionId, 'approve');
    assert.equal(retry.skipped, false);
    assert.equal(retry.result.status, 'approved');
    assert.equal(seenKeys.length, 2, `${label}: retry must send 2 POSTs total`);
    assert.equal(seenKeys[0], seenKeys[1], `${label}: retry must preserve exact original idempotencyKey`);
    assert.equal(applied, 1, `${label}: server must apply decision exactly once`);
  }
});

test('syncMemoryPanel mounts C29 once, preserves persistent slot across refreshes, updates in place, and unmounts cleanly when disabled', () => {
  function fakeNode(tag) {
    return {
      tagName: tag.toUpperCase(),
      id: '',
      className: '',
      textContent: '',
      hidden: false,
      dataset: {},
      children: [],
      attributes: new Map(),
      setAttribute(k, v) { this.attributes.set(k, v); },
      append(...nodes) { this.children.push(...nodes); },
      replaceChildren(...nodes) { this.children = [...nodes]; },
      querySelector(sel) {
        if (sel === '[data-memory-banner-host]') return this.children.find(c => c.dataset?.memoryBannerHost === '1') ?? null;
        if (sel === '[data-memory-mount-slot]') return this.children.find(c => c.dataset?.memoryMountSlot === '1') ?? null;
        return null;
      }
    };
  }
  const origDocument = globalThis.document;
  globalThis.document = { createElement: fakeNode };
  try {
    const container = fakeNode('section');
    let mountCount = 0;
    let updateCount = 0;
    let unmountCount = 0;
    let mountedSlotRef = null;
    const c29Component = {
      mount(slot) {
        mountCount++;
        mountedSlotRef = slot;
        const input = fakeNode('input');
        input.value = 'unsaved-note';
        slot.replaceChildren(input);
      },
      update() { updateCount++; },
      unmount() { unmountCount++; }
    };
    const lifecycle = { component: c29Component, mounted: false, mountedComponent: null, cleanup: null };

    const enabledOverview = {
      memory: { enabled: true, disabledReason: '', mountId: 'surface-memory-mount', componentMounted: true, ownerTrack: 'C29' }
    };

    // First sync mounts once.
    syncMemoryPanel(container, enabledOverview, lifecycle);
    assert.equal(mountCount, 1);
    assert.equal(updateCount, 0);
    assert.equal(unmountCount, 0);
    const slotAfterFirst = container.querySelector('[data-memory-mount-slot]');
    assert.equal(slotAfterFirst, mountedSlotRef);
    assert.equal(slotAfterFirst.children[0].value, 'unsaved-note');

    // Second sync (simulating tab switch or periodic overview refresh) preserves exact slot & state and calls update().
    syncMemoryPanel(container, enabledOverview, lifecycle);
    assert.equal(mountCount, 1, 'refresh must not re-mount C29');
    assert.equal(updateCount, 1);
    assert.equal(container.querySelector('[data-memory-mount-slot]'), mountedSlotRef, 'slot element identity must stay stable');
    assert.equal(slotAfterFirst.children[0].value, 'unsaved-note', 'C29 local DOM state must survive refresh');

    // An overview that cannot be read hides the slot and keeps the component with what the operator was writing.
    syncMemoryPanel(container, unavailableOverview('No answer.', true), lifecycle);
    assert.equal(unmountCount, 0, 'a lost connection must not discard an unsaved note');
    assert.equal(slotAfterFirst.hidden, true);
    assert.equal(container.querySelector('[data-memory-banner-host]').hidden, false);
    syncMemoryPanel(container, enabledOverview, lifecycle);
    assert.deepEqual([mountCount, updateCount, slotAfterFirst.hidden], [1, 2, false]);
    assert.equal(slotAfterFirst.children[0].value, 'unsaved-note');

    // A refusal does discard it.
    syncMemoryPanel(container, unavailableOverview('Refused.'), lifecycle);
    assert.deepEqual([unmountCount, lifecycle.mounted, slotAfterFirst.children.length], [1, false, 0]);
    syncMemoryPanel(container, unavailableOverview('No answer.', true), lifecycle);
    assert.deepEqual([mountCount, unmountCount], [1, 1], 'an interruption mounts nothing');
    syncMemoryPanel(container, enabledOverview, lifecycle);
    assert.equal(mountCount, 2);
    unmountCount = 0;

    // Flipping disabled unmounts cleanly once and clears slot.
    const disabledOverview = {
      memory: { enabled: false, disabledReason: 'C29 disabled by policy.', mountId: 'surface-memory-mount', componentMounted: false, ownerTrack: 'C29' }
    };
    syncMemoryPanel(container, disabledOverview, lifecycle);
    assert.equal(unmountCount, 1);
    assert.equal(lifecycle.mounted, false);
    assert.equal(slotAfterFirst.hidden, true);
    assert.equal(slotAfterFirst.children.length, 0);

    // Module-level registerMemoryFeature returns an unregister callback and rejects invalid registrations.
    const unregister = registerMemoryFeature(c29Component);
    assert.equal(typeof unregister, 'function');
    unregister();
    assert.throws(() => registerMemoryFeature(null), TypeError);
  } finally {
    globalThis.document = origDocument;
  }
});

function createFakeDocument() {
  function makeEl(tag) {
    const el = {
      tagName: tag.toUpperCase(),
      className: '',
      id: '',
      dataset: {},
      children: [],
      attributes: new Map(),
      _text: '',
      get textContent() {
        return this._text + this.children.map(c => c.textContent).join('');
      },
      set textContent(v) {
        this._text = String(v);
        this.children = [];
      },
      setAttribute(k, v) { this.attributes.set(k, String(v)); },
      getAttribute(k) { return this.attributes.get(k) ?? null; },
      addEventListener(type, handler) { this['on' + type] = handler; },
      contains() { return false; },
      append(...nodes) { for (const n of nodes) n.parentNode = this; this.children.push(...nodes); },
      replaceChildren(...nodes) { this._text = ''; this.children = []; this.append(...nodes); },
      remove() { this.parentNode.children = this.parentNode.children.filter(c => c !== this); },
      querySelectorAll(sel) {
        const out = [];
        const match = node => sel.startsWith('#') ? node.id === sel.slice(1) : sel.startsWith('.') ? node.className.split(/\s+/).includes(sel.slice(1)) : node.tagName.toLowerCase() === sel.toLowerCase();
        const walk = node => {
          for (const c of node.children) {
            if (match(c)) out.push(c);
            walk(c);
          }
        };
        walk(this);
        return out;
      },
      querySelector(sel) { return this.querySelectorAll(sel)[0] ?? null; }
    };
    return el;
  }
  return { createElement: makeEl, activeElement: null };
}

test('renderCollaborateSummary surfaces WorkspaceOverview.Rooms rows, updates when counts/IDs change at constant agent count, and handles empty default-off', async () => {
  const { renderCollaborateSummary, defaultOverview } = await import('../../src/Poe.Collaboration.Web/wwwroot/surfaces.mjs');
  const origDocument = globalThis.document;
  globalThis.document = createFakeDocument();
  try {
    const container = document.createElement('div');
    // 1) Empty / default-off case renders no workspace-rooms list.
    renderCollaborateSummary(container, defaultOverview());
    assert.equal(container.querySelector('.workspace-rooms'), null, 'empty default-off overview must not render room rows');

    // 2) Populated room row renders title, roomId, state, mode, completed rounds/turns and limits.
    const roomA = '31000000-0000-4000-8000-000000000001';
    const roomB = '31000000-0000-4000-8000-000000000002';
    const baseOverview = {
      ...defaultOverview(),
      agents: [{ agentId: 'a1' }, { agentId: 'a2' }, { agentId: 'a3' }],
      usage: { state: 'unknown', inputTokens: null, outputTokens: null, activeRooms: 1, maxRooms: 1, note: 'Synthetic room' },
      rooms: [{
        roomId: roomA,
        title: 'Synthetic <Three-Agent> Room',
        mode: 'roundtable',
        state: 'Running',
        completedRounds: 1,
        maxRounds: 3,
        completedTurns: 3,
        maxTurns: 7,
        artifactCount: 0,
        unresolvedDisagreements: 1
      }]
    };
    renderCollaborateSummary(container, baseOverview);
    const firstStamp = container.dataset.renderStamp;
    const rows1 = container.querySelectorAll('.workspace-room-row');
    assert.equal(rows1.length, 1);
    assert.equal(rows1[0].dataset.roomId, roomA);
    assert.match(rows1[0].textContent, /Synthetic <Three-Agent> Room/);
    assert.match(rows1[0].textContent, new RegExp(roomA));
    assert.match(rows1[0].textContent, /Running/);
    assert.match(rows1[0].textContent, /Rounds 1\/3/);
    assert.match(rows1[0].textContent, /Turns 3\/7/);

    // 3) Same rooms/agents/usage keeps exact renderStamp (no unnecessary DOM churn).
    renderCollaborateSummary(container, baseOverview);
    assert.equal(container.dataset.renderStamp, firstStamp);

    // 4a) Updating counts and state on the SAME roomId while agents.length stays 3 MUST update renderStamp and DOM!
    const sameIdCountUpdate = {
      ...baseOverview,
      rooms: [{
        ...baseOverview.rooms[0],
        state: 'Synthesizing',
        completedRounds: 2,
        completedTurns: 5,
        artifactCount: 1,
        unresolvedDisagreements: 0
      }]
    };
    renderCollaborateSummary(container, sameIdCountUpdate);
    const secondStamp = container.dataset.renderStamp;
    assert.notEqual(secondStamp, firstStamp, 'renderStamp must change when room counts/state change on the same roomId');
    assert.match(container.querySelectorAll('.workspace-room-row')[0].textContent, /Synthesizing/);
    assert.match(container.querySelectorAll('.workspace-room-row')[0].textContent, /Rounds 2\/3/);
    assert.match(container.querySelectorAll('.workspace-room-row')[0].textContent, /Turns 5\/7/);

    // 4b) Changing roomId while agents.length stays 3 MUST also update renderStamp and DOM!
    const updatedOverview = {
      ...baseOverview,
      rooms: [{
        roomId: roomB,
        title: 'Updated Synthesis Room',
        mode: 'roundtable',
        state: 'Completed',
        completedRounds: 2,
        maxRounds: 3,
        completedTurns: 6,
        maxTurns: 7,
        artifactCount: 1,
        unresolvedDisagreements: 0
      }]
    };
    renderCollaborateSummary(container, updatedOverview);
    assert.notEqual(container.dataset.renderStamp, secondStamp, 'renderStamp must change when roomId changes at constant agent count');
    const rows2 = container.querySelectorAll('.workspace-room-row');
    assert.equal(rows2.length, 1);
    assert.equal(rows2[0].dataset.roomId, roomB);
    assert.match(rows2[0].textContent, /Updated Synthesis Room/);
    assert.match(rows2[0].textContent, new RegExp(roomB));
    assert.match(rows2[0].textContent, /Completed/);
    assert.match(rows2[0].textContent, /Rounds 2\/3/);
    assert.match(rows2[0].textContent, /Turns 6\/7/);
    assert.match(rows2[0].textContent, /Artifacts 1/);

    // 5) Returning back to empty rooms clears the list cleanly.
    renderCollaborateSummary(container, { ...baseOverview, rooms: [] });
    assert.equal(container.querySelector('.workspace-rooms'), null, 'clearing rooms must remove workspace-rooms list');
  } finally {
    globalThis.document = origDocument;
  }
});

test('initWorkspace refreshOverview withholds cached artifacts, decisions, and rooms on 503, 401, 403, network drop, and corrupt data until recovery', async () => {
  const { ApiError } = await import('../../src/Poe.Collaboration.Web/wwwroot/api.mjs');
  const { initWorkspace } = await import('../../src/Poe.Collaboration.Web/wwwroot/workspace.mjs');

  await assert.rejects(
    () => fetchWorkspaceOverview(async () => ({ status: 503, ok: false, json: async () => { throw new Error('empty'); } })),
    err => err instanceof ApiError && err.code === 'unavailable'
  );
  await assert.rejects(
    () => fetchWorkspaceOverview(async () => ({ status: 401, ok: false, json: async () => { throw new Error('empty'); } })),
    err => err instanceof ApiError && err.code === 'unauthorized'
  );
  await assert.rejects(
    () => fetchWorkspaceOverview(async () => ({ status: 403, ok: false, json: async () => { throw new Error('empty'); } })),
    err => err instanceof ApiError && err.code === 'denied'
  );
  await assert.rejects(
    () => fetchWorkspaceOverview(async () => ({ status: 200, ok: true, json: async () => ({ schemaVersion: 1, data: 'corrupt' }) })),
    err => err instanceof ApiError && err.code === 'invalidResponse'
  );

  const origDocument = globalThis.document;
  const origWindow = globalThis.window;
  const origLocation = globalThis.location;
  const origHistory = globalThis.history;
  const fakeDoc = createFakeDocument();
  const byId = new Map();
  for (const id of ['workspace-tabs', 'panel-collaborate', 'panel-engineering', 'panel-live', 'panel-memory', 'panel-connect', 'surface-crumb', 'workspace-summary', 'notice']) {
    const el = fakeDoc.createElement('div');
    el.id = id;
    byId.set(id, el);
  }
  fakeDoc.getElementById = id => byId.get(id) ?? null;
  globalThis.document = fakeDoc;
  globalThis.window = { addEventListener() {} };
  globalThis.location = { hash: '#surface=engineering', pathname: '/collaboration/', search: '' };
  globalThis.history = { replaceState() {} };

  let mode = 'ok', emptyReason = '';
  let mounts = 0;
  const unregister = registerMemoryFeature({ mount() { mounts++; }, update() {}, unmount() { mounts--; } });
  const okOverview = {
    ...defaultOverview(),
    memory: { ...defaultOverview().memory, enabled: true, disabledReason: null },
    surfaces: SURFACES.map(s => ({ id: s.id, label: s.label, enabled: s.id === 'collaborate' || s.id === 'engineering', reason: '', consoleLink: null })),
    rooms: [{
      roomId: '51000000-0000-4000-8000-000000000001',
      title: 'Live Synthesis Room',
      mode: 'roundtable',
      state: 'Completed',
      completedRounds: 1,
      maxRounds: 3,
      completedTurns: 4,
      maxTurns: 7,
      artifactCount: 1,
      unresolvedDisagreements: 0
    }],
    engineering: {
      enabled: true,
      disabledReason: null,
      artifacts: [{ artifactId: 'a1', title: 'Verified Synthesis Report', scope: 'room', contentDigest: 'sha256:abc123', exportApproved: false }],
      decisions: [{ decisionId: '52000000-0000-4000-8000-000000000001', title: 'Approve handoff', digest: 'sha256:def456', status: 'pending', actionAllowed: true }]
    }
  };

  try {
    const ws = initWorkspace({
      fetcher: async () => {
        if (mode === '503') return { status: 503, ok: false, json: async () => { throw new Error('empty'); } };
        if (mode === '401') return { status: 401, ok: false, json: async () => { throw new Error('empty'); } };
        if (mode === '403') return { status: 403, ok: false, json: async () => { throw new Error('empty'); } };
        if (mode === '404') return { status: 404, ok: false, json: async () => { throw new Error('empty'); } };
        if (mode === 'network_drop') throw new TypeError('Failed to fetch');
        if (mode === 'corrupt') return { status: 200, ok: true, json: async () => ({ schemaVersion: 1, data: [] }) };
        if (mode === 'invalid_surfaces') return { status: 200, ok: true, json: async () => ({ schemaVersion: 1, data: { ...okOverview, surfaces: {} } }) };
        if (mode === 'invalid_rooms') return { status: 200, ok: true, json: async () => ({ schemaVersion: 1, data: { ...okOverview, rooms: {} } }) };
        if (mode === 'invalid_artifacts') return { status: 200, ok: true, json: async () => ({ schemaVersion: 1, data: { ...okOverview, engineering: { enabled: true, disabledReason: null, artifacts: {}, decisions: [] } } }) };
        if (mode === 'no_report') return { status: 200, ok: true, json: async () => ({ schemaVersion: 1, data: { ...okOverview, engineering: { ...okOverview.engineering, disabledReason: emptyReason, artifacts: [] } } }) };
        if (mode === 'invalid_decisions') return { status: 200, ok: true, json: async () => ({ schemaVersion: 1, data: { ...okOverview, engineering: { enabled: true, disabledReason: null, artifacts: [], decisions: 'bad' } } }) };
        return { status: 200, ok: true, json: async () => ({ schemaVersion: 1, data: okOverview }) };
      }
    });
    await ws.refreshOverview();
    const engPanel = byId.get('panel-engineering');
    const summary = byId.get('workspace-summary');
    assert.match(engPanel.textContent, /Verified Synthesis Report/);
    assert.match(engPanel.textContent, /sha256:abc123/);
    assert.equal(engPanel.querySelectorAll('button').length, 2, 'initial valid overview must show Approve/Reject buttons');
    assert.match(summary.textContent, /Live Synthesis Room/);

    for (const [failMode, expected] of [
      ['503', /temporarily unavailable/i],
      ['401', /authentication or authorization failed/i],
      ['403', /authentication or authorization failed/i],
      ['network_drop', /refresh failed/i],
      ['corrupt', /refresh failed/i],
      ['invalid_surfaces', /refresh failed/i],
      ['invalid_rooms', /refresh failed/i],
      ['invalid_artifacts', /refresh failed/i],
      ['invalid_decisions', /refresh failed/i]
    ]) {
      mode = failMode;
      await ws.refreshOverview();
      assert.doesNotMatch(engPanel.textContent, /Verified Synthesis Report/, `${failMode}: cached artifact title must be withheld`);
      assert.doesNotMatch(engPanel.textContent, /sha256:abc123/, `${failMode}: cached digest must be withheld`);
      assert.doesNotMatch(engPanel.textContent, /Approve handoff/, `${failMode}: cached decision must be withheld`);
      assert.equal(engPanel.querySelectorAll('button').length, 0, `${failMode}: decision controls must be withheld`);
      assert.equal(summary.querySelectorAll('.workspace-room-row').length, 0, `${failMode}: stale rooms must be withheld`);
      assert.match(engPanel.textContent, expected);
      assert.equal(mounts, failMode === '401' || failMode === '403' ? 0 : 1, `${failMode}: only a refusal ends the memory page`);

      mode = 'ok';
      await ws.refreshOverview();
      assert.match(engPanel.textContent, /Verified Synthesis Report/, `${failMode}: artifact must recover`);
      assert.match(engPanel.textContent, /sha256:abc123/, `${failMode}: digest must recover`);
      assert.equal(engPanel.querySelectorAll('button').length, 2, `${failMode}: decision controls must recover`);
      assert.equal(summary.querySelectorAll('.workspace-room-row').length, 1, `${failMode}: room row must recover`);
    }

    // A plan keeps the surface open without its report. The host then sends the reason with an empty list.
    for (const [reason, expected] of [['The report could not be verified.', /The report could not be verified\./], ['', /No scoped artifacts recorded yet\./]]) {
      [mode, emptyReason] = ['no_report', reason];
      await ws.refreshOverview();
      assert.match(engPanel.textContent, expected);
      assert.doesNotMatch(engPanel.textContent, /Verified Synthesis Report/);
      assert.equal(engPanel.querySelectorAll('button').length, 2, 'the plan can still be decided');
    }

    // Preserve v1 404 compatibility: 404 degrades cleanly to defaultOverview() and next valid response restores.
    mode = '404';
    await ws.refreshOverview();
    assert.doesNotMatch(engPanel.textContent, /Verified Synthesis Report/, '404 must clear prior v2 artifact');
    assert.equal(summary.querySelectorAll('.workspace-room-row').length, 0, '404 must clear prior v2 rooms');
    mode = 'ok';
    await ws.refreshOverview();
    assert.match(engPanel.textContent, /Verified Synthesis Report/, 'valid overview after 404 must restore');
  } finally {
    unregister();
    globalThis.document = origDocument;
    globalThis.window = origWindow;
    globalThis.location = origLocation;
    globalThis.history = origHistory;
  }
});

test('a decision that is refused, no longer offered or cancelled says so in its own words', async () => {
  const { initWorkspace } = await import('../../src/Poe.Collaboration.Web/wwwroot/workspace.mjs');
  const saved = ['document', 'window', 'location', 'history'].map(name => [name, globalThis[name]]);
  const byId = new Map();
  const fakeDoc = createFakeDocument();
  for (const id of ['workspace-tabs', 'panel-engineering', 'notice']) byId.set(id, fakeDoc.createElement('div'));
  fakeDoc.getElementById = id => byId.get(id) ?? null;
  Object.assign(globalThis, {
    document: fakeDoc, window: { addEventListener() {} }, history: { replaceState() {} },
    location: { hash: '#surface=engineering', pathname: '/collaboration/', search: '' }
  });
  const reply = (status, data) => ({ status, ok: status === 200, json: async () => ({ schemaVersion: 1, data }) });
  let decision, answer;
  const notice = byId.get('notice');
  const engineering = byId.get('panel-engineering');
  try {
    const ws = initWorkspace({
      fetcher: async (url, options) => {
        if (options?.method === 'POST') return answer();
        const overview = defaultOverview();
        return reply(200, { ...overview, engineering: { enabled: true, disabledReason: null, artifacts: [], decisions: [decision] } });
      }
    });
    const press = async (label, respond) => {
      decision = { decisionId: crypto.randomUUID(), title: 'Save one copy', digest: 'd1', status: 'pending', actionAllowed: true };
      await ws.refreshOverview();
      answer = respond;
      await engineering.querySelectorAll('button').find(b => b.textContent === label).onclick();
      return { text: notice.textContent, shown: !notice.hidden, buttons: engineering.querySelectorAll('button').length };
    };
    const settle = status => () => {
      decision = { ...decision, status, actionAllowed: false };
      return reply(200, { decisionId: decision.decisionId, status, reason: 'fixture' });
    };
    const refuse = (status, code) => () => reply(status, { code, detail: code });

    assert.deepEqual(await press('Approve', refuse(403, 'denied')), {
      text: 'The host refused this decision. If it saves a file, check that nothing in the data folder already has that name, and that the host can write to policy-decisions.sqlite there.', shown: true, buttons: 2
    });
    assert.deepEqual(await press('Approve', settle('approved')), { text: '', shown: false, buttons: 0 }, 'success clears the notice');
    assert.deepEqual(await press('Approve', refuse(404, 'notFound')), {
      text: 'This decision is no longer offered. Review the refreshed page.', shown: true, buttons: 2
    });
    assert.deepEqual(await press('Reject', settle('rejected')), { text: '', shown: false, buttons: 0 }, 'a rejection is not a failure');
    assert.deepEqual(await press('Approve', settle('cancelled')), {
      text: 'The host could not finish this, so the decision is cancelled. Nothing was saved. Restart the host to try again.', shown: true, buttons: 0
    });
    assert.equal((await press('Approve', refuse(409, 'conflict'))).text, 'This request conflicts with an earlier action.', 'other refusals keep the shared text');
  } finally {
    for (const [name, value] of saved) globalThis[name] = value;
  }
});
