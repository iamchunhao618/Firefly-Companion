'use strict'

const { TaskError, safeText } = require('../task-protocol')

function inventoryCounts (bot) {
  const counts = new Map()
  for (const item of bot.inventory?.items?.() || []) {
    if (item?.name) counts.set(item.name, (counts.get(item.name) || 0) + (Number(item.count) || 0))
  }
  return counts
}

function inventoryDelta (before, after) {
  const names = new Set([...before.keys(), ...after.keys()])
  return [...names]
    .map(name => ({ item: name, count: (after.get(name) || 0) - (before.get(name) || 0) }))
    .filter(item => item.count !== 0)
    .sort((left, right) => left.item.localeCompare(right.item))
}

function itemCount (bot, name) {
  return inventoryCounts(bot).get(name) || 0
}

function safeEntityName (entity) {
  return String(entity?.name || entity?.mobType || '').trim().replace(/([a-z])([A-Z])/g, '$1_$2').toLowerCase().replace(/[^a-z0-9_]/g, '').slice(0, 64)
}

function blockPositionKey (position) {
  return position ? `${Math.floor(position.x)},${Math.floor(position.y)},${Math.floor(position.z)}` : 'unknown'
}

function vectorSnapshot (position) {
  return position ? { x: round(position.x, 2), y: round(position.y, 2), z: round(position.z, 2) } : null
}

function itemSnapshot (item) {
  return item ? { name: item.name || '', displayName: safeText(item.displayName || item.name, 80), count: finiteOrNull(item.count) } : null
}

function finiteOrNull (value) {
  const number = Number(value)
  return Number.isFinite(number) ? number : null
}

function round (value, digits) {
  if (!Number.isFinite(value)) return null
  const factor = 10 ** digits
  return Math.round(value * factor) / factor
}

function delay (milliseconds) {
  return new Promise(resolve => setTimeout(resolve, milliseconds))
}

function taskFailure (code, message, retryable = false, details = null) {
  return new TaskError(code, message, { retryable, details })
}

module.exports = {
  inventoryCounts,
  inventoryDelta,
  itemCount,
  safeEntityName,
  blockPositionKey,
  vectorSnapshot,
  itemSnapshot,
  finiteOrNull,
  round,
  delay,
  taskFailure
}
