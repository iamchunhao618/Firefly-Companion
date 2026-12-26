'use strict'

// Live check of the teammate layer against a real local server (not part of `npm test`).
//
//   node test-live/teammate-live.js <serverPort> <rconPort> <rconPassword>
//
// Starts a separate bridge (own port and runtime folder), connects the companion bot, joins a
// scripted "player" (Alex) and uses RCON to hurt, kill and surround the player, change the time,
// place a diamond ore and drop a diamond. Checks the teammate events the bridge reports, that the
// idle teammate follows the player, and that an iron helmet is crafted through the safe planner.

const net = require('node:net')
const path = require('node:path')
const fs = require('node:fs')
const { spawn } = require('node:child_process')
const mineflayer = require('mineflayer')

const [serverPort = '25599', rconPort = '25598', rconPassword = ''] = process.argv.slice(2)
const bridgePort = 31899
const root = path.resolve(__dirname, '..')
const runtime = path.resolve(root, '..', '..', '.runtime', 'mc-live-test-bridge')
const results = []
const sleep = ms => new Promise(resolve => setTimeout(resolve, ms))
const check = (ok, name, detail = '') => {
  results.push(ok)
  console.log(`${ok ? 'PASS' : 'FAIL'}  ${name}${detail ? ` (${detail})` : ''}`)
}

function rcon (command) {
  return new Promise((resolve, reject) => {
    const socket = net.connect(Number(rconPort), '127.0.0.1')
    let buffer = Buffer.alloc(0)
    const packet = (id, type, body) => {
      const payload = Buffer.from(body, 'utf8')
      const out = Buffer.alloc(14 + payload.length)
      out.writeInt32LE(10 + payload.length, 0)
      out.writeInt32LE(id, 4)
      out.writeInt32LE(type, 8)
      payload.copy(out, 12)
      return out
    }
    socket.on('connect', () => socket.write(packet(1, 3, rconPassword)))
    socket.on('data', chunk => {
      buffer = Buffer.concat([buffer, chunk])
      while (buffer.length >= 4 && buffer.length >= buffer.readInt32LE(0) + 4) {
        const length = buffer.readInt32LE(0)
        const id = buffer.readInt32LE(4)
        const body = buffer.slice(12, 4 + length - 2).toString('utf8')
        buffer = buffer.slice(4 + length)
        if (id === -1) return reject(new Error('RCON auth failed'))
        if (id === 1) socket.write(packet(2, 2, command))
        else if (id === 2) { socket.end(); resolve(body) }
      }
    })
    socket.on('error', reject)
    setTimeout(() => { socket.destroy(); reject(new Error(`RCON timeout: ${command}`)) }, 5000)
  })
}

async function bridge (method, url, body) {
  const control = JSON.parse(fs.readFileSync(path.join(runtime, 'control.json'), 'utf8'))
  const response = await fetch(`http://127.0.0.1:${bridgePort}${url}`, {
    method,
    headers: { 'content-type': 'application/json', 'x-bridge-token': control.token },
    body: body ? JSON.stringify(body) : undefined
  })
  if (!response.ok) throw new Error(`${method} ${url} → ${response.status} ${await response.text()}`)
  return response.json()
}

let cursor = 0
const seen = []
async function pollEvents () {
  const { state } = await bridge('GET', `/api/state?sinceEventId=${cursor}`)
  for (const event of state.events || []) {
    if (event.id <= cursor) continue
    cursor = event.id
    seen.push(event)
  }
  return state
}

async function waitFor (predicate, timeoutMs, label) {
  const end = Date.now() + timeoutMs
  while (Date.now() < end) {
    const state = await pollEvents()
    const found = predicate(state)
    if (found) return found
    await sleep(500)
  }
  console.log(`      (timed out waiting for ${label})`)
  return null
}

const teammateEvent = kind => () => seen.find(event => event.type === 'teammate' && event.data?.kind === kind && !event._used && (event._used = true))

async function main () {
  fs.mkdirSync(runtime, { recursive: true })
  fs.rmSync(path.join(runtime, 'control.json'), { force: true })
  const child = spawn(process.execPath, [path.join(root, 'src', 'server.js')], {
    cwd: root,
    env: { ...process.env, MINECRAFT_AGENT_BRIDGE_PORT: String(bridgePort), MINECRAFT_AGENT_BRIDGE_RUNTIME: runtime },
    stdio: ['ignore', 'pipe', 'pipe']
  })
  child.stderr.on('data', data => process.stderr.write(`[bridge] ${data}`))
  let player
  try {
    let health = null
    for (let i = 0; i < 80 && !health; i++) {
      try {
        if (fs.existsSync(path.join(runtime, 'control.json'))) health = await (await fetch(`http://127.0.0.1:${bridgePort}/health`)).json()
      } catch {}
      if (!health) await sleep(250)
    }
    const onDisk = require('../src/code-version').computeCodeVersion()
    check(health.codeVersion === onDisk, 'bridge reports the code fingerprint the launcher compares', health.codeVersion)

    await rcon('gamerule doDaylightCycle false')
    await rcon('gamerule doMobSpawning false')
    await rcon('time set 1000')
    await rcon('weather clear')
    await bridge('POST', '/api/connect', { host: '127.0.0.1', port: Number(serverPort), username: 'March7_AI', auth: 'offline' })
    player = mineflayer.createBot({ host: '127.0.0.1', port: Number(serverPort), username: 'Alex', auth: 'offline' })
    await new Promise((resolve, reject) => { player.once('spawn', resolve); player.once('error', reject) })
    const ready = await waitFor(state => state.status === 'ready' && state.teammate, 30000, 'companion ready')
    check(Boolean(ready), 'companion bot joins with the teammate layer', ready?.runtimeVersion)
    await rcon('kill @e[type=!player]')
    await rcon('tp March7_AI Alex')
    await sleep(3000)
    await pollEvents()
    seen.length = 0

    // follow: the player walks away, the idle teammate follows
    await rcon('execute as Alex at Alex run tp Alex ~18 ~ ~')
    const followed = await waitFor(state => {
      const alex = (state.nearbyPlayers || []).find(item => item.username === 'Alex')
      return alex && alex.distance !== null && alex.distance < 8 ? alex : null
    }, 25000, 'follow')
    check(Boolean(followed), 'the idle teammate follows the player who walked away', followed ? `${followed.distance} blocks` : '')

    await rcon('damage Alex 6 minecraft:generic')
    check(Boolean(await waitFor(teammateEvent('owner_hurt'), 8000, 'owner_hurt')), 'player hurt → teammate notices')

    await rcon('time set 12000')
    await sleep(2500)
    await rcon('time set 12800')
    check(Boolean(await waitFor(teammateEvent('nightfall'), 8000, 'nightfall')), 'dusk → teammate notices nightfall')
    await rcon('time set 1000')

    await rcon('execute at Alex run summon zombie ~3 ~ ~ {NoAI:1b}')
    check(Boolean(await waitFor(teammateEvent('hostile_near_owner'), 8000, 'hostile_near_owner')), 'zombie next to the player → warning')
    await rcon('kill @e[type=zombie]')

    await rcon('execute at March7_AI run setblock ~4 ~-1 ~ minecraft:diamond_ore')
    check(Boolean(await waitFor(teammateEvent('rare_ore'), 8000, 'rare_ore')), 'diamond ore nearby → excited remark')

    await rcon('execute at March7_AI run summon item ~1 ~ ~ {Item:{id:"minecraft:diamond",count:1}}')
    check(Boolean(await waitFor(teammateEvent('rare_item'), 10000, 'rare_item')), 'picks up a diamond → shares it')

    await rcon('kill Alex')
    check(Boolean(await waitFor(teammateEvent('owner_died'), 8000, 'owner_died')), 'player dies → teammate reacts')
    await sleep(1500)
    player.respawn?.()

    // the safe planner crafts an iron helmet from given ingots (shared-goal milestone path)
    await rcon('give March7_AI iron_ingot 5')
    await rcon('give March7_AI oak_log 4')
    await sleep(1000)
    await bridge('POST', '/api/action', {
      type: 'execute_plan',
      goal: { intent: 'execute', summary: '做铁头盔', requestedBy: 'Alex' },
      steps: [{ stepId: 'step-1', skill: 'craft', args: { item: 'iron_helmet', count: 1, autoAcquire: true } }]
    })
    const done = await waitFor(state => {
      const end = seen.find(event => ['task_completed', 'task_failed', 'task_cancelled'].includes(event.type))
      return end ? { end, state } : null
    }, 90000, 'helmet task')
    const helmet = (done?.state.inventory || []).some(item => item.technicalName === 'iron_helmet')
    check(done?.end.type === 'task_completed' && helmet, 'iron helmet crafted through the safe dependency planner', done?.end.message)

    const kinds = seen.filter(event => event.type === 'teammate').map(event => event.data?.kind)
    console.log(`      teammate events seen: ${kinds.join(', ')}`)
  } finally {
    try { await bridge('POST', '/api/disconnect') } catch {}
    player?.quit()
    try { await bridge('POST', '/api/shutdown') } catch {}
    await sleep(500)
    child.kill()
  }
  const failed = results.filter(ok => !ok).length
  console.log(failed === 0 ? 'teammate-live: all checks passed' : `teammate-live: ${failed} check(s) failed`)
  process.exitCode = failed === 0 ? 0 : 1
}

main().catch(error => {
  console.error(error)
  process.exitCode = 1
})
