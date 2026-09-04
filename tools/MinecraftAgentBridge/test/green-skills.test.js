'use strict'

const assert = require('node:assert/strict')
const { EventEmitter } = require('node:events')
const test = require('node:test')
const { GreenSkillRuntime } = require('../src/green-skills')
const {
  normalizeCollectRequest,
  normalizeCraftRequest,
  normalizeHostileRequest
} = require('../src/validation')

test('Green skill validation enforces bounded allowlists', () => {
  assert.deepEqual(normalizeCollectRequest({ block: 'diamond_ore', count: 4, maxDistance: 20 }), {
    block: 'diamond_ore', count: 4, maxDistance: 20
  })
  assert.deepEqual(normalizeCollectRequest({ block: 'any_iron_ore', count: 6, maxDistance: 16 }), {
    block: 'any_iron_ore', count: 6, maxDistance: 16
  })
  assert.deepEqual(normalizeCraftRequest({ item: 'stone_pickaxe', count: 1 }), { item: 'stone_pickaxe', count: 1 })
  assert.deepEqual(normalizeHostileRequest({ mob: 'zombie', radius: 12 }), { mob: 'zombie', radius: 12 })
  assert.throws(() => normalizeCollectRequest({ block: 'chest', count: 1 }), /白名单/)
  assert.throws(() => normalizeHostileRequest({ mob: 'player', radius: 12 }), /敌对生物/)
  assert.throws(() => normalizeCollectRequest({ block: 'oak_log', count: 100 }), /1–32/)
})

test('collection and crafting run in background and remain cancellable', async () => {
  const bot = new FakeSkillBot()
  const runtime = createRuntime(bot)
  runtime.configure()

  runtime.start('collect', { block: 'oak_log', count: 2, maxDistance: 16 })
  assert.equal(runtime.currentAction.type, 'collect')
  await waitFor(() => runtime.currentAction === null)
  assert.equal(bot.collected.length, 2)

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

function createRuntime (bot) {
  return new GreenSkillRuntime({
    bot,
    Movements: class {
      constructor () { this.canDig = true; this.allow1by1towers = true; this.allowParkour = true; this.scafoldingBlocks = [1] }
    },
    goals: {
      GoalNear: class { constructor (x, y, z, range) { Object.assign(this, { x, y, z, range }) } },
      GoalFollow: class { constructor (entity, range) { Object.assign(this, { entity, range }) } }
    },
    record: () => {},
    changed: () => {}
  })
}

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
      collect: async targets => {
        this.collectionStarted = true
        if (this.holdCollection) await new Promise(resolve => { this.releaseCollection = resolve })
        this.collected = targets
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
    this.consumeCount = 0
  }

  findBlocks ({ count }) { return Array.from({ length: count }, (_, index) => vector(index + 1, 64, 0)) }
  findBlock () { return null }
  blockAt (position) { return { name: 'oak_log', position } }
  canDigBlock () { return true }
  recipesFor (itemId) { return itemId === 280 ? [{ result: { count: 4, name: 'stick' } }] : [] }
  async craft (recipe, executions) { this.crafted = { item: recipe.result.name, executions } }
  async dig (block) {
    this.collectionStarted = true
    if (this.holdCollection) await new Promise(resolve => { this.releaseCollection = resolve })
    this.collected.push(block)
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
