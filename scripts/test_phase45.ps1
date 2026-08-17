param(
    [string]$VoiceFixture = ""
)

$ErrorActionPreference = "Stop"
$workspaceRoot = Split-Path -Parent $PSScriptRoot

function Invoke-DotnetStep {
    param([string[]]$Arguments)
    & dotnet @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet step failed with exit code ${LASTEXITCODE}: $($Arguments -join ' ')"
    }
}

Push-Location $workspaceRoot
try {
    Invoke-DotnetStep @("build", "Firefly.slnx", "-c", "Debug", "-p:Platform=x64")
    Invoke-DotnetStep @("run", "--project", "tools\AvatarPhase3Smoke\AvatarPhase3Smoke.csproj", "--", "config\emotion_map.yaml")
    Invoke-DotnetStep @("run", "--project", "tools\AvatarPhase45Smoke\AvatarPhase45Smoke.csproj", "--", "config\emotion_map.yaml")
    Invoke-DotnetStep @("run", "--project", "tools\MemoryPhase45Smoke\MemoryPhase45Smoke.csproj")

    $restartDatabase = Join-Path $env:TEMP ("firefly-phase45-restart-" + [guid]::NewGuid().ToString("N") + ".sqlite3")
    Invoke-DotnetStep @("run", "--project", "tools\MemoryPhase2Smoke\MemoryPhase2Smoke.csproj", "--", "write", $restartDatabase)
    Invoke-DotnetStep @("run", "--project", "tools\MemoryPhase2Smoke\MemoryPhase2Smoke.csproj", "--", "read", $restartDatabase)

    if (-not [string]::IsNullOrWhiteSpace($VoiceFixture)) {
        $resolvedFixture = (Resolve-Path -LiteralPath $VoiceFixture).Path
        Invoke-DotnetStep @("run", "--project", "tools\VoicePhase4Smoke\VoicePhase4Smoke.csproj", "--", $resolvedFixture)
    }

    Write-Output "Phase 4.5 combined regression passed."
}
finally {
    Pop-Location
}
