"""Summarize one or more Phase 1.5 dialogue traces from JSONL latency logs."""

from __future__ import annotations

import argparse
import json
from collections import defaultdict
from pathlib import Path
from typing import Any


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--log", type=Path, default=Path("logs/companion-latency.jsonl"))
    parser.add_argument("--session", help="Only summarize this session ID.")
    parser.add_argument("--turn", help="Only summarize this turn ID.")
    parser.add_argument("--show-timeline", action="store_true")
    return parser.parse_args()


def event_key(row: dict[str, Any]) -> tuple[float, int]:
    return (float(row.get("elapsed_ms", 0)), int(row.get("sequence", 0)))


def find_event(rows: list[dict[str, Any]], stage: str, event_name: str, segment: int | None = None) -> dict[str, Any] | None:
    for row in rows:
        if row.get("stage") != stage or row.get("event_name") != event_name:
            continue
        details = row.get("details") or {}
        if segment is None or details.get("segment") == segment:
            return row
    return None


def elapsed(row: dict[str, Any] | None) -> float | None:
    return None if row is None else float(row["elapsed_ms"])


def format_seconds(value: float | None) -> str:
    return "n/a" if value is None else f"{value / 1000:.3f} s"


def summarize_turn(turn_id: str, rows: list[dict[str, Any]], show_timeline: bool) -> None:
    rows.sort(key=event_key)
    submit = find_event(rows, "CHAT", "user_submit")
    first_token = find_event(rows, "LLM", "first_token")
    first_segment = find_event(rows, "TEXT", "first_speakable_segment_ready")
    llm_complete = find_event(rows, "LLM", "complete")
    tts_request = find_event(rows, "TTS", "request_start", 1)
    first_audio = find_event(rows, "TTS", "first_audio", 1)
    playback_start = find_event(rows, "AUDIO", "playback_start", 1)

    print(f"========== Dialogue Latency ({turn_id}) ==========")
    print(f"LLM TTFT:                 {format_seconds(elapsed(first_token))}")
    print(f"First speakable segment:  {format_seconds(elapsed(first_segment))}")
    tts_ttfa = None
    if elapsed(first_audio) is not None and elapsed(tts_request) is not None:
        tts_ttfa = elapsed(first_audio) - elapsed(tts_request)
    print(f"TTS TTFA (segment 1):     {format_seconds(tts_ttfa)}")
    print(f"End-to-end first audio:   {format_seconds(elapsed(playback_start))}")
    print(f"LLM complete:             {format_seconds(elapsed(llm_complete))}")

    if elapsed(tts_request) is not None and elapsed(llm_complete) is not None:
        overlap = elapsed(llm_complete) - elapsed(tts_request)
        print(f"LLM/TTS overlap:          {format_seconds(max(overlap, 0))}")
        uses_pcm_stream = any(
            (row.get("details") or {}).get("transport") == "pcm_stream"
            for row in rows
        )
        if uses_pcm_stream:
            print("Architecture:             C - LLM, TTS PCM and playback are overlapped")
        else:
            print("Architecture:             B - streamed text reaches TTS before LLM completion")

    segment_rows: dict[int, dict[str, dict[str, Any]]] = defaultdict(dict)
    for row in rows:
        details = row.get("details") or {}
        segment = details.get("segment")
        if not isinstance(segment, int):
            continue
        key = f"{row.get('stage')}/{row.get('event_name')}"
        segment_rows[segment][key] = row

    gaps: list[float] = []
    previous_end: float | None = None
    for segment in sorted(segment_rows):
        phases = segment_rows[segment]
        request = elapsed(phases.get("TTS/request_start"))
        complete = elapsed(phases.get("TTS/segment_complete"))
        playback = elapsed(phases.get("AUDIO/playback_start"))
        end = elapsed(phases.get("AUDIO/playback_end"))
        synthesis = None if request is None or complete is None else complete - request
        print(
            f"Segment {segment}: synthesis={format_seconds(synthesis)}, "
            f"playback_start={format_seconds(playback)}"
        )
        if previous_end is not None and playback is not None:
            gaps.append(max(playback - previous_end, 0))
        if end is not None:
            previous_end = end

    if gaps:
        print(f"Maximum inter-segment gap: {format_seconds(max(gaps))}")
        underrun_events = sum(
            row.get("stage") == "AUDIO" and row.get("event_name") == "queue_underrun"
            for row in rows
        )
        print(f"Audio queue underruns:     {underrun_events}")
    else:
        print("Maximum inter-segment gap: n/a")
        print("Audio queue underruns:     n/a (fewer than two played segments)")

    if show_timeline:
        print("\nTimeline:")
        for row in rows:
            details = row.get("details") or {}
            segment = details.get("segment")
            suffix = "" if segment is None else f" segment={segment}"
            print(f"  {elapsed(row) / 1000:7.3f} s  [{row['stage']}] {row['event_name']}{suffix}")
    print("=" * 56)


def main() -> None:
    args = parse_args()
    rows = [json.loads(line) for line in args.log.read_text(encoding="utf-8").splitlines() if line.strip()]
    if args.session:
        rows = [row for row in rows if row.get("session_id") == args.session]
    if args.turn:
        rows = [row for row in rows if row.get("turn_id") == args.turn]
    if not rows:
        raise SystemExit("No matching latency rows found.")

    by_turn: dict[str, list[dict[str, Any]]] = defaultdict(list)
    for row in rows:
        by_turn[str(row["turn_id"])].append(row)
    for turn_id, turn_rows in by_turn.items():
        summarize_turn(turn_id, turn_rows, args.show_timeline)


if __name__ == "__main__":
    main()
