using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace Firefly.Companion.LLM;

internal sealed class OpenAICompatibleProvider : ILLMProvider, IDisposable
{
    private readonly string _apiKey;
    private readonly string _model;
    private readonly double _temperature;
    private readonly HttpClient _httpClient;
    private readonly Uri _chatCompletionsUri;

    public OpenAICompatibleProvider(CompanionSettings settings, HttpMessageHandler? handler = null)
        : this(
            settings.FastLlmBaseUrl,
            settings.FastLlmApiKey,
            settings.FastLlmModel,
            settings.Temperature,
            handler)
    {
    }

    public OpenAICompatibleProvider(
        string baseUrl,
        string apiKey,
        string model,
        double temperature,
        HttpMessageHandler? handler = null)
    {
        _apiKey = apiKey;
        _model = model;
        _temperature = temperature;
        _httpClient = handler is null ? new HttpClient() : new HttpClient(handler);
        _httpClient.Timeout = Timeout.InfiniteTimeSpan;
        _chatCompletionsUri = BuildChatCompletionsUri(baseUrl);
    }

    public async IAsyncEnumerable<string> StreamChatAsync(
        IReadOnlyList<ChatMessage> messages,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var payload = new
        {
            model = _model,
            messages = messages.Select(message => new
            {
                role = message.Role,
                content = message.Content
            }),
            temperature = _temperature,
            stream = true
        };

        using HttpRequestMessage request = new(HttpMethod.Post, _chatCompletionsUri)
        {
            Content = new StringContent(
                JsonSerializer.Serialize(payload),
                Encoding.UTF8,
                "application/json")
        };
        if (!string.IsNullOrWhiteSpace(_apiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue(
                "Bearer",
                _apiKey);
        }

        using HttpResponseMessage response = await _httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            string error = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new HttpRequestException(
                $"LLM returned HTTP {(int)response.StatusCode}: {TrimError(error)}");
        }

        await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using StreamReader reader = new(stream, Encoding.UTF8);
        while (true)
        {
            string? line = await reader.ReadLineAsync(cancellationToken);
            if (line is null)
                yield break;
            if (!line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                continue;
            string data = line[5..].Trim();
            if (data == "[DONE]")
                yield break;
            if (data.Length == 0)
                continue;

            using JsonDocument document = JsonDocument.Parse(data);
            JsonElement choices = document.RootElement.GetProperty("choices");
            if (choices.GetArrayLength() == 0)
                continue;
            JsonElement delta = choices[0].GetProperty("delta");
            if (delta.TryGetProperty("content", out JsonElement content) &&
                content.ValueKind == JsonValueKind.String)
            {
                string? token = content.GetString();
                if (!string.IsNullOrEmpty(token))
                    yield return token;
            }
        }
    }

    public void Dispose() => _httpClient.Dispose();

    private static Uri BuildChatCompletionsUri(string baseUrl)
    {
        string trimmed = baseUrl.Trim().TrimEnd('/');
        if (!trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            trimmed += "/chat/completions";
        return new Uri(trimmed, UriKind.Absolute);
    }

    private static string TrimError(string value) =>
        value.Length <= 500 ? value : value[..500];
}
