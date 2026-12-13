'use strict'

const TASK_STATUS = Object.freeze({
  PENDING: 'pending',
  RUNNING: 'running',
  PAUSED: 'paused',
  SUCCEEDED: 'succeeded',
  FAILED: 'failed',
  CANCELLED: 'cancelled'
})

const TASK_EVENT_TYPES = Object.freeze({
  STARTED: 'task_started',
  PROGRESS: 'task_progress',
  COMPLETED: 'task_completed',
  FAILED: 'task_failed',
  CANCELLED: 'task_cancelled'
})

class TaskError extends Error {
  constructor (code, message, { retryable = false, details = null } = {}) {
    super(message)
    this.name = 'TaskError'
    this.code = normalizeCode(code)
    this.retryable = Boolean(retryable)
    this.details = details
  }
}

function normalizeTaskError (error, fallbackCode = 'TASK_FAILED') {
  if (error instanceof TaskError) return error
  return new TaskError(fallbackCode, safeText(error?.message || error || '任务执行失败。', 400))
}

function taskEventData (task, values = {}) {
  return {
    schemaVersion: 2,
    goalId: task.goalId,
    taskId: task.taskId,
    stepId: values.stepId ?? task.currentStep?.stepId ?? null,
    skill: values.skill ?? task.currentStep?.skill ?? null,
    status: values.status ?? task.status,
    code: values.code ?? null,
    progress: values.progress ?? task.progress,
    retryable: Boolean(values.retryable),
    details: values.details ?? task.stepDetails ?? null,
    effects: values.effects ?? null
  }
}

function normalizeCode (value) {
  const code = String(value || 'TASK_FAILED').trim().toUpperCase().replace(/[^A-Z0-9_]/g, '_')
  return code.slice(0, 64) || 'TASK_FAILED'
}

function safeText (value, maximumLength) {
  const text = String(value ?? '').replace(/[\0\r\n]+/g, ' ').trim()
  return text.length > maximumLength ? `${text.slice(0, maximumLength)}…` : text
}

module.exports = {
  TASK_STATUS,
  TASK_EVENT_TYPES,
  TaskError,
  normalizeTaskError,
  taskEventData,
  safeText
}
