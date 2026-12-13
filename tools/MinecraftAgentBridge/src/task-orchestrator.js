'use strict'

const crypto = require('node:crypto')
const {
  TASK_STATUS,
  TASK_EVENT_TYPES,
  TaskError,
  normalizeTaskError,
  taskEventData,
  safeText
} = require('./task-protocol')

class TaskOrchestrator {
  constructor ({ registry, record, changed, cancelActive, checkpoint }) {
    this.registry = registry
    this.record = record
    this.changed = changed
    this.cancelActive = cancelActive
    this.checkpoint = checkpoint
    this.currentTask = null
    this.history = []
    this._controller = null
    this._sequence = 0
  }

  start (skill, args) {
    return this.startPlan(
      { intent: skill, summary: skill },
      [{ stepId: 'step-1', skill, args }]
    )
  }

  startPlan (rawGoal, rawSteps) {
    if (this.currentTask) throw new Error('当前已有 Minecraft 任务；请先点击“立即停止”。')
    if (!Array.isArray(rawSteps) || rawSteps.length === 0) throw new Error('任务计划至少需要一个步骤。')
    if (rawSteps.length > 32) throw new Error('编译后的任务计划不能超过 32 个步骤。')

    const preparedSteps = rawSteps.map((step, index) => {
      const prepared = this.registry.prepare(step.skill, step.args)
      if (!prepared.descriptor.terminal && index !== rawSteps.length - 1) {
        throw new Error(`持续技能 ${prepared.descriptor.id} 只能放在计划末尾。`)
      }
      return {
        stepId: normalizeStepId(step.stepId, index),
        skill: prepared.descriptor.id,
        args: prepared.args,
        descriptor: prepared.descriptor
      }
    })

    const goal = normalizeGoal(rawGoal)
    const taskId = `mc-${Date.now().toString(36)}-${(++this._sequence).toString(36)}`
    const first = preparedSteps[0]
    const isSingle = preparedSteps.length === 1
    this._controller = new AbortController()
    this.currentTask = {
      taskId,
      goalId: goal.goalId || crypto.randomUUID(),
      type: isSingle ? first.skill : 'plan',
      intent: goal.intent,
      summary: goal.summary,
      requestedBy: goal.requestedBy,
      status: TASK_STATUS.PENDING,
      phase: 'queued',
      progress: { completed: 0, total: preparedSteps.length },
      currentStep: null,
      steps: preparedSteps.map(step => ({ stepId: step.stepId, skill: step.skill, status: TASK_STATUS.PENDING })),
      ...(isSingle ? first.args : {}),
      startedAt: new Date().toISOString()
    }
    const task = this.currentTask
    this.record(TASK_EVENT_TYPES.STARTED, `开始任务：${goal.summary || goal.intent}。`, taskEventData(task, {
      status: TASK_STATUS.PENDING,
      details: { intent: goal.intent, summary: goal.summary, stepCount: preparedSteps.length }
    }))
    this.changed()
    const signal = this._controller.signal
    this._runPromise = Promise.resolve().then(() => this._run(task, preparedSteps, signal))
    return this.snapshot()
  }

  async cancel (reason = 'user_stop') {
    const task = this.currentTask
    if (!task) {
      await this.cancelActive?.(reason)
      return false
    }
    this._controller?.abort(new TaskError('CANCELLED', '任务已取消。'))
    await this.cancelActive?.(reason)
    await this._runPromise
    if (this.currentTask?.taskId !== task.taskId) return true
    task.status = TASK_STATUS.CANCELLED
    task.phase = 'cancelled'
    task.finishedAt = new Date().toISOString()
    this.record(TASK_EVENT_TYPES.CANCELLED, reason === 'user_stop' ? '已按要求中止当前 Minecraft 任务。' : 'Minecraft 任务已取消。', taskEventData(task, {
      status: TASK_STATUS.CANCELLED,
      code: 'CANCELLED',
      details: { reason }
    }))
    this._archive(task)
    this.currentTask = null
    this._controller = null
    this.changed()
    return true
  }

  snapshot () {
    return this.currentTask ? cloneTask(this.currentTask) : null
  }

  historySnapshot () {
    return this.history.map(cloneTask)
  }

  async _run (task, steps, signal) {
    try {
      task.status = TASK_STATUS.RUNNING
      for (let index = 0; index < steps.length; index += 1) {
        this._assertActive(task, signal)
        const step = steps[index]
        const state = task.steps[index]
        state.status = TASK_STATUS.RUNNING
        state.startedAt = new Date().toISOString()
        task.currentStep = { stepId: step.stepId, skill: step.skill, index: index + 1 }
        task.stepDetails = null
        task.phase = 'starting'
        this._progress(task, `开始步骤 ${index + 1}/${steps.length}：${step.skill}。`)

        const context = {
          signal,
          taskId: task.taskId,
          goalId: task.goalId,
          stepId: step.stepId,
          assertActive: () => this._assertActive(task, signal),
          pause: async work => {
            this._assertActive(task, signal)
            const phase = task.phase
            task.status = TASK_STATUS.PAUSED
            task.phase = 'defending'
            this.record('task_paused', '任务暂停，正在自卫；完成进度已保留。', taskEventData(task))
            this.changed()
            try { return await work() } finally {
              if (!signal.aborted && this.currentTask === task) {
                task.status = TASK_STATUS.RUNNING
                task.phase = phase
                this.record('task_resumed', '自卫让出控制，继续检查剩余任务。', taskEventData(task))
                this.changed()
              }
            }
          },
          update: (values, message) => {
            this._assertActive(task, signal)
            if (values && typeof values === 'object') {
              task.phase = values.phase || task.phase
              task.stepDetails = { ...(task.stepDetails || {}), ...values }
            }
            this._progress(task, message || describePhase(step.skill, task.phase))
          }
        }
        let result
        let attempt = 0
        while (true) {
          try {
            result = await runWithCancellation(
              async attemptSignal => {
                const attemptContext = {
                ...context,
                signal: attemptSignal,
                assertActive: () => {
                  if (attemptSignal.aborted) throw new TaskError('CANCELLED', '该次执行已结束。')
                  context.assertActive()
                },
                update: (...args) => { if (!attemptSignal.aborted) context.update(...args) }
                }
                attemptContext.checkpoint = async () => {
                  attemptContext.assertActive()
                  await this.checkpoint?.(attemptContext, step.skill)
                  attemptContext.assertActive()
                }
                await attemptContext.checkpoint()
                return step.descriptor.execute(step.args, attemptContext)
              },
              step.descriptor.timeoutMs,
              signal,
              () => this.cancelActive?.('timeout'),
              () => task.status === TASK_STATUS.PAUSED
            )
            break
          } catch (error) {
            const failure = normalizeTaskError(error)
            if (signal.aborted || !failure.retryable || attempt >= step.descriptor.maxRetries) throw failure
            attempt += 1
            state.attempts = attempt + 1
            await this.cancelActive?.('retry')
            this._progress(task, `步骤 ${step.skill} 暂时失败（${failure.code}），进行第 ${attempt} 次有限重试。`)
            await new Promise(resolve => setTimeout(resolve, 250))
            this._assertActive(task, signal)
          }
        }
        this._assertActive(task, signal)
        state.status = TASK_STATUS.SUCCEEDED
        state.finishedAt = new Date().toISOString()
        state.effects = result?.effects || null
        task.progress = { completed: index + 1, total: steps.length }
        this._progress(task, result?.message || `步骤完成：${step.skill}。`, result?.effects)
      }

      this._assertActive(task, signal)
      task.status = TASK_STATUS.SUCCEEDED
      task.phase = 'completed'
      task.currentStep = null
      task.finishedAt = new Date().toISOString()
      const message = steps.length === 1
        ? task.lastProgressMessage || `任务完成：${steps[0].skill}。`
        : `任务完成：${task.summary || task.intent}，共 ${steps.length} 个步骤。`
      this.record(TASK_EVENT_TYPES.COMPLETED, message, taskEventData(task, {
        status: TASK_STATUS.SUCCEEDED,
        code: 'OK',
        effects: { steps: task.steps.map(step => ({ stepId: step.stepId, skill: step.skill, effects: step.effects || null })) }
      }))
      this._finish(task)
    } catch (error) {
      if (this.currentTask?.taskId !== task.taskId) return
      if (signal.aborted) {
        return
      }
      const failure = normalizeTaskError(error)
      await this.cancelActive?.('failed')
      task.status = TASK_STATUS.FAILED
      task.phase = 'failed'
      task.finishedAt = new Date().toISOString()
      const activeStep = task.currentStep
      if (activeStep) {
        const state = task.steps[activeStep.index - 1]
        state.status = TASK_STATUS.FAILED
        state.finishedAt = task.finishedAt
        state.code = failure.code
      }
      this.record(TASK_EVENT_TYPES.FAILED, `任务失败：${safeText(failure.message, 300)}`, taskEventData(task, {
        status: TASK_STATUS.FAILED,
        code: failure.code,
        retryable: failure.retryable,
        details: failure.details
      }))
      this._finish(task)
    }
  }

  _progress (task, message, effects = null) {
    if (this.currentTask?.taskId !== task.taskId) return
    const key = JSON.stringify([task.currentStep?.stepId, task.phase, message, task.progress, effects, task.stepDetails])
    if (task.lastProgressKey === key) return
    task.lastProgressKey = key
    task.lastProgressMessage = safeText(message, 300)
    this.record(TASK_EVENT_TYPES.PROGRESS, task.lastProgressMessage, taskEventData(task, {
      status: task.status,
      effects
    }))
    this.changed()
  }

  _assertActive (task, signal) {
    if (signal.aborted || this.currentTask?.taskId !== task.taskId) {
      throw new TaskError('CANCELLED', '任务已取消。')
    }
  }

  _finish (task) {
    this._archive(task)
    if (this.currentTask?.taskId === task.taskId) this.currentTask = null
    this._controller = null
    this.changed()
  }

  _archive (task) {
    this.history.push(cloneTask(task))
    if (this.history.length > 20) this.history.splice(0, this.history.length - 20)
  }
}

function runWithCancellation (work, timeoutMs, signal, onTimeout, isPaused = () => false) {
  const attempt = new AbortController()
  let timeout = null
  let abortHandler = null
  const blockers = [Promise.resolve().then(() => work(attempt.signal))]
  blockers.push(new Promise((resolve, reject) => {
    abortHandler = () => {
      attempt.abort()
      reject(new TaskError('CANCELLED', '任务已取消。'))
    }
    signal.addEventListener('abort', abortHandler, { once: true })
    if (signal.aborted) abortHandler()
  }))
  if (timeoutMs > 0) {
    blockers.push(new Promise((resolve, reject) => {
      let remaining = timeoutMs
      let last = Date.now()
      timeout = setInterval(() => {
        const now = Date.now()
        if (!isPaused()) remaining -= now - last
        last = now
        if (remaining > 0) return
        clearInterval(timeout)
        attempt.abort()
        void onTimeout?.()
        reject(new TaskError('TIMEOUT', `步骤超过 ${Math.ceil(timeoutMs / 1000)} 秒，已按安全上限停止。`, { retryable: true }))
      }, Math.min(50, timeoutMs))
    }))
  }
  return Promise.race(blockers).finally(() => {
    attempt.abort()
    if (timeout) clearTimeout(timeout)
    if (abortHandler) signal.removeEventListener('abort', abortHandler)
  })
}

function normalizeGoal (value) {
  const source = value && typeof value === 'object' ? value : {}
  return {
    goalId: safeText(source.goalId, 80),
    intent: safeText(source.intent || 'execute_plan', 80),
    summary: safeText(source.summary || source.intent || 'Minecraft 任务', 160),
    requestedBy: safeText(source.requestedBy, 32)
  }
}

function normalizeStepId (value, index) {
  const candidate = String(value || `step-${index + 1}`).trim()
  return /^[a-zA-Z0-9_-]{1,40}$/.test(candidate) ? candidate : `step-${index + 1}`
}

function describePhase (skill, phase) {
  return `${skill}：${phase || 'running'}`
}

function cloneTask (task) {
  return JSON.parse(JSON.stringify(task))
}

module.exports = { TaskOrchestrator }
