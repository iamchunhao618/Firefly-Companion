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

$requiredFiles = @(
    $python,
    (Join-Path $gptRoot "api_v2.py"),
    $resolvedConfig,
    (Join-Path $gptRoot "GPT_weights_v2ProPlus/firefly-e15.ckpt"),
    (Join-Path $gptRoot "SoVITS_weights_v2ProPlus/firefly_e8_s3680.pth")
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
