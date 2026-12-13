param(
    [string]$BindAddress = "127.0.0.1",
    [int]$Port = 10310
)

# Opt-in STT backend (STT_BACKEND=sensevoice): SenseVoiceSmall INT8 through
# sherpa-onnx on the CPU, served with the same /transcribe protocol as
# whisper_server.py so Firefly's WhisperClient needs no code change.

$ErrorActionPreference = "Stop"
$projectRoot = Split-Path -Parent $PSScriptRoot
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
        $value = $parts[1].Trim().Trim([char]34, [char]39)
        if ([string]::IsNullOrWhiteSpace($value)) { return $Fallback }
        return $value
    }
    return $Fallback
}

function Resolve-ProjectPath([string]$PathValue) {
    if ([IO.Path]::IsPathRooted($PathValue)) { return $PathValue }
    return [IO.Path]::GetFullPath((Join-Path $projectRoot $PathValue))
}

# Local speech runtimes live in a Git-ignored directory: SPEECH_RUNTIME_DIR,
# otherwise <project>/.runtime/speech-p0, otherwise <project>/../.runtime/speech-p0.
function Get-SpeechRuntimeRoot {
    $configured = Get-DotEnvValue "SPEECH_RUNTIME_DIR"
    $candidates = @()
    if (-not [string]::IsNullOrWhiteSpace($configured)) { $candidates += (Resolve-ProjectPath $configured) }
    $candidates += (Join-Path $projectRoot ".runtime/speech-p0")
    $candidates += [IO.Path]::GetFullPath((Join-Path $projectRoot "../.runtime/speech-p0"))
    foreach ($candidate in $candidates) {
        if (Test-Path -LiteralPath $candidate) { return $candidate }
    }
    return $candidates[0]
}

$speechRoot = Get-SpeechRuntimeRoot
$python = Resolve-ProjectPath (Get-DotEnvValue "SENSEVOICE_PYTHON" (Join-Path $speechRoot "sensevoice/venv/Scripts/python.exe"))
$modelDir = Resolve-ProjectPath (Get-DotEnvValue "SENSEVOICE_MODEL_DIR" (Join-Path $speechRoot "sensevoice/sherpa-onnx-sense-voice-zh-en-ja-ko-yue-int8-2024-07-17"))
$threads = Get-DotEnvValue "SENSEVOICE_THREADS" "4"
$language = Get-DotEnvValue "SENSEVOICE_LANGUAGE" "zh"
$itn = Get-DotEnvValue "SENSEVOICE_ITN" "false"

$required = @($python, (Join-Path $modelDir "model.int8.onnx"), (Join-Path $modelDir "tokens.txt"))
$missing = $required | Where-Object { -not (Test-Path -LiteralPath $_) }
if ($missing.Count -gt 0) {
    throw "SenseVoice cannot start because these files are missing:`n$($missing -join [Environment]::NewLine)`nSet SENSEVOICE_PYTHON / SENSEVOICE_MODEL_DIR or SPEECH_RUNTIME_DIR."
}

$arguments = @(
    (Join-Path $PSScriptRoot "sensevoice_server.py"),
    "--host", $BindAddress, "--port", $Port,
    "--model-dir", $modelDir, "--threads", $threads, "--language", $language
)
if ($itn -ine "true") { $arguments += "--no-itn" }

Push-Location $projectRoot
try {
    & $python -u @arguments
    exit $LASTEXITCODE
} finally {
    Pop-Location
}
