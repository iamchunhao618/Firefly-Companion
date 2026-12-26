'use strict'

const ALLOWED_AUTH = new Set(['offline', 'microsoft'])
const HOST_PATTERN = /^[a-zA-Z0-9._:[\]-]+$/
const OFFLINE_USERNAME_PATTERN = /^[A-Za-z0-9_]{3,16}$/
const VERSION_PATTERN = /^(?:\d{1,2}\.){1,3}\d{1,3}(?:[-_a-zA-Z0-9.]*)?$/
const RESOURCE_PATTERN = /^[a-z0-9_]{1,64}$/
const COLLECTABLE_BLOCKS = new Set([
  'oak_log', 'spruce_log', 'birch_log', 'jungle_log', 'acacia_log', 'dark_oak_log',
  'mangrove_log', 'cherry_log', 'pale_oak_log', 'stone', 'cobblestone', 'dirt',
  'sand', 'gravel', 'clay', 'coal_ore', 'deepslate_coal_ore', 'iron_ore',
  'deepslate_iron_ore', 'copper_ore', 'deepslate_copper_ore', 'gold_ore',
  'deepslate_gold_ore', 'redstone_ore', 'deepslate_redstone_ore', 'lapis_ore',
  'deepslate_lapis_ore', 'diamond_ore', 'deepslate_diamond_ore', 'emerald_ore',
  'deepslate_emerald_ore', 'nether_quartz_ore', 'nether_gold_ore', 'ancient_debris',
  'netherrack'
])
const COLLECTABLE_GROUPS = new Map([
  ['any_log', ['oak_log', 'spruce_log', 'birch_log', 'jungle_log', 'acacia_log', 'dark_oak_log', 'mangrove_log', 'cherry_log', 'pale_oak_log']],
  ['any_coal_ore', ['coal_ore', 'deepslate_coal_ore']],
  ['any_iron_ore', ['iron_ore', 'deepslate_iron_ore']],
  ['any_copper_ore', ['copper_ore', 'deepslate_copper_ore']],
  ['any_gold_ore', ['gold_ore', 'deepslate_gold_ore', 'nether_gold_ore']],
  ['any_redstone_ore', ['redstone_ore', 'deepslate_redstone_ore']],
  ['any_lapis_ore', ['lapis_ore', 'deepslate_lapis_ore']],
  ['any_diamond_ore', ['diamond_ore', 'deepslate_diamond_ore']],
  ['any_emerald_ore', ['emerald_ore', 'deepslate_emerald_ore']]
])
const COLLECTABLE_TARGETS = new Set([...COLLECTABLE_BLOCKS, ...COLLECTABLE_GROUPS.keys()])
const CRAFTABLE_ITEMS = new Set([
  'oak_planks', 'spruce_planks', 'birch_planks', 'jungle_planks', 'acacia_planks',
  'dark_oak_planks', 'mangrove_planks', 'cherry_planks', 'pale_oak_planks',
  'stick', 'crafting_table', 'torch', 'chest', 'furnace',
  'wooden_pickaxe', 'stone_pickaxe', 'iron_pickaxe',
  'wooden_axe', 'stone_axe', 'iron_axe',
  'wooden_sword', 'stone_sword', 'iron_sword', 'shield',
  'iron_helmet', 'iron_chestplate', 'iron_leggings', 'iron_boots', 'bucket',
  'wooden_shovel', 'stone_shovel', 'iron_shovel'
])
const HOSTILE_MOBS = new Set([
  'zombie', 'husk', 'drowned', 'skeleton', 'stray', 'bogged', 'spider',
  'cave_spider', 'creeper', 'witch', 'slime', 'magma_cube', 'silverfish',
  'endermite', 'phantom', 'pillager', 'vindicator', 'evoker', 'vex',
  'ravager', 'guardian', 'elder_guardian', 'blaze', 'ghast', 'hoglin',
  'zoglin', 'piglin_brute', 'wither_skeleton', 'shulker'
])
const PLANNABLE_SKILLS = new Set([
  'collect', 'craft', 'smelt', 'place_workstation', 'equip_best',
  'attack_hostile', 'guard', 'set_auto_eat', 'set_self_defense', 'give_item'
])

function normalizeConnectionOptions (input, profilesFolder) {
  const source = input && typeof input === 'object' ? input : {}
  const host = stringValue(source.host, '127.0.0.1', 255)
  if (!HOST_PATTERN.test(host) || host.includes('://')) {
    throw new Error('服务器地址只能填写主机名或 IP，不能包含 URL、路径或空格。')
  }

  const port = integerValue(source.port, 25565)
  if (port < 1 || port > 65535) throw new Error('端口必须在 1–65535 之间。')

  const auth = stringValue(source.auth, 'offline', 20).toLowerCase()
  if (!ALLOWED_AUTH.has(auth)) throw new Error('登录方式只允许 offline 或 microsoft。')

  const username = stringValue(source.username, 'March7_AI', 128)
  if (auth === 'offline' && !OFFLINE_USERNAME_PATTERN.test(username)) {
    throw new Error('本地模式角色名必须是 3–16 位英文字母、数字或下划线。')
  }
  if (auth === 'microsoft' && /[\r\n\0]/.test(username)) {
    throw new Error('Microsoft 登录标识无效。')
  }

  const versionText = stringValue(source.version, '', 32)
  if (versionText && !VERSION_PATTERN.test(versionText)) {
    throw new Error('版本号格式无效；可以留空让 Mineflayer 自动识别。')
  }

  const result = { host, port, username, auth }
  if (versionText) result.version = versionText
  if (auth === 'microsoft' && profilesFolder) result.profilesFolder = profilesFolder
  return result
}

function normalizeChatMessage (value) {
  if (typeof value !== 'string') throw new Error('消息不能为空。')
  const message = value.trim()
  if (!message) throw new Error('消息不能为空。')
  if (message.length > 200) throw new Error('消息不能超过 200 个字符。')
  if (message.startsWith('/')) throw new Error('实验版禁止发送服务器命令。')
  return message
}

function normalizePlayerName (value) {
  if (typeof value !== 'string') throw new Error('请选择一个可见玩家。')
  const name = value.trim()
  if (!OFFLINE_USERNAME_PATTERN.test(name)) throw new Error('玩家名格式无效。')
  return name
}

function normalizeFollowRange (value) {
  const range = integerValue(value, 3)
  if (range < 2 || range > 8) throw new Error('跟随距离必须在 2–8 格之间。')
  return range
}

function normalizeCollectRequest (input, developerMode = false) {
  const source = input && typeof input === 'object' ? input : {}
  const block = developerMode ? developerResourceName(source.block) : normalizeResourceName(source.block, COLLECTABLE_TARGETS, '这个方块不在安全采集白名单中。')
  const count = boundedInteger(source.count, 1, 1, developerMode ? 128 : 32, `采集数量必须在 1–${developerMode ? 128 : 32} 之间。`)
  const maxDistance = boundedInteger(source.maxDistance, developerMode ? 64 : 32, 4, developerMode ? 128 : 64, `采集距离必须在 4–${developerMode ? 128 : 64} 格之间。`)
  return { block, count, maxDistance }
}

function normalizeCraftRequest (input, developerMode = false) {
  const source = input && typeof input === 'object' ? input : {}
  const item = developerMode ? developerResourceName(source.item) : normalizeResourceName(source.item, CRAFTABLE_ITEMS, '这个物品不在安全合成白名单中。')
  const count = boundedInteger(source.count, 1, 1, developerMode ? 64 : 16, `合成数量必须在 1–${developerMode ? 64 : 16} 之间。`)
  return { item, count, autoAcquire: normalizeBoolean(source.autoAcquire, false) }
}

function normalizeHostileRequest (input, developerMode = false) {
  const source = input && typeof input === 'object' ? input : {}
  const mobText = source.mob === undefined || source.mob === null ? '' : String(source.mob).trim().toLowerCase()
  if (mobText && (!RESOURCE_PATTERN.test(mobText) || (!developerMode && !HOSTILE_MOBS.has(mobText)))) {
    throw new Error('攻击目标必须是安全白名单中的敌对生物。')
  }
  return {
    mob: mobText,
    radius: boundedInteger(source.radius, developerMode ? 24 : 12, 4, developerMode ? 32 : 16, `战斗搜索半径必须在 4–${developerMode ? 32 : 16} 格之间。`)
  }
}

function normalizeGuardRequest (input, developerMode = false) {
  const source = input && typeof input === 'object' ? input : {}
  return {
    player: normalizePlayerName(source.player),
    radius: boundedInteger(source.radius, developerMode ? 24 : 12, 6, developerMode ? 32 : 16, `护卫半径必须在 6–${developerMode ? 32 : 16} 格之间。`)
  }
}

function normalizeBoolean (value, fallback = true) {
  if (value === undefined || value === null || value === '') return fallback
  if (value === true || value === false) return value
  if (String(value).toLowerCase() === 'true') return true
  if (String(value).toLowerCase() === 'false') return false
  throw new Error('开关值必须是 true 或 false。')
}

function normalizeTaskPlan (input) {
  const source = input && typeof input === 'object' ? input : {}
  const rawGoal = source.goal && typeof source.goal === 'object' ? source.goal : {}
  if (!Array.isArray(source.steps) || source.steps.length === 0 || source.steps.length > 12) {
    throw new Error('任务计划必须包含 1–12 个白名单步骤。')
  }
  const goal = {
    goalId: safeIdentifier(rawGoal.goalId, '', 80),
    intent: safeIdentifier(rawGoal.intent, 'execute_plan', 80),
    summary: safePlanText(rawGoal.summary, 'Minecraft 任务', 160),
    requestedBy: safeIdentifier(rawGoal.requestedBy, '', 32)
  }
  const steps = source.steps.map((rawStep, index) => {
    const step = rawStep && typeof rawStep === 'object' ? rawStep : {}
    const skill = safeIdentifier(step.skill, '', 64)
    if (!PLANNABLE_SKILLS.has(skill)) throw new Error(`计划步骤 ${index + 1} 不在安全技能白名单中。`)
    if (skill === 'guard' && index !== source.steps.length - 1) throw new Error('持续护卫只能是计划的最后一步。')
    const args = step.args && typeof step.args === 'object' && !Array.isArray(step.args) ? step.args : {}
    return {
      stepId: safeIdentifier(step.stepId, `step-${index + 1}`, 40),
      skill,
      args
    }
  })
  return { goal, steps }
}

function normalizeResourceName (value, allowlist, errorMessage) {
  if (typeof value !== 'string') throw new Error(errorMessage)
  const name = value.trim().toLowerCase()
  if (!RESOURCE_PATTERN.test(name) || !allowlist.has(name)) throw new Error(errorMessage)
  return name
}

function developerResourceName (value) {
  const name = String(value || '').trim().toLowerCase()
  if (!RESOURCE_PATTERN.test(name)) throw new Error('技术名称无效。')
  return name
}

function boundedInteger (value, fallback, minimum, maximum, message) {
  const result = integerValue(value, fallback)
  if (result < minimum || result > maximum) throw new Error(message)
  return result
}

function stringValue (value, fallback, maximumLength) {
  if (value === undefined || value === null) return fallback
  const result = String(value).trim()
  if (!result) return fallback
  if (result.length > maximumLength) throw new Error('输入内容过长。')
  return result
}

function integerValue (value, fallback) {
  if (value === undefined || value === null || value === '') return fallback
  const result = Number(value)
  if (!Number.isInteger(result)) throw new Error('需要填写整数。')
  return result
}

function safeIdentifier (value, fallback, maximumLength) {
  if (value === undefined || value === null || value === '') return fallback
  const result = String(value).trim()
  if (!/^[A-Za-z0-9_-]+$/.test(result) || result.length > maximumLength) return fallback
  return result
}

function safePlanText (value, fallback, maximumLength) {
  if (value === undefined || value === null || value === '') return fallback
  const result = String(value).replace(/[\0\r\n]+/g, ' ').trim()
  return result ? result.slice(0, maximumLength) : fallback
}

module.exports = {
  COLLECTABLE_BLOCKS,
  COLLECTABLE_GROUPS,
  CRAFTABLE_ITEMS,
  HOSTILE_MOBS,
  PLANNABLE_SKILLS,
  normalizeConnectionOptions,
  normalizeChatMessage,
  normalizePlayerName,
  normalizeFollowRange,
  normalizeCollectRequest,
  normalizeCraftRequest,
  normalizeHostileRequest,
  normalizeGuardRequest,
  normalizeBoolean,
  normalizeTaskPlan
}
