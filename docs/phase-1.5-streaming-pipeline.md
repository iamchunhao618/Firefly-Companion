# Phase 1.5 - Streaming Dialogue, TTS and Audio Pipeline

## Outcome

The companion now uses Architecture C for supported GPT-SoVITS mode-1 output:

```text
OpenAI-compatible SSE tokens
  -> streaming Chinese sentence segmenter
  -> text queue
  -> GPT-SoVITS HTTP PCM stream
  -> audio queue
  -> WinUI MediaStreamSource / MediaPlayer
  -> existing Live2D RMS lip sync
```

Text generation, TTS inference and audio playback overlap. GPT-SoVITS still
generates one text segment at a time (preserving voice quality), but it no
longer waits for a complete WAV file before beginning playback.

## What changed

- `CompanionSession` has separate text, TTS and audio playback workers.
- `GptSovitsClient` consumes the actual HTTP stream: its WAV header establishes
  the PCM format and later raw PCM chunks are exposed immediately.
- `StreamingPcmBuffer` transports those chunks to `MediaStreamSource`.
- `LAppWavFileHandler` appends the same PCM that the media source consumes to
  its RMS source, so streaming audio keeps the existing lip sync.
- A silent, serialized warmup inference is started when the companion opens.
  If a user submits immediately, the normal request waits behind that warmup
  rather than competing with it.
- `LatencyLogger` writes JSONL traces; `summarize_dialogue_latency.py` renders
  the per-turn timing summary.

The audio/TTS request gate intentionally serializes requests to the local
GPT-SoVITS service. It prevents a warmup or later segment from causing GPU-side
contention while the audio playback worker continues independently.

## Measurements

All values below were taken on the local RTX 4060 Laptop setup, real
`GPT-SoVITS` Firefly v2ProPlus voice service and reference audio. The LLM was a
local OpenAI-compatible SSE test server, so its very small TTFT must not be
treated as a DeepSeek network benchmark.

### Directly comparable warm dialogue turn

| Metric | Complete-WAV queue | Native PCM stream |
| --- | ---: | ---: |
| LLM TTFT | 0.064 s | 0.056 s |
| First speakable text | 0.139 s | 0.133 s |
| TTS first PCM | 0.423 s | 0.474 s |
| First audio handed to player | 0.793 s | 0.700 s |
| First segment TTS complete | 0.791 s | 0.833 s |
| Maximum inter-segment gap | 0.533 s | 0.003 s |
| Actual queue underruns | 1 | 0 |

In the final trace, playback began at 0.700 s while segment 1 TTS completed at
0.833 s. Segment 2 TTS began at 0.898 s during segment 1 playback; segment 3
was ready before segment 2 finished. Playback transitions were 3 ms and 2 ms.

### Fixed-text GPT-SoVITS benchmark, 5 warm runs

| Text | Characters | First PCM mean / median / min / max | Full response mean |
| --- | ---: | --- | ---: |
| Short | 13 | 0.626 / 0.625 / 0.596 / 0.666 s | 0.826 s |
| Medium | 38 | 0.730 / 0.733 / 0.710 / 0.748 s | 2.027 s |
| Long | 105 | 0.536 / 0.539 / 0.521 / 0.553 s | 4.636 s |

The initial cold baseline (before the first inference) measured 9.124 s to
first PCM and 9.465 s to first playback. The large cold/warm difference is why
the application performs the silent warmup. Model weights themselves are not
loaded for every request: the GPT-SoVITS server constructs its inference
pipeline once at process startup and retains it.

During live inference, GPU observation showed CUDA in use, about 3.5 GB of
8.2 GB VRAM allocated, 18-27% GPU utilization and approximately 54-62 C.

## Required investigation answers

1. **Is the LLM really streaming?** Yes. `OpenAICompatibleProvider` exposes an
   async token stream and `CompanionSession` processes every chunk immediately.
2. **Does TTS begin before the full LLM reply?** Yes. In the final trace, TTS
   segment 1 began at 0.136 s; LLM completion was 1.330 s.
3. **Where is text split?** `SentenceAccumulator` is the rolling segmenter.
   It flushes at strong punctuation, at comma after 18 characters, or at 42
   characters; it does not wait for the complete response.
4. **Are models reloaded per request?** No. The GPT-SoVITS API's pipeline is
   module-level and remains resident; cold latency comes from first inference
   initialization, not per-request model creation.
5. **What caused the former latency?** Cold CUDA/inference initialization was
   dominant on the first request. When warm, complete-WAV downloading and a
   playback-serialized worker created audible segment gaps.
6. **Does this GPT-SoVITS support real audio streaming?** Yes. Its mode-1 API
   yields a WAV header and then raw PCM chunks from the inference generator
   before the full segment completes.
7. **When can the first segment start?** In the measured warm final path, first
   PCM arrived 0.474 s after TTS request and entered the player at 0.700 s from
   the user's submit, before segment completion.
8. **Do playback and later TTS overlap?** Yes. TTS segment 2 starts while audio
   segment 1 plays, and the PCM audio queue preserves output order.
9. **Are there queue underruns?** The final PCM trace records zero. The
   preceding complete-WAV trace recorded one genuine underrun.
10. **What changed end-to-end TTFA?** In the comparable warm dialogue trace it
    fell from 0.793 s to 0.700 s. The more important subjective improvement is
    removal of the 0.533 s mid-reply silence; it is now at natural transition
    scale (2-3 ms in the trace).

## Re-running the checks

Build and run the desktop application normally, then inspect the ignored
runtime trace in its current directory:

```powershell
py -3 scripts/summarize_dialogue_latency.py --log Firefly/bin/x64/Release/net10.0-windows10.0.26100.0/logs/companion-latency.jsonl --show-timeline
```

For five warm GPT-SoVITS measurements per text length:

```powershell
py -3 scripts/benchmark_gpt_sovits_streaming.py --runs 5
```

The benchmark uses only the local configured GPT-SoVITS service and its fixed
reference audio. It does not need an LLM key and does not save generated audio.
