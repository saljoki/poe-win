// CHROMIUM_EXECUTABLE=/usr/bin/chromium node --test tests/PoeWin.Tests/operator-console-browser.cjs
const assert = require('node:assert/strict');
const { readFileSync } = require('node:fs');
const { join } = require('node:path');
const { test } = require('node:test');
const { chromium } = require('playwright');

const source = readFileSync(join(__dirname, '../../src/PoeWin/OperatorConsole.cs'), 'utf8').replace(/\r\n/g, '\n');
const asset = name => source.split(`const string ${name}="""\n`)[1].split('    """;')[0].replace(/^    /gm, '');
const origin = 'https://poe.invalid';
const planId = 'a'.repeat(64);
const runId = 'build-fixture-20261122-0100-1abc';
const draft = 'Add a regression check before publishing';
const pr = 'https://github.com/example/project/pull/12';
const run = { id: runId, pr, repo: 'fixture', status: 'ok', summary: 'Initial run summary' };
const snapshot = {
  updated: new Date().toISOString(), paused: false, current: runId, queueOk: true,
  queue: [{ repo: 'fixture', spec: 'regression', state: 'awaiting_plan', plan: { id: planId, text: 'Check the fixture' } }],
  runs: [run]
};

async function openConsole(t) {
  const browser = await chromium.launch({ executablePath: process.env.CHROMIUM_EXECUTABLE || undefined });
  t.after(() => browser.close());
  const page = await browser.newPage();
  page.setDefaultTimeout(5000);
  await page.clock.install();
  const errors = [];
  const decisions = [];
  let reply = route => route.fulfill({ status: 204 });
  let overview = () => ({ json: snapshot });
  page.on('pageerror', error => errors.push(error.message));
  const assets = {
    '/': { body: asset('Page'), contentType: 'text/html' },
    '/console.js': { body: asset('Script'), contentType: 'text/javascript' },
    '/console.css': { body: asset('Css'), contentType: 'text/css' }
  };
  assets['/'].headers = { 'Content-Security-Policy': "default-src 'none'; script-src 'self'; style-src 'self'; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'" };
  await page.route('**/*', async route => {
    const url = new URL(route.request().url());
    if (url.origin !== origin) return route.abort();
    if (url.pathname === '/overview') return route.fulfill(await overview());
    if (route.request().method() === 'POST') {
      decisions.push({ action: url.pathname, id: url.searchParams.get('id'), body: route.request().postDataJSON() });
      return reply(route);
    }
    const response = assets[url.pathname];
    return response ? route.fulfill(response) : route.abort();
  });
  await page.goto(origin);
  await page.getByRole('button', { name: 'Approve plan' }).waitFor();
  return { page, errors, decisions, setReply: next => { reply = next; }, setOverview: next => { overview = next; } };
}

test('failed overview blocks plan decisions and preserves the draft until recovery', async t => {
  const { page, errors, decisions, setOverview } = await openConsole(t);
  const approve = page.getByRole('button', { name: 'Approve plan' });
  const reject = page.getByRole('button', { name: 'Request changes' });
  const note = page.locator('#plans textarea');
  await note.fill(draft);
  await note.evaluate(element => element.setSelectionRange(4, 16));

  setOverview(() => ({ status: 503 }));
  await page.evaluate(() => refresh());
  assert.equal(await approve.isDisabled(), true);
  assert.equal(await reject.isDisabled(), true);

  // Let an earlier success finish after a newer HTTP failure.
  let releaseOverview, started;
  const pendingOverview = new Promise(resolve => { releaseOverview = resolve; });
  const requestStarted = new Promise(resolve => { started = resolve; });
  setOverview(() => { started(); return pendingOverview; });
  const earlierRefresh = page.evaluate(() => refresh());
  try {
    await requestStarted;
    setOverview(() => ({ status: 503 }));
    await page.evaluate(() => refresh());
  } finally {
    releaseOverview({ json: snapshot });
    await earlierRefresh;
  }

  assert.match(await page.locator('#status').innerText(), /Overview unavailable \(503\)/);
  assert.equal(await approve.isDisabled(), true);
  assert.equal(await reject.isDisabled(), true);
  for (const button of [approve, reject]) await button.evaluate(element => element.click());
  assert.deepEqual(decisions, []);
  assert.deepEqual(await note.evaluate(element => [element.value, element.selectionStart, element.selectionEnd, element === document.activeElement]), [draft, 4, 16, true]);

  for (const response of [
    { json: { ...snapshot, queueOk: false, queue: [] } },
    { json: { ...snapshot, queueOk: undefined } },
    { json: { ...snapshot, queue: null } },
    { body: '{', contentType: 'application/json' }
  ]) {
    setOverview(() => ({ json: snapshot }));
    await page.evaluate(() => refresh());
    assert.equal(await approve.isEnabled(), true);
    assert.equal(await reject.isEnabled(), true);
    setOverview(() => response);
    await page.evaluate(() => refresh());
    assert.equal(await approve.isDisabled(), true);
    assert.equal(await reject.isDisabled(), true);
    assert.equal(await note.inputValue(), draft);
    if (response.json) {
      assert.match(await page.locator('#status').innerText(), /queue unreadable/);
      assert.match(await page.locator('#needs').innerText(), /Queue unavailable/);
    }
  }

  setOverview(() => ({ json: snapshot }));
  await page.evaluate(() => refresh());
  assert.equal(await approve.isEnabled(), true);
  assert.equal(await reject.isEnabled(), true);
  assert.deepEqual(await note.evaluate(element => [element.value, element.selectionStart, element.selectionEnd, element === document.activeElement]), [draft, 4, 16, true]);

  await reject.focus();
  setOverview(() => ({ body: 'not JSON', contentType: 'application/json' }));
  await page.evaluate(() => refresh());
  assert.equal(await reject.isDisabled(), true);
  assert.equal(await note.evaluate(element => element === document.activeElement), true);

  setOverview(() => ({ json: snapshot }));
  await page.evaluate(() => refresh());
  await reject.press('Enter');
  await page.getByText('Plan decision recorded; applied on the next run').waitFor();
  assert.deepEqual(decisions, [{ action: '/reject-plan', id: planId, body: { note: draft } }]);
  assert.equal(await note.inputValue(), '');
  assert.deepEqual(errors, []);
});

test('automatic overview refresh preserves run keyboard focus through updates', async t => {
  const { page, errors, setOverview } = await openConsole(t);
  const button = page.getByRole('button', { name: runId });
  const active = () => page.evaluate(() => {
    const element = document.activeElement;
    return element.tagName === 'BUTTON' ? element.textContent : element.id || element.tagName;
  });
  await button.focus();

  setOverview(() => ({ json: { ...snapshot, runs: [{ ...run, summary: 'Refreshed run summary' }] } }));
  await page.clock.fastForward(10_000);
  await page.getByText('Refreshed run summary').waitFor();
  assert.equal(await active(), runId);

  await page.keyboard.press('Enter');
  const close = page.getByRole('button', { name: 'Close' });
  await close.waitFor();
  setOverview(() => ({ json: { ...snapshot, runs: [{ ...run, summary: 'Refreshed while dialog is open' }] } }));
  await page.clock.fastForward(10_000);
  await page.getByText('Refreshed while dialog is open').waitFor();
  assert.equal(await close.evaluate(element => element === document.activeElement), true);
  // The browser queues the dialog close event separately from hiding the dialog.
  await page.evaluate(() => {
    window.runDialogClosed = new Promise(resolve =>
      document.querySelector('#runlog').addEventListener('close', () => resolve(), { once: true }));
  });
  await page.keyboard.press('Enter');
  await close.waitFor({ state: 'hidden' });
  await page.evaluate(() => window.runDialogClosed);
  assert.equal(await active(), runId);

  setOverview(() => ({ json: { ...snapshot, runs: [] } }));
  await page.clock.fastForward(10_000);
  await button.waitFor({ state: 'detached' });
  assert.equal(await active(), 'runrepo');
  assert.deepEqual(errors, []);
});

const focused = locator => locator.evaluate(node => node === document.activeElement);
const planB = { ...snapshot.queue[0], spec: 'another', plan: { id: 'b'.repeat(64), text: 'Another plan' } };

test('late overview failure cannot disable a newer readable queue', async t => {
  const { page, setOverview } = await openConsole(t);
  const started = Promise.withResolvers(), delayed = Promise.withResolvers();
  setOverview(() => { started.resolve(); return delayed.promise; });
  const first = page.evaluate(() => refresh());
  try {
    await started.promise;
    setOverview(() => ({ json: snapshot }));
    await page.evaluate(() => refresh());
  } finally {
    delayed.resolve({ status: 503 });
    await first;
  }
  assert.match(await page.locator('#status').innerText(), /Running/);
  assert.deepEqual(await page.locator('#plans button').evaluateAll(bs => bs.map(b => b.disabled)), [false, false]);
});

test('polling retains the run link and button without refocusing, with fallbacks when removed', async t => {
  const { page, setOverview } = await openConsole(t);
  const link = page.locator('#runrows a'), button = page.getByRole('button', { name: runId });
  await link.focus();
  await page.evaluate(() => {
    window.runLink = document.activeElement;
    window.runButtonNode = document.querySelector('#runrows button');
    window.blurCount = 0;
    runLink.onblur = () => blurCount++;
  });
  const other = { ...run, id: 'second', pr: undefined };
  setOverview(() => ({ json: { ...snapshot, runs: [other, { ...run, summary: 'Updated', events: [{ at: snapshot.updated, message: 'New event' }] }] } }));
  await page.clock.fastForward(10_000);
  await page.getByText('Updated', { exact: true }).waitFor();
  assert.equal(await focused(link), true);
  assert.equal(await page.evaluate(() => document.activeElement === runLink && runButtonNode.isConnected && blurCount === 0), true);
  setOverview(() => ({ json: { ...snapshot, runs: [{ ...run, pr: null, events: [{ at: snapshot.updated, message: 'Latest event' }] }] } }));
  await page.evaluate(() => refresh());
  assert.equal(await focused(button), true);
  await page.keyboard.press('Enter');
  await page.getByText('Latest event').waitFor();
  await page.keyboard.press('Escape');
  await page.evaluate(() => refresh());
  setOverview(() => ({ json: snapshot }));
  await page.evaluate(() => refresh());
  await link.focus();
  setOverview(() => ({ json: { ...snapshot, runs: [] } }));
  await page.evaluate(() => refresh());
  assert.equal(await focused(page.locator('#runrepo')), true);
});

test('a departing plan moves focus to the next note or plans heading, never another decision', async t => {
  const { page, setOverview } = await openConsole(t);
  for (const control of ['button', 'textarea']) {
    for (const queue of [[], [planB]]) {
      setOverview(() => ({ json: snapshot }));
      await page.evaluate(() => refresh());
      await page.locator('#plans ' + control).first().focus();
      setOverview(() => ({ json: { ...snapshot, queue } }));
      await page.evaluate(() => refresh());
      const target = queue.length ? page.locator('#plans textarea') : page.getByRole('heading', { name: 'Plans awaiting approval' });
      assert.equal(await focused(target), true);
    }
  }
});

test('Needs you and Pipeline preserve the focused PR or fall back to their heading', async t => {
  const { page, setOverview } = await openConsole(t);
  for (const [id, title] of [['needs', 'Needs you'], ['board', 'Pipeline']]) {
    const link = page.locator('#' + id + ' a');
    setOverview(() => ({ json: { ...snapshot, queue: [{ ...snapshot.queue[0], pr }] } }));
    await page.evaluate(() => refresh());
    await link.focus();
    setOverview(() => ({ json: { ...snapshot, queue: [{ ...planB, pr, state: 'held' }] } }));
    await page.evaluate(() => refresh());
    assert.equal(await focused(link), true);
    setOverview(() => ({ json: snapshot }));
    await page.evaluate(() => refresh());
    assert.equal(await focused(page.getByRole('heading', { name: title })), true);
  }
});

test('one decision per digest stays locked during the POST and through older polls', async t => {
  const { page, decisions, setReply, setOverview } = await openConsole(t);
  const started = Promise.withResolvers(), delayed = Promise.withResolvers();
  const pending = Promise.withResolvers(), polling = Promise.withResolvers();
  setReply(async route => { started.resolve(); await delayed.promise; return route.fulfill({ status: 204 }); });
  const section = page.locator('#plans section').first();
  const buttons = section.locator('button'), note = section.locator('textarea');
  const locked = async () => assert.deepEqual(await buttons.evaluateAll(bs => bs.map(b => b.disabled)), [true, true]);
  await note.fill(draft);
  await buttons.first().click();
  await started.promise;
  try {
    await locked();
    setOverview(() => ({ json: { ...snapshot, queue: [...snapshot.queue, planB] } }));
    await page.evaluate(() => refresh());
    await locked();
    assert.equal(await page.locator('#plans section').last().locator('button').first().isEnabled(), true);
    assert.equal(decisions.length, 1);
    await note.fill('edited while waiting');
    setOverview(() => { polling.resolve(); return pending.promise; });
    const older = page.evaluate(() => refresh());
    await polling.promise;
    delayed.resolve();
    await page.getByText(/Plan decision recorded/).waitFor();
    pending.resolve({ json: snapshot });
    await older;
    await locked();
    assert.equal(await note.inputValue(), 'edited while waiting');
    setOverview(() => ({ json: snapshot }));
    await page.evaluate(() => refresh());
    assert.equal(await buttons.first().isEnabled(), true);
    assert.equal(decisions.length, 1);
  } finally {
    delayed.resolve();
    pending.resolve({ json: snapshot });
  }
});

test('a decision result never hides a concurrent overview failure', async t => {
  const { page, setReply, setOverview } = await openConsole(t);
  const delayed = Promise.withResolvers(), started = Promise.withResolvers();
  setReply(async route => { started.resolve(); await delayed.promise; return route.fulfill({ status: 204 }); });
  await page.getByRole('button', { name: 'Approve plan' }).click();
  await started.promise;
  setOverview(() => ({ status: 503 }));
  try { await page.evaluate(() => refresh()); } finally { delayed.resolve(); }
  await page.getByText(/Plan decision recorded/).waitFor();
  assert.match(await page.locator('#status').innerText(), /Overview unavailable/);
  assert.equal(await page.getByRole('button', { name: 'Approve plan' }).isDisabled(), true);
});

for (const failure of ['refused', 'disconnected']) {
  test('decision ' + failure + ' reports the outcome and immediately reloads the queue', async t => {
    const { page, errors, decisions, setReply, setOverview } = await openConsole(t);
    setReply(route => failure === 'refused' ? route.fulfill({ status: 409 }) : route.abort());
    setOverview(() => ({ json: { ...snapshot, queue: [] } }));
    await page.getByRole('button', { name: 'Approve plan' }).click();
    await page.getByText(failure === 'refused' ? /Request refused \(409\)/ : /could not confirm/i).waitFor();
    await page.locator('#plans section').waitFor({ state: 'detached' });
    assert.equal(decisions.length, 1);
    assert.deepEqual(errors, []);
    assert.match(await page.locator('#status').innerText(), /Running/);
  });
}

test('disabled and detached decision handlers refuse even direct calls', async t => {
  const { page, setOverview, decisions } = await openConsole(t);
  const button = await page.getByRole('button', { name: 'Approve plan' }).elementHandle();
  setOverview(() => ({ json: { ...snapshot, queueOk: false } }));
  await page.evaluate(() => refresh());
  // Native click() skips disabled controls. Invoke the handler to exercise its own guard.
  await button.evaluate(b => b.onclick());
  assert.deepEqual(decisions, []);
  setOverview(() => ({ json: snapshot }));
  await page.evaluate(() => refresh());
  assert.equal(await button.isEnabled(), true);
  setOverview(() => ({ json: { ...snapshot, queue: [planB] } }));
  await page.evaluate(() => refresh());
  await button.evaluate(b => b.onclick());
  assert.deepEqual(decisions, []);
});
