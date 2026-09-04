'use strict'
const $ = id => document.getElementById(id)

async function load () {
  const value = await chrome.storage.local.get(['baseUrl', 'token', 'enabled'])
  $('baseUrl').value = value.baseUrl || 'http://127.0.0.1:31879/'
  $('enabled').checked = value.enabled !== false
  $('status').textContent = value.token ? '已配对；打开 YouTube 即可同步。' : '尚未配对'
}

$('pair').onclick = async () => {
  try {
    const baseUrl = $('baseUrl').value.trim().replace(/\/+$/, '') + '/'
    const response = await fetch(`${baseUrl}api/pair`, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ code: $('code').value.trim() }) })
    const result = await response.json()
    if (!response.ok || !result.ok) throw new Error(result.error || `HTTP ${response.status}`)
    await chrome.storage.local.set({ baseUrl: result.baseUrl, token: result.token, enabled: true })
    $('status').textContent = '配对成功；打开 YouTube 即可同步。'
  } catch (error) { $('status').textContent = `配对失败：${error.message}` }
}
$('enabled').onchange = () => chrome.storage.local.set({ enabled: $('enabled').checked })
load()
