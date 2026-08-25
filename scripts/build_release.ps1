param(
    [string]$Version = "0.9.0-preview.1",
    [string]$Runtime = "win-x64"
)

$ErrorActionPreference = "Stop"

if ($Version -notmatch '^[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z.-]+)?$') {
    throw "Invalid release version: $Version"
}

$projectRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot ".."))
$releaseRoot = [IO.Path]::GetFullPath((Join-Path $projectRoot "artifacts/release"))
$packageName = "FireflyCompanion-v$Version-$Runtime"
$stagePath = [IO.Path]::GetFullPath((Join-Path $releaseRoot $packageName))
$archivePath = [IO.Path]::GetFullPath((Join-Path $releaseRoot "$packageName.zip"))
$checksumPath = "$archivePath.sha256"

$releaseBoundary = $releaseRoot.TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
if (-not $stagePath.StartsWith($releaseBoundary, [StringComparison]::OrdinalIgnoreCase)) {
    throw "Unsafe staging path: $stagePath"
}

New-Item -ItemType Directory -Path $releaseRoot -Force | Out-Null
if (Test-Path -LiteralPath $stagePath) {
    Remove-Item -LiteralPath $stagePath -Recurse -Force
}
if (Test-Path -LiteralPath $archivePath) {
    Remove-Item -LiteralPath $archivePath -Force
}
if (Test-Path -LiteralPath $checksumPath) {
    Remove-Item -LiteralPath $checksumPath -Force
}

Push-Location $projectRoot
try {
    & dotnet publish "Firefly/Firefly.csproj" `
        -c Release `
        -p:Platform=x64 `
        -r $Runtime `
        --self-contained false `
        "-p:PublishProfile=" `
        -p:IncludeLocalModelAssets=false `
        -p:IncludeCubismCore=false `
        -p:DebugType=None `
        -p:DebugSymbols=false `
        "-p:Version=$Version" `
        -o $stagePath `
        --nologo
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish failed with exit code $LASTEXITCODE"
    }

    Copy-Item -LiteralPath ".env.example" -Destination (Join-Path $stagePath ".env.example")
    Copy-Item -LiteralPath "LICENSE" -Destination (Join-Path $stagePath "LICENSE")
    Copy-Item -LiteralPath "NOTICE.md" -Destination (Join-Path $stagePath "NOTICE.md")
    Copy-Item -LiteralPath "MODEL_ASSETS.md" -Destination (Join-Path $stagePath "MODEL_ASSETS.md")
    Copy-Item -LiteralPath "guidance_manuel.md" -Destination (Join-Path $stagePath "USER-GUIDE.md")
    Copy-Item -LiteralPath "release/README-FIRST.md" -Destination (Join-Path $stagePath "README-FIRST.md")
    Copy-Item -LiteralPath "Start Firefly Companion.bat" -Destination (Join-Path $stagePath "Start Firefly Companion.bat")

    $stageScripts = Join-Path $stagePath "scripts"
    New-Item -ItemType Directory -Path $stageScripts -Force | Out-Null
    foreach ($script in @(
        "start_companion.ps1",
        "start_gpt_sovits.ps1",
        "start_whisper.ps1",
        "whisper_server.py")) {
        Copy-Item -LiteralPath (Join-Path "scripts" $script) -Destination (Join-Path $stageScripts $script)
    }

    $stageConfig = Join-Path $stagePath "config"
    New-Item -ItemType Directory -Path $stageConfig -Force | Out-Null
    Copy-Item -LiteralPath "config/gpt_sovits_v2proplus.yaml" -Destination (Join-Path $stageConfig "gpt_sovits_v2proplus.yaml")

    $stageModel = Join-Path $stagePath "model"
    New-Item -ItemType Directory -Path $stageModel -Force | Out-Null
    Copy-Item -LiteralPath "model/README.md" -Destination (Join-Path $stageModel "README.md") -Force

    Get-ChildItem -LiteralPath $stagePath -Filter "*.pdb" -Recurse -File |
        Remove-Item -Force

    $blocked = Get-ChildItem -LiteralPath $stagePath -Recurse -File | Where-Object {
        $relative = $_.FullName.Substring($stagePath.Length).TrimStart([char[]]@('\', '/')).Replace('\', '/')
        $_.Name -ieq "Live2DCubismCore.dll" -or
        $_.Name -ieq ".env" -or
        $_.Extension -in @(".moc3", ".ckpt", ".pth", ".safetensors", ".sqlite", ".db", ".ics") -or
        ($relative.StartsWith("model/", [StringComparison]::OrdinalIgnoreCase) -and $_.Name -ne "README.md")
    }
    if ($blocked) {
        $paths = $blocked.FullName -join [Environment]::NewLine
        throw "Release contains blocked files:`n$paths"
    }

    $textFiles = Get-ChildItem -LiteralPath $stagePath -Recurse -File | Where-Object {
        $_.Extension -in @(".md", ".json", ".yaml", ".yml", ".ps1", ".py", ".bat", ".example", ".txt")
    }
    $privatePathMatches = $textFiles | Select-String -Pattern '[A-Za-z]:\\Users\\|/Users/[A-Za-z0-9_.-]+' -List
    if ($privatePathMatches) {
        throw "Release contains a user-home path: $($privatePathMatches.Path -join ', ')"
    }

    Compress-Archive -Path (Join-Path $stagePath "*") -DestinationPath $archivePath -CompressionLevel Optimal
    $hash = (Get-FileHash -LiteralPath $archivePath -Algorithm SHA256).Hash.ToLowerInvariant()
    "$hash  $([IO.Path]::GetFileName($archivePath))" | Set-Content -LiteralPath $checksumPath -Encoding ascii

    Write-Output "Release archive: $archivePath"
    Write-Output "SHA-256: $checksumPath"
    Write-Output "Files: $((Get-ChildItem -LiteralPath $stagePath -Recurse -File).Count)"
}
finally {
    Pop-Location
}
