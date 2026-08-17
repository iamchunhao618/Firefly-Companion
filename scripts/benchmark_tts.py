"""Measure GPT-SoVITS time to first audio (TTFA) for streaming modes."""

from __future__ import annotations

import argparse
import http.client
import json
import statistics
import time
from pathlib import Path
from urllib.parse import urlsplit


DEFAULT_TEXT = "你今天怎么这么晚才回来？我还以为你又忘记我了。"


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--url", default="http://127.0.0.1:9880/tts")
    parser.add_argument("--ref-audio", required=True)
    parser.add_argument("--prompt-text", default="")
    parser.add_argument("--prompt-lang", default="zh")
    parser.add_argument("--text", default=DEFAULT_TEXT)
    parser.add_argument("--text-lang", default="zh")
    parser.add_argument("--modes", type=int, nargs="+", default=[1, 2, 3])
    parser.add_argument("--runs", type=int, default=3)
    parser.add_argument("--warmup", type=int, default=1)
    parser.add_argument("--seed", type=int, default=12345)
    parser.add_argument(
        "--output",
        type=Path,
        default=Path("artifacts/benchmarks/gpt_sovits_ttfa.jsonl"),
    )
    return parser.parse_args()


def request_once(args: argparse.Namespace, mode: int) -> dict[str, object]:
    target = urlsplit(args.url)
    connection_type = (
        http.client.HTTPSConnection if target.scheme == "https" else http.client.HTTPConnection
    )
    connection = connection_type(target.hostname, target.port, timeout=180)
    path = target.path or "/tts"
    if target.query:
        path = f"{path}?{target.query}"

    payload = {
        "text": args.text,
        "text_lang": args.text_lang,
        "ref_audio_path": args.ref_audio,
        "prompt_text": args.prompt_text,
        "prompt_lang": args.prompt_lang,
        "text_split_method": "cut5",
        "batch_size": 1,
        "split_bucket": True,
        "parallel_infer": True,
        "media_type": "wav",
        "streaming_mode": mode,
        "seed": args.seed,
    }
    encoded = json.dumps(payload, ensure_ascii=False).encode("utf-8")

    started = time.perf_counter()
    connection.request(
        "POST",
        path,
        body=encoded,
        headers={"Content-Type": "application/json", "Content-Length": str(len(encoded))},
    )
    response = connection.getresponse()
    headers_at = time.perf_counter()

    first_chunk = response.read1(4096)
    first_audio_at = time.perf_counter()
    remainder_bytes = 0
    while chunk := response.read(64 * 1024):
        remainder_bytes += len(chunk)
    completed_at = time.perf_counter()
    connection.close()

    content_type = response.getheader("Content-Type", "")
    if response.status != 200:
        body = (first_chunk or b"")[:1000].decode("utf-8", errors="replace")
        raise RuntimeError(f"TTS returned HTTP {response.status}: {body}")
    if not first_chunk or "audio/" not in content_type.lower():
        body = (first_chunk or b"")[:1000].decode("utf-8", errors="replace")
        raise RuntimeError(f"No audio body received ({content_type!r}): {body}")

    return {
        "mode": mode,
        "headers_ms": round((headers_at - started) * 1000, 1),
        "ttfa_ms": round((first_audio_at - started) * 1000, 1),
        "total_ms": round((completed_at - started) * 1000, 1),
        "audio_bytes": len(first_chunk) + remainder_bytes,
        "content_type": content_type,
        "seed": args.seed,
    }


def summarize(rows: list[dict[str, object]]) -> dict[str, object]:
    result: dict[str, object] = {}
    for mode in sorted({int(row["mode"]) for row in rows}):
        mode_rows = [row for row in rows if row["mode"] == mode]
        ttfa_values = [float(row["ttfa_ms"]) for row in mode_rows]
        total_values = [float(row["total_ms"]) for row in mode_rows]
        result[str(mode)] = {
            "runs": len(mode_rows),
            "ttfa_median_ms": round(statistics.median(ttfa_values), 1),
            "ttfa_min_ms": round(min(ttfa_values), 1),
            "total_median_ms": round(statistics.median(total_values), 1),
        }
    return result


def main() -> None:
    args = parse_args()
    if any(mode not in (1, 2, 3) for mode in args.modes):
        raise SystemExit("--modes only accepts 1, 2, and 3")

    for _ in range(args.warmup):
        request_once(args, args.modes[-1])

    rows: list[dict[str, object]] = []
    for mode in args.modes:
        for run_number in range(1, args.runs + 1):
            row = request_once(args, mode)
            row["run"] = run_number
            row["timestamp"] = time.strftime("%Y-%m-%dT%H:%M:%S%z")
            rows.append(row)
            print(json.dumps(row, ensure_ascii=False), flush=True)

    args.output.parent.mkdir(parents=True, exist_ok=True)
    with args.output.open("w", encoding="utf-8") as output_file:
        for row in rows:
            output_file.write(json.dumps(row, ensure_ascii=False) + "\n")

    print(json.dumps({"summary": summarize(rows)}, ensure_ascii=False, indent=2))


if __name__ == "__main__":
    main()
