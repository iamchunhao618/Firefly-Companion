'use strict'

class SkillRegistry {
  constructor () {
    this._skills = new Map()
  }

  register (descriptor) {
    if (!descriptor || typeof descriptor !== 'object') throw new TypeError('Skill descriptor is required.')
    const id = String(descriptor.id || '').trim()
    if (!/^[a-z][a-z0-9_]{1,63}$/.test(id)) throw new TypeError(`Invalid skill id: ${id}`)
    if (this._skills.has(id)) throw new Error(`Skill ${id} is already registered.`)
    if (typeof descriptor.normalize !== 'function' || typeof descriptor.execute !== 'function') {
      throw new TypeError(`Skill ${id} must provide normalize and execute functions.`)
    }
    this._skills.set(id, Object.freeze({
      id,
      description: String(descriptor.description || id),
      risk: descriptor.risk || 'green',
      timeoutMs: Number.isFinite(descriptor.timeoutMs) ? Math.max(0, descriptor.timeoutMs) : 60000,
      maxRetries: Number.isInteger(descriptor.maxRetries) ? Math.max(0, Math.min(2, descriptor.maxRetries)) : 0,
      terminal: descriptor.terminal !== false,
      normalize: descriptor.normalize,
      execute: descriptor.execute
    }))
    return this
  }

  prepare (id, input) {
    const descriptor = this._skills.get(String(id || ''))
    if (!descriptor) throw new Error('这个技能不在 Minecraft 安全白名单中。')
    return { descriptor, args: descriptor.normalize(input) }
  }

  list () {
    return [...this._skills.values()].map(skill => ({
      id: skill.id,
      description: skill.description,
      risk: skill.risk,
      timeoutMs: skill.timeoutMs,
      maxRetries: skill.maxRetries,
      terminal: skill.terminal
    }))
  }
}

module.exports = { SkillRegistry }
