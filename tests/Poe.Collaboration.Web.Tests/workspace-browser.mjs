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
const fixtureOverview = {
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
  }
};

const browser = await launchChrome();
try {
  for (const width of [390, 1280]) {
    const instance = await demo({ workspaceOverview: fixtureOverview });
    try {
      await browser.send('Emulation.setDeviceMetricsOverride', { width, height: 850, deviceScaleFactor: 1, mobile: width < 500 });
      await browser.send('Page.navigate', { url: instance.url });

      // Wait for room heading and workspace tabs to render
      await browser.evalJs(`new Promise((resolve, reject) => {
        const deadline = Date.now() + 8000;
        const poll = () => {
          const tabs = document.querySelectorAll('#workspace-tabs [role=tab]');
          const title = document.getElementById('room-title')?.textContent;
          if (tabs.length === 5 && title === 'A durable handoff') return resolve(true);
          if (Date.now() > deadline) return reject(new Error('timeout waiting for workspace render: tabs=' + tabs.length + ' title=' + title));
          setTimeout(poll, 50);
        };
        poll();
      })`);

      // Verify Collaborate surface default, unknown usage label, and capability-gated modes
      const collab = await browser.evalJs(`({
        tabs: [...document.querySelectorAll('#workspace-tabs [role=tab]')].map(b => ({ id: b.dataset.surface, selected: b.getAttribute('aria-selected'), text: b.textContent })),
        modes: [...document.querySelectorAll('#mode option')].map(o => o.value),
        summaryText: document.getElementById('workspace-summary').textContent,
        overflow: document.documentElement.scrollWidth > window.innerWidth
      })`);
      assert.equal(collab.tabs.length, 5);
      assert.equal(collab.tabs[0].id, 'collaborate');
      assert.equal(collab.tabs[0].selected, 'true');
      assert.deepEqual(collab.modes, ['roundtable', 'debate', 'lead-specialists', 'research', 'red-team']);
      assert.match(collab.summaryText, /Unknown/);
      assert.equal(collab.overflow, false, `horizontal overflow on Collaborate at ${width}px`);

      // Navigate across all 4 remaining surfaces and verify a11y, XSS safety, disabled states, no fake actions, and zero overflow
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

      // Keyboard navigation (Home returns to Collaborate cleanly)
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
      assert.equal(back.hash, '');

      assert.deepEqual(browser.exceptions, [], `uncaught page exceptions at ${width}px`);
      console.log(`PASS C24 five-surface workspace browser fixture (a11y, XSS, disabled states, unknown usage, zero overflow) at ${width}px`);
    } finally {
      await instance.close();
    }
  }
} finally {
  await browser.close();
}
