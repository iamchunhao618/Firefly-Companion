'use strict'

let lastSignature = ''
let lastPublishedAt = 0

function readVideoId () {
  const url = new URL(location.href)
  if (url.pathname === '/watch') return url.searchParams.get('v') || ''
  const shorts = url.pathname.match(/^\/shorts\/([A-Za-z0-9_-]+)/)
  return shorts?.[1] || ''
}

function collectPlayback () {
  const video = document.querySelector('video')
  const videoId = readVideoId()
  if (!video || !videoId || !Number.isFinite(video.currentTime)) return null
  const title = document.querySelector('h1 yt-formatted-string')?.textContent?.trim() || document.title.replace(/\s*-\s*YouTube\s*$/, '')
  const channel = document.querySelector('ytd-watch-metadata ytd-channel-name a, #owner-name a')?.textContent?.trim() || ''
  return {
    videoId,
    canonicalUrl: `https://www.youtube.com/watch?v=${videoId}`,
    title,
    channel,
    currentTime: video.currentTime,
    duration: Number.isFinite(video.duration) ? video.duration : 0,
    paused: video.paused,
    ended: video.ended,
    seeking: video.seeking,
    playbackRate: video.playbackRate,
    visible: document.visibilityState === 'visible'
  }
}

function publish () {
  const state = collectPlayback()
  if (!state) return
  const signature = `${state.videoId}:${Math.floor(state.currentTime)}:${state.paused}:${state.seeking}:${state.visible}`
  const now = Date.now()
  // Keep the bridge alive while a video is paused. Without this heartbeat the
  // desktop side would incorrectly report that the browser disconnected.
  if (signature === lastSignature && now - lastPublishedAt < 3000) return
  lastSignature = signature
  lastPublishedAt = now
  chrome.runtime.sendMessage({ type: 'playback', state }).catch(() => {})
}

setInterval(publish, 1000)
document.addEventListener('yt-navigate-finish', () => { lastSignature = ''; lastPublishedAt = 0; setTimeout(publish, 300) })
document.addEventListener('visibilitychange', publish)
publish()
