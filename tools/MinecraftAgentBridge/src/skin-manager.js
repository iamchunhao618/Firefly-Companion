'use strict'

const fs = require('node:fs')
const path = require('node:path')
const { normalizePlayerName } = require('./validation')

const PNG_SIGNATURE = Buffer.from([137, 80, 78, 71, 13, 10, 26, 10])
const MAX_SKIN_BYTES = 128 * 1024

class LocalSkinManager {
  constructor ({ runtimeRoot, minecraftDirectory }) {
    this._runtimeRoot = runtimeRoot
    this._minecraftDirectory = minecraftDirectory || defaultMinecraftDirectory()
  }

  apply (request) {
    const username = normalizePlayerName(request?.username)
    const buffer = decodePng(request?.pngBase64)
    const dimensions = readPngDimensions(buffer)
    if (dimensions.width !== 64 || ![32, 64].includes(dimensions.height)) {
      throw new Error(`皮肤必须是 64×64 PNG（兼容旧皮肤时允许 64×32）；当前是 ${dimensions.width}×${dimensions.height}。`)
    }

    const runtimeDirectory = path.join(this._runtimeRoot, 'skins')
    const localSkinDirectory = path.join(this._minecraftDirectory, 'CustomSkinLoader', 'LocalSkin', 'skins')
    fs.mkdirSync(runtimeDirectory, { recursive: true })
    fs.mkdirSync(localSkinDirectory, { recursive: true })
    const runtimePath = path.join(runtimeDirectory, `${username}.png`)
    const installedPath = path.join(localSkinDirectory, `${username}.png`)
    fs.writeFileSync(runtimePath, buffer, { flag: 'w' })
    fs.copyFileSync(runtimePath, installedPath)
    return {
      username,
      width: dimensions.width,
      height: dimensions.height,
      installedPath,
      minecraftDirectory: this._minecraftDirectory,
      modDetected: this._detectCustomSkinLoader(),
      reloadRequired: true,
      visibility: 'client_local'
    }
  }

  status (rawUsername) {
    const username = normalizePlayerName(rawUsername || 'March7_AI')
    const installedPath = path.join(this._minecraftDirectory, 'CustomSkinLoader', 'LocalSkin', 'skins', `${username}.png`)
    return {
      username,
      minecraftDirectory: this._minecraftDirectory,
      installedPath,
      skinInstalled: fs.existsSync(installedPath),
      modDetected: this._detectCustomSkinLoader(),
      visibility: 'client_local'
    }
  }

  _detectCustomSkinLoader () {
    const modsDirectory = path.join(this._minecraftDirectory, 'mods')
    try {
      return fs.readdirSync(modsDirectory).some(name => /^customskinloader.*\.jar$/i.test(name))
    } catch {
      return false
    }
  }
}

function defaultMinecraftDirectory () {
  if (process.env.MINECRAFT_CLIENT_DIRECTORY) return path.resolve(process.env.MINECRAFT_CLIENT_DIRECTORY)
  if (!process.env.APPDATA) throw new Error('无法定位 Minecraft 目录；请设置 MINECRAFT_CLIENT_DIRECTORY。')
  return path.join(process.env.APPDATA, '.minecraft')
}

function decodePng (value) {
  if (typeof value !== 'string' || value.length === 0) throw new Error('请选择一个 Minecraft 皮肤 PNG。')
  const encoded = value.startsWith('data:image/png;base64,') ? value.slice('data:image/png;base64,'.length) : value
  if (!/^[a-zA-Z0-9+/=\r\n]+$/.test(encoded)) throw new Error('皮肤文件不是有效的 PNG base64。')
  const buffer = Buffer.from(encoded, 'base64')
  if (buffer.length === 0 || buffer.length > MAX_SKIN_BYTES) throw new Error('皮肤 PNG 必须小于 128 KB。')
  if (!buffer.subarray(0, PNG_SIGNATURE.length).equals(PNG_SIGNATURE)) throw new Error('所选文件不是 PNG。')
  return buffer
}

function readPngDimensions (buffer) {
  if (buffer.length < 45 || !buffer.subarray(0, PNG_SIGNATURE.length).equals(PNG_SIGNATURE)) throw new Error('PNG 文件结构不完整。')
  let offset = 8
  let dimensions = null
  let sawEnd = false
  while (offset + 12 <= buffer.length) {
    const length = buffer.readUInt32BE(offset)
    const typeStart = offset + 4
    const dataStart = offset + 8
    const crcOffset = dataStart + length
    const nextOffset = crcOffset + 4
    if (length > MAX_SKIN_BYTES || nextOffset > buffer.length) throw new Error('PNG chunk 长度无效。')
    const type = buffer.toString('ascii', typeStart, dataStart)
    const expectedCrc = buffer.readUInt32BE(crcOffset)
    const actualCrc = crc32(buffer.subarray(typeStart, crcOffset))
    if (actualCrc !== expectedCrc) throw new Error(`PNG ${type} chunk 校验失败。`)
    if (offset === 8 && (type !== 'IHDR' || length !== 13)) throw new Error('PNG 缺少有效 IHDR。')
    if (type === 'IHDR') dimensions = { width: buffer.readUInt32BE(dataStart), height: buffer.readUInt32BE(dataStart + 4) }
    if (type === 'IEND') {
      if (length !== 0 || nextOffset !== buffer.length) throw new Error('PNG IEND 结构无效。')
      sawEnd = true
      break
    }
    offset = nextOffset
  }
  if (!dimensions || !sawEnd) throw new Error('PNG 文件没有完整结束。')
  return dimensions
}

const CRC_TABLE = Array.from({ length: 256 }, (_, index) => {
  let value = index
  for (let bit = 0; bit < 8; bit++) value = (value & 1) ? (0xedb88320 ^ (value >>> 1)) : (value >>> 1)
  return value >>> 0
})

function crc32 (buffer) {
  let crc = 0xffffffff
  for (const byte of buffer) crc = CRC_TABLE[(crc ^ byte) & 0xff] ^ (crc >>> 8)
  return (crc ^ 0xffffffff) >>> 0
}

module.exports = { LocalSkinManager, readPngDimensions }
