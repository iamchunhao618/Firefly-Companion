'use strict'

const { normalizeBoolean } = require('../validation')

const SAFE_FOOD_SCORES = new Map([
  ['golden_carrot', 20], ['cooked_beef', 19], ['cooked_porkchop', 18],
  ['cooked_mutton', 16], ['cooked_chicken', 15], ['cooked_rabbit', 14],
  ['bread', 13], ['baked_potato', 12], ['carrot', 9], ['apple', 8],
  ['melon_slice', 5], ['sweet_berries', 4]
])

class SurvivalController {
  constructor ({ bot, record, changed, canEat }) {
    this.bot = bot
    this.record = record
    this.changed = changed
    this.canEat = canEat
    this.enabled = true
    this.isEating = false
    this.lastTick = 0
    this._physicsTick = () => this._onPhysicsTick()
  }

  configure () {
    this.bot.on('physicsTick', this._physicsTick)
  }

  dispose () {
    this.bot.off?.('physicsTick', this._physicsTick)
  }

  descriptor () {
    return {
      id: 'set_auto_eat',
      description: '开启或关闭安全食物白名单自动进食',
      risk: 'green',
      timeoutMs: 5000,
      normalize: input => ({ enabled: normalizeBoolean(input?.enabled, true) }),
      execute: async (options, context) => {
        this.enabled = options.enabled
        context.update({ phase: 'configured', enabled: this.enabled }, this.enabled ? '自动进食已开启。' : '自动进食已关闭。')
        this.changed()
        return {
          message: this.enabled ? '自动进食已开启。' : '自动进食已关闭。',
          effects: { enabled: this.enabled }
        }
      }
    }
  }

  _onPhysicsTick () {
    const now = Date.now()
    if (now - this.lastTick < 500) return
    this.lastTick = now
    if (!this.enabled || this.isEating || !this.canEat()) return
    if (Number(this.bot.food) <= 14 || Number(this.bot.health) <= 10) void this._maybeAutoEat()
  }

  async _maybeAutoEat () {
    const food = (this.bot.inventory?.items?.() || [])
      .filter(item => SAFE_FOOD_SCORES.has(item.name))
      .sort((left, right) => SAFE_FOOD_SCORES.get(right.name) - SAFE_FOOD_SCORES.get(left.name))[0]
    if (!food) return
    this.isEating = true
    const previous = this.bot.heldItem
    this.changed()
    try {
      if (this.bot.pvp?.target) this.bot.pvp.forceStop?.()
      await this.bot.equip(food, 'hand')
      await this.bot.consume()
      this.record('survival', `自动吃下了 ${food.displayName || food.name}。`)
      if (previous && (this.bot.inventory?.items?.() || []).some(item => item.slot === previous.slot)) {
        await this.bot.equip(previous, 'hand')
      }
    } catch (error) {
      this.record('survival_error', `自动进食失败：${String(error?.message || error).slice(0, 200)}`)
    } finally {
      this.isEating = false
      this.changed()
    }
  }
}

module.exports = { SurvivalController, SAFE_FOOD_SCORES }
