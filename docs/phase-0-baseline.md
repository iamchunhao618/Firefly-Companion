# Phase 0 baseline

Phase 0 establishes a reproducible local runtime and measures the existing projects before any AI Companion feature work begins.

## Pinned upstream revisions

- Firefly: `2d92ce5b2394cd993828b91afad6545156f14927`
- GPT-SoVITS: `d523079fc05d9a8028d6085bffe4a2757c32abb6`
- Cubism Web Framework submodule: `d4da0aa07e47d2c1e4f5fa7ea6047861ea5e5d0b`

## Local runtime layout

Large third-party runtimes, model weights, caches, generated audio, databases, and logs are intentionally excluded from Git:

```text
.runtime/
├── conda-env/
├── gpt-venv/
└── GPT-SoVITS/
    ├── GPT_weights_v2ProPlus/firefly-e15.ckpt
    └── SoVITS_weights_v2ProPlus/firefly-e8-s3680.pth
```

The checked-in GPT-SoVITS configuration uses CUDA half precision and paths relative to the GPT-SoVITS working directory. No API key or machine-specific absolute path is committed.

## Required local dependencies

- Windows 10/11 x64
- .NET SDK 10
- Live2D Cubism SDK for Native: copy `Live2DCubismCore.dll` to `Live2DCSharpSDK/Live2DCSharpSDK.Framework/`
- Miniconda runtime under `.runtime/conda-env` for FFmpeg and CMake
- Project virtual environment under `.runtime/gpt-venv`; the Phase 0 fast path reuses the machine's working PyTorch 2.5.1 CUDA installation while isolating GPT-SoVITS-specific packages
- NVIDIA GPU driver compatible with the installed CUDA PyTorch wheel
- GPT-SoVITS pretrained models, Firefly fine-tuned weights, and a clean 3–10 second reference clip

## Verified on 2026-08-17

- Installed .NET SDK `10.0.400`.
- Built `Firefly/Firefly.csproj` in Release: 0 errors and 39 existing upstream warnings.
- Installed the GPT-SoVITS dependency set, G2PW, NLTK data, Open JTalk dictionary, Chinese HuBERT, Chinese RoBERTa, and the v2ProPlus speaker-verification model.
- Verified PyTorch `2.5.1+cu121` can use the NVIDIA GeForce RTX 4060 Laptop GPU with driver `610.62`. This is the Phase 0 fast path; a fully self-contained CUDA 12.6 wheel remains an optional later upgrade because the 2.59 GB wheel was impractical over the current proxy.
- Verified both fine-tuned model paths and all `.runtime` content are ignored by Git.

Two user-owned downloads remain before the runtime checks can finish:

1. The Hugging Face CLI in this task has no login token. Anonymous access to `Waterwzy/GPT-So-VITS-firefly-finetuning` returns repository not found, so the two Firefly weights cannot yet be downloaded.
2. Live2D requires accepting its proprietary/open software license form and providing an email address before the Native SDK can be downloaded. The source builds without the Core DLL, but the WinUI app exits during XAML initialization when it is launched without that native dependency.

Consequently, audible TTS smoke testing and streaming modes 1/2/3 benchmarking are pending those two files. The scripts are ready and fail early with the exact missing paths.

## TTS smoke test and benchmark

Start the service from the repository root:

```powershell
.\scripts\start_gpt_sovits.ps1
```

In a second terminal, measure the three current streaming modes. `--ref-audio` is interpreted by GPT-SoVITS, so use a path it can read:

```powershell
.\.runtime\gpt-venv\Scripts\python.exe .\scripts\benchmark_tts.py `
  --ref-audio "C:\path\to\firefly-reference.wav" `
  --prompt-text "参考音频的准确中文文本"
```

The benchmark records response-header latency, TTFA (first received audio body bytes), total response time, and response size. Mode 1 favors quality, mode 2 is the middle option, and mode 3 favors fastest first audio. The default three measured runs are preceded by one warm-up request.

## Phase 0 exit checks

- `dotnet build Firefly/Firefly.csproj -c Release` succeeds after the licensed Cubism Core DLL is present.
- `torch.cuda.is_available()` is true in `.runtime/gpt-venv` and identifies the RTX 4060 Laptop GPU.
- GPT-SoVITS starts with the Firefly v2ProPlus weights and returns audible Firefly speech.
- Streaming modes 1, 2, and 3 have recorded TTFA and total-latency results.
- `git status` contains no weights, cache, generated audio, database, log, or secret file.
