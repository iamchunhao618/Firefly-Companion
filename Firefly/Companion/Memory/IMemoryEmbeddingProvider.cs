using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Firefly.Companion.Memory;

/// <summary>
/// Keeps persistence and retrieval independent from the concrete embedding
/// service. A remote embedding provider can replace the local implementation
/// without changing the SQLite schema or ranking code.
/// </summary>
internal sealed record MemoryEmbedding(
    float[] Vector,
    string ModelName,
    bool UsedFallback = false,
    string? FallbackReason = null);

internal interface IMemoryEmbeddingProvider
{
    string PreferredModelName { get; }

    Task<IReadOnlyList<MemoryEmbedding>> CreateEmbeddingsAsync(
        IReadOnlyList<string> texts,
        CancellationToken cancellationToken);
}
