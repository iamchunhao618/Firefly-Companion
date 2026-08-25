using System;
using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Firefly.Companion.Tools.Weather;

internal sealed class OpenMeteoWeatherProvider : IWeatherProvider, IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly string _geocodingBaseUrl;
    private readonly string _forecastBaseUrl;

    public OpenMeteoWeatherProvider(
        string geocodingBaseUrl,
        string forecastBaseUrl,
        TimeSpan timeout,
        HttpMessageHandler? handler = null)
    {
        _geocodingBaseUrl = geocodingBaseUrl.TrimEnd('/');
        _forecastBaseUrl = forecastBaseUrl.TrimEnd('/');
        _httpClient = handler is null ? new HttpClient() : new HttpClient(handler);
        _httpClient.Timeout = timeout;
    }

    public async Task<string> GetWeatherJsonAsync(string location, int forecastDays, CancellationToken cancellationToken)
    {
        string geocodeUrl = $"{_geocodingBaseUrl}/search?name={Uri.EscapeDataString(location)}&count=1&language=zh&format=json";
        using JsonDocument geocode = await GetJsonAsync(geocodeUrl, cancellationToken);
        if (!geocode.RootElement.TryGetProperty("results", out JsonElement results) || results.GetArrayLength() == 0)
            throw new InvalidOperationException($"没有找到地点“{location}”。");
        JsonElement place = results[0];
        double latitude = place.GetProperty("latitude").GetDouble();
        double longitude = place.GetProperty("longitude").GetDouble();
        string forecastUrl =
            $"{_forecastBaseUrl}?latitude={latitude.ToString(CultureInfo.InvariantCulture)}" +
            $"&longitude={longitude.ToString(CultureInfo.InvariantCulture)}" +
            "&current=temperature_2m,apparent_temperature,weather_code,wind_speed_10m" +
            "&daily=weather_code,temperature_2m_max,temperature_2m_min,precipitation_probability_max" +
            $"&timezone=auto&forecast_days={Math.Clamp(forecastDays, 1, 7)}";
        using JsonDocument forecast = await GetJsonAsync(forecastUrl, cancellationToken);
        return JsonSerializer.Serialize(new
        {
            location = new
            {
                name = GetString(place, "name"),
                admin1 = GetString(place, "admin1"),
                country = GetString(place, "country")
            },
            current = forecast.RootElement.TryGetProperty("current", out JsonElement current)
                ? current.Clone()
                : default(JsonElement?),
            daily = forecast.RootElement.TryGetProperty("daily", out JsonElement daily)
                ? daily.Clone()
                : default(JsonElement?),
            timezone = GetString(forecast.RootElement, "timezone"),
            provider = "Open-Meteo",
            retrieved_at = DateTimeOffset.UtcNow
        });
    }

    private async Task<JsonDocument> GetJsonAsync(string url, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await _httpClient.GetAsync(url, cancellationToken);
        string json = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Weather service returned HTTP {(int)response.StatusCode}: {Trim(json)}");
        return JsonDocument.Parse(json);
    }

    private static string GetString(JsonElement element, string property) =>
        element.TryGetProperty(property, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static string Trim(string value) => value.Length <= 400 ? value : value[..400];
    public void Dispose() => _httpClient.Dispose();
}
