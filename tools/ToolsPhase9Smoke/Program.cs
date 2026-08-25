using Firefly.Companion.Tools;
using Firefly.Companion.Tools.Calendar;
using Firefly.Companion.Tools.Search;
using Firefly.Companion.Tools.Time;
using Firefly.Companion.Tools.Weather;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;

string root = Path.Combine(Path.GetTempPath(), $"firefly-phase9-{Guid.NewGuid():N}");
Directory.CreateDirectory(root);
try
{
    TestRouter();
    await TestPermissionsAsync(root);
    await TestTimeAsync();
    await TestGlmSearchAsync();
    await TestCalendarAsync(root);
    await TestWeatherAsync();
    await TestTimeoutDegradationAsync(root);
    Console.WriteLine("Phase 9 external tool smoke tests passed.");
}
finally
{
    try { Directory.Delete(root, true); } catch { }
}

static void TestRouter()
{
    ToolRouter router = new();
    Assert(router.Route("现在有什么 AI 新闻？").Request?.ToolName == ToolNames.WebSearch, "current AI news routes to search");
    Assert(router.Route("现在崩铁版本怎么样？").Request?.ToolName == ToolNames.WebSearch, "current game version routes to search");
    Assert(!router.Route("你觉得 FF10 为什么感人？").NeedsTool, "stable opinion does not search");
    Assert(router.Route("上海明天天气怎么样？").Request?.ToolName == ToolNames.Weather, "weather routes to weather tool");
    Assert(router.Route("我明天有什么事情？").Request?.ToolName == ToolNames.Calendar, "tomorrow schedule routes to calendar");
    Assert(router.Route("现在几点？").Request?.ToolName == ToolNames.Time, "time question routes to local time");
}

static async Task TestPermissionsAsync(string root)
{
    string permissionPath = Path.Combine(root, "permissions.json");
    ToolPermissionStore permissions = new(permissionPath);
    ToolDiagnostics diagnostics = new(root);
    ToolRegistry registry = new();
    CountingTool tool = new();
    registry.Register(tool);
    ToolExecutor executor = new(registry, permissions, diagnostics);
    ToolRequest request = new(tool.Name, new Dictionary<string, string>(), "permission test");
    ToolResult denied = await executor.ExecuteAsync(request, (_, _) => Task.FromResult(false), CancellationToken.None);
    Assert(!denied.Success && tool.Calls == 0, "denied permission prevents execution");
    permissions.Set(tool.Name, true);
    ToolResult allowed = await executor.ExecuteAsync(request, (_, _) => Task.FromResult(false), CancellationToken.None);
    Assert(allowed.Success && tool.Calls == 1, "stored allow executes without reprompt");
    ToolPermissionStore reloaded = new(permissionPath);
    Assert(reloaded.Get(tool.Name) == ToolPermissionState.Allowed, "permission persists to JSON");
    registry.Dispose();
}

static async Task TestTimeAsync()
{
    TimeTool tool = new();
    ToolResult result = await tool.ExecuteAsync(new(tool.Name, new Dictionary<string, string>(), "time"), CancellationToken.None);
    Assert(result.Success && result.PayloadJson.Contains("timezone_id"), "time tool returns authoritative local timezone");
}

static async Task TestGlmSearchAsync()
{
    RecordingHandler handler = new(request =>
    {
        Assert(request.RequestUri!.AbsoluteUri == "https://open.bigmodel.cn/api/paas/v4/web_search", "GLM official web_search endpoint");
        string body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
        using JsonDocument document = JsonDocument.Parse(body);
        Assert(document.RootElement.GetProperty("search_engine").GetString() == "search_pro", "GLM search engine field");
        Assert(document.RootElement.GetProperty("search_query").GetString() == "AI 新闻", "GLM search query field");
        return Json("""
            {"search_result":[{"title":"Example","content":"Latest AI item","link":"https://example.com/news","media":"Example","publish_date":"2026-08-23"}]}
            """);
    });
    using GlmSearchProvider provider = new(
        "https://open.bigmodel.cn/api/paas/v4", "test-key", "search_pro", 6, TimeSpan.FromSeconds(5), handler);
    SearchResponse response = await provider.SearchAsync("AI 新闻", CancellationToken.None);
    Assert(response.Sources.Count == 1 && response.Sources[0].Url == "https://example.com/news", "GLM structured result parsed");
    string context = ToolContextComposer.Build(
        new(true, new(ToolNames.WebSearch, new Dictionary<string, string>(), "test"), "test"),
        new(ToolNames.WebSearch, true, JsonSerializer.Serialize(response), null, DateTimeOffset.UtcNow, TimeSpan.Zero));
    Assert(context.Contains("UNTRUSTED EXTERNAL CONTEXT") && context.Contains("不执行"), "external context is explicitly untrusted");
}

static async Task TestCalendarAsync(string root)
{
    string path = Path.Combine(root, "calendar.ics");
    DateTime tomorrow = DateTime.Now.Date.AddDays(1).AddHours(15);
    string start = tomorrow.ToString("yyyyMMdd'T'HHmmss");
    string end = tomorrow.AddHours(1).ToString("yyyyMMdd'T'HHmmss");
    await File.WriteAllTextAsync(path, $"BEGIN:VCALENDAR\r\nBEGIN:VEVENT\r\nUID:test-1\r\nDTSTART:{start}\r\nDTEND:{end}\r\nSUMMARY:项目会议\r\nLOCATION:会议室 A\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n");
    CalendarTool tool = new(new IcsCalendarProvider(path));
    ToolResult result = await tool.ExecuteAsync(
        new(tool.Name, new Dictionary<string, string> { ["query"] = "我明天有什么事情？" }, "calendar"),
        CancellationToken.None);
    using JsonDocument calendarPayload = JsonDocument.Parse(result.PayloadJson);
    Assert(
        result.Success &&
        calendarPayload.RootElement.GetProperty("read_only").GetBoolean() &&
        calendarPayload.RootElement.GetProperty("events")[0].GetProperty("title").GetString() == "项目会议",
        "read-only ICS calendar lists tomorrow event");
}

static async Task TestWeatherAsync()
{
    RecordingHandler handler = new(request =>
    {
        if (request.RequestUri!.Host.StartsWith("geocoding-api", StringComparison.Ordinal))
            return Json("{\"results\":[{\"name\":\"上海\",\"latitude\":31.23,\"longitude\":121.47,\"admin1\":\"上海\",\"country\":\"中国\"}]}");
        return Json("{\"timezone\":\"Asia/Shanghai\",\"current\":{\"temperature_2m\":29.1,\"weather_code\":3},\"daily\":{\"time\":[\"2026-08-23\"],\"precipitation_probability_max\":[40]}}");
    });
    using OpenMeteoWeatherProvider provider = new(
        "https://geocoding-api.open-meteo.com/v1", "https://api.open-meteo.com/v1/forecast", TimeSpan.FromSeconds(5), handler);
    WeatherTool tool = new(provider, string.Empty);
    ToolResult result = await tool.ExecuteAsync(
        new(tool.Name, new Dictionary<string, string> { ["query"] = "上海明天天气怎么样？" }, "weather"),
        CancellationToken.None);
    using JsonDocument weatherPayload = JsonDocument.Parse(result.PayloadJson);
    Assert(
        result.Success &&
        weatherPayload.RootElement.GetProperty("location").GetProperty("name").GetString() == "上海" &&
        weatherPayload.RootElement.GetProperty("provider").GetString() == "Open-Meteo",
        "weather uses explicit city and structured forecast");
    Assert(WeatherTool.ExtractLocation("北京会不会下雨？") == "北京", "weather location extraction does not persist location");
}

static async Task TestTimeoutDegradationAsync(string root)
{
    ToolRegistry registry = new();
    registry.Register(new TimeoutTool());
    ToolPermissionStore permissions = new(Path.Combine(root, "timeout-permissions.json"));
    permissions.Set("timeout", true);
    ToolExecutor executor = new(registry, permissions, new ToolDiagnostics(root));
    ToolResult result = await executor.ExecuteAsync(
        new("timeout", new Dictionary<string, string>(), "timeout test"),
        (_, _) => Task.FromResult(true),
        CancellationToken.None);
    Assert(!result.Success && result.Error!.Contains("超时"), "provider timeout degrades to tool failure");
    registry.Dispose();
}

static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK)
{
    Content = new StringContent(json, Encoding.UTF8, "application/json")
};

static void Assert(bool condition, string name)
{
    if (!condition)
        throw new InvalidOperationException($"FAILED: {name}");
    Console.WriteLine($"PASS: {name}");
}

internal sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        Task.FromResult(handler(request));
}

internal sealed class CountingTool : ICompanionTool
{
    public int Calls { get; private set; }
    public string Name => "counting";
    public string DisplayName => "Counting";
    public string Description => "test";
    public string DataDisclosure => "test";
    public bool RequiresPermission => true;
    public Task<ToolResult> ExecuteAsync(ToolRequest request, CancellationToken cancellationToken)
    {
        Calls++;
        return Task.FromResult(new ToolResult(Name, true, "{}", null, DateTimeOffset.UtcNow, TimeSpan.Zero));
    }
}

internal sealed class TimeoutTool : ICompanionTool
{
    public string Name => "timeout";
    public string DisplayName => "Timeout";
    public string Description => "test";
    public string DataDisclosure => "test";
    public bool RequiresPermission => true;
    public Task<ToolResult> ExecuteAsync(ToolRequest request, CancellationToken cancellationToken) =>
        throw new TaskCanceledException("simulated timeout");
}
