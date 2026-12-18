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
const run = { id: runId, repo: 'fixture', status: 'ok', summary: 'Initial run summary' };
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
      return route.fulfill({ status: 204 });
    }
    const response = assets[url.pathname];
    return response ? route.fulfill(response) : route.abort();
  });
  await page.goto(origin);
  await page.getByRole('button', { name: 'Approve plan' }).waitFor();
  return { page, errors, decisions, setOverview: next => { overview = next; } };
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

  setOverview(() => ({ json: { ...snapshot, queueOk: false, queue: [] } }));
  await page.evaluate(() => refresh());
  assert.match(await page.locator('#status').innerText(), /queue unreadable/);
  assert.equal(await approve.isDisabled(), true);
  assert.equal(await reject.isDisabled(), true);
  assert.equal(await note.inputValue(), draft);

  for (const response of [
    { json: { ...snapshot, queueOk: undefined } },
    { json: { ...snapshot, queue: null } },
    { body: '{', contentType: 'application/json' }
  ]) {
    setOverview(() => response);
    await page.evaluate(() => refresh());
    assert.equal(await approve.isDisabled(), true);
    assert.equal(await reject.isDisabled(), true);
    assert.equal(await note.inputValue(), draft);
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
