'use strict'

const { SkillRegistry } = require('./skill-registry')
const { TaskOrchestrator } = require('./task-orchestrator')
const { createCollectSkill } = require('./skills/collect-skill')
const { createCraftSkill } = require('./skills/craft-skill')
const { createSmeltSkill } = require('./skills/smelt-skill')
const { createWorkstationSkill } = require('./skills/workstation-skill')
const { EquipmentSkill, WEAPON_SCORES } = require('./skills/equipment-skill')
const { CombatSkill } = require('./skills/combat-skill')
const { SurvivalController, SAFE_FOOD_SCORES } = require('./skills/survival-controller')
const { buildWorldSnapshot } = require('./world-state')
const { expandDependencies, RECIPES } = require('./dependency-planner')
const { createGiveItemSkill } = require('./skills/developer-skills')
const { ReactiveDefense } = require('./reactive-defense')

/**
 * Compatibility facade for the original Green-skill entry point.
 * Individual capabilities now live in typed skill modules. The orchestrator is
 * the single owner of task state, cancellation, timeouts and structured events.
 */
class GreenSkillRuntime {
  constructor ({ bot, Movements, goals, record, changed, policy = { developerMode: false } }) {
    this.policy = policy
    this.bot = bot
    this.Movements = Movements
    this.GoalNear = goals.GoalNear
    this.GoalFollow = goals.GoalFollow
    this.GoalLookAtBlock = goals.GoalLookAtBlock
    this.record = record
    this.changed = changed

    this.registry = new SkillRegistry()
    this.equipment = new EquipmentSkill(bot)
    this.combat = new CombatSkill({
      bot,
      GoalFollow: this.GoalFollow,
      GoalNear: this.GoalNear,
      equipment: this.equipment,
      canAct: () => !this.survival?.isEating && !this.defense?.active && !this._startupWork,
      policy,
      record,
      changed
    })
    this.survival = new SurvivalController({
      bot,
      record,
      changed,
      canEat: () => {
        const skill = this.orchestrator?.currentTask?.currentStep?.skill
        return (!skill || skill === 'guard') && !this.combat.preparingAttack && !this.defense?.active && !this._startupWork
      }
    })

    this.defense = new ReactiveDefense({
      bot, combat: this.combat, policy, record, changed,
      currentTask: () => this.orchestrator?.currentTask,
      canIdle: () => !this.bot.pathfinder?.goal && !this.combat.guard,
      canAct: () => !this.survival.isEating && !this.combat.guard && !this.combat.preparingAttack && !this._startupWork,
      restoreNavigation: () => this._restoreNavigation()
    })

    this.registry
      .register(createCollectSkill({
        bot,
        GoalNear: this.GoalNear,
        GoalLookAtBlock: this.GoalLookAtBlock,
        GoalFollow: this.GoalFollow,
        policy,
        defenseRevision: () => this.defense.interruptRevision,
        restoreNavigation: () => this._restoreNavigation()
      }))
      .register(createCraftSkill({ bot, GoalNear: this.GoalNear, policy }))
      .register(createSmeltSkill({ bot, GoalNear: this.GoalNear }))
      .register(createWorkstationSkill({ bot, policy }))
      .register(createGiveItemSkill({ bot, GoalNear: this.GoalNear, policy, restoreNavigation: () => this._restoreNavigation() }))
      .register(this.equipment.descriptor())
      .register(this.combat.attackDescriptor())
      .register(this.combat.guardDescriptor())
      .register(this.survival.descriptor())
      .register(this.defense.descriptor())

    this.orchestrator = new TaskOrchestrator({
      registry: this.registry,
      record,
      changed,
      cancelActive: reason => this._cancelActive(reason),
      checkpoint: async (context, skill) => {
        await this._startupWork
        context.assertActive()
        // Explicit combat owns its whole step. Configuration must not start a
        // new fight before it can turn the mode off.
        while (this.survival.isEating) {
          await new Promise(resolve => setTimeout(resolve, 50))
          context.assertActive()
        }
        if (['guard', 'attack_hostile', 'set_self_defense'].includes(skill)) return
        await this.defense.checkpoint(context)
      }
    })
  }

  get currentAction () {
    return this.orchestrator.snapshot()
  }

  get taskHistory () {
    return this.orchestrator.historySnapshot()
  }

  get skillCatalog () {
    return this.registry.list().filter(skill => this.policy.developerMode || skill.risk !== 'developer')
  }

  get autoEatEnabled () {
    return this.survival.enabled
  }

  get isEating () {
    return this.survival.isEating
  }

  get guard () {
    return this.combat.snapshot()
  }

  configure () {
    this.configureMovements()
    this.combat.configure(this.navigationMovements)
    this.survival.configure()
    this.defense.configure()
    this._startupAbort = new AbortController()
    const signal = this._startupAbort.signal
    this._startupWork = this.equipment.equipBest({ assertActive: () => signal.throwIfAborted() })
      .catch(() => {}).finally(() => { this._startupWork = null })
  }

  configureMovements () {
    const movements = new this.Movements(this.bot)
    movements.canDig = this.policy.developerMode
    movements.allow1by1towers = this.policy.developerMode
    movements.allowParkour = this.policy.developerMode
    if (!this.policy.developerMode) movements.scafoldingBlocks = []
    if ('placeCost' in movements && !this.policy.developerMode) movements.placeCost = 1000000
    this.navigationMovements = movements
    this._restoreNavigation()
    if (this.bot.pvp) {
      this.bot.pvp.movements = movements
      this.bot.pvp.viewDistance = this.policy.developerMode ? 32 : 16
    }
    if (this.bot.pathfinder) this.bot.pathfinder.searchRadius = this.policy.developerMode ? 192 : 96
  }

  dispose () {
    this.defense.dispose()
    this.combat.dispose()
    this.survival.dispose()
    void this.stop('session_disposed')
  }

  start (type, request) {
    if (type === 'guard' && request?.self === true) return this.orchestrator.start('set_self_defense', { enabled: true, radius: request.radius })
    return this.orchestrator.start(type, request)
  }

  startPlan (goal, steps) {
    steps = steps.map(step => step.skill === 'guard' && step.args?.self === true
      ? { ...step, skill: 'set_self_defense', args: { enabled: true, radius: step.args.radius } } : step)
    const normalized = steps.map((step, index) => ({
      stepId: step.stepId || `step-${index + 1}`,
      skill: step.skill,
      args: this.registry.prepare(step.skill, step.args).args
    }))
    for (const step of normalized) {
      if (this.policy.developerMode && step.skill === 'craft' && !RECIPES.has(step.args.item)) step.args.autoAcquire = false
    }
    return this.orchestrator.startPlan(goal, expandDependencies(this.bot, normalized))
  }

  async stop (reason = 'user_stop') {
    // Only task replacement preserves the user's mode; emergency stop, death,
    // disconnect and policy changes disable it.
    const defenseStop = this.defense.stop(reason === 'superseded')
    const cancelled = await this.orchestrator.cancel(reason)
    await defenseStop
    return cancelled
  }

  async setSelfDefense (request) {
    const prepared = this.registry.prepare('set_self_defense', request)
    // Publish disabled first so a resumed foreground checkpoint cannot restart
    // combat while an out-of-band toggle is waiting for the old fight to settle.
    if (!prepared.args.enabled) this.defense.enabled = false
    await this.defense.stop(true)
    const result = await prepared.descriptor.execute(prepared.args, { assertActive: () => {} })
    this.record('mode', result.message, result.effects)
  }

  getSnapshot () {
    return { ...buildWorldSnapshot({ bot: this.bot, survival: this.survival, combat: this.combat }), selfDefense: this.defense.snapshot() }
  }

  async _cancelActive () {
    this._startupAbort?.abort()
    await this._startupWork
    await this.defense.stop(true)
    this.combat.cancel()
    try { this.bot.stopDigging?.() } catch {}
    try { this.bot.pathfinder?.setGoal(null) } catch {}
    try { this.bot.clearControlStates?.() } catch {}
    this._restoreNavigation()
  }

  _restoreNavigation () {
    if (this.navigationMovements) this.bot.pathfinder?.setMovements?.(this.navigationMovements)
  }
}

module.exports = { GreenSkillRuntime, SAFE_FOOD_SCORES, WEAPON_SCORES }
