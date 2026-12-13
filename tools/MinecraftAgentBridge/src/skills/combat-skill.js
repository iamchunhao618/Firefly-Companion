'use strict'

const { normalizeHostileRequest, normalizeGuardRequest } = require('../validation')
const { isHostile, isLivingNonPlayer } = require('../entity-policy')
const { safeEntityName, delay, taskFailure } = require('./helpers')

const RETREAT_HEALTH = 6

class CombatSkill {
  constructor ({ bot, GoalFollow, GoalNear, equipment, record, changed, policy = {}, canAct = () => true }) {
    this.policy = policy
    this.bot = bot
    this.GoalFollow = GoalFollow
    this.GoalNear = GoalNear
    this.equipment = equipment
    this.record = record
    this.changed = changed
    this.canAct = canAct
    this.preparingAttack = false
    this.diagnostics = null
    this.lastDiagnosticAt = 0
    this.lastDecisionAt = 0
    this.nextAttackAt = 0
    this.guard = null
    this.guardContext = null
    this.lastGuardMoveAt = 0
    this.guardTickBusy = false
    this._physicsTick = () => this._onPhysicsTick()
    this._stoppedAttacking = () => this._onStoppedAttacking()
  }

  configure (movements) {
    if (this.bot.pvp) {
      this.bot.pvp.movements = movements
      this.bot.pvp.followRange = 2
      this.bot.pvp.viewDistance = this.policy.developerMode ? 32 : 16
      this.bot.pvp.attackRange = 3
    }
    this.bot.on('physicsTick', this._physicsTick)
    this.bot.on('stoppedAttacking', this._stoppedAttacking)
  }

  dispose () {
    this.bot.off?.('physicsTick', this._physicsTick)
    this.bot.off?.('stoppedAttacking', this._stoppedAttacking)
    this.cancel()
  }

  attackDescriptor () {
    return {
      id: 'attack_hostile',
      description: '在有限半径内攻击一个白名单敌对生物，并在低生命或超时后停止',
      risk: 'green',
      timeoutMs: 35000,
      normalize: input => normalizeHostileRequest(input, this.policy.developerMode),
      execute: (options, context) => this._attack(options, context)
    }
  }

  guardDescriptor () {
    return {
      id: 'guard',
      description: '持续跟随并保护指定可见玩家，只攻击白名单敌对生物',
      risk: 'green',
      timeoutMs: 0,
      terminal: false,
      normalize: input => ({ ...normalizeGuardRequest(input, this.policy.developerMode), self: input?.self === true }),
      execute: (options, context) => this._guard(options, context)
    }
  }

  snapshot () {
    return this.guard ? { ...this.guard } : null
  }

  cancel () {
    this.guard = null
    this.guardContext = null
    this.diagnostics = null
    try { this.bot.pvp?.forceStop?.() } catch {}
    try { this.bot.pvp?.stop?.() } catch {}
  }

  async _attack (options, context) {
    if (!this.policy.developerMode && Number(this.bot.health) <= RETREAT_HEALTH) throw taskFailure('HEALTH_TOO_LOW', '生命值过低，拒绝主动进入战斗。')
    if (!this.policy.developerMode && options.mob === 'creeper') throw taskFailure('UNSAFE_TARGET', '当前近战策略还不能可靠保持苦力怕安全距离，因此拒绝主动攻击。')
    const nearbyThreats = this._hostilesAround(this.bot.entity?.position, options.radius).filter(entity => safeEntityName(entity) !== 'creeper')
    if (!this.policy.developerMode && nearbyThreats.length > 3) throw taskFailure('THREAT_OVERWHELMING', `附近有 ${nearbyThreats.length} 个敌对生物，超过单人安全交战上限。`, true)
    const target = this._nearestHostile(options.radius, options.mob)
    if (!target) {
      throw taskFailure('TARGET_NOT_FOUND', options.mob ? `附近没有 ${options.mob}。` : '附近没有安全白名单中的敌对生物。', true)
    }
    context.update({ phase: 'equipping', mob: safeEntityName(target), targetId: target.id ?? null }, `发现 ${safeEntityName(target)}，正在检查装备。`)
    const equipment = await this.equipment.equipBest(context)
    context.assertActive()
    if (!this.policy.developerMode && !equipment.weapon) throw taskFailure('EQUIPMENT_INADEQUATE', '背包中没有安全 PvE 所需的剑或斧。', true)
    if (!this.bot.pvp?.attack) throw taskFailure('PLUGIN_UNAVAILABLE', 'PvE 插件没有正确加载。')
    context.update({ phase: 'fighting' }, `正在与 ${safeEntityName(target)} 战斗。`)
    await this.bot.pvp.attack(target)
    const deadline = Date.now() + 30000
    while (Date.now() < deadline) {
      await delay(250)
      context.assertActive()
      if (!this.policy.developerMode && Number(this.bot.health) <= RETREAT_HEALTH) {
        this.bot.pvp.forceStop?.()
        throw taskFailure('HEALTH_TOO_LOW', '生命值降到撤退阈值，已经停止战斗。', false, { health: Number(this.bot.health) })
      }
      if (!this.bot.entities?.[target.id] || target.isValid === false || !this.bot.pvp.target) {
        return {
          message: `PvE 完成：已结束与 ${safeEntityName(target)} 的战斗。`,
          effects: { target: safeEntityName(target), targetId: target.id ?? null }
        }
      }
    }
    this.bot.pvp.forceStop?.()
    throw taskFailure('COMBAT_TIMEOUT', '战斗超过 30 秒，已按安全上限停止。', true)
  }

  async _guard (options, context) {
    const player = options.self ? this.bot.entity : this.bot.players?.[options.player]?.entity
    if (!player) throw taskFailure('PLAYER_NOT_VISIBLE', `当前看不到玩家 ${options.player}。`, true)
    this.guard = { player: options.player, self: options.self, radius: options.radius, startedAt: new Date().toISOString() }
    this.guardContext = context
    this.lastDecisionAt = 0
    this.nextAttackAt = 0
    context.update({ phase: 'guarding', player: options.player, radius: options.radius }, options.self ? '开始持续自卫。' : `开始护卫 ${options.player}。`)
    try {
      await new Promise((resolve, reject) => {
        const abort = () => reject(taskFailure('CANCELLED', '护卫任务已取消。'))
        if (context.signal.aborted) return abort()
        context.signal.addEventListener('abort', abort, { once: true })
      })
    } finally {
      if (this.guardContext === context) this.cancel()
    }
  }

  _onPhysicsTick () {
    if (!this.guard || !this.guardContext || this.guardTickBusy) return
    const now = Date.now()
    if (now - this.lastDecisionAt < 200) return
    this.lastDecisionAt = now
    this.guardTickBusy = true
    void this._guardTick(now).catch(error => {
      if (this.guardContext && !this.guardContext.signal.aborted) this.record('pve_error', String(error?.message || error))
    }).finally(() => { this.guardTickBusy = false })
  }

  async _guardTick (now) {
    const guard = this.guard
    const context = this.guardContext
    if (!guard || !context || context.signal.aborted) return
    const player = guard.self ? this.bot.entity : this.bot.players?.[guard.player]?.entity
    if (!player) {
      this._diagnose('PLAYER_NOT_VISIBLE', guard, this.bot.entity?.position)
      context.update({ phase: 'waiting_for_player', target: null }, `暂时看不到 ${guard.player}，正在原地等待。`)
      return
    }
    if (!this.canAct()) {
      this._diagnose('EATING', guard, player.position)
      return
    }
    if (!this.policy.developerMode && Number(this.bot.health) <= RETREAT_HEALTH) {
      this._diagnose('HEALTH_TOO_LOW', guard, player.position)
      try { this.bot.pvp?.forceStop?.() } catch {}
      if (now - this.lastGuardMoveAt > 2000) {
        this.lastGuardMoveAt = now
        if (!guard.self) this.bot.pathfinder.setGoal(new this.GoalFollow(player, 3), true)
        context.update({ phase: 'retreating', target: null }, guard.self ? '生命值较低，已停止主动攻击。' : `生命值较低，正在退回 ${guard.player} 身边。`)
      }
      return
    }
    if (this.bot.pvp?.target) {
      this._diagnose('ENGAGING', guard, player.position, this.bot.pvp.target)
      return
    }
    const threats = this._hostilesAround(player.position, guard.radius)
    const closeCreeper = threats.find(entity => safeEntityName(entity) === 'creeper' && player.position.distanceTo(entity.position) <= 6)
    if (!this.policy.developerMode && closeCreeper) {
      this._diagnose('AVOIDING_CREEPER', guard, player.position, closeCreeper)
      try { this.bot.pvp?.forceStop?.() } catch {}
      this._retreatFrom(closeCreeper)
      context.update({ phase: 'avoiding_creeper', target: 'creeper' }, '苦力怕距离过近，正在优先拉开距离。')
      return
    }
    if (!this.policy.developerMode && threats.filter(entity => safeEntityName(entity) !== 'creeper').length > 4) {
      this._diagnose('THREAT_OVERWHELMING', guard, player.position)
      if (!guard.self) this.bot.pathfinder.setGoal(new this.GoalFollow(player, 2), true)
      context.update({ phase: 'retreating', target: null }, '敌人数量超过安全上限，正在退回玩家身边。')
      return
    }
    const target = this._nearestHostileTo(player.position, guard.radius)
    if (target) {
      if (now < this.nextAttackAt) return
      try {
        if (!this.bot.pvp?.attack) throw taskFailure('PLUGIN_UNAVAILABLE', 'PvE 插件没有加载。')
        this.preparingAttack = true
        this._diagnose('EQUIPPING', guard, player.position, target)
        await this.equipment.equipBest(context)
        context.assertActive()
        if (this.guardContext !== context || !isHostile(target, this.policy)) return
        context.update({ phase: 'fighting', target: safeEntityName(target) }, `护卫发现 ${safeEntityName(target)}，开始迎战。`)
        await this.bot.pvp.attack(target)
        context.assertActive()
        this._diagnose('ENGAGING', guard, player.position, target)
        this.record('pve', `护卫发现 ${safeEntityName(target)}，开始迎战。`)
      } catch (error) {
        if (!context.signal.aborted) {
          this.nextAttackAt = Date.now() + 2000
          this._diagnose('ATTACK_ERROR', guard, player.position, target)
          this.record('pve_error', `护卫动作失败：${String(error?.message || error).slice(0, 200)}`)
        }
      } finally {
        this.preparingAttack = false
      }
      return
    }
    this._diagnose(threats.length ? 'TARGET_EXCLUDED_BY_MODE' : 'NO_HOSTILE_IN_RANGE', guard, player.position)
    if (now - this.lastGuardMoveAt > 2500) {
      this.lastGuardMoveAt = now
      if (!guard.self && this.bot.pathfinder.goal?.entity !== player) this.bot.pathfinder.setGoal(new this.GoalFollow(player, 3), true)
      context.update({ phase: 'guarding', target: null }, guard.self ? '持续自卫中，等待附近敌怪。' : `正在护卫 ${guard.player}。`)
    }
  }

  _onStoppedAttacking () {
    if (!this.guard || !this.guardContext) return
    try { this.guardContext.update({ phase: 'guarding', target: null }, `继续护卫 ${this.guard.player}。`) } catch {}
  }

  _nearestHostile (radius, requestedMob = '') {
    const origin = this.bot.entity?.position
    if (!origin) return null
    return Object.values(this.bot.entities || {})
      .filter(entity => (requestedMob && this.policy.developerMode ? isLivingNonPlayer(entity) && safeEntityName(entity) === requestedMob : isHostile(entity, this.policy)) && (this.policy.developerMode || safeEntityName(entity) !== 'creeper') && (!requestedMob || safeEntityName(entity) === requestedMob))
      .filter(entity => entity.position && origin.distanceTo(entity.position) <= radius)
      .sort((left, right) => threatScore(right, origin) - threatScore(left, origin))[0] || null
  }

  _nearestHostileTo (position, radius) {
    return Object.values(this.bot.entities || {})
      .filter(entity => isHostile(entity, this.policy) && (this.policy.developerMode || safeEntityName(entity) !== 'creeper') && entity.position && position.distanceTo(entity.position) <= radius)
      .sort((left, right) => threatScore(right, position) - threatScore(left, position))[0] || null
  }

  _hostilesAround (position, radius) {
    if (!position) return []
    return Object.values(this.bot.entities || {})
      .filter(entity => isHostile(entity, this.policy) && entity.position && position.distanceTo(entity.position) <= radius)
  }

  _diagnose (reason, guard, origin, target = null) {
    const now = Date.now()
    if (this.diagnostics?.reason === reason && this.diagnostics?.targetId === (target?.id ?? null) && now - this.lastDiagnosticAt < 5000) return
    this.lastDiagnosticAt = now
    const nearby = Object.values(this.bot.entities || {}).filter(entity => entity !== this.bot.entity && entity?.position && origin && origin.distanceTo(entity.position) <= guard.radius)
    this.diagnostics = {
      at: new Date(now).toISOString(), reason, self: guard.self, radius: guard.radius,
      health: this.bot.health, targetId: target?.id ?? null, target: target ? safeEntityName(target) : null,
      nearbyCount: nearby.length, hostileCount: nearby.filter(entity => isHostile(entity, this.policy)).length,
      entities: nearby.slice(0, 12).map(entity => ({ name: safeEntityName(entity), type: entity.type, hostile: isHostile(entity, this.policy), distance: Math.round(origin.distanceTo(entity.position) * 10) / 10 }))
    }
    this.record('combat_diagnostic', `自卫/护卫：${reason}，识别敌怪 ${this.diagnostics.hostileCount} 个。`, this.diagnostics)
  }

  _retreatFrom (entity) {
    const origin = this.bot.entity?.position
    if (!origin || !entity?.position || !this.GoalNear) return
    const dx = origin.x - entity.position.x
    const dz = origin.z - entity.position.z
    const length = Math.max(0.1, Math.hypot(dx, dz))
    const x = Math.floor(origin.x + (dx / length) * 7)
    const z = Math.floor(origin.z + (dz / length) * 7)
    this.bot.pathfinder.setGoal(new this.GoalNear(x, Math.floor(origin.y), z, 2))
  }
}

function threatScore (entity, origin) {
  const name = safeEntityName(entity)
  const priority = name === 'creeper' ? 40 : ['skeleton', 'stray', 'bogged', 'witch', 'blaze'].includes(name) ? 25 : 10
  const distance = origin.distanceTo(entity.position)
  return priority + Math.max(0, 16 - distance)
}

module.exports = { CombatSkill, isHostile }
