using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Firefly.Companion.Memory;

internal sealed class FallbackMemoryEmbeddingProvider(
    IMemoryEmbeddingProvider primary,
    IMemoryEmbeddingProvider fallback,
    MemoryDiagnosticsLogger? diagnostics = null) : IMemoryEmbeddingProvider, IDisposable
{
    private long _retryPrimaryAfterUtcTicks;

    public string PreferredModelName => primary.PreferredModelName;

    public async Task<IReadOnlyList<MemoryEmbedding>> CreateEmbeddingsAsync(
        IReadOnlyList<string> texts,
        CancellationToken cancellationToken)
    {
        if (DateTime.UtcNow.Ticks < Interlocked.Read(ref _retryPrimaryAfterUtcTicks))
            return await UseFallbackAsync(texts, "primary_circuit_open", cancellationToken);
        try
        {
            return await primary.CreateEmbeddingsAsync(texts, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            string reason = $"{ex.GetType().Name}: {ex.Message}";
            Interlocked.Exchange(
                ref _retryPrimaryAfterUtcTicks,
                DateTime.UtcNow.AddMinutes(5).Ticks);
            return await UseFallbackAsync(texts, reason, cancellationToken);
        }
    }

    private async Task<IReadOnlyList<MemoryEmbedding>> UseFallbackAsync(
        IReadOnlyList<string> texts,
        string reason,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<MemoryEmbedding> result = await fallback.CreateEmbeddingsAsync(texts, cancellationToken);
        diagnostics?.Record("embedding_fallback", null, new Dictionary<string, object?>
        {
            ["primary_model"] = primary.PreferredModelName,
            ["fallback_model"] = fallback.PreferredModelName,
            ["input_count"] = texts.Count,
            ["reason"] = reason
        });
        List<MemoryEmbedding> marked = new(result.Count);
        foreach (MemoryEmbedding item in result)
            marked.Add(item with { UsedFallback = true, FallbackReason = reason });
        return marked;
    }

    public void Dispose()
    {
        if (primary is IDisposable primaryDisposable)
            primaryDisposable.Dispose();
        if (fallback is IDisposable fallbackDisposable)
            fallbackDisposable.Dispose();
    }
}
