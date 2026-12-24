// Starts the installed Chromium or Chrome for the suites that drive it over CDP with Node 22's own WebSocket, and cleans
// up after it. No downloads.
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { existsSync, mkdtempSync, readFileSync, readdirSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';

const chromePath = process.env.CHROMIUM_EXECUTABLE
  || ['/usr/bin/google-chrome', '/usr/bin/chromium', '/usr/bin/chromium-browser'].find(existsSync);

if (!chromePath) {
  console.error('No local Chromium/Chrome binary found.');
  process.exit(1);
}

async function waitForPage(listTargets, signal) {
  for (;;) {
    const targets = await listTargets();
    const page = targets.find(t => t.type === 'page' && t.webSocketDebuggerUrl);
    if (page) return page.webSocketDebuggerUrl;
    await delay(50, undefined, { signal });
  }
}

// The options are for checkFailedStarts.
export async function launchChrome({ command = [chromePath], temp = tmpdir(), remove = rmSync } = {}) {
  // Chrome 136 and later ignore the debugging port on the default profile.
  const profile = mkdtempSync(path.join(temp, 'poe-browser-'));
  const proc = spawn(command[0], [
    ...command.slice(1),
    '--headless=new',
    '--no-sandbox',
    '--disable-gpu',
    '--disable-dev-shm-usage',
    '--remote-debugging-port=0',
    '--user-data-dir=' + profile,
    'about:blank'
  ], { stdio: ['ignore', 'ignore', 'pipe'] });
  // Chrome's helpers outlive its 'exit' and still write to the profile. They share its stderr, so 'close' waits for them too.
  const closed = new Promise(resolve => proc.once('close', resolve));
  const closesWithin = ms => Promise.race([closed.then(() => true), delay(ms, false, { ref: false })]);

  // Ends Chrome and removes its profile. A failure to remove it never hides the failure that came first.
  async function stop(failure) {
    try {
      proc.kill();
      if (!(await closesWithin(10000))) { proc.kill('SIGKILL'); await closesWithin(5000); }
      for (let left = 20; ; left--) {
        try { remove(profile, { recursive: true, force: true }); break; }
        catch (e) { if (!left) throw e; await delay(100); }
      }
    } catch (e) {
      if (!failure) throw e;
      failure.cleanupError = e;
    }
  }

  const startup = new AbortController();
  let stderr = '';
  async function connect() {
    const wsUrl = await new Promise((resolve, reject) => {
      proc.stderr.on('data', chunk => {
        stderr += chunk.toString();
        const match = stderr.match(/DevTools listening on (ws:\/\/[^\s]+)/);
        if (match) resolve(match[1]);
      });
      proc.once('error', reject);
      proc.once('close', code => reject(new Error(`Chrome exited ${code}: ${stderr}`)));
    });

    const listUrl = wsUrl.replace(/^ws:/, 'http:').replace(/\/devtools\/browser\/.*/, '/json/list');
    const listTargets = async () => (await fetch(listUrl, { signal: startup.signal })).json();
    const ws = new WebSocket(await waitForPage(listTargets, startup.signal));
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
    // Without this a crash of Chrome would leave the suite waiting, and Node would end it before its cleanup.
    ws.onclose = () => { for (const { reject } of inflight.values()) reject(new Error('Chrome closed the connection: ' + stderr)); };

    const send = (method, params = {}) => new Promise((resolve, reject) => {
      if (ws.readyState !== WebSocket.OPEN) return reject(new Error('Chrome closed the connection: ' + stderr));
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
    return { send, evalJs, exceptions, close: failure => { ws.close(); return stop(failure); } };
  }

  try {
    // A first start on a fresh CI runner has taken 15 seconds.
    return await Promise.race([
      connect(),
      delay(60000, null, { ref: false }).then(() => { throw new Error('Chrome startup timeout: ' + stderr); })
    ]);
  } catch (e) {
    startup.abort();
    await stop(e);
    throw e;
  }
}

// A start that fails reports its own cause, and leaves no process and no profile behind.
export async function checkFailedStarts() {
  // DevTools can be listening before the first page is ready. A worker cannot handle Page.enable.
  const worker = { type: 'worker', webSocketDebuggerUrl: 'ws://worker' };
  const page = { type: 'page', webSocketDebuggerUrl: 'ws://page' };
  const lists = [[], [worker], [{ type: 'page' }], [worker, page]];
  assert.equal(await waitForPage(() => lists.shift()), page.webSocketDebuggerUrl);
  const cancelled = [[], [page]];
  await assert.rejects(waitForPage(() => cancelled.shift(), AbortSignal.abort()), { name: 'AbortError' });

  const temp = mkdtempSync(path.join(tmpdir(), 'poe-launch-'));
  const profiles = () => readdirSync(temp).filter(name => name.startsWith('poe-browser-'));
  const pidFile = path.join(temp, 'pid'), lastWrite = path.join(temp, 'last-write');
  const child = script => ({ command: [process.execPath, '-e', script, '--'], temp });
  const exits = child(`console.error('no display'); process.exitCode = 7;`);
  try {
    await assert.rejects(launchChrome(exits), /Chrome exited 7: no display/);
    assert.deepEqual(profiles(), [], 'a child that has already exited');

    await assert.rejects(launchChrome({ command: [path.join(temp, 'missing')], temp }), /ENOENT/);
    assert.deepEqual(profiles(), [], 'a program that cannot start');

    // Announces its debugging port, then drops every connection and keeps running. Its helper writes once more after it ends.
    const helper = `const wait = setInterval(() => { try { process.kill(Number(process.argv[1]), 0); } catch {
      clearInterval(wait); setTimeout(() => require('node:fs').writeFileSync(${JSON.stringify(lastWrite)}, ''), 200); } }, 20);`;
    await assert.rejects(launchChrome(child(`
      require('node:fs').writeFileSync(${JSON.stringify(pidFile)}, String(process.pid));
      require('node:child_process').spawn(process.execPath, ['-e', ${JSON.stringify(helper)}, String(process.pid)], { stdio: ['ignore', 'ignore', 'inherit'] });
      require('node:net').createServer(s => s.destroy()).listen(0, '127.0.0.1', function () {
        console.error('DevTools listening on ws://127.0.0.1:' + this.address().port + '/devtools/browser/x');
      });`)), /fetch failed/);
    assert.throws(() => process.kill(Number(readFileSync(pidFile, 'utf8')), 0), { code: 'ESRCH' }, 'the child was ended');
    assert.ok(existsSync(lastWrite), 'its helper finished first');
    assert.deepEqual(profiles(), [], 'a connection that fails');

    // The first removals find new files in the profile.
    let busy = 2;
    const remove = (...args) => { if (busy-- > 0) throw new Error('ENOTEMPTY'); rmSync(...args); };
    await assert.rejects(launchChrome({ ...exits, remove }), /Chrome exited 7/);
    assert.deepEqual(profiles(), [], 'a profile that is still being written to');

    const never = () => { throw new Error('ENOTEMPTY'); };
    await assert.rejects(launchChrome({ ...exits, remove: never }), e => /Chrome exited 7/.test(e.message) && e.cleanupError.message === 'ENOTEMPTY');
  } finally {
    rmSync(temp, { recursive: true, force: true });
  }
}
