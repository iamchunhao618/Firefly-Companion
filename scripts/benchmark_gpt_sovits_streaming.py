"""Benchmark GPT-SoVITS' HTTP PCM streaming path with fixed Chinese texts."""

from __future__ import annotations

import argparse
import json
import statistics
import time
import urllib.request
from dataclasses import dataclass
from pathlib import Path


SAMPLES = {
    "short": "好呀，怎么突然想到问这个？",
    "medium": "其实我觉得这个想法挺有意思的，不过如果真的做起来，可能还要稍微考虑一下细节。",
    "long": (
        "如果今天没有必须赶完的事，我想和你一起慢慢安排时间。先找一个能看见阳光的地方坐一会儿，"
        "再聊聊最近让你在意的事。等天色暗下来，也许我们可以把那些还没决定的计划写下来，"
        "不用急着得到答案，至少现在我们是在一起想办法。"
    ),
}


@dataclass
class Result:
    headers_ms: float
    first_pcm_ms: float
    total_ms: float


def data_offset(header: bytes) -> int | None:
    if len(header) < 12 or header[:4] != b"RIFF" or header[8:12] != b"WAVE":
        return None
    offset = 12
    while offset + 8 <= len(header):
        chunk_id = header[offset : offset + 4]
        size = int.from_bytes(header[offset + 4 : offset + 8], "little")
        start = offset + 8
        if chunk_id == b"data":
            return start
        offset = start + size + (size & 1)
        if offset > 64 * 1024:
            return None
    return None


def run_once(args: argparse.Namespace, text: str) -> Result:
    payload = {
        "text": text,
        "text_lang": "zh",
        "ref_audio_path": str(args.reference_audio),
        "prompt_text": args.prompt_text,
        "prompt_lang": "zh",
        "text_split_method": "cut5",
        "batch_size": 1,
        "split_bucket": True,
        "parallel_infer": True,
        "media_type": "wav",
        "streaming_mode": 1,
        "seed": 12345,
    }
    request = urllib.request.Request(
        f"{args.url.rstrip('/')}/tts",
        data=json.dumps(payload, ensure_ascii=False).encode("utf-8"),
        headers={"Content-Type": "application/json"},
        method="POST",
    )
    started = time.perf_counter()
    with urllib.request.urlopen(request, timeout=args.timeout) as response:
        headers_ms = (time.perf_counter() - started) * 1000
        header = bytearray()
        received = 0
        pcm_start: int | None = None
        first_pcm_ms: float | None = None
        while chunk := response.read(16 * 1024):
            if pcm_start is None and len(header) < 64 * 1024:
                header.extend(chunk[: 64 * 1024 - len(header)])
                pcm_start = data_offset(header)
            if pcm_start is not None and received + len(chunk) > pcm_start and first_pcm_ms is None:
                first_pcm_ms = (time.perf_counter() - started) * 1000
            received += len(chunk)

    if first_pcm_ms is None:
        raise RuntimeError("response did not contain playable PCM")
    return Result(headers_ms, first_pcm_ms, (time.perf_counter() - started) * 1000)


def aggregate(values: list[float]) -> str:
    return (
        f"mean={statistics.fmean(values) / 1000:.3f}s  "
        f"median={statistics.median(values) / 1000:.3f}s  "
        f"min={min(values) / 1000:.3f}s  max={max(values) / 1000:.3f}s"
    )


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--url", default="http://127.0.0.1:9880")
    parser.add_argument(
        "--reference-audio",
        type=Path,
        default=Path(".runtime/GPT-SoVITS/samples/sample_1.wav"),
    )
    parser.add_argument(
        "--prompt-text",
        default="谢谢你，我们快去体验一下附近的游乐设施吧，目标就暂定为——用光所有代币！",
    )
    parser.add_argument("--runs", type=int, default=5)
    parser.add_argument("--sample", choices=tuple(SAMPLES), help="Benchmark only one fixed text.")
    parser.add_argument("--timeout", type=float, default=180)
    args = parser.parse_args()
    if args.runs < 1:
        raise SystemExit("--runs must be at least 1")
    args.reference_audio = args.reference_audio.resolve()
    if not args.reference_audio.is_file():
        raise SystemExit(f"reference audio not found: {args.reference_audio}")

    selected_samples = SAMPLES.items() if args.sample is None else [(args.sample, SAMPLES[args.sample])]
    for name, text in selected_samples:
        results = [run_once(args, text) for _ in range(args.runs)]
        print(f"[{name}] chars={len(text)} runs={args.runs}")
        print(f"  response headers: {aggregate([item.headers_ms for item in results])}")
        print(f"  first PCM:        {aggregate([item.first_pcm_ms for item in results])}")
        print(f"  full response:    {aggregate([item.total_ms for item in results])}")


if __name__ == "__main__":
    main()
