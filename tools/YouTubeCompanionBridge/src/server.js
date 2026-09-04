'use strict'

const crypto = require('node:crypto')
const fs = require('node:fs')
const http = require('node:http')
const path = require('node:path')
const { normalizePlayback } = require('./validation')

const host = '127.0.0.1'
const port = parsePort(process.env.YOUTUBE_COMPANION_BRIDGE_PORT || '31879')
const toolRoot = path.resolve(__dirname, '..')
const projectRoot = path.resolve(toolRoot, '..', '..')
const runtimeRoot = path.join(projectRoot, '.runtime', 'youtube-companion')
const controlPath = path.join(runtimeRoot, 'control.json')
const token = crypto.randomBytes(32).toString('base64url')
const pairingCode = crypto.randomInt(100000, 1000000).toString()
const startedAt = new Date().toISOString()
let playback = null
let playbackUpdatedAt = 0
let revision = 0
let shuttingDown = false
fs.mkdirSync(runtimeRoot, { recursive: true })

const server = http.createServer(async (request, response) => {
  setSecurityHeaders(response)
  try {
    const url = new URL(request.url, `http://${host}:${port}`)
    if (request.method === 'OPTIONS' && url.pathname.startsWith('/api/')) return handlePreflight(request, response)
    if (request.method === 'GET' && url.pathname === '/health') {
      return sendJson(response, 200, { ok: true, service: 'firefly-youtube-companion-bridge' })
    }
    if (request.method === 'GET' && url.pathname === '/') {
      const template = fs.readFileSync(path.join(toolRoot, 'public', 'index.html'), 'utf8')
      return send(response, 200, 'text/html; charset=utf-8', template
        .replaceAll('__PAIRING_CODE__', pairingCode)
        .replaceAll('__BRIDGE_TOKEN__', token)
        .replaceAll('__EXTENSION_PATH__', escapeHtml(path.join(toolRoot, 'extension'))))
    }
    if (request.method === 'POST' && url.pathname === '/api/pair') {
      allowExtensionOrigin(request, response)
      const body = await readJson(request)
      if (String(body.code || '').trim() !== pairingCode) return sendJson(response, 403, { ok: false, error: '配对码不正确。' })
      return sendJson(response, 200, { ok: true, baseUrl: `http://${host}:${port}/`, token })
    }
    if (request.method === 'POST' && url.pathname === '/api/playback') {
      allowExtensionOrigin(request, response)
      requireToken(request)
      playback = normalizePlayback(await readJson(request))
      playbackUpdatedAt = Date.now()
      revision++
      return sendJson(response, 200, { ok: true, revision })
    }
    if (url.pathname.startsWith('/api/')) {
      requireToken(request)
      if (request.method === 'GET' && url.pathname === '/api/state') {
        return sendJson(response, 200, {
          ok: true,
          state: {
            revision,
            startedAt,
            browserConnected: Boolean(playback && Date.now() - playbackUpdatedAt <= 5000),
            playback
          }
        })
      }
      if (request.method === 'POST' && url.pathname === '/api/shutdown') {
        sendJson(response, 202, { ok: true })
        setTimeout(() => shutdown('ui_shutdown'), 20)
        return
      }
    }
    sendJson(response, 404, { ok: false, error: 'Not found.' })
  } catch (error) {
    sendJson(response, error.statusCode || 400, { ok: false, error: safeError(error) })
  }
})

server.listen(port, host, () => {
  fs.writeFileSync(controlPath, JSON.stringify({
    baseUrl: `http://${host}:${port}/`, token, processId: process.pid, startedAt
  }, null, 2), { encoding: 'utf8', mode: 0o600 })
  process.stdout.write(`Firefly YouTube Companion Bridge ready at http://${host}:${port}/\n`)
})

process.on('SIGINT', () => shutdown('SIGINT'))
process.on('SIGTERM', () => shutdown('SIGTERM'))

function parsePort (value) {
  const parsed = Number(value)
  if (!Number.isInteger(parsed) || parsed < 1024 || parsed > 65535) throw new Error('Invalid bridge port.')
  return parsed
}

function requireToken (request) {
  const supplied = request.headers['x-youtube-companion-token']
  if (typeof supplied !== 'string' || !constantTimeEquals(supplied, token)) {
    const error = new Error('Unauthorized local request.')
    error.statusCode = 403
    throw error
  }
}

function constantTimeEquals (left, right) {
  const a = Buffer.from(left)
  const b = Buffer.from(right)
  return a.length === b.length && crypto.timingSafeEqual(a, b)
}

function allowExtensionOrigin (request, response) {
  const origin = String(request.headers.origin || '')
  if (!/^chrome-extension:\/\/[a-p]{32}$/i.test(origin)) {
    const error = new Error('Only the installed browser extension may update playback state.')
    error.statusCode = 403
    throw error
  }
  response.setHeader('Access-Control-Allow-Origin', origin)
  response.setHeader('Vary', 'Origin')
}

function handlePreflight (request, response) {
  allowExtensionOrigin(request, response)
  response.setHeader('Access-Control-Allow-Methods', 'POST, OPTIONS')
  response.setHeader('Access-Control-Allow-Headers', 'Content-Type, X-YouTube-Companion-Token')
  response.writeHead(204)
  response.end()
}

async function readJson (request) {
  const chunks = []
  let size = 0
  for await (const chunk of request) {
    size += chunk.length
    if (size > 32768) throw Object.assign(new Error('Request body is too large.'), { statusCode: 413 })
    chunks.push(chunk)
  }
  try { return JSON.parse(Buffer.concat(chunks).toString('utf8') || '{}') } catch { throw new Error('请求内容不是有效 JSON。') }
}

function setSecurityHeaders (response) {
  response.setHeader('Cache-Control', 'no-store')
  response.setHeader('Content-Security-Policy', "default-src 'self'; style-src 'self' 'unsafe-inline'; script-src 'self' 'unsafe-inline'; frame-ancestors 'none'")
  response.setHeader('X-Content-Type-Options', 'nosniff')
}

function sendJson (response, status, value) { send(response, status, 'application/json; charset=utf-8', JSON.stringify(value)) }
function send (response, status, contentType, body) {
  response.writeHead(status, { 'Content-Type': contentType, 'Content-Length': Buffer.byteLength(body) })
  response.end(body)
}
function safeError (error) { return String(error?.message || error || 'Unknown error').slice(0, 500) }
function escapeHtml (value) {
  return String(value)
    .replaceAll('&', '&amp;')
    .replaceAll('<', '&lt;')
    .replaceAll('>', '&gt;')
    .replaceAll('"', '&quot;')
    .replaceAll("'", '&#39;')
}

function shutdown (reason) {
  if (shuttingDown) return
  shuttingDown = true
  process.stdout.write(`Stopping YouTube Companion Bridge (${reason}).\n`)
  try { fs.rmSync(controlPath, { force: true }) } catch {}
  server.close(() => process.exit(0))
  setTimeout(() => process.exit(0), 1500).unref()
}
