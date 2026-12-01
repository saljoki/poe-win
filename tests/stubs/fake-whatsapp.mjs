#!/usr/bin/env node
// Fake WhatsApp Agent Platform (/agent/v1) for tests. Behaves like the developer manual v1
// (2026-08-25), refusals included: 401/190 without a bearer, 400/100 for a wrong key,
// 403/131005 for anyone but the creator, 409/1752041 when a newer poll replaces one.
//
//   node fake-whatsapp.mjs <port-file> [key]      writes the chosen port to <port-file>
//
// Test hooks (not Meta's API):
//   POST /_inject  {"text":"hi","from":"user:1","timestamp":123,"type":"text"}
//   GET  /_log     {"messages":[...sent...],"statuses":[...],"polls":n}
//   POST /_fail    {"path":"/messages","status":503,"count":1}

import http from 'node:http'
import fs from 'node:fs'
import crypto from 'node:crypto'

const [portFile, KEY = 'test-key'] = process.argv.slice(2)
const CREATOR = 'user:50972923564215'
const updates = []
const sent = []
const statuses = []
const failures = new Map()
let polls = 0
let waiters = []
let pollGen = 0
let replaced = null // resolves the currently waiting poll with a 409 when a newer one arrives

// Manual §6: per-agent rolling 60 s counters per method.
const LIMITS = { updates: 15, messages: 12, statuses: 12 }
const stamps = { updates: [], messages: [], statuses: [] }
function overLimit(method) {
  const now = Date.now()
  stamps[method] = stamps[method].filter((t) => now - t < 60_000)
  if (stamps[method].length >= LIMITS[method]) return true
  stamps[method].push(now)
  return false
}

const err = (code, message) => ({ error: { message, type: 'OAuthException', code, fbtrace_id: 'FAKE' } })
const CODES = { 503: 131016, 429: 130429, 500: 2, 409: 1752041 }

function reply(res, status, body) {
  const raw = body === undefined ? '' : JSON.stringify(body)
  res.writeHead(status, raw ? { 'Content-Type': 'application/json' } : {})
  res.end(raw)
}

function auth(req, res) {
  const h = req.headers.authorization || ''
  if (!h.startsWith('Bearer ')) return reply(res, 401, err(190, 'Authentication Error')), false
  if (h.slice(7) !== KEY) return reply(res, 400, err(100, '(#100) Invalid OAuth access token')), false
  return true
}

function forced(path, res) {
  const q = failures.get(path)
  if (!q?.length) return false
  const status = q.shift()
  reply(res, status, err(CODES[status] ?? 2, 'forced'))
  return true
}

async function body(req) {
  let raw = ''
  for await (const c of req) raw += c
  return raw ? JSON.parse(raw) : {}
}

function page(offset, limit) {
  const batch = updates.slice(offset, offset + limit)
  return {
    object: 'whatsapp_agent_platform',
    entry: [{ id: '123456789', changes: [{ field: 'messages', value: {
      messaging_product: 'whatsapp',
      contacts: [{ wa_id: CREATOR, profile: { name: 'Ata' } }],
      messages: batch, statuses: [] } }] }],
    next_offset: offset + batch.length,
  }
}

const server = http.createServer(async (req, res) => {
  const url = new URL(req.url, 'http://x')
  const p = url.pathname
  try {
    if (p === '/_inject') {
      const b = await body(req)
      const m = { from: b.from || CREATOR, id: `wamid.${crypto.randomBytes(12).toString('hex')}`,
        timestamp: String(b.timestamp ?? Math.floor(Date.now() / 1000)), type: b.type || 'text' }
      if (m.type === 'text') m.text = { body: b.text ?? '' }
      else if (m.type === 'reaction') m.reaction = { message_id: 'wamid.x', emoji: '\u{1F44D}' }
      else m[m.type] = { id: crypto.randomUUID(), mime_type: 'image/jpeg', sha256: 'AA==' }
      updates.push(m)
      for (const w of waiters) w()
      waiters = []
      return reply(res, 200, { id: m.id })
    }
    if (p === '/_log') return reply(res, 200, { messages: sent, statuses, polls })
    if (p === '/_fail') {
      const b = await body(req)
      const q = failures.get(b.path) || []
      for (let i = 0; i < (b.count ?? 1); i++) q.push(b.status)
      failures.set(b.path, q)
      return reply(res, 200, { ok: true })
    }

    if (!auth(req, res)) return
    if (req.method === 'GET' && p === '/agent/v1/updates') {
      polls++
      if (forced('/updates', res)) return
      if (overLimit('updates')) return reply(res, 429, err(130429, 'Too many requests'))
      const gen = ++pollGen
      if (replaced) replaced() // a newer poll replaces the waiting one at once
      const offset = Math.max(0, Number.parseInt(url.searchParams.get('offset') ?? String(updates.length), 10) || 0)
      const rawLimit = Number.parseInt(url.searchParams.get('limit') ?? '50', 10)
      const limit = !(rawLimit > 0) ? 50 : Math.min(100, rawLimit) // manual: 0 or less becomes 50
      const timeout = Math.min(25, Math.max(0, Number.parseInt(url.searchParams.get('timeout') ?? '15', 10)))
      const deadline = Date.now() + timeout * 1000
      while (updates.length <= offset && Date.now() < deadline) {
        await new Promise((r) => {
          waiters.push(r)
          replaced = r
          setTimeout(r, Math.max(0, deadline - Date.now()))
        })
        if (gen !== pollGen) return reply(res, 409, err(1752041, 'A newer poll replaced this one'))
      }
      if (gen === pollGen) replaced = null
      if (updates.length <= offset) return reply(res, 204)
      return reply(res, 200, page(offset, limit))
    }
    if (req.method === 'POST' && p === '/agent/v1/messages') {
      if (forced('/messages', res)) return
      if (overLimit('messages')) return reply(res, 429, err(130429, 'Too many requests'))
      const b = await body(req)
      if (b.messaging_product !== 'whatsapp' || !['text', 'image', 'audio', 'video', 'document', 'sticker'].includes(b.type)) {
        return reply(res, 400, err(131009, '(#131009) Missing or malformed required fields'))
      }
      if (typeof b.to !== 'string' || !/^user:[0-9]+$/.test(b.to)) return reply(res, 400, err(131009, 'Invalid participant format'))
      if (b.to !== CREATOR) return reply(res, 403, err(131005, "(#131005) The recipient is not the agent's creator"))
      if (b.type === 'text') {
        if (typeof b.text?.body !== 'string') return reply(res, 400, err(131009, 'text is required when type=text'))
        if (b.text.body.length > 4096) return reply(res, 400, err(100, 'body'))
      }
      if (b.context && !updates.some((m) => m.id === b.context.message_id)) {
        return reply(res, 400, err(131009, '`context.message_id` is not a message id issued by this platform'))
      }
      const id = `wamid.${crypto.randomBytes(12).toString('hex')}`
      sent.push({ ...b, _id: id })
      return reply(res, 200, { messaging_product: 'whatsapp', contacts: [{ input: b.to, wa_id: b.to }], messages: [{ id }] })
    }
    if (req.method === 'POST' && p === '/agent/v1/statuses') {
      if (forced('/statuses', res)) return
      if (overLimit('statuses')) return reply(res, 429, err(130429, 'Too many requests'))
      const b = await body(req)
      const m = updates.find((u) => u.id === b.message_id)
      if (b.status !== 'read' || !m) return reply(res, 400, err(131009, 'Field "message_id" must be a wamid issued by this platform'))
      if (m.from !== CREATOR) return reply(res, 403, err(131005, "(#131005) The message was not sent by the agent's creator"))
      if (b.typing_indicator != null && b.typing_indicator?.type !== 'text') return reply(res, 400, err(131009, 'typing_indicator'))
      statuses.push(b)
      return reply(res, 200, { success: true })
    }
    reply(res, 404, err(100, 'unknown path'))
  } catch (e) {
    reply(res, 500, err(2, String(e.message)))
  }
})

server.listen(0, '127.0.0.1', () => {
  fs.writeFileSync(portFile, String(server.address().port))
})
