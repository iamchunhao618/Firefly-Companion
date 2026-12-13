'use strict'

const { COLLECTABLE_BLOCKS } = require('./validation')
const { isHostile } = require('./entity-policy')
const { safeEntityName, vectorSnapshot, itemSnapshot, finiteOrNull, round } = require('./skills/helpers')

function buildWorldSnapshot ({ bot, survival, combat }) {
  const entities = nearbyEntities(bot, combat.policy?.developerMode ? 32 : 24, combat.policy)
  return {
    autoEatEnabled: survival.enabled,
    isEating: survival.isEating,
    guard: combat.snapshot(),
    combat: combat.diagnostics || null,
    heldItem: itemSnapshot(bot.heldItem),
    experience: bot.experience
      ? { level: finiteOrNull(bot.experience.level), progress: finiteOrNull(bot.experience.progress), points: finiteOrNull(bot.experience.points) }
      : null,
    time: bot.time
      ? { day: finiteOrNull(bot.time.day), timeOfDay: finiteOrNull(bot.time.timeOfDay), isDay: Boolean(bot.time.isDay) }
      : null,
    raining: Boolean(bot.isRaining),
    nearbyEntities: entities,
    nearbyHostiles: entities.filter(entity => entity.hostile),
    nearbyResources: nearbyResources(bot, 32, 120)
  }
}

function nearbyEntities (bot, radius, policy) {
  const origin = bot.entity?.position
  if (!origin) return []
  return Object.values(bot.entities || {})
    .filter(entity => entity && entity !== bot.entity && entity.position)
    .map(entity => ({
      id: finiteOrNull(entity.id),
      name: safeEntityName(entity),
      displayName: String(entity.displayName || entity.username || safeEntityName(entity)).replace(/[\0\r\n]+/g, ' ').slice(0, 60),
      type: String(entity.type || '').replace(/[^a-zA-Z0-9_]/g, '').slice(0, 30),
      hostile: isHostile(entity, policy),
      distance: round(origin.distanceTo(entity.position), 1),
      position: vectorSnapshot(entity.position),
      health: finiteOrNull(entity.health)
    }))
    .filter(entity => entity.distance !== null && entity.distance <= radius)
    .sort((left, right) => left.distance - right.distance)
    .slice(0, 40)
}

function nearbyResources (bot, radius, maximum) {
  const ids = [...COLLECTABLE_BLOCKS]
    .map(name => bot.registry?.blocksByName?.[name]?.id)
    .filter(Number.isInteger)
  if (ids.length === 0 || !bot.findBlocks) return []
  const positions = bot.findBlocks({ matching: ids, maxDistance: radius, count: maximum }) || []
  const counts = new Map()
  for (const position of positions) {
    const name = bot.blockAt(position)?.name
    if (name && COLLECTABLE_BLOCKS.has(name)) counts.set(name, (counts.get(name) || 0) + 1)
  }
  return [...counts.entries()]
    .map(([name, count]) => ({ name, count }))
    .sort((left, right) => right.count - left.count || left.name.localeCompare(right.name))
}

module.exports = { buildWorldSnapshot }
