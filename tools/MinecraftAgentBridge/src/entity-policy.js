'use strict'

const { HOSTILE_MOBS } = require('./validation')
const { safeEntityName } = require('./skills/helpers')

// Mineflayer copies minecraft-data's type verbatim. Modern versions use
// hostile/animal/passive, not a universal "mob" type. Share this contract
// between perception and action instead of duplicating a type-string check.
function isLivingNonPlayer (entity) {
  if (!entity || entity.isValid === false || !entity.position) return false
  if (entity.type === 'player' || entity.username || safeEntityName(entity) === 'player') return false
  if (typeof entity.health === 'number' && entity.health <= 0) return false
  return ['mob', 'hostile', 'animal', 'passive', 'ambient', 'water_creature'].includes(entity.type) ||
    HOSTILE_MOBS.has(safeEntityName(entity))
}

function isHostile (entity, policy = {}) {
  return isLivingNonPlayer(entity) && HOSTILE_MOBS.has(safeEntityName(entity)) &&
    (policy.developerMode || !hasCustomName(entity))
}

function hasCustomName (entity) {
  const value = entity?.customName || entity?.nametag
  return typeof value === 'string' ? value.trim().length > 0 : Boolean(value)
}

module.exports = { isHostile, isLivingNonPlayer }
