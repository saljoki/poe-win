import test from 'node:test';
import assert from 'node:assert/strict';
import { cpSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { fileURLToPath, pathToFileURL } from 'node:url';
import path from 'node:path';

import {
  MEMORY_API_PREFIX,
  MemoryApiError,
  MemoryMutationTracker,
  createMemoryFeature,
  isValidUuid,
  memoryRequest
} from '../../../../src/Poe.Collaboration.Web/Features/Memory/memory-ui.mjs';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const memoryUiSource = readFileSync(
  path.resolve(__dirname, '../../../../src/Poe.Collaboration.Web/Features/Memory/memory-ui.mjs'),
  'utf8'
);

test('memory-ui.mjs passes static XSS and external-origin security audit', () => {
  const forbidden = [
    /\binnerHTML\b/,
    /\bouterHTML\b/,
    /\binsertAdjacentHTML\b/,
    /\bdocument\.write\b/,
    /\beval\s*\(/,
    /\bnew\s+Function\b/,
    /\bjavascript:/i,
    /https?:\/\//i,
    /\bonclick\s*=/i,
    /\bonerror\s*=/i
  ];
  for (const pattern of forbidden) {
    assert.equal(pattern.test(memoryUiSource), false, `Forbidden pattern matched in memory-ui.mjs: ${pattern}`);
  }
});

test('isValidUuid accepts v4 UUIDs and rejects empty/zero/malformed strings', () => {
  assert.equal(isValidUuid('11111111-2222-3333-4444-555555555555'), true);
  assert.equal(isValidUuid('00000000-0000-0000-0000-000000000000'), false);
  assert.equal(isValidUuid('not-a-uuid'), false);
  assert.equal(isValidUuid(null), false);
});

test('MemoryMutationTracker preserves one idempotency key across lost responses and blocks concurrent duplicates', async () => {
  let seq = 0;
  const tracker = new MemoryMutationTracker(() => `00000000-0000-4000-8000-00000000000${++seq}`);
  const seenKeys = [];

  // Attempt 1 fails with simulated dropped network response
  await assert.rejects(
    () => tracker.run('create:note-1', async key => {
      seenKeys.push(key);
      throw new Error('network lost');
    }),
    /network lost/
  );

  // Attempt 2 retries and MUST reuse the exact same idempotency key
  let releaseInflight;
  const inflight = tracker.run('create:note-1', async key => {
    seenKeys.push(key);
    await new Promise(r => { releaseInflight = r; });
    return { ok: true };
  });

  // Concurrent duplicate call while in-flight MUST fail with conflict
  await assert.rejects(
    () => tracker.run('create:note-1', async () => ({ ok: false })),
    err => err instanceof MemoryApiError && err.code === 'conflict'
  );

  releaseInflight();
  const res = await inflight;
  assert.deepEqual(res, { ok: true });
  assert.equal(seenKeys.length, 2);
  assert.equal(seenKeys[0], seenKeys[1], 'Lost-response retry must reuse exact original idempotency key');

  // After successful settlement, a subsequent new operation gets a fresh key
  let nextKey = null;
  await tracker.run('create:note-1', async key => { nextKey = key; return { ok: true }; });
  assert.notEqual(nextKey, seenKeys[0], 'New operation after settlement must generate fresh key');
});

test('memoryRequest attaches X-Poe-Operator on mutations, enforces schemaVersion 1, and rejects invalid envelopes', async () => {
  const calls = [];
  const fakeFetch = async (url, init) => {
    calls.push({ url, init });
    return {
      ok: true,
      status: 200,
      async json() {
        return { schemaVersion: 1, data: { granted: true } };
      }
    };
  };

  const out = await memoryRequest('/consent', {
    method: 'POST',
    body: { idempotencyKey: '11111111-2222-3333-4444-555555555555', granted: true },
    fetcher: fakeFetch
  });
  assert.deepEqual(out, { granted: true });
  assert.equal(calls[0].url, MEMORY_API_PREFIX + '/consent');
  assert.equal(calls[0].init.headers['X-Poe-Operator'], '1');
  assert.equal(calls[0].init.credentials, 'same-origin');
  assert.equal(calls[0].init.cache, 'no-store');
  assert.equal(calls[0].init.redirect, 'error');

  // Invalid schemaVersion rejected
  await assert.rejects(
    () => memoryRequest('/state', {
      fetcher: async () => ({ ok: true, status: 200, async json() { return { schemaVersion: 2, data: {} }; } })
    }),
    err => err instanceof MemoryApiError && err.code === 'invalidResponse'
  );
});

test('MemoryMutationTracker clears keys on definitive errors, retains on ambiguous errors, and guards runExclusive', async () => {
  let seq = 0;
  const tracker = new MemoryMutationTracker(() => `00000000-0000-4000-8000-0000000000${String(++seq).padStart(2, '0')}`);

  let firstKey = null;
  await assert.rejects(
    () => tracker.run('op:definitive', async key => {
      firstKey = key;
      throw new MemoryApiError('invalidInput', 'bad field');
    }),
    err => err.code === 'invalidInput'
  );

  let secondKey = null;
  await tracker.run('op:definitive', async key => {
    secondKey = key;
    return 'ok';
  });
  assert.notEqual(secondKey, firstKey, 'Definitive invalidInput error must clear idempotency key for next attempt');

  let ambigKey1 = null;
  let ambigKey2 = null;
  await assert.rejects(
    () => tracker.run('op:ambig', async key => {
      ambigKey1 = key;
      throw new MemoryApiError('invalidResponse', 'truncated');
    }),
    err => err.code === 'invalidResponse'
  );
  await tracker.run('op:ambig', async key => {
    ambigKey2 = key;
    return 'ok';
  });
  assert.equal(ambigKey1, ambigKey2, 'Ambiguous invalidResponse error must retain exact original idempotency key');

  // runExclusive blocks concurrent duplicate PUT/DELETE
  let release;
  const p = tracker.runExclusive('edit:1', async () => {
    await new Promise(r => { release = r; });
    return 'done';
  });
  await assert.rejects(
    () => tracker.runExclusive('edit:1', async () => 'dup'),
    err => err instanceof MemoryApiError && err.code === 'conflict'
  );
  release();
  assert.equal(await p, 'done');
});

test('the project tab is offered only by a host that lists the project scope', async () => {
  const node = () => ({
    dataset: {}, children: [], options: [], setAttribute() {}, addEventListener() {},
    append(...nodes) { this.children.push(...nodes); },
    replaceChildren(...nodes) { this.children = nodes; }
  });
  const tabs = root => root.children.flatMap(child => [child.dataset?.scopeTab, ...(child.children ? tabs(child) : [])]).filter(Boolean);
  const before = { document: globalThis.document, Option: globalThis.Option };
  globalThis.document = { createElement: node, createTextNode: text => ({ text }) };
  globalThis.Option = class {};
  try {
    for (const scopes of [['personal'], ['personal', 'project']]) {
      const slot = node();
      const feature = createMemoryFeature({
        fetcher: async url => ({ ok: true, async json() { return { schemaVersion: 1, data: url.endsWith('/state') ? { scopes, disclosures: [] } : [] }; } })
      });
      feature.mount(slot, { enabled: true });
      assert.deepEqual(tabs(slot), ['personal'], 'nothing is promised before the host has answered');
      await new Promise(resolve => setTimeout(resolve, 20));
      assert.deepEqual(tabs(slot), scopes);
      feature.unmount(slot);
    }
  } finally {
    Object.assign(globalThis, before);
  }
});

// A mounted page over a fake API. Notes and answers can be changed as another tab, or the clock, would.
async function withPage(body) {
  const node = tag => ({
    tag, dataset: {}, children: [], on: {}, value: '', textContent: '',
    setAttribute() {}, addEventListener(name, handler) { this.on[name] = handler; },
    append(...nodes) { this.children.push(...nodes); },
    replaceChildren(...nodes) { this.children = nodes; }
  });
  const before = { document: globalThis.document, Option: globalThis.Option };
  globalThis.document = { createElement: node, createTextNode: text => ({ textContent: text, dataset: {}, children: [] }) };
  globalThis.Option = class { dataset = {}; children = []; };
  const slot = node('div');
  const all = (root = slot) => [root, ...(root.children ?? []).flatMap(all)];
  const page = {
    slot, asked: [], fail: false, hold: null, erased: true,
    notes: [], consent: { granted: true, revision: 1 },
    note: (noteId, title, more = {}) => ({
      noteId, title, scope: 'personal', version: 1, kind: 'note', body: `${title} body`, topicKey: null, classification: 'private',
      validUntil: '2026-08-01', retainUntil: '2026-10-01', disclosureMode: 'localOnly', conflictState: 'none', conflictingNoteIds: [], ...more
    }),
    all, find: test => all().find(test),
    text: () => all().map(n => n.textContent).join('\n'),
    listed: () => all().filter(n => n.dataset?.selectNote).map(n => n.dataset.selectNote),
    field: name => page.find(n => n.dataset?.editField === name),
    type(target, value) { target.value = value; target.on.input(); },
    settle: () => new Promise(resolve => setTimeout(resolve, 10)),
    async refresh() { feature.update(slot, { enabled: true }); await page.settle(); }
  };
  const feature = createMemoryFeature({
    fetcher: async url => {
      page.asked.push(url);
      if (typeof page.fail === 'function' ? page.fail(url) : page.fail) throw new TypeError('Failed to fetch');
      const query = new URL(url, 'https://poe.test').searchParams.get('q') ?? '';
      const answer = structuredClone(url.endsWith('/state') ? { scopes: ['personal'], consent: page.consent, disclosures: [], forgottenTextErased: page.erased }
        : url.endsWith('/export') ? { exportedUtc: page.asked.length, notes: page.notes } : page.notes.filter(n => n.title.includes(query)));
      if (page.hold && url.includes('/notes')) await page.hold;
      return { ok: true, async json() { return { schemaVersion: 1, data: answer }; } };
    }
  });
  try {
    await body(page, () => { feature.mount(slot, { enabled: true }); return page.settle(); });
  } finally {
    feature.unmount(slot);
    Object.assign(globalThis, before);
  }
}

test('a note deleted elsewhere leaves the page at the next workspace refresh, and an unchanged page is not redrawn', () => withPage(async (page, open) => {
  page.notes = [page.note('n1', 'First'), page.note('n2', 'Second')];
  await open();
  page.find(n => n.dataset?.selectNote === 'n1').on.click();
  assert.match(page.text(), /First body/);
  const [drawn] = page.slot.children;
  await page.refresh();
  assert.equal(page.slot.children[0], drawn, 'nothing changed, so focus and typing are left alone');

  page.fail = true;
  await page.refresh();
  assert.equal(page.slot.children[0], drawn, 'a failed check leaves the page as it is');
  page.fail = false;

  page.find(n => n.dataset?.action === 'export-personal').on.click();
  await page.settle();
  assert.ok(page.find(n => n.dataset?.exportOutput));

  page.notes = [page.notes[1]];
  await page.refresh();
  assert.doesNotMatch(page.text(), /First/, 'not in the list, the open note or the last export');
  assert.deepEqual(page.listed(), ['n2']);

  page.consent = { granted: false, revision: 2 };
  await page.refresh();
  assert.match(page.text(), /Revoked/, 'consent withdrawn elsewhere is shown');
}));

// Each note goes in a way that the list alone does not show: a filter hides it, or the operator's own search reads the list first.
for (const [name, act] of [
  ['a note outside the search', async (page, search) => { await search('Second'); }],
  ['a note that the next search no longer finds', async (page, search, forget) => { forget(); await search(''); }]
]) test(`the shown export does not keep ${name}`, () => withPage(async (page, open) => {
  page.notes = [page.note('n1', 'First'), page.note('n2', 'Second')];
  await open();
  const search = async text => {
    page.type(page.find(n => n.name === 'q'), text);
    page.find(n => n.dataset?.memorySearchForm).on.submit({ preventDefault() {} });
    await page.settle();
  };
  const forget = () => { page.notes = [page.note('n2', 'Second')]; };
  page.find(n => n.dataset?.action === 'export-personal').on.click();
  await page.settle();
  await act(page, search, forget);
  const kept = page.notes.length === 2;
  if (kept) {
    const [drawn] = page.slot.children;
    await page.refresh();
    assert.equal(page.slot.children[0], drawn, 'an export that is still right is left alone');
    assert.match(page.find(n => n.dataset?.exportOutput).textContent, /First body/);
    forget();
  }
  page.fail = true;
  await page.refresh();
  assert.ok(page.find(n => n.dataset?.exportOutput), 'a failed check changes nothing');
  page.fail = false;
  await page.refresh();
  assert.doesNotMatch(page.text(), /First/);
  assert.deepEqual(page.listed(), ['n2']);

  page.asked = [];
  await page.refresh();
  assert.ok(!page.asked.some(url => url.endsWith('/export')), 'without a shown export none is asked for');
}));

test('an export shown while a check is under way is not cleared by it', () => withPage(async (page, open) => {
  page.notes = [page.note('n1', 'First')];
  await open();
  const show = async () => { page.find(n => n.dataset?.action === 'export-personal').on.click(); await page.settle(); };
  await show();
  let release;
  page.hold = new Promise(resolve => { release = resolve; });
  page.notes = [page.note('n1', 'First', { body: 'Changed' })];
  await page.refresh();
  page.hold = null;
  await show();
  release();
  await page.settle();
  assert.match(page.find(n => n.dataset?.exportOutput).textContent, /Changed/);
}));

test('the page says so while the text of a deleted note is not erased', () => withPage(async (page, open) => {
  page.notes = [page.note('n1', 'First')];
  await open();
  const notice = () => page.find(n => n.dataset?.memoryStatus === 'notErased');
  assert.equal(notice(), undefined);
  const remove = async () => {
    page.find(n => n.dataset?.selectNote === 'n1').on.click();
    page.find(n => n.dataset?.action === 'request-delete').on.click();
    page.find(n => n.dataset?.action === 'confirm-delete').on.click();
    await page.settle();
  };
  page.erased = false;
  await remove();
  assert.match(notice().textContent, /not yet erased/);
  assert.doesNotMatch(page.find(n => n.dataset?.memoryStatus === 'ok').textContent, /permanently/);
  page.erased = true;
  await page.refresh();
  assert.equal(notice(), undefined, 'and stops when a later sweep has erased it');
  await remove();
  assert.match(page.find(n => n.dataset?.memoryStatus === 'ok').textContent, /permanently deleted/);
}));

test('a change whose refresh fails keeps that error, and claims nothing about the file', () => withPage(async (page, open) => {
  page.notes = [page.note('n1', 'First')];
  await open();
  const status = name => page.find(n => n.dataset?.memoryStatus === name)?.textContent;
  const act = { preventDefault() {} };
  const select = () => page.find(n => n.dataset?.selectNote === 'n1').on.click();
  const changes = {
    consent: () => page.find(n => n.dataset?.action === 'revoke-consent').on.click(),
    edit: () => { select(); page.find(n => n.dataset?.editNoteForm).on.submit(act); },
    delete: () => { select(); page.find(n => n.dataset?.action === 'request-delete').on.click(); page.find(n => n.dataset?.action === 'confirm-delete').on.click(); }
  };
  page.erased = false;
  for (const [name, change] of Object.entries(changes)) {
    page.fail = url => url.endsWith('/state');
    change();
    await page.settle();
    assert.ok(status('ok'), `${name}: what was done is said`);
    assert.doesNotMatch(status('ok'), /permanently/, name);
    assert.match(status('error') ?? '', /Failed to fetch/, `${name}: the failed read stays visible`);
    assert.equal(status('notErased'), undefined);
  }

  page.fail = false;
  await page.refresh();
  assert.match(status('notErased'), /not yet erased/, 'the next read tells');
  assert.doesNotMatch(status('ok'), /permanently/);
  page.find(n => n.dataset?.memorySearchForm).on.submit(act);
  await page.settle();
  assert.equal(status('error'), undefined, 'a refresh that succeeds clears the error');

  page.fail = url => url.includes('/notes?');
  page.erased = true;
  changes.delete();
  await page.settle();
  assert.match(status('ok'), /permanently deleted/, 'only the state decides that');
  assert.match(status('error') ?? '', /Failed to fetch/);
}));

test('a workspace refresh leaves a half-typed search and an unsaved edit alone', () => withPage(async (page, open) => {
  page.notes = [page.note('n1', 'First'), page.note('n2', 'Second')];
  await open();
  page.find(n => n.dataset?.selectNote === 'n1').on.click();
  page.type(page.find(n => n.name === 'q'), 'Sec');
  page.type(page.field('body'), 'My unsaved edit');
  page.notes = [page.note('n1', 'First', { version: 2, body: 'Changed elsewhere' }), page.notes[1], page.note('n3', 'Third')];
  await page.refresh();
  assert.deepEqual(page.listed(), ['n1', 'n2', 'n3'], 'only a submitted search filters the list');
  assert.equal(page.field('body').value, 'My unsaved edit');
  assert.ok(page.find(n => n.textContent === 'Save edit (v1)'), 'saving it is refused as a conflict, because it was made on the older version');

  page.notes = page.notes.slice(1);
  await page.refresh();
  assert.equal(page.field('body'), undefined, 'the edit goes with a note that was deleted');

  page.find(n => n.dataset?.selectNote === 'n2').on.click();
  page.notes = [page.note('n2', 'Second', { version: 2, body: 'Changed elsewhere' })];
  await page.refresh();
  assert.equal(page.field('body').value, 'Changed elsewhere', 'without an unsaved edit the new text is shown');
}));

test('a check that was overtaken by the operator is dropped, and a hidden page asks nothing', () => withPage(async (page, open) => {
  page.notes = [page.note('n1', 'First')];
  await open();
  let release;
  page.hold = new Promise(resolve => { release = resolve; });
  await page.refresh();
  page.hold = null;
  page.notes = [page.note('n2', 'Second'), page.note('n3', 'Third')];
  page.type(page.find(n => n.name === 'q'), 'Second');
  page.find(n => n.dataset?.memorySearchForm).on.submit({ preventDefault() {} });
  await page.settle();
  release();
  await page.settle();
  assert.deepEqual(page.listed(), ['n2'], 'the older answer does not replace the search result');
  await page.refresh();
  assert.deepEqual(page.listed(), ['n2'], 'a later check asks for the same search');

  page.slot.closest = () => page.slot;
  page.asked = [];
  await page.refresh();
  assert.deepEqual(page.asked, []);
}));

test('a note that lost a conflict is listed, marked and can be deleted, but not edited', () => withPage(async (page, open) => {
  page.notes = [page.note('n1', 'Kept'), page.note('n2', 'Lost', { conflictState: 'superseded', supersededByNoteId: 'n1' })];
  await open();
  assert.match(page.text(), /Lost \(.*\) \[SUPERSEDED\]/);
  page.find(n => n.dataset?.selectNote === 'n2').on.click();
  assert.match(page.text(), /Lost body/);
  assert.equal(page.field('body'), undefined);
  assert.ok(page.find(n => n.dataset?.action === 'request-delete'));
  page.find(n => n.dataset?.selectNote === 'n1').on.click();
  assert.ok(page.field('body'));
}));

test('register.mjs, laid out as the host serves it, registers one memory component', async () => {
  const site = mkdtempSync(path.join(tmpdir(), 'poe-memory-'));
  try {
    cpSync(path.resolve(__dirname, '../../../../src/Poe.Collaboration.Web/Features/Memory'), path.join(site, 'features/memory'), { recursive: true });
    writeFileSync(path.join(site, 'workspace.mjs'), 'export const seen = [];\nexport const registerMemoryFeature = component => seen.push(component);\n');
    await import(pathToFileURL(path.join(site, 'features/memory/register.mjs')));
    const { seen } = await import(pathToFileURL(path.join(site, 'workspace.mjs')));
    assert.deepEqual(seen.map(component => typeof component.mount), ['function']);
  } finally {
    rmSync(site, { recursive: true, force: true });
  }
});
