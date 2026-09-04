using Firefly.GameCaptureProbe.Core;
using Firefly.GameCaptureProbe.Observer;
using System.Drawing;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;

DateTimeOffset started = new(2026, 8, 27, 12, 0, 0, TimeSpan.Zero);
FrameAnalyzer analyzer = new();
CapturedPixels black = CreateSolidFrame(1, started, 640, 360, 0, 0, 0);
FrameAnalysis baseline = analyzer.Analyze(black);
Assert(baseline.IsBaseline && baseline.SceneChangeScore == 0, "First frame must establish the baseline.");

FrameAnalysis unchanged = analyzer.Analyze(CreateSolidFrame(2, started.AddSeconds(1), 640, 360, 0, 0, 0));
Assert(unchanged.SceneChangeScore < 0.01, "Static frames should have a near-zero change score.");

FrameAnalysis major = analyzer.Analyze(CreateSolidFrame(3, started.AddSeconds(2), 640, 360, 255, 255, 255));
Assert(major.SceneChangeScore >= AdaptiveSampler.MajorThreshold, "A full scene replacement should be a major change.");

AdaptiveSampler sampler = new();
Assert(sampler.Decide(baseline).Selected, "Baseline keyframe was not selected.");
Assert(!sampler.Decide(unchanged).Selected, "Static frame was selected before the stable interval.");
SamplingDecision majorDecision = sampler.Decide(major);
Assert(majorDecision.Selected && majorDecision.Reason == "major_scene_change", "Major scene change was not selected immediately.");

FrameAnalysis stableHeartbeat = new(4, started.AddSeconds(11), 0, 0, 0, 0, false);
Assert(sampler.Decide(stableHeartbeat).Reason == "stable_heartbeat", "Stable heartbeat was not selected after eight seconds.");

byte[] resized = FrameAnalyzer.ResizeBgra(black.BgraPixels, black.Width, black.Height);
Assert(resized.Length == 320 * 180 * 4, "Downsampled frame does not match the 320x180 budget.");

TemporalFrameBuffer buffer = new(4);
for (int index = 0; index < 5; index++)
{
    CapturedPixels pixels = CreateSolidFrame(index + 1, started.AddSeconds(index), 320, 180, (byte)(index * 40), 20, 40);
    buffer.Add(new TemporalFrame(pixels.CaptureFrameId, pixels.CapturedAt, pixels.Width, pixels.Height, pixels.BgraPixels, baseline));
}
IReadOnlyList<TemporalFrame> snapshot = buffer.Snapshot();
Assert(snapshot.Count == 4 && snapshot[0].CaptureFrameId == 2 && snapshot[^1].CaptureFrameId == 5, "Temporal buffer did not retain the newest four frames.");

byte[] contactSheet = TemporalContactSheetBuilder.Build(snapshot);
Assert(contactSheet.Length > 4 && contactSheet[0] == 0xFF && contactSheet[1] == 0xD8, "Contact sheet is not JPEG.");
using (MemoryStream stream = new(contactSheet))
using (Image image = Image.FromStream(stream))
    Assert(image.Width == 1280 && image.Height == 720, "Contact sheet dimensions are incorrect.");

GameObservation parsed = GameObserverClient.ParseObservation("""
    ```json
    {"scene_type":"death","scene_summary":"角色倒下，画面转为失败界面","visible_events":["player died"],"player_state":{"health":"low","dead":true},"dialogue_visible":false,"cutscene":false,"salience":0.9,"confidence":0.8,"uncertainty":[]}
    ```
    """);
Assert(parsed.SceneType == "death" && parsed.PlayerState.Dead == true && parsed.Salience == 0.9, "Structured observation parsing failed.");
GameObservation malformed = GameObserverClient.ParseObservation("not json");
Assert(malformed.Confidence == 0 && malformed.Uncertainty.Contains("observer_malformed_json"), "Malformed observer output did not fail closed.");

GameSessionStateReducer reducer = new();
GameSessionState deathOne = reducer.Apply(Result("one", parsed, started));
GameSessionState sameDeath = reducer.Apply(Result("same", parsed, started.AddSeconds(2)));
Assert(deathOne.DeathCount == 1 && sameDeath.DeathCount == 1, "A persistent death screen was counted more than once.");
GameObservation alive = parsed with { SceneType = "battle", PlayerState = new GamePlayerState("medium", false) };
reducer.Apply(Result("alive", alive, started.AddSeconds(5)));
GameSessionState deathTwo = reducer.Apply(Result("two", parsed, started.AddSeconds(8)));
Assert(deathTwo.DeathCount == 2, "A later death episode was not counted.");

string? capturedPayload = null;
using GameObserverClient client = new(
    "https://observer.example/v1",
    "test-key",
    "test-model",
    new TestHandler(async (request, _) =>
    {
        capturedPayload = await request.Content!.ReadAsStringAsync();
        string responseContent = JsonSerializer.Serialize(new
        {
            choices = new[] { new { message = new { content = "{\"scene_type\":\"exploration\",\"scene_summary\":\"moving through an area\",\"visible_events\":[],\"player_state\":{\"health\":\"unknown\",\"dead\":null},\"dialogue_visible\":false,\"cutscene\":false,\"salience\":0.2,\"confidence\":0.7,\"uncertainty\":[]}" } } }
        });
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(responseContent, Encoding.UTF8, "application/json") };
    }));
GameObserverResult result = await client.AnalyzeAsync(contactSheet, 4, CancellationToken.None);
Assert(result.Observation.SceneType == "exploration", "Observer transport response parsing failed.");
Assert(capturedPayload is not null, "Observer request payload was not captured.");
using (JsonDocument payload = JsonDocument.Parse(capturedPayload!))
{
    JsonElement content = payload.RootElement.GetProperty("messages")[1].GetProperty("content");
    Assert(content.GetArrayLength() == 2, "Observer must send one text part and one contact-sheet image.");
    Assert(content[1].GetProperty("image_url").GetProperty("url").GetString()!.StartsWith("data:image/jpeg;base64,"), "Contact sheet data URL is invalid.");
}

if (args.Contains("--live", StringComparer.OrdinalIgnoreCase))
    await RunLiveObserverAsync(contactSheet);

Console.WriteLine("Route A core smoke passed: change detection, adaptive sampling, temporal buffer, contact sheet, observer JSON and repeated-event state.");

static async Task RunLiveObserverAsync(byte[] contactSheet)
{
    string projectRoot = LocateProjectRoot();
    Dictionary<string, string> env = ReadEnv(Path.Combine(projectRoot, ".env"));
    string baseUrl = Get(env, "VISION_BASE_URL", Get(env, "FAST_LLM_BASE_URL", string.Empty));
    string apiKey = Get(env, "VISION_API_KEY", Get(env, "FAST_LLM_API_KEY", string.Empty));
    string model = Get(env, "VISION_MODEL", "deepseek-v4-flash-vision-exp");
    Assert(baseUrl.Length > 0 && apiKey.Length > 0, "Live observer test needs Vision endpoint settings in .env.");
    using GameObserverClient live = new(baseUrl, apiKey, model);
    using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(45));
    GameObserverResult result = await live.AnalyzeAsync(contactSheet, 4, timeout.Token);
    Assert(result.Observation.Confidence > 0, "Live observer did not return valid structured JSON.");
    Assert(result.Observation.SceneSummary.Length > 0, "Live observer returned an empty scene summary.");
    Console.WriteLine($"Live temporal observer passed: model={model}, scene={result.Observation.SceneType}, salience={result.Observation.Salience:F2}, confidence={result.Observation.Confidence:F2}, headers_ms={result.TimeToHeadersMilliseconds:F0}, total_ms={result.TotalMilliseconds:F0}");
}

static string LocateProjectRoot()
{
    DirectoryInfo? current = new(Environment.CurrentDirectory);
    while (current is not null)
    {
        if (Directory.Exists(Path.Combine(current.FullName, "Firefly")) && Directory.Exists(Path.Combine(current.FullName, "docs")))
            return current.FullName;
        current = current.Parent;
    }
    return Environment.CurrentDirectory;
}

static Dictionary<string, string> ReadEnv(string path)
{
    Dictionary<string, string> values = new(StringComparer.OrdinalIgnoreCase);
    foreach (string sourceLine in File.ReadLines(path))
    {
        string line = sourceLine.Trim();
        if (line.Length == 0 || line.StartsWith('#'))
            continue;
        int separator = line.IndexOf('=');
        if (separator <= 0)
            continue;
        values[line[..separator].Trim()] = line[(separator + 1)..].Trim().Trim('"', '\'');
    }
    return values;
}

static string Get(Dictionary<string, string> values, string key, string fallback) =>
    values.TryGetValue(key, out string? value) && !string.IsNullOrWhiteSpace(value) ? value : fallback;

static CapturedPixels CreateSolidFrame(long id, DateTimeOffset timestamp, int width, int height, byte red, byte green, byte blue)
{
    byte[] pixels = new byte[width * height * 4];
    for (int offset = 0; offset < pixels.Length; offset += 4)
    {
        pixels[offset] = blue;
        pixels[offset + 1] = green;
        pixels[offset + 2] = red;
        pixels[offset + 3] = 255;
    }
    return new CapturedPixels(id, timestamp, width, height, pixels);
}

static GameObserverResult Result(string id, GameObservation observation, DateTimeOffset observedAt) =>
    new(id, observedAt, observation, 1, 2, 4);

static void Assert(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}

sealed class TestHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;

    public TestHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
    {
        _handler = handler;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        _handler(request, cancellationToken);
}
