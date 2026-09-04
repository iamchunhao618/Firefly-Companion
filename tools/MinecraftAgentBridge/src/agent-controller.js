'use strict'

const { EventEmitter } = require('node:events')
const {
  normalizeConnectionOptions,
  normalizeChatMessage,
  normalizePlayerName,
  normalizeFollowRange
} = require('./validation')
const { GreenSkillRuntime } = require('./green-skills')

class MinecraftAgentController extends EventEmitter {
  constructor ({
    createBot,
    pathfinderPlugin,
    toolPlugin,
    collectBlockPlugin,
    armorManagerPlugin,
    pvpPlugin,
    Movements,
    goals,
    profilesFolder
  }) {
    super()
    this._createBot = createBot
    this._pathfinderPlugin = pathfinderPlugin
    this._toolPlugin = toolPlugin
    this._collectBlockPlugin = collectBlockPlugin
    this._armorManagerPlugin = armorManagerPlugin
    this._pvpPlugin = pvpPlugin
    this._Movements = Movements
    this._GoalFollow = goals.GoalFollow
    this._GoalNear = goals.GoalNear
    this._profilesFolder = profilesFolder
    this._bot = null
    this._status = 'idle'
    this._lastError = ''
    this._connection = null
    this._currentAction = null
    this._events = []
    this._eventSequence = 0
    this._serial = Promise.resolve()
    this._generation = 0
    this._authPrompt = null
    this._greenSkills = null
  }

  connect (input) {
    return this._enqueue(async () => {
      if (this._bot) throw new Error('角色已经在连接或游戏中，请先断开。')
      const options = normalizeConnectionOptions(input, this._profilesFolder)
      this._generation += 1
      const generation = this._generation
      this._status = 'connecting'
      this._lastError = ''
      this._authPrompt = null
      this._connection = {
        host: options.host,
        port: options.port,
        auth: options.auth,
        requestedUsername: options.auth === 'offline' ? options.username : 'Microsoft account',
        version: options.version || 'auto'
      }
      this._record('status', `正在连接 ${options.host}:${options.port}`)

      const botOptions = {
        ...options,
        onMsaCode: data => this._onMicrosoftCode(data, generation),
        hideErrors: true,
        checkTimeoutInterval: 30000,
        closeTimeout: 60000
      }
      const bot = this._createBot(botOptions)
      this._bot = bot
      bot.loadPlugin(this._pathfinderPlugin)
      for (const plugin of [this._toolPlugin, this._collectBlockPlugin, this._armorManagerPlugin, this._pvpPlugin]) {
        if (typeof plugin === 'function') bot.loadPlugin(plugin)
      }
      this._greenSkills = new GreenSkillRuntime({
        bot,
        Movements: this._Movements,
        goals: { GoalNear: this._GoalNear, GoalFollow: this._GoalFollow },
        record: (type, message, data) => this._record(type, message, data),
        changed: () => this._changed()
      })
      this._bindBot(bot, generation)
      this._changed()
      return this.getState()
    })
  }

  async disconnect () {
    await this._greenSkills?.stop('disconnect')
    return this._enqueue(async () => {
      const bot = this._bot
      const greenSkills = this._greenSkills
      this._generation += 1
      this._bot = null
      this._greenSkills = null
      this._currentAction = null
      this._authPrompt = null
      this._status = 'disconnected'
      if (bot) {
        try { greenSkills?.dispose() } catch {}
        try { bot.pathfinder?.setGoal(null) } catch {}
        try { bot.clearControlStates?.() } catch {}
        try { bot.quit('Firefly Companion stopped the local experiment.') } catch {}
      }
      this._record('status', '已主动断开 Minecraft。')
      this._changed()
      return this.getState()
    })
  }

  performAction (request) {
    const type = request && typeof request.type === 'string' ? request.type : ''
    if (type === 'stop') return this._stop()
    return this._enqueue(async () => {
      switch (type) {
        case 'say': return this._say(request.message)
        case 'follow': return this._follow(request.player, request.range)
        case 'look_at': return this._lookAt(request.player)
        case 'collect':
        case 'craft':
        case 'equip_best':
        case 'attack_hostile':
        case 'guard':
        case 'set_auto_eat':
          this._requireReady()
          // A concrete task naturally supersedes passive follow/look movement.
          // Requiring a separate stop command made every Green skill appear
          // broken after the user had ever asked the character to follow.
          if (this._currentAction) this._stopNavigationForTask()
          this._greenSkills?.start(type, request)
          return this.getState()
        default: throw new Error('这个动作不在实验版白名单中。')
      }
    })
  }

  getState () {
    const bot = this._bot
    const entity = bot?.entity
    return {
      status: this._status,
      connected: this._status === 'ready',
      connection: this._connection,
      bot: bot
        ? {
            username: bot.username || this._connection?.requestedUsername || '',
            version: bot.version || '',
            health: finiteOrNull(bot.health),
            food: finiteOrNull(bot.food),
            oxygen: finiteOrNull(bot.oxygenLevel),
            dimension: bot.game?.dimension || '',
            gameMode: bot.game?.gameMode || '',
            position: vectorSnapshot(entity?.position),
            isMoving: Boolean(bot.pathfinder?.isMoving?.())
          }
        : null,
      currentAction: this._greenSkills?.currentAction || this._currentAction,
      nearbyPlayers: this._nearbyPlayers(bot),
      inventory: this._inventory(bot),
      world: this._status === 'ready' ? this._greenSkills?.getSnapshot() || null : null,
      authPrompt: this._authPrompt,
      lastError: this._lastError,
      events: this._events.slice(-60)
    }
  }

  async shutdown () {
    await this.disconnect()
  }

  _bindBot (bot, generation) {
    const active = () => this._bot === bot && this._generation === generation
    bot.on('login', () => {
      if (!active()) return
      this._status = 'login'
      this._record('status', `账号已登录：${bot.username || '等待角色资料'}`)
      this._changed()
    })
    bot.once('spawn', () => {
      if (!active()) return
      this._configureSafeMovements(bot)
      this._greenSkills?.configure()
      this._status = 'ready'
      this._authPrompt = null
      this._record('spawn', `${bot.username || 'AI 角色'} 已进入世界。`)
      this._changed()
    })
    bot.on('chat', (username, message) => {
      if (!active() || username === bot.username) return
      const safeUsername = safeText(username, 32)
      const safeMessage = safeText(message, 300)
      this._record('chat', `<${safeUsername}> ${safeMessage}`, { username: safeUsername, message: safeMessage })
    })
    bot.on('whisper', (username, message) => {
      if (!active() || username === bot.username) return
      const safeUsername = safeText(username, 32)
      const safeMessage = safeText(message, 300)
      this._record('whisper', `${safeUsername} 悄悄说：${safeMessage}`, { username: safeUsername, message: safeMessage })
    })
    bot.on('health', () => {
      if (active()) this._changed()
    })
    bot.on('death', () => {
      if (!active()) return
      this._currentAction = null
      void this._greenSkills?.stop('death')
      this._record('death', 'AI 角色死亡，等待游戏重生。')
      this._changed()
    })
    bot.on('playerJoined', player => {
      if (active()) this._record('player', `${safeText(player?.username, 32)} 加入了游戏。`)
    })
    bot.on('playerLeft', player => {
      if (active()) this._record('player', `${safeText(player?.username, 32)} 离开了游戏。`)
    })
    bot.on('kicked', reason => {
      if (!active()) return
      this._lastError = `被服务器移出：${serializeReason(reason)}`
      this._status = 'error'
      this._record('error', this._lastError)
      this._changed()
    })
    bot.on('error', error => {
      if (!active()) return
      this._lastError = safeText(error?.message || error, 500)
      this._status = 'error'
      this._record('error', this._lastError)
      this._changed()
    })
    bot.on('end', reason => {
      if (!active()) return
      this._bot = null
      try { this._greenSkills?.dispose() } catch {}
      this._greenSkills = null
      this._currentAction = null
      this._status = this._lastError ? 'error' : 'disconnected'
      this._record('status', `连接结束：${safeText(reason || 'server closed', 200)}`)
      this._changed()
    })
  }

  _configureSafeMovements (bot) {
    const movements = new this._Movements(bot)
    movements.canDig = false
    movements.allow1by1towers = false
    movements.allowParkour = false
    movements.scafoldingBlocks = []
    if ('placeCost' in movements) movements.placeCost = 1000000
    bot.pathfinder.setMovements(movements)
    bot.pathfinder.thinkTimeout = 2000
    bot.pathfinder.tickTimeout = 30
    bot.pathfinder.searchRadius = 64
  }

  _requireReady () {
    if (!this._bot || this._status !== 'ready' || !this._bot.entity) {
      throw new Error('角色尚未进入世界。')
    }
    return this._bot
  }

  _say (rawMessage) {
    const bot = this._requireReady()
    const message = normalizeChatMessage(rawMessage)
    bot.chat(message)
    this._record('action', `发送聊天：${message}`)
    return this.getState()
  }

  _follow (rawPlayer, rawRange) {
    const bot = this._requireReady()
    if (this._greenSkills?.currentAction) throw new Error('当前已有 Minecraft 任务；请先停止。')
    const player = normalizePlayerName(rawPlayer)
    const range = normalizeFollowRange(rawRange)
    const target = bot.players?.[player]?.entity
    if (!target) throw new Error(`当前看不到玩家 ${player}，请先靠近一些。`)
    const goal = new this._GoalFollow(target, range)
    bot.pathfinder.setGoal(goal, true)
    this._currentAction = { type: 'follow', player, range, startedAt: new Date().toISOString() }
    this._record('action', `开始跟随 ${player}，保持约 ${range} 格。`)
    this._changed()
    return this.getState()
  }

  async _lookAt (rawPlayer) {
    const bot = this._requireReady()
    if (this._greenSkills?.currentAction) throw new Error('当前已有 Minecraft 任务；请先停止。')
    const player = normalizePlayerName(rawPlayer)
    const target = bot.players?.[player]?.entity
    if (!target) throw new Error(`当前看不到玩家 ${player}，请先靠近一些。`)
    const eyeHeight = Number.isFinite(target.height) ? Math.max(1, target.height * 0.85) : 1.5
    await bot.lookAt(target.position.offset(0, eyeHeight, 0), true)
    this._record('action', `看向 ${player}。`)
    return this.getState()
  }

  async _stop () {
    const bot = this._requireReady()
    await this._greenSkills?.stop('user_stop')
    bot.pathfinder?.setGoal(null)
    bot.clearControlStates?.()
    this._currentAction = null
    this._record('action', '已立即停止移动和跟随。')
    this._changed()
    return this.getState()
  }

  _stopNavigationForTask () {
    const bot = this._requireReady()
    bot.pathfinder?.setGoal(null)
    bot.clearControlStates?.()
    if (this._currentAction) this._record('action', '已结束跟随，切换到新的 Minecraft 任务。')
    this._currentAction = null
  }

  _onMicrosoftCode (data, generation) {
    if (generation !== this._generation) return
    this._authPrompt = {
      verificationUri: safeText(data?.verification_uri || data?.verificationUri || 'https://www.microsoft.com/link', 300),
      userCode: safeText(data?.user_code || data?.userCode || '', 80),
      message: safeText(data?.message || '请在浏览器中完成 Microsoft 设备登录。', 500),
      expiresInSeconds: finiteOrNull(data?.expires_in || data?.expiresIn)
    }
    this._record('auth', this._authPrompt.message)
    this._changed()
  }

  _nearbyPlayers (bot) {
    if (!bot?.players) return []
    const origin = bot.entity?.position
    return Object.values(bot.players)
      .filter(player => player?.username && player.username !== bot.username)
      .map(player => {
        const position = player.entity?.position
        return {
          username: player.username,
          visible: Boolean(position),
          distance: origin && position ? round(origin.distanceTo(position), 1) : null,
          position: vectorSnapshot(position),
          ping: finiteOrNull(player.ping)
        }
      })
      .sort((left, right) => (left.distance ?? Number.MAX_VALUE) - (right.distance ?? Number.MAX_VALUE))
      .slice(0, 20)
  }

  _inventory (bot) {
    if (!bot?.inventory?.items) return []
    return bot.inventory.items().map(item => ({
      technicalName: item.name || '',
      name: item.displayName || item.name || 'item',
      count: item.count,
      slot: item.slot
    })).slice(0, 50)
  }

  _record (type, message, data = null) {
    this._eventSequence += 1
    this._events.push({ id: this._eventSequence, at: new Date().toISOString(), type, message: safeText(message, 600), data })
    if (this._events.length > 100) this._events.splice(0, this._events.length - 100)
    this._changed()
  }

  _changed () {
    this.emit('changed')
  }

  _enqueue (work) {
    const run = this._serial.then(work, work)
    this._serial = run.catch(() => {})
    return run
  }
}

function vectorSnapshot (position) {
  if (!position) return null
  return { x: round(position.x, 2), y: round(position.y, 2), z: round(position.z, 2) }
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

function serializeReason (reason) {
  if (typeof reason === 'string') return safeText(reason, 500)
  try { return safeText(JSON.stringify(reason), 500) } catch { return 'unknown reason' }
}

module.exports = { MinecraftAgentController }
