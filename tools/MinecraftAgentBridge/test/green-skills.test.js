'use strict'

const assert = require('node:assert/strict')
const { EventEmitter } = require('node:events')
const test = require('node:test')
const { GreenSkillRuntime } = require('../src/green-skills')
const {
  normalizeCollectRequest,
  normalizeCraftRequest,
  normalizeHostileRequest,
  normalizeTaskPlan
} = require('../src/validation')

test('Green skill validation enforces bounded allowlists', () => {
  assert.deepEqual(normalizeCollectRequest({ block: 'diamond_ore', count: 4, maxDistance: 20 }), {
    block: 'diamond_ore', count: 4, maxDistance: 20
  })
  assert.deepEqual(normalizeCollectRequest({ block: 'any_iron_ore', count: 6, maxDistance: 16 }), {
    block: 'any_iron_ore', count: 6, maxDistance: 16
  })
  assert.equal(normalizeCollectRequest({ block: 'oak_log', count: 1, maxDistance: 64 }).maxDistance, 64)
  assert.throws(() => normalizeCollectRequest({ block: 'oak_log', count: 1, maxDistance: 65 }), /4–64/)
  assert.deepEqual(normalizeCraftRequest({ item: 'stone_pickaxe', count: 1 }), { item: 'stone_pickaxe', count: 1, autoAcquire: false })
  assert.deepEqual(normalizeHostileRequest({ mob: 'zombie', radius: 12 }), { mob: 'zombie', radius: 12 })
  assert.throws(() => normalizeCollectRequest({ block: 'chest', count: 1 }), /白名单/)
  assert.throws(() => normalizeHostileRequest({ mob: 'player', radius: 12 }), /敌对生物/)
  assert.throws(() => normalizeCollectRequest({ block: 'oak_log', count: 100 }), /1–32/)
  assert.equal(normalizeTaskPlan({
    goal: { intent: 'execute', summary: 'collect then equip', requestedBy: 'Atria' },
    steps: [
      { stepId: 'step-1', skill: 'collect', args: { block: 'oak_log', count: 1 } },
      { stepId: 'step-2', skill: 'equip_best', args: {} }
    ]
  }).steps.length, 2)
  assert.throws(() => normalizeTaskPlan({ steps: [{ skill: 'say', args: {} }] }), /白名单/)
})

test('collection and crafting run in background and remain cancellable', async () => {
  const bot = new FakeSkillBot()
  const runtime = createRuntime(bot)
  runtime.configure()

  runtime.start('collect', { block: 'oak_log', count: 2, maxDistance: 16 })
  assert.equal(runtime.currentAction.type, 'collect')
  await waitFor(() => runtime.currentAction === null)
  assert.equal(bot.collected.length, 2)
  assert.equal(bot.collectPluginCalls, 0)
  assert.equal(bot.directDigCalls, 2)

  runtime.start('collect', { block: 'any_log', count: 2, maxDistance: 16 })
  await waitFor(() => runtime.currentAction === null)
  assert.equal(bot.collected.every(block => block.name === 'oak_log'), true)

  runtime.start('craft', { item: 'stick', count: 4 })
  await waitFor(() => runtime.currentAction === null)
  assert.equal(bot.crafted.item, 'stick')
  assert.equal(bot.crafted.executions, 1)

  bot.holdCollection = true
  bot.collectionStarted = false
  runtime.start('collect', { block: 'oak_log', count: 1, maxDistance: 16 })
  await waitFor(() => bot.collectionStarted)
  await runtime.stop()
  assert.equal(runtime.currentAction, null)
  assert.equal(bot.collectionCancelled, true)
  runtime.dispose()
})

test('typed plan runs steps in order and emits structured terminal events', async () => {
  const bot = new FakeSkillBot()
  const events = []
  const runtime = createRuntime(bot, (type, message, data) => events.push({ type, message, data }))
  runtime.configure()
  runtime.startPlan(
    { intent: 'execute', summary: '收集木头并整理装备', requestedBy: 'Atria' },
    [
      { stepId: 'gather', skill: 'collect', args: { block: 'oak_log', count: 1, maxDistance: 16 } },
      { stepId: 'equip', skill: 'equip_best', args: {} }
    ])
  await waitFor(() => runtime.currentAction === null)
  assert.equal(bot.collected.length, 1)
  assert.equal(bot.armorEquipped, true)
  assert.equal(events.some(event => event.type === 'task_started' && event.data.schemaVersion === 2), true)
  const completed = events.find(event => event.type === 'task_completed')
  assert.equal(completed.data.status, 'succeeded')
  assert.equal(completed.data.effects.steps.length, 2)
  runtime.dispose()
})

test('collection never reports success when no expected item reaches inventory', async () => {
  const bot = new FakeSkillBot()
  bot.suppressCollectionDrop = true
  const events = []
  const runtime = createRuntime(bot, (type, message, data) => events.push({ type, message, data }))
  runtime.configure()
  runtime.start('collect', { block: 'oak_log', count: 1, maxDistance: 16 })
  await waitFor(() => runtime.currentAction === null, 7000)
  assert.equal(events.some(event => event.type === 'task_completed'), false)
  assert.equal(events.at(-1).type, 'task_failed')
  assert.equal(events.at(-1).data.code, 'POSTCONDITION_FAILED')
  runtime.dispose()
})

test('survival skills equip, auto-eat and attack only hostile mobs', async () => {
  const bot = new FakeSkillBot()
  const runtime = createRuntime(bot)
  runtime.configure()

  runtime.start('equip_best', {})
  await waitFor(() => runtime.currentAction === null)
  assert.equal(bot.armorEquipped, true)
  assert.equal(bot.lastEquipped.name, 'iron_sword')

  bot.food = 8
  bot.emit('physicsTick')
  await waitFor(() => bot.consumeCount === 1)

  runtime.start('attack_hostile', { radius: 12 })
  await waitFor(() => bot.pvp.attacked)
  assert.equal(bot.pvp.attacked.name, 'zombie')
  assert.notEqual(bot.pvp.attacked.type, 'player')
  delete bot.entities[2]
  bot.pvp.target = null
  await waitFor(() => runtime.currentAction === null)

  bot.entities[2] = { id: 2, type: 'mob', name: 'zombie', displayName: 'Zombie', position: vector(4, 64, 0), isValid: true }
  runtime.start('guard', { player: 'Atria', radius: 12 })
  runtime.lastSurvivalTick = 0
  bot.emit('physicsTick')
  await waitFor(() => bot.pvp.attacked?.id === 2)
  assert.equal(runtime.currentAction.type, 'guard')
  await runtime.stop()
  runtime.dispose()
})

test('distant logs are approached before the reach-only canDigBlock check', async () => {
  const bot = new FakeSkillBot()
  const events = []
  let navigated = false
  bot.findBlocks = () => [vector(20, 64, 0)]
  bot.canDigBlock = block => bot.entity.position.distanceTo(block.position) < 5.1
  bot.pathfinder.goto = async goal => {
    navigated = true
    bot.entity.position = vector(goal.x - 1, goal.y, goal.z)
  }
  const runtime = createRuntime(bot, (type, message, data) => events.push({ type, message, data }))
  runtime.configure()
  assert.equal(bot.canDigBlock(bot.blockAt(vector(20, 64, 0))), false)
  runtime.start('collect', { block: 'oak_log', count: 1, maxDistance: 32 })
  await waitFor(() => runtime.currentAction === null)
  assert.equal(navigated, true)
  assert.equal(bot.directDigCalls, 1)
  assert.equal(events.at(-1).type, 'task_completed')
  runtime.dispose()
})

test('developer mode relaxes gameplay policy and disabling restores it', async () => {
  const bot = new FakeSkillBot()
  const policy = { developerMode: false }
  const runtime = createRuntime(bot, () => {}, policy)
  runtime.configure()
  assert.throws(() => runtime.registry.prepare('collect', { block: 'chest', count: 64, developerMode: true }), /白名单/)
  assert.throws(() => runtime.registry.prepare('give_item', { item: 'bread', count: 1, player: 'Atria' }), /Developer Mode/)
  policy.developerMode = true
  runtime.configureMovements()
  assert.equal(bot.movements.canDig, true)
  assert.equal(bot.movements.scafoldingBlocks.length, 1)
  assert.equal(runtime.registry.prepare('collect', { block: 'chest', count: 128, maxDistance: 128 }).args.maxDistance, 128)
  assert.equal(runtime.registry.prepare('give_item', { item: 'bread', count: 1, player: 'Atria' }).args.item, 'bread')
  bot.health = 2
  bot._items = []
  runtime.start('attack_hostile', { radius: 24 })
  await waitFor(() => bot.pvp.attacked)
  await runtime.stop()
  policy.developerMode = false
  runtime.configureMovements()
  assert.equal(bot.movements.canDig, false)
  assert.equal(bot.movements.scafoldingBlocks.length, 0)
  assert.equal(runtime.skillCatalog.some(skill => skill.id === 'give_item'), false)
  runtime.dispose()
})

function createRuntime (bot, record = () => {}, policy = { developerMode: false }) {
  return new GreenSkillRuntime({
    policy,
    bot,
    Movements: class {
      constructor () { this.canDig = true; this.allow1by1towers = true; this.allowParkour = true; this.scafoldingBlocks = [1] }
    },
    goals: {
      GoalNear: class { constructor (x, y, z, range) { Object.assign(this, { x, y, z, range }) } },
      GoalFollow: class { constructor (entity, range) { Object.assign(this, { entity, range }) } }
    },
    record,
    changed: () => {}
  })
}

test('persistent defense pauses collection in place and resumes only the remaining quantity', async () => {
  const bot = new FakeSkillBot()
  bot.entities = {}
  const events = []
  const runtime = createRuntime(bot, (type, message, data) => events.push({ type, message, data }))
  runtime.configure()
  await runtime.setSelfDefense({ enabled: true })
  const dig = bot.dig.bind(bot)
  bot.dig = async block => {
    await dig(block)
    if (bot.collected.length === 1) bot.entities[8] = { id: 8, type: 'hostile', name: 'zombie', position: vector(2, 64, 0) }
  }
  runtime.start('collect', { block: 'oak_log', count: 3 })
  const id = runtime.currentAction.taskId
  await waitFor(() => bot.pvp.target)
  assert.equal(runtime.currentAction.status, 'paused')
  assert.equal(runtime.currentAction.taskId, id)
  assert.equal(bot.collected.length, 1)
  delete bot.entities[8]
  bot.pvp.forceStop()
  await waitFor(() => runtime.currentAction === null)
  assert.equal(bot.collected.length, 3)
  assert.equal(runtime.taskHistory.at(-1).taskId, id)
  assert.equal(runtime.taskHistory.at(-1).steps[0].effects.collectedBlocks, 3)
  assert.equal(runtime.defense.enabled, true)
  assert.equal(events.filter(event => event.type === 'task_paused').length, 1)
  assert.equal(events.filter(event => event.type === 'task_resumed').length, 1)
  assert.equal(events.filter(event => event.type === 'task_started').length, 1)
  runtime.dispose()
})

test('emergency stop during defense disables background mode and never resumes collection', async () => {
  const bot = new FakeSkillBot()
  const events = []
  const runtime = createRuntime(bot, (type, message, data) => events.push({ type, message, data }))
  runtime.configure()
  await runtime.setSelfDefense({ enabled: true })
  runtime.start('collect', { block: 'oak_log', count: 2 })
  await waitFor(() => bot.pvp.target)
  assert.equal(runtime.currentAction.status, 'paused')
  await runtime.stop()
  bot.emit('physicsTick')
  await new Promise(resolve => setTimeout(resolve, 300))
  assert.equal(runtime.defense.enabled, false)
  assert.equal(runtime.currentAction, null)
  assert.equal(bot.pvp.target, null)
  assert.equal(bot.collected.length, 0)
  assert.equal(events.some(event => event.type === 'task_resumed'), false)
  assert.equal(events.some(event => event.type === 'task_completed'), false)
  runtime.dispose()
})

test('turning defense off releases a paused task without cancelling or replaying it', async () => {
  const bot = new FakeSkillBot()
  const runtime = createRuntime(bot)
  runtime.configure()
  await runtime.setSelfDefense({ enabled: true })
  runtime.start('collect', { block: 'oak_log', count: 2 })
  const id = runtime.currentAction.taskId
  await waitFor(() => bot.pvp.target)
  await runtime.setSelfDefense({ enabled: false })
  await waitFor(() => runtime.currentAction === null)
  assert.equal(runtime.defense.enabled, false)
  assert.equal(bot.collected.length, 2)
  assert.equal(runtime.taskHistory.at(-1).taskId, id)
  assert.equal(runtime.taskHistory.at(-1).status, 'succeeded')
  runtime.dispose()
})

test('enemy interrupts collection navigation but attack starts only after goto settles', async () => {
  const bot = new FakeSkillBot()
  bot.entities = {}
  const runtime = createRuntime(bot)
  runtime.configure()
  await runtime.setSelfDefense({ enabled: true })
  bot.findBlocks = () => [vector(10, 64, 0)]
  let rejectMove
  let settled = false
  let moves = 0
  bot.pathfinder.goto = async () => {
    if (++moves > 1) return
    try { await new Promise((resolve, reject) => { rejectMove = reject }) } finally { settled = true }
  }
  bot.pathfinder.setGoal = goal => { if (goal === null && rejectMove) rejectMove(new Error('goal changed')) }
  const attack = bot.pvp.attack
  bot.pvp.attack = target => { assert.equal(settled, true); attack(target) }
  runtime.start('collect', { block: 'oak_log', count: 1 })
  await waitFor(() => rejectMove)
  bot.entities[8] = { id: 8, name: 'zombie', type: 'hostile', position: vector(2, 64, 0) }
  bot.emit('physicsTick')
  await waitFor(() => bot.pvp.target)
  assert.equal(bot.collected.length, 0)
  delete bot.entities[8]
  bot.pvp.forceStop()
  await waitFor(() => runtime.currentAction === null)
  assert.equal(bot.collected.length, 1)
  assert.equal(moves, 2)
  runtime.dispose()
})

test('idle defense is persistent but yields ownership before foreground replacement', async () => {
  const bot = new FakeSkillBot()
  const runtime = createRuntime(bot)
  runtime.configure()
  await runtime.setSelfDefense({ enabled: true })
  bot.emit('physicsTick')
  await waitFor(() => bot.pvp.target)
  assert.equal(runtime.currentAction, null)
  await runtime.stop('superseded')
  assert.equal(runtime.defense.enabled, true)
  assert.equal(runtime.defense.active, false)
  assert.equal(bot.pvp.target, null)
  await runtime.stop('death')
  assert.equal(runtime.defense.enabled, false)
  runtime.dispose()
})

test('an in-flight inventory transaction is not interrupted or replayed by defense', async () => {
  const bot = new FakeSkillBot()
  bot.entities = {}
  const runtime = createRuntime(bot)
  runtime.configure()
  await runtime.setSelfDefense({ enabled: true })
  let release
  let calls = 0
  runtime.registry.register({ id: 'transaction_test', normalize: value => value, timeoutMs: 2000,
    execute: async (_, context) => {
      calls++
      await new Promise(resolve => { release = resolve })
      context.assertActive()
      bot.addItem('stick', 4)
      return { message: 'verified' }
    }
  })
  runtime.orchestrator.startPlan({ intent: 'test' }, [
    { skill: 'transaction_test', args: {} }, { skill: 'collect', args: { block: 'oak_log', count: 1 } }
  ])
  await waitFor(() => release)
  bot.entities[8] = { id: 8, name: 'zombie', type: 'hostile', position: vector(2, 64, 0) }
  bot.emit('physicsTick')
  await new Promise(resolve => setTimeout(resolve, 50))
  assert.equal(bot.pvp.target, null)
  release()
  await waitFor(() => bot.pvp.target)
  assert.equal(bot._items.find(item => item.name === 'stick').count, 4)
  delete bot.entities[8]
  bot.pvp.forceStop()
  await waitFor(() => runtime.currentAction === null)
  assert.equal(calls, 1)
  assert.equal(bot.collected.length, 1)
  runtime.dispose()
})

test('disabling defense while interrupted navigation unwinds does not blacklist the target', async () => {
  const bot = new FakeSkillBot()
  bot.entities = {}
  const runtime = createRuntime(bot)
  runtime.configure()
  await runtime.setSelfDefense({ enabled: true })
  bot.findBlocks = () => [vector(10, 64, 0)]
  let rejectMove
  let releaseUnwind
  let moves = 0
  bot.pathfinder.goto = async () => {
    if (++moves > 1) return
    try { await new Promise((resolve, reject) => { rejectMove = reject }) } finally {
      await new Promise(resolve => { releaseUnwind = resolve })
    }
  }
  bot.pathfinder.setGoal = goal => { if (goal === null && rejectMove) rejectMove(new Error('goal changed')) }
  runtime.start('collect', { block: 'oak_log', count: 1 })
  await waitFor(() => rejectMove)
  bot.entities[8] = { id: 8, name: 'zombie', type: 'hostile', position: vector(2, 64, 0) }
  bot.emit('physicsTick')
  await waitFor(() => releaseUnwind)
  await runtime.setSelfDefense({ enabled: false })
  releaseUnwind()
  await waitFor(() => runtime.currentAction === null)
  assert.equal(bot.collected.length, 1)
  assert.equal(moves, 2)
  assert.equal(bot.pvp.attacked, undefined)
  runtime.dispose()
})

test('spawn equipment preparation finishes before a foreground skill can use the hand', async () => {
  const bot = new FakeSkillBot()
  let releaseArmor
  bot.armorManager.equipAll = async () => { await new Promise(resolve => { releaseArmor = resolve }) }
  const runtime = createRuntime(bot)
  runtime.configure()
  runtime.start('collect', { block: 'oak_log', count: 1 })
  await new Promise(resolve => setTimeout(resolve, 30))
  assert.equal(bot.directDigCalls, 0)
  releaseArmor()
  await waitFor(() => runtime.currentAction === null)
  assert.equal(bot.collected.length, 1)
  runtime.dispose()
})

class FakeSkillBot extends EventEmitter {
  constructor () {
    super()
    this.health = 20
    this.food = 20
    this.isRaining = false
    this.entity = { position: vector(0, 64, 0) }
    this.registry = {
      blocksByName: {
        oak_log: { id: 17 },
        crafting_table: { id: 58 }
      },
      itemsByName: {
        stick: { id: 280 }
      }
    }
    this.entities = {
      1: { id: 1, type: 'player', username: 'Atria', name: 'player', position: vector(2, 64, 0) },
      2: { id: 2, type: 'mob', name: 'zombie', displayName: 'Zombie', position: vector(4, 64, 0), isValid: true },
      3: { id: 3, type: 'mob', name: 'zombie', displayName: 'Zombie', customName: 'Pet Zombie', position: vector(3, 64, 0), isValid: true }
    }
    this.players = { Atria: { username: 'Atria', entity: this.entities[1] } }
    this._items = [
      { name: 'iron_sword', displayName: 'Iron Sword', count: 1, slot: 10 },
      { name: 'bread', displayName: 'Bread', count: 3, slot: 11 }
    ]
    this.inventory = { items: () => this._items }
    this.armorManager = { equipAll: async () => { this.armorEquipped = true } }
    this.pathfinder = {
      setMovements: movements => { this.movements = movements },
      setGoal: goal => { this.goal = goal },
      goto: async goal => { this.goal = goal }
    }
    this.collectBlock = {
      movements: null,
      collect: async target => {
        this.collectPluginCalls += 1
        this.collectionStarted = true
        if (this.holdCollection) await new Promise(resolve => { this.releaseCollection = resolve })
        this.collected.push(target)
        if (!this.suppressCollectionDrop) this.addItem(target.name, 1)
      },
      cancelTask: async () => {
        this.collectionCancelled = true
        this.releaseCollection?.()
      }
    }
    this.pvp = {
      target: null,
      attack: target => { this.pvp.target = target; this.pvp.attacked = target },
      stop: () => { this.pvp.target = null },
      forceStop: () => { this.pvp.target = null }
    }
    this.collected = []
    this.collectPluginCalls = 0
    this.directDigCalls = 0
    this.consumeCount = 0
  }

  findBlocks ({ count }) { return Array.from({ length: count }, (_, index) => vector(index + 1, 64, 0)) }
  findBlock () { return null }
  blockAt (position) { return { name: 'oak_log', position } }
  canDigBlock () { return true }
  recipesFor (itemId) { return itemId === 280 ? [{ result: { count: 4, name: 'stick' } }] : [] }
  async craft (recipe, executions) {
    this.crafted = { item: recipe.result.name, executions }
    const count = (Number(recipe.result.count) || 1) * executions
    const existing = this._items.find(item => item.name === recipe.result.name)
    if (existing) existing.count += count
    else this._items.push({ name: recipe.result.name, displayName: recipe.result.name, count, slot: 12 })
  }
  async dig (block) {
    this.directDigCalls += 1
    this.collectionStarted = true
    if (this.holdCollection) await new Promise(resolve => { this.releaseCollection = resolve })
    this.collected.push(block)
    if (!this.suppressCollectionDrop) this.addItem(block.name, 1)
  }
  addItem (name, count) {
    const existing = this._items.find(item => item.name === name)
    if (existing) existing.count += count
    else this._items.push({ name, displayName: name, count, slot: this._items.length + 10 })
  }
  async equip (item) { this.lastEquipped = item; this.heldItem = item }
  async consume () { this.consumeCount += 1; this.food = 20 }
  clearControlStates () {}
  stopDigging () { this.collectionCancelled = true; this.releaseCollection?.() }
}

function vector (x, y, z) {
  return {
    x, y, z,
    distanceTo (other) { return Math.hypot(x - other.x, y - other.y, z - other.z) },
    offset (dx, dy, dz) { return vector(x + dx, y + dy, z + dz) }
  }
}

async function waitFor (condition, timeout = 2000) {
  const deadline = Date.now() + timeout
  while (!condition()) {
    if (Date.now() >= deadline) throw new Error('Timed out waiting for Green skill state.')
    await new Promise(resolve => setTimeout(resolve, 10))
  }
}
