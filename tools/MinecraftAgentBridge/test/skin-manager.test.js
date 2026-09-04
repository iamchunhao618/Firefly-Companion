'use strict'

const assert = require('node:assert/strict')
const fs = require('node:fs')
const os = require('node:os')
const path = require('node:path')
const test = require('node:test')
const zlib = require('node:zlib')
const { LocalSkinManager } = require('../src/skin-manager')

test('local skin manager validates and installs a 64x64 PNG for CustomSkinLoader', () => {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'firefly-minecraft-skin-'))
  try {
    const minecraftDirectory = path.join(root, '.minecraft')
    const modsDirectory = path.join(minecraftDirectory, 'mods')
    fs.mkdirSync(modsDirectory, { recursive: true })
    fs.writeFileSync(path.join(modsDirectory, 'CustomSkinLoader_Universal-14.28.jar'), '')
    const manager = new LocalSkinManager({ runtimeRoot: path.join(root, 'runtime'), minecraftDirectory })
    const png = createTransparentPng(64, 64)
    const result = manager.apply({ username: 'March7_AI', pngBase64: png.toString('base64') })
    assert.equal(result.modDetected, true)
    assert.equal(result.width, 64)
    assert.equal(result.height, 64)
    assert.deepEqual(fs.readFileSync(result.installedPath), png)
    assert.equal(manager.status('March7_AI').skinInstalled, true)

    const corrupted = Buffer.from(png)
    corrupted[corrupted.length - 1] ^= 0xff
    assert.throws(() => manager.apply({ username: 'March7_AI', pngBase64: corrupted.toString('base64') }), /校验失败/)
  } finally {
    fs.rmSync(root, { recursive: true, force: true })
  }
})

function createTransparentPng (width, height) {
  const signature = Buffer.from([137, 80, 78, 71, 13, 10, 26, 10])
  const ihdr = Buffer.alloc(13)
  ihdr.writeUInt32BE(width, 0)
  ihdr.writeUInt32BE(height, 4)
  ihdr[8] = 8
  ihdr[9] = 6
  const scanlines = Buffer.alloc((width * 4 + 1) * height)
  return Buffer.concat([signature, chunk('IHDR', ihdr), chunk('IDAT', zlib.deflateSync(scanlines)), chunk('IEND', Buffer.alloc(0))])
}

function chunk (type, data) {
  const typeBuffer = Buffer.from(type, 'ascii')
  const output = Buffer.alloc(data.length + 12)
  output.writeUInt32BE(data.length, 0)
  typeBuffer.copy(output, 4)
  data.copy(output, 8)
  output.writeUInt32BE(crc32(Buffer.concat([typeBuffer, data])), data.length + 8)
  return output
}

function crc32 (buffer) {
  let crc = 0xffffffff
  for (const byte of buffer) {
    crc ^= byte
    for (let bit = 0; bit < 8; bit++) crc = (crc & 1) ? (0xedb88320 ^ (crc >>> 1)) : (crc >>> 1)
  }
  return (crc ^ 0xffffffff) >>> 0
}
