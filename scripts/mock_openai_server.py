"""Tiny local OpenAI-compatible SSE server for Phase 1 smoke tests only."""

from __future__ import annotations

import argparse
import json
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def do_GET(self) -> None:  # noqa: N802
        if self.path == "/health":
            self._json_response(200, {"status": "ok"})
            return
        self._json_response(404, {"error": "not found"})

    def do_POST(self) -> None:  # noqa: N802
        if not self.path.endswith("/chat/completions"):
            self._json_response(404, {"error": "not found"})
            return

        length = int(self.headers.get("Content-Length", "0"))
        request = json.loads(self.rfile.read(length) or b"{}")
        messages = request.get("messages", [])
        user_turns = sum(message.get("role") == "user" for message in messages)
        last_user = next(
            (message.get("content", "") for message in reversed(messages) if message.get("role") == "user"),
            "",
        )
        all_context = "\n".join(str(message.get("content", "")) for message in messages)
        if "你还记得我最近在做什么项目" in last_user and "STM 压电马达项目" in all_context:
            reply = "记得，你最近正在做一个 STM 压电马达项目。"
        elif "你还记得我最近在做什么项目" in last_user:
            reply = "我还没有可靠的长期记忆可以确认这个项目。"
        else:
            reply = (
                "你来啦。Phase 1 的文字、流式回答、流萤语音和嘴型已经接通了。"
                f"这是当前会话里的第 {user_turns} 次提问。"
            )

        self.send_response(200)
        self.send_header("Content-Type", "text/event-stream; charset=utf-8")
        self.send_header("Cache-Control", "no-cache")
        self.send_header("Connection", "close")
        self.end_headers()
        for token in reply:
            row = {
                "choices": [{"delta": {"content": token}, "index": 0}],
                "model": request.get("model", "phase1-mock"),
            }
            payload = f"data: {json.dumps(row, ensure_ascii=False)}\n\n".encode()
            self.wfile.write(payload)
            self.wfile.flush()
            time.sleep(0.025)
        self.wfile.write(b"data: [DONE]\n\n")
        self.wfile.flush()
        self.close_connection = True

    def log_message(self, format: str, *args: object) -> None:
        print(f"[mock-llm] {format % args}", flush=True)

    def _json_response(self, status: int, value: object) -> None:
        body = json.dumps(value).encode()
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--host", default="127.0.0.1")
    parser.add_argument("--port", type=int, default=8001)
    args = parser.parse_args()
    server = ThreadingHTTPServer((args.host, args.port), Handler)
    print(f"Mock OpenAI server listening on http://{args.host}:{args.port}", flush=True)
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        pass
    finally:
        server.server_close()


if __name__ == "__main__":
    main()
