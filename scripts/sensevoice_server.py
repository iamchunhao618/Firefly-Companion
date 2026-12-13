"""SenseVoiceSmall (sherpa-onnx, CPU) behind the same loopback HTTP protocol as
scripts/whisper_server.py, so Firefly's WhisperClient can use it by changing
WHISPER_URL only.

GET  /health      -> {"status": "ok", "device": "cpu", "compute_type": "int8"}
POST /transcribe  (audio/wav body, optional X-Whisper-Language header)
                  -> {"text", "language", "duration", "device", "compute_type", "decode_ms"}

Audio is decoded in memory and never written to disk.
"""

from __future__ import annotations

import argparse
import io
import json
import threading
import time
import wave
from http import HTTPStatus
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

import numpy as np
import sherpa_onnx

MAX_AUDIO_BYTES = 24 * 1024 * 1024


def decode_wav(data: bytes) -> tuple[np.ndarray, int]:
    with wave.open(io.BytesIO(data), "rb") as wav:
        channels, width, rate = wav.getnchannels(), wav.getsampwidth(), wav.getframerate()
        frames = wav.readframes(wav.getnframes())
    if width != 2:
        raise ValueError("only 16-bit PCM WAV is supported")
    samples = np.frombuffer(frames, dtype="<i2").astype(np.float32) / 32768.0
    if channels > 1:
        samples = samples.reshape(-1, channels).mean(axis=1)
    return samples, rate


class SenseVoiceService:
    def __init__(self, model_dir: Path, threads: int, language: str, use_itn: bool) -> None:
        started = time.perf_counter()
        self.recognizer = sherpa_onnx.OfflineRecognizer.from_sense_voice(
            model=str(model_dir / "model.int8.onnx"),
            tokens=str(model_dir / "tokens.txt"),
            num_threads=threads,
            language=language,
            use_itn=use_itn,
            provider="cpu",
        )
        self.lock = threading.Lock()
        print(f"SenseVoice ready in {(time.perf_counter() - started):.2f}s threads={threads} language={language} itn={use_itn}", flush=True)

    def transcribe(self, wav_bytes: bytes) -> dict:
        samples, rate = decode_wav(wav_bytes)
        with self.lock:
            started = time.perf_counter()
            stream = self.recognizer.create_stream()
            stream.accept_waveform(rate, samples)
            self.recognizer.decode_stream(stream)
            decode_ms = (time.perf_counter() - started) * 1000
        result = stream.result
        return {
            "text": result.text.strip(),
            "language": (getattr(result, "lang", "") or "").strip("<|>") or None,
            "emotion": (getattr(result, "emotion", "") or "").strip("<|>") or None,
            "event": (getattr(result, "event", "") or "").strip("<|>") or None,
            "duration": round(len(samples) / rate, 3),
            "device": "cpu",
            "compute_type": "int8",
            "decode_ms": round(decode_ms, 1),
        }


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"
    service: SenseVoiceService

    def do_GET(self) -> None:  # noqa: N802
        if self.path == "/health":
            self._respond(HTTPStatus.OK, {"status": "ok", "device": "cpu", "compute_type": "int8"})
        else:
            self._respond(HTTPStatus.NOT_FOUND, {"error": "not found"})

    def do_POST(self) -> None:  # noqa: N802
        if self.path != "/transcribe":
            self._respond(HTTPStatus.NOT_FOUND, {"error": "not found"})
            return
        length = int(self.headers.get("Content-Length", "0") or 0)
        ctype = self.headers.get("Content-Type", "").split(";", 1)[0].strip().lower()
        if length <= 44 or length > MAX_AUDIO_BYTES:
            self._respond(HTTPStatus.REQUEST_ENTITY_TOO_LARGE, {"error": "invalid audio size"})
            return
        if ctype not in {"audio/wav", "audio/x-wav"}:
            self._respond(HTTPStatus.UNSUPPORTED_MEDIA_TYPE, {"error": "expected audio/wav"})
            return
        try:
            self._respond(HTTPStatus.OK, self.service.transcribe(self.rfile.read(length)))
        except Exception as error:  # do not echo audio or stack traces
            print(f"SenseVoice transcription failed: {error}", flush=True)
            self._respond(HTTPStatus.INTERNAL_SERVER_ERROR, {"error": "transcription failed"})

    def log_message(self, format: str, *args: object) -> None:
        print(f"[sensevoice] {format % args}", flush=True)

    def _respond(self, status: HTTPStatus, value: dict) -> None:
        body = json.dumps(value, ensure_ascii=False).encode("utf-8")
        self.send_response(status)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)


def main() -> None:
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("--host", default="127.0.0.1")
    p.add_argument("--port", type=int, default=10310)
    p.add_argument("--model-dir", type=Path, required=True)
    p.add_argument("--threads", type=int, default=4)
    p.add_argument("--language", default="auto", help="auto, zh, en, ja, ko, yue")
    p.add_argument("--no-itn", action="store_true")
    args = p.parse_args()
    if args.host not in {"127.0.0.1", "localhost", "::1"}:
        raise ValueError("SenseVoice must bind only to a loopback address.")
    Handler.service = SenseVoiceService(args.model_dir, args.threads, args.language, not args.no_itn)
    server = ThreadingHTTPServer((args.host, args.port), Handler)
    print(f"SenseVoice listening on http://{args.host}:{args.port}", flush=True)
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        pass
    finally:
        server.server_close()


if __name__ == "__main__":
    main()
