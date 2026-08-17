using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Firefly.Companion.Memory;

internal sealed class OpenAICompatibleEmbeddingProvider : IMemoryEmbeddingProvider, IDisposable
{
    private readonly string _apiKey;
    private readonly HttpClient _httpClient;
    private readonly Uri _embeddingsUri;

    public OpenAICompatibleEmbeddingProvider(
        string baseUrl,
        string apiKey,
        string modelName,
        TimeSpan timeout,
        HttpMessageHandler? handler = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelName);
        PreferredModelName = modelName.Trim();
        _apiKey = apiKey.Trim();
        _httpClient = handler is null ? new HttpClient() : new HttpClient(handler);
        _httpClient.Timeout = timeout;
        string trimmed = baseUrl.Trim().TrimEnd('/');
        if (!trimmed.EndsWith("/embeddings", StringComparison.OrdinalIgnoreCase))
            trimmed += "/embeddings";
        _embeddingsUri = new Uri(trimmed, UriKind.Absolute);
    }

    public string PreferredModelName { get; }

    public async Task<IReadOnlyList<MemoryEmbedding>> CreateEmbeddingsAsync(
        IReadOnlyList<string> texts,
        CancellationToken cancellationToken)
    {
        if (texts.Count == 0)
            return [];
        var payload = new { model = PreferredModelName, input = texts };
        using HttpRequestMessage request = new(HttpMethod.Post, _embeddingsUri)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        if (_apiKey.Length > 0)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);

        using HttpResponseMessage response = await _httpClient.SendAsync(request, cancellationToken);
        string content = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Embedding endpoint returned HTTP {(int)response.StatusCode}: {Trim(content)}");

        using JsonDocument document = JsonDocument.Parse(content);
        if (!document.RootElement.TryGetProperty("data", out JsonElement data) || data.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("Embedding response did not contain a data array.");

        List<(int Index, float[] Vector)> ordered = [];
        foreach (JsonElement item in data.EnumerateArray())
        {
            if (!item.TryGetProperty("index", out JsonElement indexElement) ||
                !indexElement.TryGetInt32(out int index) ||
                !item.TryGetProperty("embedding", out JsonElement vectorElement) ||
                vectorElement.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException("Embedding response item was malformed.");
            float[] vector = vectorElement.EnumerateArray().Select(value => value.GetSingle()).ToArray();
            if (vector.Length == 0 || vector.Any(value => !float.IsFinite(value)))
                throw new InvalidOperationException("Embedding response contained an invalid vector.");
            ordered.Add((index, Normalize(vector)));
        }
        ordered.Sort((left, right) => left.Index.CompareTo(right.Index));
        if (ordered.Count != texts.Count || ordered.Where((item, index) => item.Index != index).Any())
            throw new InvalidOperationException("Embedding response count or indexes did not match the request.");
        return ordered.Select(item => new MemoryEmbedding(item.Vector, PreferredModelName)).ToList();
    }

    public void Dispose() => _httpClient.Dispose();

    private static float[] Normalize(float[] vector)
    {
        double magnitude = Math.Sqrt(vector.Sum(value => value * value));
        if (magnitude <= 0)
            return vector;
        for (int index = 0; index < vector.Length; index++)
            vector[index] = (float)(vector[index] / magnitude);
        return vector;
    }

    private static string Trim(string value) => value.Length <= 500 ? value : value[..500];
}
