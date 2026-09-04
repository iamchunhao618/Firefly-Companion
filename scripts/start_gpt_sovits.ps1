param(
    [string]$ConfigPath = "config/gpt_sovits_v2proplus.yaml",
    [string]$BindAddress = "127.0.0.1",
    [int]$Port = 9880
)

$ErrorActionPreference = "Stop"

$projectRoot = Split-Path -Parent $PSScriptRoot
$gptRoot = Join-Path $projectRoot ".runtime/GPT-SoVITS"
$python = Join-Path $projectRoot ".runtime/gpt-venv/Scripts/python.exe"
$condaRuntime = Join-Path $projectRoot ".runtime/conda-env"
$resolvedConfig = if ([System.IO.Path]::IsPathRooted($ConfigPath)) {
    $ConfigPath
} else {
    Join-Path $projectRoot $ConfigPath
}

function Get-CustomConfigValue([string]$Name) {
    $inCustomSection = $false
    foreach ($rawLine in Get-Content -LiteralPath $resolvedConfig -Encoding UTF8) {
        $trimmed = $rawLine.Trim()
        if ($trimmed.Length -eq 0 -or $trimmed.StartsWith("#")) { continue }
        if ($trimmed -match '^custom\s*:\s*$') {
            $inCustomSection = $true
            continue
        }
        if ($inCustomSection -and $rawLine -notmatch '^\s+') { break }
        if (-not $inCustomSection) { continue }
        if ($trimmed -match ('^' + [Regex]::Escape($Name) + '\s*:\s*(.+)$')) {
            $value = $Matches[1].Trim()
            # YAML double-quoted scalars use JSON-compatible Unicode escapes.
            # Decode them before checking paths so values such as
            # "\u4E09\u6708\u4E03-e10.ckpt" resolve to the actual filename.
            if ($value.Length -ge 2 -and
                $value.StartsWith([char]34) -and
                $value.EndsWith([char]34)) {
                try {
                    return $value | ConvertFrom-Json
                } catch {
                    throw "Invalid double-quoted YAML value for custom.${Name}: $value"
                }
            }
            return $value.Trim([char]39)
        }
    }
    return ""
}

function Resolve-GptRootPath([string]$PathValue) {
    if ([System.IO.Path]::IsPathRooted($PathValue)) { return $PathValue }
    return Join-Path $gptRoot $PathValue
}

if (-not (Test-Path -LiteralPath $resolvedConfig)) {
    throw "GPT-SoVITS config was not found: $resolvedConfig"
}

$t2sWeights = Get-CustomConfigValue "t2s_weights_path"
$vitsWeights = Get-CustomConfigValue "vits_weights_path"
if ([string]::IsNullOrWhiteSpace($t2sWeights) -or [string]::IsNullOrWhiteSpace($vitsWeights)) {
    throw "GPT-SoVITS config must define custom.t2s_weights_path and custom.vits_weights_path: $resolvedConfig"
}

$requiredFiles = @(
    $python,
    (Join-Path $gptRoot "api_v2.py"),
    $resolvedConfig,
    (Resolve-GptRootPath $t2sWeights),
    (Resolve-GptRootPath $vitsWeights)
)

$missingFiles = $requiredFiles | Where-Object { -not (Test-Path -LiteralPath $_) }
if ($missingFiles.Count -gt 0) {
    $missingList = $missingFiles -join [Environment]::NewLine
    throw "GPT-SoVITS cannot start because these files are missing:`n$missingList"
}

# fast-langdetect downloads its FastText model on first use but does not create
# the configured parent directory itself.
$fastLangDetectCache = Join-Path $gptRoot "GPT_SoVITS/pretrained_models/fast_langdetect"
New-Item -ItemType Directory -Path $fastLangDetectCache -Force | Out-Null

$runtimePaths = @(
    $condaRuntime,
    (Join-Path $condaRuntime "Scripts"),
    (Join-Path $condaRuntime "Library/bin")
)
$env:PATH = ($runtimePaths + $env:PATH) -join [IO.Path]::PathSeparator

Push-Location $gptRoot
try {
    & $python "api_v2.py" -a $BindAddress -p $Port -c $resolvedConfig
    exit $LASTEXITCODE
} finally {
    Pop-Location
}
