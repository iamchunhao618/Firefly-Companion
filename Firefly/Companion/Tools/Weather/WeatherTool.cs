using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Firefly.Companion.Tools.Weather;

internal sealed class WeatherTool : ICompanionTool, IDisposable
{
    private static readonly string[] RemovableWords =
    [
        "今天", "明天", "后天", "现在", "的", "天气预报", "天气", "气温", "温度",
        "怎么样", "如何", "查一下", "看看", "请问", "会不会", "下雨", "降雨", "带伞", "？", "?"
    ];

    private readonly IWeatherProvider _provider;
    private readonly string _defaultLocation;

    public WeatherTool(IWeatherProvider provider, string defaultLocation)
    {
        _provider = provider;
        _defaultLocation = defaultLocation.Trim();
    }

    public string Name => ToolNames.Weather;
    public string DisplayName => "天气查询";
    public string Description => "根据用户明确提供的城市查询当前天气和短期预报。";
    public string DataDisclosure => "本次城市名称会发送给 Open-Meteo，天气结果会作为临时上下文发送给当前 LLM；不会保存精确位置。";
    public bool RequiresPermission => true;

    public async Task<ToolResult> ExecuteAsync(ToolRequest request, CancellationToken cancellationToken)
    {
        string query = request.Arguments.TryGetValue("query", out string? value) ? value : string.Empty;
        string location = ExtractLocation(query);
        if (location.Length == 0)
            location = _defaultLocation;
        if (location.Length == 0)
            return ToolResult.Failure(Name, "请在问题中明确城市，例如“上海明天天气怎么样”。", TimeSpan.Zero);
        int days = query.Contains("后天", StringComparison.Ordinal) ? 3 : query.Contains("明天", StringComparison.Ordinal) ? 2 : 1;
        string payload = await _provider.GetWeatherJsonAsync(location, days, cancellationToken);
        return new(Name, true, payload, null, DateTimeOffset.UtcNow, TimeSpan.Zero);
    }

    internal static string ExtractLocation(string query)
    {
        string result = RemovableWords.Aggregate(query.Trim(), (current, word) => current.Replace(word, string.Empty, StringComparison.OrdinalIgnoreCase));
        return result.Trim(' ', '，', ',', '。', '！', '!');
    }

    public void Dispose()
    {
        if (_provider is IDisposable disposable)
            disposable.Dispose();
    }
}
