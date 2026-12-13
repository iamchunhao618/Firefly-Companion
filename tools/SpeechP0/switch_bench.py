"""Character-switch overhead on one TTS service.

Sends the same short text alternating between two voice configs (A, B, A, B ...)
and, as a control, repeating one config (A, A, A ...). The difference in first
playable PCM is the per-switch cost on that backend.

Voice configs are JSON objects of request fields, e.g.
  gsvlite: {"ref_audio_path": "...", "prompt_text": "...", "gpt_model": "...", "sovits_model": "..."}
  bv2:     {"id": 130}
"""

from __future__ import annotations

import argparse
import json
import statistics
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import tts_bench  # noqa: E402


def main() -> None:
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("--backend", choices=["gptsovits", "gsvlite", "bv2"], required=True)
    p.add_argument("--url", required=True)
    p.add_argument("--label", required=True)
    p.add_argument("--voice-a", required=True, help="JSON request fields for voice A")
    p.add_argument("--voice-b", required=True, help="JSON request fields for voice B")
    p.add_argument("--text", default=tts_bench.TEXTS["short"])
    p.add_argument("--pairs", type=int, default=5)
    p.add_argument("--lang", default="zh")
    p.add_argument("--streaming-mode", type=int, default=1)
    p.add_argument("--out-dir", default=str(tts_bench.PROJECT_ROOT / "artifacts" / "speech-p0" / "switch"))
    args = p.parse_args()

    base = argparse.Namespace(
        backend=args.backend, url=args.url, ref_audio=None, prompt_text="", prompt_lang="zh", ref_free=False,
        seed=12345, streaming_mode=args.streaming_mode, gpt_model=None, sovits_model=None,
        speaker_id=None, lang=args.lang, segment_size=None, extra=None, timeout=180,
    )

    def make(voice: dict) -> argparse.Namespace:
        ns = argparse.Namespace(**vars(base))
        voice = dict(voice)
        if args.backend == "bv2":
            ns.speaker_id = voice.pop("id")
        else:
            ns.ref_audio = voice.pop("ref_audio_path")
            ns.prompt_text = voice.pop("prompt_text", "")
            ns.gpt_model = voice.pop("gpt_model", None)
            ns.sovits_model = voice.pop("sovits_model", None)
        ns.extra = json.dumps(voice, ensure_ascii=False) if voice else None
        return ns

    a, b = make(json.loads(args.voice_a)), make(json.loads(args.voice_b))
    rows = []
    # prime both voices once so the first-ever load is not counted as a switch
    for ns, name in ((a, "A"), (b, "B")):
        r, _ = tts_bench.run_once(ns, "prime", args.text)
        rows.append({**r, "voice": name, "phase": "prime"})
    for _ in range(args.pairs):  # control: same voice repeated
        r, _ = tts_bench.run_once(a, "same", args.text)
        rows.append({**r, "voice": "A", "phase": "same"})
    for _ in range(args.pairs):  # alternate
        for ns, name in ((b, "B"), (a, "A")):
            r, _ = tts_bench.run_once(ns, "switch", args.text)
            rows.append({**r, "voice": name, "phase": "switch"})

    out = Path(args.out_dir) / args.label
    out.mkdir(parents=True, exist_ok=True)
    with (out / "runs.jsonl").open("w", encoding="utf-8") as f:
        for r in rows:
            f.write(json.dumps(r, ensure_ascii=False) + "\n")
    same = [r["first_pcm_ms"] for r in rows if r["phase"] == "same"]
    switch = [r["first_pcm_ms"] for r in rows if r["phase"] == "switch"]
    summary = {
        "label": args.label,
        "prime_first_pcm_ms": [r["first_pcm_ms"] for r in rows if r["phase"] == "prime"],
        "same_voice_first_pcm_ms_median": statistics.median(same),
        "after_switch_first_pcm_ms_median": statistics.median(switch),
        "switch_overhead_ms_median": round(statistics.median(switch) - statistics.median(same), 1),
        "n_same": len(same), "n_switch": len(switch),
    }
    (out / "summary.json").write_text(json.dumps(summary, ensure_ascii=False, indent=2), encoding="utf-8")
    print(json.dumps(summary, ensure_ascii=False, indent=2))


if __name__ == "__main__":
    main()
