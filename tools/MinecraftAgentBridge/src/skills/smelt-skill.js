'use strict'

const { inventoryCounts, inventoryDelta, itemCount, delay, taskFailure } = require('./helpers')

function createSmeltSkill ({ bot, GoalNear }) {
  return {
    id: 'smelt',
    description: '使用附近熔炉把生铁或铁矿熔炼成铁锭，数量和燃料均受限',
    risk: 'green',
    timeoutMs: 120000,
    normalize: normalizeSmeltRequest,
    execute: async (options, context) => {
      const outputData = bot.registry?.itemsByName?.[options.item]
      if (!outputData) throw taskFailure('UNSUPPORTED_VERSION', `当前版本不存在 ${options.item}。`)
      const furnaceData = bot.registry?.blocksByName?.furnace
      const furnaceBlock = furnaceData ? bot.findBlock?.({ matching: furnaceData.id, maxDistance: 12 }) : null
      if (!furnaceBlock) throw taskFailure('WORKSTATION_MISSING', '附近没有可用熔炉。', true)
      if (!bot.openFurnace) throw taskFailure('PLUGIN_UNAVAILABLE', 'Mineflayer 熔炉接口没有正确加载。')

      const inputName = chooseInput(bot, options.item)
      const input = (bot.inventory?.items?.() || []).find(item => item.name === inputName && item.count >= options.count)
      if (!input) throw taskFailure('MATERIAL_MISSING', `背包中没有足够的 ${inputName}。`, true)
      const fuelCount = Math.max(1, Math.ceil(options.count / 8))
      const fuel = (bot.inventory?.items?.() || []).find(item => ['coal', 'charcoal'].includes(item.name) && item.count >= fuelCount)
      if (!fuel) throw taskFailure('FUEL_MISSING', `至少需要煤或木炭 × ${fuelCount}。`, true)

      if (bot.entity.position.distanceTo(furnaceBlock.position) > 4) {
        context.update({ phase: 'moving_to_furnace' }, '正在前往熔炉。')
        await bot.pathfinder.goto(new GoalNear(furnaceBlock.position.x, furnaceBlock.position.y, furnaceBlock.position.z, 3))
        context.assertActive()
      }

      const before = inventoryCounts(bot)
      const beforeCount = itemCount(bot, options.item)
      let furnace = null
      try {
        context.update({ phase: 'opening_furnace' }, '正在打开熔炉。')
        furnace = await bot.openFurnace(furnaceBlock)
        context.assertActive()
        const existingInput = furnace.inputItem?.()
        const existingOutput = furnace.outputItem?.()
        if (existingInput || existingOutput) {
          throw taskFailure('WORKSTATION_BUSY', '这个熔炉已有输入或产物，为避免拿走其他玩家的物品，任务已停止。', true)
        }
        await furnace.putInput(input.type, input.metadata ?? null, options.count)
        context.assertActive()
        await furnace.putFuel(fuel.type, fuel.metadata ?? null, fuelCount)
        context.assertActive()
        context.update({ phase: 'smelting', completed: 0, requested: options.count }, `正在熔炼 ${options.item}（0/${options.count}）。`)

        const deadline = Date.now() + Math.min(100000, options.count * 12000 + 10000)
        while (Date.now() < deadline) {
          await delay(500)
          context.assertActive()
          const output = furnace.outputItem?.()
          const ready = output?.name === options.item ? Number(output.count) || 0 : 0
          if (ready >= options.count) break
          if (ready > 0) context.update({ phase: 'smelting', completed: ready, requested: options.count }, `正在熔炼 ${options.item}（${ready}/${options.count}）。`)
        }
        const output = furnace.outputItem?.()
        if (!output || output.name !== options.item || Number(output.count) < options.count) {
          throw taskFailure('SMELT_TIMEOUT', `熔炉没有在安全时限内产出 ${options.item} × ${options.count}。`, true)
        }
        await furnace.takeOutput()
        context.assertActive()
      } finally {
        // Never scoop up an already-busy furnace on failure, or perform late
        // inventory writes after cancellation. Deposited input stays in it.
        try { if (furnace && (!context.signal.aborted || bot.currentWindow === furnace)) furnace.close?.() } catch {}
      }

      await delay(80)
      const produced = Math.max(0, itemCount(bot, options.item) - beforeCount)
      const effects = { item: options.item, produced, inventoryDelta: inventoryDelta(before, inventoryCounts(bot)) }
      if (produced < options.count) {
        throw taskFailure('POSTCONDITION_FAILED', `熔炼结束，但背包中没有增加足够的 ${options.item}。`, true, effects)
      }
      return { message: `熔炼完成：${options.item} × ${produced}。`, effects }
    }
  }
}

function normalizeSmeltRequest (input) {
  const item = String(input?.item || '').trim().toLowerCase()
  if (item !== 'iron_ingot') throw new Error('当前熔炼白名单只开放铁锭。')
  const count = Number(input?.count ?? 1)
  if (!Number.isInteger(count) || count < 1 || count > 16) throw new Error('熔炼数量必须在 1–16 之间。')
  return { item, count }
}

function chooseInput (bot, output) {
  if (output === 'iron_ingot' && bot.registry?.itemsByName?.raw_iron) return 'raw_iron'
  return 'iron_ore'
}

module.exports = { createSmeltSkill, normalizeSmeltRequest }
