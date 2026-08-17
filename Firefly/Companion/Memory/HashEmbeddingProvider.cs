using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Firefly.Companion.Memory;

/// <summary>
/// A deterministic, local fallback embedding. It is intentionally behind
/// <see cref="IMemoryEmbeddingProvider"/> so a semantic embedding API can be
/// introduced later without migrating stored memories.
/// </summary>
internal sealed class HashEmbeddingProvider : IMemoryEmbeddingProvider
{
    public const int DefaultDimensions = 256;

    public string PreferredModelName => "local-hash-zh-v1";

    public Task<IReadOnlyList<MemoryEmbedding>> CreateEmbeddingsAsync(
        IReadOnlyList<string> texts,
        CancellationToken cancellationToken)
    {
        List<MemoryEmbedding> result = new(texts.Count);
        foreach (string text in texts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            result.Add(new MemoryEmbedding(CreateEmbedding(text), PreferredModelName));
        }
        return Task.FromResult<IReadOnlyList<MemoryEmbedding>>(result);
    }

    private static float[] CreateEmbedding(string text)
    {
        float[] vector = new float[DefaultDimensions];
        if (string.IsNullOrWhiteSpace(text))
            return vector;

        StringBuilder normalized = new();
        foreach (char character in text.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(character) || IsCjk(character))
                normalized.Append(character);
            else
                normalized.Append(' ');
        }

        string value = normalized.ToString();
        foreach (string token in value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            AddFeature(vector, token, 1.5f);

        for (int index = 0; index < value.Length; index++)
        {
            char current = value[index];
            if (current == ' ')
                continue;
            AddFeature(vector, current.ToString(), 0.8f);
            if (index + 1 < value.Length && value[index + 1] != ' ')
                AddFeature(vector, value.Substring(index, 2), 1.0f);
        }

        double sumSquares = 0;
        foreach (float item in vector)
            sumSquares += item * item;
        if (sumSquares <= 0)
            return vector;

        float scale = (float)(1 / Math.Sqrt(sumSquares));
        for (int index = 0; index < vector.Length; index++)
            vector[index] *= scale;
        return vector;
    }

    private static void AddFeature(float[] vector, string feature, float weight)
    {
        uint hash = StableHash(feature);
        int index = (int)(hash % (uint)vector.Length);
        vector[index] += (hash & 0x80000000) == 0 ? weight : -weight;
    }

    private static uint StableHash(string value)
    {
        const uint offset = 2166136261;
        const uint prime = 16777619;
        uint hash = offset;
        foreach (char character in value)
        {
            hash ^= character;
            hash *= prime;
        }
        return hash;
    }

    private static bool IsCjk(char character) =>
        character is >= '\u3400' and <= '\u9fff' ||
        character is >= '\uf900' and <= '\ufaff';
}
