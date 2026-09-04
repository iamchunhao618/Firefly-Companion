'use strict'

const crypto = require('node:crypto')
const fs = require('node:fs')
const http = require('node:http')
const path = require('node:path')
const mineflayer = require('mineflayer')
const pathfinderModule = require('mineflayer-pathfinder')
const toolPlugin = require('mineflayer-tool').plugin
const collectBlockPlugin = require('mineflayer-collectblock').plugin
const armorManagerPlugin = require('mineflayer-armor-manager')
const pvpPlugin = require('mineflayer-pvp').plugin
const { MinecraftAgentController } = require('./agent-controller')
const { LocalSkinManager } = require('./skin-manager')

const host = '127.0.0.1'
const port = parsePort(process.env.MINECRAFT_AGENT_BRIDGE_PORT || '31877')
const toolRoot = path.resolve(__dirname, '..')
const projectRoot = path.resolve(toolRoot, '..', '..')
const runtimeRoot = path.join(projectRoot, '.runtime', 'minecraft-agent-bridge')
const profilesFolder = path.join(runtimeRoot, 'profiles')
const controlFilePath = path.join(runtimeRoot, 'control.json')
const token = crypto.randomBytes(32).toString('base64url')
fs.mkdirSync(profilesFolder, { recursive: true })
const skinManager = new LocalSkinManager({ runtimeRoot })

const controller = new MinecraftAgentController({
  createBot: options => mineflayer.createBot(options),
  pathfinderPlugin: pathfinderModule.pathfinder,
  toolPlugin,
  collectBlockPlugin,
  armorManagerPlugin,
  pvpPlugin,
  Movements: pathfinderModule.Movements,
  goals: pathfinderModule.goals,
  profilesFolder
})

const server = http.createServer(async (request, response) => {
  setSecurityHeaders(response)
  try {
    const url = new URL(request.url, `http://${host}:${port}`)
    if (request.method === 'GET' && url.pathname === '/health') {
      return sendJson(response, 200, { ok: true, service: 'firefly-minecraft-agent-bridge' })
    }
    if (request.method === 'GET' && url.pathname === '/') {
      const template = fs.readFileSync(path.join(toolRoot, 'public', 'index.html'), 'utf8')
      const html = template.replace('__BRIDGE_TOKEN__', escapeScriptString(token))
      return send(response, 200, 'text/html; charset=utf-8', html)
    }
    if (url.pathname.startsWith('/api/')) {
      requireToken(request)
      if (request.method === 'GET' && url.pathname === '/api/state') {
        return sendJson(response, 200, { ok: true, state: controller.getState() })
      }
      if (request.method === 'POST' && url.pathname === '/api/connect') {
        const state = await controller.connect(await readJson(request))
        return sendJson(response, 202, { ok: true, state })
      }
      if (request.method === 'POST' && url.pathname === '/api/disconnect') {
        const state = await controller.disconnect()
        return sendJson(response, 200, { ok: true, state })
      }
      if (request.method === 'POST' && url.pathname === '/api/action') {
        const state = await controller.performAction(await readJson(request))
        return sendJson(response, 200, { ok: true, state })
      }
      if (request.method === 'GET' && url.pathname === '/api/skin/status') {
        return sendJson(response, 200, { ok: true, skin: skinManager.status(url.searchParams.get('username')) })
      }
      if (request.method === 'POST' && url.pathname === '/api/skin') {
        const skin = skinManager.apply(await readJson(request, 256 * 1024))
        return sendJson(response, 200, { ok: true, skin })
      }
      if (request.method === 'POST' && url.pathname === '/api/shutdown') {
        sendJson(response, 202, { ok: true })
        setTimeout(() => gracefulShutdown('ui_shutdown'), 20)
        return
      }
    }
    sendJson(response, 404, { ok: false, error: 'Not found.' })
  } catch (error) {
    const status = error?.statusCode || 400
    sendJson(response, status, { ok: false, error: safeError(error) })
  }
})

server.listen(port, host, () => {
  fs.writeFileSync(controlFilePath, JSON.stringify({
    baseUrl: `http://${host}:${port}/`,
    token,
    processId: process.pid,
    startedAt: new Date().toISOString()
  }, null, 2), { encoding: 'utf8', mode: 0o600 })
  process.stdout.write(`Firefly Minecraft Agent Bridge ready at http://${host}:${port}/\n`)
})

server.on('error', error => {
  process.stderr.write(`Bridge server error: ${safeError(error)}\n`)
  process.exitCode = 1
})

process.on('SIGINT', () => gracefulShutdown('SIGINT'))
process.on('SIGTERM', () => gracefulShutdown('SIGTERM'))

let shuttingDown = false
async function gracefulShutdown (reason) {
  if (shuttingDown) return
  shuttingDown = true
  process.stdout.write(`Stopping Minecraft Agent Bridge (${reason}).\n`)
  try { await controller.shutdown() } catch {}
  try { fs.rmSync(controlFilePath, { force: true }) } catch {}
  server.close(() => process.exit(0))
  setTimeout(() => process.exit(0), 1500).unref()
}

function requireToken (request) {
  const supplied = request.headers['x-bridge-token']
  if (typeof supplied !== 'string' || !constantTimeEquals(supplied, token)) {
    const error = new Error('Unauthorized local request.')
    error.statusCode = 403
    throw error
  }
}

function constantTimeEquals (left, right) {
  const leftBytes = Buffer.from(left)
  const rightBytes = Buffer.from(right)
  return leftBytes.length === rightBytes.length && crypto.timingSafeEqual(leftBytes, rightBytes)
}

async function readJson (request, maximumBytes = 32768) {
  const chunks = []
  let size = 0
  for await (const chunk of request) {
    size += chunk.length
    if (size > maximumBytes) {
      const error = new Error('Request body is too large.')
      error.statusCode = 413
      throw error
    }
    chunks.push(chunk)
  }
  if (chunks.length === 0) return {}
  try { return JSON.parse(Buffer.concat(chunks).toString('utf8')) } catch { throw new Error('请求内容不是有效 JSON。') }
}

function setSecurityHeaders (response) {
  response.setHeader('Cache-Control', 'no-store')
  response.setHeader('Content-Security-Policy', "default-src 'self'; script-src 'self' 'unsafe-inline'; style-src 'self' 'unsafe-inline'; connect-src 'self'; img-src 'self' data:; frame-ancestors 'none'")
  response.setHeader('X-Content-Type-Options', 'nosniff')
  response.setHeader('X-Frame-Options', 'DENY')
  response.setHeader('Referrer-Policy', 'no-referrer')
}

function sendJson (response, status, value) {
  send(response, status, 'application/json; charset=utf-8', JSON.stringify(value))
}

function send (response, status, contentType, body) {
  if (response.headersSent || response.destroyed) return
  response.writeHead(status, { 'Content-Type': contentType })
  response.end(body)
}

function parsePort (value) {
  const result = Number(value)
  if (!Number.isInteger(result) || result < 1024 || result > 65535) throw new Error('MINECRAFT_AGENT_BRIDGE_PORT must be between 1024 and 65535.')
  return result
}

function safeError (error) {
  return String(error?.message || error || 'Unknown error').replace(/[\0\r\n]+/g, ' ').slice(0, 600)
}

function escapeScriptString (value) {
  return value.replace(/\\/g, '\\\\').replace(/'/g, "\\'")
}
