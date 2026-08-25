# Phase 4.5B — Memory Intelligence

## Extraction and validation

The configured fast dialogue model is now the primary memory candidate
extractor. It receives the current user message, up to eight recent conversation
items, and a bounded list of known active facts as untrusted data. It must return
strict schema v2 JSON. Invalid JSON, transport failures, and oversized responses
fall back to deterministic Chinese rules. If `ADVANCED_LLM_*` is configured,
the advanced model is consulted only when the fast model failed and the source
message is structurally complex (multi-clause correction/negation or unusually
long); ordinary writes never consume the advanced model.

Persistence never trusts either extractor. The current v3 validation requires:

- an explicit user assertion, including an assertion embedded in a question;
- a canonical predicate and code-generated normalized key;
- an `active` candidate status;
- a concrete object grounded in the source user message;
- no placeholders such as “什么”, “谁”, or “怎么”.

This blocks the observed `你喜欢喝什么？ -> 喝什么` false memory while reliably
accepting `我喜欢喝美式咖啡`. One message can yield multiple facts, such as a
preferred drink and a disliked type of drink.

Memory consolidation starts 250 ms after a completed reply on a serialized,
low-priority background path. It no longer delays the ready state or the next
text/voice interaction.

Messages containing an explicit durable assertion now bypass interval
selection, so a fact cannot be permanently skipped merely because it appeared
on the wrong turn. See [Memory Reliability v3](./memory-reliability-v3.md) for
the grounding, repair, contextual-answer, and retrieval hardening pass.

## Conflict and version model

The SQLite semantic table is migrated in place with:

- `normalized_key`
- `status` (`active` or `superseded`)
- `superseded_by`
- `version`

Only the newest value in a normalized fact slot remains active. A changed value
supersedes the previous row; reasserting the same value refreshes the existing
row without creating duplicates. Retrieval excludes superseded rows. Existing
Phase 2 databases are upgraded automatically without deleting messages or
memories.

## Embeddings and hybrid retrieval

Set the following only when an OpenAI-compatible embedding endpoint is
available:

```dotenv
MEMORY_EMBEDDING_BASE_URL=
MEMORY_EMBEDDING_API_KEY=
MEMORY_EMBEDDING_MODEL=
MEMORY_EMBEDDING_TIMEOUT_SECONDS=5
```

When configured, real semantic embeddings are the primary path. Endpoint
failure falls back to `local-hash-zh-v1`, with the actual model name stored on
every vector. A model mismatch no longer makes a row disappear: lexical and
fact-slot ranking remain available immediately, while up to 64 incompatible
vectors are re-embedded in the background.

Final retrieval combines:

`0.38 semantic + 0.22 lexical + 0.25 entity/predicate + 0.10 importance + 0.05 recency`

Profile-overview queries receive a bounded semantic-memory boost. Episodic and
semantic rows use different local-hash thresholds to suppress event collisions.

Hash embeddings use a stricter relevance threshold to suppress collision-based
false recalls. Each returned memory contains a component-level ranking reason.

## Diagnostics and regression

`logs/memory-intelligence.jsonl` records extraction provider/model, fallback
reason, candidate and rejection counts, normalized keys, conflict action,
embedding migration/fallback, query, top results, and ranking components.

Run:

```powershell
dotnet run --project tools\MemoryPhase45Smoke\MemoryPhase45Smoke.csproj
```

The suite covers question rejection, explicit and multi-fact extraction,
low-signal chat, project and milestone writes, duplicate/conflict versioning,
active-only hybrid recall, irrelevant-query suppression, strict LLM/fallback
routing, embedding outage fallback, and background vector migration.
