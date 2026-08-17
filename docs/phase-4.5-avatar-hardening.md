# Phase 4.5A — Avatar Behavior Hardening

## Confirmed cause

The unstable expression was not random behavior inside Live2D. The Phase 3
dialogue path had two independent sources of expression changes:

1. Every TTS sentence segment ran `AvatarHeuristicPlanner.Plan` again, so a
   single reply could switch among happy, confused, embarrassed, and neutral.
2. The asynchronous LLM sidecar called the expression callback directly. A
   result for segment 1 could therefore arrive after segment 2, cancel segment
   2's pending reset, and become the final visible expression.

`AvatarPhase45Diagnostics` reproduces both conditions deterministically. The
runtime writes the same lifecycle fields to `logs/avatar-behavior.jsonl`:

- `turn_id`, `segment_id`, local and UTC timestamps
- `source`, `event_name`, `emotion`, `intensity`, `action`
- resolved `expression`, decision `reason`, and `accepted`

## Hardened policy

- `AvatarResponseBehaviorPolicy` selects one primary emotion from the first
  speakable segment and holds it across normal TTS sentence boundaries.
- A change is allowed only once when a later segment contains explicit semantic
  transition language and has a clear non-neutral target emotion.
- `AvatarBehaviorCoordinator` is the sole application-level writer to
  `AvatarController`.
- LLM sidecar results are proposals. They must match the active turn and a
  future segment, pass a conservative emotion-family check, and are consumed
  only at the matching speech boundary.
- Completed segments, stale turns, and cross-turn speech/reset callbacks are
  rejected and logged.
- A pending reset is cancelled when a new turn starts. Repeated expression IDs
  are held rather than re-applied between segments.
- Celebration motion remains high-intensity only and may run at most once per
  response. GPT-SoVITS remains the only audio source.

## Regression command

```powershell
dotnet run --project tools\AvatarPhase45Smoke\AvatarPhase45Smoke.csproj -- config\emotion_map.yaml
```

The smoke suite covers a five-segment stable reply, explicit emotional
transition, delayed sidecar work, rapid new turns and reset isolation, generic
question punctuation, and rare-motion enforcement.
