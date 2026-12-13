'use strict'

const { normalizePlayerName } = require('../validation')
const { inventoryCounts, inventoryDelta, itemCount, delay, taskFailure } = require('./helpers')

function createGiveItemSkill ({ bot, GoalNear, policy, restoreNavigation }) {
  return {
    id: 'give_item',
    description: 'Developer Mode：走到玩家身边并丢出指定背包物品',
    risk: 'developer',
    timeoutMs: 30000,
    normalize: input => {
      requireDeveloperMode(policy)
      const item = String(input?.item || '').trim().toLowerCase()
      if (!/^[a-z0-9_]{1,64}$/.test(item)) throw new Error('物品技术名称无效。')
      const count = Number(input?.count ?? 1)
      if (!Number.isInteger(count) || count < 1 || count > 64) throw new Error('交付数量必须在 1–64 之间。')
      return { item, count, player: normalizePlayerName(input?.player) }
    },
    execute: async (options, context) => {
      requireDeveloperMode(policy)
      const player = bot.players?.[options.player]?.entity
      if (!player) throw taskFailure('PLAYER_NOT_VISIBLE', `当前看不到玩家 ${options.player}。`, true)
      const itemData = bot.registry?.itemsByName?.[options.item]
      if (!itemData) throw taskFailure('UNSUPPORTED_VERSION', `当前版本不存在 ${options.item}。`)
      const available = itemCount(bot, options.item)
      if (available < options.count) throw taskFailure('ITEM_MISSING', `背包只有 ${options.item} × ${available}，不足 ${options.count}。`, true)
      if (bot.entity.position.distanceTo(player.position) > 3) {
        context.update({ phase: 'moving_to_player', player: options.player }, `正在靠近 ${options.player}。`)
        restoreNavigation?.()
        await bot.pathfinder.goto(new GoalNear(player.position.x, player.position.y, player.position.z, 2))
      }
      context.assertActive()
      const livePlayer = bot.players?.[options.player]?.entity
      if (!livePlayer || bot.entity.position.distanceTo(livePlayer.position) > 3) {
        throw taskFailure('PLAYER_MOVED', '玩家已经离开交付位置，请靠近后再试。', true)
      }
      const before = inventoryCounts(bot)
      await bot.lookAt?.(livePlayer.position.offset(0, 1, 0), true)
      context.assertActive()
      await bot.toss(itemData.id, null, options.count)
      await delay(150)
      context.assertActive()
      const removed = available - itemCount(bot, options.item)
      if (removed < options.count) throw taskFailure('POSTCONDITION_FAILED', `没有成功丢出足够的 ${options.item}。`, true)
      return { message: `已在 ${options.player} 身边丢出 ${options.item} × ${removed}。`, effects: { player: options.player, item: options.item, count: removed, inventoryDelta: inventoryDelta(before, inventoryCounts(bot)) } }
    }
  }
}

function requireDeveloperMode (policy) {
  if (!policy?.developerMode) throw new Error('这个动作需要先开启 Developer Mode。')
}

module.exports = { createGiveItemSkill }
