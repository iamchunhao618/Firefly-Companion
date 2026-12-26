# Live check of the Minecraft teammate against a local offline test server.
# Needs .runtime\mc-test-server (server.jar 1.21.11, eula.txt, server.properties with RCON, rcon.secret).
# Starts the server if needed, runs tools\MinecraftAgentBridge\test-live\teammate-live.js on a separate
# bridge (port 31899, own runtime folder), then stops the server it started.
param([switch]$KeepServer)

$ErrorActionPreference = "Stop"
$projectRoot = Split-Path -Parent $PSScriptRoot
$serverDir = Join-Path $projectRoot ".runtime\mc-test-server"
$bridgeRoot = Join-Path $projectRoot "tools\MinecraftAgentBridge"
if (-not (Test-Path (Join-Path $serverDir "server.jar"))) { throw "No test server in $serverDir." }
$secret = (Get-Content (Join-Path $serverDir "rcon.secret") -Raw).Trim()

function Test-ServerUp { try { $c = New-Object Net.Sockets.TcpClient; $c.Connect("127.0.0.1", 25598); $c.Close(); return $true } catch { return $false } }

$started = $null
if (-not (Test-ServerUp)) {
    $started = Start-Process -FilePath "java" -ArgumentList "-Xms1G", "-Xmx2G", "-jar", "server.jar", "nogui" -WorkingDirectory $serverDir `
        -RedirectStandardOutput (Join-Path $serverDir "server.out.log") -RedirectStandardError (Join-Path $serverDir "server.err.log") -WindowStyle Hidden -PassThru
    for ($i = 0; $i -lt 120 -and -not (Test-ServerUp); $i++) { Start-Sleep -Seconds 1 }
    if (-not (Test-ServerUp)) { throw "The test server did not start; see $serverDir\server.out.log." }
}
try {
    Push-Location $bridgeRoot
    # Windows PowerShell treats anything node writes to stderr (deprecation warnings) as an error
    $ErrorActionPreference = "Continue"
    & node "test-live\teammate-live.js" 25599 25598 $secret 2>&1 | ForEach-Object { "$_" } | Where-Object { $_ -notmatch "deprecated event|NativeCommandError|^\s*\+|CategoryInfo|FullyQualifiedErrorId|^\s*$" }
    $code = $LASTEXITCODE
} finally {
    Pop-Location
    if ($started -and -not $KeepServer) { Stop-Process -Id $started.Id -Force -ErrorAction SilentlyContinue }
}
exit $code
