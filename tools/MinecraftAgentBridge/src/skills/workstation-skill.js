'use strict'

const { Vec3 } = require('vec3')
const { inventoryCounts, inventoryDelta, vectorSnapshot, delay, taskFailure } = require('./helpers')

const WORKSTATIONS = new Set(['crafting_table', 'furnace'])
const REPLACEABLE_GROUND_COVER = new Set([
  'short_grass', 'tall_grass', 'fern', 'large_fern', 'dead_bush', 'snow',
  'vine', 'glow_lichen', 'leaf_litter', 'pink_petals', 'wildflowers', 'bush'
])

function createWorkstationSkill ({ bot, policy = {} }) {
  return {
    id: 'place_workstation',
    description: '只在角色相邻的安全空地放置工作台或熔炉',
    risk: 'green',
    timeoutMs: 15000,
    normalize: input => {
      if (!policy.developerMode) return normalizeWorkstationRequest(input)
      const item = String(input?.item || '').trim().toLowerCase()
      if (!/^[a-z0-9_]{1,64}$/.test(item) || !bot.registry?.blocksByName?.[item]) throw new Error('当前版本不存在这个可放置方块。')
      return { item }
    },
    execute: async (options, context) => {
      const blockData = bot.registry?.blocksByName?.[options.item]
      if (!blockData) throw taskFailure('UNSUPPORTED_VERSION', `当前版本不存在 ${options.item}。`)
      const existing = WORKSTATIONS.has(options.item) && bot.findBlock?.({ matching: blockData.id, maxDistance: 12 })
      if (existing) {
        return {
          message: `附近已经有可用的 ${options.item}。`,
          effects: { item: options.item, reused: true, position: vectorSnapshot(existing.position) }
        }
      }
      const inventoryItem = (bot.inventory?.items?.() || []).find(item => item.name === options.item)
      if (!inventoryItem) throw taskFailure('MATERIAL_MISSING', `背包中没有可以放置的 ${options.item}。`, true)
      const placement = findAdjacentPlacement(bot)
      if (!placement) throw taskFailure('NO_SAFE_PLACEMENT', `身边没有适合放置 ${options.item} 的安全空位。`, true)

      const before = inventoryCounts(bot)
      context.update({ phase: 'placing_workstation', item: options.item }, `正在身边放置 ${options.item}。`)
      if (!isAir(placement.targetBlock.name)) {
        if (!bot.dig) throw taskFailure('NO_SAFE_PLACEMENT', `目标位置的 ${placement.targetBlock.name} 无法安全清理。`, true)
        context.update({ phase: 'clearing_placement', item: options.item }, `正在清理放置位置的一小块 ${placement.targetBlock.name}。`)
        await bot.dig(placement.targetBlock)
        context.assertActive()
        const cleared = await waitForAir(bot, placement.target, context)
        if (!cleared) throw taskFailure('POSTCONDITION_FAILED', `放置位置的 ${placement.targetBlock.name} 没有被安全清理。`, true)
      }
      await bot.equip(inventoryItem, 'hand')
      context.assertActive()
      await bot.placeBlock(placement.reference, new Vec3(0, 1, 0))
      context.assertActive()
      const placed = await waitForPlacedBlock(bot, placement.target, options.item, context)
      if (!placed || placed.name !== options.item) {
        throw taskFailure('POSTCONDITION_FAILED', `${options.item} 放置调用结束，但目标位置没有出现对应方块。`, true)
      }
      return {
        message: `已放置 ${options.item}。`,
        effects: {
          item: options.item,
          reused: false,
          position: vectorSnapshot(placement.target),
          inventoryDelta: inventoryDelta(before, inventoryCounts(bot))
        }
      }
    }
  }
}

function normalizeWorkstationRequest (input) {
  const item = String(input?.item || '').trim().toLowerCase()
  if (!WORKSTATIONS.has(item)) throw new Error('只允许放置工作台或熔炉。')
  return { item }
}

function findAdjacentPlacement (bot) {
  const origin = bot.entity?.position
  if (!origin || !bot.blockAt) return null
  const offsets = [
    [1, 0], [-1, 0], [0, 1], [0, -1],
    [1, 1], [1, -1], [-1, 1], [-1, -1],
    [2, 0], [-2, 0], [0, 2], [0, -2]
  ]
  for (const [x, z] of offsets) {
    const referencePosition = origin.offset(x, -1, z).floored?.() || origin.offset(x, -1, z)
    const targetPosition = referencePosition.offset(0, 1, 0)
    const reference = bot.blockAt(referencePosition)
    const target = bot.blockAt(targetPosition)
    if (!reference || reference.boundingBox === 'empty') continue
    if (!target || (!isAir(target.name) && !REPLACEABLE_GROUND_COVER.has(target.name))) continue
    return { reference, target: targetPosition, targetBlock: target }
  }
  return null
}

async function waitForPlacedBlock (bot, target, expectedName, context) {
  const deadline = Date.now() + 2000
  do {
    context.assertActive()
    const placed = bot.blockAt(target)
    if (placed?.name === expectedName) return placed
    await delay(100)
  } while (Date.now() < deadline)
  return bot.blockAt(target)
}

async function waitForAir (bot, target, context) {
  const deadline = Date.now() + 1000
  do {
    context.assertActive()
    if (isAir(bot.blockAt(target)?.name)) return true
    await delay(80)
  } while (Date.now() < deadline)
  return isAir(bot.blockAt(target)?.name)
}

function isAir (name) {
  return name === 'air' || name === 'cave_air' || name === 'void_air'
}

module.exports = { createWorkstationSkill, normalizeWorkstationRequest, WORKSTATIONS, REPLACEABLE_GROUND_COVER }
