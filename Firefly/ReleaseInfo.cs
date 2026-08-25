using System;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Firefly;

public partial class ReleaseInfo
{


    [JsonPropertyName("tag_name")]
    public string Version { get; set; } = string.Empty;


    [JsonPropertyName("published_at")]
    public DateTimeOffset Time { get; set; }


    [JsonPropertyName("html_url")]
    public string Link { get; set; } = string.Empty;


    [JsonSerializable(typeof(ReleaseInfo))]
    public partial class JsonContext : JsonSerializerContext { }


    public static async Task<ReleaseInfo?> GetLatestAsync(CancellationToken cancellation = default)
    {
        try
        {
            using var client = new HttpClient(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All, UseProxy = false });
            client.DefaultRequestHeaders.Add("User-Agent", $"FireflyCompanion/{AppSetting.AppVersion}");
            client.DefaultRequestHeaders.Add("Accept", "application/vnd.github+json");
            string content = await client.GetStringAsync(
                "https://api.github.com/repos/iamchunhao618/Firefly-Companion/releases/latest",
                cancellation);
            return JsonSerializer.Deserialize<ReleaseInfo?>(content, JsonContext.Default.ReleaseInfo);
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
            return null;
        }
    }

    public static Version ToComparableVersion(string? value)
    {
        string normalized = (value ?? string.Empty).Trim().TrimStart('v', 'V');
        int suffix = normalized.IndexOfAny(['-', '+']);
        if (suffix >= 0)
            normalized = normalized[..suffix];
        return System.Version.TryParse(normalized, out Version? version)
            ? version
            : new Version(0, 0);
    }

}
