// A04 alpha dashboard browser acceptance against the mock A01 routes (alpha-fake.mjs, shapes of #184). Installed
// Playwright and Chromium only; no downloads, no network beyond the loopback fixture. Screenshots go to $ALPHA_SHOTS.
const assert = require('node:assert/strict');
const path = require('node:path');
const { chromium } = require('playwright');
const shots = process.env.ALPHA_SHOTS;
// The page's three designs share everything this file checks, so it runs once for each: POE_DESIGN names one, the default otherwise.
const design = process.env.POE_DESIGN;

(async () => {
  const { demo } = await import('./demo.mjs');
  const fake = await import('./alpha-fake.mjs');
  const { AGENTS } = fake;
  const { defaultOverview } = await import('../../src/Poe.Collaboration.Web/wwwroot/surfaces.mjs');
  const browser = await chromium.launch({ executablePath: process.env.CHROMIUM_EXECUTABLE || undefined, headless: true });
  let passed = 0;
  const pass = name => { passed++; console.log('PASS ' + name); };

  async function open(width, options = {}, { ready = true, engineering = false, ...pageOptions } = {}) {
    const service = fake.alphaService(options);
    const overview = defaultOverview();
    overview.surfaces.find(s => s.id === 'engineering').enabled = overview.engineering.enabled = true;
    const instance = await demo({ alpha: service, ...(engineering ? { workspaceOverview: overview } : {}) });
    const page = await browser.newPage({ viewport: { width, height: 900 }, ...pageOptions });
    const errors = [], external = [], posts = [];
    page.on('pageerror', e => errors.push(e.message));
    page.on('request', r => { if (r.method() === 'POST') posts.push({ url: r.url(), body: r.postDataJSON() }); });
    await page.route('**/*', route => new URL(route.request().url()).origin === instance.origin ? route.continue() : (external.push(route.request().url()), route.abort()));
    if (design) await page.addInitScript(name => localStorage.setItem('poe.design', name), design);
    await page.addInitScript(() => {
      window.openReads = 0;
      const count = read => function (...args) { window.openReads++; const done = () => { window.openReads--; };
        const answer = read.apply(this, args); answer.then(done, done); return answer; };
      window.fetch = count(window.fetch); Response.prototype.json = count(Response.prototype.json);
    });
    await page.clock.install();
    await page.goto(instance.url);
    if (design) assert.equal(await page.evaluate(() => document.documentElement.dataset.design), design, 'POE_DESIGN names a design of the page');
    if (ready) await page.locator('#alpha-banner').waitFor();
    await page.clock.pauseAt(await page.evaluate(() => Date.now() + 1000));
    await idle(page);
    const close = async () => {
      assert.deepEqual(errors, []); assert.deepEqual(external, []);
      // No credential entry and no token-shaped text anywhere on the page.
      assert.equal(await page.locator('input[type=password]').count(), 0);
      assert.doesNotMatch(await page.locator('body').innerText(), /\b(sk-|ghp_)[A-Za-z0-9]{6,}/);
      await page.close(); await instance.close();
    };
    return { page, service, instance, posts, close };
  }
  // The page polls only when a test fires its timer, and a tick ends when the reads it started have been rendered: openReads
  // counts the requests whose answer the page has not read yet. The mock takes a turn on every room read, so a command sent
  // during a read would be refused as stale.
  const idle = page => page.waitForFunction(() => !window.openReads);
  const poll = page => page.clock.runFor(3100);
  const tick = async (page, n = 1) => { for (let i = 0; i < n; i++) { await poll(page); await idle(page); } };
  // The next account-holds read: the host answers it at once, and the page sees that answer only when it is let go.
  async function holdNextRead(page) {
    let open, seen;
    const gate = new Promise(r => { open = r; }), started = new Promise(r => { seen = r; });
    await page.route('**/api/v2/collaboration/account-holds', async route => {
      const response = await route.fetch(); seen(); await gate; await route.fulfill({ response });
    }, { times: 1 });
    return { started, open };
  }
  async function within(promise, what, ms = 5000) {
    let timer;
    try { return await Promise.race([promise, new Promise((_, reject) => { timer = setTimeout(() => reject(new Error(what + ': nothing within ' + ms + ' ms')), ms); })]); }
    finally { clearTimeout(timer); }
  }
  const shot = async (page, name) => { if (shots) await page.screenshot({ path: path.join(shots, name + '.png'), fullPage: true }); };
  const noOverflow = async page => assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= document.documentElement.clientWidth + 1), 'horizontal overflow');
  // Every control on a phone that a finger has to hit. A checkbox counts with its label.
  const fingerSized = async page => assert.deepEqual(await page.locator('button, select, textarea, summary, input, .prompts-field').evaluateAll(all => all
    .map(n => n.type === 'checkbox' ? n.closest('label') : n).filter(n => n.checkVisibility())
    .map(n => [n.id || n.className || n.textContent.trim(), Math.round(n.getBoundingClientRect().height * 10) / 10]).filter(([, h]) => h < 44)), [], 'controls under 44 pixels');
  const saysPracticeOnce = async page => {
    assert.equal(await page.locator('#room-agents').textContent(), 'Practice agents');
    assert.equal((await page.locator('body').innerText()).match(/practice|synthetic/gi).length, 1, 'an open room names its agents\' kind once');
  };
  const xss = '<img src=x onerror="document.body.dataset.injected=1">';
  const noInjection = async page => {
    assert.equal(await page.locator('#messages img, #brief-text img, #room-list img, #disagreements img, #synthesis img, #agent-options img, #hold-accounts img, main b, #room-list b').count(), 0);
    assert.equal(await page.evaluate(() => document.body.dataset.injected), undefined);
  };
  const start = page => page.getByRole('button', { name: 'Start room' });
  const focused = page => page.evaluate(() => document.activeElement.id || document.activeElement.textContent.trim());
  // The start page holds the form for a new room and the list of earlier ones.
  const home = async page => { await page.locator('#overview').click(); await page.locator('#alpha-roster').waitFor(); };

  async function createRoom(page, { title, brief, seats, deadline }) {
    const another = page.getByRole('button', { name: 'New room', exact: true });
    if (await another.isVisible()) await another.click();
    await page.getByLabel('Room name').fill(title);
    await page.getByLabel('Brief', { exact: true }).fill(brief);
    for (const [name, role] of seats) {
      await page.getByRole('checkbox', { name }).check();
      await page.getByRole('textbox', { name: 'Role for ' + name }).fill(role);
    }
    if (deadline) await page.getByLabel('Time limit in minutes').fill(String(deadline));
    await page.getByRole('button', { name: 'Create room' }).click();
    await page.getByRole('heading', { name: title, level: 1 }).waitFor();
    await idle(page);
  }
  const two = [['Planner fixture', 'Planner'], ['Reviewer fixture', 'Reviewer']];

  try {
    // ALPHA_ONLY names one part: rooms (sections 0 to 9), designs (9b) or holds (10). Parts can run at the same time.
    const part = name => (process.env.ALPHA_ONLY || name) === name;
    if (part('rooms')) {
    // 0. The start page: the form keeps what was typed while the page refreshes, a room takes its name from its brief, and nothing is sent
    // before the operator asks.
    for (const width of [390, 1280]) {
      const { page, posts, close } = await open(width);
      const brief = page.getByLabel('Brief', { exact: true }), planner = page.getByRole('checkbox', { name: 'Planner fixture' });
      assert.equal(await brief.getAttribute('autocomplete'), 'off');
      assert.equal(await page.locator('#overview').getAttribute('aria-current'), 'page');
      assert.ok(await page.locator('#new-room').isHidden(), 'the form is on the page');
      assert.equal(await page.locator('#seats-help').textContent(), 'Choose 2 to 3 and type a role for each. 3 of 6 are ready.');
      await brief.fill('Release on Friday? We are on call until Monday.');
      await planner.check();
      const role = page.getByRole('textbox', { name: 'Role for Planner fixture' });
      await role.pressSequentially('Plan');
      await tick(page);
      await page.keyboard.type('ner');
      assert.deepEqual([await role.inputValue(), await planner.isChecked(), await brief.inputValue()], ['Planner', true, 'Release on Friday? We are on call until Monday.'],
        'a refresh takes neither the text nor the place');
      // A catalog that changes rebuilds the seats, and keeps what was typed and the place in it.
      await page.route('**/api/v2/collaboration/agents', async route => {
        const r = await route.fetch(), b = await r.json(); Object.assign(b.data.find(a => a.id === AGENTS.c), { displayName: 'Renamed fixture' });
        await route.fulfill({ response: r, json: b });
      }, { times: 1 });
      await tick(page);
      assert.ok(await page.getByRole('checkbox', { name: 'Renamed fixture' }).isVisible());
      assert.deepEqual([await role.inputValue(), await planner.isChecked(), await page.evaluate(() => document.activeElement.getAttribute('aria-label'))],
        ['Planner', true, 'Role for Planner fixture']);
      await tick(page);
      await page.getByRole('button', { name: 'Create room' }).click();
      await page.locator('#create-error').getByText('Choose 2 to 3 agents.').waitFor();
      assert.deepEqual(posts, []);
      await page.getByRole('checkbox', { name: 'Reviewer fixture' }).check();
      await page.getByRole('textbox', { name: 'Role for Reviewer fixture' }).fill('Reviewer');
      await page.getByRole('button', { name: 'Create room' }).click();
      await page.getByRole('heading', { name: 'Release on Friday?', level: 1 }).waitFor();
      assert.equal(posts[0].body.data.title, 'Release on Friday?');
      await idle(page);
      assert.equal(await focused(page), 'room-title', 'the keyboard goes on from the new room');
      await home(page);
      assert.deepEqual(await page.locator('#create').evaluate(f => [f.elements.brief.value, f.elements.title.value, f.elements.deadline.value,
        document.querySelectorAll('#agent-options :checked').length, document.querySelectorAll('.participant-role:enabled').length]), ['', '', '30', 0, 3], 'a created room leaves an empty form');
      // Typing a role seats the agent. A seat that is away for one read comes back with its tick and its role.
      await page.getByRole('textbox', { name: 'Role for Planner fixture' }).pressSequentially('Pl');
      assert.ok(await planner.isChecked());
      const away = async route => {
        const r = await route.fetch(), b = await r.json(); Object.assign(b.data.find(a => a.id === AGENTS.a), { eligibility: 'blocked', reason: 'unavailable', selectable: false });
        await route.fulfill({ response: r, json: b });
      };
      await idle(page); // the read that opening this page started must not take the answer meant for the next one
      await page.route('**/api/v2/collaboration/agents', away, { times: 1 });
      await tick(page);
      assert.ok(await planner.isDisabled());
      await page.keyboard.type('anner');
      assert.equal(await brief.inputValue(), '', 'what is typed meanwhile goes into no other field');
      await tick(page);
      assert.deepEqual([await planner.isChecked(), await page.getByRole('textbox', { name: 'Role for Planner fixture' }).inputValue()], [true, 'Pl']);
      await brief.fill('Unsent'); await page.reload();
      await page.locator('#alpha-roster').waitFor();
      assert.equal(await brief.inputValue(), '');
      await idle(page);
      await close();
      pass('start form keeps its text across refreshes, names the room and is empty after it at ' + width + 'px');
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
      await home(page);
      await idle(page);
      const brief = page.locator('#brief');
      await brief.fill('Original draft');
      await page.getByLabel('Room name').fill('Unsent title');
      await page.getByRole('checkbox', { name: 'Planner fixture' }).check();

      await page.route('**/api/v2/collaboration/availability', route => {
        if (failure === 'transport') return route.abort();
        const data = failure === 'invalidResponse' ? {} : { code: failure, message: 'x' };
        return route.fulfill({ status, json: { schemaVersion: 1, data } });
      }, { times: 1 });
      await tick(page);
      await page.locator('#notice').getByText(message, { exact: false }).waitFor();
      const expected = draftSurvives ? 'Original draft' : '';
      assert.equal(await brief.inputValue(), expected);
      assert.equal(await page.locator('#title').inputValue(), draftSurvives ? 'Unsent title' : '', 'a repeated request needs the same name');
      assert.ok(await page.locator('#rooms').isHidden(), 'nothing is said about rooms that cannot be read');
      for (const id of ['agent-options', 'room-list', 'hold-accounts']) assert.equal(await page.locator('#' + id).locator('*').count(), 0);
      assert.equal(await page.locator('#seats-help').textContent(), '');
      assert.ok(await page.locator('#alpha-roster').isHidden());
      assert.ok(await page.locator('#overview').isDisabled());

      await tick(page);
      await page.locator('#alpha-roster').waitFor();
      assert.ok(await page.locator('#overview').isEnabled());
      assert.equal(await brief.inputValue(), expected);
      assert.equal(await page.getByRole('checkbox', { name: 'Planner fixture' }).isChecked(), draftSurvives);
      assert.equal(posts.length, 1, 'the retained room was the only write');
      assert.ok(await page.locator('#room-list .room-link').isVisible());
      await close();
      pass((draftSurvives ? 'preserves' : 'clears') + ' the unsent brief on ' + failure + ' and recovers');
    }

    // 0b. Same brief again fills the form from a closed room and sends nothing. That text came from the host, so no failure leaves it there.
    for (const failure of ['transport', 'unavailable']) {
      const { page, posts, close } = await open(1280);
      await page.locator('#brief').fill('No agents yet.');
      await page.getByRole('button', { name: 'Create room' }).click();
      await page.locator('#create-error').getByText('Choose 2 to 3 agents.').waitFor();
      await createRoom(page, { title: 'Protected room', brief: 'Protected brief', seats: two });
      await page.getByRole('button', { name: 'Cancel room' }).click();
      await page.locator('#room-state').getByText('Cancelled').waitFor();
      await idle(page);
      assert.equal(await focused(page), 'room-title', 'the button that was used is gone');
      const form = () => page.locator('#create').evaluate(f => [f.elements.brief.value, f.elements.title.value,
        ...[...document.querySelectorAll('#agent-options :checked')].map(c => c.closest('.agent-option').querySelector('.participant-role').value)]);
      await page.getByRole('button', { name: 'Same brief again' }).click();
      const filled = ['Protected brief', 'Protected room', 'Planner', 'Reviewer'];
      assert.deepEqual(await form(), filled);
      assert.equal(await focused(page), 'brief');
      await tick(page);
      assert.deepEqual(await form(), filled, 'a refresh leaves the form as it is');
      assert.equal(await page.locator('#create-error').textContent(), '');
      assert.equal(posts.length, 2, 'only the first room and its end were sent');
      await page.route('**/api/v2/collaboration/availability', route => failure === 'transport' ? route.abort()
        : route.fulfill({ status: 503, json: { schemaVersion: 1, data: { code: failure, message: 'x' } } }), { times: 1 });
      await tick(page);
      await page.locator('#notice').getByText('are hidden until', { exact: false }).waitFor();
      assert.ok(!(await page.evaluate(() => [document.body.textContent, ...[...document.querySelectorAll('input,textarea')].map(n => n.value)].join(' '))).includes('Protected'));
      await tick(page);
      assert.deepEqual(await form(), ['', '']);
      await close();
      pass('same brief again fills the form, sends nothing and is withheld on ' + failure);
    }

    // 0c. The host made the room and its answer was lost. The form comes back as it was, so sending it again is the same request.
    {
      const { page, service, posts, close } = await open(1280);
      await page.locator('#brief').fill('Is the answer lost?');
      for (const [name, role] of two) await page.getByRole('textbox', { name: 'Role for ' + name }).fill(role);
      await page.getByLabel('Time limit in minutes').fill('45');
      await page.route('**/api/v2/collaboration/rooms', async route => { if (route.request().method() !== 'POST') return route.fallback(); await route.fetch(); await route.abort(); }, { times: 1 });
      await page.getByRole('button', { name: 'Create room' }).click();
      await page.locator('#notice').getByText('Connection interrupted', { exact: false }).waitFor();
      await tick(page);
      assert.deepEqual(await page.locator('.participant-role:enabled').evaluateAll(all => all.map(n => n.value)), ['Planner', 'Reviewer', '']);
      assert.equal(await page.locator('#deadline').inputValue(), '45');
      await page.getByRole('button', { name: 'Create room' }).click();
      await page.getByRole('heading', { name: 'Is the answer lost?', level: 1 }).waitFor();
      assert.deepEqual([posts.length, service.store.rooms.size], [2, 1]);
      assert.deepEqual(posts[1].body, posts[0].body);
      await idle(page);
      await close();
      pass('a create whose answer was lost is repeated as the same request');
    }

    // 1. Two-seat journey at narrow and desktop widths: labels, create, brief edit, start, steer, pause/resume, synthesis.
    for (const width of [390, 1280]) {
      const { page, posts, close } = await open(width);
      const tag = width === 390 ? 'narrow' : 'desktop';
      assert.match(await page.locator('#alpha-banner').textContent(),
        /^Practice agents: built into Poe for testing\. No model is called and no subscription is used\. Real agents are off on this host: they have not been switched on/);
      const seats = await page.locator('#agent-options').innerText();
      assert.match(seats, /^Planner fixture\s+fixture-planner\s+Reviewer/, 'a ready agent shows no signals');
      assert.doesNotMatch(seats, /\bEnrolled|Eligible|eligible|uthorized|Quota|unverified|Practice/, 'the reason is enough: no raw signals');
      assert.match(seats, /\sSpare fixture\s+fixture-spare\. Disabled by the owner\.[^\n]*not in the browser\./);
      assert.match(seats, /\sSigned-out fixture\s+fixture-signed-out\. Sign in to this provider[^\n]*Poe never asks for or shows credentials here\./);
      assert.match(seats, /\sHeld fixture\s+fixture-held\. On a usage hold[^\n]*does not fall back to paid usage\.$/);
      assert.ok(await page.locator('#workspace-summary').isHidden(), 'v1 workspace summary hidden in alpha');
      assert.ok(await page.locator('#workspace-tabs').isHidden(), 'no tab bar with one surface switched on');
      await noOverflow(page); if (width === 390) await fingerSized(page); await shot(page, tag + '-01-roster');

      for (const blocked of ['Spare fixture', 'Signed-out fixture', 'Held fixture']) assert.ok(await page.getByRole('checkbox', { name: blocked }).isDisabled());
      assert.deepEqual(await page.locator('#mode option').allTextContents(), ['Roundtable']);
      assert.ok(await page.locator('#mode').isHidden(), 'one mode is no choice');
      assert.ok(await page.locator('#budget-fields').isHidden());
      assert.equal(await page.locator('.no-history').isVisible(), true);

      const title = 'Release risk with a delayed rollback and a second deployment window ' + xss;
      await createRoom(page, { title, brief: 'Assess the release plan. ' + xss, seats: two, deadline: 15 });
      const created = posts.find(p => p.url.endsWith('/api/v2/collaboration/rooms')).body;
      assert.deepEqual(Object.keys(created.data).sort(), ['brief', 'deadlineMinutes', 'idempotencyKey', 'mode', 'participants', 'title']);
      assert.equal(created.data.deadlineMinutes, 15);
      assert.equal(await page.locator('#room-state').textContent(), 'Draft');
      assert.equal(await page.locator('#room-turn').textContent(), 'of 5 turns, one at a time. Nothing runs until you start it.');
      assert.deepEqual(await page.locator('#messages .turn').evaluateAll(all => all.map(t => [t.dataset.kind, t.dataset.seat, t.dataset.state])),
        [['assessment', '0', 'waiting'], ['assessment', '1', 'waiting'], ['peerReply', '0', 'waiting'], ['peerReply', '1', 'waiting'], ['synthesis', '0', 'waiting']], 'a draft shows its plan');
      assert.equal(await page.locator('#room-mode').textContent(), '', 'the only mode is not named');
      await saysPracticeOnce(page);
      assert.deepEqual(await page.locator('#actions button').allInnerTexts(), ['Start room', 'Cancel room']);
      assert.match(await page.locator('#brief-text').textContent(), /Assess the release plan\. <img/);
      assert.match(await page.locator('#budget').textContent(), /^DeadlineSet when the room startsLast change\S+( [AP]M)?Token usageNot reported by this host$/);
      assert.ok(await page.locator('#compose').isHidden(), 'no note before the start');
      assert.ok(await page.locator('#recipient-field').isHidden());
      if (width === 390) {
        const headingBox = await page.locator('#room-title').boundingBox();
        const actionBox = await page.locator('#actions').boundingBox();
        assert.ok(actionBox.y >= headingBox.y + headingBox.height, 'actions sit below a narrow room heading');
        assert.ok(headingBox.y < 150, 'an open room starts with its title on a phone, not at ' + headingBox.y);
        await fingerSized(page);
      }
      assert.ok(await page.locator('#room-list').isHidden(), 'All rooms leads back to the list');
      await shot(page, tag + '-03-draft');

      await page.getByRole('button', { name: 'Edit brief' }).click();
      await page.getByLabel('Room brief').fill('Assess the release plan and its rollback.');
      await page.getByRole('button', { name: 'Save brief' }).click();
      await page.locator('#brief-text').getByText('Assess the release plan and its rollback.').waitFor();
      await page.waitForFunction(() => document.activeElement.id === 'edit-brief');
      const edit = posts.find(p => p.url.endsWith('/edit-brief')).body.data;
      assert.deepEqual(Object.keys(edit), ['idempotencyKey', 'expectedRevision', 'text']);
      await idle(page);

      await start(page).click();
      await page.locator('#room-state').getByText('Running').waitFor();
      assert.deepEqual(posts.find(p => p.url.endsWith('/start')).body.data.text, undefined);
      assert.ok(!(await page.locator('#edit-brief').isVisible()), 'brief locked once running');
      assert.ok(await page.locator('.top').isHidden(), 'no empty bar');
      assert.match(await page.locator('#room-turn').textContent(), /^turn [12] of 5\. Stops at .*\d\d:\d\d( [AP]M)? at the latest\.$/);
      await tick(page); // Start, this poll, the steer and Resume take a turn each. The room needs five, so it still runs then.
      const assessment = page.locator('#messages article').filter({ hasText: 'Planner independent assessment' });
      await assessment.waitFor();
      assert.equal(await assessment.getAttribute('data-seat'), '0');
      assert.match(await assessment.innerText(),
        /^1\s*Planner\b[\s\S]*Planner independent assessment of the brief\./);
      const now = page.locator('#messages .turn[data-state=running]');
      assert.match(await now.textContent(), /^3 Planner Reply to Reviewer Planner fixture ?Writing \d+:\d\d so far$/);
      assert.equal(await page.locator('#now-text').textContent(), 'Planner is writing its reply to Reviewer');
      assert.equal(await page.locator('#count').textContent(), '2 of 5 written');
      await saysPracticeOnce(page);

      await page.getByRole('textbox', { name: 'Note to all agents' }).fill('Focus on rollback ' + xss);
      await page.getByRole('button', { name: 'Send note' }).click();
      const steer = page.locator('#messages article').filter({ hasText: 'Focus on rollback' });
      await steer.waitFor();
      assert.match(await steer.textContent(), /^You Note /);
      assert.equal(await steer.getAttribute('data-seat'), null);
      await idle(page);
      assert.equal(await focused(page), 'Send note', 'the keyboard stays with the button that was used');
      await shot(page, tag + '-04-running-steer');

      await page.getByRole('button', { name: 'Pause' }).click();
      await page.locator('#room-state').getByText('Paused').waitFor();
      assert.deepEqual(await page.locator('#actions button').allInnerTexts(), ['Resume', 'Cancel room']);
      assert.match(await page.locator('#room-turn').textContent(), /^before turn \d of 5\. Stops at /);
      assert.ok(await page.locator('#stopped').isHidden(), 'the operator knows who paused it');
      assert.match(await page.locator('#now-text').textContent(), /^Paused before (Planner|Reviewer) writes (its reply to (Planner|Reviewer)|the answer)$/);
      assert.ok(await page.locator('#now-elapsed').isHidden());
      await page.getByRole('button', { name: 'Resume' }).click();
      await page.locator('#room-state').getByText('Running').waitFor();
      await tick(page, 5);
      await page.locator('#room-state').getByText('Finished').waitFor();
      assert.equal(await page.locator('#room-state').getAttribute('data-state'), 'completed');
      assert.match(await page.locator('#room-turn').textContent(), /^\S+( [AP]M)?, after 5 turns\.$/);
      const words = await page.locator('#synthesis').textContent();
      assert.equal((await page.locator('main').innerText()).split(words).length - 1, 1, 'the answer is on the page once');
      assert.equal(await page.locator('#messages [data-kind=synthesis]').count(), 0);
      assert.match(await page.locator('#outcome-by').textContent(), /^Written by Planner at /);
      const reply = page.locator('#messages article[data-kind=peerReply]').first();
      assert.match(await reply.textContent(), /^3 Planner Reply to Reviewer Planner fixture /);
      assert.equal(await page.locator('#messages .turn').count(), 0, 'every turn is written');
      assert.match(await page.locator('#synthesis').textContent(), /^Synthesis: Planner, Reviewer/);
      assert.equal(await page.locator('#disagreements').textContent(), 'Reviewer Reviewer fixture Whether superseded sources are kept <b>in full</b>.');
      assert.deepEqual(await page.locator('#actions button').allInnerTexts(), ['Same brief again']);
      assert.ok(await page.locator('#compose textarea').isDisabled());
      await noInjection(page); await noOverflow(page);
      await shot(page, tag + '-05-synthesis');
      assert.ok(await page.locator('#compose').isHidden());
      await page.context().grantPermissions(['clipboard-read', 'clipboard-write']);
      await page.getByRole('button', { name: 'Copy answer' }).click();
      await page.getByRole('button', { name: 'Copied' }).waitFor();
      assert.equal(await page.evaluate(() => navigator.clipboard.readText()), words);
      const [answer, turn] = await Promise.all(['#synthesis', '#messages article'].map(s => page.locator(s).first().boundingBox()));
      assert.ok(answer.y < turn.y, 'the answer comes first');
      await home(page);
      assert.equal(await page.locator('#brief').inputValue(), '');
      assert.ok(await page.locator('#outcome').isHidden());
      const entry = page.locator('#room-list .room-link').first();
      assert.match(await entry.textContent(), /Finished 1 open point Synthesis: Planner, Reviewer agree to record decisions with evidence\. \d\d:\d\d/);
      if (width === 390) await fingerSized(page);
      await entry.click();
      await page.locator('#outcome').waitFor();
      await page.locator('#room-facts > summary').click();
      await tick(page);
      assert.ok(await page.locator('#budget').isVisible(), 'what the operator opened stays open');
      assert.ok(await page.locator('#brief-text').isVisible());
      await noOverflow(page); if (width === 390) await fingerSized(page);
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
      await page.locator('#room-state').getByText('Finished').waitFor();
      assert.equal(await page.locator('#messages article .tag').count(), 0, 'the room says it once, not on each message');
      await saysPracticeOnce(page);
      assert.equal(await page.locator('#messages article[data-kind=assessment]').count(), 3);
      await tick(page);
      assert.deepEqual(await page.locator('#messages article').evaluateAll(all => all.map(m => m.querySelector('.byline').textContent.replace(/ \d\d:\d\d.*$/, ''))),
        ['1 Planner First view Planner fixture', '2 Reviewer First view Reviewer fixture', '3 Observer First view Observer fixture', '4 Planner Reply to Observer Planner fixture',
          '5 Reviewer Reply to Planner Reviewer fixture', '6 Observer Reply to Reviewer Observer fixture'], 'the turns are in the order of the plan');
      await shot(page, 'desktop-06-three-seats');
      await close();
      const nativeAgents = fake.syntheticCatalog().map(a => ({ ...a, mode: 'native', modelId: 'native-model' }));
      const native = await open(390, { execution: 'native', agents: nativeAgents });
      assert.equal(await native.page.locator('#alpha-banner').textContent(), 'Real agents: signed in to your own subscriptions on this PC.');
      assert.match(await native.page.locator('#agent-options').innerText(), /^Planner fixture\s+native-model\s/);
      await createRoom(native.page, { title: 'Real seats', brief: 'Say which agents these are.', seats: two });
      assert.equal(await native.page.locator('#room-agents').textContent(), 'Real agents');
      assert.doesNotMatch(await native.page.locator('body').innerText(), /practice/i);
      await native.close();
      pass('three-seat room completes; a room with real agents says so');
    }

    // 2b. A host with both kinds names the kind on every agent and room in a list. A room that seats both names it on each message.
    {
      const { page, close } = await open(1280);
      await createRoom(page, { title: 'Both kinds', brief: 'Tell the two apart.', seats: two });
      await start(page).click();
      let execution = 'synthetic';
      const kinds = async route => {
        const r = await route.fetch(), b = await r.json(), url = new URL(route.request().url()).pathname;
        if (url.endsWith('/availability')) b.data.mode = 'mixed';
        if (url.endsWith('/agents')) for (const a of b.data) if (a.id === AGENTS.c || (execution === 'mixed' && a.id === AGENTS.b)) a.mode = 'native';
        if (url.endsWith('/rooms')) for (const room of b.data) room.execution = execution;
        if (/\/rooms\/[0-9a-f-]{36}$/.test(url)) b.data.execution = execution;
        await route.fulfill({ response: r, json: b });
      };
      await page.route(/\/api\/v2\/collaboration\/(availability|agents|rooms)(\/[0-9a-f-]{36})?$/, kinds);
      await tick(page, 2);
      assert.equal(await page.locator('#room-agents').textContent(), 'Practice agents');
      assert.equal(await page.locator('#messages article .tag').count(), 0);
      assert.match(await page.locator('#room-list').textContent(), /Running Practice agents /);
      execution = 'mixed';
      await tick(page, 6);
      assert.equal(await page.locator('#room-agents').textContent(), 'Practice and real agents');
      assert.match(await page.locator('#room-list').textContent(), /Practice and real agents /);
      assert.match(await page.locator('#participants').innerText(), /fixture-planner, Practice[\s\S]*fixture-reviewer, Real/);
      const tags = await page.locator('#messages article').evaluateAll(all => all.map(m => [m.querySelector('strong').textContent, m.querySelector('.tag')?.textContent]));
      assert.ok(tags.length >= 4);
      for (const [name, tag] of tags) assert.equal(tag, name.startsWith('Planner') ? 'Practice' : 'Real');
      await page.locator('#overview').click();
      assert.match(await page.locator('#agent-options').innerText(), /fixture-planner, Practice[\s\S]*fixture-reviewer, Real[\s\S]*fixture-observer, Real/);
      assert.match(await page.locator('#alpha-banner').textContent(), /^Some agents here are real and use your subscriptions\./);
      await idle(page);
      await close();
      pass('a host with both kinds of agent names the kind wherever they can be mixed up');
    }

    // 2c. The prompts the host writes to open each reply are not part of the discussion: they are folded away and counted apart.
    {
      const { page, close } = await open(1280);
      await createRoom(page, { title: 'Prompts', brief: 'Fold the prompts.', seats: two });
      await start(page).click();
      await tick(page, 7);
      await page.locator('#room-state').getByText('Finished').waitFor();
      const kinds = () => page.locator('#messages article').evaluateAll(all => all.map(m => m.dataset.kind));
      assert.deepEqual(await kinds(), ['assessment', 'assessment', 'peerReply', 'peerReply']);
      assert.equal(await page.locator('#count').textContent(), '5 of 5 written');
      const box = page.getByRole('checkbox', { name: 'Show the 2 prompts Poe sent to the agents' });
      await box.check();
      assert.deepEqual(await kinds(), ['assessment', 'assessment', 'peerRequest', 'peerReply', 'peerRequest', 'peerReply']);
      assert.match(await page.locator('#messages article[data-kind=peerRequest]').first().textContent(), /^Poe Prompt to Planner /);
      assert.equal(await page.locator('#count').textContent(), '5 of 5 written');
      await tick(page);
      assert.equal((await kinds()).length, 6, 'still shown after a refresh');
      await box.uncheck();
      assert.equal((await kinds()).length, 4);
      await close();
      pass('host prompts are folded away, counted apart and shown on request');
    }

    // 2d. The room is read before its messages: a synthesis that settles in between is not above yet, so its text stays in the
    // conversation. One prompt is named as one. A host with more than one mode names the room's.
    {
      const { page, close } = await open(1280);
      const change = (url, edit) => page.route(url, async route => { const r = await route.fetch(), b = await r.json(); edit(b.data); await route.fulfill({ response: r, json: b }); });
      await change('**/api/v2/collaboration/availability', d => { d.modes = ['roundtable', 'debate']; });
      await tick(page);
      await createRoom(page, { title: 'Between reads', brief: 'Read in two steps.', seats: two });
      assert.equal(await page.locator('#room-mode').textContent(), 'Roundtable');
      await start(page).click();
      await change(/\/api\/v2\/collaboration\/rooms\/[0-9a-f-]{36}$/, d => { if (d.synthesis) Object.assign(d, { synthesis: null, disagreements: [] }); });
      let first = null;
      await change('**/rooms/*/messages?*', d => { d.items = d.items.filter(m => m.kind !== 'peerRequest' || m.sequence === (first ??= m.sequence)); });
      await tick(page, 7);
      assert.match(await page.locator('#messages article[data-kind=synthesis]').innerText(), /agree to record decisions with evidence\.$/);
      assert.equal(await page.locator('#prompts-label').textContent(), 'Show the prompt Poe sent to an agent');
      await close();
      pass('a synthesis not shown above keeps its text; prompts and modes are named');
    }

    // 3. Disabled or newly ineligible agents cannot start a room; the server is never asked.
    {
      const { page, posts, close } = await open(1280);
      await page.evaluate(id => { const c = document.getElementById('seat-' + id); c.disabled = false; c.checked = true;
        const r = c.closest('div').querySelector('.participant-role'); r.hidden = false; r.disabled = false; r.value = 'Forced'; }, AGENTS.disabled);
      await page.getByRole('checkbox', { name: 'Planner fixture' }).check();
      await page.getByRole('textbox', { name: 'Role for Planner fixture' }).fill('Planner');
      await page.getByLabel('Room name').fill('Forced'); await page.getByLabel('Brief', { exact: true }).fill('x');
      await page.getByRole('button', { name: 'Create room' }).click();
      await page.locator('#create-error').getByText('An agent is no longer available.', { exact: false }).waitFor();
      await page.getByRole('checkbox', { name: 'Reviewer fixture' }).check();
      await page.getByRole('textbox', { name: 'Role for Reviewer fixture' }).fill('Reviewer');
      // The Reviewer loses its authorization while the form is open.
      let reason = 'authRequired';
      await page.route('**/api/v2/collaboration/agents', async route => {
        const r = await route.fetch(), b = await r.json();
        Object.assign(b.data.find(a => a.id === AGENTS.b), { authorization: 'unverified', eligibility: 'blocked', reason, selectable: false, ...(reason ? {} : { enrollment: 'disabled', quota: 'unverified' }) });
        await route.fulfill({ response: r, json: b });
      });
      await tick(page);
      assert.ok(await page.getByRole('checkbox', { name: 'Reviewer fixture' }).isDisabled());
      await page.getByRole('button', { name: 'Create room' }).click();
      await page.locator('#create-error').getByText('Choose 2 to 3 agents.').waitFor();
      assert.equal(posts.filter(p => p.url.endsWith('/rooms')).length, 0);
      // An agent that is blocked without a reason shows the signals that block it.
      reason = null;
      await tick(page);
      assert.match(await page.locator('#agent-options').innerText(),
        /\sReviewer fixture\s+fixture-reviewer\. Not available to take a seat now\. Disabled\. Not eligible now\. Authorization unverified\. Quota unverified\.\s/);
      await close();
      pass('disabled and newly unready agents cannot start a room and no create request is sent');
    }

    // 4. Usage hold: the room pauses, the seat is named, there is no Resume; busy host and policy refusal feedback.
    {
      const { page, close } = await open(390, { holdAt: 1 });
      await createRoom(page, { title: 'Quota', brief: 'Check quota handling.', seats: two });
      await start(page).click();
      await tick(page, 3);
      await page.locator('#room-hold').getByText('Reviewer (Reviewer fixture) hit its usage limit.', { exact: false }).waitFor();
      assert.equal(await page.locator('#room-hold').textContent(), 'Reviewer (Reviewer fixture) hit its usage limit. This room can only be cancelled. Its finished turns stay readable. Poe never switches to paid usage.');
      assert.equal(await page.locator('#room-state').textContent(), 'Stopped');
      assert.equal(await page.locator('#room-turn').textContent(), 'at turn 2 of 5.');
      assert.deepEqual(await page.locator('#messages .turn').evaluateAll(all => all.map(t => t.dataset.state)), ['stopped', 'skipped', 'skipped', 'skipped']);
      assert.deepEqual(await page.locator('#actions button').allInnerTexts(), ['Cancel room']);
      await tick(page); // the catalog is read before the room, so it names the held seat one refresh later
      assert.match(await page.locator('#participants').textContent(), /Planner fixture, fixture-planner[\s\S]*Reviewer fixture, fixture-reviewer, Not ready$/);
      await shot(page, 'narrow-07-usage-hold');
      await page.getByRole('button', { name: 'New room' }).click();
      assert.ok(await page.getByRole('checkbox', { name: 'Reviewer fixture' }).isDisabled(), 'held seat not offered again');
      await page.locator('#room-list .room-link').click();
      await page.getByRole('button', { name: 'Cancel room' }).click();
      await page.locator('#room-state').getByText('Cancelled').waitFor();
      assert.ok(await page.locator('#stopped').isHidden());
      assert.match(await page.locator('#room-turn').textContent(), /, after 1 of 5 turns\.$/);
      assert.doesNotMatch(await page.locator('#participants').textContent(), /Not ready/);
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
      assert.deepEqual(await page.locator('#actions button').allInnerTexts(), ['Cancel room']);
      assert.equal(await page.locator('#room-hold').textContent(), 'This room can start once “Active” has finished or been cancelled.');
      assert.equal(await page.locator('#room-turn').textContent(), 'of 5 turns, one at a time.');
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
      assert.doesNotMatch(await page.locator('#room-hold').textContent(), /resume|owner clears|sign-in renewed/);
      const id = new URL(page.url()).hash.slice(1);
      const host = await page.evaluate(async u => (await (await fetch(u)).json()).data, instance.origin + '/api/v2/collaboration/rooms/' + id);
      assert.ok(host.allowedActions.includes('resume') && host.allowedActions.includes('steer'), 'fixture reproduces the host listing resume');
      assert.deepEqual(await page.locator('#actions button').allInnerTexts(), ['Cancel room']);
      assert.ok(await page.locator('#compose').isHidden());
      if (holdReason === 'peer.usageLimited') await shot(page, 'desktop-07b-settlement-cancel-only');
      await page.getByRole('button', { name: 'Cancel room' }).click();
      await page.locator('#room-state').getByText('Cancelled').waitFor();
      await page.getByRole('button', { name: 'New room' }).click();
      assert.ok(await page.getByRole('checkbox', { name: 'Planner fixture' }).isDisabled());
      assert.ok(await page.getByRole('checkbox', { name: 'Reviewer fixture' }).isDisabled());
      assert.ok(await page.getByRole('checkbox', { name: 'Observer fixture' }).isEnabled());
      assert.match(await page.locator('#seat-help-' + AGENTS.b).innerText(), /usage limit or sign-in problem/);
      await close();
      pass('non-success settlement (' + holdReason + '): cancel only, seats withheld despite the catalog');
    }

    // 4b-2. A turn that failed or ran out of time stops the room. The page says who, why and how to try again. The agent is not held.
    // Only a client that also reported a limit while it was stopped has a hold, and the page names it.
    for (const [holdReason, failure, said, held] of [
      ['peer.turnFailed', 'provider.failure', ' failed to write its turn. Failed because: the provider gave an error, or no answer that the host can keep. That can mean a usage limit, or an answer that is too long.'],
      ['peer.turnFailed', 'grok.turn-limit', ' failed to write its turn. Failed because: Grok turn limit.'],
      ['peer.turnFailed', undefined, ' failed to write its turn.'],
      ['peer.timedOut', 'turn.timed_out', ' did not finish its turn in time.'],
      ['peer.timedOut', 'runtime.deadline', ' did not finish its turn in time.', true]]) {
      const { page, close } = await open(1280, { holdAt: 1, agentStaysAvailable: !held, holdReason, failure });
      await createRoom(page, { title: 'Failed turn', brief: 'Check a failed turn.', seats: two });
      await start(page).click();
      await tick(page, 3);
      await page.locator('#room-hold').getByText('can only be cancelled', { exact: false }).waitFor();
      assert.equal(await page.locator('#room-hold').textContent(), 'Reviewer (Reviewer fixture)' + said +
        ' This room can only be cancelled. Its finished turns stay readable.' + (held ? ' Usage hold on Reviewer (Reviewer fixture).' : ' To try again, cancel it and choose Same brief again.'));
      assert.deepEqual([await page.locator('#room-state').textContent(), await page.locator('#room-turn').textContent()], ['Stopped', 'at turn 2 of 5.']);
      assert.deepEqual(await page.locator('#actions button').allInnerTexts(), ['Cancel room']);
      assert.ok(await page.locator('#compose').isHidden() && await page.locator('#room-recovery').isHidden());
      assert.equal(await page.locator('#messages article[data-kind=assessment]').count(), 1);
      if (failure === 'provider.failure') await shot(page, 'desktop-07c-failed-turn');
      await page.getByRole('button', { name: 'Cancel room' }).click();
      await page.locator('#room-state').getByText('Cancelled').waitFor();
      await page.getByRole('button', { name: 'Same brief again' }).click();
      assert.equal(await page.getByLabel('Brief', { exact: true }).inputValue(), 'Check a failed turn.');
      assert.deepEqual([await page.getByRole('checkbox', { name: 'Planner fixture' }).isEnabled(), await page.getByRole('checkbox', { name: 'Reviewer fixture' }).isEnabled()], [true, !held]);
      await close();
      pass('failed turn (' + holdReason + ', ' + (failure ?? 'no code') + (held ? ', usage hold' : '') + '): who, why and how to try again');
    }

    // 4c. An earlier host closed a room normally when a turn failed and nothing was left to do. The page says why there is no answer.
    {
      const { page, close } = await open(1280);
      await createRoom(page, { title: 'No answer', brief: 'Fail one turn.', seats: two });
      await page.route(/\/api\/v2\/collaboration\/rooms\/[0-9a-f-]{36}$/, async route => {
        const r = await route.fetch(), b = await r.json(); b.data.turns[0].state = b.data.turns[1].state = 'done'; b.data.turns[2].state = 'stopped';
        for (const t of b.data.turns.slice(0, 3)) t.startedUtc = b.data.updatedAtUtc;
        Object.assign(b.data, { state: 'completed', reason: 'peer.quiescent', allowedActions: [], revision: b.data.revision + 1 }); await route.fulfill({ response: r, json: b });
      });
      await tick(page);
      await page.locator('#room-hold').getByText('Finished without an answer: Planner (Planner fixture) did not write turn 3.').waitFor();
      assert.match(await page.locator('#room-turn').textContent(), /, after 2 of 5 turns\.$/);
      assert.ok(await page.locator('#outcome').isHidden());
      await close();
      pass('a finished room without an answer says why');
    }

    // 4c-2. What the host can send of a room that is not simply running: points open before the answer, a plan it cannot read, a pause that
    // ended the turn, and a pause that outlasted the time limit.
    {
      const { page, close } = await open(1280);
      await createRoom(page, { title: 'Odd states', brief: 'Show each of them.', seats: [...two, ['Observer fixture', 'Observer']] });
      await start(page).click();
      let change = {};
      await page.route(/\/api\/v2\/collaboration\/rooms\/[0-9a-f-]{36}$/, async route => {
        const r = await route.fetch(), b = await r.json(); Object.assign(b.data, typeof change === 'function' ? change(b.data) : change); await route.fulfill({ response: r, json: b });
      });
      const text = id => page.locator('#' + id).textContent();
      const stop = (d, second) => ({ state: 'paused', reason: 'peer.operator', turns: d.turns.map((t, i) => ({ ...t, state: ['done', second][i] ?? 'waiting', startedUtc: i < 2 && second !== 'waiting' || !i ? d.updatedAtUtc : null })) });
      const ended = new Date(Date.now() - 3 * 864e5).toISOString();
      // While a paused room is open its time runs out: every turn that waited is now one that never comes.
      const unwritten = () => page.locator('#messages .turn-state').allTextContents();
      change = d => ({ ...stop(d, 'waiting'), allowedActions: ['steer', 'cancel'] });
      await tick(page);
      assert.equal(await text('room-state'), 'Paused');
      assert.deepEqual(new Set(await unwritten()), new Set(['Not written yet']));
      change = d => ({ ...stop(d, 'waiting'), allowedActions: ['steer', 'cancel'], deadlineUtc: ended });
      await tick(page);
      assert.deepEqual(new Set(await unwritten()), new Set(['Not written']));
      change = { disagreements: [{ agentId: AGENTS.b, text: 'Open before the answer.' }] };
      await tick(page);
      assert.deepEqual([await page.locator('#answer').isVisible(), await page.locator('#disagreements').isVisible(), await page.locator('#outcome').getAttribute('aria-labelledby')], [false, true, 'open-title']);
      change = { turns: [] };
      await tick(page);
      assert.match(await text('room-turn'), /^Stops at /);
      assert.match(await text('count'), /^\d messages?$/);
      assert.ok(await page.locator('#compose').isVisible());
      // The last turn is being written, so no agent would read a note.
      change = d => ({ turns: d.turns.map((t, i) => ({ ...t, state: i < d.turns.length - 1 ? 'done' : 'running', startedUtc: d.updatedAtUtc })) });
      await tick(page);
      assert.ok(await page.locator('#compose').isHidden());
      change = d => ({ ...stop(d, 'stopped'), allowedActions: ['cancel'] });
      await tick(page);
      assert.deepEqual([await text('room-state'), await text('stopped-title'), await text('room-turn')], ['Stopped', 'Stopped', 'at turn 2 of 7.']);
      assert.equal(await text('room-hold'), 'Turn 2, by Reviewer (Reviewer fixture), was interrupted and left no answer. This room can only be cancelled. Its finished turns stay readable.');
      change = d => ({ ...stop(d, 'waiting'), allowedActions: ['steer', 'cancel'], deadlineUtc: ended });
      await tick(page);
      assert.deepEqual([await text('room-state'), await text('room-turn')], ['Stopped', 'before turn 2 of 7.']);
      assert.match(await text('room-hold'), /^The time limit ran out at .*\d\d:\d\d.*\. This room can only be cancelled\. Its finished turns stay readable\.$/);
      assert.deepEqual(await page.locator('#actions button').allInnerTexts(), ['Cancel room']);
      assert.ok(await page.locator('#compose').isHidden() && await page.locator('#now').isHidden());
      // The time limit does not hide what really stopped the room.
      change = d => ({ ...stop(d, 'stopped'), reason: 'peer.turnUnknown', allowedActions: ['cancel'], deadlineUtc: ended });
      await tick(page);
      assert.match(await text('room-hold'), /^Stopped: a turn outcome is unknown\. This room can only be cancelled\./);
      // A host that cannot read the plan names no turn, and the room still says what stopped it.
      change = d => ({ ...stop(d, 'waiting'), turns: [], reason: 'peer.turnFailed', failure: 'reply.sensitive', allowedActions: ['cancel'] });
      await tick(page);
      assert.match(await text('room-hold'), /^Stopped: a turn failed\. Failed because: its answer held what looks like a credential, so the host did not keep it\. This room can only be cancelled\./);
      change = d => ({ ...stop(d, 'waiting'), state: 'cancelled', allowedActions: [], synthesis: null, disagreements: [{ agentId: AGENTS.b, text: 'Still open.' }], revision: d.revision + 1 });
      await tick(page);
      assert.equal(await text('synthesis'), 'This room ended without an answer.');
      assert.ok(await page.locator('#copy-answer').isHidden());
      await close();
      pass('open points before an answer, an unreadable plan, a pause that ended a turn and one that outlasted the time limit');
    }

    // 4c-3. A long text is cut, and its button opens it. What was opened stays open, and the keyboard stays on it, when the next turn arrives.
    {
      const long = Array.from({ length: 60 }, (_, i) => 'Line ' + (i + 1) + ' of a long turn.').join('\n');
      const { page, close } = await open(1280, { script: kind => kind === 'synthesis' ? undefined : long });
      await createRoom(page, { title: 'Long texts', brief: Array.from({ length: 30 }, (_, i) => 'Line ' + (i + 1) + ' of a long brief.').join('\n'), seats: two });
      const brief = page.locator('#brief-text'), more = page.locator('#more-brief'), height = l => l.evaluate(n => n.clientHeight);
      const cut = await height(brief);
      assert.equal(await more.textContent(), 'Show in full');
      await more.click();
      assert.ok(await height(brief) > cut);
      await tick(page);
      assert.deepEqual([await more.textContent(), await more.getAttribute('aria-expanded'), await height(brief) > cut], ['Show less', 'true', true]);
      await more.click();
      assert.equal(await height(brief), cut);
      await start(page).click();
      await tick(page);
      const first = page.locator('#messages article[data-kind=assessment]').first(), body = first.locator('.body'), button = first.locator('.more');
      const closed = await height(body);
      await button.click();
      assert.ok(await height(body) > closed);
      const count = await page.locator('#messages article').count();
      await tick(page);
      assert.ok(await page.locator('#messages article').count() > count);
      assert.deepEqual([await button.textContent(), await button.evaluate(n => n === document.activeElement), await height(body) > closed], ['Show less', true, true]);
      await page.keyboard.press('Enter');
      assert.equal(await height(body), closed);
      const all = page.locator('#open-all'), open60 = () => page.locator('#messages article[data-open]').count();
      await all.click();
      assert.deepEqual([await all.textContent(), await open60()], ['Close all', await page.locator('#messages article').count()]);
      const before = await open60();
      await tick(page);
      assert.equal(await open60(), before, 'a new turn starts closed and closes no other');
      assert.equal(await all.textContent(), 'Open all');
      await all.click(); await all.click();
      assert.equal(await open60(), 0);
      await noOverflow(page);
      await close();
      pass('long texts open and close, and stay as they were left when a turn arrives');
    }

    // 4c-4. The note box stays under a note that is being written when the last turn starts, and says that nobody will read it. A refused
    // note says so beside the box. When a poll takes the button that has the keyboard, the keyboard goes to the room's title.
    {
      const { page, posts, close } = await open(390);
      await createRoom(page, { title: 'Late note', brief: 'Write late.', seats: two });
      await start(page).click();
      await tick(page, 2);
      const note = page.getByRole('textbox', { name: 'Note to all agents' }), send = page.getByRole('button', { name: 'Send note' });
      await page.route('**/rooms/*/steer', route => route.fulfill({ status: 413, json: { schemaVersion: 1, data: { code: 'tooLarge', message: 'x' } } }), { times: 1 });
      await note.fill('One note too many');
      await send.click();
      await page.locator('#compose-error').getByText('This room has taken 32 notes and changes to its brief, and can take no more.').waitFor();
      assert.ok(await page.locator('#notice').isHidden(), 'said once');
      assert.equal(await note.inputValue(), 'One note too many');
      await idle(page);
      // Refused because the last turn has begun: the box says so in place of "The room changed".
      for (let i = 0; i < 4 && !(await page.locator('#count').textContent()).startsWith('3 of 5'); i++) await tick(page);
      await page.route('**/rooms/*/steer', route => route.fulfill({ status: 409, json: { schemaVersion: 1, data: { code: 'staleVersion', message: 'x' } } }), { times: 1 });
      await send.click();
      await page.locator('#compose-state').getByText('The last turn is being written, so no agent will read a note.').waitFor();
      assert.equal(await page.locator('#compose-error').textContent(), '');
      await note.focus();
      for (let i = 0; i < 4 && (await page.locator('#now-text').textContent()) !== 'Planner is writing the answer'; i++) await tick(page);
      assert.equal(await page.locator('#now-text').textContent(), 'Planner is writing the answer');
      await page.keyboard.type(', typed on');
      assert.equal(await note.inputValue(), 'One note too many, typed on');
      assert.ok(await send.isDisabled());
      assert.equal(await page.locator('#compose-state').textContent(), 'The last turn is being written, so no agent will read a note.');
      await page.getByRole('button', { name: 'Pause' }).focus();
      await tick(page);
      await page.locator('#room-state').getByText('Finished').waitFor();
      assert.equal(await focused(page), 'room-title');
      assert.equal(posts.filter(p => p.url.endsWith('/steer')).length, 2);
      await close();
    }
    // The room is cancelled in another window while a note is written: the box goes, and the page still says that the note was not sent.
    {
      const { page, close } = await open(1280);
      await createRoom(page, { title: 'Cancelled elsewhere', brief: 'Two windows.', seats: two });
      await start(page).click();
      await tick(page);
      await page.getByRole('button', { name: 'Pause' }).click();
      await page.getByRole('button', { name: 'Resume' }).waitFor();
      await idle(page);
      await page.getByRole('textbox', { name: 'Note to all agents' }).fill('Important fact');
      assert.equal(await page.evaluate(async () => {
        const url = '/api/v2/collaboration/rooms/' + location.hash.slice(1), room = (await (await fetch(url)).json()).data;
        return (await fetch(url + '/cancel', { method: 'POST', headers: { 'Content-Type': 'application/json', 'X-Poe-Operator': '1' },
          body: JSON.stringify({ schemaVersion: 1, data: { idempotencyKey: crypto.randomUUID(), expectedRevision: room.revision } }) })).status;
      }), 200);
      await page.getByRole('button', { name: 'Send note' }).click();
      await page.locator('#room-state').getByText('Cancelled').waitFor();
      assert.ok(await page.locator('#compose').isHidden());
      assert.equal(await page.locator('#notice').textContent(), 'The room changed. Your note was not sent.');
      assert.ok(await page.locator('#notice').isVisible());
      await tick(page);
      assert.ok(await page.locator('#notice').isVisible(), 'a poll leaves it');
      await close();
      pass('a note that comes too late is kept, and a refused note says so beside the box or, when the box closes, at the top');
    }

    // 4c-5. A poll between pressing and releasing a button does not swallow the click, and Start does not drop an unsaved brief.
    {
      const { page, posts, close } = await open(1280);
      await createRoom(page, { title: 'Pressed', brief: 'Old brief.', seats: two });
      await page.getByRole('button', { name: 'Edit brief' }).click();
      await page.getByLabel('Room brief').fill('New brief.');
      await start(page).click();
      await page.locator('#notice').getByText('Save or discard the changes to the brief before you start the room.').waitFor();
      assert.equal(await focused(page), 'brief-edit');
      assert.equal(posts.length, 1, 'nothing was started');
      await page.getByRole('button', { name: 'Discard changes' }).click();
      assert.ok(await page.locator('#notice').isHidden());
      const press = async target => { await target.hover(); await page.mouse.down(); await tick(page); await page.mouse.up(); };
      await home(page);
      await tick(page);
      await press(page.locator('#room-list .room-link').first());
      await page.getByRole('heading', { name: 'Pressed', level: 1 }).waitFor();
      await page.locator('#actions button').first().waitFor();
      await idle(page);
      await press(page.getByRole('button', { name: 'Cancel room' }));
      await page.locator('#room-state').getByText('Cancelled').waitFor();
      await idle(page);
      await close();
      pass('a poll swallows no click, and Start asks about an unsaved brief');
    }

    // 4c-6. An answer to a command that arrives after the page withheld brings nothing back. A full host is not a text that is too long.
    {
      const { page, close } = await open(1280);
      const fill = async title => { await page.locator('#title').fill(title); await page.locator('#brief').fill('Late or refused.');
        for (const [name, role] of two) await page.getByRole('textbox', { name: 'Role for ' + name }).fill(role); };
      await fill('Refused room');
      await page.route('**/api/v2/collaboration/rooms', route => route.request().method() === 'POST'
        ? route.fulfill({ status: 413, json: { schemaVersion: 1, data: { code: 'tooLarge', message: 'x' } } }) : route.fallback(), { times: 1 });
      await page.getByRole('button', { name: 'Create room' }).click();
      await page.locator('#create-error').getByText('This host keeps 32 rooms at most and is full.', { exact: false }).waitFor();
      await idle(page);
      await fill('Late room');
      let release; const gate = new Promise(r => { release = r; });
      await page.route('**/api/v2/collaboration/rooms', async route => { if (route.request().method() !== 'POST') return route.fallback();
        const response = await route.fetch(); await gate; await route.fulfill({ response }); });
      await page.getByRole('button', { name: 'Create room' }).click();
      await page.route('**/api/v2/collaboration/availability', route => route.fulfill({ status: 401, json: { schemaVersion: 1, data: { code: 'unauthorized', message: 'x' } } }));
      await poll(page);
      await page.locator('#notice').getByText('Operator authorization was lost', { exact: false }).waitFor();
      release();
      await idle(page);
      assert.ok(await page.locator('#notice').getByText('Operator authorization was lost', { exact: false }).isVisible());
      assert.ok(!(await page.locator('body').textContent()).includes('Late room'));
      await page.unroute('**/api/v2/collaboration/availability');
      await tick(page);
      assert.ok(await page.locator('#room-list').getByText('Late room').isVisible(), 'the next poll shows what the host recorded');
      await close();
      pass('a late answer brings nothing back after a withholding; a full host says so');
    }

    // 4d. A turn that the host refused shows the host's own reason code, as a neutral label.
    {
      const { page, close } = await open(1280, { holdAt: 1, agentStaysAvailable: true, holdReason: 'peer.dispatchDenied', refusal: 'policy.budget_exhausted' });
      await createRoom(page, { title: 'Refused', brief: 'Check a refused turn.', seats: two });
      await start(page).click();
      await tick(page, 3);
      await page.locator('#room-hold').getByText('can only be cancelled', { exact: false }).waitFor();
      assert.match(await page.locator('#room-hold').textContent(), /^Stopped: the host refused to dispatch a turn\. Refused because: Policy budget exhausted\. This room can only be cancelled\./);
      await close();
      pass('refused turn: the reason is shown');
    }

    // 5. Authorization loss, malformed data, 503 and transport loss withhold every protected item; recovery reloads.
    for (const failure of ['401', 'malformedRoom', 'malformedMessage', 'wrongExecution', 'roomExecution', '503', 'abort', 'staleReceipt', 'featureRemoved']) {
      const { page, close } = await open(1280);
      // Everything the room's part of the page holds, also what is hidden.
      const held = () => page.locator('#room-content').evaluate(n => [n.textContent, ...[...n.querySelectorAll('input, select, textarea')].map(f => f.type === 'checkbox' ? '' : f.value),
        ...[n, ...n.querySelectorAll('*')].map(e => JSON.stringify(e.dataset)).filter(d => d !== '{}')]);
      const empty = await held();
      await createRoom(page, { title: 'Protected title', brief: 'Protected brief text', seats: two });
      await start(page).click();
      await tick(page, 3);
      await page.locator('#prompts-field').waitFor();
      assert.notDeepEqual(await held(), empty);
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
      await page.locator('#notice').getByText(failure === 'featureRemoved' ? 'Rooms were switched off on this host.' : /hidden until/).waitFor();
      const body = await page.locator('main').innerText() + await page.locator('#room-list').textContent();
      for (const secret of ['Protected title', 'Protected brief text', 'Planner independent assessment', 'Planner fixture'])
        assert.ok(!body.includes(secret), failure + ' leaked ' + secret);
      assert.equal(await page.locator('#messages article').count(), 0);
      assert.equal(await page.locator('#room-agents').textContent(), '');
      assert.deepEqual(await held(), empty, failure + ': the page keeps nothing of the room, also not in what is hidden');
      if (failure === '401') await shot(page, 'desktop-08-withheld-unauthorized');
      if (failure !== 'staleReceipt') {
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
      await page.locator('#messages article').first().waitFor();
      await idle(page);
      await page.getByRole('textbox', { name: 'Note to all agents' }).fill('Once only');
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
      assert.match(await s.page.locator('#room-list').textContent(), /Survives restart Paused /);
      // By keyboard: the list goes once a room is open, so the focus goes on from the room's title.
      await s.page.locator('#room-list .room-link').focus();
      await s.page.keyboard.press('Enter');
      await s.page.locator('#messages').getByText('A independent assessment', { exact: false }).waitFor();
      assert.equal(await s.page.locator('#room-list').isVisible(), false);
      assert.equal(await s.page.evaluate(() => document.activeElement.id), 'room-title');
      await tick(s.page);
      await s.page.locator('#room-facts > summary').focus();
      await tick(s.page);
      assert.equal(await s.page.evaluate(() => document.activeElement.parentElement.id), 'room-facts', 'a refresh takes the focus nowhere');
      await s.page.locator('#room-facts > summary').click();
      assert.equal(await s.page.locator('#brief-text').textContent(), 'Keep this.');
      assert.match(await s.page.locator('#room-hold').textContent(), /^Paused: the host stopped; check the transcript before resuming\./);
      assert.deepEqual(await s.page.locator('#actions button').allInnerTexts(), ['Resume', 'Cancel room']);
      await shot(s.page, 'narrow-09-history-after-restart');
      await s.close();
      // The host ends a room at its deadline, also while it stops. The page says so: it is no normal finish.
      const [ended] = store.rooms.values();
      for (const [reason, text] of [['peer.deadline', 'Finished: the room deadline was reached.'], ['peer.quiescent', '']]) {
        ended.state = 'completed'; ended.reason = reason; ended.revision++;
        s = await open(390, { store });
        await s.page.locator('#room-list').getByText('Survives restart').click();
        await s.page.locator('#room-state').getByText('Finished').waitFor();
        assert.equal(await s.page.locator('#room-hold').textContent(), text);
        assert.equal(await s.page.locator('#room-hold').isVisible(), text !== '');
        assert.ok(await s.page.locator('#messages').isVisible(), 'without an answer the conversation is open');
        await s.close();
      }
      pass('history list and reopen after host restart');
    }
    // A host that changed from practice agents to real ones, or back, still lists the rooms of the other kind. They say so.
    for (const [before, after, kept] of [['synthetic', 'native', 'Practice'], ['native', 'synthetic', 'Real']]) {
      const store = fake.newStore();
      const seated = (mode, digit) => fake.syntheticCatalog().map(a => ({ ...a, id: a.id.replace(/^52/, digit), mode }));
      let s = await open(1280, { store, execution: before, agents: seated(before, '52') });
      await createRoom(s.page, { title: 'Kept room', brief: 'From before the change.', seats: two });
      assert.doesNotMatch(await s.page.locator('#room-list').textContent(), /agents/, 'one kind needs no name');
      await s.close();
      s = await open(1280, { store, execution: after, agents: seated(after, '54') });
      const list = s.page.locator('#room-list');
      assert.match(await list.textContent(), new RegExp('Draft ' + kept + ' agents '));
      await createRoom(s.page, { title: 'Later room', brief: 'From after the change.', seats: two });
      await home(s.page);
      assert.match(await list.getByRole('button', { name: 'Later room' }).textContent(), new RegExp('Draft ' + (kept === 'Real' ? 'Practice' : 'Real') + ' agents '));
      assert.match(await list.getByRole('button', { name: 'Kept room' }).textContent(), new RegExp('Draft ' + kept + ' agents '));
      await list.getByRole('button', { name: 'Kept room' }).click();
      await s.page.locator('#room-agents').getByText(kept + ' agents', { exact: true }).waitFor();
      await idle(s.page);
      await s.close();
    }
    pass('a room kept from before the host changed its kind of agents names its own kind in the list');

    // 7b. A surface that is off has a tab only while its link is open. Leaving it takes the whole bar away, and the focus
    // goes on from the title of what is shown.
    for (const leave of ['ArrowLeft', 'click']) {
      const { page, close } = await open(390);
      await page.evaluate(() => { location.hash = '#surface=live'; });
      const live = page.locator('#tab-live');
      await live.focus();
      if (leave === 'click') await page.locator('#tab-collaborate').click(); else await page.keyboard.press(leave);
      await page.locator('#panel-collaborate').waitFor();
      assert.equal(await page.locator('#workspace-tabs').isVisible(), false);
      assert.equal(await page.evaluate(() => document.activeElement.id), 'room-title');
      await close();
    }
    pass('leaving a surface that is off keeps the keyboard focus on the page');

    // 7c. The skip link goes to the content and changes no address, and a poll leaves the address of another surface alone.
    {
      const { page, close } = await open(1280, {}, { engineering: true });
      const skip = async () => { await page.locator('.skip').focus(); await page.keyboard.press('Enter'); };
      await createRoom(page, { title: 'Skip to me', brief: 'Follow the link.', seats: two });
      const address = page.url();
      await skip();
      assert.deepEqual([page.url(), await focused(page)], [address, 'room-title']);
      await home(page);
      await page.getByRole('tab', { name: 'Engineering' }).click();
      await tick(page);
      assert.equal(new URL(page.url()).hash, '#surface=engineering');
      await skip();
      assert.ok(await page.locator('#panel-engineering').evaluate(n => n.checkVisibility() && n.contains(document.activeElement)));
      // A surface may keep a hidden heading before the one on show, as Memory does once it is on.
      await page.locator('#panel-engineering').evaluate(n => { const h = document.createElement('h2'); h.textContent = 'Hidden'; h.hidden = true; n.prepend(h); });
      await skip();
      assert.ok(await page.evaluate(() => /^H[1-3]$/.test(document.activeElement.tagName) && document.activeElement.checkVisibility()));
      await close();
      pass('the skip link and polls leave the address alone');
    }

    // 8. Keyboard: create a room and operate controls without a pointer.
    {
      const { page, close } = await open(1280, {}, { engineering: true });
      await page.locator('#brief').focus();
      await page.keyboard.type('Brief by keyboard.');
      await page.keyboard.press('Tab'); await page.keyboard.press('Space');
      await page.keyboard.press('Tab'); await page.keyboard.type('Planner');
      await page.keyboard.press('Tab'); await page.keyboard.press('Space');
      await page.keyboard.press('Tab'); await page.keyboard.type('Reviewer');
      await page.keyboard.press('Tab'); await page.keyboard.press('Tab'); // Observer and its role, both left as they are
      await page.keyboard.press('Tab'); // blocked seats are skipped
      assert.equal(await page.evaluate(() => document.activeElement.id), 'title');
      await page.keyboard.type('Keyboard room');
      await page.keyboard.press('Tab');
      assert.equal(await page.evaluate(() => document.activeElement.id), 'deadline');
      await page.keyboard.press('Enter');
      await page.getByRole('heading', { name: 'Keyboard room', level: 1 }).waitFor();
      const roomHash = new URL(page.url()).hash;
      await page.getByRole('button', { name: 'Edit brief' }).click();
      await page.getByLabel('Room brief').fill('Unsent edit');
      await page.getByRole('tab', { name: 'Engineering' }).click();
      assert.ok(await page.locator('#panel-collaborate').isHidden());
      assert.ok(await page.locator('#rooms').isHidden());
      await page.getByRole('tab', { name: 'Collaborate' }).click();
      assert.equal(new URL(page.url()).hash, roomHash);
      assert.equal(await page.getByLabel('Room brief').inputValue(), 'Unsent edit');
      await page.getByRole('button', { name: 'Discard changes' }).click();
      await start(page).focus();
      await start(page).evaluate(el => { window.focusedBeforePoll = el; });
      await tick(page);
      assert.ok(await start(page).evaluate(el => el === document.activeElement && el === window.focusedBeforePoll), 'a poll that changes nothing leaves the button in place');
      await page.keyboard.press('Enter');
      await page.locator('#room-state').getByText('Running').waitFor();
      await page.locator('#overview').focus(); await page.keyboard.press('Enter');
      assert.equal(await page.evaluate(() => document.activeElement.id), 'room-title');
      const roomLink = page.locator('#room-list .room-link');
      await roomLink.focus();
      await roomLink.evaluate(el => { window.focusedBeforePoll = el; });
      // The list is built again only when something in it changed, so the host's answer is changed here.
      const listed = url => /\/rooms$/.test(url.pathname);
      await page.route(listed, async route => {
        if (route.request().method() !== 'GET') return route.continue();
        const r = await route.fetch(), b = await r.json();
        for (const room of b.data) room.title = 'Renamed on the host';
        await route.fulfill({ response: r, json: b });
      });
      await tick(page);
      await roomLink.getByText('Renamed on the host').waitFor();
      assert.ok(await page.evaluate(() => !window.focusedBeforePoll.isConnected));
      assert.ok(await roomLink.evaluate(el => el === document.activeElement), 'the keyboard goes on from the new link');
      await page.unroute(listed);
      await page.keyboard.press('Enter');
      assert.equal(await page.evaluate(() => document.activeElement.id), 'room-title');
      await page.getByRole('button', { name: 'New room' }).focus(); await page.keyboard.press('Enter');
      assert.equal(await page.evaluate(() => document.activeElement.id), 'brief');
      await close();
      pass('keyboard create and control, focus across polls, and return to the current room from Engineering');
    }

    // 9. Feature off: after a failed discovery poll, v1 can still take over and restore its controls.
    {
      const instance = await demo();
      const page = await browser.newPage({ viewport: { width: 1280, height: 850 } });
      const errors = []; page.on('pageerror', e => errors.push(e.message));
      // Stop the clock before the page loads: the next poll clears the notice this test reads.
      const now = Date.now();
      await page.clock.install({ time: now });
      await page.clock.pauseAt(now + 1);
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
    }

    if (part('designs') && !design) {
    // 9b. The three designs show the same page: the choice applies at once and after a reload, takes nothing typed away, hides nothing of a
    // room, and is all that the browser keeps.
    for (const width of [320, 390, 1280]) {
      const { page, close } = await open(width);
      const names = ['side-by-side', 'native', 'ledger'], picker = page.getByLabel('Design', { exact: true });
      const kept = () => page.evaluate(() => [{ ...localStorage }, { ...sessionStorage }, document.cookie]);
      const shows = async (name, what) => {
        assert.deepEqual(await page.evaluate(() => [document.documentElement.dataset.design, document.getElementById('design').value,
          [...document.querySelectorAll('link[data-design]')].filter(l => matchMedia(l.media).matches).map(l => l.dataset.design).join()]), [name, name, name], what);
        await noOverflow(page); if (width < 1280) await fingerSized(page);
      };
      const visible = async (what, ...selectors) => { for (const s of selectors) for (const [i, n] of (await page.locator(s).all()).entries()) assert.ok(await n.isVisible(), what + ': ' + s + ' ' + i); };
      await shows('side-by-side', 'the first visit');
      assert.deepEqual(await kept(), [{}, {}, '']);
      await page.locator('#brief').fill('Typed before the change.');
      for (const name of names) {
        await picker.selectOption(name);
        await shows(name, 'chosen');
        assert.equal(await page.locator('#brief').inputValue(), 'Typed before the change.');
        await visible(name + ' start', '#brief-field label', '#seats-field legend', '.agent-option label', '#title-field label', '#deadline-field label', '#create .primary', '.no-history', '#alpha-banner', '#overview');
      }
      await createRoom(page, { title: 'A room name that is long enough to need more than one line on a phone', brief: 'One page, three designs.', seats: [...two, ['Observer fixture', 'Observer']] });
      const stage = async (what, ...selectors) => { for (const name of names) { await picker.selectOption(name); await shows(name, what); await visible(name + ' ' + what, '#room-title', '#room-state', '#room-turn', '#actions button', ...selectors);
        // A design says who sits where once: above the turns or on each of them.
        for (const agent of ['Planner', 'Reviewer', 'Observer']) assert.ok(await page.locator('#participants li, #messages .byline').filter({ hasText: agent + ' fixture' }).evaluateAll(all => all.some(n => n.checkVisibility())), name + ' ' + what + ' names ' + agent);
      } };
      await stage('draft', '#messages .turn', '#brief-text');
      await start(page).click();
      await tick(page, 2);
      await page.getByRole('textbox', { name: 'Note to all agents' }).fill('Unsent note');
      await stage('running', '#messages .turn', '#messages article', '#messages article .body', '#messages .turn[data-state=running] .elapsed', '#compose button', '#now-text', '#count', '#compose-state', '#messages .number');
      assert.equal(await page.getByRole('textbox', { name: 'Note to all agents' }).inputValue(), 'Unsent note');
      await page.getByRole('button', { name: 'Pause' }).click();
      await page.locator('#room-state').getByText('Paused').waitFor();
      await stage('paused', '#now-text', '#count');
      await page.getByRole('button', { name: 'Resume' }).click();
      await page.locator('#room-state').getByText('Running').waitFor();
      await idle(page);
      await tick(page, 6);
      await page.locator('#room-state').getByText('Finished').waitFor();
      await stage('finished', '#messages article', '#messages article .body', '#synthesis', '#outcome-by', '#disagreements li', '#copy-answer');
      // Native shows one agent's turns with the prompts and replies sent to it, and its conversation scrolls by itself: the keys reach it.
      await picker.selectOption('native');
      const shown = () => page.locator('#messages article').evaluateAll(all => all.filter(m => m.checkVisibility()).map(m => m.dataset.kind + ' ' + m.dataset.seat));
      const everyone = await shown();
      await page.locator('#seat-filter').getByRole('button', { name: 'Reviewer' }).click();
      const own = await shown();
      assert.deepEqual(own.filter(m => m.endsWith(' 1')), everyone.filter(m => m.endsWith(' 1')));
      assert.ok(own.length < everyone.length && !own.includes('assessment 0'), own.join());
      await tick(page);
      assert.deepEqual(await shown(), own, 'a refresh keeps the choice');
      await page.locator('#seat-filter').getByRole('button', { name: 'Everyone' }).click();
      assert.deepEqual(await shown(), everyone);
      if (width === 1280) {
        await page.locator('#room-title').focus();
        const pane = () => page.locator('#conversation').evaluate(n => [n.scrollTop > 0, document.scrollingElement.scrollTop, n.scrollHeight > n.clientHeight]);
        const tall = height => page.evaluate(h => { document.getElementById('messages').style.minHeight = h; }, height);
        await tall('200rem'); // these turns are short
        assert.deepEqual(await pane(), [false, 0, true]);
        await page.keyboard.press('PageDown');
        await page.waitForFunction(() => document.getElementById('conversation').scrollTop > 0, null, { polling: 50 });
        assert.deepEqual(await pane(), [true, 0, true]);
        await tall('');
      }
      await page.locator('#show-prompts').check();
      await stage('prompts', '#messages article[data-kind=peerRequest] .body');
      assert.deepEqual(await kept(), [{ 'poe.design': 'ledger' }, {}, '']);
      await page.reload();
      await page.locator('#messages article').first().waitFor();
      await shows('ledger', 'a reload');
      await page.evaluate(() => localStorage.setItem('poe.design', '"><b>'));
      await page.reload();
      await page.locator('#messages article').first().waitFor();
      await shows('side-by-side', 'an unknown name');
      // An address without a break in it widens nothing, and what is written from right to left starts on the right.
      const address = 'https://example.invalid/' + 'path-'.repeat(60);
      await page.getByRole('button', { name: 'Same brief again' }).click();
      await page.locator('#brief').fill(address);
      for (const name of names) { await picker.selectOption(name); await shows(name, 'a long address'); }
      await createRoom(page, { title: 'قارن بين الخيارين', brief: 'قارن بين الخيارين.\n1. الأول\n2. الثاني\n' + address, seats: [] });
      for (const name of names) {
        await picker.selectOption(name); await shows(name, 'right to left');
        assert.deepEqual(await page.evaluate(() => ['#room-title', '#brief-text'].map(s => getComputedStyle(document.querySelector(s)).direction)), ['rtl', 'rtl']);
      }
      // A role in one long word breaks wherever it stands, and the form for a long brief covers no other control.
      await page.getByRole('button', { name: 'New room', exact: true }).click();
      const word = 'Datenbankmigrationsverantwortungsbereichsleiter'.repeat(2);
      await createRoom(page, { title: 'Long words', brief: Array.from({ length: 30 }, (_, i) => 'Line ' + (i + 1) + '.').join('\n'), seats: [['Planner fixture', word], ['Reviewer fixture', word + '2']] });
      await page.getByRole('button', { name: 'Edit brief' }).click();
      for (const name of names) {
        await picker.selectOption(name); await shows(name, 'the brief form');
        assert.ok(await page.getByLabel('Room brief').isVisible() && await page.locator('#more-brief').isHidden());
      }
      await page.getByRole('button', { name: 'Discard changes' }).click();
      await start(page).click();
      await tick(page, 7);
      await page.locator('#room-state').getByText('Finished').waitFor();
      for (const name of names) { await picker.selectOption(name); await shows(name, 'long roles'); }
      await idle(page);
      await close();
      pass('the three designs show the same page and keep only their name at ' + width + 'px');
    }
    }

    if (part('holds')) {
    // 10. Account hold recovery (#177 against the #199 routes): an account-specific release with the operator's
    // attestation, release history, refusals, retry after a failure or lost response, restart, blocked holds, a host
    // without the routes and a synthetic host.
    const holdOptions = extra => ({ execution: 'native', agents: fake.nativeCatalog(), holdAt: 1, heldBefore: 10 * 60000,
      accounts: [fake.seatAccount('codex', fake.SIDS.one, [AGENTS.b]), fake.seatAccount('claude', fake.SIDS.one, [AGENTS.c])], ...extra });
    const CODEX = 'codex-' + fake.SIDS.one;
    const account = page => page.locator('article[data-account="' + CODEX + '"]');
    const releases = posts => posts.filter(p => p.url.endsWith('/api/v2/collaboration/account-holds/release'));
    // The datetime-local value for an instant, in the page's own time zone.
    const localInput = (page, ms) => page.evaluate(ms => {
      const d = new Date(ms), p = n => String(n).padStart(2, '0');
      return d.getFullYear() + '-' + p(d.getMonth() + 1) + '-' + p(d.getDate()) + 'T' + p(d.getHours()) + ':' + p(d.getMinutes());
    }, ms);
    async function stopOnHold(page, title) {
      await createRoom(page, { title, brief: 'Check hold recovery.', seats: two });
      await start(page).click();
      await tick(page, 3);
      await page.locator('#room-hold').getByText('can only be cancelled', { exact: false }).waitFor();
      return new URL(page.url()).hash.slice(1);
    }
    async function review(page) {
      await page.getByRole('button', { name: 'Review account holds' }).click();
      assert.equal(await page.evaluate(() => document.activeElement.textContent), 'Codex seat account');
      await idle(page);
      return account(page).locator('.hold-list li');
    }
    const resetField = hold => hold.getByLabel('When you saw the limit reset', { exact: false });
    const usageConfirm = hold => hold.getByLabel('I checked the provider', { exact: false });
    const releaseUsage = hold => hold.getByRole('button', { name: 'Release usage hold' });
    async function attest(page, hold, service, minutes = 5) {
      const held = Date.parse(service.store.holds.at(-1).heldUtc);
      await resetField(hold).fill(await localInput(page, held + minutes * 60000));
      await usageConfirm(hold).check();
      return new Date(Math.floor((held + minutes * 60000) / 60000) * 60000).toISOString();
    }

    for (const width of [390, 1280]) {
      const tag = width === 390 ? 'narrow' : 'desktop';
      // An operator east of UTC by a non-whole hour: the reset is entered in local time and sent as UTC.
      const { page, service, posts, close } = await open(width, holdOptions(), { timezoneId: 'Asia/Kolkata' });
      await page.locator('#alpha-holds').waitFor();
      assert.equal(await page.locator('#holds-count').innerText(), 'None now');
      assert.equal(await page.locator('#hold-accounts article').count(), 2);
      await page.locator('#alpha-holds > summary').click(); // folded away while no account is held
      assert.match(await account(page).innerText(), /^Codex seat account\s+Account ID\s+Seat: Ready, seat record clear\. Agents: Reviewer fixture\.\s+Current holds\s+No current hold\.\s+Release history\s+No release recorded\.$/i);
      // The account's Windows ID is there when it is asked for, and nowhere else.
      const windowsId = page.getByText(CODEX);
      assert.ok(await windowsId.isHidden());
      await account(page).getByText('Account ID', { exact: true }).click();
      await tick(page);
      assert.ok(await windowsId.isVisible(), 'still open after a refresh');
      await account(page).getByText('Account ID', { exact: true }).click();
      const roomId = await stopOnHold(page, xss + ' quota');
      assert.ok(await page.locator('#room-recovery').isVisible());
      const hold = await review(page);
      assert.match(await hold.innerText(), /^Usage limit\s+In "<img src=x onerror="document\.body\.dataset\.injected=1"> quota", event \d+, seat Reviewer fixture, held /);
      await noInjection(page);
      assert.equal(await page.locator('#holds-count').innerText(), '1 current hold');
      assert.equal(await hold.locator('form').getAttribute('aria-label'), 'Release the usage hold on the Codex seat account (Reviewer fixture)');
      // Nothing is sent until the attestation is complete and plausible.
      const error = hold.locator('.release-error');
      await releaseUsage(hold).click();
      await error.getByText('Enter the time you saw the limit reset', { exact: false }).waitFor();
      const held = Date.parse(service.store.holds[0].heldUtc);
      await resetField(hold).fill(await localInput(page, held - 60000));
      await usageConfirm(hold).check();
      await releaseUsage(hold).click();
      await error.getByText('later than the time the hold began', { exact: false }).waitFor();
      await resetField(hold).fill(await localInput(page, Date.now() + 3600000));
      await releaseUsage(hold).click();
      await error.getByText('cannot be in the future', { exact: false }).waitFor();
      await resetField(hold).fill(await localInput(page, held + 5 * 60000));
      await usageConfirm(hold).uncheck();
      await releaseUsage(hold).click();
      await error.getByText('Confirm that you checked', { exact: false }).waitFor();
      assert.deepEqual(releases(posts), []);
      const expected = await attest(page, hold, service);
      if (width === 390) { await noOverflow(page); await fingerSized(page); }
      await shot(page, tag + '-10-hold-release-form');
      // One release at a time: two submits in the same task send one request.
      await hold.locator('form').evaluate(f => { f.requestSubmit(); f.requestSubmit(); });
      await page.locator('#notice').getByText('Released the usage hold on the Codex seat account (Reviewer fixture). The room that stopped on it stays cancel-only', { exact: false }).waitFor();
      assert.ok(!(await page.locator('body').innerText()).includes('S-1-5-'));
      assert.equal(releases(posts).length, 1, 'two submits send one release');
      const [sent] = releases(posts);
      assert.deepEqual(Object.keys(sent.body.data), ['idempotencyKey', 'accountKey', 'roomId', 'sequence', 'reason', 'limitResetObservedUtc']);
      assert.deepEqual({ ...sent.body.data, idempotencyKey: null }, { idempotencyKey: null, accountKey: CODEX, roomId, sequence: service.store.holds[0].sequence,
        reason: 'usageLimited', limitResetObservedUtc: expected });
      assert.notEqual(expected.slice(11, 16), (await localInput(page, Date.parse(expected))).slice(11, 16), 'the zone differs from UTC');
      // The hold is gone, the account's history records it, and focus lands on the account.
      assert.equal(await page.locator('#holds-count').innerText(), 'None now');
      assert.equal(await page.evaluate(() => document.activeElement.textContent), 'Codex seat account');
      assert.match(await account(page).locator('.release-list li').innerText(),
        /^Usage limit released .+\s+In "<img src=x onerror="document\.body\.dataset\.injected=1"> quota", event \d+, seat Reviewer fixture, held .+\s+You saw the limit reset at .+\. The host cleared the seat hold at .+\.$/);
      await noInjection(page);
      await shot(page, tag + '-11-hold-released');
      // The released seats are offered again; the stopped room keeps the host's slot until it is cancelled.
      await tick(page);
      await page.locator('#seats-help').getByText('3 of 6 are ready.').waitFor();
      assert.ok(await page.getByRole('checkbox', { name: 'Reviewer fixture' }).isEnabled());
      assert.ok(await page.getByRole('checkbox', { name: 'Planner fixture' }).isEnabled());
      if (width === 390) await noOverflow(page);
      await close();
      pass('hold recovery: account-specific usage release with a local-time attestation, release history and re-offered seats at ' + width + 'px');
    }

    // Failure after the seat clearance (503): the account stays held, the form keeps its values and focus across refreshes,
    // and releasing again repeats the exact request.
    {
      const { page, service, posts, close } = await open(1280, holdOptions({ releaseFaults: 1 }));
      await stopOnHold(page, 'Fault');
      const hold = await review(page);
      await attest(page, hold, service);
      await releaseUsage(hold).click();
      await hold.locator('.release-error').getByText('could not complete or check the release, so the account stays held', { exact: false }).waitFor();
      const value = await resetField(hold).inputValue();
      await resetField(hold).focus();
      await tick(page);
      await account(page).getByText('seat record clear', { exact: false }).waitFor();
      assert.equal(await page.locator('#holds-count').innerText(), '1 current hold');
      assert.equal(await resetField(hold).inputValue(), value);
      assert.equal(await page.evaluate(() => document.activeElement.name), 'reset', 'focus survives the refresh');
      await releaseUsage(hold).click();
      await page.locator('#notice').getByText('Released the usage hold', { exact: false }).waitFor();
      const sent = releases(posts);
      assert.equal(sent.length, 2);
      assert.deepEqual(sent[1].body, sent[0].body, 'the retry repeats the exact request and key');
      assert.equal(service.store.releases.length, 1);
      await close();
      pass('hold recovery: a failure after the seat clearance keeps the account held and the retry repeats the same request once');
    }

    // A refusal that leaves the hold listed keeps the form and its values. The next attempt replaces the message.
    {
      const { page, service, posts, close } = await open(1280, holdOptions());
      await stopOnHold(page, 'Refused');
      const hold = await review(page);
      await attest(page, hold, service);
      const value = await resetField(hold).inputValue();
      const refuse = (status, code) => page.route('**/account-holds/release', route => route.fulfill({ status, json: { schemaVersion: 1, data: { code, message: 'x' } } }), { times: 1 });
      for (const [status, code, text] of [[404, 'notFound', 'That hold is no longer listed. Review the refreshed list.'],
        [409, 'invalidState', 'The holds changed. Review the refreshed list before acting again.']]) {
        await refuse(status, code);
        await releaseUsage(hold).click();
        await page.locator('#notice').getByText(text, { exact: true }).waitFor({ timeout: 5000 });
        await idle(page);
        assert.equal(await page.locator('#notice').innerText(), text);
        assert.equal(await resetField(hold).inputValue(), value);
      }
      await refuse(403, 'denied');
      await releaseUsage(hold).click();
      await hold.locator('.release-error').getByText('The host refused this release.', { exact: false }).waitFor();
      assert.ok(await page.locator('#notice').isHidden(), 'the earlier refusal does not outlive the next attempt');
      assert.equal(releases(posts).length, 3, 'no automatic retry');
      await close();
      pass('hold recovery: a refusal that leaves the hold listed keeps its form, and the next attempt replaces the message');
    }

    // Transport loss before the host, and a response lost after the host recorded the release.
    {
      const { page, service, posts, close } = await open(1280, holdOptions());
      await stopOnHold(page, 'Lost');
      let hold = await review(page);
      await attest(page, hold, service);
      await page.route('**/account-holds/release', route => route.abort(), { times: 1 });
      await releaseUsage(hold).click();
      await page.locator('#notice').getByText('Connection interrupted', { exact: false }).waitFor();
      assert.ok(await page.locator('#alpha-holds').isHidden());
      assert.equal(await page.locator('#hold-accounts *').count(), 0);
      await tick(page);
      hold = account(page).locator('.hold-list li');
      await attest(page, hold, service);
      await page.route('**/account-holds/release', async route => { await route.fetch(); await route.abort(); }, { times: 1 });
      await releaseUsage(hold).click();
      await page.locator('#notice').getByText('Connection interrupted', { exact: false }).waitFor();
      await tick(page);
      await account(page).locator('.release-list li').waitFor();
      assert.equal(await account(page).locator('.release-form').count(), 0);
      const sent = releases(posts);
      assert.equal(sent.length, 2);
      assert.deepEqual(sent[1].body, sent[0].body, 'the same request after transport loss');
      assert.equal(service.store.releases.length, 1);
      await close();
      pass('hold recovery: transport loss withholds the panel, the retry repeats the request, and a lost response shows the recorded release');
    }

    // Another tab released it first (409); an unexpected receipt, 401 and a malformed list withhold everything.
    {
      const { page, service, posts, instance, close } = await open(1280, holdOptions());
      const roomId = await stopOnHold(page, 'Elsewhere');
      const hold = await review(page);
      await attest(page, hold, service);
      const sequence = service.store.holds[0].sequence;
      const elsewhere = await page.evaluate(async ({ url, data }) => (await fetch(url, { method: 'POST',
        headers: { 'Content-Type': 'application/json', 'X-Poe-Operator': '1' }, body: JSON.stringify({ schemaVersion: 1, data }) })).status,
        { url: instance.origin + '/api/v2/collaboration/account-holds/release', data: { idempotencyKey: '83000000-0000-4000-8000-000000000001', accountKey: CODEX,
          roomId, sequence, reason: 'usageLimited', limitResetObservedUtc: new Date(Date.parse(service.store.holds[0].heldUtc) + 60000).toISOString() } });
      assert.equal(elsewhere, 200);
      const changed = 'The holds changed. Review the refreshed list before acting again.';
      const refreshed = await holdNextRead(page);
      try {
        const [refusal] = await Promise.all([page.waitForResponse('**/account-holds/release', { timeout: 5000 }), releaseUsage(hold).click()]);
        assert.equal(refusal.status(), 409);
        // The poll timer is stopped, so only the refusal itself can have asked for this read.
        await within(refreshed.started, 'the refresh after the refusal');
        assert.equal(await page.locator('#notice').innerText(), changed);
        assert.equal(await account(page).locator('.hold-list li').count(), 1);
      } finally { refreshed.open(); }
      // The stale hold goes with its form and the other release shows. The operator is still told why.
      await account(page).locator('.hold-list li').waitFor({ state: 'detached', timeout: 5000 });
      await account(page).locator('.release-list li').waitFor({ timeout: 5000 });
      assert.equal(await page.locator('#notice').innerText(), changed);
      assert.equal(releases(posts).filter(p => p.body.data.idempotencyKey !== '83000000-0000-4000-8000-000000000001').length, 1, 'no automatic retry');
      assert.equal(service.store.releases.length, 1);
      await close();

      for (const [failure, message] of [['receipt', 'The host sent an unexpected response'], ['receiptAgent', 'The host sent an unexpected response'],
        ['receiptReset', 'The host sent an unexpected response'], ['401', 'Operator authorization was lost'],
        ['malformedList', 'The host sent an unexpected response'], ['syntheticAccounts', 'The host sent an unexpected response']]) {
        const s = failure === 'syntheticAccounts'
          ? await open(1280, { accounts: [fake.seatAccount('codex', fake.SIDS.one, [AGENTS.b])] }, { ready: false }) : await open(1280, holdOptions());
        if (failure.startsWith('receipt')) {
          await stopOnHold(s.page, 'Receipt');
          const h = await review(s.page);
          await attest(s.page, h, s.service);
          // The host's answer names another turn, another seat (in the receipt and its history alike), or a reset inside the
          // hold's interval that is not the one sent (Codex review of #205, finding 2): the page cannot trust it and withholds.
          await s.page.route('**/account-holds/release', async route => {
            const response = await route.fetch(); const json = await response.json();
            const history = json.data.account.releases.at(-1);
            if (failure === 'receipt') json.data.release.holdSequence += 1;
            else if (failure === 'receiptAgent') json.data.release.agentId = history.agentId = AGENTS.a;
            else history.limitResetObservedUtc = new Date(Date.parse(history.heldUtc) + 1000).toISOString();
            await route.fulfill({ response, json });
          }, { times: 1 });
          await releaseUsage(h).click();
        } else if (failure === '401') {
          await s.page.route('**/api/v2/collaboration/account-holds', route => route.fulfill({ status: 401, json: { schemaVersion: 1, data: { code: 'unauthorized', message: 'x' } } }), { times: 1 });
          await tick(s.page);
        } else if (failure === 'malformedList') {
          await s.page.route('**/api/v2/collaboration/account-holds', async route => {
            const response = await route.fetch(); const json = await response.json();
            json.data.accounts[0].seat.usageHold = '<b>held</b>';
            await route.fulfill({ response, json });
          }, { times: 1 });
          await tick(s.page);
        }
        await s.page.locator('#notice').getByText(message, { exact: false }).waitFor();
        assert.ok(await s.page.locator('#alpha-holds').isHidden());
        for (const id of ['hold-accounts', 'agent-options', 'room-list']) assert.equal(await s.page.locator('#' + id).locator('*').count(), 0, failure + ' ' + id);
        if (failure !== 'syntheticAccounts') {
          await tick(s.page);
          await s.page.locator('#alpha-holds').waitFor();
          await account(s.page).waitFor({ state: 'attached' });
        }
        await s.close();
      }
      pass('hold recovery: a release made elsewhere is refused as stale without retry; bad receipts, 401 and malformed or mislabelled lists withhold everything');
    }

    // A refresh can take a release form away while the keyboard is in it. Focus then goes to the account, or to the list if the
    // account is gone too. It stays put when the form is kept or when it was somewhere else.
    {
      const focused = page => page.evaluate(() => document.activeElement.closest('.release-form') ? 'form ' + document.activeElement.closest('article').dataset.account
        : document.activeElement === document.body ? 'body' : document.activeElement.id || document.activeElement.textContent);
      const CLAUDE = 'claude-' + fake.SIDS.one;
      const releaseElsewhere = (page, service) => page.evaluate(async data => { await fetch('/api/v2/collaboration/account-holds/release', { method: 'POST',
        headers: { 'Content-Type': 'application/json', 'X-Poe-Operator': '1' }, body: JSON.stringify({ schemaVersion: 1, data }) }); },
        { idempotencyKey: '83000000-0000-4000-8000-000000000003', accountKey: CODEX, roomId: service.store.holds[0].roomId, sequence: service.store.holds[0].sequence,
          reason: 'usageLimited', limitResetObservedUtc: new Date(Date.parse(service.store.holds[0].heldUtc) + 60000).toISOString() });
      for (const [what, from, change, to] of [
        ['a hold released elsewhere', CODEX, releaseElsewhere, 'hold-account-0'],
        ['a hold that can no longer be released', CODEX, (_, service) => Object.assign(service.store.accounts[0].seat, { availability: 'unknown', code: null, usageHold: 'unended' }), 'hold-account-0'],
        ['an account that is gone', CODEX, (_, service) => service.store.accounts.shift(), 'holds-title'],
        ['another account\'s release', CLAUDE, releaseElsewhere, 'form ' + CLAUDE],
        ['a release while the operator is elsewhere', null, releaseElsewhere, 'overview']]) {
        const { page, service, close } = await open(1280, holdOptions());
        await stopOnHold(page, 'Focus');
        service.store.holds.push({ ...service.store.holds[0], accountKey: CLAUDE, agentId: AGENTS.c, sequence: service.store.holds[0].sequence + 1 });
        Object.assign(service.store.accounts[1].seat, { availability: 'usageHeld', code: 'seat.usage_hold', usageHold: 'held' });
        await review(page);
        await tick(page);
        const forms = page.locator('.release-form');
        assert.equal(await forms.count(), 2);
        if (from) await page.locator('article[data-account="' + from + '"] input[name=reset]').focus();
        else await page.locator('#overview').focus();
        await change(page, service);
        await tick(page);
        assert.equal(await forms.count(), 1, what);
        assert.equal(await focused(page), to, what);
        // The next change builds the headings again, and must not drop the keyboard to the page.
        Object.assign(service.store.accounts.at(-1).seat, { availability: 'unknown', code: null, usageHold: 'unended' });
        await tick(page);
        assert.equal(await focused(page), to === 'form ' + CLAUDE ? 'hold-account-1' : to, what + ', then another change');
        await close();
      }
      // The operator hears of it by pressing Release. The button is disabled while the request runs, which drops the focus.
      for (const [what, press] of [['the button', async button => { await button.focus(); await button.press('Enter'); }], ['a mouse', button => button.click()]]) {
        const { page, service, close } = await open(1280, holdOptions());
        await stopOnHold(page, 'Stale focus');
        await attest(page, await review(page), service);
        await releaseElsewhere(page, service);
        await press(releaseUsage(account(page)));
        await page.locator('.release-form').waitFor({ state: 'detached' });
        assert.equal(await focused(page), 'hold-account-0', 'a stale release with ' + what);
        await close();
      }
      // A refusal that keeps the form gives the button back, unless the operator has moved on meanwhile.
      for (const [what, meanwhile, to] of [['still there', async () => { }, 'form ' + CODEX], ['elsewhere', page => page.locator('#overview').focus(), 'overview']]) {
        const { page, service, close } = await open(1280, holdOptions());
        await stopOnHold(page, 'Refused focus');
        await attest(page, await review(page), service);
        await page.route('**/account-holds/release', async route => { await meanwhile(page); await route.fulfill({ status: 403, json: { schemaVersion: 1, data: { code: 'denied', message: 'x' } } }); }, { times: 1 });
        await releaseUsage(account(page)).click();
        await page.locator('.release-error').getByText('The host refused this release.', { exact: false }).waitFor();
        await page.waitForFunction(() => !document.querySelector('.release-form button').disabled);
        assert.equal(await focused(page), to, 'a refused release, operator ' + what);
        await close();
      }
      pass('hold recovery: when a refresh removes the form in use, focus moves to its account or the list, and otherwise stays put');
    }

    // Two accounts of one provider: each release names its own, by its agent or, when the agents share a name, by its ID.
    {
      const { page, service, close } = await open(1280, holdOptions({ accounts: ['one', 'two'].map((sid, i) => fake.seatAccount('codex', fake.SIDS[sid], [[AGENTS.b, AGENTS.c][i]])) }));
      await stopOnHold(page, 'Two of a kind');
      const other = 'codex-' + fake.SIDS.two;
      service.store.holds.push({ ...service.store.holds[0], accountKey: other, agentId: AGENTS.c, sequence: service.store.holds[0].sequence + 1 });
      Object.assign(service.store.accounts[1].seat, { availability: 'usageHeld', code: 'seat.usage_hold', usageHold: 'held' });
      const hold = await review(page);
      await tick(page);
      const labels = () => page.locator('.release-form').evaluateAll(all => all.map(form => form.getAttribute('aria-label')));
      const label = name => 'Release the usage hold on the Codex seat account (' + name + ')';
      assert.deepEqual(await labels(), [label('Reviewer fixture'), label('Observer fixture')]);
      for (const a of service.agents) if (a.id === AGENTS.b || a.id === AGENTS.c) a.displayName = 'Codex';
      await tick(page);
      assert.deepEqual(await labels(), [label('Codex') + ', ' + CODEX, label('Codex') + ', ' + other]);
      await attest(page, hold, service);
      await releaseUsage(account(page)).click();
      await page.locator('#notice').getByText('Released the usage hold on the Codex seat account (Codex), ' + CODEX, { exact: false }).waitFor();
      assert.equal(await page.locator('.release-form').count(), 1);
      await close();
      pass('hold recovery: a release names its account when two of one provider seat agents of the same name');
    }

    // Codex review of #205, finding 1: a read begun before a release receipt, a refusal or a withholding never restores or
    // rolls back what followed it; a refresh asked for while a read is under way is queued, not dropped; nothing is sent twice.
    {
      const unauthorized = route => route.fulfill({ status: 401, json: { schemaVersion: 1, data: { code: 'unauthorized', message: 'x' } } });
      // The page as the next read cycle begins. A cycle starts only after the one before it has finished.
      async function atNextCycle(page) {
        let seen;
        const snapshot = new Promise(r => { seen = r; });
        await page.route('**/api/v2/collaboration/availability', async route => {
          seen({ connection: await page.locator('#connection').innerText(), notice: await page.locator('#notice').textContent(),
            forms: await page.locator('.release-form').count(), released: await page.locator('.release-list li').count(),
            text: await page.locator('main').innerText() });
          await route.fallback();
        }, { times: 1 });
        return snapshot;
      }

      for (const outcome of ['unauthorized', 'released']) {
        const { page, service, posts, close } = await open(1280, holdOptions());
        await stopOnHold(page, 'Protected sentinel');
        const hold = await review(page);
        await attest(page, hold, service);
        const stale = await holdNextRead(page);
        await poll(page);
        await within(stale.started, 'the poll');
        if (outcome === 'unauthorized') {
          await page.route('**/account-holds/release', unauthorized, { times: 1 });
          await releaseUsage(hold).click();
          await page.locator('#connection').getByText('Withheld').waitFor();
        } else {
          await releaseUsage(hold).click();
          await page.locator('#notice').getByText('Released the usage hold', { exact: false }).waitFor();
          assert.equal(await account(page).locator('.release-list li').count(), 1);
        }
        assert.equal(await page.locator('.release-form').count(), 0);
        const next = atNextCycle(page);
        stale.open();
        // After a withholding only the next poll reads again; after a receipt the refresh it asked for runs at once.
        if (outcome === 'unauthorized') await tick(page);
        const seen = await within(next, 'the next read');
        if (outcome === 'unauthorized') {
          assert.deepEqual([seen.connection, seen.forms, /Protected sentinel/.test(seen.text)], ['Withheld', 0, false], 'the earlier read restored nothing');
          assert.match(seen.notice, /Operator authorization was lost/);
          // Only a newly validated cycle brings the page back: the release never reached the host, so the hold is still listed.
          await page.locator('#connection').getByText('Connected').waitFor();
          await releaseUsage(account(page).locator('.hold-list li')).waitFor();
        } else {
          assert.deepEqual([seen.forms, seen.released], [0, 1], 'the earlier read did not roll the receipt back');
          assert.match(seen.notice, /Released the usage hold/);
          await page.locator('#connection').getByText('Connected').waitFor();
          assert.deepEqual([await page.locator('.release-form').count(), await account(page).locator('.release-list li').count()], [0, 1]);
        }
        assert.equal(releases(posts).length, 1, 'no automatic second release');
        await close();
      }

      // A release answered only after a poll lost authorization: the late answer, a receipt or a refusal, restores and
      // announces nothing.
      for (const recorded of [true, false]) {
        const { page, service, posts, close } = await open(1280, holdOptions());
        await stopOnHold(page, 'Protected sentinel');
        const hold = await review(page);
        await attest(page, hold, service);
        let answer, reached;
        const gate = new Promise(r => { answer = r; }), arrived = new Promise(r => { reached = r; });
        await page.route('**/account-holds/release', async route => {
          const response = recorded ? { response: await route.fetch() } : { status: 409, json: { schemaVersion: 1, data: { code: 'staleVersion', message: 'x' } } };
          reached(); await gate; await route.fulfill(response);
        }, { times: 1 });
        await releaseUsage(hold).click();
        await within(arrived, 'the release');
        await page.route('**/api/v2/collaboration/account-holds', unauthorized, { times: 1 });
        await poll(page);
        await page.locator('#connection').getByText('Withheld').waitFor();
        const answered = page.waitForResponse(r => r.url().endsWith('/account-holds/release'));
        answer();
        await answered;
        await idle(page);
        const next = atNextCycle(page);
        await tick(page);
        const seen = await within(next, 'the next poll');
        assert.deepEqual([seen.connection, seen.forms, /Protected sentinel|Released the|The holds changed|codex-S-1-5/.test(seen.text + seen.notice)], ['Withheld', 0, false]);
        assert.match(seen.notice, /Operator authorization was lost/);
        // The next validated cycle shows what the host recorded; the late answer added no notice of its own.
        await account(page).locator(recorded ? '.release-list li' : '.hold-list li').waitFor();
        assert.doesNotMatch(await page.locator('#notice').textContent(), /Released|The holds changed/);
        assert.equal(await page.locator('.release-form').count(), recorded ? 0 : 1);
        assert.equal(releases(posts).length, 1, 'no automatic second release');
        await close();
      }

      // Refused as stale (409) while a poll is under way: the refresh it asks for is queued and replaces that poll's answer.
      {
        const { page, service, posts, instance, close } = await open(1280, holdOptions());
        const roomId = await stopOnHold(page, 'Elsewhere, busy');
        const hold = await review(page);
        await attest(page, hold, service);
        const stale = await holdNextRead(page);
        await poll(page);
        await within(stale.started, 'the poll');
        const elsewhere = await page.evaluate(async ({ url, data }) => (await fetch(url, { method: 'POST',
          headers: { 'Content-Type': 'application/json', 'X-Poe-Operator': '1' }, body: JSON.stringify({ schemaVersion: 1, data }) })).status,
          { url: instance.origin + '/api/v2/collaboration/account-holds/release', data: { idempotencyKey: '83000000-0000-4000-8000-000000000002', accountKey: CODEX,
            roomId, sequence: service.store.holds[0].sequence, reason: 'usageLimited', limitResetObservedUtc: new Date(Date.parse(service.store.holds[0].heldUtc) + 60000).toISOString() } });
        assert.equal(elsewhere, 200);
        const changed = page.locator('#notice').getByText('The holds changed. Review the refreshed list', { exact: false });
        try {
          await releaseUsage(hold).click();
          await changed.waitFor({ timeout: 5000 });
        } finally { stale.open(); }
        await account(page).locator('.hold-list li').waitFor({ state: 'detached', timeout: 5000 });
        await account(page).locator('.release-list li').waitFor({ timeout: 5000 });
        assert.ok(await changed.isVisible(), 'the refusal outlives the hold it was about');
        assert.equal(releases(posts).filter(p => p.body.data.idempotencyKey !== '83000000-0000-4000-8000-000000000002').length, 1, 'no automatic retry');
        await close();
      }
      pass('hold recovery: reads begun before a withholding, a receipt or a stale refusal are dropped, refreshes queue, and nothing is sent twice');
    }

    // Codex review of #205, finding 3: a hold offered for release that the seat it lists contradicts is never rendered as a
    // control. The page withholds, sends nothing and recovers on the next valid list.
    for (const reason of ['peer.usageLimited', 'peer.authRequired']) {
      const { page, posts, close } = await open(1280, holdOptions({ holdReason: reason }));
      await stopOnHold(page, 'Contradiction');
      await review(page);
      await page.route('**/api/v2/collaboration/account-holds', async route => {
        const response = await route.fetch(); const json = await response.json();
        const codex = json.data.accounts.find(a => a.accountKey === CODEX);
        if (reason === 'peer.usageLimited') Object.assign(codex.seat, { availability: 'unknown', usageHold: 'unreadable' });
        else Object.assign(codex.holds[0], { releasable: true, blockedReason: null });
        await route.fulfill({ response, json });
      }, { times: 1 });
      await tick(page);
      await page.locator('#notice').getByText('The host sent an unexpected response', { exact: false }).waitFor();
      assert.equal(await page.locator('#hold-accounts *').count(), 0);
      await tick(page);
      const hold = account(page).locator('.hold-list li');
      await hold.waitFor();
      assert.equal(await hold.locator('form').count(), reason === 'peer.usageLimited' ? 1 : 0);
      assert.deepEqual(releases(posts), []);
      await close();
    }
    pass('hold recovery: a releasable hold its seat contradicts withholds the page with no control or release, then recovers');

    // Blocked holds: a seat that is not Ready gets fixed text and no control; an unknown code a neutral one.
    // After the seat signs in again (and the host restarts), the sign-in hold is released by keyboard.
    {
      const { page, service, posts, close } = await open(1280, holdOptions({ holdReason: 'peer.authRequired' }));
      await stopOnHold(page, 'Signed out');
      const hold = await review(page);
      assert.match(await hold.innerText(), /^Sign-in failure\s+.+\s+A seat on this account is not Ready\. Sign the seat account in again and restart the host first\.$/);
      assert.equal(await account(page).locator('form').count(), 0);
      await page.route('**/api/v2/collaboration/account-holds', async route => {
        const response = await route.fetch(); const json = await response.json();
        json.data.accounts[0].holds[0].blockedReason = 'seat.futureCheck';
        await route.fulfill({ response, json });
      }, { times: 1 });
      await tick(page);
      await hold.getByText('This hold cannot be released from the dashboard.').waitFor();
      Object.assign(service.store.accounts[0].seat, { availability: 'ready', code: null });
      // The hold's time, which a clock that went back has not reached yet.
      const began = service.store.holds[0].heldUtc;
      service.store.holds[0].heldUtc = new Date(Date.now() + 3600000).toISOString();
      await tick(page);
      await hold.getByText('This computer\'s clock shows an earlier time than when the hold began. ' +
        'If the clock is wrong, correct it. If it is right, it was ahead when the hold began: wait until that time has passed. Then look here again.').waitFor();
      assert.equal(await account(page).locator('form').count(), 0);
      service.store.holds[0].heldUtc = began;
      await tick(page);
      const confirm = hold.getByLabel('I signed this seat\'s Windows account in to its provider again and restarted the host.');
      await confirm.waitFor();
      assert.equal(await hold.locator('input[type=datetime-local]').count(), 0);
      await shot(page, 'desktop-12-sign-in-release');
      await hold.getByRole('button', { name: 'Release sign-in hold' }).click();
      await hold.locator('.release-error').getByText('Confirm that the seat account signed in again', { exact: false }).waitFor();
      await confirm.focus();
      await page.keyboard.press('Space');
      await page.keyboard.press('Tab');
      assert.equal(await page.evaluate(() => document.activeElement.textContent), 'Release sign-in hold');
      await page.keyboard.press('Enter');
      await page.locator('#notice').getByText('Released the sign-in hold', { exact: false }).waitFor();
      const [sent] = releases(posts);
      assert.deepEqual(Object.keys(sent.body.data), ['idempotencyKey', 'accountKey', 'roomId', 'sequence', 'reason', 'signInConfirmed']);
      assert.equal(sent.body.data.signInConfirmed, true);
      assert.match(await account(page).locator('.release-list li').innerText(), /^Sign-in failure released .+\s+.+\s+You confirmed the seat signed in again\. The host saw it Ready at .+\.$/);
      await close();
      pass('hold recovery: a not-Ready hold offers no control, unknown codes stay neutral, and a sign-in release works by keyboard');
    }

    // 1 January 2027: an Unknown turn. Its room links to the hold. That can be released only after a restart, once the host has
    // confirmed that the client is gone: one explanation, one box, no time, no sign-in.
    const told = 'Poe has checked that the agent\'s program is no longer running. The turn may have been done, or have used part of your plan, without Poe seeing its result. ' +
      'Poe will not send it again. Release the hold to let this account take new turns.';
    const notConfirmed = 'Poe has not confirmed yet that the agent\'s program has stopped, so the hold stays. Stop the host with Ctrl+C in its window, start it again, then look here. ' +
      'If that does not help, stop the host and restart Windows: choose Restart, because Shut down may not end every program. ' +
      'If this note is still here after a second restart of Windows, this version of Poe cannot release the hold.';
    const acceptUnknown = hold => hold.getByLabel('I accept that Poe does not know how this turn ended.');
    const releaseUnknown = hold => hold.getByRole('button', { name: 'Release unknown-outcome hold' });
    for (const width of [390, 1280]) {
      const tag = width === 390 ? 'narrow' : 'desktop';
      const store = fake.newStore(), options = holdOptions({ store, holdReason: 'peer.turnUnknown' });
      let s = await open(width, options);
      const roomId = await stopOnHold(s.page, 'Lost');
      assert.equal(await s.page.locator('#room-hold').textContent(),
        'Stopped: a turn outcome is unknown. This room can only be cancelled. Its finished turns stay readable. An unknown outcome holds Reviewer (Reviewer fixture).');
      let hold = await review(s.page);
      assert.match(await hold.innerText(), /^Unknown outcome\s+In "Lost", event \d+, seat Reviewer fixture, held /);
      assert.ok((await hold.innerText()).endsWith(notConfirmed));
      assert.equal(await s.page.locator('#hold-accounts form').count(), 0);
      assert.match(await s.page.locator('.agent-option').filter({ hasText: 'Reviewer fixture' }).innerText(), /\sHeld after a turn with an unknown outcome\.$/);
      assert.ok(await s.page.getByRole('checkbox', { name: 'Planner fixture' }).isEnabled(), 'the other seat of that room is free');
      if (width === 390) { await noOverflow(s.page); await fingerSized(s.page); }
      await shot(s.page, tag + '-14-unknown-not-confirmed');
      await s.close();

      // Restarted, but the lost turn's client still runs. Then it has gone.
      store.accounts[0].running = true;
      s = await open(width, options);
      hold = account(s.page).locator('.hold-list li');
      await hold.getByText(notConfirmed).waitFor();
      store.accounts[0].running = false;
      await tick(s.page);
      const form = hold.locator('form');
      await form.waitFor();
      assert.equal(await form.getAttribute('aria-label'), 'Release the unknown-outcome hold on the Codex seat account (Reviewer fixture)');
      assert.equal(await form.locator('p:not(.release-error)').textContent(), told);
      assert.equal(await acceptUnknown(hold).evaluate(n => document.getElementById(n.getAttribute('aria-describedby')).textContent), told);
      assert.equal(await form.locator('input').count(), 1, 'no time and no sign-in');
      if (width === 390) { await noOverflow(s.page); await fingerSized(s.page); }
      await shot(s.page, tag + '-15-unknown-release-form');
      await releaseUnknown(hold).click();
      await hold.locator('.release-error').getByText('Confirm that you accept an unknown result for this turn.').waitFor();
      assert.deepEqual(releases(s.posts), []);
      await acceptUnknown(hold).focus();
      await s.page.keyboard.press('Space');
      await s.page.keyboard.press('Tab');
      await s.page.keyboard.press('Enter');
      await s.page.locator('#notice').getByText('Released the unknown-outcome hold on the Codex seat account (Reviewer fixture). The room that stopped on it stays cancel-only: cancel it, then create a new room.', { exact: true }).waitFor();
      const [sent] = releases(s.posts);
      assert.deepEqual({ ...sent.body.data, idempotencyKey: null }, { idempotencyKey: null, accountKey: CODEX, roomId, sequence: store.holds[0].sequence, reason: 'unknown' });
      assert.match(await account(s.page).locator('.release-list li').innerText(),
        /^Unknown outcome released .+\s+In "Lost", event \d+, seat Reviewer fixture, held .+\s+Poe confirmed at .+ that the agent's program was no longer running\. The turn was not sent again\.$/);
      assert.equal(await s.page.locator('#holds-count').innerText(), 'None now');
      await tick(s.page);
      assert.ok(await s.page.getByRole('checkbox', { name: 'Reviewer fixture' }).isEnabled());
      await shot(s.page, tag + '-16-unknown-released');
      await s.close();
    }
    pass('hold recovery: an Unknown turn links to its hold, which is released after a restart once its client has gone, and its history line says so');

    // What only the seat's own record holds has no room. It is released by itself, and no history line follows. An index row
    // without a room is another thing and stays.
    {
      const store = fake.newStore(), options = holdOptions({ store, holdReason: 'peer.turnUnknown' });
      let s = await open(1280, options);
      await stopOnHold(s.page, 'Lost at its limit');
      await s.close();
      store.accounts[0].limit = new Date(Date.now() - 600000).toISOString();
      store.holds.push({ accountKey: 'claude-' + fake.SIDS.one, roomId: '00000000-0000-0000-0000-000000000000', sequence: 0, reason: 'unknown' });
      s = await open(1280, options);
      const { page, posts } = s, holds = account(page).locator('.hold-list li'), noRoom = 'Poe noted this for the account itself. No room recorded it.';
      await holds.nth(1).waitFor();
      assert.equal(await page.locator('#holds-count').innerText(), '3 current holds');
      assert.match(await holds.nth(0).innerText(), /^Unknown outcome\s+In "Lost at its limit", event /);
      assert.match(await holds.nth(1).innerText(), new RegExp('^Usage limit\\s+' + noRoom.replaceAll('.', '\\.')));
      const index = page.locator('article[data-account="claude-' + fake.SIDS.one + '"] .hold-list li');
      assert.match(await index.innerText(), /^Unknown outcome\s+Recorded by an earlier build, with no room settlement\.\s+An unknown outcome keeps this account held, and this version of Poe cannot release it: an earlier build recorded it, no room did, or there is another hold beside it\. Other accounts are not affected\. See the room recovery guide\.$/);
      assert.equal(await index.locator('form').count(), 0);
      await shot(page, 'desktop-17-seat-record-beside');
      const limit = holds.filter({ hasText: noRoom });
      await resetField(limit).fill(await localInput(page, Date.now() - 60000)); // typed before the other hold goes, and kept
      await acceptUnknown(holds.first()).check();
      await releaseUnknown(holds.first()).click();
      await page.locator('#notice').getByText('cancel it, then create a new room. The account has another hold, listed below.', { exact: false }).waitFor();
      assert.equal(await holds.count(), 1);
      assert.notEqual(await resetField(limit).inputValue(), '');
      assert.equal(await page.evaluate(() => document.activeElement.textContent), 'Codex seat account');
      await tick(page);
      // The page cannot tell when the limit was noted, so the host refuses a reset before it.
      await resetField(limit).fill(await localInput(page, Date.now() - 1200000));
      await usageConfirm(limit).check();
      await releaseUsage(limit).click();
      await limit.locator('.release-error').getByText('A reset time must be after the hold', { exact: false }).waitFor();
      await resetField(limit).fill(await localInput(page, Date.now() - 60000));
      await releaseUsage(limit).click();
      await page.locator('#notice').getByText('Released the usage hold on the Codex seat account (Reviewer fixture). No room recorded it, so the release history does not list it.', { exact: true }).waitFor();
      const sent = releases(posts).at(-1).body.data;
      assert.deepEqual([sent.roomId, sent.sequence, sent.reason, releases(posts).length], ['00000000-0000-0000-0000-000000000000', 0, 'usageLimited', 3]);
      assert.deepEqual([await holds.count(), await account(page).locator('.release-list li').count()], [0, 1]);
      await tick(page);
      assert.ok(await page.getByRole('checkbox', { name: 'Reviewer fixture' }).isEnabled());
      // A launch of an earlier run whose end was not saved.
      Object.assign(store.accounts[0], { launch: 0, running: true, seat: { availability: 'unknown', code: null, usageHold: 'unended' } });
      await tick(page);
      assert.equal(await holds.innerText(), ['Unknown outcome', noRoom, notConfirmed].join('\n'));
      store.accounts[0].running = false;
      await tick(page);
      assert.equal(await holds.locator('p:not(.release-error)').textContent(), 'Poe has checked that the agent\'s program is no longer running. The seat record shows that a turn started, ' +
        'but not that it ended. If it finished, its room has the answer. Release the hold to let this account take new turns.');
      await shot(page, 'desktop-18-seat-record-unknown');
      await releaseUnknown(holds).click();
      await holds.locator('.release-error').getByText('Confirm that you want to release the account.').waitFor();
      await holds.getByLabel('I have read this and want to release the account.').check();
      await releaseUnknown(holds).click();
      await page.locator('#notice').getByText('Released the unknown-outcome hold on the Codex seat account (Reviewer fixture). No room recorded it', { exact: false }).waitFor();
      assert.deepEqual([await holds.count(), await account(page).locator('.release-list li').count(), await index.count()], [0, 1, 1]);
      await s.close();
      // A room that was paused between turns waits for such a hold, and says that it is not a usage limit.
      const waiting = await open(1280, holdOptions({ holdAt: undefined }));
      await createRoom(waiting.page, { title: 'Waiting', brief: 'Check a paused room.', seats: two });
      await start(waiting.page).click();
      await waiting.page.getByRole('button', { name: 'Pause' }).waitFor();
      await idle(waiting.page);
      await waiting.page.getByRole('button', { name: 'Pause' }).click();
      await waiting.page.locator('#room-state').getByText('Paused', { exact: true }).waitFor();
      Object.assign(waiting.service.agents.find(a => a.id === AGENTS.b), { quota: 'held', selectable: false, eligibility: 'blocked', authorization: 'unverified', reason: 'peer.turnUnknown' });
      await tick(waiting.page);
      assert.equal(await waiting.page.locator('#room-hold').textContent(), 'An unknown outcome holds Reviewer (Reviewer fixture). The room cannot resume until the owner clears it.');
      Object.assign(waiting.service.store.accounts[0], { launch: 0, seat: { availability: 'unknown', code: null, usageHold: 'unended' } });
      await tick(waiting.page);
      await waiting.page.getByRole('button', { name: 'Review account holds' }).click();
      assert.equal(await waiting.page.evaluate(() => document.activeElement.textContent), 'Codex seat account');
      // Two states without a hold that the host can list. The room still leads to the account, which says what to do.
      for (const [launch, seat, text] of [
        [null, { availability: 'usageHeld', code: 'seat.usage_hold', usageHold: 'unreadable' }, 'The host cannot read the seat record, so this account stays held. See the room recovery guide.'],
        [99, { availability: 'unknown', code: null, usageHold: 'unended' }, 'Poe could not record how the last turn ended. Stop the host with Ctrl+C in its window, start it again, then look here.']]) {
        Object.assign(waiting.service.store.accounts[0], { launch, seat });
        await waiting.page.locator('#room-list .room-link').click();
        await waiting.page.getByRole('heading', { name: 'Waiting', level: 1 }).waitFor();
        await tick(waiting.page);
        await waiting.page.getByRole('button', { name: 'Review account holds' }).click();
        assert.equal(await waiting.page.evaluate(() => document.activeElement.textContent), 'Codex seat account');
        await tick(waiting.page);
        await account(waiting.page).getByText(text, { exact: true }).waitFor();
        assert.equal(await waiting.page.locator('#holds-count').innerText(), '1 current hold');
      }
      // A turn that is running has such a launch too, and is no hold.
      Object.assign(waiting.service.store.accounts[0], { seat: { availability: 'ready', code: null, usageHold: 'unended' } });
      await tick(waiting.page);
      await account(waiting.page).getByText('No current hold.', { exact: true }).waitFor();
      assert.equal(await waiting.page.locator('#holds-count').innerText(), 'None now');
      await waiting.close();
      // A draft whose agent lost its sign-in in another room.
      const draft = await open(1280, holdOptions({ holdReason: 'peer.authRequired' }));
      await createRoom(draft.page, { title: 'Next', brief: 'Check a draft.', seats: two });
      assert.ok(await draft.page.locator('#room-recovery').isHidden());
      await stopOnHold(draft.page, 'Signed out first');
      await home(draft.page);
      await draft.page.locator('#room-list .room-link').filter({ hasText: 'Next' }).click();
      await draft.page.getByRole('heading', { name: 'Next', level: 1 }).waitFor();
      await tick(draft.page);
      await (await review(draft.page)).getByText('Sign-in failure').waitFor();
      await draft.close();
      pass('hold recovery: what only the seat\'s record holds is released by itself, without a room or a history line, and an unexplained row stays');
    }

    // Restart: a hold survives a host restart and is released afterwards; the release survives the next restart.
    {
      const store = fake.newStore();
      let s = await open(1280, holdOptions({ store }));
      await stopOnHold(s.page, 'Across restarts');
      await s.close();
      s = await open(390, holdOptions({ store })); // a hold opens the list by itself
      const hold = account(s.page).locator('.hold-list li');
      await hold.waitFor();
      assert.match(await hold.innerText(), /^Usage limit\s+In "Across restarts"/);
      await attest(s.page, hold, s.service);
      await releaseUsage(hold).click();
      await s.page.locator('#notice').getByText('Released the usage hold', { exact: false }).waitFor();
      await s.close();
      s = await open(1280, holdOptions({ store }));
      assert.equal(await s.page.locator('#holds-count').innerText(), 'None now');
      await s.page.locator('#alpha-holds > summary').click();
      await account(s.page).locator('.release-list li').waitFor();
      assert.equal(await account(s.page).locator('.release-list li').count(), 1);
      await shot(s.page, 'desktop-13-release-history-after-restart');
      await s.close();
      pass('hold recovery: holds and the release history survive host restarts');
    }

    // A host without the #199 routes, and a synthetic host.
    {
      const old = await open(1280, holdOptions({ holdRoutes: false }));
      await stopOnHold(old.page, 'Old host');
      assert.ok(await old.page.locator('#room-recovery').isHidden());
      await old.page.locator('#overview').click();
      await old.page.locator('#alpha-roster').waitFor();
      await tick(old.page);
      await old.page.locator('.agent-option').first().waitFor();
      assert.ok(await old.page.locator('#alpha-holds').isHidden());
      assert.equal(await old.page.locator('#connection').innerText(), 'Connected');
      await old.close();
      const synthetic = await open(390);
      await synthetic.page.locator('#alpha-holds').waitFor();
      await synthetic.page.locator('#alpha-holds > summary').click();
      assert.equal(await synthetic.page.locator('#hold-accounts').innerText(), 'No native seat accounts are enrolled on this host, so there is no hold to release here.');
      await synthetic.close();
      // A practice agent has no account in the list, so its room does not point there.
      const practice = await open(1280, { holdAt: 1, holdReason: 'peer.turnUnknown' });
      await stopOnHold(practice.page, 'Practice');
      await tick(practice.page);
      assert.ok(await practice.page.locator('#room-recovery').isHidden());
      await practice.close();
      pass('hold recovery: hidden on a host without the routes; a synthetic host lists no accounts, and its rooms do not point to them');
    }
    }
    console.log('alpha browser: ' + passed + ' passed');
  } finally {
    await browser.close();
  }
})().catch(error => { console.error(error); process.exit(1); });
