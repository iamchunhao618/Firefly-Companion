param(
    [string]$BindAddress = "127.0.0.1",
    [int]$Port = 10300
)

$ErrorActionPreference = "Stop"
$projectRoot = Split-Path -Parent $PSScriptRoot
$envPath = Join-Path $projectRoot ".env"
# Standard HTTPS downloads are more reliable than the optional Xet path on this
# Windows setup. Existing Hugging Face authentication is still used unchanged.
if ([string]::IsNullOrWhiteSpace($env:HF_HUB_DISABLE_XET)) {
    $env:HF_HUB_DISABLE_XET = "1"
}

function Get-DotEnvValue([string]$Name, [string]$Fallback) {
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

$python = Join-Path $projectRoot ".runtime/gpt-venv/Scripts/python.exe"
if (-not (Test-Path -LiteralPath $python)) {
    $whisperVenv = Join-Path $projectRoot ".runtime/whisper-venv"
    $python = Join-Path $whisperVenv "Scripts/python.exe"
    if (-not (Test-Path -LiteralPath $python)) {
        & py -3.11 -m venv $whisperVenv
        if ($LASTEXITCODE -ne 0) { throw "Could not create the Whisper Python environment." }
    }
}

& $python -c "import faster_whisper"
if ($LASTEXITCODE -ne 0) {
    Write-Host "Installing faster-whisper into the local Python environment..."
    & $python -m pip install --upgrade faster-whisper
    if ($LASTEXITCODE -ne 0) { throw "Could not install faster-whisper." }
}

# Reuse the known CUDA/cuDNN runtime path prepared for GPT-SoVITS. If GPU model
# loading still fails, whisper_server.py deliberately falls back to CPU int8.
$condaRuntime = Join-Path $projectRoot ".runtime/conda-env"
$runtimePaths = @($condaRuntime, (Join-Path $condaRuntime "Scripts"), (Join-Path $condaRuntime "Library/bin"))
$env:PATH = ($runtimePaths + $env:PATH) -join [IO.Path]::PathSeparator

$server = Join-Path $PSScriptRoot "whisper_server.py"
$modelCache = Join-Path $projectRoot ".runtime/whisper-models"
$model = Get-DotEnvValue "WHISPER_MODEL" "small"
$device = Get-DotEnvValue "WHISPER_DEVICE" "auto"
$computeType = Get-DotEnvValue "WHISPER_COMPUTE_TYPE" "auto"
$vad = Get-DotEnvValue "WHISPER_VAD_FILTER" "true"

$arguments = @($server, "--host", $BindAddress, "--port", $Port, "--model", $model, "--device", $device, "--compute-type", $computeType, "--download-root", $modelCache)
if ($vad -ieq 'true') { $arguments += '--vad-filter' }

Push-Location $projectRoot
try {
    & $python @arguments
    exit $LASTEXITCODE
} finally {
    Pop-Location
}
