param(
    [switch]$NoBuild
)

$ErrorActionPreference = "Stop"
$projectRoot = Split-Path -Parent $PSScriptRoot
$logsRoot = Join-Path $projectRoot "logs"
New-Item -ItemType Directory -Force -Path $logsRoot | Out-Null
$envPath = Join-Path $projectRoot ".env"

function Get-DotEnvValue([string]$Name, [string]$Fallback = "") {
    $processValue = [Environment]::GetEnvironmentVariable($Name)
    if (-not [string]::IsNullOrWhiteSpace($processValue)) { return $processValue.Trim() }
    if (-not (Test-Path -LiteralPath $envPath)) { return $Fallback }
    foreach ($line in Get-Content -LiteralPath $envPath) {
        $trimmed = $line.Trim()
        if ($trimmed.StartsWith("#") -or -not $trimmed.Contains("=")) { continue }
        $parts = $trimmed.Split("=", 2)
        if ($parts[0].Trim() -ne $Name) { continue }
        $value = $parts[1].Trim()
        if ($value.Length -ge 2 -and
            (($value[0] -eq [char]34 -and $value[$value.Length - 1] -eq [char]34) -or
             ($value[0] -eq [char]39 -and $value[$value.Length - 1] -eq [char]39))) {
            $value = $value.Substring(1, $value.Length - 2)
        }
        return $value
    }
    return $Fallback
}

function Test-LoopbackPort([string]$Url) {
    try {
        $uri = [Uri]$Url
        if (-not $uri.IsLoopback) { return $true }
        $client = [Net.Sockets.TcpClient]::new()
        try {
            $attempt = $client.BeginConnect($uri.Host, $uri.Port, $null, $null)
            if (-not $attempt.AsyncWaitHandle.WaitOne(700)) { return $false }
            $client.EndConnect($attempt)
            return $true
        } finally {
            $client.Dispose()
        }
    } catch {
        return $false
    }
}

function Test-LocalServiceProcess([string]$CommandLineNeedle) {
    $processes = Get-CimInstance Win32_Process -Filter "Name = 'python.exe'" -ErrorAction SilentlyContinue
    return @($processes | Where-Object {
        -not [string]::IsNullOrWhiteSpace($_.CommandLine) -and
        $_.CommandLine.IndexOf($CommandLineNeedle, [StringComparison]::OrdinalIgnoreCase) -ge 0
    }).Count -gt 0
}

function Start-BackgroundPowerShell([string]$Name, [string]$ScriptPath) {
    $stdout = Join-Path $logsRoot ("launcher-" + $Name + ".out.log")
    $stderr = Join-Path $logsRoot ("launcher-" + $Name + ".err.log")
    Start-Process -FilePath "powershell.exe" `
        -ArgumentList @("-NoProfile", "-ExecutionPolicy", "Bypass", "-File", $ScriptPath) `
        -WorkingDirectory $projectRoot `
        -WindowStyle Hidden `
        -RedirectStandardOutput $stdout `
        -RedirectStandardError $stderr | Out-Null
    Write-Host "Started $Name. Its startup log is in logs/launcher-$Name.out.log"
}

if (-not (Test-Path -LiteralPath $envPath)) {
    throw "Missing .env. Copy .env.example to .env and fill in the LLM settings first."
}

$gptUrl = Get-DotEnvValue "GPT_SOVITS_URL" "http://127.0.0.1:9880"
if (-not (Test-LoopbackPort $gptUrl)) {
    if (Test-LocalServiceProcess "api_v2.py") {
        Write-Host "GPT-SoVITS is still loading."
    } else {
        Start-BackgroundPowerShell "gpt-sovits" (Join-Path $PSScriptRoot "start_gpt_sovits.ps1")
    }
} else {
    Write-Host "GPT-SoVITS is already listening."
}

$voiceEnabled = Get-DotEnvValue "VOICE_INPUT_ENABLED" "true"
$whisperUrl = Get-DotEnvValue "WHISPER_URL" "http://127.0.0.1:10300"
if ($voiceEnabled -ieq "true") {
    if (-not (Test-LoopbackPort $whisperUrl)) {
        if (Test-LocalServiceProcess "whisper_server.py") {
            Write-Host "Whisper is still loading its model."
        } else {
            Start-BackgroundPowerShell "whisper" (Join-Path $PSScriptRoot "start_whisper.ps1")
        }
    } else {
        Write-Host "Whisper is already listening."
    }
}

$llmStartScript = Get-DotEnvValue "LLM_START_SCRIPT"
if (-not [string]::IsNullOrWhiteSpace($llmStartScript)) {
    $resolvedLlmScript = if ([IO.Path]::IsPathRooted($llmStartScript)) { $llmStartScript } else { Join-Path $projectRoot $llmStartScript }
    if (-not (Test-Path -LiteralPath $resolvedLlmScript)) {
        throw "LLM_START_SCRIPT does not exist: $resolvedLlmScript"
    }
    Start-BackgroundPowerShell "llm" $resolvedLlmScript
} else {
    Write-Host "No local LLM script configured; Firefly will use FAST_LLM_BASE_URL as configured."
}

$fireflyRunning = @(Get-Process -Name "FireflyCompanion" -ErrorAction SilentlyContinue)
if ($fireflyRunning.Count -eq 0 -and -not $NoBuild) {
    $portableExe = Join-Path $projectRoot "FireflyCompanion.exe"
    if (-not (Test-Path -LiteralPath $portableExe)) {
        Write-Host "Building Firefly Companion..."
        Push-Location $projectRoot
        try {
            & dotnet build ".\Firefly\Firefly.csproj" -c Release -p:Platform=x64 --nologo --verbosity quiet
            if ($LASTEXITCODE -ne 0) { throw "Firefly Companion build failed." }
        } finally {
            Pop-Location
        }
    }
}

$portableExe = Join-Path $projectRoot "FireflyCompanion.exe"
$sourceExe = Join-Path $projectRoot "Firefly\bin\x64\Release\net10.0-windows10.0.26100.0\FireflyCompanion.exe"
$fireflyExe = if (Test-Path -LiteralPath $portableExe) { $portableExe } else { $sourceExe }
if (-not (Test-Path -LiteralPath $fireflyExe)) {
    throw "FireflyCompanion.exe was not found. Run without -NoBuild once."
}
if ($fireflyRunning.Count -gt 0) {
    Write-Host "Firefly Companion is already running."
} else {
    Start-Process -FilePath $fireflyExe -WorkingDirectory $projectRoot | Out-Null
    Write-Host "Firefly Companion started. Hold F2, or hold the voice button, to speak."
}
