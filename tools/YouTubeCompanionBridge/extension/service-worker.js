'use strict'

chrome.runtime.onMessage.addListener((message, sender, sendResponse) => {
  if (message?.type !== 'playback') return
  forwardPlayback(message.state).then(sendResponse).catch(error => sendResponse({ ok: false, error: error.message }))
  return true
})

async function forwardPlayback (state) {
  const settings = await chrome.storage.local.get(['baseUrl', 'token', 'enabled'])
  if (settings.enabled === false || !settings.token) return { ok: false, error: 'not_paired' }
  const baseUrl = String(settings.baseUrl || 'http://127.0.0.1:31879/').replace(/\/+$/, '')
  const response = await fetch(`${baseUrl}/api/playback`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json', 'X-YouTube-Companion-Token': settings.token },
    body: JSON.stringify(state)
  })
  if (!response.ok) throw new Error(`bridge_${response.status}`)
  return response.json()
}
