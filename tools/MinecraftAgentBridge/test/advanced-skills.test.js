'use strict'

const assert = require('node:assert/strict')
const test = require('node:test')
const { Vec3 } = require('vec3')
const { createWorkstationSkill } = require('../src/skills/workstation-skill')
const { createSmeltSkill } = require('../src/skills/smelt-skill')
const { createGiveItemSkill } = require('../src/skills/developer-skills')

test('developer delivery verifies inventory removal and refuses a player who moved away', async () => {
  const item = { name: 'wooden_axe', count: 1, type: 1 }
  const bot = {
    entity: { position: new Vec3(0, 64, 0) },
    players: { Atria: { entity: { position: new Vec3(1, 64, 0) } } },
    registry: { itemsByName: { wooden_axe: { id: 1 } } },
    inventory: { items: () => item.count ? [item] : [] },
    toss: async () => { item.count = 0 }
  }
  const descriptor = createGiveItemSkill({ bot, policy: { developerMode: true }, GoalNear: class {} })
  const args = descriptor.normalize({ item: 'wooden_axe', count: 1, player: 'Atria' })
  const result = await descriptor.execute(args, context())
  assert.equal(result.effects.count, 1)
  assert.match(result.message, /丢出/)
  item.count = 1
  bot.players.Atria.entity.position = new Vec3(10, 64, 0)
  bot.pathfinder = { goto: async () => { bot.players.Atria.entity.position = new Vec3(30, 64, 0) } }
  await assert.rejects(descriptor.execute(args, context()), error => error.code === 'PLAYER_MOVED')
  assert.equal(item.count, 1)
})

test('ordinary block placement is enabled only by controller-owned developer policy', () => {
  const policy = { developerMode: false }
  const descriptor = createWorkstationSkill({ bot: { registry: { blocksByName: { dirt: { id: 3 } } } }, policy })
  assert.throws(() => descriptor.normalize({ item: 'dirt', developerMode: true }), /工作台或熔炉/)
  policy.developerMode = true
  assert.deepEqual(descriptor.normalize({ item: 'dirt' }), { item: 'dirt' })
  assert.throws(() => descriptor.normalize({ item: 'nonexistent_block' }), /不存在/)
})

test('workstation placement clears only safe ground cover and verifies the placed block', async () => {
  const inventory = [{ name: 'crafting_table', displayName: 'Crafting Table', count: 1, slot: 10 }]
  const placed = new Map()
  let groundCoverCleared = false
  const bot = {
    entity: { position: new Vec3(0, 64, 0) },
    registry: { blocksByName: { crafting_table: { id: 58 } } },
    inventory: { items: () => inventory },
    findBlock: () => null,
    blockAt: position => {
      const key = position.floored().toString()
      if (placed.has(key)) return { name: placed.get(key), position: position.floored(), boundingBox: 'block' }
      if (Math.floor(position.y) === 63) return { name: 'stone', position: position.floored(), boundingBox: 'block' }
      if (key === new Vec3(1, 64, 0).toString() && !groundCoverCleared) return { name: 'short_grass', position: position.floored(), boundingBox: 'empty' }
      return { name: 'air', position: position.floored(), boundingBox: 'empty' }
    },
    dig: async target => { if (target.name === 'short_grass') groundCoverCleared = true },
    equip: async item => { bot.heldItem = item },
    placeBlock: async (reference, face) => {
      const target = reference.position.plus(face).floored()
      placed.set(target.toString(), 'crafting_table')
      inventory.length = 0
    }
  }
  const descriptor = createWorkstationSkill({ bot })
  const result = await descriptor.execute(descriptor.normalize({ item: 'crafting_table' }), context())
  assert.equal(result.effects.item, 'crafting_table')
  assert.equal(result.effects.reused, false)
  assert.equal(result.effects.inventoryDelta[0].count, -1)
  assert.equal(groundCoverCleared, true)
})

test('smelting uses bounded input and fuel then verifies inventory output', async () => {
  const inventory = [
    { name: 'raw_iron', displayName: 'Raw Iron', type: 1, metadata: 0, count: 3, slot: 10 },
    { name: 'coal', displayName: 'Coal', type: 2, metadata: 0, count: 1, slot: 11 }
  ]
  let output = null
  let closed = false
  const furnaceBlock = { name: 'furnace', position: new Vec3(2, 64, 0), boundingBox: 'block' }
  const bot = {
    entity: { position: new Vec3(0, 64, 0) },
    registry: {
      blocksByName: { furnace: { id: 61 } },
      itemsByName: { raw_iron: { id: 1 }, iron_ingot: { id: 3 } }
    },
    inventory: { items: () => inventory },
    findBlock: () => furnaceBlock,
    pathfinder: { goto: async () => {} },
    openFurnace: async () => ({
      putInput: async () => {},
      putFuel: async () => { output = { name: 'iron_ingot', count: 3 } },
      outputItem: () => output,
      takeOutput: async () => {
        inventory.length = 0
        inventory.push({ name: 'iron_ingot', displayName: 'Iron Ingot', type: 3, count: 3, slot: 12 })
        output = null
      },
      close: () => { closed = true }
    })
  }
  class GoalNear {}
  const descriptor = createSmeltSkill({ bot, GoalNear })
  const result = await descriptor.execute(descriptor.normalize({ item: 'iron_ingot', count: 3 }), context())
  assert.equal(result.effects.produced, 3)
  assert.equal(closed, true)
})

function context () {
  const controller = new AbortController()
  return {
    signal: controller.signal,
    assertActive: () => {},
    update: () => {}
  }
}
