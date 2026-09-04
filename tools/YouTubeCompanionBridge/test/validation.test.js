'use strict'
const test = require('node:test')
const assert = require('node:assert/strict')
const { normalizePlayback } = require('../src/validation')

test('accepts only bounded YouTube playback state', () => {
  const state = normalizePlayback({
    videoId: 'dQw4w9WgXcQ', canonicalUrl: 'https://www.youtube.com/watch?v=dQw4w9WgXcQ&list=abc',
    title: 'Video', currentTime: 12.5, duration: 213, paused: false, playbackRate: 1
  })
  assert.equal(state.canonicalUrl, 'https://www.youtube.com/watch?v=dQw4w9WgXcQ')
  assert.equal(state.currentTime, 12.5)
  assert.throws(() => normalizePlayback({ videoId: 'bad', canonicalUrl: 'https://example.com/' }))
  assert.throws(() => normalizePlayback({ videoId: 'dQw4w9WgXcQ', canonicalUrl: 'https://evil.example/' }))
})
