using System;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Firefly.Companion.Voice;

/// <summary>
/// Small local-only client for scripts/whisper_server.py. Audio remains on the
/// loopback interface and is never posted to the configured LLM provider.
/// </summary>
internal sealed class WhisperClient : IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly Uri _transcribeUri;
    private readonly string _language;

    public WhisperClient(CompanionSettings settings)
    {
        if (!Uri.TryCreate(settings.WhisperUrl.TrimEnd('/') + "/transcribe", UriKind.Absolute, out Uri? transcribeUri) ||
            !transcribeUri.IsLoopback)
        {
            throw new InvalidOperationException("WHISPER_URL must be a local http://127.0.0.1 or http://localhost endpoint.");
        }

        _transcribeUri = transcribeUri;
        _language = settings.WhisperLanguage;
        _httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(settings.WhisperTimeoutSeconds) };
    }

    public async Task<WhisperTranscription> TranscribeAsync(byte[] wav, CancellationToken cancellationToken)
    {
        if (wav.Length == 0)
            throw new InvalidDataException("The recorded WAV file is empty.");

        using ByteArrayContent content = new(wav);
        content.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        content.Headers.Add("X-Whisper-Language", _language);
        using HttpResponseMessage response = await _httpClient.PostAsync(_transcribeUri, content, cancellationToken);
        string json = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Whisper service returned {(int)response.StatusCode}: {ReadError(json)}");

        return WhisperTranscription.Parse(json);
    }

    private static string ReadError(string json)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            return document.RootElement.TryGetProperty("error", out JsonElement error)
                ? error.GetString() ?? "unknown Whisper error"
                : "invalid Whisper response";
        }
        catch (JsonException)
        {
            return "invalid Whisper response";
        }
    }

    public void Dispose() => _httpClient.Dispose();
}

internal sealed record WhisperTranscription(string Text, string? Language)
{
    public static WhisperTranscription Parse(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;
        if (!root.TryGetProperty("text", out JsonElement textElement) || textElement.ValueKind != JsonValueKind.String)
            throw new InvalidDataException("Whisper response did not contain text.");

        string text = textElement.GetString()?.Trim() ?? string.Empty;
        if (text.Length == 0)
            throw new InvalidDataException("Whisper did not recognize speech. Hold F2 and try again.");

        string? language = root.TryGetProperty("language", out JsonElement languageElement) && languageElement.ValueKind == JsonValueKind.String
            ? languageElement.GetString()
            : null;
        return new WhisperTranscription(text, language);
    }
}
