'use strict'

const WEAPON_SCORES = new Map([
  ['netherite_sword', 100], ['diamond_sword', 90], ['iron_sword', 80],
  ['stone_sword', 65], ['wooden_sword', 50], ['golden_sword', 45],
  ['netherite_axe', 85], ['diamond_axe', 78], ['iron_axe', 70],
  ['stone_axe', 55], ['wooden_axe', 40], ['golden_axe', 35]
])

class EquipmentSkill {
  constructor (bot) {
    this.bot = bot
  }

  descriptor () {
    return {
      id: 'equip_best',
      description: '穿上背包中的最佳护甲并装备最佳近战武器',
      risk: 'green',
      timeoutMs: 15000,
      normalize: () => ({}),
      execute: async (args, context) => {
        context.update({ phase: 'equipping' }, '正在整理护甲和武器。')
        const result = await this.equipBest(context)
        context.assertActive()
        return {
          message: '已经穿上当前背包中最好的护甲，并装备了最佳近战武器。',
          effects: result
        }
      }
    }
  }

  async equipBest (context) {
    context?.assertActive()
    await this.bot.armorManager?.equipAll?.()
    context?.assertActive()
    const weapon = (this.bot.inventory?.items?.() || [])
      .filter(item => WEAPON_SCORES.has(item.name))
      .sort((left, right) => WEAPON_SCORES.get(right.name) - WEAPON_SCORES.get(left.name))[0]
    if (weapon) await this.bot.equip(weapon, 'hand')
    context?.assertActive()
    const shield = (this.bot.inventory?.items?.() || []).find(item => item.name === 'shield')
    if (shield) await this.bot.equip(shield, 'off-hand')
    context?.assertActive()
    return { weapon: weapon?.name || null, shield: Boolean(shield), armorChecked: Boolean(this.bot.armorManager) }
  }
}

module.exports = { EquipmentSkill, WEAPON_SCORES }
