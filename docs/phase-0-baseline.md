# Phase 0 baseline

Phase 0 establishes a reproducible local runtime and measures the existing projects before any AI Companion feature work begins.

## Pinned upstream revisions

- Firefly: `2d92ce5b2394cd993828b91afad6545156f14927`
- GPT-SoVITS: `d523079fc05d9a8028d6085bffe4a2757c32abb6`
- Cubism Web Framework submodule: `d4da0aa07e47d2c1e4f5fa7ea6047861ea5e5d0b`
- Firefly fine-tuned weights: `Waterwzy/GPT-SoVITS-firefly-finetuning` at `1ba1e50e2cea08e819111c7a59adadf5ec04cccb`

## Local runtime layout

Large third-party runtimes, model weights, caches, generated audio, databases, and logs are intentionally excluded from Git:

```text
.runtime/
├── conda-env/
├── gpt-venv/
└── GPT-SoVITS/
    ├── GPT_weights_v2ProPlus/firefly-e15.ckpt
    ├── SoVITS_weights_v2ProPlus/firefly_e8_s3680.pth
    └── samples/
        ├── sample_1.wav
        ├── sample_2.wav
        └── text.txt
```

The checked-in GPT-SoVITS configuration uses CUDA half precision and paths relative to the GPT-SoVITS working directory. No API key or machine-specific absolute path is committed.

## Required local dependencies

- Windows 10/11 x64
- .NET SDK 10
- Live2D Cubism SDK for Native Core 6: copy `Live2DCubismCore.dll` to `Live2DCSharpSDK/Live2DCSharpSDK.Framework/`
- Miniconda runtime under `.runtime/conda-env` for FFmpeg and CMake
- Project virtual environment under `.runtime/gpt-venv`; the Phase 0 fast path reuses the machine's working PyTorch 2.5.1 CUDA installation while isolating GPT-SoVITS-specific packages
- NVIDIA GPU driver compatible with the installed CUDA PyTorch wheel
- GPT-SoVITS pretrained models, Firefly fine-tuned weights, and a clean 3–10 second reference clip

## Verified on 2026-08-17

- Installed .NET SDK `10.0.400`.
- Detected Cubism Core `6.0.1` and adapted the single renamed Core 6 export, `csmGetDrawableRenderOrders` -> `csmGetRenderOrders`. The licensed DLL is ignored by Git; its local SHA-256 is `D883C00D114FDF6CEF61F439FEB23E02D000FDF683E092803010470B80DFAF09`.
- Built `Firefly/Firefly.csproj` in Release with 0 errors. The remaining compiler warnings are existing upstream nullability, obsolete API, XAML binding, and WinRT AOT warnings.
- Launched Firefly 0.3.0 and visually verified the rendered Firefly Live2D model, controls, and secondary-window teaching tip. The process remained responsive with no new application crash event.
- Installed the GPT-SoVITS dependency set, G2PW, NLTK data, Open JTalk dictionary, Chinese HuBERT, Chinese RoBERTa, and the v2ProPlus speaker-verification model.
- Verified PyTorch `2.5.1+cu121` can use the NVIDIA GeForce RTX 4060 Laptop GPU with driver `610.62`. This is the Phase 0 fast path; a fully self-contained CUDA 12.6 wheel remains an optional later upgrade because the 2.59 GB wheel was impractical over the current proxy.
- Started GPT-SoVITS with CUDA half precision and the Firefly v2ProPlus weights, then generated valid WAV audio from its `/tts` endpoint.
- Verified the licensed DLL, both fine-tuned model paths, reference audio, benchmark output, and all `.runtime` content are ignored by Git.

The Hugging Face repository has no resolvable `main` reference, so downloads must pin the exact commit shown above. Its actual SoVITS filename is `firefly_e8_s3680.pth`; the hyphenated filename from the original installation note does not exist.

| Local file | SHA-256 |
| --- | --- |
| `firefly-e15.ckpt` | `4C031E23743E1FFCE9066F7754C6884E4253444156507BC4F0BDC37B4CBBC62B` |
| `firefly_e8_s3680.pth` | `9E2B40AC7DFFCF2164D4CD8159843B01ADAE336DD7A77ECBA1031BBD987010CB` |
| `sample_1.wav` | `F305EC255F67814AB23D3295AA41E0B2F22E9415DE73C1EE9C1A878E2FDB345D` |
| `sample_2.wav` | `DC9DB51FE039E7250A34500DA98055AD70E78EFBDDE8971F7FA47DEA9401C8F1` |

On first inference, `fast-langdetect` downloads a 125 MB FastText model. The start script now creates its missing cache directory. `onnxruntime-gpu` 1.28 expects CUDA 13 libraries and falls back to CPU for this language-detection step; the actual GPT-SoVITS inference remains on the CUDA-enabled PyTorch path. This warning did not prevent audio generation or the measured runs.

## TTS smoke test and benchmark

Start the service from the repository root:

```powershell
.\scripts\start_gpt_sovits.ps1
```

In a second terminal, measure the three current streaming modes with the downloaded reference clip:

```powershell
$refAudio = (Resolve-Path ".runtime/GPT-SoVITS/samples/sample_1.wav").Path
.\.runtime\gpt-venv\Scripts\python.exe .\scripts\benchmark_tts.py `
  --ref-audio $refAudio `
  --prompt-text "谢谢你，我们快去体验一下附近的游乐设施吧，目标就暂定为——用光所有代币！"
```

The benchmark records response-header latency, TTFA (first received audio body bytes), total response time, and response size. Mode 1 favors quality, mode 2 is the middle option, and mode 3 favors fastest first audio. The default is one warm-up followed by three measured runs per mode using fixed seed `12345`.

Phase 0 results on 2026-08-17 used the 7.29-second `sample_1.wav` reference and target text `你今天怎么这么晚才回来？我还以为你又忘记我了。`:

| Streaming mode | TTFA median | TTFA minimum | Total median |
| --- | ---: | ---: | ---: |
| 1 (best quality) | 487.7 ms | 474.6 ms | 1238.5 ms |
| 2 (balanced) | 328.3 ms | 300.3 ms | 984.6 ms |
| 3 (fastest first audio) | 218.7 ms | 215.5 ms | 1083.6 ms |

Mode 3 reduced median TTFA by 55% relative to mode 1. Mode 2 produced the lowest median end-to-end time for this short two-sentence sample. Raw JSONL and a 3.76-second mode-3 smoke-test WAV are written under ignored `artifacts/benchmarks/`.

## Phase 0 exit checks

- [x] `dotnet build Firefly/Firefly.csproj -c Release` succeeds after the licensed Cubism Core DLL is present.
- [x] Firefly starts, renders the Live2D model, and remains responsive.
- [x] `torch.cuda.is_available()` is true in `.runtime/gpt-venv` and identifies the RTX 4060 Laptop GPU.
- [x] GPT-SoVITS starts with the Firefly v2ProPlus weights and returns valid Firefly WAV audio.
- [x] Streaming modes 1, 2, and 3 have recorded TTFA and total-latency results.
- [x] `git status` contains no weights, cache, generated audio, database, log, secret, or licensed DLL.
