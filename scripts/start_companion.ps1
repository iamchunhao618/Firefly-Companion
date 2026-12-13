param(
    [switch]$NoBuild,
    [string]$CharacterId,
    [switch]$RestartExisting,
    [switch]$StartHidden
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

function Get-CharacterProfileValue([string]$ProfilePath, [string]$Name) {
    if (-not (Test-Path -LiteralPath $ProfilePath)) { return "" }
    foreach ($line in Get-Content -LiteralPath $ProfilePath -Encoding UTF8) {
        $trimmed = $line.Trim()
        if ($trimmed.StartsWith("#") -or -not $trimmed.Contains(":")) { continue }
        $parts = $trimmed.Split(":", 2)
        if ($parts[0].Trim() -ne $Name) { continue }
        return $parts[1].Trim().Trim([char]34, [char]39)
    }
    return ""
}

function Get-SelectedCharacterId {
    $configured = Get-DotEnvValue "ACTIVE_CHARACTER"
    if (-not [string]::IsNullOrWhiteSpace($configured)) { return $configured.Trim().ToLowerInvariant() }

    $settingsPath = Join-Path $projectRoot "config/user-settings.json"
    if (Test-Path -LiteralPath $settingsPath) {
        try {
            $settings = Get-Content -LiteralPath $settingsPath -Raw | ConvertFrom-Json
            if (-not [string]::IsNullOrWhiteSpace($settings.activeCharacterId)) {
                return $settings.activeCharacterId.Trim().ToLowerInvariant()
            }
        } catch {
            # A malformed optional UI settings file must not prevent startup.
        }
    }
    return "firefly"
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

function Test-LocalGptSovitsProcess([int]$Port) {
    $processes = Get-CimInstance Win32_Process -Filter "Name = 'python.exe'" -ErrorAction SilentlyContinue
    $portPattern = "(?:^|\s)-p\s+$Port(?:\s|$)"
    return @($processes | Where-Object {
        -not [string]::IsNullOrWhiteSpace($_.CommandLine) -and
        $_.CommandLine.IndexOf("api_v2.py", [StringComparison]::OrdinalIgnoreCase) -ge 0 -and
        $_.CommandLine -match $portPattern
    }).Count -gt 0
}

function Start-BackgroundPowerShell([string]$Name, [string]$ScriptPath, [string[]]$ScriptArguments = @()) {
    $stdout = Join-Path $logsRoot ("launcher-" + $Name + ".out.log")
    $stderr = Join-Path $logsRoot ("launcher-" + $Name + ".err.log")
    # Start-Process joins ArgumentList with spaces and does not quote, so a
    # project path such as "C:\AI Project\AIGF" must be quoted explicitly.
    $quotedArguments = @($ScriptArguments | ForEach-Object { if ($_ -match '\s') { '"' + $_ + '"' } else { $_ } })
    $arguments = @("-NoProfile", "-ExecutionPolicy", "Bypass", "-File", ('"' + $ScriptPath + '"')) + $quotedArguments
    Start-Process -FilePath "powershell.exe" `
        -ArgumentList $arguments `
        -WorkingDirectory $projectRoot `
        -WindowStyle Hidden `
        -RedirectStandardOutput $stdout `
        -RedirectStandardError $stderr | Out-Null
    Write-Host "Started $Name. Its startup log is in logs/launcher-$Name.out.log"
}

if (-not (Test-Path -LiteralPath $envPath)) {
    throw "Missing .env. Copy .env.example to .env and fill in the LLM settings first."
}

$activeCharacterId = if (-not [string]::IsNullOrWhiteSpace($CharacterId)) {
    $CharacterId.Trim().ToLowerInvariant()
} else {
    Get-SelectedCharacterId
}
if ($activeCharacterId -notmatch '^[a-z0-9][a-z0-9_-]{0,63}$') {
    throw "Invalid character ID: $activeCharacterId"
}
$env:ACTIVE_CHARACTER = $activeCharacterId
$profilePath = Join-Path $projectRoot ("config/characters/" + $activeCharacterId + "/profile.yaml")
$gptUrl = Get-DotEnvValue "GPT_SOVITS_URL"
if ([string]::IsNullOrWhiteSpace($gptUrl)) {
    $gptUrl = Get-CharacterProfileValue $profilePath "gpt_sovits_url"
}
if ([string]::IsNullOrWhiteSpace($gptUrl)) {
    $gptUrl = "http://127.0.0.1:9880"
}
try {
    $gptUri = [Uri]$gptUrl
} catch {
    throw "GPT_SOVITS_URL is invalid: $gptUrl"
}
$env:GPT_SOVITS_URL = $gptUrl

$gptConfig = if (-not [string]::IsNullOrWhiteSpace($CharacterId)) { "" } else { Get-DotEnvValue "GPT_SOVITS_CONFIG" }
if ([string]::IsNullOrWhiteSpace($gptConfig)) {
    $gptConfig = Get-CharacterProfileValue $profilePath "gpt_sovits_config"
}
if ([string]::IsNullOrWhiteSpace($gptConfig)) {
    $gptConfig = "config/gpt_sovits_v2proplus.yaml"
}
$env:GPT_SOVITS_CONFIG = $gptConfig
if (-not (Test-LoopbackPort $gptUrl)) {
    if (Test-LocalGptSovitsProcess $gptUri.Port) {
        Write-Host "GPT-SoVITS is still loading."
    } else {
        Start-BackgroundPowerShell "gpt-sovits" (Join-Path $PSScriptRoot "start_gpt_sovits.ps1") @("-ConfigPath", $gptConfig, "-Port", "$($gptUri.Port)")
    }
} else {
    Write-Host "GPT-SoVITS is already listening."
}

# Optional STT backend. Default "whisper" keeps faster-whisper. "sensevoice"
# starts SenseVoiceSmall INT8 (CPU) with the same /transcribe protocol and
# points Firefly's WHISPER_URL at it for this launch only.
$voiceEnabled = Get-DotEnvValue "VOICE_INPUT_ENABLED" "true"
$sttBackend = (Get-DotEnvValue "STT_BACKEND" "whisper").Trim().ToLowerInvariant()
if ($sttBackend -notin @("whisper", "sensevoice")) {
    Write-Warning "Unknown STT_BACKEND '$sttBackend'; using whisper."
    $sttBackend = "whisper"
}
$whisperUrl = Get-DotEnvValue "WHISPER_URL" "http://127.0.0.1:10300"
if ($voiceEnabled -ieq "true" -and $sttBackend -eq "sensevoice") {
    $senseVoiceUrl = Get-DotEnvValue "SENSEVOICE_URL" "http://127.0.0.1:10310"
    if (-not (Test-LoopbackPort $senseVoiceUrl)) {
        if (Test-LocalServiceProcess "sensevoice_server.py") {
            Write-Host "SenseVoice is still loading its model."
        } else {
            Start-BackgroundPowerShell "sensevoice" (Join-Path $PSScriptRoot "start_sensevoice.ps1") @("-Port", "$(([Uri]$senseVoiceUrl).Port)")
        }
    } else {
        Write-Host "SenseVoice is already listening."
    }
    $env:WHISPER_URL = $senseVoiceUrl
} elseif ($voiceEnabled -ieq "true") {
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
if ($RestartExisting -and $fireflyRunning.Count -gt 0) {
    Write-Host "Switching Firefly Companion to character '$activeCharacterId'..."
    foreach ($process in $fireflyRunning) {
        Stop-Process -Id $process.Id -Force -ErrorAction Stop
        Wait-Process -Id $process.Id -Timeout 10 -ErrorAction SilentlyContinue
    }
    $fireflyRunning = @()
}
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
    $env:FIREFLY_START_HIDDEN = if ($StartHidden) { "true" } else { "false" }
    Start-Process -FilePath $fireflyExe -WorkingDirectory $projectRoot | Out-Null
    if ($StartHidden) {
        Write-Host "Firefly Companion started in Minecraft background mode. Use the tray icon to show Live2D again."
    } else {
        Write-Host "Firefly Companion started. Hold F2, or hold the voice button, to speak."
    }
}
