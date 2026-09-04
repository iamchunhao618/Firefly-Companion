param([string]$CharacterId)

$ErrorActionPreference = "Stop"
$companionScript = Join-Path $PSScriptRoot "start_companion.ps1"
$bridgeScript = Join-Path $PSScriptRoot "start_youtube_companion_bridge.ps1"
if ([string]::IsNullOrWhiteSpace($CharacterId)) {
    & $companionScript -RestartExisting
} else {
    & $companionScript -RestartExisting -CharacterId $CharacterId.Trim()
}
& $bridgeScript
Write-Host "YouTube Companion is ready. Pair the browser extension, then start watch mode from the pet menu."
