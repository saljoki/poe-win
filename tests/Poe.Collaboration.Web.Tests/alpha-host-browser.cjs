// A04 check against a real A01 host over mTLS. CI and a local run start the host, set these values and run both phases with
//   dotnet run --project tests/Poe.Collaboration.Integration.Tests -c Release -- --alpha-serve <this file>
// To check another host started with AlphaRoom on, set them by hand:
//   ALPHA_HOST=https://127.0.0.1:<port>  ALPHA_CLIENT_PFX=<operator certificate .pfx>  ALPHA_CLIENT_PASS=<pfx password>
//   ALPHA_PHASE=journey | reopen       ALPHA_STATE=<file the journey writes and reopen reads>   ALPHA_SHOTS=<dir, optional>
// journey: the dashboard must discover the alpha routes (a v1 fallback fails), then create, edit, start, steer, pause,
// resume and complete a two-seat and a three-seat room, and cancel a third. reopen (after a host restart): every room is
// listed with its retained brief, transcript and outcome, at a narrow width. Self-signed host certificates are accepted for this fixture only.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { chromium } = require('playwright');

const host = process.env.ALPHA_HOST, phase = process.env.ALPHA_PHASE ?? 'journey', stateFile = process.env.ALPHA_STATE, shots = process.env.ALPHA_SHOTS;
if (!host || !process.env.ALPHA_CLIENT_PFX || !stateFile) { console.error('Set ALPHA_HOST, ALPHA_CLIENT_PFX and ALPHA_STATE.'); process.exit(2); }

(async () => {
  const browser = await chromium.launch({ executablePath: process.env.CHROMIUM_EXECUTABLE || undefined, headless: true });
  const context = await browser.newContext({ ignoreHTTPSErrors: true, viewport: { width: phase === 'reopen' ? 390 : 1280, height: 900 },
    clientCertificates: [{ origin: new URL(host).origin, pfxPath: process.env.ALPHA_CLIENT_PFX, passphrase: process.env.ALPHA_CLIENT_PASS ?? '' }] });
  const page = await context.newPage();
  const errors = [];
  page.on('pageerror', e => errors.push(e.message));
  const shot = async name => { if (shots) await page.screenshot({ path: path.join(shots, name + '.png'), fullPage: true }); };
  const state = s => page.locator('#room-state').getByText(s, { exact: true }).waitFor({ timeout: 90000 });
  // A running room's revision advances with every turn, so a command can meet 409 staleVersion; the dashboard then
  // refreshes and asks the operator to act again. This helper is that operator: it acts again after the prompt, which stands
  // beside the note box for a note and at the top of the page for a button.
  let conflicts = 0;
  async function act(click, done) {
    for (let i = 0; i < 8; i++) {
      await page.evaluate(() => { const n = document.getElementById('notice'); n.textContent = ''; n.hidden = true;
        document.getElementById('compose-error').textContent = ''; });
      await click();
      const outcome = await Promise.race([done().then(() => 'done'),
        page.locator('#notice,#compose-error').getByText('The room changed.', { exact: false }).waitFor({ timeout: 90000 }).then(() => 'conflict')]);
      if (outcome === 'done') return;
      conflicts++; await page.waitForTimeout(3500);
    }
    throw new Error('operator action kept conflicting');
  }
  let passed = 0;
  const pass = name => { passed++; console.log('PASS ' + name); };
  try {
    await page.goto(new URL('/collaboration/', host).href);
    // Discovery: the alpha banner must appear. The v1 dashboard (no banner, budget fields) is a failed integration.
    await page.locator('#alpha-banner').waitFor({ timeout: 15000 });
    assert.match(await page.locator('#alpha-banner').innerText(), /^Practice agents:[\s\S]*Real agents are off on this host/);
    assert.equal(await page.evaluate(() => document.body.dataset.alpha), 'on');
    pass('real host: dashboard discovers /api/v2/collaboration and says that its agents are for practice');

    if (phase === 'journey') {
      const selectable = await page.locator('.agent-option[data-selectable=true]').count();
      assert.ok(selectable >= 3, 'three fixture agents listed');
      const rooms = [];
      for (const [title, seats] of [['Two-seat alpha room', 2], ['Three-seat alpha room', 3]]) {
        if (rooms.length) await page.getByRole('button', { name: 'New room' }).click(); // the first page has the form
        await page.getByLabel('Room name').fill(title);
        await page.getByLabel('Brief', { exact: true }).fill('Compare a short walkthrough with a checklist for onboarding.');
        const boxes = page.locator('#agent-options input[type=checkbox]:not([disabled])');
        assert.ok(await boxes.count() >= seats);
        for (let i = 0; i < seats; i++) {
          await boxes.nth(i).check();
          await page.locator('#agent-options .participant-role:not([disabled])').nth(i).fill('Role ' + (i + 1));
        }
        await page.getByRole('button', { name: 'Create room' }).click();
        await page.getByRole('heading', { name: title, level: 1 }).waitFor();
        await state('Draft');
        if (seats === 2) {
          await page.getByRole('button', { name: 'Edit brief' }).click();
          await page.getByLabel('Room brief').fill('Compare a short walkthrough with a checklist for onboarding new operators.');
          await page.getByRole('button', { name: 'Save brief' }).click();
          await page.locator('#brief-text').getByText('new operators', { exact: false }).waitFor();
        }
        const plan = await page.locator('#messages .turn').evaluateAll(all => all.map(t => t.dataset.kind + ' ' + t.dataset.seat + ' ' + t.dataset.state));
        const each = kind => Array.from({ length: seats }, (_, i) => kind + ' ' + i + ' waiting');
        assert.deepEqual(plan, [...each('assessment'), ...each('peerReply'), 'synthesis 0 waiting'], 'a draft shows the turns the host plans');
        await page.getByRole('button', { name: 'Start room' }).click();
        // With ALPHA_CONTROLS=1 (a host whose turns take a few seconds) steering, pause and resume are required.
        if (process.env.ALPHA_CONTROLS === '1') {
          await page.getByRole('button', { name: 'Pause' }).waitFor();
          // The fixture signals admission for each new room. Steering earlier can invalidate the claim.
          if (process.env.ALPHA_DISPATCH_DIR) {
            const signal = path.join(process.env.ALPHA_DISPATCH_DIR, 'dispatched-' + (rooms.length + 1));
            const deadline = Date.now() + 30000;
            while (!fs.existsSync(signal)) {
              if (Date.now() >= deadline) throw new Error('The first turn never reached its adapter in ' + title);
              await page.waitForTimeout(50);
            }
          }
          await act(async () => { await page.getByRole('textbox', { name: 'Note to all agents' }).fill('Keep the comparison to three points.');
            await page.getByRole('button', { name: 'Send note' }).click(); },
            () => page.locator('#messages article[data-kind=steer]').getByText('Keep the comparison to three points.').waitFor({ timeout: 90000 }));
          await act(() => page.getByRole('button', { name: 'Pause' }).click(), () => state('Paused'));
          assert.ok(await page.locator('#stopped').isHidden(), 'the operator knows who paused it');
          assert.equal(await page.locator('#messages .turn[data-state=running]').count(), 0);
          await shot('host-' + seats + '-seat-paused');
          await page.getByRole('button', { name: 'Resume' }).click();
          await state('Running');
          pass('real host: steer, pause and resume on the ' + seats + '-seat room');
        }
        await state('Finished');
        await page.locator('#messages article[data-kind=assessment]').first().waitFor();
        assert.equal(await page.locator('#messages article[data-kind=assessment]').count(), seats);
        assert.equal(await page.locator('#room-agents').innerText(), 'Practice agents');
        // The page folds the questions the host writes itself. The transcript kept for the restart includes them.
        assert.equal(await page.locator('#messages article[data-kind=peerRequest]').count(), 0);
        await page.locator('#show-prompts').check();
        assert.equal(await page.locator('#messages article[data-kind=peerRequest]').count(), seats);
        assert.ok((await page.locator('#synthesis').innerText()).length > 0);
        assert.equal(await page.locator('#messages .turn').count(), 0, 'every turn of the plan is written');
        assert.equal(await page.locator('#count').innerText(), (2 * seats + 1) + ' of ' + (2 * seats + 1) + ' written');
        assert.deepEqual(await page.locator('#actions button').allInnerTexts(), ['Same brief again']);
        rooms.push({ title, seats, messages: await page.locator('#messages article').allTextContents(), synthesis: await page.locator('#synthesis').innerText(),
          brief: await page.locator('#brief-text').textContent() });
        await page.locator('#show-prompts').uncheck();
        await shot('host-' + seats + '-seat-completed');
        pass('real host: ' + seats + '-seat room created, started and completed with assessments and synthesis');
      }
      await page.getByRole('button', { name: 'New room' }).click();
      await page.getByLabel('Room name').fill('Cancelled alpha room');
      await page.getByLabel('Brief', { exact: true }).fill('A room the operator cancels.');
      const boxes = page.locator('#agent-options input[type=checkbox]:not([disabled])');
      for (let i = 0; i < 2; i++) { await boxes.nth(i).check(); await page.locator('#agent-options .participant-role:not([disabled])').nth(i).fill('R' + i); }
      await page.getByRole('button', { name: 'Create room' }).click();
      await state('Draft');
      await page.getByRole('button', { name: 'Cancel room' }).click();
      await state('Cancelled');
      pass('real host: draft room cancelled');
      fs.writeFileSync(stateFile, JSON.stringify(rooms));
    } else {
      const rooms = JSON.parse(fs.readFileSync(stateFile, 'utf8'));
      for (const r of rooms) {
        await page.getByRole('button', { name: 'All rooms' }).click();
        await page.locator('#room-list button').filter({ hasText: r.title }).click();
        await page.getByRole('heading', { name: r.title, level: 1 }).waitFor();
        await state('Finished');
        await page.locator('#room-facts > summary').click();
        await page.locator('#show-prompts').check();
        await page.locator('#messages article').nth(r.messages.length - 1).waitFor();
        // The retained transcript is the same transcript, in the same order.
        const texts = (await page.locator('#messages article').allTextContents()).map(t => t.replace(/\d{1,2}:\d{2}( [AP]M)?/g, ''));
        assert.deepEqual(texts, r.messages.map(t => t.replace(/\d{1,2}:\d{2}( [AP]M)?/g, '')));
        assert.equal(await page.locator('#synthesis').innerText(), r.synthesis);
        assert.equal(await page.locator('#brief-text').textContent(), r.brief);
        await shot('host-reopen-' + r.seats + '-seat');
        pass('real host after restart: ' + r.title + ' reopened with identical transcript, brief and synthesis');
      }
      await page.getByRole('button', { name: 'All rooms' }).click();
      assert.match(await page.locator('#room-list').textContent(), /Cancelled alpha room\s*Cancelled/);
    }
    assert.deepEqual(errors, []);
    console.log('alpha host browser (' + phase + '): ' + passed + ' passed; operator re-tries after 409: ' + conflicts);
  } finally {
    await browser.close();
  }
})().catch(error => { console.error(error); process.exit(1); });
