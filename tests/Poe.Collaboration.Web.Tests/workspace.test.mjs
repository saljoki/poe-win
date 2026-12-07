import test from 'node:test';
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import {
  SURFACES,
  defaultOverview,
  formatUsageSummary
} from '../../src/Poe.Collaboration.Web/wwwroot/surfaces.mjs';
import {
  fetchWorkspaceOverview,
  parseSurfaceFromHash,
  submitWorkspaceDecision,
  syncModeOptions
} from '../../src/Poe.Collaboration.Web/wwwroot/workspace.mjs';

test('all C24 web assets have no external URLs, HTML interpreters, eval, or inline handlers', async () => {
  for (const file of ['rooms.js', 'api.mjs', 'index.html', 'rooms.css', 'workspace.mjs', 'surfaces.mjs']) {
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

test('hash routing is stable for all five surfaces and falls back safely to Collaborate for room UUIDs or bogus hashes', () => {
  for (const id of ['collaborate', 'engineering', 'live', 'memory', 'connect']) {
    assert.equal(parseSurfaceFromHash(`#surface=${id}`), id);
  }
  assert.equal(parseSurfaceFromHash('#12000000-0000-4000-8000-000000000001'), 'collaborate');
  assert.equal(parseSurfaceFromHash('#surface=../../admin'), 'collaborate');
  assert.equal(parseSurfaceFromHash(''), 'collaborate');
});

test('mode dropdown stays Roundtable-only without rooms.strategies and exposes verified v2 modes only when authorized', () => {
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

    syncModeOptions(fakeSelect, { capabilities: ['rooms.strategies'], enabledModes: ['roundtable', 'debate', 'lead-specialists', 'research', 'red-team', 'injected-unknown'] });
    assert.deepEqual(options.map(o => o.value), ['roundtable', 'debate', 'lead-specialists', 'research', 'red-team']);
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
