'use strict'

const {
  COLLECTABLE_GROUPS,
  normalizeCollectRequest
} = require('../validation')
const {
  inventoryCounts,
  inventoryDelta,
  blockPositionKey,
  delay,
  taskFailure
} = require('./helpers')

const BLOCK_DROPS = new Map([
  ['stone', ['cobblestone', 'stone']],
  ['gravel', ['gravel', 'flint']],
  ['clay', ['clay_ball', 'clay']],
  ['coal_ore', ['coal', 'coal_ore']],
  ['deepslate_coal_ore', ['coal', 'deepslate_coal_ore']],
  ['iron_ore', ['raw_iron', 'iron_ore']],
  ['deepslate_iron_ore', ['raw_iron', 'deepslate_iron_ore']],
  ['copper_ore', ['raw_copper', 'copper_ore']],
  ['deepslate_copper_ore', ['raw_copper', 'deepslate_copper_ore']],
  ['gold_ore', ['raw_gold', 'gold_ore']],
  ['deepslate_gold_ore', ['raw_gold', 'deepslate_gold_ore']],
  ['redstone_ore', ['redstone', 'redstone_ore']],
  ['deepslate_redstone_ore', ['redstone', 'deepslate_redstone_ore']],
  ['lapis_ore', ['lapis_lazuli', 'lapis_ore']],
  ['deepslate_lapis_ore', ['lapis_lazuli', 'deepslate_lapis_ore']],
  ['diamond_ore', ['diamond', 'diamond_ore']],
  ['deepslate_diamond_ore', ['diamond', 'deepslate_diamond_ore']],
  ['emerald_ore', ['emerald', 'emerald_ore']],
  ['deepslate_emerald_ore', ['emerald', 'deepslate_emerald_ore']],
  ['nether_quartz_ore', ['quartz', 'nether_quartz_ore']],
  ['nether_gold_ore', ['gold_nugget', 'nether_gold_ore']],
])

function createCollectSkill ({ bot, GoalNear, GoalLookAtBlock, GoalFollow, restoreNavigation, defenseRevision = () => 0, policy = {} }) {
  return {
    id: 'collect',
    description: '在限定半径内寻找、接近、挖掘并拾取白名单方块',
    risk: 'green',
    timeoutMs: 150000,
    maxRetries: 1,
    normalize: input => normalizeCollectRequest(input, policy.developerMode),
    execute: async (options, context) => {
      const before = inventoryCounts(bot)
      const requestedNames = COLLECTABLE_GROUPS.get(options.block) || [options.block]
      const blockIds = requestedNames
        .map(name => bot.registry?.blocksByName?.[name]?.id)
        .filter(Number.isInteger)
      if (blockIds.length === 0) {
        throw taskFailure('UNSUPPORTED_VERSION', `当前 Minecraft 版本不存在采集目标 ${options.block}。`)
      }

      const matching = blockIds.length === 1 ? blockIds[0] : blockIds
      const attempted = new Set()
      let completed = 0
      let lastFailure = ''
      let lastFailureCode = ''
      let searchDistance = options.maxDistance
      const origin = bot.entity.position.clone?.() || bot.entity.position
      const maximumDistance = policy.developerMode ? 128 : 64
      while (completed < options.count) {
        context.assertActive()
        await context.checkpoint?.()
        context.update({ phase: 'searching', completed, requested: options.count, searchDistance }, `正在 ${searchDistance} 格内寻找 ${options.block}（${completed}/${options.count}）。`)
        const positions = bot.findBlocks?.({
          point: origin,
          matching,
          // Apply position filtering after palette matching, so failed nearby
          // candidates cannot crowd all farther targets out of the result cap.
          useExtraInfo: block => !attempted.has(blockPositionKey(block.position)),
          maxDistance: searchDistance,
          count: Math.min(128, Math.max(32, (options.count - completed) * 8))
        }) || []
        const targets = positions
          .map(position => bot.blockAt(position))
          .filter(block => block && requestedNames.includes(block.name) && block.diggable !== false)
          .filter(block => !attempted.has(blockPositionKey(block.position)))
          .sort((left, right) => compareCollectionTargets(bot, left, right))
        if (targets.length === 0) {
          if (searchDistance < maximumDistance) {
            searchDistance = Math.min(maximumDistance, searchDistance + 16)
            context.update({ phase: 'expanding_search', completed, searchDistance }, `当前范围没有合适目标，扩大到 ${searchDistance} 格再找一次。`)
            continue
          }
          break
        }

        let madeProgress = false
        let yielded = false
        for (const target of targets) {
          context.assertActive()
          attempted.add(blockPositionKey(target.position))
          try {
            let liveBlock = bot.blockAt(target.position)
            if (!liveBlock || !requestedNames.includes(liveBlock.name)) continue
            const distance = bot.entity?.position?.distanceTo?.(liveBlock.position) ?? Number.POSITIVE_INFINITY
            if (distance > 4.25 || bot.canSeeBlock?.(liveBlock) === false) {
              context.update({ phase: 'moving_to_block', completed, target: blockPositionKey(liveBlock.position) }, `正在接近第 ${completed + 1} 个目标。`)
              restoreNavigation?.()
              const goal = GoalLookAtBlock && bot.world
                ? new GoalLookAtBlock(liveBlock.position, bot.world, { reach: 4.25 })
                : new GoalNear(liveBlock.position.x, liveBlock.position.y, liveBlock.position.z, 2)
              const navigationRevision = defenseRevision()
              try {
                await bot.pathfinder.goto(goal)
              } catch (error) {
                context.assertActive()
                if (defenseRevision() === navigationRevision) throw error
              }
              context.assertActive()
              if (defenseRevision() !== navigationRevision) {
                attempted.delete(blockPositionKey(target.position))
                await context.checkpoint?.()
                yielded = true
                break
              }
              liveBlock = bot.blockAt(target.position)
              if (!liveBlock || !requestedNames.includes(liveBlock.name)) continue
            }
            context.update({ phase: 'collecting', completed, target: blockPositionKey(liveBlock.position) }, `正在采集 ${options.block}（${completed + 1}/${options.count}）。`)
            const inventoryBeforeTarget = inventoryCounts(bot)
            const expectedDrops = expectedDropNames(liveBlock.name, bot.registry)
            const nearbyDrops = []
            const trackDrop = entity => {
              const dropPosition = entity?.position
              const blockCenter = liveBlock.position.offset(0.5, 0.5, 0.5)
              if (dropPosition?.distanceTo?.(blockCenter) <= 2) nearbyDrops.push(entity)
            }
            bot.on?.('itemDrop', trackDrop)
            try {
              await bot.tool?.equipForBlock?.(liveBlock, { requireHarvest: true, getFromChest: false })
              context.assertActive()
              if (typeof liveBlock.canHarvest === 'function' && !liveBlock.canHarvest(bot.heldItem?.type ?? null)) {
                throw taskFailure('TOOL_MISSING', `当前装备无法采集 ${liveBlock.name}，需要合适工具。`, true)
              }
              if (!bot.dig) throw taskFailure('PLUGIN_UNAVAILABLE', 'Mineflayer 挖掘接口没有正确加载。')
              await bot.dig(liveBlock)
              context.assertActive()
              let acquired = await waitForExpectedDrop(bot, inventoryBeforeTarget, expectedDrops, context, 700)
              if (acquired <= 0) {
                context.update({ phase: 'collecting_drop', completed, target: blockPositionKey(liveBlock.position) }, `方块已经挖开，正在靠近掉落物。`)
                restoreNavigation?.()
                const drop = nearbyDrops.find(entity => entity?.isValid !== false)
                try {
                  if (drop && GoalFollow) {
                    await bot.pathfinder.goto(new GoalFollow(drop, 0))
                  } else {
                    await bot.pathfinder.goto(new GoalNear(liveBlock.position.x, liveBlock.position.y, liveBlock.position.z, 1))
                  }
                } catch (navigationError) {
                  acquired = await waitForExpectedDrop(bot, inventoryBeforeTarget, expectedDrops, context, 250)
                  if (acquired <= 0) throw navigationError
                }
                context.assertActive()
                if (acquired <= 0) acquired = await waitForExpectedDrop(bot, inventoryBeforeTarget, expectedDrops, context, 1800)
              }
              if (acquired <= 0) {
                lastFailure = `已挖开 ${liveBlock.name}，但靠近掉落点后背包仍没有 ${expectedDrops.join('/')}`
                context.update({ phase: 'verifying_collection', completed, target: blockPositionKey(liveBlock.position), expectedDrops }, `${lastFailure}；不会把这次尝试计为成功。`)
                break
              }
              completed += Math.min(acquired, options.count - completed)
              madeProgress = true
              break
            } finally {
              bot.off?.('itemDrop', trackDrop)
              if (!context.signal.aborted) restoreNavigation?.()
            }
          } catch (error) {
            context.assertActive()
            lastFailure = String(error?.message || error).replace(/[\0\r\n]+/g, ' ').slice(0, 200)
            lastFailureCode = typeof error?.code === 'string' ? error.code : ''
          }
        }
        if (!yielded && !madeProgress && (lastFailure.includes('背包仍没有') || searchDistance >= maximumDistance)) break
      }

      const effects = {
        requested: options.count,
        collectedBlocks: completed,
        searchedDistance: searchDistance,
        inventoryDelta: inventoryDelta(before, inventoryCounts(bot))
      }
      if (completed === 0) {
        throw taskFailure(
          lastFailureCode || (lastFailure.includes('背包仍没有') ? 'POSTCONDITION_FAILED' : positionsFailureCode(lastFailure)),
          `在 ${searchDistance} 格已加载范围内未能采集 ${options.block}（尝试 ${attempted.size} 个候选）${lastFailure ? `；最近一次尝试：${lastFailure}` : '；未发现可挖掘目标'}，这不代表范围外没有资源。`,
          true,
          effects
        )
      }
      if (completed < options.count) {
        throw taskFailure('PARTIAL_RESULT', `只成功采集 ${options.block} × ${completed}，其余目标不可到达。`, false, effects)
      }
      return { message: `采集完成：${options.block} × ${completed}。`, effects }
    }
  }
}

function expectedDropNames (blockName, registry) {
  const drops = (registry?.blocksByName?.[blockName]?.drops || [])
    .map(id => registry?.items?.[typeof id === 'number' ? id : id.drop]?.name)
    .filter(Boolean)
  return [...new Set([...(BLOCK_DROPS.get(blockName) || []), ...drops, blockName])]
}

async function waitForExpectedDrop (bot, before, names, context, timeoutMs) {
  const deadline = Date.now() + timeoutMs
  do {
    context.assertActive()
    const after = inventoryCounts(bot)
    const acquired = names.reduce((total, name) => total + Math.max(0, (after.get(name) || 0) - (before.get(name) || 0)), 0)
    if (acquired > 0) return acquired
    await delay(80)
  } while (Date.now() < deadline)
  return 0
}

function compareCollectionTargets (bot, left, right) {
  const origin = bot.entity?.position
  const leftVisible = bot.canSeeBlock?.(left) === false ? 1 : 0
  const rightVisible = bot.canSeeBlock?.(right) === false ? 1 : 0
  if (leftVisible !== rightVisible) return leftVisible - rightVisible
  const leftDistance = origin?.distanceTo?.(left.position) ?? Number.POSITIVE_INFINITY
  const rightDistance = origin?.distanceTo?.(right.position) ?? Number.POSITIVE_INFINITY
  const leftReachableNow = leftDistance <= 4.25 ? 0 : 1
  const rightReachableNow = rightDistance <= 4.25 ? 0 : 1
  if (leftReachableNow !== rightReachableNow) return leftReachableNow - rightReachableNow
  return leftDistance - rightDistance || left.position.y - right.position.y
}

function positionsFailureCode (message) {
  const value = String(message || '').toLowerCase()
  return value.includes('path') || value.includes('route') || value.includes('路径') ? 'NO_PATH' : 'TARGET_NOT_FOUND'
}

module.exports = { createCollectSkill }
