using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Firefly.Companion.Tools.Search;

internal sealed class GlmSearchProvider : ISearchProvider, IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly Uri _endpoint;
    private readonly string _apiKey;
    private readonly string _engine;
    private readonly int _count;

    public GlmSearchProvider(
        string baseUrl,
        string apiKey,
        string engine,
        int count,
        TimeSpan timeout,
        HttpMessageHandler? handler = null)
    {
        _endpoint = BuildEndpoint(baseUrl);
        _apiKey = apiKey;
        _engine = string.IsNullOrWhiteSpace(engine) ? "search_pro" : engine.Trim();
        _count = Math.Clamp(count, 1, 20);
        _httpClient = handler is null ? new HttpClient() : new HttpClient(handler);
        _httpClient.Timeout = timeout;
    }

    public async Task<SearchResponse> SearchAsync(string query, CancellationToken cancellationToken)
    {
        string normalizedQuery = query.Trim();
        if (normalizedQuery.Length == 0)
            throw new ArgumentException("搜索词不能为空。", nameof(query));
        if (normalizedQuery.Length > 70)
            normalizedQuery = normalizedQuery[..70];
        if (string.IsNullOrWhiteSpace(_apiKey))
            throw new InvalidOperationException("SEARCH_API_KEY 尚未配置。");

        var payload = new
        {
            search_query = normalizedQuery,
            search_engine = _engine,
            search_intent = false,
            count = _count,
            search_recency_filter = "noLimit",
            content_size = "medium",
            request_id = Guid.CreateVersion7().ToString("N")
        };
        using HttpRequestMessage request = new(HttpMethod.Post, _endpoint)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
        using HttpResponseMessage response = await _httpClient.SendAsync(request, cancellationToken);
        string json = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"GLM Search returned HTTP {(int)response.StatusCode}: {Trim(json)}");

        using JsonDocument document = JsonDocument.Parse(json);
        List<SearchSource> sources = [];
        if (document.RootElement.TryGetProperty("search_result", out JsonElement results) &&
            results.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in results.EnumerateArray())
            {
                string title = GetString(item, "title");
                string url = GetString(item, "link");
                string summary = GetString(item, "content");
                if (title.Length == 0 && url.Length == 0 && summary.Length == 0)
                    continue;
                sources.Add(new(
                    title,
                    summary,
                    url,
                    NullIfEmpty(GetString(item, "media")),
                    NullIfEmpty(GetString(item, "publish_date"))));
            }
        }
        return new(normalizedQuery, sources, DateTimeOffset.UtcNow);
    }

    private static Uri BuildEndpoint(string baseUrl)
    {
        string value = string.IsNullOrWhiteSpace(baseUrl)
            ? "https://open.bigmodel.cn/api/paas/v4"
            : baseUrl.Trim().TrimEnd('/');
        if (!value.EndsWith("/web_search", StringComparison.OrdinalIgnoreCase))
            value += "/web_search";
        return new(value, UriKind.Absolute);
    }

    private static string GetString(JsonElement element, string property) =>
        element.TryGetProperty(property, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static string? NullIfEmpty(string value) => string.IsNullOrWhiteSpace(value) ? null : value;
    private static string Trim(string value) => value.Length <= 500 ? value : value[..500];

    public void Dispose() => _httpClient.Dispose();
}
