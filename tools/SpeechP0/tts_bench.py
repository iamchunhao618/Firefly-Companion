"""Same-machine TTS latency benchmark for the speech P0 comparison.

Backends share one measuring path so the numbers are comparable:
  gptsovits  GPT-SoVITS api_v2 /tts (the current Firefly backend)
  gsvlite    GSV-TTS-Lite API /tts (api_v2-compatible fields)
  bv2        vits-simple-api /voice/bert-vits2

Per request it records: response headers, first response byte, first playable
PCM (first byte after the WAV data header), total time, audio seconds and the
real-time factor. A background nvidia-smi poller records GPU memory used.
Generated audio is written as WAV for listening (Git-ignored artifacts dir).
"""

from __future__ import annotations

import argparse
import json
import statistics
import struct
import subprocess
import threading
import time
import urllib.parse
import urllib.request
from pathlib import Path

PROJECT_ROOT = Path(__file__).resolve().parents[2]

TEXTS = {
    "short": "好呀，怎么突然想到问这个？",
    "mixed": "今晚要不要一起开黑打 Minecraft？我先把 server 的 IP 发给你。",
    "happy": "哇，真的吗？太好了！我就知道你一定可以做到的！",
    "sad": "对不起……是我没注意到，你今天一定很累吧。",
    "long": (
        "如果今天没有必须赶完的事，我想和你一起慢慢安排时间。先找一个能看见阳光的地方坐一会儿，"
        "再聊聊最近让你在意的事。等天色暗下来，也许我们可以把那些还没决定的计划写下来，"
        "不用急着得到答案，至少现在我们是在一起想办法。"
    ),
}


def read_profile(character: str) -> dict[str, str]:
    path = PROJECT_ROOT / "config" / "characters" / character / "profile.yaml"
    values: dict[str, str] = {}
    for raw in path.read_text(encoding="utf-8").splitlines():
        if not raw or raw.lstrip().startswith("#") or raw[0].isspace() or ":" not in raw:
            continue
        key, value = raw.split(":", 1)
        values[key.strip()] = value.strip().strip('"').strip("'")
    return values


class GpuMonitor:
    """Polls total GPU memory used. WDDM laptops do not report per-process use."""

    def __init__(self, interval_ms: int = 100) -> None:
        self.interval_ms = interval_ms
        self.samples: list[int] = []
        self._proc: subprocess.Popen[str] | None = None
        self._thread: threading.Thread | None = None

    def start(self) -> None:
        try:
            self._proc = subprocess.Popen(
                ["nvidia-smi", "--query-gpu=memory.used", "--format=csv,noheader,nounits", f"-lms={self.interval_ms}"],
                stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, text=True,
            )
        except OSError:
            return
        self._thread = threading.Thread(target=self._read, daemon=True)
        self._thread.start()

    def _read(self) -> None:
        assert self._proc and self._proc.stdout
        for line in self._proc.stdout:
            try:
                self.samples.append(int(line.strip().split()[0]))
            except (ValueError, IndexError):
                pass

    def stop(self) -> None:
        if self._proc:
            self._proc.terminate()
            try:
                self._proc.wait(timeout=3)
            except subprocess.TimeoutExpired:
                self._proc.kill()

    @staticmethod
    def snapshot() -> int | None:
        try:
            out = subprocess.run(
                ["nvidia-smi", "--query-gpu=memory.used", "--format=csv,noheader,nounits"],
                capture_output=True, text=True, timeout=10,
            ).stdout
            return int(out.strip().splitlines()[0])
        except Exception:
            return None


class WavStream:
    """Incremental parser for one or more concatenated WAV blocks.

    GPT-SoVITS and GSV-TTS-Lite send one header with an unknown/zero data size
    followed by raw PCM. vits-simple-api may send one complete WAV per segment.
    """

    def __init__(self) -> None:
        self.buffer = bytearray()
        self.pcm = bytearray()
        self.fmt: tuple[int, int, int] | None = None  # rate, channels, bits
        self._remaining: int | None = None  # bytes left in the current data chunk; None = unbounded
        self._in_data = False
        self.mp3: bytearray | None = None  # vits-simple-api streams MP3 only

    def feed(self, data: bytes) -> int:
        """Returns the number of new PCM bytes (or MP3 bytes) produced by this call."""
        looks_mp3 = data[:3] == b"ID3" or (len(data) > 1 and data[0] == 0xFF and (data[1] & 0xE0) == 0xE0)
        # Decide only on the very first bytes: once a RIFF header was seen, a
        # header-only first chunk is followed by raw PCM that must not be
        # mistaken for MP3.
        if self.mp3 is not None or (self.fmt is None and not self._in_data and not self.buffer and looks_mp3):
            if self.mp3 is None:
                self.mp3 = bytearray()
            self.mp3.extend(data)
            return len(data)
        before = len(self.pcm)
        self.buffer.extend(data)
        while True:
            if self._in_data:
                if self._remaining is None:
                    self.pcm.extend(self.buffer)
                    self.buffer.clear()
                    break
                take = min(self._remaining, len(self.buffer))
                self.pcm.extend(self.buffer[:take])
                del self.buffer[:take]
                self._remaining -= take
                if self._remaining == 0:
                    self._in_data = False
                    continue
                break
            if not self._parse_header():
                break
        return len(self.pcm) - before

    def _parse_header(self) -> bool:
        b = self.buffer
        if len(b) < 12:
            return False
        if b[:4] != b"RIFF" or b[8:12] != b"WAVE":
            raise ValueError(f"unexpected stream bytes {bytes(b[:12])!r}")
        offset = 12
        while offset + 8 <= len(b):
            cid = bytes(b[offset:offset + 4])
            size = struct.unpack_from("<I", b, offset + 4)[0]
            start = offset + 8
            if cid == b"fmt ":
                if start + 16 > len(b):
                    return False
                _, channels, rate, _, _, bits = struct.unpack_from("<HHIIHH", b, start)
                self.fmt = (rate, channels, bits)
            elif cid == b"data":
                del b[:start]
                self._in_data = True
                self._remaining = None if size in (0, 0xFFFFFFFF) else size
                return True
            nxt = start + size + (size & 1)
            if nxt > len(b):
                return False
            offset = nxt
        return False

    def seconds(self) -> float:
        if self.mp3 is not None:
            try:
                import io
                import av
                with av.open(io.BytesIO(bytes(self.mp3))) as container:
                    stream = container.streams.audio[0]
                    samples = sum(frame.samples for frame in container.decode(stream))
                    return samples / stream.rate
            except Exception:
                return 0.0
        if not self.fmt:
            return 0.0
        rate, channels, bits = self.fmt
        return len(self.pcm) / (rate * channels * bits / 8)

    def write(self, path: Path) -> None:
        if self.mp3 is not None:
            path.with_suffix(".mp3").write_bytes(bytes(self.mp3))
            return
        if not self.fmt:
            return
        rate, channels, bits = self.fmt
        block = channels * bits // 8
        header = b"RIFF" + struct.pack("<I", 36 + len(self.pcm)) + b"WAVE"
        header += b"fmt " + struct.pack("<IHHIIHH", 16, 1, channels, rate, rate * block, block, bits)
        header += b"data" + struct.pack("<I", len(self.pcm))
        path.write_bytes(header + bytes(self.pcm))


def build_request(args: argparse.Namespace, text: str) -> urllib.request.Request:
    if args.backend in ("gptsovits", "gsvlite"):
        payload = {
            "text": text,
            "text_lang": "zh",
            "ref_audio_path": args.ref_audio,
            "prompt_text": "" if args.ref_free else args.prompt_text,
            "prompt_lang": args.prompt_lang,
            "text_split_method": "cut5",
            "batch_size": 1,
            "split_bucket": True,
            "parallel_infer": True,
            "media_type": "wav",
            "streaming_mode": args.streaming_mode,
            "seed": args.seed,
        }
        if args.gpt_model:
            payload["gpt_model"] = args.gpt_model
        if args.sovits_model:
            payload["sovits_model"] = args.sovits_model
        if args.extra:
            payload.update(json.loads(args.extra))
        return urllib.request.Request(
            args.url.rstrip("/") + "/tts",
            data=json.dumps(payload, ensure_ascii=False).encode("utf-8"),
            headers={"Content-Type": "application/json"},
            method="POST",
        )
    # vits-simple-api Bert-VITS2
    fields = {
        "id": str(args.speaker_id),
        "text": text,
        "format": "wav",
        "lang": args.lang,
    }
    # vits-simple-api parses this with bool(str), so any non-empty value (even
    # "false") enables streaming and forces MP3. Omit it for WAV.
    if args.streaming_mode:
        fields["streaming"] = "true"
    if args.segment_size:
        fields["segment_size"] = str(args.segment_size)
    if args.extra:
        fields.update({k: str(v) for k, v in json.loads(args.extra).items()})
    return urllib.request.Request(
        args.url.rstrip("/") + "/voice/bert-vits2",
        data=urllib.parse.urlencode(fields).encode("utf-8"),
        headers={"Content-Type": "application/x-www-form-urlencoded"},
        method="POST",
    )


def run_once(args: argparse.Namespace, name: str, text: str) -> tuple[dict, WavStream]:
    request = build_request(args, text)
    stream = WavStream()
    started = time.perf_counter()
    with urllib.request.urlopen(request, timeout=args.timeout) as response:
        headers_ms = (time.perf_counter() - started) * 1000
        content_type = response.headers.get("Content-Type", "")
        first_byte_ms = first_pcm_ms = None
        while True:
            chunk = response.read1(16384) if hasattr(response, "read1") else response.read(16384)
            if not chunk:
                break
            now = (time.perf_counter() - started) * 1000
            if first_byte_ms is None:
                first_byte_ms = now
            if stream.feed(chunk) and first_pcm_ms is None:
                first_pcm_ms = now
    total_ms = (time.perf_counter() - started) * 1000
    audio_s = stream.seconds()
    row = {
        "text_id": name,
        "chars": len(text),
        "content_type": content_type,
        "headers_ms": round(headers_ms, 1),
        "first_byte_ms": round(first_byte_ms or 0, 1),
        "first_pcm_ms": round(first_pcm_ms or 0, 1),
        "total_ms": round(total_ms, 1),
        "audio_s": round(audio_s, 3),
        "rtf": round(total_ms / 1000 / audio_s, 3) if audio_s else None,
        "sample_rate": stream.fmt[0] if stream.fmt else None,
        "format": "mp3" if stream.mp3 is not None else "wav",
    }
    return row, stream


def pct(values: list[float], p: float) -> float | None:
    if not values:
        return None
    s = sorted(values)
    k = (len(s) - 1) * p / 100
    lo, hi = int(k), min(int(k) + 1, len(s) - 1)
    return round(s[lo] + (s[hi] - s[lo]) * (k - lo), 3)


def summarize(rows: list[dict]) -> dict:
    out = {}
    for key in ("first_pcm_ms", "total_ms", "rtf"):
        vals = [r[key] for r in rows if r.get(key) is not None]
        out[key] = {"n": len(vals), "p50": pct(vals, 50), "p90": pct(vals, 90), "max": max(vals) if vals else None}
    return out


def main() -> None:
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("--backend", choices=["gptsovits", "gsvlite", "bv2"], required=True)
    p.add_argument("--url", required=True)
    p.add_argument("--label", required=True)
    p.add_argument("--character", choices=["firefly", "march7"], help="Take ref audio/prompt from the Character Profile.")
    p.add_argument("--ref-audio")
    p.add_argument("--prompt-text", default="")
    p.add_argument("--prompt-lang", default="zh")
    p.add_argument("--ref-free", action="store_true")
    p.add_argument("--no-ref-free", action="store_true", help="Send prompt_text even if the profile is ref-free.")
    p.add_argument("--seed", type=int, default=12345)
    p.add_argument("--streaming-mode", type=int, default=1)
    p.add_argument("--gpt-model")
    p.add_argument("--sovits-model")
    p.add_argument("--speaker-id", type=int)
    p.add_argument("--lang", default="zh")
    p.add_argument("--segment-size", type=int)
    p.add_argument("--extra", help="JSON object merged into the request fields.")
    p.add_argument("--texts", default=",".join(TEXTS))
    p.add_argument("--runs", type=int, default=5)
    p.add_argument("--warmup", type=int, default=1)
    p.add_argument("--cold", action="store_true", help="Record the very first request separately as cold.")
    p.add_argument("--timeout", type=float, default=180)
    p.add_argument("--save-all", action="store_true", help="Also save every warm run as <text>-warm-NN.wav.")
    p.add_argument("--out-dir", default=str(PROJECT_ROOT / "artifacts" / "speech-p0" / "tts"))
    args = p.parse_args()

    if args.character:
        prof = read_profile(args.character)
        args.ref_audio = args.ref_audio or str((PROJECT_ROOT / prof["gpt_sovits_ref_audio"]).resolve())
        args.prompt_text = args.prompt_text or prof["gpt_sovits_prompt_text"]
        args.prompt_lang = prof.get("gpt_sovits_prompt_lang", "zh")
        if prof.get("gpt_sovits_ref_free", "false").lower() == "true" and not args.no_ref_free:
            args.ref_free = True

    out_dir = Path(args.out_dir) / args.label
    out_dir.mkdir(parents=True, exist_ok=True)
    texts = [(t, TEXTS[t]) for t in args.texts.split(",")]

    gpu_before = GpuMonitor.snapshot()
    monitor = GpuMonitor()
    monitor.start()
    rows: list[dict] = []
    log = (out_dir / "runs.jsonl").open("w", encoding="utf-8")

    def record(row: dict, phase: str, stream: WavStream, idx: int) -> None:
        row.update({"phase": phase, "label": args.label, "backend": args.backend})
        rows.append(row)
        log.write(json.dumps(row, ensure_ascii=False) + "\n")
        log.flush()
        print(json.dumps(row, ensure_ascii=False), flush=True)
        if phase != "warmup" and idx == 0:
            stream.write(out_dir / f"{row['text_id']}-{phase}.wav")
        if args.save_all and phase == "warm":
            stream.write(out_dir / f"{row['text_id']}-warm-{idx:02d}.wav")

    if args.cold:
        name, text = texts[0]
        row, stream = run_once(args, name, text)
        record(row, "cold", stream, 0)
    for name, text in texts:
        for _ in range(args.warmup):
            row, stream = run_once(args, name, text)
            record(row, "warmup", stream, 1)
        for i in range(args.runs):
            row, stream = run_once(args, name, text)
            record(row, "warm", stream, i)
    log.close()
    monitor.stop()

    warm = [r for r in rows if r["phase"] == "warm"]
    summary = {
        "label": args.label,
        "backend": args.backend,
        "url": args.url,
        "character": args.character,
        "speaker_id": args.speaker_id,
        "streaming_mode": args.streaming_mode,
        "runs_per_text": args.runs,
        "warmup_per_text": args.warmup,
        "cold": next(({k: r[k] for k in ("text_id", "first_pcm_ms", "total_ms", "rtf")} for r in rows if r["phase"] == "cold"), None),
        "warm_all": summarize(warm),
        "warm_by_text": {t: summarize([r for r in warm if r["text_id"] == t]) for t, _ in texts},
        "gpu_mem_used_mb_before": gpu_before,
        "gpu_mem_used_mb_peak": max(monitor.samples) if monitor.samples else None,
        "sample_rate": next((r["sample_rate"] for r in rows if r.get("sample_rate")), None),
    }
    (out_dir / "summary.json").write_text(json.dumps(summary, ensure_ascii=False, indent=2), encoding="utf-8")
    print(json.dumps(summary, ensure_ascii=False, indent=2))


if __name__ == "__main__":
    main()
