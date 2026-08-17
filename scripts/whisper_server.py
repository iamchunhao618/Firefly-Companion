"""Local faster-whisper HTTP service used by Firefly's push-to-talk input.

The server accepts one WAV request at a time on loopback only. Incoming audio is
written to a temporary file solely because PyAV needs a seekable input; it is
removed immediately after transcription and is never sent to an LLM provider.
"""

from __future__ import annotations

import argparse
import json
import os
import tempfile
from http import HTTPStatus
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from typing import Any

from faster_whisper import WhisperModel


MAX_AUDIO_BYTES = 24 * 1024 * 1024


class WhisperService:
    def __init__(
        self,
        model_name: str,
        device: str,
        compute_type: str,
        download_root: Path,
        vad_filter: bool,
    ) -> None:
        self.vad_filter = vad_filter
        self.model, self.device, self.compute_type = self._load_model(
            model_name, device, compute_type, download_root
        )

    @staticmethod
    def _load_model(
        model_name: str, device: str, compute_type: str, download_root: Path
    ) -> tuple[WhisperModel, str, str]:
        attempts: list[tuple[str, str]]
        if device == "auto":
            attempts = [("cuda", "float16"), ("cpu", "int8")]
        elif device == "cuda":
            attempts = [("cuda", "float16" if compute_type == "auto" else compute_type)]
        else:
            attempts = [("cpu", "int8" if compute_type == "auto" else compute_type)]

        errors: list[str] = []
        for selected_device, selected_compute_type in attempts:
            try:
                print(
                    f"Loading faster-whisper model={model_name!r} "
                    f"device={selected_device} compute_type={selected_compute_type}",
                    flush=True,
                )
                model = WhisperModel(
                    model_name,
                    device=selected_device,
                    compute_type=selected_compute_type,
                    download_root=str(download_root),
                )
                print(
                    f"Whisper ready on {selected_device}/{selected_compute_type}", flush=True
                )
                return model, selected_device, selected_compute_type
            except Exception as error:  # CUDA libraries commonly fail only at model load.
                errors.append(f"{selected_device}/{selected_compute_type}: {error}")
                print(f"Whisper load failed: {errors[-1]}", flush=True)

        raise RuntimeError("; ".join(errors))

    def transcribe(self, wav: bytes, language: str | None) -> dict[str, Any]:
        temporary_path: str | None = None
        try:
            with tempfile.NamedTemporaryFile(suffix=".wav", delete=False) as temporary:
                temporary.write(wav)
                temporary_path = temporary.name

            segments, info = self.model.transcribe(
                temporary_path,
                language=language or None,
                beam_size=5,
                vad_filter=self.vad_filter,
                vad_parameters={"min_silence_duration_ms": 350} if self.vad_filter else None,
                condition_on_previous_text=False,
                word_timestamps=False,
            )
            text = "".join(segment.text for segment in segments).strip()
            return {
                "text": text,
                "language": getattr(info, "language", None),
                "duration": getattr(info, "duration", None),
                "device": self.device,
                "compute_type": self.compute_type,
            }
        finally:
            if temporary_path:
                try:
                    os.remove(temporary_path)
                except FileNotFoundError:
                    pass


class WhisperRequestHandler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"
    service: WhisperService

    def do_GET(self) -> None:  # noqa: N802
        if self.path == "/health":
            self._respond(
                HTTPStatus.OK,
                {
                    "status": "ok",
                    "device": self.service.device,
                    "compute_type": self.service.compute_type,
                },
            )
            return
        self._respond(HTTPStatus.NOT_FOUND, {"error": "not found"})

    def do_POST(self) -> None:  # noqa: N802
        if self.path != "/transcribe":
            self._respond(HTTPStatus.NOT_FOUND, {"error": "not found"})
            return

        try:
            content_length = int(self.headers.get("Content-Length", "0"))
        except ValueError:
            content_length = 0
        content_type = self.headers.get("Content-Type", "").split(";", 1)[0].strip().lower()
        if content_length <= 44 or content_length > MAX_AUDIO_BYTES:
            self._respond(HTTPStatus.REQUEST_ENTITY_TOO_LARGE, {"error": "invalid audio size"})
            return
        if content_type not in {"audio/wav", "audio/x-wav"}:
            self._respond(HTTPStatus.UNSUPPORTED_MEDIA_TYPE, {"error": "expected audio/wav"})
            return

        try:
            wav = self.rfile.read(content_length)
            language = self.headers.get("X-Whisper-Language", "").strip()
            self._respond(HTTPStatus.OK, self.service.transcribe(wav, language))
        except Exception as error:
            # Do not echo audio or a stack trace to the desktop client.
            print(f"Whisper transcription failed: {error}", flush=True)
            self._respond(HTTPStatus.INTERNAL_SERVER_ERROR, {"error": "transcription failed"})

    def log_message(self, format: str, *args: object) -> None:
        print(f"[whisper] {format % args}", flush=True)

    def _respond(self, status: HTTPStatus, value: dict[str, Any]) -> None:
        body = json.dumps(value, ensure_ascii=False).encode("utf-8")
        self.send_response(status)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--host", default="127.0.0.1")
    parser.add_argument("--port", type=int, default=10300)
    parser.add_argument("--model", default="small")
    parser.add_argument("--device", choices=["auto", "cuda", "cpu"], default="auto")
    parser.add_argument("--compute-type", default="auto")
    parser.add_argument("--download-root", type=Path, default=Path(".runtime/whisper-models"))
    parser.add_argument("--vad-filter", action="store_true")
    return parser.parse_args()


def main() -> None:
    args = parse_args()
    if args.host not in {"127.0.0.1", "localhost", "::1"}:
        raise ValueError("Whisper must bind only to a loopback address.")
    args.download_root.mkdir(parents=True, exist_ok=True)
    WhisperRequestHandler.service = WhisperService(
        args.model,
        args.device,
        args.compute_type,
        args.download_root,
        args.vad_filter,
    )
    server = ThreadingHTTPServer((args.host, args.port), WhisperRequestHandler)
    print(f"Whisper listening on http://{args.host}:{args.port}", flush=True)
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        pass
    finally:
        server.server_close()


if __name__ == "__main__":
    main()
