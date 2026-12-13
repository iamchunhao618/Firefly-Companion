"""Cancellation behaviour: does a server stop generating when the client drops
the stream (what Firefly's "skip speech" does by cancelling its HttpClient)?

For each trial: start the long text, read until first PCM, close the socket,
then immediately send the short text and time its first PCM. A server that
keeps generating the abandoned request blocks the next one behind it.
"""

from __future__ import annotations

import argparse
import http.client
import json
import statistics
import sys
import time
import urllib.parse
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import tts_bench  # noqa: E402


def payload(args: argparse.Namespace, text: str) -> bytes:
    body = {
        "text": text, "text_lang": "zh", "ref_audio_path": args.ref_audio,
        "prompt_text": args.prompt_text, "prompt_lang": "zh", "text_split_method": "cut5",
        "batch_size": 1, "split_bucket": True, "parallel_infer": True, "media_type": "wav",
        "streaming_mode": 1, "seed": 12345,
    }
    return json.dumps(body, ensure_ascii=False).encode("utf-8")


def start_and_abort(host: str, port: int, body: bytes) -> float:
    conn = http.client.HTTPConnection(host, port, timeout=120)
    started = time.perf_counter()
    conn.request("POST", "/tts", body=body, headers={"Content-Type": "application/json"})
    resp = conn.getresponse()
    stream = tts_bench.WavStream()
    while True:
        chunk = resp.read1(16384)
        if not chunk or stream.feed(chunk):
            break
    first = (time.perf_counter() - started) * 1000
    conn.sock.close()  # abrupt client-side cancel, like HttpClient cancellation
    conn.close()
    return first


def first_pcm(host: str, port: int, body: bytes) -> tuple[float, float]:
    conn = http.client.HTTPConnection(host, port, timeout=300)
    started = time.perf_counter()
    conn.request("POST", "/tts", body=body, headers={"Content-Type": "application/json"})
    resp = conn.getresponse()
    stream = tts_bench.WavStream()
    first = None
    while True:
        chunk = resp.read1(16384)
        if not chunk:
            break
        if stream.feed(chunk) and first is None:
            first = (time.perf_counter() - started) * 1000
    conn.close()
    return first or 0.0, (time.perf_counter() - started) * 1000


def main() -> None:
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("--url", required=True)
    p.add_argument("--label", required=True)
    p.add_argument("--character", default="firefly")
    p.add_argument("--trials", type=int, default=5)
    args = p.parse_args()
    prof = tts_bench.read_profile(args.character)
    args.ref_audio = str((tts_bench.PROJECT_ROOT / prof["gpt_sovits_ref_audio"]).resolve())
    args.prompt_text = prof["gpt_sovits_prompt_text"]
    u = urllib.parse.urlparse(args.url)
    long_body, short_body = payload(args, tts_bench.TEXTS["long"]), payload(args, tts_bench.TEXTS["short"])

    baseline = [first_pcm(u.hostname, u.port, short_body)[0] for _ in range(args.trials)]
    after_cancel = []
    for _ in range(args.trials):
        start_and_abort(u.hostname, u.port, long_body)
        after_cancel.append(first_pcm(u.hostname, u.port, short_body)[0])
        time.sleep(2)
    summary = {
        "label": args.label,
        "short_first_pcm_ms_median_idle": round(statistics.median(baseline), 1),
        "short_first_pcm_ms_median_right_after_cancel": round(statistics.median(after_cancel), 1),
        "after_cancel_all": [round(x, 1) for x in after_cancel],
        "interpretation": "near-idle value => server stopped the abandoned stream; much larger => it kept generating",
    }
    out = tts_bench.PROJECT_ROOT / "artifacts" / "speech-p0" / "cancel" / args.label
    out.mkdir(parents=True, exist_ok=True)
    (out / "summary.json").write_text(json.dumps(summary, ensure_ascii=False, indent=2), encoding="utf-8")
    print(json.dumps(summary, ensure_ascii=False, indent=2))


if __name__ == "__main__":
    main()
