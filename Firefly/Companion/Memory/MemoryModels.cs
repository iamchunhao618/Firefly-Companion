using System;
using System.Collections.Generic;

namespace Firefly.Companion.Memory;

internal sealed record PersistedMessage(
    Guid Id,
    Guid SessionId,
    string Role,
    string Content,
    DateTimeOffset CreatedAt);

internal sealed record EpisodicMemoryCandidate(
    string Content,
    double Importance,
    string Emotion,
    IReadOnlyList<string> Tags);

internal sealed record SemanticMemoryCandidate(
    string Subject,
    string Predicate,
    string Object,
    double Confidence,
    double Importance,
    string NormalizedKey = "",
    string Status = "active");

internal sealed record MemoryExtraction(
    IReadOnlyList<EpisodicMemoryCandidate> Episodic,
    IReadOnlyList<SemanticMemoryCandidate> Semantic);

internal sealed record RetrievedMemory(
    string Kind,
    string Content,
    double Score,
    double Importance,
    Guid SourceMessageId,
    DateTimeOffset CreatedAt,
    string RetrievalReason = "");

internal sealed record MemoryRetrievalResult(IReadOnlyList<RetrievedMemory> Memories)
{
    public static MemoryRetrievalResult Empty { get; } = new([]);
}

/// <summary>
/// Read-only projection used by proactive event evaluation. Reading it does
/// not count as a normal memory recall and must not update last_accessed_at.
/// </summary>
internal sealed record MemoryEventCandidate(
    string Id,
    string Kind,
    string Content,
    string? Predicate,
    double Confidence,
    double Importance,
    Guid SourceMessageId,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset LastAccessedAt);
