'use strict'

// Fingerprint of the bridge's JavaScript sources. The running bridge reports it on /health;
// the launcher runs this file directly to get the fingerprint of the files on disk and
// restarts a bridge that is still running older code.

const crypto = require('node:crypto')
const fs = require('node:fs')
const path = require('node:path')

function computeCodeVersion (root = __dirname) {
  const hash = crypto.createHash('sha1')
  const files = []
  const walk = directory => {
    const entries = fs.readdirSync(directory, { withFileTypes: true }).sort((a, b) => (a.name < b.name ? -1 : a.name > b.name ? 1 : 0))
    for (const entry of entries) {
      const full = path.join(directory, entry.name)
      if (entry.isDirectory()) walk(full)
      else if (entry.name.endsWith('.js')) files.push(full)
    }
  }
  walk(root)
  for (const file of files) {
    hash.update(path.relative(root, file).split(path.sep).join('/'))
    hash.update(fs.readFileSync(file, 'utf8').replace(/\r\n/g, '\n'))
  }
  return hash.digest('hex').slice(0, 16)
}

if (require.main === module) process.stdout.write(computeCodeVersion())

module.exports = { computeCodeVersion }
