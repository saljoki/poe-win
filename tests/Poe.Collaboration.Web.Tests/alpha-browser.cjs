// A04 alpha dashboard browser acceptance against the mock A01 routes (alpha-fake.mjs). Installed Playwright and
// Chromium only; no downloads, no network beyond the loopback fixture. Screenshots go to $ALPHA_SHOTS when set.
const assert = require('node:assert/strict');
const path = require('node:path');
const { chromium } = require('playwright');
const shots = process.env.ALPHA_SHOTS;

(async () => {
  const { demo } = await import('./demo.mjs');
  const fake = await import('./alpha-fake.mjs');
  const { AGENTS } = fake;
  const browser = await chromium.launch({ executablePath: process.env.CHROMIUM_EXECUTABLE || undefined, headless: true });
  let passed = 0;
  const pass = name => { passed++; console.log('PASS ' + name); };

  async function open(width, options = {}) {
    const service = fake.alphaService(options);
    const instance = await demo({ alpha: service });
    const page = await browser.newPage({ viewport: { width, height: 900 } });
    const errors = [], external = [], posts = [];
    page.on('pageerror', e => errors.push(e.message));
    page.on('request', r => { if (r.method() === 'POST') posts.push({ url: r.url(), body: r.postDataJSON() }); });
    await page.route('**/*', route => new URL(route.request().url()).origin === instance.origin ? route.continue() : (external.push(route.request().url()), route.abort()));
    await page.clock.install();
    await page.goto(instance.url);
    await page.locator('#alpha-banner').waitFor();
    const close = async () => {
      assert.deepEqual(errors, []); assert.deepEqual(external, []);
      // No credential entry and no token-shaped text anywhere on the page.
      assert.equal(await page.locator('input[type=password]').count(), 0);
      assert.doesNotMatch(await page.locator('body').innerText(), /\b(sk-|ghp_)[A-Za-z0-9]{6,}/);
      await page.close(); await instance.close();
    };
    return { page, service, instance, posts, close };
  }
  const tick = async (page, n = 1) => { for (let i = 0; i < n; i++) await page.clock.runFor(3100); };
  const shot = async (page, name) => { if (shots) await page.screenshot({ path: path.join(shots, name + '.png'), fullPage: true }); };
  const noOverflow = async page => assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= document.documentElement.clientWidth + 1), 'horizontal overflow');
  const xss = '<img src=x onerror="document.body.dataset.injected=1">';
  const noInjection = async page => {
    assert.equal(await page.locator('#messages img, #brief-text img, #room-list img, #disagreements img, #alpha-agents img, main b, #room-list b').count(), 0);
    assert.equal(await page.evaluate(() => document.body.dataset.injected), undefined);
  };

  async function createRoom(page, { title, brief, seats }) {
    await page.getByRole('button', { name: 'New room' }).click();
    await page.getByLabel('Room name').fill(title);
    await page.getByLabel('Brief', { exact: true }).fill(brief);
    for (const [name, role] of seats) {
      await page.getByRole('checkbox', { name }).check();
      await page.getByRole('textbox', { name: 'Room role for ' + name }).fill(role);
    }
    await page.getByRole('button', { name: 'Create room' }).click();
    await page.getByRole('heading', { name: title, level: 1 }).waitFor();
  }

  try {
    // 1. Native two-seat journey at narrow and desktop widths: labels, create, brief edit, start, steer, pause/resume, synthesis.
    for (const width of [390, 1280]) {
      const { page, posts, close } = await open(width);
      const tag = width === 390 ? 'narrow' : 'desktop';
      assert.equal(await page.locator('#alpha-banner').innerText(), 'Native agents: real subscription-signed-in providers on this PC.');
      const roster = await page.locator('#alpha-agents').innerText();
      assert.match(roster, /Claude Code seat\nClaude Code · Native · Enrolled · Ready/);
      assert.match(roster, /Antigravity · Native · Eligible, not enrolled · Sign-in required/);
      assert.match(roster, /Codex spare seat\nCodex · Native · Disabled/);
      assert.match(roster, /enrolment is not done in the browser/);
      assert.ok(await page.locator('#workspace-summary').isHidden(), 'v1 workspace summary hidden in alpha');
      await noOverflow(page); await shot(page, tag + '-01-roster');

      await page.getByRole('button', { name: 'New room' }).click();
      assert.ok(await page.getByRole('checkbox', { name: 'Antigravity seat' }).isDisabled());
      assert.ok(await page.getByRole('checkbox', { name: 'Codex spare seat' }).isDisabled());
      assert.ok(await page.locator('#mode option[value=debate]').isDisabled());
      assert.match(await page.locator('#mode option[value=debate]').innerText(), /unavailable/);
      await shot(page, tag + '-02-create-dialog');
      await page.getByRole('button', { name: 'Close' }).click();

      await createRoom(page, { title: 'Release risk ' + xss, brief: 'Assess the release plan. ' + xss, seats: [['Claude Code seat', 'Planner'], ['Codex seat', 'Reviewer']] });
      assert.equal(await page.locator('#room-state').innerText(), 'Draft');
      assert.equal(await page.locator('#room-mode').textContent(), 'Roundtable · Native');
      assert.deepEqual(await page.locator('#actions button').allInnerTexts(), ['Start', 'Cancel']);
      assert.match(await page.locator('#brief-text').innerText(), /Assess the release plan\. <img/);
      assert.ok(await page.locator('#compose textarea').isDisabled(), 'no steering before start');
      await shot(page, tag + '-03-draft');

      await page.getByRole('button', { name: 'Edit brief' }).click();
      await page.getByLabel('Room brief').fill('Assess the release plan and its rollback.');
      await page.getByRole('button', { name: 'Save brief' }).click();
      await page.locator('#brief-text').getByText('Assess the release plan and its rollback.').waitFor();

      await page.getByRole('button', { name: 'Start', exact: true }).click();
      await page.locator('#room-state').getByText('Running').waitFor();
      assert.ok(!(await page.locator('#edit-brief').isVisible()), 'brief locked once running');
      await tick(page, 2);
      await page.locator('#messages article').filter({ hasText: 'Planner independent assessment' }).waitFor();
      const first = await page.locator('#messages article').filter({ hasText: 'Planner independent assessment' }).innerText();
      assert.match(first, /Planner \(Claude Code seat\)[\s\S]*Native[\s\S]*Independent assessment · Round 1/);

      await page.getByLabel('Send to').selectOption({ label: 'Reviewer' });
      await page.getByRole('textbox', { name: 'Steering message' }).fill('Focus on rollback ' + xss);
      await page.getByRole('button', { name: 'Send steer' }).click();
      await page.locator('#messages article').filter({ hasText: 'Focus on rollback' }).waitFor();
      assert.match(await page.locator('#messages article').filter({ hasText: 'Focus on rollback' }).innerText(), /Operator[\s\S]*to Reviewer \(Codex seat\)[\s\S]*Steer/);
      await shot(page, tag + '-04-running-steer');

      await page.getByRole('button', { name: 'Pause' }).click();
      await page.locator('#room-state').getByText('Paused').waitFor();
      assert.deepEqual(await page.locator('#actions button').allInnerTexts(), ['Resume', 'Cancel']);
      await page.getByRole('button', { name: 'Resume' }).click();
      await page.locator('#room-state').getByText('Running').waitFor();
      await tick(page, 5);
      await page.locator('#room-state').getByText('Completed').waitFor();
      assert.match(await page.locator('#synthesis').innerText(), /^Synthesis: Planner, Reviewer/);
      assert.match(await page.locator('#disagreements').innerText(), /Whether superseded sources are kept <b>in full<\/b>\.\s*Held by Reviewer \(Codex seat\)/);
      assert.equal(await page.locator('#actions button').count(), 0);
      assert.ok(await page.locator('#compose textarea').isDisabled());
      assert.match(await page.locator('#budget').innerText(), /Turns\s*4 \/ 7[\s\S]*Input tokens\s*400 reported · partial/);
      await noInjection(page); await noOverflow(page);
      await shot(page, tag + '-05-synthesis');
      // Every POST carried an idempotency key and the operator headers were enforced by the fixture.
      assert.ok(posts.every(p => /^[0-9a-f-]{36}$/.test(p.body.data.idempotencyKey)));
      await close();
      pass('native two-seat journey: labels, create, brief edit, start, steer, pause/resume, synthesis, XSS at ' + width + 'px');
    }

    // 2. Synthetic three-seat room is labelled synthetic everywhere; mixed host is labelled mixed.
    {
      const { page, close } = await open(1280, { runtime: 'synthetic' });
      assert.match(await page.locator('#alpha-banner').innerText(), /^Synthetic exercise: built-in fixture agents, no model calls/);
      await createRoom(page, { title: 'Three fixtures', brief: 'Compare three options.',
        seats: [['Planner fixture', 'Planner'], ['Reviewer fixture', 'Reviewer'], ['Observer fixture', 'Observer']] });
      assert.equal(await page.locator('#room-mode').textContent(), 'Roundtable · Synthetic');
      assert.equal(await page.locator('#participants li').count(), 3);
      assert.match(await page.locator('#participants').innerText(), /Synthetic fixture · Synthetic/);
      await page.getByRole('button', { name: 'Start', exact: true }).click();
      await tick(page, 8);
      await page.locator('#room-state').getByText('Completed').waitFor();
      assert.equal(await page.locator('#messages article .tag-synthetic').count(), 7);
      await tick(page);
      await page.locator('#room-list').getByText('Completed · Synthetic · 3 agents').waitFor();
      await shot(page, 'desktop-06-synthetic-three');
      await close();
      const mixed = await open(390, { runtime: 'mixed' });
      assert.match(await mixed.page.locator('#alpha-banner').innerText(), /^Mixed room/);
      await mixed.close();
      pass('synthetic three-seat room and mixed host labelled; 3-agent controls complete');
    }

    // 3. Disabled or newly ineligible provider cannot start a room; the server is never asked.
    {
      const { page, posts, close } = await open(1280);
      await page.getByRole('button', { name: 'New room' }).click();
      await page.evaluate(id => { const c = document.getElementById('seat-' + id); c.disabled = false; c.checked = true;
        const r = c.closest('div').querySelector('.participant-role'); r.hidden = false; r.disabled = false; r.value = 'Forced'; }, AGENTS.disabled);
      await page.getByRole('checkbox', { name: 'Claude Code seat' }).check();
      await page.getByRole('textbox', { name: 'Room role for Claude Code seat' }).fill('Planner');
      await page.getByLabel('Room name').fill('Forced'); await page.getByLabel('Brief', { exact: true }).fill('x');
      await page.getByRole('button', { name: 'Create room' }).click();
      await page.locator('#create-error').getByText('An agent is no longer available.', { exact: false }).waitFor();
      // The Codex seat loses its sign-in while the dialog is open.
      await page.getByRole('checkbox', { name: 'Codex seat' }).check();
      await page.getByRole('textbox', { name: 'Room role for Codex seat' }).fill('Reviewer');
      await page.route('**/alpha/status', async route => {
        const r = await route.fetch(), b = await r.json();
        b.data.agents.find(a => a.agentId === AGENTS.codex).health = 'authRequired';
        await route.fulfill({ response: r, json: b });
      });
      await tick(page);
      await page.waitForTimeout(200);
      await page.getByRole('button', { name: 'Create room' }).click();
      await page.locator('#create-error').getByText('An agent is no longer available.', { exact: false }).waitFor();
      assert.equal(posts.filter(p => p.url.endsWith('/alpha/rooms')).length, 0);
      await close();
      pass('disabled and newly unready providers cannot start a room and no create request is sent');
    }

    // 4. Quota hold: room pauses with an explicit hold, no resume, seat shows the limit; denial and conflict feedback.
    {
      const { page, close } = await open(390, { holds: new Map([[AGENTS.codex, 'usageHold']]) });
      await createRoom(page, { title: 'Quota', brief: 'Check quota handling.', seats: [['Claude Code seat', 'Planner'], ['Codex seat', 'Reviewer']] });
      await page.getByRole('button', { name: 'Start', exact: true }).click();
      await tick(page, 3);
      await page.locator('#room-hold').getByText('Usage hold', { exact: false }).waitFor();
      assert.match(await page.locator('#room-hold').innerText(), /no paid fallback\. Seat: Reviewer \(Codex seat\)\./);
      assert.deepEqual(await page.locator('#actions button').allInnerTexts(), ['Cancel']);
      assert.match(await page.locator('#participants').innerText(), /Usage limit reached · Last turn: Usage limit reached/);
      assert.match(await page.locator('#events').innerText(), /Usage limit reached · Quota exhausted/);
      await shot(page, 'narrow-07-quota-hold');
      // A second room cannot start while one is active.
      await createRoom(page, { title: 'Second', brief: 'Another.', seats: [['Claude Code seat', 'A'], ['Codex seat', 'B']] });
      await page.getByRole('button', { name: 'Start', exact: true }).click();
      await page.locator('#notice').getByText('Another room is using the host.', { exact: false }).waitFor();
      // A brief carrying a token is refused by policy and the text-entry hint is shown.
      await page.getByRole('button', { name: 'Edit brief' }).click();
      await page.getByLabel('Room brief').fill('use sk-abcdefghijkl');
      await page.getByRole('button', { name: 'Save brief' }).click();
      await page.locator('#notice').getByText('If the text contains a key or token', { exact: false }).waitFor();
      await page.getByLabel('Room brief').fill('Plain brief.');
      await close();
      pass('quota hold, host busy and policy refusal feedback');
    }

    // 5. Authorization loss, malformed data, 503 and transport loss withhold every protected item; recovery reloads.
    for (const failure of ['401', 'malformedRoom', 'malformedMessage', '503', 'abort', 'staleReceipt', 'featureRemoved']) {
      const { page, close } = await open(1280);
      await createRoom(page, { title: 'Protected title', brief: 'Protected brief text', seats: [['Claude Code seat', 'Planner'], ['Codex seat', 'Reviewer']] });
      await page.getByRole('button', { name: 'Start', exact: true }).click();
      await tick(page, 2);
      await page.locator('#messages').getByText('Planner independent assessment', { exact: false }).waitFor();
      const handler = async route => {
        const url = route.request().url();
        if (failure === '401') return route.fulfill({ status: 401, json: { schemaVersion: 1, data: { code: 'unauthorized', detail: 'x' } } });
        if (failure === '503') return route.fulfill({ status: 503, json: { schemaVersion: 1, data: { code: 'unavailable', detail: 'x' } } });
        if (failure === 'abort') return route.abort();
        if (failure === 'featureRemoved') return url.endsWith('/status') ? route.fulfill({ status: 404, body: '' }) : route.continue();
        const r = await route.fetch(), b = await r.json();
        if (failure === 'malformedRoom' && /\/rooms\/[0-9a-f-]{36}$/.test(new URL(url).pathname)) b.data.seats[0].runtime = 'synthetic';
        if (failure === 'malformedMessage' && url.includes('/messages?')) b.data = { items: [{ roomId: 'bad', sequence: 0 }], nextCursor: 999 };
        return route.fulfill({ response: r, json: b });
      };
      if (failure === 'staleReceipt') {
        await page.route('**/alpha/rooms/*/pause', async route => {
          const r = await route.fetch(), b = await r.json(); b.data.version = 1; await route.fulfill({ response: r, json: b });
        });
        await page.getByRole('button', { name: 'Pause' }).click();
      } else {
        await page.route('**/api/v1/collaboration/alpha/**', handler);
        await tick(page);
      }
      await page.locator('#notice').getByText(/hidden until|Nothing is shown/).waitFor();
      const body = await page.locator('main').innerText() + await page.locator('#room-list').innerText();
      for (const secret of ['Protected title', 'Protected brief text', 'Planner independent assessment', 'Claude Code seat'])
        assert.ok(!body.includes(secret), failure + ' leaked ' + secret);
      assert.equal(await page.locator('#messages article').count(), 0);
      if (failure === '401') await shot(page, 'desktop-08-withheld-unauthorized');
      if (!['featureRemoved', 'staleReceipt'].includes(failure)) {
        await page.unroute('**/api/v1/collaboration/alpha/**');
        // Nothing read before the loss is reused: the transcript is read again from the start after recovery.
        await page.route('**/alpha/rooms/*/messages?*', async route => {
          const r = await route.fetch(), b = await r.json();
          for (const m of b.data.items) m.content = m.content.replace('Planner independent assessment', 'Reloaded assessment');
          await route.fulfill({ response: r, json: b });
        });
        await tick(page);
        await page.locator('#messages').getByText('Reloaded assessment', { exact: false }).waitFor();
        assert.equal(await page.locator('#messages').getByText('Planner independent assessment', { exact: false }).count(), 0);
        assert.equal(await page.locator('#notice').isHidden(), true);
      }
      await close();
      pass('withholds protected data and recovers: ' + failure);
    }

    // 6. Idempotency: an ambiguous failure retries with the same key; a definite answer does not reuse it.
    {
      const { page, posts, close } = await open(1280);
      await createRoom(page, { title: 'Retry', brief: 'Retry brief.', seats: [['Claude Code seat', 'A'], ['Codex seat', 'B']] });
      await page.route('**/alpha/rooms/*/start', route => route.abort(), { times: 1 });
      await page.getByRole('button', { name: 'Start', exact: true }).click();
      await page.locator('#notice').getByText('Connection interrupted', { exact: false }).waitFor();
      await tick(page);
      await page.getByRole('heading', { name: 'Retry', level: 1 }).waitFor();
      await page.getByRole('button', { name: 'Start', exact: true }).click();
      await page.locator('#room-state').getByText('Running').waitFor();
      const starts = posts.filter(p => p.url.endsWith('/start'));
      assert.equal(starts.length, 2);
      assert.equal(starts[0].body.data.idempotencyKey, starts[1].body.data.idempotencyKey);
      // Two submissions of the steer form in one task send one request.
      await page.getByRole('textbox', { name: 'Steering message' }).fill('Once only');
      await page.evaluate(() => { const f = document.getElementById('compose'); f.requestSubmit(); f.requestSubmit(); });
      await page.locator('#messages').getByText('Once only').waitFor();
      assert.equal(posts.filter(p => p.url.endsWith('/steer')).length, 1);
      // Double activation while a request is in flight sends one request.
      await page.route('**/alpha/rooms/*/pause', async route => { await new Promise(r => setTimeout(r, 300)); await route.continue(); });
      await page.getByRole('button', { name: 'Pause' }).dblclick();
      await page.locator('#room-state').getByText('Paused').waitFor();
      assert.equal(posts.filter(p => p.url.endsWith('/pause')).length, 1);
      await close();
      pass('idempotent retry after transport loss and no duplicate submit');
    }

    // 7. History survives a host restart; a running room comes back paused with its transcript.
    {
      const store = fake.newStore();
      let s = await open(1280, { store });
      await createRoom(s.page, { title: 'Survives restart', brief: 'Keep this.', seats: [['Claude Code seat', 'A'], ['Codex seat', 'B']] });
      await s.page.getByRole('button', { name: 'Start', exact: true }).click();
      await tick(s.page, 2);
      await s.page.locator('#messages').getByText('A independent assessment', { exact: false }).waitFor();
      await s.close();
      s = await open(390, { store });
      await s.page.locator('#room-list').getByText('Survives restart').waitFor();
      assert.match(await s.page.locator('#room-list').textContent(), /Paused · Native · 2 agents/);
      await s.page.locator('#room-list').getByText('Survives restart').click();
      await s.page.locator('#messages').getByText('A independent assessment', { exact: false }).waitFor();
      assert.equal(await s.page.locator('#brief-text').innerText(), 'Keep this.');
      assert.match(await s.page.locator('#events').innerText(), /Paused · Host stopped/);
      assert.deepEqual(await s.page.locator('#actions button').allInnerTexts(), ['Resume', 'Cancel']);
      await shot(s.page, 'narrow-09-history-after-restart');
      await s.close();
      pass('history list and reopen after host restart');
    }

    // 8. Keyboard: create a room and operate controls without a pointer.
    {
      const { page, close } = await open(1280);
      await page.locator('#new-room').focus();
      await page.keyboard.press('Enter');
      assert.equal(await page.evaluate(() => document.activeElement.id), 'title');
      await page.keyboard.type('Keyboard room');
      await page.keyboard.press('Tab'); // mode
      await page.keyboard.press('Tab'); await page.keyboard.type('Brief by keyboard.');
      await page.keyboard.press('Tab'); await page.keyboard.press('Space'); // Claude checkbox
      await page.keyboard.press('Tab'); await page.keyboard.type('Planner');
      await page.keyboard.press('Tab'); await page.keyboard.press('Space'); // Codex checkbox
      await page.keyboard.press('Tab'); await page.keyboard.type('Reviewer');
      // Disabled seats are skipped by Tab; the next stop is the budget.
      await page.keyboard.press('Tab');
      assert.equal(await page.evaluate(() => document.activeElement.id), 'rounds');
      await page.keyboard.press('Enter');
      await page.getByRole('heading', { name: 'Keyboard room', level: 1 }).waitFor();
      await page.getByRole('button', { name: 'Start', exact: true }).focus();
      await page.keyboard.press('Enter');
      await page.locator('#room-state').getByText('Running').waitFor();
      await page.getByRole('button', { name: 'New room' }).focus(); await page.keyboard.press('Enter');
      await page.keyboard.press('Escape');
      assert.equal(await page.locator('#create-dialog').evaluate(d => d.open), false);
      await close();
      pass('keyboard-only create and control');
    }

    // 9. Feature off: the host does not mount /alpha, so the v1 dashboard runs unchanged.
    {
      const instance = await demo();
      const page = await browser.newPage({ viewport: { width: 1280, height: 850 } });
      const errors = []; page.on('pageerror', e => errors.push(e.message));
      await page.goto(instance.url);
      await page.getByRole('heading', { name: 'A durable handoff' }).waitFor();
      assert.ok(await page.locator('#alpha-banner').isHidden());
      assert.ok(await page.locator('#brief-section').isHidden());
      assert.ok(await page.getByLabel('Message type').isVisible());
      assert.equal(await page.evaluate(() => document.body.dataset.alpha), undefined);
      await page.getByRole('button', { name: 'New room' }).click();
      assert.ok(await page.locator('#brief-field').isHidden());
      assert.deepEqual(errors, []);
      await page.close(); await instance.close();
      pass('feature off: v1 dashboard unchanged');
    }
    console.log('alpha browser: ' + passed + ' passed');
  } finally {
    await browser.close();
  }
})().catch(error => { console.error(error); process.exit(1); });
