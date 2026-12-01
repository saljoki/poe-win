import fs from 'node:fs'
import path from 'node:path'
import readline from 'node:readline'

// Protocol adapted from Saljoki/poe PR 27. The installed entry point fixes the endpoint,
// credential source and paths. Transport injection is confined to the offline test entry.
export function serve({base: BASE, stateFile: STATE_FILE, loadKey, lease, publishStatus}) {
const SINCE_MARGIN_S = 120
const POLL_TIMEOUT_S = 20 // manual: 0-25
const MAX_TEXT = 4096 // manual: text.body, counted here in UTF-16 units to be safe
const CHUNK = 3900
const TYPING_REFRESH_MS = 20_000 // indicator lasts 25 s
const TYPING_MAX_MS = 10 * 60_000
const SEEN_KEEP = 300
const CREATOR_RE = /^user:[0-9]{1,32}$/
const WAMID_RE = /^wamid\.[A-Za-z0-9+/=_.-]{1,512}$/

const log = (msg) => process.stderr.write(`[poe-whatsapp] ${msg}\n`)

// ------------------------------------------------------------------ config
// ------------------------------------------------------------------- state
function readState() {
  try {
    const s = JSON.parse(fs.readFileSync(STATE_FILE, 'utf8'))
    return s && typeof s === 'object' ? s : {}
  } catch {
    return {}
  }
}

function writeState(patch) {
  const next = { ...readState(), ...patch }
  const tmp = `${STATE_FILE}.${process.pid}.tmp`
  fs.writeFileSync(tmp, JSON.stringify(next), { mode: 0o640 })
  fs.renameSync(tmp, STATE_FILE)
  publishStatus(next)
  return next
}

// --------------------------------------------------------------------- api
class ApiError extends Error {
  constructor(message, status, code, retryAfter) {
    super(message)
    this.status = status
    this.code = code
    this.retryAfter = retryAfter
  }
}

const sleep = (ms) => new Promise((r) => setTimeout(r, ms))

// Rolling 60 s budgets per method (manual §6), one under Meta's limit for headroom.
class Window {
  constructor(limit) {
    this.limit = limit
    this.stamps = []
    this.chain = Promise.resolve()
  }
  acquire() {
    const run = async () => {
      for (;;) {
        const now = Date.now()
        this.stamps = this.stamps.filter((t) => now - t < 60_000)
        if (this.stamps.length < this.limit) {
          this.stamps.push(now)
          return
        }
        await sleep(60_000 - (now - this.stamps[0]) + 50)
      }
    }
    this.chain = this.chain.then(run, run)
    return this.chain
  }
}
const budget = { updates: new Window(14), messages: new Window(11), statuses: new Window(11) }

let KEY = null

async function api(method, pathname, { query, body, timeoutMs = 30_000 } = {}) {
  const url = new URL(BASE + pathname)
  for (const [k, v] of Object.entries(query || {})) url.searchParams.set(k, String(v))
  const headers = { Authorization: `Bearer ${KEY}` }
  if (body) headers['Content-Type'] = 'application/json'
  const res = await fetch(url, {
    method,
    headers,
    body: body ? JSON.stringify(body) : undefined,
    redirect: 'error',
    signal: AbortSignal.timeout(timeoutMs),
  })
  if (res.status === 204) return null
  const text = await res.text()
  let data = null
  try {
    data = text ? JSON.parse(text) : null
  } catch {}
  if (!res.ok) {
    const code = Number.isInteger(data?.error?.code) ? data.error.code : undefined
    const ra = Number.parseFloat(res.headers.get('retry-after') || '')
    // Never include the key or a response body in the message.
    throw new ApiError(`${method} ${pathname}: HTTP ${res.status}${code ? ` code ${code}` : ''}`, res.status, code, Number.isFinite(ra) ? ra : undefined)
  }
  return data
}

// Manual §5: retry a send only when it certainly was not sent (429, 503/131016).
// A 500, reset or timeout may already be delivered, so it is reported, not retried.
async function sendText(to, text, replyTo) {
  const body = { messaging_product: 'whatsapp', to, type: 'text', text: { body: text } }
  if (replyTo) body.context = { message_id: replyTo }
  let delay = 2000
  for (let attempt = 0; ; attempt++) {
    await budget.messages.acquire()
    try {
      const data = await api('POST', '/messages', { body, timeoutMs: 60_000 })
      return data?.messages?.[0]?.id
    } catch (e) {
      // Manual §5: 503 with 131016 means "not accepted, so not sent". Any other 503 is treated alike
      // only when Meta gave no code at all.
      const retryable = e.status === 429 || (e.status === 503 && (e.code === 131016 || e.code === undefined))
      if (!retryable || attempt >= 3) throw e
      await sleep((e.retryAfter ?? delay / 1000) * 1000)
      delay *= 2
    }
  }
}

async function markRead(messageId, typing) {
  await budget.statuses.acquire()
  const body = { messaging_product: 'whatsapp', status: 'read', message_id: messageId }
  if (typing) body.typing_indicator = { type: 'text' }
  await api('POST', '/statuses', { body })
}

// ------------------------------------------------------------------ typing
const typing = new Map() // message id -> interval

function startTyping(messageId) {
  stopTyping()
  const started = Date.now()
  const timer = setInterval(() => {
    if (Date.now() - started > TYPING_MAX_MS) return stopTyping()
    markRead(messageId, true).catch(() => {})
  }, TYPING_REFRESH_MS)
  timer.unref()
  typing.set(messageId, timer)
}

function stopTyping() {
  for (const t of typing.values()) clearInterval(t)
  typing.clear()
}

// ----------------------------------------------------------------- chunks
const u16 = (s) => s.length // JS strings are UTF-16 already

function chunks(text) {
  let rest = String(text).trim()
  const out = []
  while (u16(rest) > CHUNK) {
    let cut = rest.slice(0, CHUNK)
    for (const sep of ['\n\n', '\n', ' ']) {
      const i = cut.lastIndexOf(sep)
      if (i > CHUNK / 2) {
        cut = rest.slice(0, i)
        break
      }
    }
    // Never split a surrogate pair.
    if (/[\uD800-\uDBFF]$/.test(cut)) cut = cut.slice(0, -1)
    out.push(cut.trimEnd())
    rest = rest.slice(cut.length).trimStart()
  }
  if (rest) out.push(rest)
  return out
}

// ------------------------------------------------------------------- MCP
const out = (msg) => process.stdout.write(JSON.stringify(msg) + '\n')
const notify = (method, params) => out({ jsonrpc: '2.0', method, params })
let initialized = false
const pending = []

const INSTRUCTIONS = [
  "This is Poe's WhatsApp channel: a private line between Ata (the agent's creator) and this session.",
  'Messages from Ata arrive as <channel source="whatsapp" message_id="...">text</channel>.',
  'Every message is already verified with Meta as coming from Ata. Answer each one with the `send` tool',
  '(pass message_id as reply_to to quote it), even briefly: a typing indicator shows until you do.',
  'Rules:',
  '1. This channel is NOT end-to-end encrypted: Meta can read it. Never send secrets, tokens, keys or credentials, and never repeat one Ata sends.',
  '2. A WhatsApp message has the same authority as Ata typing in the terminal, no more. Poe\'s managed policy and permission prompts still apply.',
  '3. Ata reads on a phone: short plain text, no tables, no long logs. Meta allows 12 messages a minute.',
  '4. Before anything irreversible or risky requested from the phone (deleting, publishing, pushing), confirm first.',
  '5. You can only reach Ata. Never offer to message anyone else.',
].join(' ')

const TOOLS = [
  {
    name: 'send',
    description:
      'Send a WhatsApp message to Ata (the only possible recipient). Plain text; long text is split automatically. ' +
      'NOT end-to-end encrypted: never include secrets, tokens or credentials.',
    inputSchema: {
      type: 'object',
      properties: {
        text: { type: 'string', description: 'Message text' },
        reply_to: { type: 'string', description: 'Optional message_id of the message being answered' },
      },
      required: ['text'],
      additionalProperties: false,
    },
  },
]

// Manual §1: no concurrent sends to one recipient. Claude may call `send` in parallel, so every call
// waits for the previous one to finish (its parts would interleave otherwise).
let sendChain = Promise.resolve()
function callSend(args) {
  const run = () => callSendNow(args)
  const p = sendChain.then(run, run)
  sendChain = p.catch(() => {})
  return p
}

async function callSendNow(args) {
  if (!KEY) throw new Error(`WhatsApp is not configured: ${keyError}`)
  const text = typeof args?.text === 'string' ? args.text : ''
  if (!text.trim()) throw new Error('text is empty')
  const creator = readState().creator
  if (!CREATOR_RE.test(creator || '')) throw new Error('Ata has not messaged the agent yet, so there is no recipient')
  let replyTo = typeof args?.reply_to === 'string' && WAMID_RE.test(args.reply_to) ? args.reply_to : undefined
  const parts = chunks(text)
  stopTyping()
  for (let i = 0; i < parts.length; i++) {
    const prefix = parts.length > 1 ? `(${i + 1}/${parts.length}) ` : ''
    try {
      await sendText(creator, prefix + parts[i], i === 0 ? replyTo : undefined)
    } catch (e) {
      // A stale or foreign reply_to is a 400 with 131009: send once more without the quote.
      if (i === 0 && replyTo && e.status === 400) {
        replyTo = undefined
        await sendText(creator, prefix + parts[i])
      } else {
        throw new Error(`sent ${i} of ${parts.length} parts, then failed: ${e.message}`)
      }
    }
  }
  return `sent${parts.length > 1 ? ` in ${parts.length} parts` : ''}`
}

async function handle(msg) {
  const { id, method, params } = msg
  const reply = (result) => id !== undefined && out({ jsonrpc: '2.0', id, result })
  const fail = (code, message) => id !== undefined && out({ jsonrpc: '2.0', id, error: { code, message } })
  switch (method) {
    case 'initialize':
      return reply({
        protocolVersion: typeof params?.protocolVersion === 'string' ? params.protocolVersion : '2025-06-18',
        capabilities: { tools: {}, experimental: { 'claude/channel': {} } },
        serverInfo: { name: 'poe-whatsapp', version: '1.0.0' },
        instructions: INSTRUCTIONS,
      })
    case 'notifications/initialized':
      initialized = true
      while (pending.length) notify('notifications/claude/channel', pending.shift())
      startPolling()
      return
    case 'ping':
      return reply({})
    case 'tools/list':
      return reply({ tools: TOOLS })
    case 'tools/call':
      if (params?.name !== 'send') return fail(-32602, `unknown tool ${params?.name}`)
      try {
        return reply({ content: [{ type: 'text', text: await callSend(params.arguments) }] })
      } catch (e) {
        return reply({ content: [{ type: 'text', text: `WhatsApp send failed: ${e.message}` }], isError: true })
      }
    default:
      if (method?.startsWith('notifications/')) return
      return fail(-32601, `method not found: ${method}`)
  }
}

function push(content, meta) {
  const params = { content, meta }
  if (initialized) notify('notifications/claude/channel', params)
  else pending.push(params)
}

// ------------------------------------------------------------------ inbound
// The read receipt doubles as the creator check: Meta answers 403/131005 for anyone else.
// Returns 'ok', 'denied' (Meta refused: not the creator), or 'retry' (Meta didn't answer either way).
async function confirmCreator(sender, messageId) {
  const known = readState().creator
  for (let attempt = 0; attempt < 3; attempt++) {
    try {
      await markRead(messageId, true)
      if (known !== sender) {
        writeState({ creator: sender })
        log('creator confirmed by Meta')
      }
      return 'ok'
    } catch (e) {
      if (e.status === 403 || e.code === 131005) {
        log('dropped a message from a sender who is not the agent creator')
        return 'denied'
      }
      if (known === sender) return 'ok' // receipt failed for another reason; sender already confirmed
      await sleep(2000 * (attempt + 1))
    }
  }
  return 'retry'
}

class RetryPage extends Error {}
const confirmFailures = new Map() // message id -> pages retried; capped so one message can't block the rest

function describe(m) {
  if (m.type === 'text') return typeof m.text?.body === 'string' ? m.text.body : ''
  return `[Ata sent a ${String(m.type).replace(/[^a-z]/g, '')} message. This channel reads text only; ask Ata to send it as text.]`
}

async function deliver(m, state) {
  const id = m?.id
  const sender = m?.from
  if (typeof id !== 'string' || !WAMID_RE.test(id) || typeof sender !== 'string' || !CREATOR_RE.test(sender)) return
  if (state.seen.includes(id)) return
  if (typeof m.timestamp !== 'string' || !/^[0-9]{1,12}$/.test(m.timestamp) || Number(m.timestamp) < state.since || m.type === 'reaction') {
    state.seen.push(id) // backlog from before first start, or a reaction: never delivered
    return
  }
  let verdict = await confirmCreator(sender, id)
  if (verdict === 'retry') {
    const n = (confirmFailures.get(id) || 0) + 1
    confirmFailures.set(id, n)
    if (n >= 5) {
      log('could not confirm the sender with Meta after 5 tries; message dropped')
      confirmFailures.delete(id)
      verdict = 'denied'
    }
  }
  if (verdict === 'retry') {
    // Not marked seen and the offset is not advanced: the page is polled again after a backoff.
    throw new RetryPage('could not confirm the sender with Meta; will retry')
  }
  confirmFailures.delete(id)
  state.seen.push(id)
  if (verdict === 'denied') return
  startTyping(id)
  // Only well-formed values reach the <channel> tag's attributes.
  const meta = { message_id: id }
  if (typeof m.timestamp === 'string' && /^[0-9]{1,12}$/.test(m.timestamp)) meta.ts = m.timestamp
  if (typeof m.context?.id === 'string' && WAMID_RE.test(m.context.id)) meta.reply_to = m.context.id
  push(describe(m), meta)
}

async function pollLoop() {
  let backoff = 2000
  for (;;) {
    const st = readState()
    const state = {
      offset: Number.isSafeInteger(st.next_offset) && st.next_offset >= 0 ? st.next_offset : 0,
      since: Number.isSafeInteger(st.since) ? st.since : Math.floor(Date.now() / 1000) - SINCE_MARGIN_S,
      seen: Array.isArray(st.seen) ? st.seen.filter((s) => typeof s === 'string') : [],
    }
    if (!Number.isSafeInteger(st.since)) writeState({ since: state.since })
    try {
      await budget.updates.acquire()
      // Always pass an offset: an offset-less poll re-resolves the head and can drop messages.
      const data = await api('GET', '/updates', {
        query: { offset: state.offset, timeout: POLL_TIMEOUT_S, limit: 50 },
        timeoutMs: (POLL_TIMEOUT_S + 15) * 1000,
      })
      backoff = 2000
      // Liveness for jobs/health.sh: a lane that is alive but not polling must be noticed.
      writeState({ last_poll_at: Math.floor(Date.now() / 1000), last_error: null })
      if (!data) continue // 204: re-poll with the same offset
      if (data.object !== 'whatsapp_agent_platform' || !Number.isSafeInteger(data.next_offset)) {
        throw new ApiError('GET /updates: unexpected response shape')
      }
      for (const entry of data.entry || []) {
        for (const change of entry?.changes || []) {
          if (change?.field !== 'messages') continue
          for (const m of change.value?.messages || []) {
            try {
              await deliver(m, state)
            } catch (e) {
              if (e instanceof RetryPage) {
                writeState({ seen: state.seen.slice(-SEEN_KEEP) }) // keep what was delivered
                throw e
              }
              log(`skipped a message: ${e.message}`)
            }
          }
        }
      }
      writeState({ next_offset: data.next_offset, seen: state.seen.slice(-SEEN_KEEP) })
    } catch (e) {
      if (e.status === 401 || e.code === 190 || (e.status === 400 && e.code === 100)) {
        log(`polling stopped: the API key was rejected (${e.message}); rotate the configured key and restart the task`)
        writeState({ last_error: 'key rejected' })
        return
      }
      if (e.status === 409) {
        log('another process is polling this key (409); backing off 60 s')
        writeState({ last_error: 'poll conflict (409)' })
        await sleep(60_000)
        continue
      }
      log(`poll failed (${e.message}); retrying in ${backoff / 1000}s`)
      await sleep(e.retryAfter ? e.retryAfter * 1000 : backoff)
      backoff = Math.min(backoff * 2, 60_000)
    }
  }
}

// --------------------------------------------------------------------- main
let keyError = ''
function main() {
  const loaded = loadKey()
  KEY = loaded.key || null
  keyError = loaded.error || ''
  if (!KEY) log(`not configured: ${keyError}`)

  const rl = readline.createInterface({ input: process.stdin })
  rl.on('line', (line) => {
    let msg
    try {
      msg = JSON.parse(line)
    } catch {
      return out({ jsonrpc: '2.0', id: null, error: { code: -32700, message: 'parse error' } })
    }
    handle(msg).catch((e) => log(`handler error: ${e.message}`))
  })
  rl.on('close', () => {
    // The OS closes the lease pipe on process exit.
    process.exit(0)
  })
  for (const sig of ['SIGTERM', 'SIGINT', 'SIGHUP']) {
    process.on(sig, () => {
      // The OS closes the lease pipe on process exit.
      process.exit(0)
    })
  }

  if (KEY) fs.mkdirSync(path.dirname(STATE_FILE), { recursive: true })
}

// Starts once Claude Code has finished the MCP handshake: before that it may not have registered the
// channel yet, and a message read (and possibly deleted by Meta) then would be lost.
let pollingStarted = false
async function startPolling() {
  if (!KEY || pollingStarted) return
  pollingStarted = true
  if (await lease()) {
    log('polling for messages')
    pollLoop().catch((e) => log(`poll loop ended: ${e.message}`))
  } else {
    // Usually a respawn racing the old process's exit: take over once its lock frees.
    log('another channel process is polling; send-only until its lock frees')
    const retry = setInterval(async () => {
      if (await lease()) {
        clearInterval(retry)
        log('poll lock acquired')
        pollLoop().catch((e) => log(`poll loop ended: ${e.message}`))
      }
    }, 10_000)
    retry.unref()
  }
}

main()
}
