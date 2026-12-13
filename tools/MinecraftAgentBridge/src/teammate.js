'use strict'

// Teammate presence (T1): what the character does and notices when nobody gave it a task.
//
// * Idle behaviour uses only safe actions: stay near the player (GoalFollow), pick up dropped
//   items close to the player, and glance at the player. It never digs, places, or attacks,
//   and any player task or emergency stop takes precedence immediately.
// * A pure event detector compares consecutive observations and reports things a teammate would
//   remark on (player hurt or low on health, a monster near the player, nightfall, a rare ore,
//   the player wandering far away). Events carry a cooldown so the character is not spammy;
//   the desktop app turns them into spoken, in-character lines.

const RARE_ORES = new Set(['diamond_ore', 'deepslate_diamond_ore', 'emerald_ore', 'deepslate_emerald_ore', 'ancient_debris'])

const EVENT_RULES = {
  owner_hurt: { cooldownMs: 20000, priority: 'high' },
  owner_low_health: { cooldownMs: 60000, priority: 'high' },
  owner_died: { cooldownMs: 30000, priority: 'high' },
  hostile_near_owner: { cooldownMs: 45000, priority: 'high' },
  bot_low_health: { cooldownMs: 60000, priority: 'high' },
  nightfall: { cooldownMs: 600000, priority: 'normal' },
  daybreak: { cooldownMs: 600000, priority: 'normal' },
  rare_ore: { cooldownMs: 300000, priority: 'normal' },
  owner_far: { cooldownMs: 120000, priority: 'normal' },
  rain_start: { cooldownMs: 600000, priority: 'low' }
}

/**
 * Compares two observations and returns teammate events. Pure: `state.lastFired` is the only
 * thing it mutates (per-event cooldowns).
 * @param {object|null} prev previous observation
 * @param {object} curr current observation
 * @param {number} nowMs
 * @param {{lastFired: Map<string, number>, seenOres: Map<string, number>}} state
 */
function detectTeammateEvents (prev, curr, nowMs, state) {
  const events = []
  const fire = (kind, message, detail = {}) => {
    const rule = EVENT_RULES[kind]
    const key = detail.key ? `${kind}:${detail.key}` : kind
    const last = state.lastFired.get(key)
    if (last !== undefined && nowMs - last < rule.cooldownMs) return
    state.lastFired.set(key, nowMs)
    events.push({ kind, priority: rule.priority, message, detail })
  }
  if (!curr) return events
  const owner = curr.ownerName || '玩家'

  if (prev && isNumber(prev.ownerHealth) && isNumber(curr.ownerHealth)) {
    if (curr.ownerHealth <= 0 && prev.ownerHealth > 0) {
      fire('owner_died', `${owner} 倒下了`, { health: curr.ownerHealth })
    } else if (curr.ownerHealth <= 6 && prev.ownerHealth > 6) {
      fire('owner_low_health', `${owner} 血量很低了（${round(curr.ownerHealth)}/20）`, { health: curr.ownerHealth })
    } else if (prev.ownerHealth - curr.ownerHealth >= 4) {
      fire('owner_hurt', `${owner} 刚刚受了伤（掉了 ${round(prev.ownerHealth - curr.ownerHealth)} 点血）`, { health: curr.ownerHealth })
    }
  }
  if (prev && isNumber(prev.botHealth) && isNumber(curr.botHealth) && curr.botHealth <= 6 && prev.botHealth > 6) {
    fire('bot_low_health', `你自己的血量很低了（${round(curr.botHealth)}/20）`, { health: curr.botHealth })
  }
  const hostiles = curr.hostilesNearOwner || []
  if (hostiles.length > 0 && (!prev || (prev.hostilesNearOwner || []).length === 0)) {
    fire('hostile_near_owner', `${owner} 附近出现了 ${hostiles.slice(0, 3).join('、')}`, { hostiles: hostiles.slice(0, 5) })
  }
  if (prev && isNumber(prev.timeOfDay) && isNumber(curr.timeOfDay)) {
    if (prev.timeOfDay < 12500 && curr.timeOfDay >= 12500 && curr.timeOfDay < 23000) {
      fire('nightfall', '天黑了，怪物要开始出来了')
    } else if ((prev.timeOfDay >= 22500 || prev.timeOfDay < 300) && curr.timeOfDay >= 300 && curr.timeOfDay < 2000 && prev.timeOfDay !== curr.timeOfDay && prev.timeOfDay >= 12500) {
      fire('daybreak', '天亮了')
    }
  }
  for (const ore of curr.rareOres || []) {
    const key = `${ore.name}:${Math.round(ore.x)},${Math.round(ore.y)},${Math.round(ore.z)}`
    if (state.seenOres.has(key)) continue
    state.seenOres.set(key, nowMs)
    fire('rare_ore', `附近 ${round(ore.distance)} 格内有${oreName(ore.name)}`, { key: ore.name, ore: ore.name, distance: ore.distance })
    break
  }
  if (prev && isNumber(prev.ownerDistance) && isNumber(curr.ownerDistance) && curr.ownerDistance > 48 && prev.ownerDistance <= 48) {
    fire('owner_far', `${owner} 走得有点远了（约 ${Math.round(curr.ownerDistance)} 格）`, { distance: curr.ownerDistance })
  }
  if (prev && !prev.raining && curr.raining) {
    fire('rain_start', '下雨了')
  }
  return events
}

/** Reads what the detector needs from a live Mineflayer bot. */
function observe (bot, ownerName, hostileCheck) {
  const self = bot.entity
  if (!self) return null
  const owner = ownerName ? bot.players?.[ownerName]?.entity : null
  const ownerHealth = owner ? readHealth(owner) : null
  const hostilesNearOwner = owner
    ? Object.values(bot.entities || {})
      .filter(entity => entity && entity !== owner && entity !== self && entity.position && hostileCheck(entity) &&
        entity.position.distanceTo(owner.position) <= 8)
      .map(entity => String(entity.displayName || entity.name || 'mob').slice(0, 24))
    : []
  const rareOres = []
  if (typeof bot.findBlocks === 'function' && bot.registry?.blocksByName) {
    const ids = [...RARE_ORES].map(name => bot.registry.blocksByName[name]?.id).filter(id => id !== undefined)
    if (ids.length > 0) {
      for (const position of bot.findBlocks({ matching: ids, maxDistance: 12, count: 3 }) || []) {
        const block = bot.blockAt?.(position)
        rareOres.push({ name: block?.name || 'ore', x: position.x, y: position.y, z: position.z, distance: position.distanceTo(self.position) })
      }
    }
  }
  return {
    ownerName,
    ownerHealth,
    ownerDistance: owner ? owner.position.distanceTo(self.position) : null,
    botHealth: isNumber(bot.health) ? bot.health : null,
    timeOfDay: isNumber(bot.time?.timeOfDay) ? bot.time.timeOfDay : null,
    raining: Boolean(bot.isRaining),
    hostilesNearOwner,
    rareOres
  }
}

/**
 * Drives the idle behaviour and the event detector once per tick. The controller owns the bot
 * and tells us when a task is running (`isBusy`); we never fight a task for the pathfinder.
 */
class TeammateBehavior {
  constructor ({ getBot, isBusy, record, GoalFollow, GoalNear, isHostile, now = () => Date.now() }) {
    this._getBot = getBot
    this._isBusy = isBusy
    this._record = record
    this._GoalFollow = GoalFollow
    this._GoalNear = GoalNear
    this._isHostile = isHostile
    this._now = now
    this.enabled = true
    this.followRange = 3
    this.owner = null
    this._following = false
    this._prev = null
    this._lastLookMs = 0
    this._lastPickupMs = 0
    this._state = { lastFired: new Map(), seenOres: new Map() }
    this._timer = null
  }

  start (intervalMs = 1000) {
    if (this._timer) return
    this._timer = setInterval(() => {
      try {
        this.tick()
      } catch (error) {
        this._record('teammate_error', `队友行为异常：${String(error?.message || error).slice(0, 200)}`)
      }
    }, intervalMs)
    if (this._timer.unref) this._timer.unref()
  }

  stop () {
    if (this._timer) clearInterval(this._timer)
    this._timer = null
    this._following = false
    this._prev = null
  }

  setEnabled (enabled) {
    this.enabled = Boolean(enabled)
    if (!this.enabled) this._release()
    this._record('teammate', this.enabled ? '队友自主陪伴已开启。' : '队友自主陪伴已关闭。', { kind: 'autonomy', enabled: this.enabled })
  }

  /** A task started (or was stopped by the player): give the pathfinder back. */
  yieldToTask () {
    this._following = false
  }

  snapshot () {
    return { enabled: this.enabled, following: this._following, owner: this.owner, followRange: this.followRange }
  }

  tick () {
    const bot = this._getBot()
    if (!bot?.entity) return
    const owner = this._resolveOwner(bot)
    this.owner = owner?.username || null
    const nowMs = this._now()
    const curr = observe(bot, this.owner, entity => this._isHostile(entity))
    for (const event of detectTeammateEvents(this._prev, curr, nowMs, this._state)) {
      this._record('teammate', event.message, { kind: event.kind, priority: event.priority, ...event.detail })
    }
    this._prev = curr
    if (!this.enabled || this._isBusy() || !owner?.entity) return
    this._idle(bot, owner.entity, nowMs)
  }

  _idle (bot, ownerEntity, nowMs) {
    const distance = ownerEntity.position.distanceTo(bot.entity.position)
    if (distance > this.followRange + 4 && !this._following) {
      bot.pathfinder?.setGoal(new this._GoalFollow(ownerEntity, this.followRange), true)
      this._following = true
      return
    }
    if (this._following) return
    // close to the player and nothing to do: collect drops near them, or look at them now and then
    if (nowMs - this._lastPickupMs > 8000) {
      const drop = Object.values(bot.entities || {}).find(entity =>
        entity && entity.name === 'item' && entity.position &&
        entity.position.distanceTo(bot.entity.position) <= 6 &&
        entity.position.distanceTo(ownerEntity.position) <= 10)
      if (drop) {
        this._lastPickupMs = nowMs
        bot.pathfinder?.setGoal(new this._GoalNear(drop.position.x, drop.position.y, drop.position.z, 0), false)
        return
      }
    }
    if (nowMs - this._lastLookMs > 5000 && distance <= this.followRange + 3) {
      this._lastLookMs = nowMs
      const eye = ownerEntity.height || 1.62
      void bot.lookAt?.(ownerEntity.position.offset(0, eye, 0), false)
    }
  }

  _release () {
    const bot = this._getBot()
    if (this._following && !this._isBusy()) bot?.pathfinder?.setGoal(null)
    this._following = false
  }

  _resolveOwner (bot) {
    const players = Object.values(bot.players || {}).filter(player => player && player.username !== bot.username && player.entity)
    if (this.owner) {
      const known = players.find(player => player.username === this.owner)
      if (known) return known
    }
    let nearest = null
    for (const player of players) {
      const distance = player.entity.position.distanceTo(bot.entity.position)
      if (!nearest || distance < nearest.distance) nearest = { player, distance }
    }
    return nearest?.player || null
  }
}

function readHealth (entity) {
  if (isNumber(entity.health)) return entity.health
  const metadata = entity.metadata
  if (Array.isArray(metadata)) {
    // living entities sync health in metadata; the index differs by version, so take the first plausible float
    for (const index of [9, 8, 7]) if (isNumber(metadata[index]) && metadata[index] >= 0 && metadata[index] <= 40) return metadata[index]
  }
  return null
}

function oreName (name) {
  if (name.includes('diamond')) return '钻石矿'
  if (name.includes('emerald')) return '绿宝石矿'
  if (name === 'ancient_debris') return '远古残骸'
  return name
}

function isNumber (value) {
  return typeof value === 'number' && Number.isFinite(value)
}

function round (value) {
  return Math.round(value * 10) / 10
}

module.exports = { TeammateBehavior, detectTeammateEvents, observe, EVENT_RULES }
