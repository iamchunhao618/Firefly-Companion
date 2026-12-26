param(
    [int]$Port = 31877
)

$ErrorActionPreference = "Stop"
$projectRoot = Split-Path -Parent $PSScriptRoot
$bridgeRoot = Join-Path $projectRoot "tools\MinecraftAgentBridge"
$runtimeRoot = Join-Path $projectRoot ".runtime\minecraft-agent-bridge"
$logsRoot = Join-Path $projectRoot "logs"
$healthUrl = "http://127.0.0.1:$Port/health"
$controlUrl = "http://127.0.0.1:$Port/"

function Test-BridgeReady {
    try {
        $result = Invoke-RestMethod -Uri $healthUrl -TimeoutSec 1
        return $result.ok -eq $true -and $result.service -eq "firefly-minecraft-agent-bridge"
    } catch {
        return $false
    }
}

$nodeCommand = Get-Command node -ErrorAction SilentlyContinue
$npmCommand = Get-Command npm.cmd -ErrorAction SilentlyContinue
if ($null -eq $nodeCommand -or $null -eq $npmCommand) {
    throw "Node.js 22 or newer is required, but node/npm was not found."
}
$nodeVersionText = (& node --version).Trim().TrimStart('v')
$nodeMajor = [int]($nodeVersionText.Split('.')[0])
if ($nodeMajor -lt 22) {
    throw "This Mineflayer version requires Node.js 22 or newer; detected v$nodeVersionText."
}
if ($Port -lt 1024 -or $Port -gt 65535) {
    throw "The control-page port must be between 1024 and 65535."
}

if (Test-BridgeReady) {
    # A bridge started before the last code update keeps running the old code; restart it.
    $currentVersion = (& node (Join-Path $bridgeRoot "src\code-version.js")).Trim()
    $runningVersion = ""
    try { $runningVersion = [string](Invoke-RestMethod -Uri $healthUrl -TimeoutSec 2).codeVersion } catch {}
    if ($runningVersion -eq $currentVersion) {
        Start-Process $controlUrl
        Write-Host "Minecraft AI teammate bridge is already running. The control page is open."
        exit 0
    }
    Write-Host "Running bridge is outdated (running '$runningVersion', on disk '$currentVersion'); restarting it."
    $controlFile = Join-Path $runtimeRoot "control.json"
    try {
        $control = Get-Content -LiteralPath $controlFile -Raw | ConvertFrom-Json
        Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:$Port/api/shutdown" -Headers @{ "x-bridge-token" = $control.token } -TimeoutSec 5 | Out-Null
    } catch {
        if ($control -and $control.processId) { Stop-Process -Id $control.processId -Force -ErrorAction SilentlyContinue }
    }
    for ($i = 0; $i -lt 20 -and (Test-BridgeReady); $i++) { Start-Sleep -Milliseconds 250 }
    if ((Test-BridgeReady) -and $control -and $control.processId) { Stop-Process -Id $control.processId -Force -ErrorAction SilentlyContinue }
}

New-Item -ItemType Directory -Force -Path $runtimeRoot, $logsRoot | Out-Null
$staleControl = Join-Path $runtimeRoot "control.json"
$stalePid = Join-Path $runtimeRoot "bridge.pid"
if (Test-Path -LiteralPath $staleControl) {
    Remove-Item -LiteralPath $staleControl -Force
}
if (Test-Path -LiteralPath $stalePid) {
    Remove-Item -LiteralPath $stalePid -Force
}
$packageLock = Join-Path $bridgeRoot "package-lock.json"
$packageManifest = Join-Path $bridgeRoot "package.json"
$mineflayerModule = Join-Path $bridgeRoot "node_modules\mineflayer\package.json"
$installStamp = Join-Path $runtimeRoot "dependencies.stamp"
$dependencyInstallNeeded = -not (Test-Path -LiteralPath $mineflayerModule) -or -not (Test-Path -LiteralPath $installStamp)
if (-not $dependencyInstallNeeded) {
    $stampTime = (Get-Item -LiteralPath $installStamp).LastWriteTimeUtc
    $dependencyInstallNeeded = (Get-Item -LiteralPath $packageManifest).LastWriteTimeUtc -gt $stampTime -or
        ((Test-Path -LiteralPath $packageLock) -and (Get-Item -LiteralPath $packageLock).LastWriteTimeUtc -gt $stampTime)
}
if ($dependencyInstallNeeded) {
    Write-Host "First launch: installing Mineflayer dependencies..."
    Push-Location $bridgeRoot
    try {
        if (Test-Path -LiteralPath $packageLock) {
            & npm.cmd ci --no-audit --no-fund
        } else {
            & npm.cmd install --no-audit --no-fund
        }
        if ($LASTEXITCODE -ne 0) { throw "Mineflayer dependency installation failed." }
    } finally {
        Pop-Location
    }
    "installed" | Set-Content -LiteralPath $installStamp -Encoding ASCII
}

$env:MINECRAFT_AGENT_BRIDGE_PORT = $Port.ToString()
$stdoutPath = Join-Path $logsRoot "minecraft-agent-bridge.out.log"
$stderrPath = Join-Path $logsRoot "minecraft-agent-bridge.err.log"
$process = Start-Process -FilePath $nodeCommand.Source `
    -ArgumentList @("src/server.js") `
    -WorkingDirectory $bridgeRoot `
    -WindowStyle Hidden `
    -RedirectStandardOutput $stdoutPath `
    -RedirectStandardError $stderrPath `
    -PassThru
$process.Id | Set-Content -LiteralPath (Join-Path $runtimeRoot "bridge.pid") -Encoding ASCII

$ready = $false
for ($attempt = 0; $attempt -lt 30; $attempt++) {
    Start-Sleep -Milliseconds 250
    if ($process.HasExited) { break }
    if (Test-BridgeReady) { $ready = $true; break }
}
if (-not $ready) {
    $detail = if (Test-Path -LiteralPath $stderrPath) { (Get-Content -LiteralPath $stderrPath -Tail 12) -join "`n" } else { "No error log was produced." }
    throw "Minecraft Agent Bridge did not become ready.`n$detail"
}

Start-Process $controlUrl
Write-Host "The control page is open. Use its shutdown button when the test is finished."
