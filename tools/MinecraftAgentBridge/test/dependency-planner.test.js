'use strict'

const assert = require('node:assert/strict')
const test = require('node:test')
const { expandDependencies } = require('../src/dependency-planner')

test('dependency planner expands an iron pickaxe into bounded verified skills', () => {
  const bot = {
    inventory: { items: () => [] },
    registry: {
      itemsByName: { raw_iron: { id: 1 } },
      blocksByName: { crafting_table: { id: 58 }, furnace: { id: 61 } }
    },
    findBlock: () => null
  }
  const steps = expandDependencies(bot, [{
    stepId: 'make-pickaxe',
    skill: 'craft',
    args: { item: 'iron_pickaxe', count: 1, autoAcquire: true }
  }])

  assert.ok(steps.length > 1 && steps.length <= 32)
  assert.equal(steps[0].skill, 'collect')
  assert.equal(steps[0].args.block, 'oak_log')
  assert.equal(steps.some(step => step.skill === 'place_workstation' && step.args.item === 'crafting_table'), true)
  assert.equal(steps.some(step => step.skill === 'collect' && step.args.block === 'any_iron_ore'), true)
  assert.equal(steps.some(step => step.skill === 'place_workstation' && step.args.item === 'furnace'), true)
  assert.equal(steps.some(step => step.skill === 'smelt' && step.args.item === 'iron_ingot'), true)
  assert.equal(steps.at(-1).skill, 'craft')
  assert.equal(steps.at(-1).args.item, 'iron_pickaxe')
})

test('dependency planner preserves explicit non-autonomous craft steps', () => {
  const bot = {
    inventory: { items: () => [] },
    registry: { itemsByName: {}, blocksByName: {} },
    findBlock: () => null
  }
  const input = [{ stepId: 'manual', skill: 'craft', args: { item: 'stick', count: 4, autoAcquire: false } }]
  assert.deepEqual(expandDependencies(bot, input), input)
})

function inventoryBot (items, table = false) {
  return {
    inventory: { items: () => items },
    registry: { itemsByName: {}, blocksByName: { crafting_table: { id: 58 } } },
    findBlock: () => table ? { name: 'crafting_table' } : null
  }
}

test('wooden shovel prepares missing workbench and ingredients before collecting sand', () => {
  const steps = expandDependencies(inventoryBot([{ name: 'birch_log', count: 4 }]), [
    { skill: 'craft', args: { item: 'wooden_shovel', count: 1, autoAcquire: true } },
    { skill: 'collect', args: { block: 'sand', count: 10 } }
  ])
  assert.equal(steps.some(step => step.skill === 'place_workstation'), true)
  assert.equal(steps.some(step => step.skill === 'collect' && step.args.block !== 'sand'), false)
  assert.equal(steps.at(-2).args.item, 'wooden_shovel')
  assert.equal(steps.at(-1).args.count, 10)
})

test('existing logs are used for a crafting table instead of collecting new logs', () => {
  for (const name of ['oak_log', 'birch_log']) {
    const steps = expandDependencies(inventoryBot([{ name, count: 4 }]), [
      { skill: 'craft', args: { item: 'crafting_table', count: 1, autoAcquire: true } }
    ])
    assert.deepEqual(steps.map(step => step.skill), ['craft', 'craft'])
    assert.equal(steps[0].args.item, name.replace('_log', '_planks'))
  }
})

test('axe ingredients reserve planks before preparing sticks', () => {
  const steps = expandDependencies(inventoryBot([{ name: 'oak_planks', count: 3 }], true), [
    { skill: 'craft', args: { item: 'wooden_axe', count: 1, autoAcquire: true } }
  ])
  assert.equal(steps.some(step => step.skill === 'collect' && step.args.count === 1), true)
  assert.equal(steps.at(-1).args.item, 'wooden_axe')
  const enough = expandDependencies(inventoryBot([{ name: 'oak_log', count: 4 }]), [
    { skill: 'craft', args: { item: 'wooden_axe', count: 1, autoAcquire: true } }
  ])
  assert.equal(enough.some(step => step.skill === 'collect'), false)
})

test('dependency planner turns an iron chestplate into a full gather-smelt-craft chain', () => {
  const bot = {
    inventory: { items: () => [] },
    registry: {
      itemsByName: { raw_iron: { id: 1 } },
      blocksByName: { crafting_table: { id: 58 }, furnace: { id: 61 } }
    },
    findBlock: () => null
  }
  const steps = expandDependencies(bot, [{ stepId: 'armor', skill: 'craft', args: { item: 'iron_chestplate', count: 1, autoAcquire: true } }])
  assert.ok(steps.length <= 32, `${steps.length} steps`)
  const iron = steps.filter(step => step.skill === 'collect' && step.args.block === 'any_iron_ore').reduce((sum, step) => sum + step.args.count, 0)
  assert.ok(iron >= 8, `collects ${iron} iron ore for 8 ingots`)
  assert.equal(steps.at(-1).args.item, 'iron_chestplate')
})
