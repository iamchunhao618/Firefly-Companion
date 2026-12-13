"""Rough TTS intelligibility check: transcribe each saved TTS sample with a
/transcribe server (SenseVoice by default) and report CER against the text that
was synthesized. A proxy for pronunciation errors and garbling, not for timbre
or naturalness; listening is still required.
"""

from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import stt_bench  # noqa: E402
import tts_bench  # noqa: E402


def main() -> None:
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("--url", default="http://127.0.0.1:10310")
    p.add_argument("--tts-dir", type=Path, default=tts_bench.PROJECT_ROOT / "artifacts" / "speech-p0" / "tts")
    p.add_argument("--labels", required=True, help="comma-separated TTS bench labels")
    p.add_argument("--all-runs", action="store_true", help="Score every <text>-warm-NN.wav instead of one sample per text.")
    p.add_argument("--out", default="intelligibility.json")
    args = p.parse_args()

    client = stt_bench.KeepAliveClient(args.url, 120)
    report = {}
    for label in args.labels.split(","):
        rows, edits, chars = [], 0, 0
        pattern = "*-warm-*.wav" if args.all_runs else "*-warm.wav"
        for wav in sorted((args.tts_dir / label).glob(pattern)):
            text_id = wav.stem.split("-", 1)[0]
            ref = tts_bench.TEXTS[text_id]
            body, _ = client.transcribe(wav.read_bytes(), "zh")
            r, h = stt_bench.normalize(ref), stt_bench.normalize(body.get("text", ""))
            d = stt_bench.edit_distance(r, h)
            edits += d
            chars += len(r)
            rows.append({"file": wav.name, "text_id": text_id, "cer": round(d / max(1, len(r)), 3), "hyp": body.get("text", "")})
        bad = [row for row in rows if row["cer"] >= 0.3]
        report[label] = {"cer": round(edits / max(1, chars), 4), "n": len(rows), "bad_ge_0.3": len(bad), "items": rows}
        print(f"{label:<40} CER={report[label]['cer']:.3f}  n={len(rows)}  bad(CER>=0.3)={len(bad)}")
        for row in (bad if args.all_runs else rows):
            print(f"    {row['file']:<22} {row['cer']:.3f}  {row['hyp']}")
    out = args.tts_dir / args.out
    out.write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")


if __name__ == "__main__":
    main()
