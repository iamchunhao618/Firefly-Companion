'use strict'

const { inventoryCounts } = require('./skills/helpers')

const PLANKS = [
  'oak_planks', 'spruce_planks', 'birch_planks', 'jungle_planks', 'acacia_planks',
  'dark_oak_planks', 'mangrove_planks', 'cherry_planks', 'pale_oak_planks'
]

const RECIPES = new Map([
  ['stick', recipe(4, [['#planks', 2]])],
  ['crafting_table', recipe(1, [['#planks', 4]])],
  ['torch', recipe(4, [['coal', 1], ['stick', 1]])],
  ['chest', recipe(1, [['#planks', 8]], true)],
  ['furnace', recipe(1, [['cobblestone', 8]], true)],
  ['wooden_pickaxe', recipe(1, [['#planks', 3], ['stick', 2]], true)],
  ['stone_pickaxe', recipe(1, [['cobblestone', 3], ['stick', 2]], true)],
  ['iron_pickaxe', recipe(1, [['iron_ingot', 3], ['stick', 2]], true)],
  ['wooden_axe', recipe(1, [['#planks', 3], ['stick', 2]], true)],
  ['stone_axe', recipe(1, [['cobblestone', 3], ['stick', 2]], true)],
  ['iron_axe', recipe(1, [['iron_ingot', 3], ['stick', 2]], true)],
  ['wooden_sword', recipe(1, [['#planks', 2], ['stick', 1]], true)],
  ['stone_sword', recipe(1, [['cobblestone', 2], ['stick', 1]], true)],
  ['iron_sword', recipe(1, [['iron_ingot', 2], ['stick', 1]], true)],
  ['wooden_shovel', recipe(1, [['#planks', 1], ['stick', 2]], true)],
  ['stone_shovel', recipe(1, [['cobblestone', 1], ['stick', 2]], true)],
  ['iron_shovel', recipe(1, [['iron_ingot', 1], ['stick', 2]], true)],
  ['shield', recipe(1, [['#planks', 6], ['iron_ingot', 1]], true)],
  ['iron_helmet', recipe(1, [['iron_ingot', 5]], true)],
  ['iron_chestplate', recipe(1, [['iron_ingot', 8]], true)],
  ['iron_leggings', recipe(1, [['iron_ingot', 7]], true)],
  ['iron_boots', recipe(1, [['iron_ingot', 4]], true)],
  ['bucket', recipe(1, [['iron_ingot', 3]], true)]
])

for (const planks of PLANKS) {
  const log = planks.replace(/_planks$/, '_log')
  RECIPES.set(planks, recipe(4, [[log, 1]]))
}

const GATHER = new Map([
  ['oak_log', { block: 'oak_log', tool: 0 }],
  ['spruce_log', { block: 'spruce_log', tool: 0 }],
  ['birch_log', { block: 'birch_log', tool: 0 }],
  ['jungle_log', { block: 'jungle_log', tool: 0 }],
  ['acacia_log', { block: 'acacia_log', tool: 0 }],
  ['dark_oak_log', { block: 'dark_oak_log', tool: 0 }],
  ['mangrove_log', { block: 'mangrove_log', tool: 0 }],
  ['cherry_log', { block: 'cherry_log', tool: 0 }],
  ['pale_oak_log', { block: 'pale_oak_log', tool: 0 }],
  ['cobblestone', { block: 'stone', tool: 1 }],
  ['coal', { block: 'any_coal_ore', tool: 1 }],
  ['raw_iron', { block: 'any_iron_ore', tool: 2 }],
  ['iron_ore', { block: 'any_iron_ore', tool: 2 }]
])

class DependencyPlanner {
  constructor (bot) {
    this.bot = bot
    this.steps = []
    this.counts = inventoryCounts(bot)
    this.counts.set('#planks', PLANKS.reduce((sum, name) => sum + this.get(name), 0))
    this.station = {
      crafting_table: this._hasNearbyStation('crafting_table'),
      furnace: this._hasNearbyStation('furnace')
    }
    this.sequence = 0
    this.stack = new Set()
  }

  expand (rawSteps) {
    for (const step of rawSteps) {
      if (step.skill === 'craft' && step.args?.autoAcquire === true) {
        const existing = this.get(step.args.item)
        this.ensure(step.args.item, existing + step.args.count)
        if (this.get(step.args.item) < existing + step.args.count) throw new Error(`无法为 ${step.args.item} 生成完整材料计划。`)
      } else {
        this.steps.push(step)
        this._applyDeclaredEffect(step)
      }
      if (this.steps.length > 32) throw new Error('自动材料计划超过 32 步，请缩小目标或先准备部分材料。')
    }
    return this.steps.length > 0 ? this.steps : rawSteps
  }

  ensure (item, required) {
    if (this.get(item) >= required) return
    if (this.stack.has(item)) throw new Error(`材料依赖形成循环：${item}。`)
    this.stack.add(item)
    try {
      if (item === '#planks') {
        for (const planks of PLANKS) {
          const logs = this.get(planks.replace(/_planks$/, '_log'))
          if (logs > 0 && this.get(item) < required) this.ensure(planks, this.get(planks) + Math.min(required - this.get(item), logs * 4))
        }
        const missing = required - this.get(item)
        if (missing > 0) this.ensure('oak_planks', this.get('oak_planks') + missing)
        return
      }
      if (item === 'iron_ingot') {
        this._ensureSmeltedIron(required)
        return
      }
      const source = GATHER.get(item)
      if (source) {
        this._ensureTool(source.tool)
        const missing = required - this.get(item)
        this._add('collect', {
          block: source.block,
          count: Math.max(1, missing),
          maxDistance: source.tool >= 2 ? 32 : 24
        })
        this.addCount(item, missing)
        return
      }
      const spec = RECIPES.get(item)
      if (!spec) throw new Error(`当前自动材料规划器还不支持 ${item}。`)
      const missing = required - this.get(item)
      const executions = Math.ceil(missing / spec.output)
      if (spec.table) this._ensureStation('crafting_table')
      // Reserve each input before planning the next: sticks may consume the
      // same planks that the axe head also needs.
      for (const [ingredient, amount] of spec.inputs) {
        this.ensure(ingredient, amount * executions)
        this.consume(ingredient, amount * executions)
      }
      const outputCount = executions * spec.output
      this._add('craft', { item, count: outputCount, autoAcquire: false })
      this.addCount(item, outputCount)
      if (PLANKS.includes(item)) this.addCount('#planks', outputCount)
    } finally {
      this.stack.delete(item)
    }
  }

  _ensureSmeltedIron (required) {
    const missing = required - this.get('iron_ingot')
    const input = this.bot.registry?.itemsByName?.raw_iron ? 'raw_iron' : 'iron_ore'
    this.ensure(input, missing)
    const fuel = Math.max(1, Math.ceil(missing / 8))
    this.ensure('coal', fuel)
    this._ensureStation('furnace')
    this._add('smelt', { item: 'iron_ingot', count: missing })
    this.consume(input, missing)
    this.consume('coal', fuel)
    this.addCount('iron_ingot', missing)
  }

  _ensureStation (name) {
    if (this.station[name]) return
    this.ensure(name, 1)
    this._add('place_workstation', { item: name })
    this.consume(name, 1)
    this.station[name] = true
  }

  _ensureTool (level) {
    if (level <= 0 || this._hasPickaxe(level)) return
    this.ensure(level >= 2 ? 'stone_pickaxe' : 'wooden_pickaxe', 1)
  }

  _hasPickaxe (minimumLevel) {
    const tools = [
      ['wooden_pickaxe', 1], ['stone_pickaxe', 2],
      ['iron_pickaxe', 3], ['diamond_pickaxe', 4], ['netherite_pickaxe', 5]
    ]
    return tools.some(([name, level]) => level >= minimumLevel && this.get(name) > 0)
  }

  _hasNearbyStation (name) {
    const id = this.bot.registry?.blocksByName?.[name]?.id
    return Number.isInteger(id) && Boolean(this.bot.findBlock?.({ matching: id, maxDistance: 12 }))
  }

  _add (skill, args) {
    this.sequence += 1
    this.steps.push({ stepId: `auto-${this.sequence}`, skill, args })
  }

  _applyDeclaredEffect (step) {
    if (step.skill === 'collect') {
      const item = collectDrop(this.bot, step.args.block)
      if (item) this.addCount(item, Number(step.args.count) || 1)
    }
    if (step.skill === 'craft') {
      const spec = RECIPES.get(step.args.item)
      const executions = Math.ceil((Number(step.args.count) || 1) / (spec?.output || 1))
      const count = executions * (spec?.output || 1)
      for (const [ingredient, amount] of spec?.inputs || []) this.consume(ingredient, amount * executions)
      this.addCount(step.args.item, count)
      if (PLANKS.includes(step.args.item)) this.addCount('#planks', count)
    }
    if (step.skill === 'place_workstation') {
      if (!this.station[step.args.item]) this.consume(step.args.item, 1)
      this.station[step.args.item] = true
    }
    if (step.skill === 'give_item') this.consume(step.args.item, Number(step.args.count) || 1)
    if (step.skill === 'smelt') this.addCount(step.args.item, Number(step.args.count) || 1)
  }

  get (item) {
    return this.counts.get(item) || 0
  }

  addCount (item, count) {
    this.counts.set(item, this.get(item) + count)
  }

  consume (item, count) {
    if (item !== '#planks') {
      if (PLANKS.includes(item)) this.counts.set('#planks', Math.max(0, this.get('#planks') - count))
      this.counts.set(item, Math.max(0, this.get(item) - count))
      return
    }
    let remaining = count
    for (const planks of PLANKS) {
      const available = this.get(planks)
      const used = Math.min(available, remaining)
      this.counts.set(planks, available - used)
      remaining -= used
      if (remaining <= 0) break
    }
    this.counts.set('#planks', Math.max(0, this.get('#planks') - count))
  }
}

function recipe (output, inputs, table = false) {
  return { output, inputs, table }
}

function collectDrop (bot, block) {
  if (block === 'any_coal_ore') return 'coal'
  if (block === 'any_iron_ore') return bot.registry?.itemsByName?.raw_iron ? 'raw_iron' : 'iron_ore'
  if (block === 'stone') return 'cobblestone'
  return block
}

function expandDependencies (bot, steps) {
  return new DependencyPlanner(bot).expand(steps)
}

module.exports = { DependencyPlanner, expandDependencies, RECIPES }
