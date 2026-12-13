'use strict'

const { normalizeCraftRequest } = require('../validation')
const { inventoryCounts, inventoryDelta, itemCount, delay, taskFailure } = require('./helpers')

function createCraftSkill ({ bot, GoalNear, policy = {} }) {
  return {
    id: 'craft',
    description: '使用当前背包和附近工作台合成白名单物品，并验证背包变化',
    risk: 'green',
    timeoutMs: 45000,
    normalize: input => normalizeCraftRequest(input, policy.developerMode),
    execute: async (options, context) => {
      const itemData = bot.registry?.itemsByName?.[options.item]
      if (!itemData) throw taskFailure('UNSUPPORTED_VERSION', `当前 Minecraft 版本不存在物品 ${options.item}。`)
      const before = inventoryCounts(bot)
      const beforeCount = itemCount(bot, options.item)
      context.update({ phase: 'checking_recipe', item: options.item, requested: options.count }, `正在检查 ${options.item} 的配方和材料。`)

      let table = null
      let recipes = bot.recipesFor?.(itemData.id, null, options.count, null) || []
      if (recipes.length === 0) {
        const tableData = bot.registry?.blocksByName?.crafting_table
        table = tableData ? bot.findBlock?.({ matching: tableData.id, maxDistance: 12 }) : null
        if (table) recipes = bot.recipesFor?.(itemData.id, null, options.count, table) || []
      }
      if (recipes.length === 0) {
        throw taskFailure(
          'MATERIAL_OR_WORKSTATION_MISSING',
          `当前材料不足，或附近没有完成 ${options.item} 所需的工作台。`,
          true,
          { item: options.item, requested: options.count, craftingTableFound: Boolean(table) }
        )
      }
      if (table && bot.entity.position.distanceTo(table.position) > 4) {
        context.update({ phase: 'moving_to_table' }, '正在前往附近的工作台。')
        await bot.pathfinder.goto(new GoalNear(table.position.x, table.position.y, table.position.z, 3))
        context.assertActive()
      }
      const recipe = recipes[0]
      const outputPerCraft = Math.max(1, Number(recipe.result?.count) || 1)
      const executions = Math.ceil(options.count / outputPerCraft)
      context.update({ phase: 'crafting', executions }, `正在合成 ${options.item}。`)
      await bot.craft(recipe, executions, table)
      context.assertActive()
      await delay(80)

      const afterCount = itemCount(bot, options.item)
      const produced = Math.max(0, afterCount - beforeCount)
      const effects = { item: options.item, requested: options.count, produced, inventoryDelta: inventoryDelta(before, inventoryCounts(bot)) }
      if (afterCount < beforeCount + options.count) {
        throw taskFailure('POSTCONDITION_FAILED', `合成调用已经结束，但背包中没有增加足够的 ${options.item}。`, true, effects)
      }
      return { message: `合成完成：${options.item} × ${produced}。`, effects }
    }
  }
}

module.exports = { createCraftSkill }
