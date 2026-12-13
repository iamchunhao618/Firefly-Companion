'use strict'

const test = require('node:test')
const assert = require('node:assert/strict')
const { EventEmitter } = require('node:events')
const minecraftData = require('minecraft-data')
const { Vec3 } = require('vec3')
const { isHostile } = require('../src/entity-policy')
const { CombatSkill } = require('../src/skills/combat-skill')
const { buildWorldSnapshot } = require('../src/world-state')

test('real Mineflayer spawn parsing and PvP plugin produce an outgoing attack packet', async () => {
  const bot = new EventEmitter()
  bot.version = '1.21.11'
  bot.registry = require('prismarine-registry')(bot.version)
  bot.supportFeature = feature => bot.registry.supportFeature(feature)
  bot._client = new EventEmitter()
  bot._client.username = 'TestBot'
  const packets = []
  bot._client.write = (name, data) => packets.push({ name, data })
  bot.getControlState = () => false
  bot.lookAt = async () => {}
  bot.getEquipmentDestSlot = () => 45
  bot.inventory = { slots: [], items: () => [] }
  bot.health = 20
  bot.pathfinder = { setMovements: () => {}, setGoal: () => {}, stop: () => {} }
  require('mineflayer/lib/plugins/entities')(bot)
  bot._client.emit('login', { entityId: 900 })
  bot.entity.position.set(0, 64, 0)
  bot._client.emit('spawn_entity', { entityId: 42, objectUUID: '00000000-0000-0000-0000-000000000042',
    type: bot.registry.entitiesByName.zombie.internalId, x: 2, y: 64, z: 0, yaw: 0, pitch: 0 })
  assert.equal(bot.entities[42].type, 'hostile')
  const { PVP } = require('mineflayer-pvp/lib/PVP')
  bot.pvp = new PVP(bot)
  const combat = new CombatSkill({ bot, equipment: { equipBest: async () => ({}) }, policy: { developerMode: true }, record: () => {}, changed: () => {} })
  const abort = new AbortController()
  const work = combat.guardDescriptor().execute({ self: true, player: 'Atria', radius: 24 },
    { signal: abort.signal, assertActive: () => abort.signal.throwIfAborted(), update: () => {} })
  await combat._guardTick(Date.now())
  assert.equal(bot.pvp.target.id, 42)
  bot.pvp.update()
  await new Promise(resolve => setImmediate(resolve))
  assert.equal(packets.some(packet => (packet.name === 'use_entity' && packet.data.target === 42 && packet.data.mouse === 1) ||
    (packet.name === 'attack' && packet.data.entityId === 42)), true)
  abort.abort()
  await assert.rejects(work)
})

for (const version of ['1.8.9', '1.16.5', '1.21.11']) {
  test(`perception and combat agree on installed ${version} entity data`, () => {
    const registry = minecraftData(version)
    for (const name of ['zombie', 'skeleton', 'creeper', 'spider']) {
      const entity = { ...versionEntity(registry, name), position: new Vec3(3, 64, 0) }
      assert.ok(entity.type, 'Use real version metadata, not a made-up universal mob type')
      assert.equal(isHostile(entity), true, `${version} ${name}: ${entity.type}`)
    }
    for (const name of ['cow', 'villager', 'armor_stand']) {
      assert.equal(isHostile({ ...versionEntity(registry, name), position: new Vec3(3, 64, 0) }), false)
    }
    assert.equal(isHostile({ type: 'player', name: 'zombie', position: new Vec3(1, 64, 0) }, { developerMode: true }), false)
  })
}

test('self defense actually starts an attack on a modern hostile entity and reports its decision', async () => {
  const { bot, combat, events, abort, work } = startGuard()
  await combat._guardTick(Date.now())
  assert.equal(bot.attacked?.name, 'zombie')
  assert.equal(bot.attacked?.type, 'hostile')
  const world = buildWorldSnapshot({ bot, combat, survival: { enabled: true, isEating: false } })
  assert.equal(world.nearbyHostiles.length, 1)
  assert.equal(world.combat.reason, 'ENGAGING')
  assert.equal(events.some(event => event.type === 'combat_diagnostic' && event.data.hostileCount === 1), true)
  abort.abort()
  await assert.rejects(work, error => error.code === 'CANCELLED')
  assert.equal(bot.pvp.target, null)
})

test('guard waits for eating to finish instead of repeatedly replacing food with a weapon', async () => {
  let eating = true
  const { bot, combat, abort, work } = startGuard(() => !eating)
  await combat._guardTick(Date.now())
  assert.equal(bot.attacked, undefined)
  assert.equal(combat.diagnostics.reason, 'EATING')
  eating = false
  await combat._guardTick(Date.now() + 500)
  assert.equal(bot.attacked.name, 'zombie')
  abort.abort()
  await assert.rejects(work)
})

test('attack errors are visible and rate-limited, not retried every physics tick', async () => {
  const { bot, combat, abort, work } = startGuard()
  let calls = 0
  bot.pvp.attack = async () => { calls++; throw new Error('path unavailable') }
  const now = Date.now()
  await combat._guardTick(now)
  for (let i = 0; i < 20; i++) await combat._guardTick(now + 100)
  assert.equal(calls, 1)
  assert.equal(combat.diagnostics.reason, 'ATTACK_ERROR')
  abort.abort()
  await assert.rejects(work)
})

test('named-hostile policy is mode-aware and dead targets are excluded', () => {
  const mob = { ...minecraftData('1.21.11').entitiesByName.zombie, position: new Vec3(1, 64, 0), customName: 'Named zombie' }
  assert.equal(isHostile(mob), false)
  assert.equal(isHostile(mob, { developerMode: true }), true)
  assert.equal(isHostile({ ...mob, isValid: false }, { developerMode: true }), false)
  assert.equal(isHostile({ ...mob, health: 0 }, { developerMode: true }), false)
})

function startGuard (canAct = () => true) {
  const bot = new EventEmitter()
  bot.registry = minecraftData('1.21.11')
  bot.entity = { id: 900, type: 'player', position: new Vec3(0, 64, 0) }
  bot.health = 20
  bot.entities = { 1: { ...bot.registry.entitiesByName.zombie, id: 1, position: new Vec3(3, 64, 0) } }
  bot.pathfinder = { setGoal: () => {} }
  bot.pvp = { target: null, attack: async target => { bot.attacked = target; bot.pvp.target = target }, forceStop: () => { bot.pvp.target = null } }
  const events = []
  const combat = new CombatSkill({ bot, equipment: { equipBest: async () => ({ weapon: 'wooden_sword' }) }, policy: { developerMode: true }, canAct,
    record: (type, message, data) => events.push({ type, message, data }), changed: () => {} })
  const abort = new AbortController()
  const context = { signal: abort.signal, assertActive: () => { if (abort.signal.aborted) throw new Error('cancelled') }, update: () => {} }
  const descriptor = combat.guardDescriptor()
  const work = descriptor.execute(descriptor.normalize({ player: 'Atria', self: true }), context)
  return { bot, combat, events, abort, work }
}

function versionEntity (registry, name) {
  const data = registry.entitiesArray.find(entity => entity.name.toLowerCase().replaceAll('_', '') === name.replaceAll('_', ''))
  assert.ok(data, `Version registry contains ${name}`)
  return data
}
