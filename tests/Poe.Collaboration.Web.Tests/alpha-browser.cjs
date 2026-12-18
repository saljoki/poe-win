// A04 alpha dashboard browser acceptance against the mock A01 routes (alpha-fake.mjs, shapes of #184). Installed
// Playwright and Chromium only; no downloads, no network beyond the loopback fixture. Screenshots go to $ALPHA_SHOTS.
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
  const start = page => page.getByRole('button', { name: 'Start', exact: true });

  async function createRoom(page, { title, brief, seats, deadline }) {
    await page.getByRole('button', { name: 'New room' }).click();
    await page.getByLabel('Room name').fill(title);
    await page.getByLabel('Brief', { exact: true }).fill(brief);
    for (const [name, role] of seats) {
      await page.getByRole('checkbox', { name }).check();
      await page.getByRole('textbox', { name: 'Room role for ' + name }).fill(role);
    }
    if (deadline) await page.getByLabel('Deadline (minutes after start)').fill(String(deadline));
    await page.getByRole('button', { name: 'Create room' }).click();
    await page.getByRole('heading', { name: title, level: 1 }).waitFor();
  }
  const two = [['Planner fixture', 'Planner'], ['Reviewer fixture', 'Reviewer']];

  try {
    for (const width of [390, 1280]) {
      const { page, posts, close } = await open(width);
      const prompt = page.getByLabel('Discussion brief');
      assert.equal(await prompt.getAttribute('autocomplete'), 'off');
      assert.equal(await page.locator('#brief').getAttribute('autocomplete'), 'off');
      assert.equal(await page.locator('#overview').getAttribute('aria-current'), 'page');
      assert.equal(await page.locator('#ready-count').innerText(), '3 of 6 ready');
      await prompt.fill('Release on Friday?');
      await page.getByRole('button', { name: 'Review a change' }).click();
      assert.match(await prompt.inputValue(), /^Review the proposed change[\s\S]*Change: Release on Friday\?$/);
      await page.getByRole('button', { name: 'Find risks' }).click();
      assert.match(await prompt.inputValue(), /^Identify the highest risks[\s\S]*Plan: Release on Friday\?$/);
      await page.getByRole('button', { name: 'Choose participants' }).click();
      await page.setViewportSize({ width, height: 720 });
      const actionsVisible = async () => {
        for (const selector of ['#dismiss', '#create button[type=submit]']) {
          assert.ok(await page.locator(selector).evaluate(button => {
            const r = button.getBoundingClientRect();
            return r.top >= 0 && r.bottom <= innerHeight && r.left >= 0 && r.right <= innerWidth &&
              document.elementFromPoint(r.x + r.width / 2, r.y + r.height / 2) === button;
          }), selector + ' must stay visible at ' + width + 'px');
        }
      };
      await actionsVisible();
      await page.locator('#deadline').focus();
      await actionsVisible();
      assert.ok(await page.locator('#deadline').evaluate(input => {
        const r = input.getBoundingClientRect();
        return document.elementFromPoint(r.x + r.width / 2, r.y + r.height / 2) === input;
      }), 'focused deadline unobscured by the action bar');
      assert.equal(await page.locator('#brief').inputValue(), await prompt.inputValue());
      await page.locator('#brief').fill('Draft for Friday');
      await page.locator('#dismiss').click();
      await tick(page);
      assert.equal(await prompt.inputValue(), 'Draft for Friday');
      await page.getByRole('button', { name: 'New room' }).click();
      assert.equal(await page.locator('#brief').inputValue(), 'Draft for Friday');
      assert.deepEqual(posts, []);
      await page.reload();
      await page.locator('#alpha-roster').waitFor();
      for (const id of ['prompt', 'brief']) assert.equal(await page.locator('#' + id).inputValue(), '');
      await close();
      pass('brief handoff, starter switching, dismissal, no writes and empty draft after reload at ' + width + 'px');
    }

    for (const [failure, status, message, draftSurvives] of [
      ['transport', null, 'Connection interrupted', true],
      ['unavailable', 503, 'The room service is unavailable', true],
      ['unauthorized', 401, 'Operator authorization was lost', false],
      ['denied', 403, 'The host refused this session', false],
      ['invalidResponse', 200, 'The host sent an unexpected response', false]
    ]) {
      const { page, posts, close } = await open(1280);
      await createRoom(page, { title: 'Protected room', brief: 'Protected brief', seats: two });
      await page.locator('#overview').click();
      await page.locator('#alpha-roster').waitFor();
      const prompt = page.locator('#prompt');
      const brief = page.locator('#brief');
      await prompt.fill('Original draft');
      const choose = page.getByRole('button', { name: 'Choose participants' });
      await choose.click();
      await brief.fill('Edited in the dialog');
      await page.getByLabel('Room name').fill('Unsent title');
      await page.getByRole('checkbox', { name: 'Planner fixture' }).check();

      await page.route('**/api/v2/collaboration/availability', route => {
        if (failure === 'transport') return route.abort();
        const data = failure === 'invalidResponse' ? {} : { code: failure, message: 'x' };
        return route.fulfill({ status, json: { schemaVersion: 1, data } });
      }, { times: 1 });
      await tick(page);
      await page.locator('#notice').getByText(message, { exact: false }).waitFor();
      const expected = draftSurvives ? 'Edited in the dialog' : '';
      assert.ok(await page.locator('#create-dialog').isHidden());
      assert.equal(await prompt.inputValue(), expected);
      assert.equal(await brief.inputValue(), '');
      assert.equal(await page.getByLabel('Room name').inputValue(), '');
      for (const id of ['agent-options', 'alpha-agents', 'room-list']) assert.equal(await page.locator('#' + id).locator('*').count(), 0);
      assert.ok(await page.locator('#alpha-roster').isHidden());
      assert.ok(await page.locator('#overview').isDisabled());
      const newRoom = page.getByRole('button', { name: 'New room' });
      assert.ok(await newRoom.isDisabled());

      await tick(page);
      await page.locator('#alpha-roster').waitFor();
      assert.ok(await newRoom.isEnabled());
      assert.equal(await prompt.inputValue(), expected);
      await (draftSurvives ? choose : newRoom).click();
      assert.equal(await brief.inputValue(), expected);
      assert.equal(posts.length, 1, 'the retained room was the only write');
      await close();
      pass((draftSurvives ? 'preserves' : 'clears') + ' the unsent draft on ' + failure + ' and recovers');
    }

    // 1. Two-seat journey at narrow and desktop widths: labels, create, brief edit, start, steer, pause/resume, synthesis.
    for (const width of [390, 1280]) {
      const { page, posts, close } = await open(width);
      const tag = width === 390 ? 'narrow' : 'desktop';
      assert.match(await page.locator('#alpha-banner').innerText(),
        /^Synthetic exercise: built-in fixture agents, no model calls and no subscription usage\. Native providers are off on this host: the native runtime is not enabled/);
      const roster = await page.locator('#alpha-agents').innerText();
      assert.match(roster, /Planner fixture\nfixture-planner · Synthetic · Enrolled · Eligible · Authorized · Quota available/);
      assert.match(roster, /Spare fixture\n.*Disabled · Not eligible now · Not authorized[\s\S]*not in the browser/);
      assert.match(roster, /Signed-out fixture[\s\S]*Poe never asks for or shows credentials here/);
      assert.match(roster, /Held fixture[\s\S]*Usage hold[\s\S]*does not fall back to paid usage/);
      assert.ok(await page.locator('#workspace-summary').isHidden(), 'v1 workspace summary hidden in alpha');
      await noOverflow(page); await shot(page, tag + '-01-roster');

      await page.getByRole('button', { name: 'New room' }).click();
      for (const blocked of ['Spare fixture', 'Signed-out fixture', 'Held fixture']) assert.ok(await page.getByRole('checkbox', { name: blocked }).isDisabled());
      assert.deepEqual(await page.locator('#mode option').allInnerTexts(), ['Roundtable']);
      assert.ok(await page.locator('#budget-fields').isHidden());
      await shot(page, tag + '-02-create-dialog');
      await page.getByRole('button', { name: 'Close' }).click();

      const title = 'Release risk with a delayed rollback and a second deployment window ' + xss;
      await createRoom(page, { title, brief: 'Assess the release plan. ' + xss, seats: two, deadline: 15 });
      const created = posts.find(p => p.url.endsWith('/api/v2/collaboration/rooms')).body;
      assert.deepEqual(Object.keys(created.data).sort(), ['brief', 'deadlineMinutes', 'idempotencyKey', 'mode', 'participants', 'title']);
      assert.equal(created.data.deadlineMinutes, 15);
      assert.equal(await page.locator('#room-state').innerText(), 'Draft');
      assert.equal(await page.locator('#room-mode').textContent(), 'Roundtable · Synthetic');
      assert.deepEqual(await page.locator('#actions button').allInnerTexts(), ['Start', 'Cancel']);
      assert.match(await page.locator('#brief-text').innerText(), /Assess the release plan\. <img/);
      assert.match(await page.locator('#budget').innerText(), /Deadline\s*Set when the room starts[\s\S]*Token usage\s*Not reported by this host/);
      assert.ok(await page.locator('#compose textarea').isDisabled(), 'no steering before start');
      assert.ok(await page.locator('#recipient-field').isHidden());
      if (width === 390) {
        const headingBox = await page.locator('#room-title').boundingBox();
        const actionBox = await page.locator('#actions').boundingBox();
        assert.ok(actionBox.y >= headingBox.y + headingBox.height, 'actions sit below a narrow room heading');
      }
      await shot(page, tag + '-03-draft');

      await page.getByRole('button', { name: 'Edit brief' }).click();
      await page.getByLabel('Room brief').fill('Assess the release plan and its rollback.');
      await page.getByRole('button', { name: 'Save brief' }).click();
      await page.locator('#brief-text').getByText('Assess the release plan and its rollback.').waitFor();
      const edit = posts.find(p => p.url.endsWith('/edit-brief')).body.data;
      assert.deepEqual(Object.keys(edit), ['idempotencyKey', 'expectedRevision', 'text']);

      await start(page).click();
      await page.locator('#room-state').getByText('Running').waitFor();
      assert.deepEqual(posts.find(p => p.url.endsWith('/start')).body.data.text, undefined);
      assert.ok(!(await page.locator('#edit-brief').isVisible()), 'brief locked once running');
      await tick(page, 2);
      const assessment = page.locator('#messages article').filter({ hasText: 'Planner independent assessment' });
      await assessment.waitFor();
      assert.equal(await assessment.getAttribute('data-seat'), '0');
      assert.match(await assessment.innerText(),
        /Planner \(Planner fixture\)[\s\S]*Synthetic[\s\S]*Independent assessment/);

      await page.getByRole('textbox', { name: 'Steering message' }).fill('Focus on rollback ' + xss);
      await page.getByRole('button', { name: 'Send steer' }).click();
      const steer = page.locator('#messages article').filter({ hasText: 'Focus on rollback' });
      await steer.waitFor();
      assert.match(await steer.innerText(), /^Operator[\s\S]*Steer/);
      assert.equal(await steer.getAttribute('data-seat'), null);
      assert.equal(await steer.evaluate(el => getComputedStyle(el, '::before').backgroundColor), 'rgb(237, 241, 246)');
      await shot(page, tag + '-04-running-steer');

      await page.getByRole('button', { name: 'Pause' }).click();
      await page.locator('#room-state').getByText('Paused').waitFor();
      assert.deepEqual(await page.locator('#actions button').allInnerTexts(), ['Resume', 'Cancel']);
      assert.match(await page.locator('#room-hold').innerText(), /^Paused: by the operator\.$/);
      await page.getByRole('button', { name: 'Resume' }).click();
      await page.locator('#room-state').getByText('Running').waitFor();
      await tick(page, 5);
      await page.locator('#room-state').getByText('Completed').waitFor();
      assert.match(await page.locator('#messages article[data-kind=peerRequest]').innerText(), /Reviewer \(Reviewer fixture\)[\s\S]*to Planner \(Planner fixture\)[\s\S]*Peer question/);
      assert.match(await page.locator('#messages article[data-kind=peerReply]').innerText(), /Planner \(Planner fixture\)[\s\S]*to Reviewer \(Reviewer fixture\)/);
      assert.match(await page.locator('#synthesis').innerText(), /^Synthesis: Planner, Reviewer/);
      assert.match(await page.locator('#disagreements').innerText(), /Whether superseded sources are kept <b>in full<\/b>\.\s*Held by Reviewer \(Reviewer fixture\)/);
      assert.equal(await page.locator('#actions button').count(), 0);
      assert.ok(await page.locator('#compose textarea').isDisabled());
      await noInjection(page); await noOverflow(page);
      await shot(page, tag + '-05-synthesis');
      assert.ok(await page.locator('#compose').isHidden());
      assert.ok((await page.locator('#outcome').boundingBox()).y < (await page.locator('#messages').boundingBox()).y);
      const current = page.locator('#room-list .room-link[aria-current=page]');
      assert.match(await current.textContent(), /Completed · Synthetic/);
      await page.locator('#overview').click();
      assert.equal(await page.locator('#prompt').inputValue(), '');
      assert.ok(await page.locator('#outcome').isHidden());
      await page.locator('#room-list .room-link').first().click();
      await page.locator('#outcome').waitFor();
      assert.match(await current.textContent(), /Completed · Synthetic/);
      // Every write carried a fresh UUID key; every command carried the revision it was sent against.
      assert.ok(posts.every(p => /^[0-9a-f-]{36}$/.test(p.body.data.idempotencyKey)));
      assert.ok(posts.filter(p => !p.url.endsWith('/rooms')).every(p => Number.isSafeInteger(p.body.data.expectedRevision)));
      await close();
      pass('two-seat journey: labels, create, brief edit, start, steer, pause/resume, peer dialogue, synthesis, XSS at ' + width + 'px');
    }

    // 2. Three-seat room and its controls; a native host is labelled native.
    {
      const { page, close } = await open(1280);
      await createRoom(page, { title: 'Three fixtures', brief: 'Compare three options.', seats: [...two, ['Observer fixture', 'Observer']] });
      assert.equal(await page.locator('#participants li').count(), 3);
      await start(page).click();
      await tick(page, 7);
      await page.locator('#room-state').getByText('Completed').waitFor();
      assert.equal(await page.locator('#messages article .tag-synthetic').count(), 6);
      assert.equal(await page.locator('#messages article[data-kind=assessment]').count(), 3);
      await tick(page);
      await page.locator('#room-list').getByText('Completed · Synthetic · 3 agents').waitFor();
      await shot(page, 'desktop-06-three-seats');
      await close();
      const nativeAgents = fake.syntheticCatalog().map(a => ({ ...a, mode: 'native', modelId: 'native-model' }));
      const native = await open(390, { execution: 'native', agents: nativeAgents });
      assert.equal(await native.page.locator('#alpha-banner').innerText(), 'Native agents: real subscription-signed-in providers on this PC.');
      assert.match(await native.page.locator('#alpha-agents').innerText(), /native-model · Native · Enrolled/);
      await native.close();
      pass('three-seat room completes; native host labelled native');
    }

    // 3. Disabled or newly ineligible agents cannot start a room; the server is never asked.
    {
      const { page, posts, close } = await open(1280);
      await page.getByRole('button', { name: 'New room' }).click();
      await page.evaluate(id => { const c = document.getElementById('seat-' + id); c.disabled = false; c.checked = true;
        const r = c.closest('div').querySelector('.participant-role'); r.hidden = false; r.disabled = false; r.value = 'Forced'; }, AGENTS.disabled);
      await page.getByRole('checkbox', { name: 'Planner fixture' }).check();
      await page.getByRole('textbox', { name: 'Room role for Planner fixture' }).fill('Planner');
      await page.getByLabel('Room name').fill('Forced'); await page.getByLabel('Brief', { exact: true }).fill('x');
      await page.getByRole('button', { name: 'Create room' }).click();
      await page.locator('#create-error').getByText('An agent is no longer available.', { exact: false }).waitFor();
      await page.getByRole('checkbox', { name: 'Reviewer fixture' }).check();
      await page.getByRole('textbox', { name: 'Room role for Reviewer fixture' }).fill('Reviewer');
      // The Reviewer loses its authorization while the dialog is open.
      await page.route('**/api/v2/collaboration/agents', async route => {
        const r = await route.fetch(), b = await r.json();
        Object.assign(b.data.find(a => a.id === AGENTS.b), { authorization: 'unverified', eligibility: 'blocked', reason: 'authRequired', selectable: false });
        await route.fulfill({ response: r, json: b });
      });
      await tick(page); await page.waitForTimeout(200);
      await page.getByRole('button', { name: 'Create room' }).click();
      await page.locator('#create-error').getByText('An agent is no longer available.', { exact: false }).waitFor();
      assert.equal(posts.filter(p => p.url.endsWith('/rooms')).length, 0);
      await close();
      pass('disabled and newly unready agents cannot start a room and no create request is sent');
    }

    // 4. Usage hold: the room pauses, the seat is named, there is no Resume; busy host and policy refusal feedback.
    {
      const { page, close } = await open(390, { holdAt: 1 });
      await createRoom(page, { title: 'Quota', brief: 'Check quota handling.', seats: two });
      await start(page).click();
      await tick(page, 3);
      await page.locator('#room-hold').getByText('Usage hold on Reviewer (Reviewer fixture)', { exact: false }).waitFor();
      assert.match(await page.locator('#room-hold').innerText(), /^Paused: a provider usage limit was reached; there is no paid fallback\./);
      assert.match(await page.locator('#room-hold').innerText(), /can only be cancelled\. Usage hold on Reviewer \(Reviewer fixture\)\.$/);
      assert.deepEqual(await page.locator('#actions button').allInnerTexts(), ['Cancel']);
      assert.match(await page.locator('#participants').innerText(), /Reviewer fixture · fixture-reviewer · Synthetic · Enrolled · Not eligible now · Authorization unverified · Usage hold/);
      await shot(page, 'narrow-07-usage-hold');
      await page.getByRole('button', { name: 'New room' }).click();
      assert.ok(await page.getByRole('checkbox', { name: 'Reviewer fixture' }).isDisabled(), 'held seat not offered again');
      await page.getByRole('button', { name: 'Close' }).click();
      await page.getByRole('button', { name: 'Cancel', exact: true }).click();
      await page.locator('#room-state').getByText('Cancelled').waitFor();
      assert.equal(await page.locator('#room-hold').innerText(), 'Cancelled: by the operator.');
      await close();
      pass('usage hold pauses the room, names the seat, offers no Resume and withholds the seat');
    }
    {
      const { page, close } = await open(390);
      await createRoom(page, { title: 'Active', brief: 'Keeps the host busy.', seats: two });
      await start(page).click();
      await page.locator('#room-state').getByText('Running').waitFor();
      // A second room cannot start while one is active: Start is not offered.
      await createRoom(page, { title: 'Second', brief: 'Another.', seats: [['Planner fixture', 'A'], ['Observer fixture', 'B']] });
      assert.deepEqual(await page.locator('#actions button').allInnerTexts(), ['Cancel']);
      // A brief carrying a token is refused by policy and the text-entry hint is shown.
      await page.getByRole('button', { name: 'Edit brief' }).click();
      await page.getByLabel('Room brief').fill('use sk-abcdefghijkl');
      await page.getByRole('button', { name: 'Save brief' }).click();
      await page.locator('#notice').getByText('If the text contains a key or token', { exact: false }).waitFor();
      await page.getByLabel('Room brief').fill('é'.repeat(2049)); // 2049 characters, 4098 UTF-8 bytes
      await page.getByRole('button', { name: 'Save brief' }).click();
      await page.locator('#notice').getByText('The brief must be 1 to 4096 UTF-8 bytes.').waitFor();
      await close();
      pass('busy host, policy refusal and size feedback');
    }

    // 4b. Host defect (#184 review): after a UsageLimited/AuthRequired settlement the host still lists resume and the
    // catalog still says the seats are available. Only Cancel is offered, and those seats are not offered again.
    for (const holdReason of ['peer.usageLimited', 'peer.authRequired']) {
      const { page, instance, close } = await open(1280, { holdAt: 1, agentStaysAvailable: true, holdReason });
      await createRoom(page, { title: 'Stuck', brief: 'Check settlement handling.', seats: two });
      await start(page).click();
      await tick(page, 3);
      await page.locator('#room-hold').getByText('can only be cancelled', { exact: false }).waitFor();
      assert.doesNotMatch(await page.locator('#room-hold').innerText(), /resume|owner clears|sign-in renewed/);
      const id = new URL(page.url()).hash.slice(1);
      const host = await page.evaluate(async u => (await (await fetch(u)).json()).data, instance.origin + '/api/v2/collaboration/rooms/' + id);
      assert.ok(host.allowedActions.includes('resume') && host.allowedActions.includes('steer'), 'fixture reproduces the host listing resume');
      assert.deepEqual(await page.locator('#actions button').allInnerTexts(), ['Cancel']);
      assert.ok(await page.locator('#compose textarea').isDisabled());
      if (holdReason === 'peer.usageLimited') await shot(page, 'desktop-07b-settlement-cancel-only');
      await page.getByRole('button', { name: 'Cancel', exact: true }).click();
      await page.locator('#room-state').getByText('Cancelled').waitFor();
      await page.getByRole('button', { name: 'New room' }).click();
      assert.ok(await page.getByRole('checkbox', { name: 'Planner fixture' }).isDisabled());
      assert.ok(await page.getByRole('checkbox', { name: 'Reviewer fixture' }).isDisabled());
      assert.ok(await page.getByRole('checkbox', { name: 'Observer fixture' }).isEnabled());
      assert.match(await page.locator('#seat-help-' + AGENTS.b).innerText(), /usage limit or sign-in problem/);
      await close();
      pass('non-success settlement (' + holdReason + '): cancel only, seats withheld despite the catalog');
    }

    // 5. Authorization loss, malformed data, 503 and transport loss withhold every protected item; recovery reloads.
    for (const failure of ['401', 'malformedRoom', 'malformedMessage', 'wrongExecution', 'roomExecution', '503', 'abort', 'staleReceipt', 'featureRemoved']) {
      const { page, close } = await open(1280);
      await createRoom(page, { title: 'Protected title', brief: 'Protected brief text', seats: two });
      await start(page).click();
      await tick(page, 2);
      await page.locator('#messages').getByText('Planner independent assessment', { exact: false }).waitFor();
      const handler = async route => {
        const url = route.request().url();
        if (failure === '401') return route.fulfill({ status: 401, json: { schemaVersion: 1, data: { code: 'unauthorized', message: 'x' } } });
        if (failure === '503') return route.fulfill({ status: 503, json: { schemaVersion: 1, data: { code: 'unavailable', message: 'x' } } });
        if (failure === 'abort') return route.abort();
        if (failure === 'featureRemoved') return url.endsWith('/availability') ? route.fulfill({ status: 404, body: '' }) : route.continue();
        const r = await route.fetch(), b = await r.json();
        if (failure === 'malformedRoom' && /\/rooms\/[0-9a-f-]{36}$/.test(new URL(url).pathname)) b.data.participants[0].agentId = AGENTS.c;
        if (failure === 'malformedMessage' && url.includes('/messages?')) b.data = { items: [{ sequence: 0 }], nextAfter: null };
        if (failure === 'wrongExecution' && url.endsWith('/agents')) b.data.forEach(a => { a.mode = 'native'; });
        // A mixed host may list a native agent, but a room that says it is synthetic may not seat one.
        if (failure === 'roomExecution' && url.endsWith('/availability')) b.data.mode = 'mixed';
        if (failure === 'roomExecution' && url.endsWith('/agents')) b.data.find(a => a.id === AGENTS.a).mode = 'native';
        if (failure === 'roomExecution' && url.endsWith('/rooms')) b.data = []; // only the single-room read can catch it
        return route.fulfill({ response: r, json: b });
      };
      if (failure === 'staleReceipt') {
        await page.route('**/rooms/*/pause', async route => {
          const r = await route.fetch(), b = await r.json(); b.data.revision = 1; await route.fulfill({ response: r, json: b });
        });
        await page.getByRole('button', { name: 'Pause' }).click();
      } else {
        await page.route('**/api/v2/collaboration/**', handler);
        await tick(page);
      }
      await page.locator('#notice').getByText(/hidden until/).waitFor();
      const body = await page.locator('main').innerText() + await page.locator('#room-list').innerText();
      for (const secret of ['Protected title', 'Protected brief text', 'Planner independent assessment', 'Planner fixture'])
        assert.ok(!body.includes(secret), failure + ' leaked ' + secret);
      assert.equal(await page.locator('#messages article').count(), 0);
      if (failure === '401') await shot(page, 'desktop-08-withheld-unauthorized');
      if (!['featureRemoved', 'staleReceipt'].includes(failure)) {
        await page.unroute('**/api/v2/collaboration/**');
        // Nothing read before the loss is reused: the transcript is read again from the start after recovery.
        await page.route('**/rooms/*/messages?*', async route => {
          const r = await route.fetch(), b = await r.json();
          for (const m of b.data.items) m.text = m.text.replace('Planner independent assessment', 'Reloaded assessment');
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

    // 6. Idempotency: an ambiguous failure retries with the same key; one request per submission.
    {
      const { page, posts, close } = await open(1280);
      await createRoom(page, { title: 'Retry', brief: 'Retry brief.', seats: two });
      await page.route('**/rooms/*/start', route => route.abort(), { times: 1 });
      await start(page).click();
      await page.locator('#notice').getByText('Connection interrupted', { exact: false }).waitFor();
      await tick(page);
      await page.getByRole('heading', { name: 'Retry', level: 1 }).waitFor();
      await start(page).click();
      await page.locator('#room-state').getByText('Running').waitFor();
      const starts = posts.filter(p => p.url.endsWith('/start'));
      assert.equal(starts.length, 2);
      assert.deepEqual(starts[0].body, starts[1].body);
      // Let the post-start refresh land first: the mock advances the revision on each read, as real turns do.
      await page.locator('#messages article').first().waitFor();
      await page.waitForTimeout(300);
      await page.getByRole('textbox', { name: 'Steering message' }).fill('Once only');
      await page.evaluate(() => { const f = document.getElementById('compose'); f.requestSubmit(); f.requestSubmit(); });
      await page.locator('#messages').getByText('Once only').waitFor();
      assert.equal(posts.filter(p => p.url.endsWith('/steer')).length, 1);
      await page.route('**/rooms/*/pause', async route => { await new Promise(r => setTimeout(r, 300)); await route.continue(); });
      await page.getByRole('button', { name: 'Pause' }).dblclick();
      await page.locator('#room-state').getByText('Paused').waitFor();
      assert.equal(posts.filter(p => p.url.endsWith('/pause')).length, 1);
      // A stale revision gets a refresh and a prompt, not a silent retry.
      await page.route('**/rooms/*/resume', route => route.fulfill({ status: 409, json: { schemaVersion: 1, data: { code: 'staleVersion', message: 'x' } } }), { times: 1 });
      await page.getByRole('button', { name: 'Resume' }).click();
      await page.locator('#notice').getByText('The room changed. Review the refreshed room before acting again.').waitFor();
      assert.equal(posts.filter(p => p.url.endsWith('/resume')).length, 1);
      await close();
      pass('idempotent retry after transport loss, single-flight writes, stale revision prompt');
    }

    // 7. History survives a host restart; a running room comes back paused with its transcript.
    {
      const store = fake.newStore();
      let s = await open(1280, { store });
      await createRoom(s.page, { title: 'Survives restart', brief: 'Keep this.', seats: [['Planner fixture', 'A'], ['Reviewer fixture', 'B']] });
      await start(s.page).click();
      await tick(s.page, 2);
      await s.page.locator('#messages').getByText('A independent assessment', { exact: false }).waitFor();
      await s.close();
      s = await open(390, { store });
      await s.page.locator('#room-list').getByText('Survives restart').waitFor();
      assert.match(await s.page.locator('#room-list').textContent(), /Paused · Synthetic · 2 agents/);
      await s.page.locator('#room-list').getByText('Survives restart').click();
      await s.page.locator('#messages').getByText('A independent assessment', { exact: false }).waitFor();
      assert.equal(await s.page.locator('#brief-text').innerText(), 'Keep this.');
      assert.match(await s.page.locator('#room-hold').innerText(), /^Paused: the host stopped; check the transcript before resuming\./);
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
      await page.keyboard.press('Tab'); await page.keyboard.press('Space');
      await page.keyboard.press('Tab'); await page.keyboard.type('Planner');
      await page.keyboard.press('Tab'); await page.keyboard.press('Space');
      await page.keyboard.press('Tab'); await page.keyboard.type('Reviewer');
      await page.keyboard.press('Tab'); // Observer checkbox, left unticked; its role field is disabled
      await page.keyboard.press('Tab'); // blocked seats are skipped
      assert.equal(await page.evaluate(() => document.activeElement.id), 'deadline');
      await page.keyboard.press('Enter');
      await page.getByRole('heading', { name: 'Keyboard room', level: 1 }).waitFor();
      const roomLink = page.locator('#room-list .room-link[aria-current=page]');
      const roomHash = new URL(page.url()).hash;
      await page.getByRole('button', { name: 'Edit brief' }).click();
      await page.getByLabel('Room brief').fill('Unsent edit');
      await page.getByRole('tab', { name: 'Engineering' }).click();
      assert.ok(await page.locator('#panel-collaborate').isHidden());
      await roomLink.click();
      assert.equal(new URL(page.url()).hash, roomHash);
      assert.equal(await page.getByRole('tab', { name: 'Collaborate' }).getAttribute('aria-selected'), 'true');
      assert.equal(await page.getByLabel('Room brief').inputValue(), 'Unsent edit');
      await page.getByRole('button', { name: 'Discard changes' }).click();
      for (const control of [roomLink, start(page)]) {
        await control.focus();
        await control.evaluate(el => { window.focusedBeforePoll = el; });
        await tick(page);
        await page.waitForFunction(() => !window.focusedBeforePoll.isConnected);
        assert.ok(await control.evaluate(el => el === document.activeElement));
      }
      await start(page).focus();
      await page.keyboard.press('Enter');
      await page.locator('#room-state').getByText('Running').waitFor();
      await page.getByRole('button', { name: 'New room' }).focus(); await page.keyboard.press('Enter');
      await page.keyboard.press('Escape');
      assert.equal(await page.locator('#create-dialog').evaluate(d => d.open), false);
      await close();
      pass('keyboard create and control, focus across polls, and return to the current room from Engineering');
    }

    // 9. Feature off: after a failed discovery poll, v1 can still take over and restore its controls.
    {
      const instance = await demo();
      const page = await browser.newPage({ viewport: { width: 1280, height: 850 } });
      const errors = []; page.on('pageerror', e => errors.push(e.message));
      await page.clock.install();
      await page.route('**/api/v2/collaboration/availability', route => route.abort(), { times: 1 });
      await page.goto(instance.url);
      await page.locator('#notice').getByText('Connection interrupted', { exact: false }).waitFor();
      const newRoom = page.getByRole('button', { name: 'New room' });
      assert.ok(await newRoom.isDisabled());
      await tick(page);
      await page.getByRole('heading', { name: 'A durable handoff' }).waitFor();
      assert.ok(await page.locator('#notice').isHidden());
      assert.ok(await page.locator('#alpha-banner').isHidden());
      assert.ok(await page.locator('#brief-section').isHidden());
      assert.ok(await page.getByLabel('Message type').isVisible());
      assert.ok(await page.getByLabel('Send to').isVisible());
      assert.equal(await page.evaluate(() => document.body.dataset.alpha), undefined);
      await newRoom.click();
      assert.ok(await page.locator('#brief-field').isHidden());
      assert.ok(await page.locator('#deadline-field').isHidden());
      assert.ok(await page.locator('#budget-fields').isVisible());
      assert.deepEqual(errors, []);
      await page.close(); await instance.close();
      pass('feature off after a failed poll: v1 dashboard restores its controls');
    }
    console.log('alpha browser: ' + passed + ' passed');
  } finally {
    await browser.close();
  }
})().catch(error => { console.error(error); process.exit(1); });
