using System;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Firefly.Companion.YouTube;

internal sealed class YouTubeBridgeClient : IDisposable
{
    private readonly string _controlPath;
    private readonly HttpClient _httpClient;

    public YouTubeBridgeClient(string projectRoot, HttpMessageHandler? handler = null)
    {
        _controlPath = Path.Combine(projectRoot, ".runtime", "youtube-companion", "control.json");
        _httpClient = handler is null
            ? new HttpClient(new HttpClientHandler { UseProxy = false })
            : new HttpClient(handler);
        _httpClient.Timeout = TimeSpan.FromSeconds(3);
    }

    public async Task<YouTubeBridgeState> GetStateAsync(CancellationToken cancellationToken)
    {
        BridgeControl? control = ReadControl();
        if (control is null)
            return YouTubeBridgeState.Stopped;
        try
        {
            using HttpRequestMessage request = new(HttpMethod.Get, new Uri(new Uri(control.BaseUrl), "api/state"));
            request.Headers.TryAddWithoutValidation("X-YouTube-Companion-Token", control.Token);
            using HttpResponseMessage response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using JsonDocument document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            JsonElement state = document.RootElement.GetProperty("state");
            YouTubePlaybackState? playback = state.TryGetProperty("playback", out JsonElement value) && value.ValueKind == JsonValueKind.Object
                ? ParsePlayback(value)
                : null;
            return new YouTubeBridgeState(
                true,
                state.TryGetProperty("browserConnected", out JsonElement connected) && connected.ValueKind is JsonValueKind.True,
                state.TryGetProperty("revision", out JsonElement revision) && revision.TryGetInt64(out long number) ? number : 0,
                control.BaseUrl,
                playback);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return YouTubeBridgeState.Stopped;
        }
    }

    private BridgeControl? ReadControl()
    {
        try
        {
            if (!File.Exists(_controlPath)) return null;
            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(_controlPath));
            string baseUrl = document.RootElement.GetProperty("baseUrl").GetString() ?? string.Empty;
            string token = document.RootElement.GetProperty("token").GetString() ?? string.Empty;
            if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out Uri? uri) || !uri.IsLoopback || token.Length < 32)
                return null;
            return new BridgeControl(baseUrl, token);
        }
        catch { return null; }
    }

    private static YouTubePlaybackState ParsePlayback(JsonElement value) => new(
        ReadString(value, "videoId"),
        ReadString(value, "canonicalUrl"),
        ReadString(value, "title"),
        ReadString(value, "channel"),
        ReadDouble(value, "currentTime"),
        ReadDouble(value, "duration"),
        ReadBool(value, "paused"),
        ReadBool(value, "ended"),
        ReadBool(value, "seeking"),
        ReadDouble(value, "playbackRate", 1),
        ReadBool(value, "visible", true),
        DateTimeOffset.TryParse(ReadString(value, "capturedAt"), out DateTimeOffset captured) ? captured : DateTimeOffset.UtcNow);

    private static string ReadString(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : string.Empty;
    private static double ReadDouble(JsonElement element, string name, double fallback = 0) =>
        element.TryGetProperty(name, out JsonElement value) && value.TryGetDouble(out double number) ? number : fallback;
    private static bool ReadBool(JsonElement element, string name, bool fallback = false) =>
        element.TryGetProperty(name, out JsonElement value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : fallback;

    public void Dispose() => _httpClient.Dispose();
    private sealed record BridgeControl(string BaseUrl, string Token);
}
