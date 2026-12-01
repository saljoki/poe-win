// Tests for lib/whatsapp-channel.mjs against tests/stubs/fake-whatsapp.mjs. Spec §9.1.
// Run: node --test --test-concurrency=1 tests/whatsapp.test.mjs
import { test, before, after, beforeEach, afterEach } from 'node:test'
import assert from 'node:assert/strict'
import { spawn } from 'node:child_process'
import fs from 'node:fs'
import os from 'node:os'
import path from 'node:path'
import readline from 'node:readline'

const ROOT = path.resolve(import.meta.dirname, '..')
const CHANNEL = path.join(ROOT, 'tests/stubs/whatsapp-client.mjs')
const FAKE = path.join(ROOT, 'tests/stubs/fake-whatsapp.mjs')
const CREATOR = 'user:50972923564215'
const sleep = (ms) => new Promise((r) => setTimeout(r, ms))

let fake, base, tmp
const clients = []

async function startFake(key = 'test-key') {
  const portFile = path.join(tmp, `port-${Date.now()}`)
  const proc = spawn(process.execPath, [FAKE, portFile, key], { stdio: 'ignore' })
  for (let i = 0; i < 100 && !fs.existsSync(portFile); i++) await sleep(50)
  await sleep(50)
  return { proc, url: `http://127.0.0.1:${fs.readFileSync(portFile, 'utf8')}` }
}

async function hook(method, p, body) {
  const res = await fetch(base + p, { method, body: body ? JSON.stringify(body) : undefined })
  return res.json()
}

function makeHome(name, { key = 'test-key', mode = 0o640 } = {}) {
  const home = path.join(tmp, name)
  const conf = path.join(home, 'etc')
  fs.mkdirSync(path.join(home, 'state'), { recursive: true })
  fs.mkdirSync(conf, { recursive: true })
  if (key !== null) {
    fs.writeFileSync(path.join(conf, 'whatsapp.env'), `WHATSAPP_AGENT_API_KEY=${key}\n`)
    fs.chmodSync(path.join(conf, 'whatsapp.env'), mode)
  }
  return { home, conf }
}

class Client {
  constructor({ home, conf }, extraEnv = {}) {
    this.home = home
    this.stderr = ''
    this.channel = []
    this.waiters = new Map()
    this.nextId = 1
    this.proc = spawn(process.execPath, [CHANNEL], {
      env: { PATH:process.env.PATH, HOME:home, DOTNET_CLI_HOME:home, DOTNET_NOLOGO:'1', DOTNET_CLI_TELEMETRY_OPTOUT:'1', POE_HOME: home, POE_CONF_DIR: conf, POE_LOCK_DIR: path.join(home, 'state'), POE_WA_BASE_URL: `${base}/agent/v1`, ...extraEnv },
      stdio: ['pipe', 'pipe', 'pipe'],
    })
    this.proc.on('exit', () => {
      for (const waiter of this.waiters.values()) waiter.reject(new Error('Channel exited: ' + this.stderr))
      this.waiters.clear()
    })
    clients.push(this)
    this.proc.stderr.on('data', (d) => { this.stderr += d })
    readline.createInterface({ input: this.proc.stdout }).on('line', (line) => {
      const msg = JSON.parse(line)
      if (msg.method === 'notifications/claude/channel') this.channel.push(msg.params)
      else if (msg.id !== undefined && this.waiters.has(msg.id)) {
        this.waiters.get(msg.id).resolve(msg)
        this.waiters.delete(msg.id)
      }
    })
  }
  request(method, params) {
    const id = this.nextId++
    return new Promise((resolve,reject) => {
      const timer = setTimeout(() => { this.waiters.delete(id); reject(new Error('Timeout waiting for '+method+': '+this.stderr)) }, 20000)
      this.waiters.set(id, {
        resolve(value) {clearTimeout(timer);resolve(value)},
        reject(error) {clearTimeout(timer);reject(error)}
      })
      this.proc.stdin.write(JSON.stringify({ jsonrpc: '2.0', id, method, params })+'\n')
    })
  }
  async init() {
    const r = await this.request('initialize', { protocolVersion: '2025-06-18', capabilities: {}, clientInfo: { name: 't', version: '1' } })
    this.proc.stdin.write(JSON.stringify({ jsonrpc: '2.0', method: 'notifications/initialized' }) + '\n')
    return r
  }
  send(args) { return this.request('tools/call', { name: 'send', arguments: args }) }
  state() { try { return JSON.parse(fs.readFileSync(path.join(this.home, 'state/whatsapp.json'), 'utf8')) } catch { return {} } }
  async stop() {
    if (this.proc.exitCode !== null || this.proc.signalCode !== null) return
    const done = new Promise((r) => this.proc.once('exit', r))
    this.proc.kill('SIGTERM')
    await done
  }
}

async function until(pred, ms = 8000) {
  const end = Date.now() + ms
  while (Date.now() < end) {
    if (await pred()) return true
    await sleep(100)
  }
  return false
}

before(() => {
  tmp = fs.mkdtempSync(path.join(os.tmpdir(), 'poe-wa-'))
})
// A fresh fake Meta per test, and every channel process killed even when an assertion failed.
beforeEach(async () => {
  ;({ proc: fake, url: base } = await startFake())
})
afterEach(async () => {
  await Promise.all(clients.splice(0).map((c) => c.stop()))
  fake?.kill()
})
after(() => {
  fs.rmSync(tmp, { recursive: true, force: true })
})

test('end to end: handshake, creator check, backlog, delivery, send, restart', async () => {
  // Backlog sent before the channel ever ran must not reach Claude.
  await hook('POST', '/_inject', { text: 'old backlog', timestamp: Math.floor(Date.now() / 1000) - 3600 })
  const h = makeHome('main')
  let c = new Client(h)
  const init = await c.init()
  assert.ok(init.result.capabilities.experimental['claude/channel'], 'advertises the channel capability')
  assert.match(init.result.instructions, /NOT end-to-end encrypted/)
  const tools = await c.request('tools/list', {})
  assert.deepEqual(tools.result.tools.map((t) => t.name), ['send'])

  const early = await c.send({ text: 'hi' })
  assert.equal(early.result.isError, true, 'no recipient before Ata writes')
  assert.match(early.result.content[0].text, /no recipient/)

  await sleep(500)
  const { id } = await hook('POST', '/_inject', { text: 'hello poe' })
  assert.ok(await until(() => c.channel.some((p) => p.content === 'hello poe')), c.stderr)
  assert.ok(!c.channel.some((p) => p.content === 'old backlog'), 'backlog skipped')
  const delivered = c.channel.find((p) => p.content === 'hello poe')
  assert.equal(delivered.meta.message_id, id)
  assert.equal(c.state().creator, CREATOR, 'creator saved after Meta accepted the receipt')
  const log = await hook('GET', '/_log')
  assert.ok(log.statuses.some((s) => s.message_id === id && s.typing_indicator?.type === 'text'), 'read receipt with typing')

  const sent = await c.send({ text: 'hi Ata', reply_to: id })
  assert.equal(sent.result.isError, undefined, JSON.stringify(sent))
  const last = (await hook('GET', '/_log')).messages.at(-1)
  assert.equal(last.to, CREATOR)
  assert.equal(last.text.body, 'hi Ata')
  assert.equal(last.context.message_id, id)

  // Restart with the offset rewound to 0: only the seen list can stop a redelivery.
  await c.stop()
  const st = c.state()
  assert.ok(st.last_poll_at > 0, 'liveness stamp written')
  fs.writeFileSync(path.join(h.home, 'state/whatsapp.json'), JSON.stringify({ ...st, next_offset: 0 }))
  c = new Client(h)
  await c.init()
  await sleep(1500)
  assert.equal(c.channel.length, 0, 'restart redelivers nothing')
  await hook('POST', '/_inject', { text: 'after restart' })
  assert.ok(await until(() => c.channel.some((p) => p.content === 'after restart')), c.stderr)
  await c.stop()
})

test('drops senders that are not the creator, ignores reactions, flags media', async () => {
  const c = new Client(makeHome('filters'))
  await c.init()
  await sleep(500)
  await hook('POST', '/_inject', { text: 'intruder', from: 'user:111' })
  await hook('POST', '/_inject', { type: 'reaction' })
  await hook('POST', '/_inject', { type: 'image' })
  assert.ok(await until(() => c.channel.some((p) => /reads text only/.test(p.content))), c.stderr)
  await sleep(500)
  assert.ok(!c.channel.some((p) => p.content === 'intruder'), 'non-creator dropped')
  assert.equal(c.channel.length, 1, 'reaction not delivered')
  assert.match(c.stderr, /not the agent creator/)
  assert.equal(c.state().creator, CREATOR)
  await c.stop()
})

test('malformed timestamp never reaches the chat or proves a sender', async () => {
  const c = new Client(makeHome('badtime'))
  await c.init()
  await hook('POST','/_inject',{text:'badtime',timestamp:'9876543210x'})
  await hook('POST','/_inject',{text:'barrier'})
  assert.ok(await until(()=>c.channel.some(x=>x.content==='barrier')))
  assert.ok(!c.channel.some(x=>x.content==='badtime'))
})

test('send: chunking, 503 retry, stale quote, never past 4096', async () => {
  const c = new Client(makeHome('send'))
  await c.init()
  await sleep(300)
  await hook('POST', '/_inject', { text: 'ping' })
  assert.ok(await until(() => c.channel.length === 1), c.stderr)

  const before = (await hook('GET', '/_log')).messages.length
  const long = 'word '.repeat(2400).trim() // ~12k chars
  const r = await c.send({ text: long })
  assert.match(r.result.content[0].text, /in 4 parts/)
  const parts = (await hook('GET', '/_log')).messages.slice(before)
  assert.equal(parts.length, 4)
  assert.ok(parts.every((m) => m.text.body.length <= 4096))
  assert.match(parts[0].text.body, /^\(1\/4\) /)

  await hook('POST', '/_fail', { path: '/messages', status: 503, count: 1 })
  const retried = await c.send({ text: 'after 503' })
  assert.equal(retried.result.isError, undefined, JSON.stringify(retried))

  const stale = await c.send({ text: 'quote gone', reply_to: 'wamid.doesnotexist' })
  assert.equal(stale.result.isError, undefined, 'resent without the quote')
  assert.equal((await hook('GET', '/_log')).messages.at(-1).context, undefined)

  await hook('POST', '/_fail', { path: '/messages', status: 500, count: 1 })
  const ambiguous = await c.send({ text: 'maybe sent' })
  assert.equal(ambiguous.result.isError, true, 'a 500 is reported, never retried')
  await c.stop()
})

test('one poller per key: a second process stays send-only', async () => {
  const h = makeHome('lock')
  const a = new Client(h)
  await a.init()
  await sleep(500)
  const b = new Client(h)
  await b.init()
  assert.ok(await until(() => /send-only/.test(b.stderr)), b.stderr)
  await a.stop()
  assert.ok(await until(() => /poll lock acquired/.test(b.stderr), 15000), b.stderr)
  await b.stop()
})

test('configuration refusals', async () => {
  const open = new Client(makeHome('perm', { mode: 0o644 }))
  await open.init()
  assert.ok(await until(() => /readable by others/.test(open.stderr)), open.stderr)
  assert.match((await open.send({ text: 'x' })).result.content[0].text, /not configured/)
  await open.stop()

  const placeholder = new Client(makeHome('placeholder', { key: 'replace-me' }))
  await placeholder.init()
  assert.ok(await until(() => /no WHATSAPP_AGENT_API_KEY/.test(placeholder.stderr)), placeholder.stderr)
  await placeholder.stop()

  const wrong = new Client(makeHome('wrongkey', { key: 'wrong' }))
  await wrong.init()
  assert.ok(await until(() => /key was rejected/.test(wrong.stderr)), wrong.stderr)
  await wrong.stop()

  // Under systemd a non-Meta base URL would receive the key: refused.
  const sd = new Client(makeHome('systemd'), { INVOCATION_ID: 'abc' })
  const code = await new Promise((r) => sd.proc.once('exit', r))
  assert.equal(code, 2)
  assert.match(sd.stderr, /refusing base URL/)
})

test('a receipt Meta does not answer delays the first message, never loses it', async () => {
  const c = new Client(makeHome('transient'))
  await c.init()
  await sleep(300)
  await hook('POST', '/_fail', { path: '/statuses', status: 503, count: 3 })
  await hook('POST', '/_inject', { text: 'first ever' })
  assert.ok(await until(() => c.channel.some((p) => p.content === 'first ever'), 30000), c.stderr)
  assert.equal(c.channel.length, 1, 'delivered exactly once')
})

test('a planted lock (pid 1, or garbage) does not keep the channel send-only', async () => {
  for (const planted of ['1', 'not-a-pid']) {
    const h = makeHome(`lock-${planted}`)
    fs.writeFileSync(path.join(h.home, 'state/whatsapp-poll.lock'), planted)
    const c = new Client(h)
    await c.init()
    assert.ok(await until(() => /polling for messages/.test(c.stderr)), `${planted}: ${c.stderr}`)
    await c.stop()
  }
})

test('does not poll before the MCP handshake completes', async () => {
  const c = new Client(makeHome('handshake'))
  await sleep(300)
  await hook('POST', '/_inject', { text: 'early' })
  await sleep(1500)
  assert.equal((await hook('GET', '/_log')).statuses.length, 0, 'nothing marked read before initialize')
  await c.init()
  assert.ok(await until(() => c.channel.some((p) => p.content === 'early')), c.stderr)
})

test('parallel sends never interleave; chunks never split a surrogate pair', async () => {
  const c = new Client(makeHome('serial'))
  await c.init()
  await sleep(300)
  await hook('POST', '/_inject', { text: 'go' })
  assert.ok(await until(() => c.channel.length === 1), c.stderr)
  const a = 'A'.repeat(4000) + ' ' + 'A'.repeat(3000)
  const b = 'B'.repeat(4000) + ' ' + 'B'.repeat(3000)
  await Promise.all([c.send({ text: a }), c.send({ text: b })])
  const bodies = (await hook('GET', '/_log')).messages.map((m) => m.text.body)
  const order = bodies.map((t) => t.replace(/^\(\d\/\d\) /, '')[0]).join('')
  assert.match(order, /^(A+B+|B+A+)$/, `interleaved: ${order}`)

  const emoji = 'a' + '\u{1F600}'.repeat(2500) // a cut at 3900 units lands inside a pair
  const r = await c.send({ text: emoji })
  assert.equal(r.result.isError, undefined, JSON.stringify(r))
  const last = (await hook('GET', '/_log')).messages.slice(-2).map((m) => m.text.body.replace(/^\(\d\/\d\) /, ''))
  assert.equal(last.join(''), emoji, 'reassembles exactly')
  for (const part of last) assert.equal(Buffer.from(part, 'utf8').toString('utf8'), part, 'no lone surrogate')
})

test('a second poller on the key is reported as a conflict', async () => {
  const h = makeHome('conflict')
  const c = new Client(h)
  await c.init()
  await sleep(800)
  // Someone else polls with the same key: Meta replaces the channel's poll with a 409.
  await fetch(`${base}/agent/v1/updates?offset=0&timeout=1`, { headers: { Authorization: 'Bearer test-key' } })
  assert.ok(await until(() => c.state().last_error === 'poll conflict (409)'), c.stderr)
})
