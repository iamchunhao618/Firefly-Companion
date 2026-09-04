param(
    [string]$CharacterId
)

$ErrorActionPreference = "Stop"
$companionScript = Join-Path $PSScriptRoot "start_companion.ps1"
$bridgeScript = Join-Path $PSScriptRoot "start_minecraft_agent_bridge.ps1"

if (-not [string]::IsNullOrWhiteSpace($CharacterId)) {
    & $companionScript -RestartExisting -StartHidden -CharacterId $CharacterId.Trim()
} else {
    & $companionScript -RestartExisting -StartHidden
}
& $bridgeScript

Write-Host "Minecraft mode is ready. Live2D is hidden; use the tray icon to show it again."
