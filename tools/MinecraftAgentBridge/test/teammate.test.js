'use strict'

const assert = require('node:assert/strict')
const test = require('node:test')
const { Vec3 } = require('vec3')
const { TeammateBehavior, detectTeammateEvents } = require('../src/teammate')

const fresh = () => ({ lastFired: new Map(), seenOres: new Map() })
const obs = (overrides = {}) => ({
  ownerName: 'Alex',
  ownerHealth: 20,
  ownerDistance: 4,
  botHealth: 20,
  timeOfDay: 6000,
  raining: false,
  hostilesNearOwner: [],
  rareOres: [],
  ...overrides
})
const kinds = events => events.map(event => event.kind)

test('teammate events: health, danger and death of the player', () => {
  const state = fresh()
  assert.deepEqual(kinds(detectTeammateEvents(obs(), obs({ ownerHealth: 15 }), 1000, state)), ['owner_hurt'])
  assert.deepEqual(kinds(detectTeammateEvents(obs({ ownerHealth: 15 }), obs({ ownerHealth: 10 }), 2000, state)), [],
    'a second hit inside the cooldown stays quiet')
  assert.deepEqual(kinds(detectTeammateEvents(obs({ ownerHealth: 10 }), obs({ ownerHealth: 5 }), 3000, state)), ['owner_low_health'])
  assert.deepEqual(kinds(detectTeammateEvents(obs({ ownerHealth: 5 }), obs({ ownerHealth: 0 }), 4000, state)), ['owner_died'])
  const danger = detectTeammateEvents(obs(), obs({ hostilesNearOwner: ['Zombie', 'Creeper'] }), 5000, state)
  assert.deepEqual(kinds(danger), ['hostile_near_owner'])
  assert.match(danger[0].message, /Zombie、Creeper/)
  assert.equal(danger[0].priority, 'high')
  assert.deepEqual(kinds(detectTeammateEvents(obs({ hostilesNearOwner: ['Zombie'] }), obs({ hostilesNearOwner: ['Zombie'] }), 6000, state)), [],
    'the same monsters still being there is not news')
  assert.deepEqual(kinds(detectTeammateEvents(obs({ botHealth: 12 }), obs({ botHealth: 5 }), 7000, state)), ['bot_low_health'])
})

test('teammate events: day cycle, weather, distance and rare ores', () => {
  const state = fresh()
  assert.deepEqual(kinds(detectTeammateEvents(obs({ timeOfDay: 12000 }), obs({ timeOfDay: 12600 }), 1000, state)), ['nightfall'])
  assert.deepEqual(kinds(detectTeammateEvents(obs({ timeOfDay: 23900 }), obs({ timeOfDay: 400 }), 2000, state)), ['daybreak'])
  assert.deepEqual(kinds(detectTeammateEvents(obs({ raining: false }), obs({ raining: true }), 3000, state)), ['rain_start'])
  assert.deepEqual(kinds(detectTeammateEvents(obs({ ownerDistance: 30 }), obs({ ownerDistance: 60 }), 4000, state)), ['owner_far'])
  const ore = { name: 'deepslate_diamond_ore', x: 10, y: -50, z: 3, distance: 7.2 }
  const found = detectTeammateEvents(obs(), obs({ rareOres: [ore] }), 5000, state)
  assert.deepEqual(kinds(found), ['rare_ore'])
  assert.match(found[0].message, /钻石矿/)
  assert.deepEqual(kinds(detectTeammateEvents(obs(), obs({ rareOres: [ore] }), 900000, state)), [], 'the same ore block is announced once')
  assert.deepEqual(kinds(detectTeammateEvents(null, obs(), 6000, fresh())), [], 'the first observation has nothing to compare with')
})

function fakeWorld ({ ownerAt = new Vec3(20, 64, 0), drops = [] } = {}) {
  const goals = []
  const looks = []
  const ownerEntity = { position: ownerAt, height: 1.62, username: 'Alex' }
  const bot = {
    username: 'March7_AI',
    entity: { position: new Vec3(0, 64, 0) },
    health: 20,
    time: { timeOfDay: 6000 },
    isRaining: false,
    players: { Alex: { username: 'Alex', entity: ownerEntity }, March7_AI: { username: 'March7_AI', entity: null } },
    entities: Object.fromEntries(drops.map((position, index) => [index + 100, { name: 'item', position }])),
    pathfinder: { setGoal: (goal, dynamic) => goals.push({ goal, dynamic }) },
    lookAt: position => { looks.push(position); return Promise.resolve() }
  }
  return { bot, goals, looks, ownerEntity }
}

class GoalFollow { constructor (entity, range) { this.kind = 'follow'; this.entity = entity; this.range = range } }
class GoalNear { constructor (x, y, z, range) { this.kind = 'near'; this.x = x; this.y = y; this.z = z; this.range = range } }

test('idle teammate follows a player who walks away, but never fights a running task', () => {
  const world = fakeWorld()
  let busy = true
  const records = []
  const teammate = new TeammateBehavior({
    getBot: () => world.bot,
    isBusy: () => busy,
    record: (type, message, data) => records.push({ type, message, data }),
    GoalFollow,
    GoalNear,
    isHostile: () => false,
    now: () => 1000
  })
  teammate.tick()
  assert.equal(world.goals.length, 0, 'a running task keeps the pathfinder')
  busy = false
  teammate.tick()
  assert.equal(world.goals.length, 1)
  assert.equal(world.goals[0].goal.kind, 'follow')
  assert.equal(world.goals[0].dynamic, true)
  assert.equal(teammate.snapshot().owner, 'Alex')
  teammate.tick()
  assert.equal(world.goals.length, 1, 'following is not restarted every tick')
  teammate.setEnabled(false)
  assert.equal(world.goals.at(-1).goal, null, 'turning the teammate off releases the pathfinder')
  assert.equal(records.at(-1).data.kind, 'autonomy')
})

test('idle teammate near the player picks up drops and looks at the player', () => {
  let now = 10000
  const world = fakeWorld({ ownerAt: new Vec3(2, 64, 1), drops: [new Vec3(3, 64, 2)] })
  const teammate = new TeammateBehavior({
    getBot: () => world.bot,
    isBusy: () => false,
    record: () => {},
    GoalFollow,
    GoalNear,
    isHostile: () => false,
    now: () => now
  })
  teammate.tick()
  assert.equal(world.goals.at(-1).goal.kind, 'near', 'walks over to a dropped item next to the player')
  world.bot.entities = {}
  now += 9000
  teammate.tick()
  assert.equal(world.looks.length, 1, 'with nothing to pick up it glances at the player')
})

test('teammate records danger near the player as a high-priority event', () => {
  const world = fakeWorld({ ownerAt: new Vec3(2, 64, 1) })
  const records = []
  const zombie = { name: 'zombie', displayName: 'Zombie', position: new Vec3(4, 64, 1) }
  const teammate = new TeammateBehavior({
    getBot: () => world.bot,
    isBusy: () => true,
    record: (type, message, data) => records.push({ type, message, data }),
    GoalFollow,
    GoalNear,
    isHostile: entity => entity.name === 'zombie',
    now: () => 1000
  })
  teammate.tick()
  world.bot.entities = { 7: zombie }
  teammate.tick()
  const event = records.find(item => item.data?.kind === 'hostile_near_owner')
  assert.ok(event, 'a zombie next to the player is noticed even while a task runs')
  assert.equal(event.data.priority, 'high')
})

test('live signals: the player getting hurt or dying, joining, and rare pickups are noticed', () => {
  const { EventEmitter } = require('node:events')
  const world = fakeWorld({ ownerAt: new Vec3(2, 64, 1) })
  const emitter = new EventEmitter()
  Object.assign(emitter, world.bot)
  const records = []
  let now = 1000
  const teammate = new TeammateBehavior({
    getBot: () => emitter,
    isBusy: () => true,
    record: (type, message, data) => records.push({ type, message, data }),
    GoalFollow,
    GoalNear,
    isHostile: () => false,
    now: () => now
  })
  teammate.attach(emitter)
  const owner = world.ownerEntity
  owner.type = 'player'
  emitter.emit('entityHurt', owner)
  emitter.emit('entityHurt', owner)
  assert.equal(records.filter(item => item.data.kind === 'owner_hurt').length, 1, 'a second hit right after is not repeated')
  now += 60000
  emitter.emit('messagestr', 'Alex was slain by Zombie', 'system')
  emitter.emit('messagestr', 'Bob was slain by Zombie', 'system')
  assert.equal(records.filter(item => item.data.kind === 'owner_died').length, 1, 'only the teammate\'s player counts')
  emitter.emit('playerJoined', { username: 'Alex' })
  assert.ok(records.some(item => item.data.kind === 'owner_joined'))
  emitter.emit('playerCollect', emitter.entity, { getDroppedItem: () => ({ name: 'diamond' }) })
  emitter.emit('playerCollect', emitter.entity, { getDroppedItem: () => ({ name: 'dirt' }) })
  assert.deepEqual(records.filter(item => item.data.kind === 'rare_item').map(item => item.data.item), ['diamond'])
  teammate.detach()
  emitter.emit('entityHurt', owner)
  assert.equal(emitter.listenerCount('entityHurt'), 0, 'detach removes every listener')
})
