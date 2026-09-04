'use strict'

function normalizePlayback (input) {
  if (!input || typeof input !== 'object') throw new Error('播放状态格式无效。')
  const videoId = cleanString(input.videoId, 32)
  if (!/^[A-Za-z0-9_-]{6,20}$/.test(videoId)) throw new Error('YouTube videoId 无效。')
  const canonicalUrl = normalizeYouTubeUrl(input.canonicalUrl, videoId)
  const duration = finiteNumber(input.duration, 0, 24 * 60 * 60)
  const currentTime = finiteNumber(input.currentTime, 0, Math.max(duration || 0, 24 * 60 * 60))
  return {
    videoId,
    canonicalUrl,
    title: cleanString(input.title, 300),
    channel: cleanString(input.channel, 160),
    currentTime,
    duration,
    paused: Boolean(input.paused),
    ended: Boolean(input.ended),
    seeking: Boolean(input.seeking),
    playbackRate: finiteNumber(input.playbackRate, 0.25, 4, 1),
    visible: input.visible !== false,
    capturedAt: new Date().toISOString()
  }
}

function normalizeYouTubeUrl (value, videoId) {
  let url
  try { url = new URL(String(value || '')) } catch { throw new Error('YouTube URL 无效。') }
  const host = url.hostname.toLowerCase().replace(/^www\./, '')
  if (!['youtube.com', 'm.youtube.com', 'youtu.be'].includes(host)) throw new Error('只接受 YouTube URL。')
  return `https://www.youtube.com/watch?v=${encodeURIComponent(videoId)}`
}

function cleanString (value, maximum) {
  return typeof value === 'string' ? value.replace(/[\u0000-\u001f]/g, ' ').trim().slice(0, maximum) : ''
}

function finiteNumber (value, minimum, maximum, fallback = 0) {
  const number = Number(value)
  return Number.isFinite(number) ? Math.min(maximum, Math.max(minimum, number)) : fallback
}

module.exports = { normalizePlayback, normalizeYouTubeUrl }
