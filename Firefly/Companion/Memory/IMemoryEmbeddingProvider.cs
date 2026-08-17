using System;

namespace Firefly.Companion.Memory;

/// <summary>
/// Keeps persistence and retrieval independent from the concrete embedding
/// service. A remote embedding provider can replace the local implementation
/// without changing the SQLite schema or ranking code.
/// </summary>
internal interface IMemoryEmbeddingProvider
{
    string ModelName { get; }
    int Dimensions { get; }
    float[] CreateEmbedding(string text);
}
