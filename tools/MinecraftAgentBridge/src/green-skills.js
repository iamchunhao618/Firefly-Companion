'use strict'

const {
  COLLECTABLE_BLOCKS,
  COLLECTABLE_GROUPS,
  HOSTILE_MOBS,
  normalizeCollectRequest,
  normalizeCraftRequest,
  normalizeHostileRequest,
  normalizeGuardRequest,
  normalizeBoolean
} = require('./validation')

const SAFE_FOOD_SCORES = new Map([
  ['golden_carrot', 20], ['cooked_beef', 19], ['cooked_porkchop', 18],
  ['cooked_mutton', 16], ['cooked_chicken', 15], ['cooked_rabbit', 14],
  ['bread', 13], ['baked_potato', 12], ['carrot', 9], ['apple', 8],
  ['melon_slice', 5], ['sweet_berries', 4]
])

const WEAPON_SCORES = new Map([
  ['netherite_sword', 100], ['diamond_sword', 90], ['iron_sword', 80],
  ['stone_sword', 65], ['wooden_sword', 50], ['golden_sword', 45],
  ['netherite_axe', 85], ['diamond_axe', 78], ['iron_axe', 70],
  ['stone_axe', 55], ['wooden_axe', 40], ['golden_axe', 35]
])

class GreenSkillRuntime {
  constructor ({ bot, Movements, goals, record, changed }) {
    this.bot = bot
    this.Movements = Movements
    this.GoalNear = goals.GoalNear
    this.GoalFollow = goals.GoalFollow
    this.record = record
    this.changed = changed
    this.currentAction = null
    this.autoEatEnabled = true
    this.isEating = false
    this.guard = null
    this.taskSequence = 0
    this.lastSurvivalTick = 0
    this.lastGuardMoveAt = 0
    this.guardTickBusy = false
    this._physicsTick = () => this._onPhysicsTick()
    this._stoppedAttacking = () => this._onStoppedAttacking()
  }

  configure () {
    const movements = new this.Movements(this.bot)
    movements.canDig = false
    movements.allow1by1towers = false
    movements.allowParkour = false
    movements.scafoldingBlocks = []
    if ('placeCost' in movements) movements.placeCost = 1000000
    if (this.bot.collectBlock) this.bot.collectBlock.movements = movements
    if (this.bot.pvp) {
      this.bot.pvp.movements = movements
      this.bot.pvp.followRange = 2
      this.bot.pvp.viewDistance = 16
      this.bot.pvp.attackRange = 3
    }
    this.bot.on('physicsTick', this._physicsTick)
    this.bot.on('stoppedAttacking', this._stoppedAttacking)
    void this._equipBest().catch(() => {})
  }

  dispose () {
    this.bot.off?.('physicsTick', this._physicsTick)
    this.bot.off?.('stoppedAttacking', this._stoppedAttacking)
    void this.stop('session_disposed')
  }

  start (type, request) {
    switch (type) {
      case 'collect': return this._startCollect(request)
      case 'craft': return this._startCraft(request)
      case 'equip_best': return this._startEquip()
      case 'attack_hostile': return this._startAttack(request)
      case 'guard': return this._startGuard(request)
      case 'set_auto_eat': return this._setAutoEat(request)
      default: throw new Error('这个 Green 技能不在白名单中。')
    }
  }

  async stop (reason = 'user_stop') {
    this.taskSequence += 1
    const hadAction = Boolean(this.currentAction || this.guard || this.bot.pvp?.target)
    this.guard = null
    this.currentAction = null
    try { this.bot.pvp?.forceStop?.() } catch {}
    try { this.bot.pvp?.stop?.() } catch {}
    try { await this.bot.collectBlock?.cancelTask?.() } catch {}
    try { this.bot.stopDigging?.() } catch {}
    try { this.bot.pathfinder?.setGoal(null) } catch {}
    try { this.bot.clearControlStates?.() } catch {}
    if (hadAction && reason === 'user_stop') this.record('task', '已中止当前 Minecraft 任务和战斗。')
    this.changed()
  }

  getSnapshot () {
    const bot = this.bot
    const entities = this._nearbyEntities(24)
    return {
      autoEatEnabled: this.autoEatEnabled,
      isEating: this.isEating,
      guard: this.guard ? { ...this.guard } : null,
      heldItem: itemSnapshot(bot.heldItem),
      experience: bot.experience
        ? { level: finiteOrNull(bot.experience.level), progress: finiteOrNull(bot.experience.progress), points: finiteOrNull(bot.experience.points) }
        : null,
      time: bot.time
        ? { day: finiteOrNull(bot.time.day), timeOfDay: finiteOrNull(bot.time.timeOfDay), isDay: Boolean(bot.time.isDay) }
        : null,
      raining: Boolean(bot.isRaining),
      nearbyEntities: entities,
      nearbyHostiles: entities.filter(entity => entity.hostile),
      nearbyResources: this._nearbyResources(16, 80)
    }
  }

  _startCollect (request) {
    const options = normalizeCollectRequest(request)
    this._requireIdle()
    return this._launchTask('collect', { block: options.block, requested: options.count, completed: 0, phase: 'searching' }, async taskId => {
      const requestedNames = COLLECTABLE_GROUPS.get(options.block) || [options.block]
      const blockIds = requestedNames
        .map(name => this.bot.registry?.blocksByName?.[name]?.id)
        .filter(Number.isInteger)
      if (blockIds.length === 0) throw new Error(`当前 Minecraft 版本不存在采集目标 ${options.block}。`)
      const matching = blockIds.length === 1 ? blockIds[0] : blockIds
      const attempted = new Set()
      let completed = 0
      let lastFailure = ''
      while (completed < options.count) {
        this._assertTask(taskId)
        const positions = this.bot.findBlocks({
          matching,
          maxDistance: options.maxDistance,
          count: Math.max(16, (options.count - completed) * 6)
        }) || []
        const targets = positions
          .map(position => this.bot.blockAt(position))
          .filter(block => block && requestedNames.includes(block.name) && this.bot.canDigBlock?.(block) !== false)
          .filter(block => !attempted.has(blockPositionKey(block.position)))
          .sort((left, right) => compareCollectionTargets(this.bot, left, right))
        if (targets.length === 0) break

        let madeProgress = false
        for (const target of targets) {
          this._assertTask(taskId)
          attempted.add(blockPositionKey(target.position))
          try {
            let liveBlock = this.bot.blockAt(target.position)
            if (!liveBlock || !requestedNames.includes(liveBlock.name)) continue
            const distance = this.bot.entity?.position?.distanceTo?.(liveBlock.position) ?? Number.POSITIVE_INFINITY
            if (distance > 4.25) {
              this._updateTask(taskId, { phase: 'moving_to_block', completed, target: blockPositionKey(liveBlock.position) })
              await this.bot.pathfinder.goto(new this.GoalNear(liveBlock.position.x, liveBlock.position.y, liveBlock.position.z, 2))
              this._assertTask(taskId)
              liveBlock = this.bot.blockAt(target.position)
              if (!liveBlock || !requestedNames.includes(liveBlock.name)) continue
            }
            this._updateTask(taskId, { phase: 'digging', completed, target: blockPositionKey(liveBlock.position) })
            await this.bot.tool?.equipForBlock?.(liveBlock, {})
            this._assertTask(taskId)
            if (!this.bot.dig) throw new Error('Mineflayer 挖掘接口没有正确加载。')
            await this.bot.dig(liveBlock)
            this._assertTask(taskId)
            completed += 1
            madeProgress = true
            this._updateTask(taskId, { phase: 'collecting', completed })
            await delay(120)
            break
          } catch (error) {
            lastFailure = safeText(error?.message || error, 200)
          }
        }
        if (!madeProgress) break
      }
      if (completed === 0) {
        const detail = lastFailure ? `；最近一次尝试：${lastFailure}` : ''
        throw new Error(`附近 ${options.maxDistance} 格内没有可到达并安全挖掘的 ${options.block}${detail}`)
      }
      this._updateTask(taskId, { completed, phase: 'verifying' })
      if (completed < options.count) {
        throw new Error(`只成功采集 ${options.block} × ${completed}，其余目标不可到达。`)
      }
      return `采集完成：${options.block} × ${completed}。`
    })
  }

  _startCraft (request) {
    const options = normalizeCraftRequest(request)
    this._requireIdle()
    return this._launchTask('craft', { item: options.item, requested: options.count, phase: 'checking_recipe' }, async taskId => {
      const itemData = this.bot.registry?.itemsByName?.[options.item]
      if (!itemData) throw new Error(`当前 Minecraft 版本不存在物品 ${options.item}。`)
      let table = null
      let recipes = this.bot.recipesFor?.(itemData.id, null, options.count, null) || []
      if (recipes.length === 0) {
        const tableData = this.bot.registry?.blocksByName?.crafting_table
        table = tableData ? this.bot.findBlock({ matching: tableData.id, maxDistance: 12 }) : null
        if (table) recipes = this.bot.recipesFor?.(itemData.id, null, options.count, table) || []
      }
      if (recipes.length === 0) throw new Error(`当前材料不足，或附近没有完成 ${options.item} 所需的工作台。`)
      if (table && this.bot.entity.position.distanceTo(table.position) > 4) {
        this._updateTask(taskId, { phase: 'moving_to_table' })
        await this.bot.pathfinder.goto(new this.GoalNear(table.position.x, table.position.y, table.position.z, 3))
        this._assertTask(taskId)
      }
      const recipe = recipes[0]
      const outputPerCraft = Math.max(1, Number(recipe.result?.count) || 1)
      const executions = Math.ceil(options.count / outputPerCraft)
      this._updateTask(taskId, { phase: 'crafting', executions })
      await this.bot.craft(recipe, executions, table)
      this._assertTask(taskId)
      return `合成完成：${options.item}，目标数量 ${options.count}。`
    })
  }

  _startEquip () {
    this._requireIdle()
    return this._launchTask('equip_best', { phase: 'equipping' }, async taskId => {
      await this._equipBest()
      this._assertTask(taskId)
      return '已经穿上当前背包中最好的护甲，并装备了最佳近战武器。'
    })
  }

  _startAttack (request) {
    const options = normalizeHostileRequest(request)
    this._requireIdle()
    if (Number(this.bot.health) <= 6) throw new Error('生命值过低，拒绝主动进入战斗。')
    const target = this._nearestHostile(options.radius, options.mob)
    if (!target) throw new Error(options.mob ? `附近没有 ${options.mob}。` : '附近没有安全白名单中的敌对生物。')
    return this._launchTask('attack_hostile', {
      mob: safeEntityName(target), targetId: target.id ?? null, phase: 'equipping'
    }, async taskId => {
      await this._equipBest()
      this._assertTask(taskId)
      if (!this.bot.pvp?.attack) throw new Error('PvE 插件没有正确加载。')
      this._updateTask(taskId, { phase: 'fighting' })
      this.bot.pvp.attack(target)
      const deadline = Date.now() + 30000
      while (Date.now() < deadline) {
        await delay(250)
        this._assertTask(taskId)
        if (Number(this.bot.health) <= 6) {
          this.bot.pvp.forceStop?.()
          throw new Error('生命值降到撤退阈值，已经停止战斗。')
        }
        if (!this.bot.entities?.[target.id] || target.isValid === false || !this.bot.pvp.target) {
          return `PvE 完成：已结束与 ${safeEntityName(target)} 的战斗。`
        }
      }
      this.bot.pvp.forceStop?.()
      throw new Error('战斗超过 30 秒，已按安全上限停止。')
    })
  }

  _startGuard (request) {
    const options = normalizeGuardRequest(request)
    if (this.currentAction && this.currentAction.type !== 'guard') throw new Error('请先停止当前任务，再开启护卫。')
    const player = this.bot.players?.[options.player]?.entity
    if (!player) throw new Error(`当前看不到玩家 ${options.player}。`)
    this.taskSequence += 1
    this.guard = { player: options.player, radius: options.radius, startedAt: new Date().toISOString() }
    this.currentAction = { type: 'guard', player: options.player, radius: options.radius, phase: 'guarding', startedAt: this.guard.startedAt }
    this.record('task', `开始护卫 ${options.player}；只会攻击 ${options.radius} 格内的敌对生物。`)
    this.changed()
    return this.currentAction
  }

  _setAutoEat (request) {
    this.autoEatEnabled = normalizeBoolean(request?.enabled, true)
    this.record('task', this.autoEatEnabled ? '自动进食已开启。' : '自动进食已关闭。')
    this.changed()
    return { enabled: this.autoEatEnabled }
  }

  _launchTask (type, details, work) {
    const taskId = ++this.taskSequence
    this.currentAction = { taskId, type, ...details, startedAt: new Date().toISOString() }
    this.record('task', `开始任务：${type}。`)
    this.changed()
    Promise.resolve()
      .then(() => work(taskId))
      .then(message => {
        if (!this._isTaskActive(taskId)) return
        this.record('task', message)
        this.currentAction = null
        this.changed()
      })
      .catch(error => {
        if (!this._isTaskActive(taskId)) return
        this.record('task_error', `任务失败：${safeText(error?.message || error, 300)}`)
        this.currentAction = null
        this.changed()
      })
    return this.currentAction
  }

  _requireIdle () {
    if (this.currentAction || this.guard || this.bot.pvp?.target) throw new Error('当前已有 Minecraft 任务；请先点击“立即停止”。')
  }

  _isTaskActive (taskId) {
    return this.currentAction?.taskId === taskId && this.taskSequence === taskId
  }

  _assertTask (taskId) {
    if (!this._isTaskActive(taskId)) throw new Error('任务已取消。')
  }

  _updateTask (taskId, values) {
    if (!this._isTaskActive(taskId)) return
    Object.assign(this.currentAction, values)
    this.changed()
  }

  async _equipBest () {
    await this.bot.armorManager?.equipAll?.()
    const weapon = (this.bot.inventory?.items?.() || [])
      .filter(item => WEAPON_SCORES.has(item.name))
      .sort((left, right) => WEAPON_SCORES.get(right.name) - WEAPON_SCORES.get(left.name))[0]
    if (weapon) await this.bot.equip(weapon, 'hand')
  }

  _onPhysicsTick () {
    const now = Date.now()
    if (now - this.lastSurvivalTick < 500) return
    this.lastSurvivalTick = now
    if (this.autoEatEnabled && !this.isEating && (!this.currentAction || this.currentAction.type === 'guard')) {
      if (Number(this.bot.food) <= 14 || Number(this.bot.health) <= 10) {
        void this._maybeAutoEat()
        return
      }
    }
    if (this.guard && !this.guardTickBusy) {
      this.guardTickBusy = true
      void this._guardTick(now).finally(() => { this.guardTickBusy = false })
    }
  }

  async _guardTick (now) {
    const guard = this.guard
    if (!guard) return
    const player = this.bot.players?.[guard.player]?.entity
    if (!player) {
      this.currentAction = { ...this.currentAction, phase: 'waiting_for_player' }
      this.changed()
      return
    }
    if (Number(this.bot.health) <= 6) {
      try { this.bot.pvp?.forceStop?.() } catch {}
      this.currentAction = { ...this.currentAction, phase: 'retreating', target: null }
      if (now - this.lastGuardMoveAt > 2000) {
        this.lastGuardMoveAt = now
        this.bot.pathfinder.setGoal(new this.GoalFollow(player, 3), true)
      }
      this.changed()
      return
    }
    if (this.bot.pvp?.target) return
    const target = this._nearestHostileTo(player.position, guard.radius)
    if (target) {
      try {
        await this._equipBest()
        if (!this.guard) return
        this.currentAction = { ...this.currentAction, phase: 'fighting', target: safeEntityName(target) }
        this.bot.pvp.attack(target)
        this.record('pve', `护卫发现 ${safeEntityName(target)}，开始迎战。`)
        this.changed()
      } catch (error) {
        this.record('task_error', `护卫动作失败：${safeText(error?.message || error, 200)}`)
      }
      return
    }
    this.currentAction = { ...this.currentAction, phase: 'guarding', target: null }
    if (now - this.lastGuardMoveAt > 2500) {
      this.lastGuardMoveAt = now
      this.bot.pathfinder.setGoal(new this.GoalFollow(player, 3), true)
    }
    this.changed()
  }

  _onStoppedAttacking () {
    if (!this.guard || !this.currentAction || this.currentAction.type !== 'guard') return
    this.currentAction = { ...this.currentAction, phase: 'guarding', target: null }
    this.changed()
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
      this.record('task_error', `自动进食失败：${safeText(error?.message || error, 200)}`)
    } finally {
      this.isEating = false
      this.changed()
    }
  }

  _nearestHostile (radius, requestedMob = '') {
    const origin = this.bot.entity?.position
    if (!origin) return null
    return Object.values(this.bot.entities || {})
      .filter(entity => isHostile(entity) && (!requestedMob || safeEntityName(entity) === requestedMob))
      .filter(entity => entity.position && origin.distanceTo(entity.position) <= radius)
      .sort((left, right) => origin.distanceTo(left.position) - origin.distanceTo(right.position))[0] || null
  }

  _nearestHostileTo (position, radius) {
    return Object.values(this.bot.entities || {})
      .filter(entity => isHostile(entity) && entity.position && position.distanceTo(entity.position) <= radius)
      .sort((left, right) => position.distanceTo(left.position) - position.distanceTo(right.position))[0] || null
  }

  _nearbyEntities (radius) {
    const origin = this.bot.entity?.position
    if (!origin) return []
    return Object.values(this.bot.entities || {})
      .filter(entity => entity && entity !== this.bot.entity && entity.position)
      .map(entity => ({
        id: finiteOrNull(entity.id),
        name: safeEntityName(entity),
        displayName: safeText(entity.displayName || entity.username || safeEntityName(entity), 60),
        type: safeText(entity.type || '', 30),
        hostile: isHostile(entity),
        distance: round(origin.distanceTo(entity.position), 1),
        position: vectorSnapshot(entity.position),
        health: finiteOrNull(entity.health)
      }))
      .filter(entity => entity.distance !== null && entity.distance <= radius)
      .sort((left, right) => left.distance - right.distance)
      .slice(0, 40)
  }

  _nearbyResources (radius, maximum) {
    const ids = [...COLLECTABLE_BLOCKS]
      .map(name => this.bot.registry?.blocksByName?.[name]?.id)
      .filter(Number.isInteger)
    if (ids.length === 0 || !this.bot.findBlocks) return []
    const positions = this.bot.findBlocks({ matching: ids, maxDistance: radius, count: maximum }) || []
    const counts = new Map()
    for (const position of positions) {
      const name = this.bot.blockAt(position)?.name
      if (name && COLLECTABLE_BLOCKS.has(name)) counts.set(name, (counts.get(name) || 0) + 1)
    }
    return [...counts.entries()]
      .map(([name, count]) => ({ name, count }))
      .sort((left, right) => right.count - left.count || left.name.localeCompare(right.name))
  }
}

function isHostile (entity) {
  return entity?.type === 'mob' && !hasCustomName(entity) && HOSTILE_MOBS.has(safeEntityName(entity))
}

function hasCustomName (entity) {
  const value = entity?.customName || entity?.nametag
  return typeof value === 'string' ? value.trim().length > 0 : Boolean(value)
}

function safeEntityName (entity) {
  return String(entity?.name || entity?.mobType || '').trim().toLowerCase().replace(/[^a-z0-9_]/g, '').slice(0, 64)
}

function blockPositionKey (position) {
  return position ? `${Math.floor(position.x)},${Math.floor(position.y)},${Math.floor(position.z)}` : 'unknown'
}

function compareCollectionTargets (bot, left, right) {
  const origin = bot.entity?.position
  const leftVisible = bot.canSeeBlock?.(left) === false ? 1 : 0
  const rightVisible = bot.canSeeBlock?.(right) === false ? 1 : 0
  if (leftVisible !== rightVisible) return leftVisible - rightVisible
  const leftDistance = origin?.distanceTo?.(left.position) ?? Number.POSITIVE_INFINITY
  const rightDistance = origin?.distanceTo?.(right.position) ?? Number.POSITIVE_INFINITY
  const leftReachableNow = leftDistance <= 4.25 ? 0 : 1
  const rightReachableNow = rightDistance <= 4.25 ? 0 : 1
  if (leftReachableNow !== rightReachableNow) return leftReachableNow - rightReachableNow
  if (left.position.y !== right.position.y) return left.position.y - right.position.y
  return leftDistance - rightDistance
}

function itemSnapshot (item) {
  return item ? { name: item.name || '', displayName: safeText(item.displayName || item.name, 80), count: finiteOrNull(item.count) } : null
}

function vectorSnapshot (position) {
  return position ? { x: round(position.x, 2), y: round(position.y, 2), z: round(position.z, 2) } : null
}

function finiteOrNull (value) {
  const number = Number(value)
  return Number.isFinite(number) ? number : null
}

function round (value, digits) {
  if (!Number.isFinite(value)) return null
  const factor = 10 ** digits
  return Math.round(value * factor) / factor
}

function safeText (value, maxLength) {
  const text = String(value ?? '').replace(/[\0\r\n]+/g, ' ').trim()
  return text.length > maxLength ? `${text.slice(0, maxLength)}…` : text
}

function delay (milliseconds) {
  return new Promise(resolve => setTimeout(resolve, milliseconds))
}

module.exports = { GreenSkillRuntime, SAFE_FOOD_SCORES, WEAPON_SCORES }
