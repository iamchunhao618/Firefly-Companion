'use strict'

const assert = require('node:assert/strict')
const test = require('node:test')
const { SkillRegistry } = require('../src/skill-registry')
const { TaskOrchestrator } = require('../src/task-orchestrator')
const { TaskError } = require('../src/task-protocol')

test('orchestrator performs only the declared bounded retry then completes', async () => {
  let attempts = 0
  const events = []
  const registry = new SkillRegistry().register({
    id: 'retry_test',
    description: 'test',
    timeoutMs: 1000,
    maxRetries: 1,
    normalize: value => value,
    execute: async () => {
      attempts += 1
      if (attempts === 1) throw new TaskError('NO_PATH', 'temporary', { retryable: true })
      return { message: 'done', effects: { attempts } }
    }
  })
  const orchestrator = new TaskOrchestrator({
    registry,
    record: (type, message, data) => events.push({ type, message, data }),
    changed: () => {},
    cancelActive: async () => {}
  })
  orchestrator.start('retry_test', {})
  await waitFor(() => orchestrator.currentTask === null)
  assert.equal(attempts, 2)
  assert.equal(events.some(event => event.type === 'task_progress' && event.message.includes('有限重试')), true)
  assert.equal(events.at(-1).type, 'task_completed')
})

test('idle progress is deduplicated and cancelled skill cannot publish stale results', async () => {
  const events = []
  let context
  let finish
  const registry = new SkillRegistry().register({
    id: 'guard', description: 'test', terminal: false, timeoutMs: 0,
    normalize: value => value,
    execute: async (_, ctx) => {
      context = ctx
      for (let i = 0; i < 100; i++) ctx.update({ phase: 'guarding' }, 'waiting')
      await new Promise(resolve => { finish = resolve })
      ctx.assertActive()
      return { message: 'stale success' }
    }
  })
  const orchestrator = new TaskOrchestrator({ registry, record: (type, message) => events.push({ type, message }), changed: () => {}, cancelActive: async () => {} })
  orchestrator.start('guard', {})
  await waitFor(() => finish)
  assert.equal(events.filter(event => event.message === 'waiting').length, 1)
  await orchestrator.cancel()
  assert.equal(context.signal.aborted, true)
  assert.throws(() => context.assertActive(), /结束|取消/)
  finish()
  await new Promise(resolve => setImmediate(resolve))
  assert.equal(events.filter(event => event.type === 'task_completed').length, 0)
  assert.equal(events.filter(event => event.type === 'task_cancelled').length, 1)
})

test('timeout aborts the attempt signal and stops active movement', async () => {
  let context
  let stops = 0
  const registry = new SkillRegistry().register({
    id: 'slow', description: 'test', timeoutMs: 20, normalize: value => value,
    execute: async (_, ctx) => { context = ctx; await new Promise(() => {}) }
  })
  const orchestrator = new TaskOrchestrator({ registry, record: () => {}, changed: () => {}, cancelActive: async () => { stops++ } })
  orchestrator.start('slow', {})
  await waitFor(() => orchestrator.currentTask === null)
  assert.equal(context.signal.aborted, true)
  assert.ok(stops > 0)
  assert.equal(orchestrator.history.at(-1).status, 'failed')
  assert.equal(orchestrator.history.at(-1).steps[0].code, 'TIMEOUT')
})

test('progress retains changed details and does not leak them into the next step', async () => {
  const events = []
  const registry = new SkillRegistry().register({
    id: 'inspect', description: 'test', timeoutMs: 1000, normalize: value => value,
    execute: async (_, context) => {
      context.update({ phase: 'searching', candidates: 1 }, 'searching')
      context.update({ phase: 'searching', candidates: 2 }, 'searching')
      return { message: 'done' }
    }
  })
  const orchestrator = new TaskOrchestrator({ registry, record: (type, message, data) => events.push({ type, message, data }), changed: () => {}, cancelActive: async () => {} })
  orchestrator.startPlan({ intent: 'test' }, [{ stepId: 'one', skill: 'inspect', args: {} }, { stepId: 'two', skill: 'inspect', args: {} }])
  await waitFor(() => orchestrator.currentTask === null)
  assert.deepEqual(events.filter(event => event.message === 'searching').map(event => event.data.details.candidates), [1, 2, 1, 2])
  assert.equal(events.find(event => event.data.stepId === 'two' && event.message.startsWith('开始步骤')).data.details, null)
})

test('cooperative pause preserves the step budget and does not restart its execution', async () => {
  let executions = 0
  const registry = new SkillRegistry().register({
    id: 'pausable', description: 'test', timeoutMs: 60, normalize: value => value,
    execute: async (_, context) => {
      executions++
      await context.pause(() => new Promise(resolve => setTimeout(resolve, 180)))
      context.assertActive()
      return { message: 'done' }
    }
  })
  const orchestrator = new TaskOrchestrator({ registry, record: () => {}, changed: () => {}, cancelActive: async () => {} })
  orchestrator.start('pausable', {})
  await waitFor(() => orchestrator.currentTask === null)
  assert.equal(executions, 1)
  assert.equal(orchestrator.history.at(-1).status, 'succeeded')
})

async function waitFor (condition, timeout = 2000) {
  const deadline = Date.now() + timeout
  while (!condition()) {
    if (Date.now() >= deadline) throw new Error('Timed out waiting for orchestrator.')
    await new Promise(resolve => setTimeout(resolve, 10))
  }
}
