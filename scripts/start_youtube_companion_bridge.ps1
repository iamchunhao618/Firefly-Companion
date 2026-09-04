param([int]$Port = 31879)

$ErrorActionPreference = "Stop"
$projectRoot = Split-Path -Parent $PSScriptRoot
$bridgeRoot = Join-Path $projectRoot "tools\YouTubeCompanionBridge"
$runtimeRoot = Join-Path $projectRoot ".runtime\youtube-companion"
$logsRoot = Join-Path $projectRoot "logs"
$healthUrl = "http://127.0.0.1:$Port/health"
$controlUrl = "http://127.0.0.1:$Port/"

function Test-BridgeReady {
    try {
        $result = Invoke-RestMethod -Uri $healthUrl -TimeoutSec 1
        return $result.ok -eq $true -and $result.service -eq "firefly-youtube-companion-bridge"
    } catch { return $false }
}

$nodeCommand = Get-Command node -ErrorAction SilentlyContinue
if ($null -eq $nodeCommand) { throw "Node.js 22 or newer is required." }
$nodeMajor = [int]((& node --version).Trim().TrimStart('v').Split('.')[0])
if ($nodeMajor -lt 22) { throw "This bridge requires Node.js 22 or newer." }
if ($Port -lt 1024 -or $Port -gt 65535) { throw "The bridge port must be between 1024 and 65535." }

if (Test-BridgeReady) {
    Start-Process $controlUrl
    Write-Host "YouTube Companion Bridge is already running. The setup page is open."
    exit 0
}

New-Item -ItemType Directory -Force -Path $runtimeRoot, $logsRoot | Out-Null
$env:YOUTUBE_COMPANION_BRIDGE_PORT = $Port.ToString()
$stdoutPath = Join-Path $logsRoot "youtube-companion-bridge.out.log"
$stderrPath = Join-Path $logsRoot "youtube-companion-bridge.err.log"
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
    $detail = if (Test-Path $stderrPath) { (Get-Content $stderrPath -Tail 12) -join "`n" } else { "No error log." }
    throw "YouTube Companion Bridge did not become ready.`n$detail"
}

Start-Process $controlUrl
Write-Host "YouTube Companion setup page opened."
