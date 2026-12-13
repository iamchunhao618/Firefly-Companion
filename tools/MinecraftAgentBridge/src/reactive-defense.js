'use strict'

const { normalizeBoolean, normalizeHostileRequest } = require('./validation')
const { TaskError } = require('./task-protocol')
const { safeEntityName } = require('./skills/helpers')

// Cooperative ownership: idle ticks OR a foreground checkpoint may enter here,
// never while a foreground transaction is still running. The collect skill can
// yield after its cancellable navigation settles; inventory transactions finish
// before yielding. No cancelled skill is restarted to implement resumption.
class ReactiveDefense {
  constructor ({ bot, combat, policy, currentTask, canIdle, canAct, restoreNavigation, record, changed }) {
    Object.assign(this, { bot, combat, policy, currentTask, canIdle, canAct, restoreNavigation, record, changed })
    this.enabled = false
    this.radius = 12
    this.active = false
    this.pending = false
    this.interruptRevision = 0
    this.nextAttemptAt = 0
    this.lastTick = 0
    this._tick = () => this.tick()
  }

  configure () { this.bot.on('physicsTick', this._tick) }
  dispose () { this.bot.off?.('physicsTick', this._tick); void this.stop() }
  snapshot () { return { enabled: this.enabled, active: this.active, pending: this.pending, radius: this.radius } }

  descriptor () {
    return {
      id: 'set_self_defense', description: '切换常驻自卫；采集遇敌让出控制，交战后恢复剩余进度', timeoutMs: 5000,
      normalize: input => ({ enabled: normalizeBoolean(input?.enabled, true), radius: normalizeHostileRequest({ radius: input?.radius }, this.policy.developerMode).radius }),
      execute: async (options, context) => {
        context.assertActive()
        this.enabled = options.enabled
        this.radius = options.radius
        this.pending = false
        this.nextAttemptAt = 0
        this.changed()
        return { message: this.enabled ? '常驻自卫已开启，执行采集任务时也会应对附近敌怪。' : '常驻自卫已关闭。', effects: this.snapshot() }
      }
    }
  }

  target () {
    if (!this.enabled || this.active || Date.now() < this.nextAttemptAt || !this.canAct()) return null
    return this.combat._nearestHostile(this.radius)
  }

  tick () {
    const now = Date.now()
    if (now - this.lastTick < 200) return
    this.lastTick = now
    if (!this.target()) return
    const task = this.currentTask()
    if (task) {
      // Only goto before digging is interrupted. A dig/drop/placement already
      // submitted to the server is allowed to settle and verify its effects.
      if (!this.pending && task.currentStep?.skill === 'collect' && task.phase === 'moving_to_block') {
        this.pending = true
        this.interruptRevision++
        try { this.bot.pathfinder?.setGoal(null) } catch {}
      }
      return
    }
    if (this.canIdle()) void this.checkpoint().catch(error => this.record('pve_error', String(error?.message || error)))
  }

  async checkpoint (context) {
    context?.assertActive()
    if (this._work) await this._work
    context?.assertActive()
    const target = this.target()
    this.pending = false
    if (!target) return
    const abort = new AbortController()
    this._abort = abort
    const onAbort = () => { abort.abort(); this.combat.cancel() }
    context?.signal.addEventListener('abort', onAbort, { once: true })
    this.active = true
    this.changed()
    const execute = async () => {
      const assertActive = () => {
        if (abort.signal.aborted) throw new TaskError('CANCELLED', '自卫已停止。')
        context?.assertActive()
      }
      try {
        assertActive()
        this.record('defense_started', `常驻自卫开始迎战 ${target.name}。`, { targetId: target.id, taskId: context?.taskId || null })
        await this.combat.attackDescriptor().execute({ mob: safeEntityName(target), radius: this.radius }, {
          signal: abort.signal, assertActive,
          update: (values, message) => {
            assertActive()
            this.combat._diagnose(values.phase === 'equipping' ? 'EQUIPPING' : 'ENGAGING', { self: true, radius: this.radius }, this.bot.entity.position, target)
          }
        })
        assertActive()
        this.record('defense_finished', '本次交战结束，重新检查原任务；不据此宣称击杀。', { targetId: target.id })
        this.combat._diagnose('ENGAGEMENT_ENDED', { self: true, radius: this.radius }, this.bot.entity?.position)
        this.nextAttemptAt = Date.now() + 500
      } catch (error) {
        if (!abort.signal.aborted) {
          this.nextAttemptAt = Date.now() + 3000
          this.combat._diagnose(error.code || 'ATTACK_ERROR', { self: true, radius: this.radius }, this.bot.entity?.position, target)
          this.record('pve_error', `常驻自卫：${String(error?.message || error).slice(0, 200)}`)
        }
      } finally {
        const diagnostic = abort.signal.aborted ? null : this.combat.diagnostics
        this.combat.cancel()
        this.combat.diagnostics = diagnostic
        this.restoreNavigation()
        this.active = false
        context?.signal.removeEventListener('abort', onAbort)
        this._abort = null
        this.changed()
      }
    }
    this._work = context ? context.pause(execute) : execute()
    try { await this._work } finally { this._work = null }
    context?.assertActive()
  }

  async stop (preserveEnabled = false) {
    if (!preserveEnabled) this.enabled = false
    this.pending = false
    this._abort?.abort()
    if (this.active) this.combat.cancel()
    await this._work
    this.changed()
  }
}

module.exports = { ReactiveDefense }
