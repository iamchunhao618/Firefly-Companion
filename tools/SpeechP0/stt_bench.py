"""Same-machine STT comparison over the shared /transcribe HTTP protocol.

Both engines are measured exactly like Firefly's WhisperClient uses them: the
whole 16 kHz mono WAV is POSTed after recording ends, so the request time here
is "recording end -> final text" minus the app's own few milliseconds.

Records per utterance: hypothesis, CER (after simplified-Chinese, Arabic-digit
and punctuation normalization), keyword hits, latency, and the server
process's CPU use during the request.
"""

from __future__ import annotations

import argparse
import http.client
import json
import re
import time
import unicodedata
import urllib.parse
from pathlib import Path

import psutil

try:
    import zhconv
except ImportError:  # optional
    zhconv = None
try:
    import cn2an
except ImportError:  # optional
    cn2an = None


def find_server(port: int) -> psutil.Process | None:
    for conn in psutil.net_connections(kind="tcp"):
        if conn.status == psutil.CONN_LISTEN and conn.laddr and conn.laddr.port == port and conn.pid:
            return psutil.Process(conn.pid)
    return None


def normalize(text: str) -> str:
    text = unicodedata.normalize("NFKC", text)
    if zhconv:
        text = zhconv.convert(text, "zh-cn")
    if cn2an:
        try:
            text = cn2an.transform(text, "an2cn")
        except Exception:
            pass
    text = text.lower()
    return re.sub(r"[\W_]+", "", text)


def edit_distance(a: str, b: str) -> int:
    prev = list(range(len(b) + 1))
    for i, ca in enumerate(a, 1):
        cur = [i]
        for j, cb in enumerate(b, 1):
            cur.append(min(prev[j] + 1, cur[j - 1] + 1, prev[j - 1] + (ca != cb)))
        prev = cur
    return prev[-1]


class KeepAliveClient:
    """One persistent HTTP/1.1 connection, like Firefly's pooled HttpClient."""

    def __init__(self, url: str, timeout: float) -> None:
        parsed = urllib.parse.urlparse(url)
        self.host, self.port, self.timeout = parsed.hostname, parsed.port, timeout
        self.conn: http.client.HTTPConnection | None = None

    def transcribe(self, wav: bytes, language: str) -> tuple[dict, float]:
        if self.conn is None:
            self.conn = http.client.HTTPConnection(self.host, self.port, timeout=self.timeout)
        started = time.perf_counter()
        try:
            self.conn.request("POST", "/transcribe", body=wav,
                              headers={"Content-Type": "audio/wav", "X-Whisper-Language": language})
            resp = self.conn.getresponse()
            data = resp.read()
        except Exception:
            self.conn.close()
            self.conn = None
            raise
        if resp.status != 200:
            raise RuntimeError(f"HTTP {resp.status}: {data[:200]!r}")
        return json.loads(data.decode("utf-8")), (time.perf_counter() - started) * 1000


def pct(values: list[float], p: float) -> float | None:
    if not values:
        return None
    s = sorted(values)
    k = (len(s) - 1) * p / 100
    lo, hi = int(k), min(int(k) + 1, len(s) - 1)
    return round(s[lo] + (s[hi] - s[lo]) * (k - lo), 1)


def main() -> None:
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("--url", required=True)
    p.add_argument("--label", required=True)
    p.add_argument("--corpus", type=Path, required=True, help="manifest.jsonl from make_stt_corpus.py")
    p.add_argument("--language", default="zh")
    p.add_argument("--repeats", type=int, default=1)
    p.add_argument("--cold", action="store_true", help="Send the first utterance once first and record it as cold.")
    p.add_argument("--timeout", type=float, default=120)
    p.add_argument("--out-dir", type=Path, required=True)
    args = p.parse_args()

    rows_in = [json.loads(l) for l in args.corpus.read_text(encoding="utf-8").splitlines() if l.strip()]
    port = int(args.url.rsplit(":", 1)[1].split("/")[0])
    server = find_server(port)
    ncpu = psutil.cpu_count(logical=True)
    out_dir = args.out_dir / args.label
    out_dir.mkdir(parents=True, exist_ok=True)
    log = (out_dir / "runs.jsonl").open("w", encoding="utf-8")
    results = []

    errors: list[dict] = []
    client = KeepAliveClient(args.url, args.timeout)

    def run(item: dict, phase: str) -> dict | None:
        wav = (args.corpus.parent / item["wav"]).read_bytes()
        for attempt in (1, 2):
            cpu0 = server.cpu_times() if server else None
            try:
                body, ms = client.transcribe(wav, args.language)
                break
            except Exception as exc:  # record, retry once, never abort the whole run
                err = {"id": item["id"], "phase": phase, "attempt": attempt, "error": f"{type(exc).__name__}: {exc}"}
                errors.append(err)
                log.write(json.dumps(err, ensure_ascii=False) + "\n")
                print(f"{item['id']:<28} ERROR attempt {attempt}: {err['error']}", flush=True)
        else:
            return None
        cpu1 = server.cpu_times() if server else None
        cpu_s = (cpu1.user + cpu1.system - cpu0.user - cpu0.system) if server else None
        ref, hyp = normalize(item["text"]), normalize(body.get("text", ""))
        dist = edit_distance(ref, hyp)
        raw_hyp = body.get("text", "")
        kw_hits = [k for k in item.get("keywords", []) if normalize(k) in hyp]
        row = {
            "id": item["id"], "kind": item["kind"], "voice": item["voice"], "phase": phase,
            "audio_s": round(len(wav) / 32000, 2),
            "latency_ms": round(ms, 1),
            "server_cpu_s": round(cpu_s, 3) if cpu_s is not None else None,
            "server_cpu_pct_of_machine": round(cpu_s / (ms / 1000) / ncpu * 100, 1) if cpu_s is not None and ms else None,
            "server_cpu_cores_busy": round(cpu_s / (ms / 1000), 2) if cpu_s is not None and ms else None,
            "ref": item["text"], "hyp": raw_hyp,
            "edits": dist, "ref_chars": len(ref), "cer": round(dist / max(1, len(ref)), 4),
            "keywords": item.get("keywords", []), "keyword_hits": kw_hits,
            "server_device": body.get("device"), "server_compute": body.get("compute_type"),
            "server_decode_ms": body.get("decode_ms"),
        }
        log.write(json.dumps(row, ensure_ascii=False) + "\n")
        log.flush()
        print(f"{row['id']:<28} {row['latency_ms']:>8.1f} ms  cer={row['cer']:.3f}  {raw_hyp}", flush=True)
        return row

    if args.cold:
        results.append(run(rows_in[0], "cold"))
    for _ in range(args.repeats):
        for item in rows_in:
            results.append(run(item, "warm"))
    results = [r for r in results if r is not None]
    log.close()

    warm = [r for r in results if r["phase"] == "warm"]

    def agg(rows: list[dict]) -> dict:
        lat = [r["latency_ms"] for r in rows]
        edits = sum(r["edits"] for r in rows)
        chars = sum(r["ref_chars"] for r in rows)
        kws = sum(len(r["keywords"]) for r in rows)
        hits = sum(len(r["keyword_hits"]) for r in rows)
        cpu = [r["server_cpu_cores_busy"] for r in rows if r["server_cpu_cores_busy"] is not None]
        return {
            "n": len(rows),
            "cer": round(edits / max(1, chars), 4),
            "keyword_recall": round(hits / kws, 3) if kws else None,
            "latency_ms": {"p50": pct(lat, 50), "p90": pct(lat, 90), "max": max(lat) if lat else None},
            "server_cores_busy_p50": pct(cpu, 50),
        }

    summary = {
        "label": args.label, "url": args.url, "language": args.language, "logical_cpus": ncpu,
        "server_pid": server.pid if server else None,
        "cold": next(({k: r[k] for k in ("id", "latency_ms")} for r in results if r["phase"] == "cold"), None),
        "warm_all": agg(warm),
        "by_kind": {k: agg([r for r in warm if r["kind"] == k]) for k in sorted({r["kind"] for r in warm})},
        "by_group": {g: agg([r for r in warm if r["id"].split("-")[1].rstrip("0123456789") == g])
                     for g in ("name", "game", "mix", "short", "long") if any(r["id"].split("-")[1].rstrip("0123456789") == g for r in warm)},
        "normalization": {"zhconv": zhconv is not None, "cn2an": cn2an is not None},
        "request_errors": errors,
    }
    (out_dir / "summary.json").write_text(json.dumps(summary, ensure_ascii=False, indent=2), encoding="utf-8")
    print(json.dumps(summary, ensure_ascii=False, indent=2))


if __name__ == "__main__":
    main()
