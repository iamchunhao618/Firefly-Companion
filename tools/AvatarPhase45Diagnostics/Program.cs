using Firefly.Companion.Avatar;

if (args.Length != 1)
{
    Console.Error.WriteLine("Usage: AvatarPhase45Diagnostics <emotion-map-path>");
    return 2;
}

string diagnosticRoot = Path.Combine(
    Path.GetTempPath(),
    "FireflyAvatarDiagnostics",
    Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(diagnosticRoot);

Guid turn = Guid.CreateVersion7();
EmotionMap map = EmotionMap.Load(args[0]);
RecordingAvatarDriver driver = new();
using (AvatarDiagnosticsLogger diagnostics = new(diagnosticRoot))
using (AvatarController controller = new(map, driver, action => action(), diagnostics))
{
    AvatarBehavior first = AvatarHeuristicPlanner.Plan("今天过得怎么样？", "挺好的，很高兴见到你！");
    AvatarBehavior second = AvatarHeuristicPlanner.Plan("今天过得怎么样？", "你还有什么想问的吗？");

    controller.BeginSpeech(new AvatarBehaviorCommand(
        turn, 1, "speech_begin", first, "diagnostic_segment_1"));
    controller.EndSpeech(turn, 1);
    controller.BeginSpeech(new AvatarBehaviorCommand(
        turn, 2, "speech_begin", second, "diagnostic_segment_2"));
    controller.EndSpeech(turn, 2);

    // This mirrors the current Phase 3 sidecar callback: its segment-1 result
    // arrives after segment 2 and is written directly, without relevance checks.
    controller.BeginSpeech(new AvatarBehaviorCommand(
        turn,
        1,
        "llm_sidecar",
        new AvatarBehavior("embarrassed", 0.62, AvatarBehavior.NoAction),
        "delayed_segment_1_result_without_relevance_guard"));
}

string logPath = Path.Combine(diagnosticRoot, "logs", "avatar-behavior.jsonl");
string log = File.ReadAllText(logPath);
Assert(log.Contains("\"source\":\"llm_sidecar\"", StringComparison.Ordinal), "Sidecar source must be observable.");
Assert(driver.Expressions[^1] == "expression8.exp3", "Delayed segment-1 sidecar should reproduce the stale final expression.");

AvatarBehavior[] perSegment =
[
    AvatarHeuristicPlanner.Plan("继续说吧", "今天真的很开心！"),
    AvatarHeuristicPlanner.Plan("继续说吧", "你觉得呢？"),
    AvatarHeuristicPlanner.Plan("继续说吧", "不用害羞，我们慢慢聊。")
];
Assert(perSegment.Select(item => item.Emotion).Distinct().Count() == 3,
    "Existing per-segment planner should reproduce three expression states in one response.");

Console.WriteLine("avatar diagnostics: reproduced stale sidecar overwrite and per-segment oscillation");
Console.WriteLine($"diagnostic log: {logPath}");
return 0;

static void Assert(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}

sealed class RecordingAvatarDriver : IAvatarDriver
{
    public List<string> Expressions { get; } = [];

    public void SetExpression(string expressionId) => Expressions.Add(expressionId);

    public bool StartMotionSilently(string motionRef) => true;
}
