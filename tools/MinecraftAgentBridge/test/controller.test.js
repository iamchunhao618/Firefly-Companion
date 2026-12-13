'use strict'

const assert = require('node:assert/strict')
const { EventEmitter } = require('node:events')
const test = require('node:test')
const { MinecraftAgentController } = require('../src/agent-controller')
const {
  normalizeConnectionOptions,
  normalizeChatMessage
} = require('../src/validation')

test('connection validation keeps the bridge local and rejects commands', () => {
  assert.deepEqual(normalizeConnectionOptions({ host: '127.0.0.1', port: 55916, username: 'March7_AI', auth: 'offline' }), {
    host: '127.0.0.1', port: 55916, username: 'March7_AI', auth: 'offline'
  })
  assert.throws(() => normalizeConnectionOptions({ host: 'https://example.com', username: 'Bot', auth: 'offline' }), /服务器地址/)
  assert.throws(() => normalizeConnectionOptions({ username: '三月七', auth: 'offline' }), /角色名/)
  assert.throws(() => normalizeChatMessage('/op March7_AI'), /禁止发送服务器命令/)
})

test('controller keeps navigation safe and rejects non-allowlisted direct actions', async () => {
  let fakeBot
  let capturedOptions
  class FakeMovements {
    constructor () {
      this.canDig = true
      this.allow1by1towers = true
      this.allowParkour = true
      this.scafoldingBlocks = [1]
      this.placeCost = 1
    }
  }
  class FakeGoalFollow {
    constructor (entity, range) { this.entity = entity; this.range = range }
  }
  const fakePlugin = bot => {
    bot.pathfinder = {
      goal: null,
      dynamic: false,
      movements: null,
      setMovements (value) { this.movements = value },
      setGoal (goal, dynamic) { this.goal = goal; this.dynamic = Boolean(dynamic) },
      isMoving () { return Boolean(this.goal) }
    }
  }
  const controller = new MinecraftAgentController({
    createBot: options => {
      capturedOptions = options
      fakeBot = new FakeBot()
      return fakeBot
    },
    pathfinderPlugin: fakePlugin,
    Movements: FakeMovements,
    goals: { GoalFollow: FakeGoalFollow },
    profilesFolder: 'test-profiles'
  })

  await controller.connect({ host: '127.0.0.1', port: 55916, username: 'March7_AI', auth: 'offline' })
  assert.equal(controller.getState().status, 'connecting')
  assert.equal(capturedOptions.password, undefined)
  assert.equal(typeof capturedOptions.onMsaCode, 'function')
  fakeBot.emit('spawn')
  assert.equal(controller.getState().status, 'ready')
  assert.equal(fakeBot.pathfinder.movements.canDig, false)
  assert.equal(fakeBot.pathfinder.movements.scafoldingBlocks.length, 0)
  assert.equal(fakeBot.pathfinder.thinkTimeout, 5000)
  assert.equal(fakeBot.pathfinder.searchRadius, 96)

  await controller.performAction({ type: 'say', message: '你好！' })
  assert.deepEqual(fakeBot.messages, ['你好！'])
  await assert.rejects(controller.performAction({ type: 'say', message: '/kill @e' }), /禁止发送服务器命令/)

  await controller.performAction({ type: 'follow', player: 'Atria', range: 3 })
  assert.equal(fakeBot.pathfinder.goal.range, 3)
  assert.equal(fakeBot.pathfinder.dynamic, true)
  assert.equal(controller.getState().currentAction.player, 'Atria')
  await controller.performAction({ type: 'execute_plan', steps: [{ skill: 'set_self_defense', args: { enabled: true } }] })
  assert.equal(controller.getState().currentAction.type, 'follow')
  assert.equal(controller.getState().world.selfDefense.enabled, true)
  await controller.performAction({ type: 'set_self_defense', enabled: false })
  assert.equal(controller.getState().currentAction.type, 'follow')
  assert.equal(controller.getState().world.selfDefense.enabled, false)

  await controller.performAction({ type: 'set_auto_eat', enabled: true })
  await waitFor(() => controller.getState().currentAction === null)
  assert.equal(controller.getState().currentAction, null)
  assert.equal(fakeBot.pathfinder.goal, null)

  await controller.performAction({ type: 'look_at', player: 'Atria' })
  assert.ok(fakeBot.lastLookAt)
  await controller.performAction({ type: 'stop' })
  assert.equal(fakeBot.pathfinder.goal, null)
  assert.equal(controller.getState().currentAction, null)
  await assert.rejects(controller.performAction({ type: 'attack', player: 'Atria' }), /不在实验版白名单/)

  await controller.performAction({ type: 'guard', player: 'Atria', self: true })
  await waitFor(() => controller.getState().currentAction === null)
  assert.equal(controller.getState().world.selfDefense.enabled, true)
  await controller.performAction({ type: 'follow', player: 'Atria' })
  assert.equal(controller.getState().currentAction.type, 'follow')
  assert.equal(controller.getState().taskHistory.at(-1).status, 'succeeded')
  assert.equal(controller.getState().world.selfDefense.enabled, true)
  await assert.rejects(controller.setDeveloperMode('true'), /布尔值/)
  await controller.setDeveloperMode(true)
  assert.equal(controller.getState().developerMode, true)
  assert.equal(fakeBot.pathfinder.movements.canDig, true)
  assert.equal(controller.getState().currentAction, null)
  await controller.setDeveloperMode(false)
  assert.equal(fakeBot.pathfinder.movements.canDig, false)
  assert.equal(controller.getState().developerMode, false)

  await controller.disconnect()
  assert.equal(fakeBot.quitCalled, true)
  assert.equal(controller.getState().status, 'disconnected')
})

test('Microsoft device code is surfaced without storing credentials', async () => {
  let fakeBot
  let capturedOptions
  const controller = new MinecraftAgentController({
    createBot: options => { capturedOptions = options; fakeBot = new FakeBot(); return fakeBot },
    pathfinderPlugin: bot => { bot.pathfinder = fakePathfinder() },
    Movements: class {},
    goals: { GoalFollow: class {} },
    profilesFolder: 'private-cache'
  })
  await controller.connect({ host: 'mc.example.test', port: 25565, username: 'firefly-companion', auth: 'microsoft' })
  capturedOptions.onMsaCode({ verification_uri: 'https://www.microsoft.com/link', user_code: 'ABCD-EFGH', expires_in: 900, message: 'Sign in' })
  assert.equal(controller.getState().authPrompt.userCode, 'ABCD-EFGH')
  assert.equal(capturedOptions.profilesFolder, 'private-cache')
  await controller.disconnect()
})

class FakeBot extends EventEmitter {
  constructor () {
    super()
    this.username = 'March7_AI'
    this.version = '1.21.11'
    this.health = 20
    this.food = 20
    this.oxygenLevel = 20
    this.game = { dimension: 'overworld', gameMode: 'survival' }
    this.entity = { position: vector(0, 64, 0) }
    this.players = {
      March7_AI: { username: 'March7_AI', entity: this.entity, ping: 1 },
      Atria: { username: 'Atria', entity: { position: vector(4, 64, 0), height: 1.8 }, ping: 20 }
    }
    this.inventory = { items: () => [] }
    this.messages = []
    this.quitCalled = false
  }

  loadPlugin (plugin) { plugin(this) }
  chat (message) { this.messages.push(message) }
  clearControlStates () { this.cleared = true }
  quit () { this.quitCalled = true }
  async lookAt (position) { this.lastLookAt = position }
}

function vector (x, y, z) {
  return {
    x, y, z,
    distanceTo (other) { return Math.hypot(x - other.x, y - other.y, z - other.z) },
    offset (dx, dy, dz) { return vector(x + dx, y + dy, z + dz) }
  }
}

function fakePathfinder () {
  return { setGoal () {}, setMovements () {}, isMoving: () => false }
}

async function waitFor (condition, timeout = 2000) {
  const deadline = Date.now() + timeout
  while (!condition()) {
    if (Date.now() >= deadline) throw new Error('Timed out waiting for controller state.')
    await new Promise(resolve => setTimeout(resolve, 10))
  }
}
