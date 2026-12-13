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
    Invoke-DotnetStep @("build", "tools\RelationshipLab\RelationshipLab.csproj", "-c", "Debug")
    Invoke-DotnetStep @("run", "--project", "tools\RelationshipLabSmoke\RelationshipLabSmoke.csproj")
    Invoke-DotnetStep @("run", "--project", "tools\AvatarPhase3Smoke\AvatarPhase3Smoke.csproj", "--", "config\emotion_map.yaml")
    Invoke-DotnetStep @("run", "--project", "tools\AvatarPhase45Smoke\AvatarPhase45Smoke.csproj", "--", "config\emotion_map.yaml")
    Invoke-DotnetStep @("run", "--project", "tools\MemoryV4Smoke\MemoryV4Smoke.csproj")
    Invoke-DotnetStep @("run", "--project", "tools\PersonaSmoke\PersonaSmoke.csproj")
    Invoke-DotnetStep @("run", "--project", "tools\VisionPhase6Smoke\VisionPhase6Smoke.csproj")
    Invoke-DotnetStep @("run", "--project", "tools\RelationshipPhase7Smoke\RelationshipPhase7Smoke.csproj")
    Invoke-DotnetStep @("run", "--project", "tools\ProactiveSmoke\ProactiveSmoke.csproj")
    Invoke-DotnetStep @("run", "--project", "tools\ToolsPhase9Smoke\ToolsPhase9Smoke.csproj")

    if (-not [string]::IsNullOrWhiteSpace($VoiceFixture)) {
        $resolvedFixture = (Resolve-Path -LiteralPath $VoiceFixture).Path
        Invoke-DotnetStep @("run", "--project", "tools\VoicePhase4Smoke\VoicePhase4Smoke.csproj", "--", $resolvedFixture)
    }

    Write-Output "Firefly Phase 1-9 combined regression passed."
}
finally {
    Pop-Location
}
