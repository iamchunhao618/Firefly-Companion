param(
    [string]$CharacterId,
    [switch]$ShowPet
)

$ErrorActionPreference = "Stop"
$companionScript = Join-Path $PSScriptRoot "start_companion.ps1"
$bridgeScript = Join-Path $PSScriptRoot "start_minecraft_agent_bridge.ps1"

if (-not [string]::IsNullOrWhiteSpace($CharacterId)) {
    if ($ShowPet) {
        & $companionScript -RestartExisting -CharacterId $CharacterId.Trim()
    } else {
        & $companionScript -RestartExisting -StartHidden -CharacterId $CharacterId.Trim()
    }
} else {
    if ($ShowPet) {
        & $companionScript -RestartExisting
    } else {
        & $companionScript -RestartExisting -StartHidden
    }
}
& $bridgeScript

if ($ShowPet) {
    Write-Host "Minecraft mode is ready. The companion and control page are visible."
} else {
    Write-Host "Minecraft mode is ready. Live2D is hidden; use the tray icon to show it again."
}
