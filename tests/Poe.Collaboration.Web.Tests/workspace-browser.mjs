// Real headless Chromium browser acceptance fixture for all five C24 unified workspace surfaces
// (Collaborate, Engineering, Live, Memory, Connect) using Node 22 built-in WebSocket CDP. No downloads.
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { existsSync } from 'node:fs';
import { demo } from './demo.mjs';

const chromePath = process.env.CHROMIUM_EXECUTABLE
  || ['/usr/bin/google-chrome', '/usr/bin/chromium', '/usr/bin/chromium-browser'].find(existsSync);

if (!chromePath) {
  console.error('No local Chromium/Chrome binary found.');
  process.exit(1);
}

async function launchChrome() {
  const proc = spawn(chromePath, [
    '--headless=new',
    '--no-sandbox',
    '--disable-gpu',
    '--disable-dev-shm-usage',
    '--remote-debugging-port=0',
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
    }
  };
}

const xssPayload = '<img src=x onerror="document.body.dataset.xss=1">';
function makeFixtureOverview(overrides = {}) {
  return {
    schemaVersion: 1,
    surfaces: [
      { id: 'collaborate', label: 'Collaborate', enabled: true, reason: 'Local loopback Rooms active.', consoleLink: '/collaboration/' },
      { id: 'engineering', label: 'Engineering', enabled: true, reason: 'Offline engineering fixture active.', consoleLink: null },
      { id: 'live', label: 'Live', enabled: false, reason: 'Live sessions disabled until C25 enrollment.', consoleLink: null },
      { id: 'memory', label: 'Memory', enabled: false, reason: 'C29 Memory UI not mounted.', consoleLink: null },
      { id: 'connect', label: 'Connect', enabled: false, reason: 'Loopback-only; remote access disabled by default.', consoleLink: null }
    ],
    capabilities: ['rooms.strategies'],
    enabledModes: ['roundtable', 'debate', 'lead-specialists', 'research', 'red-team'],
    agents: [
      { agentId: '22000000-0000-4000-8000-000000000001', displayName: 'Atlas fixture', provider: 'synthetic', status: 'ready', capabilities: ['structuredResponse'], enabled: true, policyStatus: 'permitted' }
    ],
    rooms: [],
    usage: { state: 'unknown', inputTokens: null, outputTokens: null, activeRooms: 1, maxRooms: 2, note: 'Unknown usage stays labeled Unknown.' },
    engineering: {
      enabled: true,
      disabledReason: '',
      artifacts: [{ artifactId: 'art-1', title: 'Spec diff ' + xssPayload, scope: 'room', contentDigest: 'a'.repeat(64), exportApproved: false }],
      decisions: [{ decisionId: '77000000-0000-4000-8000-000000000001', surface: 'engineering', title: 'Approve plan ' + xssPayload, digest: 'b'.repeat(64), status: 'pending', actionAllowed: true }]
    },
    live: { enabled: false, disabledReason: 'Live sessions disabled until C25 enrollment.', activeSessions: 0, usage: { state: 'unknown', inputTokens: null, outputTokens: null, activeRooms: 0, maxRooms: 0, note: 'Disabled.' } },
    memory: { enabled: false, disabledReason: 'C29 Memory UI not mounted.', mountId: 'surface-memory-mount', componentMounted: false, ownerTrack: 'C29' },
    connect: {
      enabled: false,
      disabledReason: 'Loopback-only; remote access disabled by default.',
      loopbackOnly: true,
      publicListenerAllowed: false,
      remoteAccessEnabled: false,
      boundOrigin: 'local loopback',
      requiredGates: ['Windows authorization design', 'Explicit operator opt-in'],
      configuredConnectors: []
    },
    ...overrides
  };
}

const c29FixtureModule = `
import { registerMemoryFeature } from './workspace.mjs';
const stats = (window.__c29Stats = { mountCount: 0, updateCount: 0, unmountCount: 0, slotId: null });
registerMemoryFeature({
  mount(slot) {
    stats.mountCount++;
    stats.slotId = slot.id;
    const input = document.createElement('input');
    input.id = 'c29-draft';
    input.type = 'text';
    input.value = 'initial-memory-note';
    slot.replaceChildren(input);
  },
  update() {
    stats.updateCount++;
  },
  unmount() {
    stats.unmountCount++;
  }
});
`;

async function waitFor(browser, expr, message, timeoutMs = 8000) {
  await browser.evalJs(`new Promise((resolve, reject) => {
    const deadline = Date.now() + ${timeoutMs};
    const poll = () => {
      try {
        if (${expr}) return resolve(true);
      } catch {}
      if (Date.now() > deadline) return reject(new Error(${JSON.stringify(message)}));
      setTimeout(poll, 40);
    };
    poll();
  })`);
}

const browser = await launchChrome();
try {
  // 1. Five-surface acceptance, XSS safety, disabled states, unknown usage, Roundtable-only create, and zero overflow at 390px and 1280px.
  for (const width of [390, 1280]) {
    const instance = await demo({ workspaceOverview: makeFixtureOverview() });
    try {
      await browser.send('Emulation.setDeviceMetricsOverride', { width, height: 850, deviceScaleFactor: 1, mobile: width < 500 });
      await browser.send('Page.navigate', { url: instance.url });
      await waitFor(
        browser,
        `document.querySelectorAll('#workspace-tabs [role=tab]').length === 5 && document.getElementById('room-title')?.textContent === 'A durable handoff'`,
        `timeout waiting for workspace render at ${width}px`
      );

      const collab = await browser.evalJs(`({
        tabs: [...document.querySelectorAll('#workspace-tabs [role=tab]')].map(b => ({ id: b.dataset.surface, selected: b.getAttribute('aria-selected'), text: b.textContent })),
        modes: [...document.querySelectorAll('#mode option')].map(o => o.value),
        summaryText: document.getElementById('workspace-summary').textContent,
        overflow: document.documentElement.scrollWidth > window.innerWidth
      })`);
      assert.equal(collab.tabs.length, 5);
      assert.equal(collab.tabs[0].id, 'collaborate');
      assert.equal(collab.tabs[0].selected, 'true');
      assert.deepEqual(collab.modes, ['roundtable'], 'v1 create dialog must stay strictly Roundtable-only');
      assert.match(collab.summaryText, /Roundtable \(v1\)/);
      assert.match(collab.summaryText, /Unknown/);
      assert.equal(collab.overflow, false, `horizontal overflow on Collaborate at ${width}px`);

      for (const surface of ['engineering', 'live', 'memory', 'connect']) {
        const state = await browser.evalJs(`(() => {
          document.getElementById('tab-${surface}').click();
          const panel = document.getElementById('panel-${surface}');
          return {
            selected: document.getElementById('tab-${surface}').getAttribute('aria-selected'),
            panelHidden: panel.hidden,
            collabHidden: document.getElementById('panel-collaborate').hidden,
            hash: location.hash,
            text: panel.textContent,
            buttons: panel.querySelectorAll('button').length,
            imgCount: document.querySelectorAll('img').length,
            xss: document.body.dataset.xss ?? null,
            overflow: document.documentElement.scrollWidth > window.innerWidth,
            memorySlot: document.getElementById('surface-memory-mount')?.dataset.ownerTrack ?? null
          };
        })()`);
        assert.equal(state.selected, 'true', `${surface} tab must be selected`);
        assert.equal(state.panelHidden, false, `${surface} panel must be visible`);
        assert.equal(state.collabHidden, true, `Collaborate must hide when ${surface} active`);
        assert.equal(state.hash, `#surface=${surface}`);
        assert.equal(state.imgCount, 0, `XSS img injected on ${surface}`);
        assert.equal(state.xss, null, `XSS executed on ${surface}`);
        assert.equal(state.overflow, false, `horizontal overflow on ${surface} at ${width}px`);
        if (surface === 'engineering') {
          assert.match(state.text, /Spec diff <img src=x/);
          assert.equal(state.buttons, 2, 'enabled engineering pending decision exposes Approve/Reject');
        } else {
          assert.equal(state.buttons, 0, `disabled ${surface} surface must expose zero fake action buttons`);
          if (surface === 'live') assert.match(state.text, /Unknown/);
          if (surface === 'memory') assert.equal(state.memorySlot, 'C29');
          if (surface === 'connect') assert.match(state.text, /Local loopback only/);
        }
      }

      // Keyboard navigation (Home returns to Collaborate and restores selected room deep-link)
      const back = await browser.evalJs(`(() => {
        const tab = document.getElementById('tab-connect');
        tab.focus();
        tab.dispatchEvent(new KeyboardEvent('keydown', { key: 'Home', bubbles: true }));
        return {
          selected: document.getElementById('tab-collaborate').getAttribute('aria-selected'),
          collabHidden: document.getElementById('panel-collaborate').hidden,
          hash: location.hash
        };
      })()`);
      assert.equal(back.selected, 'true');
      assert.equal(back.collabHidden, false);
      assert.equal(back.hash, '#12000000-0000-4000-8000-000000000001');

      // Real room creation using the advertised #mode option succeeds end-to-end.
      if (width === 1280) {
        await browser.evalJs(`(() => {
          document.getElementById('new-room').click();
          document.getElementById('title').value = 'Created from browser fixture';
          const rows = [...document.querySelectorAll('#agent-options > div')];
          const roles = ['Planner', 'Reviewer'];
          rows.slice(0, 2).forEach((row, i) => {
            const cb = row.querySelector('input[type=checkbox]');
            cb.checked = true;
            cb.dispatchEvent(new Event('change'));
            row.querySelector('.participant-role').value = roles[i];
          });
          document.getElementById('create').requestSubmit();
        })()`);
        await waitFor(
          browser,
          `document.getElementById('room-title')?.textContent === 'Created from browser fixture'`,
          'timeout waiting for newly created room to open'
        );
      }

      assert.deepEqual(browser.exceptions, [], `uncaught page exceptions at ${width}px`);
      console.log(`PASS C24 five-surface workspace browser fixture (a11y, XSS, disabled states, unknown usage, zero overflow) at ${width}px`);
    } finally {
      await instance.close();
    }
  }

  // 2. Direct surface deep-link (#surface=engineering) + reload persistence + room-2 hash restore + real 3s focus preservation + C29 lifecycle + stale-overview idempotency.
  let currentOverview = makeFixtureOverview({
    memory: { enabled: true, disabledReason: '', mountId: 'surface-memory-mount', componentMounted: true, ownerTrack: 'C29' }
  });
  let overviewFetchCount = 0;
  const decisionLog = { keys: [], applied: 0, receipts: new Map(), dropNext: true, delayMs: 0, keepStaleOverview: false, customHandler: null };
  const instance = await demo({
    workspaceOverview: () => { overviewFetchCount++; return currentOverview; },
    extraAssets: new Map([['/collaboration/test-c29-memory.mjs', [c29FixtureModule, 'text/javascript']]]),
    onDecision: async ({ decisionId, body, res }) => {
      const key = body?.data?.idempotencyKey;
      decisionLog.keys.push(key);
      if (decisionLog.customHandler) {
        return decisionLog.customHandler({ decisionId, key, body, res });
      }
      if (decisionLog.delayMs > 0) await new Promise(r => setTimeout(r, decisionLog.delayMs));
      if (!decisionLog.receipts.has(key)) {
        decisionLog.applied++;
        decisionLog.receipts.set(key, { decisionId, status: 'approved', reason: 'operatorDecision' });
      }
      if (decisionLog.dropNext) {
        decisionLog.dropNext = false;
        res.writeHead(200, { 'Content-Type': 'application/json', 'Cache-Control': 'no-store' });
        res.end('{"schemaVersion":1,"data":');
        return null;
      }
      // Optionally keep server overview stale (still pending) to verify client retains settled receipt.
      if (!decisionLog.keepStaleOverview) {
        currentOverview = {
          ...currentOverview,
          engineering: {
            ...currentOverview.engineering,
            decisions: currentOverview.engineering.decisions.map(d =>
              d.decisionId === decisionId ? { ...d, status: 'approved', actionAllowed: false } : d)
          }
        };
      }
      return { status: 200, payload: { schemaVersion: 1, data: decisionLog.receipts.get(key) } };
    }
  });
  try {
    await browser.send('Emulation.setDeviceMetricsOverride', { width: 1280, height: 850, deviceScaleFactor: 1, mobile: false });
    // Establish authenticated session cookie first.
    await browser.send('Page.navigate', { url: instance.url });
    await waitFor(browser, `document.querySelectorAll('#workspace-tabs [role=tab]').length === 5`, 'timeout establishing session');

    // 2a. Fresh navigation directly to /collaboration/?review=1#surface=engineering with preexisting rooms must NOT be clobbered by autoSelect.
    await browser.evalJs(`window.__beforeNav = 1`);
    await browser.send('Page.navigate', { url: instance.origin + '/collaboration/?review=1#surface=engineering' });
    await waitFor(
      browser,
      `!window.__beforeNav && document.querySelectorAll('#room-list button').length >= 2 && document.getElementById('tab-engineering')?.getAttribute('aria-selected') === 'true'`,
      'timeout waiting for direct #surface=engineering load with preexisting rooms'
    );
    await new Promise(r => setTimeout(r, 250));
    const directState = await browser.evalJs(`({
      hash: location.hash,
      search: location.search,
      engSelected: document.getElementById('tab-engineering').getAttribute('aria-selected'),
      engHidden: document.getElementById('panel-engineering').hidden,
      collabHidden: document.getElementById('panel-collaborate').hidden
    })`);
    assert.equal(directState.hash, '#surface=engineering');
    assert.equal(directState.search, '?review=1');
    assert.equal(directState.engSelected, 'true');
    assert.equal(directState.engHidden, false);
    assert.equal(directState.collabHidden, true);

    // 2b. Page reload keeps Engineering active and #surface=engineering intact.
    await browser.evalJs(`window.__beforeReload = 1`);
    await browser.send('Page.reload');
    await waitFor(
      browser,
      `!window.__beforeReload && document.querySelectorAll('#room-list button').length >= 2 && document.getElementById('panel-engineering')?.querySelectorAll('button').length === 2`,
      'timeout waiting for #surface=engineering after reload'
    );
    const afterReload = await browser.evalJs(`({
      hash: location.hash,
      engSelected: document.getElementById('tab-engineering').getAttribute('aria-selected'),
      engHidden: document.getElementById('panel-engineering').hidden
    })`);
    assert.equal(afterReload.hash, '#surface=engineering');
    assert.equal(afterReload.engSelected, 'true');
    assert.equal(afterReload.engHidden, false);

    // 2b-focus. Real 3-second periodic timer tick preserves focus on active Engineering tab AND on still-present Approve button.
    await browser.evalJs(`document.getElementById('tab-engineering').focus()`);
    const fetchesBeforeTabTick = overviewFetchCount;
    await new Promise(r => setTimeout(r, 3400));
    assert.ok(overviewFetchCount > fetchesBeforeTabTick, '3-second periodic timer must trigger GET /workspace');
    const focusedAfterTabTick = await browser.evalJs(`document.activeElement?.id ?? null`);
    assert.equal(focusedAfterTabTick, 'tab-engineering', 'real 3-second refresh must preserve keyboard focus on active Engineering tab');

    await browser.evalJs(`document.querySelector('#panel-engineering button[data-action="approve"]').focus()`);
    // Also add an unrelated artifact so Engineering panel re-renders while the focused decision stays pending.
    currentOverview = {
      ...currentOverview,
      engineering: {
        ...currentOverview.engineering,
        artifacts: [...currentOverview.engineering.artifacts, { artifactId: 'art-2', title: 'Updated artifact', scope: 'room', contentDigest: 'e'.repeat(64), exportApproved: false }]
      }
    };
    const fetchesBeforeBtnTick = overviewFetchCount;
    await new Promise(r => setTimeout(r, 3400));
    assert.ok(overviewFetchCount > fetchesBeforeBtnTick, '3-second periodic timer must refresh Engineering panel');
    const focusedBtnAfterTick = await browser.evalJs(`({
      decisionId: document.activeElement?.dataset?.decisionId ?? null,
      action: document.activeElement?.dataset?.action ?? null
    })`);
    assert.equal(focusedBtnAfterTick.decisionId, '77000000-0000-4000-8000-000000000001', 'focused decision button must retain focus across refresh');
    assert.equal(focusedBtnAfterTick.action, 'approve');

    // 2c. Decision dropped-response retry sends the EXACT same idempotencyKey and applies once!
    await browser.evalJs(`document.querySelector('#panel-engineering button[data-action="approve"]').click()`);
    await waitFor(browser, `document.getElementById('notice')?.hidden === false`, 'timeout waiting for dropped-response notice');
    assert.equal(decisionLog.applied, 1);
    assert.equal(decisionLog.keys.length, 1);

    // Operator retries Approve after dropped response -> same idempotencyKey, server applies once, overview reconciles & removes buttons.
    await browser.evalJs(`document.querySelector('#panel-engineering button[data-action="approve"]').click()`);
    await waitFor(
      browser,
      `document.querySelectorAll('#panel-engineering button').length === 0`,
      'timeout waiting for approved decision buttons to clear'
    );
    assert.equal(decisionLog.keys.length, 2);
    assert.equal(decisionLog.keys[0], decisionLog.keys[1], 'browser retry after dropped response must reuse exact idempotencyKey');
    assert.equal(decisionLog.applied, 1, 'server must apply decision only once across dropped-response retry');

    // 2c-stale. Approved POST followed by STALE overview still reporting pending must keep Approve disabled/removed and never apply twice!
    const staleDecisionId = '77000000-0000-4000-8000-000000000004';
    currentOverview = {
      ...currentOverview,
      engineering: {
        ...currentOverview.engineering,
        decisions: [{ decisionId: staleDecisionId, surface: 'engineering', title: 'Stale overview check', digest: 'f'.repeat(64), status: 'pending', actionAllowed: true }]
      }
    };
    const appliedBeforeStale = decisionLog.applied;
    const keysBeforeStale = decisionLog.keys.length;
    decisionLog.keepStaleOverview = true;
    await browser.evalJs(`(async () => { const m = await import('/collaboration/workspace.mjs'); await m.getWorkspaceInstance().refreshOverview(); })()`);
    await waitFor(browser, `document.querySelectorAll('#panel-engineering button').length === 2`, 'timeout waiting for stale-overview decision');
    await browser.evalJs(`document.querySelector('#panel-engineering button[data-action="approve"]').click()`);
    await waitFor(browser, `document.querySelectorAll('#panel-engineering button').length === 0`, 'timeout waiting for settled receipt to hide buttons despite stale overview');
    // Force another stale overview refresh and verify Approve stays gone and status shows approved.
    await browser.evalJs(`(async () => { const m = await import('/collaboration/workspace.mjs'); await m.getWorkspaceInstance().refreshOverview(); })()`);
    const afterStaleRefresh = await browser.evalJs(`({
      buttons: document.querySelectorAll('#panel-engineering button').length,
      text: document.getElementById('panel-engineering').textContent
    })`);
    assert.equal(afterStaleRefresh.buttons, 0, 'stale pending overview must NOT re-enable Approve/Reject after valid approved receipt');
    assert.match(afterStaleRefresh.text, /approved/);
    assert.equal(decisionLog.applied - appliedBeforeStale, 1, 'approved decision with stale overview must apply exactly once');
    assert.equal(decisionLog.keys.length - keysBeforeStale, 1, 'no second POST may be sent after approved receipt');
    decisionLog.keepStaleOverview = false;

    // 2c-lost-stale. Lost approval POST response -> approved overview -> stale pending overview:
    // decision must stay settled with 1 application, 1 key, and zero controls remaining.
    const lostStaleId = '77000000-0000-4000-8000-000000000005';
    currentOverview = {
      ...currentOverview,
      engineering: {
        ...currentOverview.engineering,
        decisions: [{ decisionId: lostStaleId, surface: 'engineering', title: 'Lost POST then stale overview', digest: '1'.repeat(64), status: 'pending', actionAllowed: true }]
      }
    };
    const keysBeforeLostStale = decisionLog.keys.length;
    let lostStaleApplied = 0;
    decisionLog.customHandler = ({ decisionId, key, res }) => {
      if (!decisionLog.receipts.has(key)) {
        lostStaleApplied++;
        decisionLog.receipts.set(key, { decisionId, status: 'approved', reason: 'operatorDecision' });
      }
      // Server commits and advances overview to approved, then drops the POST response.
      currentOverview = {
        ...currentOverview,
        engineering: {
          ...currentOverview.engineering,
          decisions: [{ decisionId: lostStaleId, surface: 'engineering', title: 'Lost POST then stale overview', digest: '1'.repeat(64), status: 'approved', actionAllowed: false }]
        }
      };
      res.writeHead(200, { 'Content-Type': 'application/json', 'Cache-Control': 'no-store' });
      res.end('{"schemaVersion":1,"data":');
      return null;
    };
    await browser.evalJs(`(async () => { const m = await import('/collaboration/workspace.mjs'); await m.getWorkspaceInstance().refreshOverview(); })()`);
    await waitFor(browser, `document.querySelectorAll('#panel-engineering button').length === 2`, 'timeout waiting for lost-stale decision');
    await browser.evalJs(`document.querySelector('#panel-engineering button[data-action="approve"]').click()`);
    // Catch-path refreshOverview receives the approved overview and clears controls.
    await waitFor(browser, `document.querySelectorAll('#panel-engineering button').length === 0`, 'timeout waiting for approved overview after lost POST');
    // Now a stale overview reports the same decision pending and actionable again.
    currentOverview = {
      ...currentOverview,
      engineering: {
        ...currentOverview.engineering,
        decisions: [{ decisionId: lostStaleId, surface: 'engineering', title: 'Lost POST then stale overview', digest: '1'.repeat(64), status: 'pending', actionAllowed: true }]
      }
    };
    await browser.evalJs(`(async () => { const m = await import('/collaboration/workspace.mjs'); await m.getWorkspaceInstance().refreshOverview(); })()`);
    const afterLostStale = await browser.evalJs(`({
      buttons: document.querySelectorAll('#panel-engineering button').length,
      text: document.getElementById('panel-engineering').textContent
    })`);
    assert.equal(afterLostStale.buttons, 0, 'stale pending overview after approved overview must not re-expose decision buttons');
    assert.match(afterLostStale.text, /approved/);
    assert.equal(lostStaleApplied, 1, 'lost POST -> approved overview -> stale pending overview must apply exactly once');
    assert.equal(decisionLog.keys.length - keysBeforeLostStale, 1, 'exactly one idempotency key / POST must be sent');
    decisionLog.customHandler = null;

    // 2c-mismatch-200 & 2c-pending-200. Wrong-decision and nonterminal HTTP 200 receipts must reject,
    // keep controls pending, and preserve the original idempotencyKey for retry.
    const mismatchTargetId = '77000000-0000-4000-8000-000000000006';
    const mismatchForeignId = '77000000-0000-4000-8000-000000000007';
    currentOverview = {
      ...currentOverview,
      engineering: {
        ...currentOverview.engineering,
        decisions: [
          { decisionId: mismatchTargetId, surface: 'engineering', title: 'Decision two', digest: '2'.repeat(64), status: 'pending', actionAllowed: true },
          { decisionId: mismatchForeignId, surface: 'engineering', title: 'Decision four', digest: '4'.repeat(64), status: 'pending', actionAllowed: true }
        ]
      }
    };
    await browser.evalJs(`(async () => { const m = await import('/collaboration/workspace.mjs'); await m.getWorkspaceInstance().refreshOverview(); })()`);
    await waitFor(browser, `document.querySelectorAll('#panel-engineering button').length === 4`, 'timeout waiting for two pending decisions');

    // First POST for decision 2 returns HTTP 200 carrying decision 4's valid approved receipt!
    const mismatchKeysStart = decisionLog.keys.length;
    let mismatchCalls = 0;
    let mismatchApplied = 0;
    decisionLog.customHandler = ({ decisionId, key }) => {
      mismatchCalls++;
      if (mismatchCalls === 1) {
        return { status: 200, payload: { schemaVersion: 1, data: { decisionId: mismatchForeignId, status: 'approved', reason: 'operatorDecision' } } };
      }
      if (!decisionLog.receipts.has(key)) {
        mismatchApplied++;
        decisionLog.receipts.set(key, { decisionId, status: 'approved', reason: 'operatorDecision' });
      }
      currentOverview = {
        ...currentOverview,
        engineering: {
          ...currentOverview.engineering,
          decisions: currentOverview.engineering.decisions.map(d =>
            d.decisionId === decisionId ? { ...d, status: 'approved', actionAllowed: false } : d)
        }
      };
      return { status: 200, payload: { schemaVersion: 1, data: decisionLog.receipts.get(key) } };
    };
    await browser.evalJs(`(() => { const n = document.getElementById('notice'); n.textContent = ''; n.hidden = true; })()`);
    await browser.evalJs(`document.querySelector('#panel-engineering button[data-decision-id="${mismatchTargetId}"][data-action="approve"]').click()`);
    await waitFor(
      browser,
      `document.getElementById('notice')?.hidden === false && document.querySelector('#panel-engineering button[data-decision-id="${mismatchTargetId}"][data-action="approve"]')?.disabled === false`,
      'timeout waiting for notice and re-enabled buttons after mismatched-ID HTTP 200'
    );
    const afterMismatch = await browser.evalJs(`({
      buttons: document.querySelectorAll('#panel-engineering button').length,
      targetApprove: document.querySelector('#panel-engineering button[data-decision-id="${mismatchTargetId}"][data-action="approve"]') !== null,
      foreignApprove: document.querySelector('#panel-engineering button[data-decision-id="${mismatchForeignId}"][data-action="approve"]') !== null
    })`);
    assert.equal(afterMismatch.buttons, 4, 'mismatched-ID HTTP 200 must leave both decisions pending with all controls');
    assert.equal(afterMismatch.targetApprove, true);
    assert.equal(afterMismatch.foreignApprove, true);
    // Retry Approve on decision 2 -> must send the EXACT SAME idempotencyKey and settle only decision 2.
    await browser.evalJs(`document.querySelector('#panel-engineering button[data-decision-id="${mismatchTargetId}"][data-action="approve"]').click()`);
    await waitFor(browser, `document.querySelectorAll('#panel-engineering button').length === 2`, 'timeout waiting for decision 2 retry to settle');
    const mismatchSentKeys = decisionLog.keys.slice(mismatchKeysStart);
    assert.equal(mismatchSentKeys.length, 2);
    assert.equal(mismatchSentKeys[0], mismatchSentKeys[1], 'retry after wrong-decision HTTP 200 receipt must preserve original idempotencyKey');
    assert.equal(mismatchApplied, 1);

    // Nonterminal HTTP 200 receipt (status: 'pending') on decision 4 must also reject and preserve original idempotencyKey.
    const pendingKeysStart = decisionLog.keys.length;
    let pendingCalls = 0;
    let pendingApplied = 0;
    decisionLog.customHandler = ({ decisionId, key }) => {
      pendingCalls++;
      if (pendingCalls === 1) {
        return { status: 200, payload: { schemaVersion: 1, data: { decisionId, status: 'pending', reason: 'stillPending' } } };
      }
      if (!decisionLog.receipts.has(key)) {
        pendingApplied++;
        decisionLog.receipts.set(key, { decisionId, status: 'approved', reason: 'operatorDecision' });
      }
      currentOverview = {
        ...currentOverview,
        engineering: {
          ...currentOverview.engineering,
          decisions: currentOverview.engineering.decisions.map(d =>
            d.decisionId === decisionId ? { ...d, status: 'approved', actionAllowed: false } : d)
        }
      };
      return { status: 200, payload: { schemaVersion: 1, data: decisionLog.receipts.get(key) } };
    };
    await browser.evalJs(`(() => { const n = document.getElementById('notice'); n.textContent = ''; n.hidden = true; })()`);
    await browser.evalJs(`document.querySelector('#panel-engineering button[data-decision-id="${mismatchForeignId}"][data-action="approve"]').click()`);
    await waitFor(
      browser,
      `document.getElementById('notice')?.hidden === false && document.querySelector('#panel-engineering button[data-decision-id="${mismatchForeignId}"][data-action="approve"]')?.disabled === false`,
      'timeout waiting for notice and re-enabled buttons after nonterminal HTTP 200'
    );
    const afterPending200 = await browser.evalJs(`document.querySelectorAll('#panel-engineering button').length`);
    assert.equal(afterPending200, 2, 'nonterminal HTTP 200 receipt must leave decision 4 pending with buttons intact');
    await browser.evalJs(`document.querySelector('#panel-engineering button[data-decision-id="${mismatchForeignId}"][data-action="approve"]').click()`);
    await waitFor(browser, `document.querySelectorAll('#panel-engineering button').length === 0`, 'timeout waiting for decision 4 retry to settle');
    const pendingSentKeys = decisionLog.keys.slice(pendingKeysStart);
    assert.equal(pendingSentKeys.length, 2);
    assert.equal(pendingSentKeys[0], pendingSentKeys[1], 'retry after nonterminal HTTP 200 receipt must preserve original idempotencyKey');
    assert.equal(pendingApplied, 1);
    decisionLog.customHandler = null;

    // 2c-temp-readonly & 2c-temp-omitted. Lost approval response followed by temporary read-only
    // (pending + actionAllowed: false) OR temporary omission from overview must hide controls during the
    // intermediate state, then reuse the exact original idempotencyKey on retry (2 POSTs, 1 key, 1 application).
    for (const [label, tempId, makeIntermediate] of [
      [
        'temporary read-only overview',
        '77000000-0000-4000-8000-000000000008',
        id => [{ decisionId: id, surface: 'engineering', title: 'Temp read-only decision', digest: '8'.repeat(64), status: 'pending', actionAllowed: false }]
      ],
      [
        'temporarily omitted overview',
        '77000000-0000-4000-8000-000000000009',
        () => []
      ]
    ]) {
      const pendingItem = { decisionId: tempId, surface: 'engineering', title: `Retry across ${label}`, digest: '9'.repeat(64), status: 'pending', actionAllowed: true };
      currentOverview = {
        ...currentOverview,
        engineering: { ...currentOverview.engineering, decisions: [pendingItem] }
      };
      await browser.evalJs(`(async () => { const m = await import('/collaboration/workspace.mjs'); await m.getWorkspaceInstance().refreshOverview(); })()`);
      await waitFor(browser, `document.querySelectorAll('#panel-engineering button').length === 2`, `timeout waiting for ${label} decision`);

      const keysStart = decisionLog.keys.length;
      let calls = 0;
      let applied = 0;
      decisionLog.customHandler = ({ decisionId, key, res }) => {
        calls++;
        if (!decisionLog.receipts.has(key)) {
          applied++;
          decisionLog.receipts.set(key, { decisionId, status: 'approved', reason: 'operatorDecision' });
        }
        if (calls === 1) {
          // Next catch-path refreshOverview receives the intermediate (read-only or omitted) overview.
          currentOverview = {
            ...currentOverview,
            engineering: { ...currentOverview.engineering, decisions: makeIntermediate(tempId) }
          };
          res.writeHead(200, { 'Content-Type': 'application/json', 'Cache-Control': 'no-store' });
          res.end('{"schemaVersion":1,"data":');
          return null;
        }
        currentOverview = {
          ...currentOverview,
          engineering: {
            ...currentOverview.engineering,
            decisions: [{ ...pendingItem, status: 'approved', actionAllowed: false }]
          }
        };
        return { status: 200, payload: { schemaVersion: 1, data: decisionLog.receipts.get(key) } };
      };

      await browser.evalJs(`(() => { const n = document.getElementById('notice'); n.textContent = ''; n.hidden = true; })()`);
      await browser.evalJs(`document.querySelector('#panel-engineering button[data-decision-id="${tempId}"][data-action="approve"]').click()`);
      // Controls must disappear during the intermediate read-only / omitted overview.
      await waitFor(
        browser,
        `document.getElementById('notice')?.hidden === false && document.querySelectorAll('#panel-engineering button').length === 0`,
        `timeout waiting for controls to disappear during ${label}`
      );
      assert.equal(applied, 1, `${label}: first POST must commit once`);

      // Next overview brings the pending decision back as actionable; retry must reuse original idempotencyKey.
      currentOverview = {
        ...currentOverview,
        engineering: { ...currentOverview.engineering, decisions: [pendingItem] }
      };
      await browser.evalJs(`(async () => { const m = await import('/collaboration/workspace.mjs'); await m.getWorkspaceInstance().refreshOverview(); })()`);
      await waitFor(browser, `document.querySelectorAll('#panel-engineering button').length === 2`, `timeout waiting for controls to return after ${label}`);

      await browser.evalJs(`document.querySelector('#panel-engineering button[data-decision-id="${tempId}"][data-action="approve"]').click()`);
      await waitFor(browser, `document.querySelectorAll('#panel-engineering button').length === 0`, `timeout waiting for retry settlement after ${label}`);

      const sentKeys = decisionLog.keys.slice(keysStart);
      assert.equal(sentKeys.length, 2, `${label}: retry sequence must produce exactly 2 POSTs`);
      assert.equal(sentKeys[0], sentKeys[1], `${label}: retry must reuse the exact original idempotencyKey`);
      assert.equal(applied, 1, `${label}: idempotent retry must apply decision exactly once`);
      decisionLog.customHandler = null;
    }

    // 2c-notice. A refused, withdrawn or cancelled decision tells the operator so, in words about the decision and not a room.
    for (const [index, [status, data, text, buttons]] of [
      [403, { code: 'denied', detail: 'Denied' }, 'The host refused this decision. If it saves a file, check that nothing in the data folder already has that name.', 2],
      [404, { code: 'notFound', detail: 'NotFound' }, 'This decision is no longer offered. Review the refreshed page.', 2],
      [200, { status: 'cancelled', reason: 'exportIncomplete' }, 'The host could not finish this, so the decision is cancelled. Nothing was saved. Restart the host to try again.', 0]
    ].entries()) {
      const id = `77000000-0000-4000-8000-0000000000a${index}`;
      currentOverview = {
        ...currentOverview,
        engineering: {
          ...currentOverview.engineering,
          decisions: [{ decisionId: id, surface: 'engineering', title: 'Save one copy', digest: '7'.repeat(64), status: 'pending', actionAllowed: true }]
        }
      };
      decisionLog.customHandler = () => ({ status, payload: { schemaVersion: 1, data: status === 200 ? { decisionId: id, ...data } : data } });
      await browser.evalJs(`(async () => { const m = await import('/collaboration/workspace.mjs'); await m.getWorkspaceInstance().refreshOverview(); })()`);
      await browser.evalJs(`document.querySelector('#panel-engineering button[data-decision-id="${id}"][data-action="approve"]').click()`);
      await waitFor(browser, `document.getElementById('notice').textContent === ${JSON.stringify(text)} && document.getElementById('notice').getClientRects().length > 0`,
        `timeout waiting for the notice after ${status} ${data.code ?? data.status}`);
      await waitFor(browser, `document.querySelectorAll('#panel-engineering button').length === ${buttons}`, `${data.code ?? data.status} must leave ${buttons} decision controls`);
      decisionLog.customHandler = null;
    }

    // 2d. Double-click prevention in live DOM + external overview refresh settlement.
    const doubleClickDecisionId = '77000000-0000-4000-8000-000000000003';
    currentOverview = {
      ...currentOverview,
      engineering: {
        ...currentOverview.engineering,
        decisions: [{ decisionId: doubleClickDecisionId, surface: 'engineering', title: 'Double click guard', digest: 'd'.repeat(64), status: 'pending', actionAllowed: true }]
      }
    };
    const keysBeforeDblClick = decisionLog.keys.length;
    decisionLog.delayMs = 200;
    await browser.evalJs(`(async () => { const m = await import('/collaboration/workspace.mjs'); await m.getWorkspaceInstance().refreshOverview(); })()`);
    await waitFor(browser, `document.querySelectorAll('#panel-engineering button').length === 2`, 'timeout waiting for double-click decision');
    const dblState = await browser.evalJs(`(() => {
      const btn = document.querySelector('#panel-engineering button[data-action="approve"]');
      btn.click();
      const disabledAfterFirst = document.querySelector('#panel-engineering button[data-action="approve"]')?.disabled ?? false;
      btn.click();
      return { disabledAfterFirst };
    })()`);
    assert.equal(dblState.disabledAfterFirst, true, 'Approve button must disable immediately while request is in flight');
    await waitFor(browser, `document.querySelectorAll('#panel-engineering button').length === 0`, 'timeout waiting for double-click decision to settle');
    decisionLog.delayMs = 0;
    assert.equal(decisionLog.keys.length - keysBeforeDblClick, 1, 'double-click in browser must submit only one POST');

    const secondDecisionId = '77000000-0000-4000-8000-000000000002';
    currentOverview = {
      ...currentOverview,
      engineering: {
        ...currentOverview.engineering,
        decisions: [{ decisionId: secondDecisionId, surface: 'engineering', title: 'Second plan', digest: 'c'.repeat(64), status: 'pending', actionAllowed: true }]
      }
    };
    await browser.evalJs(`(async () => { const m = await import('/collaboration/workspace.mjs'); await m.getWorkspaceInstance().refreshOverview(); })()`);
    await waitFor(browser, `document.querySelectorAll('#panel-engineering button').length === 2`, 'timeout waiting for second pending decision');

    // Simulate external settlement and verify overview refresh removes stale buttons.
    currentOverview = {
      ...currentOverview,
      engineering: {
        ...currentOverview.engineering,
        decisions: [{ decisionId: secondDecisionId, surface: 'engineering', title: 'Second plan', digest: 'c'.repeat(64), status: 'rejected', actionAllowed: false }]
      }
    };
    await browser.evalJs(`(async () => { const m = await import('/collaboration/workspace.mjs'); await m.getWorkspaceInstance().refreshOverview(); })()`);
    await waitFor(browser, `document.querySelectorAll('#panel-engineering button').length === 0`, 'timeout waiting for externally settled decision buttons to disappear');

    // 2e. Independent C29 ES module mounts once, preserves DOM state across tab switches & refreshes, and unmounts when disabled.
    await browser.evalJs(`(async () => {
      await import('/collaboration/test-c29-memory.mjs');
      document.getElementById('tab-memory').click();
    })()`);
    await waitFor(browser, `document.getElementById('c29-draft') !== null`, 'timeout waiting for independent C29 module mount');
    await browser.evalJs(`(() => {
      const input = document.getElementById('c29-draft');
      input.value = 'operator-unsaved-edit';
      document.getElementById('tab-connect').click();
      document.getElementById('tab-collaborate').click();
      document.getElementById('tab-memory').click();
    })()`);
    await browser.evalJs(`(async () => { const m = await import('/collaboration/workspace.mjs'); await m.getWorkspaceInstance().refreshOverview(); })()`);
    const c29Alive = await browser.evalJs(`({
      stats: window.__c29Stats,
      draftValue: document.getElementById('c29-draft')?.value ?? null,
      slotId: document.getElementById('surface-memory-mount')?.id ?? null
    })`);
    assert.equal(c29Alive.stats.mountCount, 1, 'C29 must mount exactly once across tab switches and refreshes');
    assert.ok(c29Alive.stats.updateCount >= 1, 'C29 update() must be called on refresh');
    assert.equal(c29Alive.stats.unmountCount, 0);
    assert.equal(c29Alive.draftValue, 'operator-unsaved-edit', 'C29 DOM input state must survive tab switches and refreshes');
    assert.equal(c29Alive.slotId, 'surface-memory-mount');

    // Disable memory in overview -> C29 unmounts cleanly once and disabled banner renders.
    currentOverview = {
      ...currentOverview,
      memory: { enabled: false, disabledReason: 'Memory disabled by operator policy.', mountId: 'surface-memory-mount', componentMounted: false, ownerTrack: 'C29' }
    };
    await browser.evalJs(`(async () => { const m = await import('/collaboration/workspace.mjs'); await m.getWorkspaceInstance().refreshOverview(); })()`);
    const c29Unmounted = await browser.evalJs(`({
      stats: window.__c29Stats,
      draftPresent: document.getElementById('c29-draft') !== null,
      panelText: document.getElementById('panel-memory').textContent
    })`);
    assert.equal(c29Unmounted.stats.unmountCount, 1, 'disabling Memory must call C29 unmount() once');
    assert.equal(c29Unmounted.draftPresent, false);
    assert.match(c29Unmounted.panelText, /Memory disabled by operator policy/);

    // 2f. Select room 2 ("Release checklist"), switch to Engineering and back to Collaborate -> hash restores room 2 and survives reload!
    await browser.send('Page.navigate', { url: instance.origin + '/collaboration/#12000000-0000-4000-8000-000000000002' });
    await waitFor(
      browser,
      `document.getElementById('tab-collaborate')?.getAttribute('aria-selected') === 'true' && document.getElementById('room-title')?.textContent === 'Release checklist'`,
      'timeout waiting for direct v1 room deep-link'
    );
    const roundTripHash = await browser.evalJs(`(() => {
      document.getElementById('tab-engineering').click();
      const engHash = location.hash;
      document.getElementById('tab-collaborate').click();
      return { engHash, backHash: location.hash };
    })()`);
    assert.equal(roundTripHash.engHash, '#surface=engineering');
    assert.equal(roundTripHash.backHash, '#12000000-0000-4000-8000-000000000002', 'returning to Collaborate must restore selected room deep-link');
    await browser.evalJs(`window.__beforeRoomReload = 1`);
    await browser.send('Page.reload');
    await waitFor(
      browser,
      `!window.__beforeRoomReload && document.getElementById('room-title')?.textContent === 'Release checklist'`,
      'timeout waiting for Release checklist to survive reload after Collaborate return'
    );

    assert.deepEqual(browser.exceptions, [], 'uncaught page exceptions during deep-link/C29/decision/focus browser tests');
    console.log('PASS C24 browser deep-link, room-hash restore, real 3s focus preservation, C29 lifecycle, and stale-overview idempotency tests');
  } finally {
    await instance.close();
  }

  // 3. Collaborate WorkspaceOverview.Rooms updates at constant agent count + Engineering/Collaborate withholding on 503 / 401 / transport loss -> recovery.
  {
    const room1Id = '41000000-0000-4000-8000-000000000001';
    const room2Id = '41000000-0000-4000-8000-000000000002';
    const decId = '42000000-0000-4000-8000-000000000001';
    const threeAgents = [
      { agentId: 'a1', displayName: 'Claude' },
      { agentId: 'a2', displayName: 'Codex' },
      { agentId: 'a3', displayName: 'Antigravity' }
    ];
    let overviewMode = 'empty';
    let activeRooms = [];
    const verifiedEngineering = {
      enabled: true,
      disabledReason: null,
      artifacts: [
        { artifactId: '43000000-0000-4000-8000-000000000001', title: 'Verified 3-Agent Synthesis', scope: 'room', contentDigest: 'sha256:verified999', exportApproved: false }
      ],
      decisions: [
        { decisionId: decId, title: 'Approve synthesis handoff', digest: 'sha256:dec888', status: 'pending', actionAllowed: true }
      ]
    };

    const instance = await demo({
      onWorkspaceOverview: ({ res, headers }) => {
        if (overviewMode === '503') return { status: 503, body: { schemaVersion: 1, data: { code: 'unavailable' } } };
        if (overviewMode === '503_empty') return { status: 503, body: '' };
        if (overviewMode === '401') return { status: 401, body: { schemaVersion: 1, data: { code: 'unauthorized' } } };
        if (overviewMode === '403') return { status: 403, body: { schemaVersion: 1, data: { code: 'denied' } } };
        if (overviewMode === 'network_drop') {
          res.destroy();
          return null;
        }
        if (overviewMode === 'invalid_surfaces') {
          return {
            ...makeFixtureOverview({ agents: threeAgents, rooms: activeRooms, engineering: verifiedEngineering }),
            surfaces: {}
          };
        }
        if (overviewMode === 'invalid_artifacts') {
          return makeFixtureOverview({
            agents: threeAgents,
            rooms: activeRooms,
            engineering: { ...verifiedEngineering, artifacts: {} }
          });
        }
        if (overviewMode === 'transport_loss') {
          res.writeHead(200, { ...headers, 'Content-Type': 'application/json' });
          res.end('{"schemaVersion":1,"data":');
          return null;
        }
        return makeFixtureOverview({
          agents: threeAgents,
          rooms: activeRooms,
          usage: { state: 'unknown', inputTokens: null, outputTokens: null, activeRooms: activeRooms.length, maxRooms: 1, note: 'C27 synthetic room telemetry.' },
          engineering: verifiedEngineering
        });
      }
    });

    try {
      await browser.send('Emulation.setDeviceMetricsOverride', { width: 1280, height: 850, deviceScaleFactor: 1, mobile: false });
      await browser.send('Page.navigate', { url: instance.url });
      await waitFor(
        browser,
        `document.querySelectorAll('#workspace-tabs [role=tab]').length === 5 && document.getElementById('workspace-summary')?.textContent?.includes('C27 synthetic room telemetry')`,
        'timeout waiting for section 3 initial overview'
      );

      // 3a. Empty/default-off rooms case renders zero workspace room rows.
      const emptyRooms = await browser.evalJs(`document.querySelectorAll('#workspace-summary .workspace-room-row').length`);
      assert.equal(emptyRooms, 0, 'empty Rooms array must render zero workspace room rows');

      // 3b. Populate room1 and refresh -> Collaborate renders room1 title, ID, state, rounds/turns limits.
      overviewMode = 'ok';
      activeRooms = [{
        roomId: room1Id,
        title: 'C27 Synthetic Roundtable',
        mode: 'roundtable',
        state: 'Running',
        completedRounds: 1,
        maxRounds: 3,
        completedTurns: 3,
        maxTurns: 7,
        artifactCount: 1,
        unresolvedDisagreements: 0
      }];
      await browser.evalJs(`(async () => { const m = await import('/collaboration/workspace.mjs'); await m.getWorkspaceInstance().refreshOverview(); })()`);
      const room1View = await browser.evalJs(`({
        count: document.querySelectorAll('#workspace-summary .workspace-room-row').length,
        roomId: document.querySelector('#workspace-summary .workspace-room-row')?.dataset?.roomId ?? null,
        text: document.getElementById('workspace-summary')?.textContent ?? ''
      })`);
      assert.equal(room1View.count, 1);
      assert.equal(room1View.roomId, room1Id);
      assert.match(room1View.text, /C27 Synthetic Roundtable/);
      assert.match(room1View.text, new RegExp(room1Id));
      assert.match(room1View.text, /Running/);
      assert.match(room1View.text, /Rounds 1\/3/);
      assert.match(room1View.text, /Turns 3\/7/);

      // 3c-1. Update counts and state on the SAME room1Id while agents.length stays 3 -> Collaborate MUST re-render!
      activeRooms = [{
        ...activeRooms[0],
        state: 'Synthesizing',
        completedRounds: 2,
        completedTurns: 5
      }];
      await browser.evalJs(`(async () => { const m = await import('/collaboration/workspace.mjs'); await m.getWorkspaceInstance().refreshOverview(); })()`);
      const room1UpdatedView = await browser.evalJs(`document.getElementById('workspace-summary')?.textContent ?? ''`);
      assert.match(room1UpdatedView, /Synthesizing/);
      assert.match(room1UpdatedView, /Rounds 2\/3/);
      assert.match(room1UpdatedView, /Turns 5\/7/);

      // 3c-2. Change room ID while agent count stays constant (3) -> Collaborate MUST re-render!
      activeRooms = [{
        roomId: room2Id,
        title: 'C27 Completed Synthesis',
        mode: 'roundtable',
        state: 'Completed',
        completedRounds: 2,
        maxRounds: 3,
        completedTurns: 6,
        maxTurns: 7,
        artifactCount: 1,
        unresolvedDisagreements: 0
      }];
      await browser.evalJs(`(async () => { const m = await import('/collaboration/workspace.mjs'); await m.getWorkspaceInstance().refreshOverview(); })()`);
      const room2View = await browser.evalJs(`({
        count: document.querySelectorAll('#workspace-summary .workspace-room-row').length,
        roomId: document.querySelector('#workspace-summary .workspace-room-row')?.dataset?.roomId ?? null,
        text: document.getElementById('workspace-summary')?.textContent ?? ''
      })`);
      assert.equal(room2View.count, 1);
      assert.equal(room2View.roomId, room2Id, 'room ID update must render even when agent count is unchanged');
      assert.match(room2View.text, /C27 Completed Synthesis/);
      assert.match(room2View.text, /Completed/);
      assert.match(room2View.text, /Rounds 2\/3/);
      assert.match(room2View.text, /Turns 6\/7/);

      // 3d. Switch to Engineering -> verified artifact title, digest, and decision are visible.
      await browser.evalJs(`document.getElementById('tab-engineering').click()`);
      const engBefore = await browser.evalJs(`document.getElementById('panel-engineering').textContent`);
      assert.match(engBefore, /Verified 3-Agent Synthesis/);
      assert.match(engBefore, /sha256:verified999/);
      assert.match(engBefore, /Approve synthesis handoff/);

      // 3e. Exercise success -> 503 / empty-503 / 401 / 403 / socket network_drop / truncated transport_loss / invalid nested shapes -> recovery.
      for (const [mode, expectedNotice] of [
        ['503', /temporarily unavailable/i],
        ['503_empty', /temporarily unavailable/i],
        ['401', /authentication or authorization failed/i],
        ['403', /authentication or authorization failed/i],
        ['network_drop', /refresh failed/i],
        ['transport_loss', /refresh failed/i],
        ['invalid_surfaces', /refresh failed/i],
        ['invalid_artifacts', /refresh failed/i]
      ]) {
        overviewMode = mode;
        await browser.evalJs(`(async () => { const m = await import('/collaboration/workspace.mjs'); await m.getWorkspaceInstance().refreshOverview(); })()`);
        const withheld = await browser.evalJs(`({
          engText: document.getElementById('panel-engineering')?.textContent ?? '',
          engButtons: document.querySelectorAll('#panel-engineering button').length,
          collabRooms: document.querySelectorAll('#workspace-summary .workspace-room-row').length
        })`);
        assert.doesNotMatch(withheld.engText, /Verified 3-Agent Synthesis/, `${mode}: cached artifact title must be withheld`);
        assert.doesNotMatch(withheld.engText, /sha256:verified999/, `${mode}: cached artifact digest must be withheld`);
        assert.doesNotMatch(withheld.engText, /Approve synthesis handoff/, `${mode}: cached decision must be withheld`);
        assert.equal(withheld.engButtons, 0, `${mode}: decision buttons must be withheld`);
        assert.equal(withheld.collabRooms, 0, `${mode}: stale Collaborate room rows must be withheld`);
        assert.match(withheld.engText, expectedNotice, `${mode}: explicit unavailable reason must be displayed`);

        // Recovery on next authenticated response restores verified artifact, decision, and room row!
        overviewMode = 'ok';
        await browser.evalJs(`(async () => { const m = await import('/collaboration/workspace.mjs'); await m.getWorkspaceInstance().refreshOverview(); })()`);
        const recovered = await browser.evalJs(`({
          engText: document.getElementById('panel-engineering')?.textContent ?? '',
          engButtons: document.querySelectorAll('#panel-engineering button').length,
          collabRooms: document.querySelectorAll('#workspace-summary .workspace-room-row').length
        })`);
        assert.match(recovered.engText, /Verified 3-Agent Synthesis/, `${mode} recovery: artifact must return`);
        assert.match(recovered.engText, /sha256:verified999/, `${mode} recovery: digest must return`);
        assert.equal(recovered.engButtons, 2, `${mode} recovery: decision controls must return`);
        assert.equal(recovered.collabRooms, 1, `${mode} recovery: room row must return`);
      }

      assert.deepEqual(browser.exceptions, [], 'uncaught page exceptions during section 3 room-row and 503/401/403/network-drop recovery tests');
      console.log('PASS C24 browser WorkspaceOverview.Rooms updates and 503/401/403/network-drop/transport-loss artifact withholding + recovery tests');
    } finally {
      await instance.close();
    }
  }
} finally {
  await browser.close();
}

