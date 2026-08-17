using Firefly.Companion.Avatar;

if (args.Length != 1)
{
    Console.Error.WriteLine("Usage: AvatarPhase3Smoke <emotion-map-path>");
    return 2;
}

EmotionMap map = EmotionMap.Load(args[0]);
RecordingAvatarDriver driver = new();
using AvatarController controller = new(map, driver, action => action());

AvatarBehavior anger = AvatarHeuristicPlanner.Plan("你可以假装生气吗？", "哼，真是的。");
Assert(anger.Emotion == "annoyed", "Test A should classify annoyed.");
controller.BeginSpeech(anger);
Assert(driver.Expressions[^1] == "expression5.exp3", "Test A should select the angry expression.");

AvatarBehavior celebration = AvatarHeuristicPlanner.Plan("我终于把那个 bug 修好了！", "真的？太好了！");
Assert(celebration.Emotion == "excited" && celebration.Action == AvatarBehavior.Celebrate, "Test B should classify a celebration.");
controller.BeginSpeech(celebration);
Assert(driver.Expressions[^1] == "expression10.exp3", "Test B should select the happy expression.");
Assert(driver.SilentMotions.Single() == "表情组:点燃星海（点击）", "Test B should use only the configured short celebration motion.");

AvatarBehavior concern = AvatarHeuristicPlanner.Plan("我今天有点难受。", "怎么了？");
Assert(concern.Emotion == "concerned", "Test C should classify concern.");
controller.BeginSpeech(concern);
Assert(driver.Expressions[^1] == "expression3.exp3", "Test C should select the concerned expression.");
Assert(driver.SilentMotions.Count == 1, "Test C must not add a motion.");

controller.ResetToNeutral();
Assert(driver.Expressions[^1] == "expression00.exp3", "Expression lifecycle should reset to neutral.");
Assert(AvatarBehavior.TryParseStrictJson("{\"emotion\":\"happy\",\"intensity\":0.6,\"action\":\"none\"}", out _), "Valid semantic JSON should pass.");
Assert(!AvatarBehavior.TryParseStrictJson("{\"emotion\":\"expression5.exp3\",\"intensity\":1,\"action\":\"none\"}", out _), "Asset identifiers must be rejected as semantic emotions.");

Console.WriteLine("avatar: emotion map, rare motion policy, reset lifecycle, and semantic JSON validation passed");
return 0;

static void Assert(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}

sealed class RecordingAvatarDriver : IAvatarDriver
{
    public List<string> Expressions { get; } = [];
    public List<string> SilentMotions { get; } = [];

    public void SetExpression(string expressionId) => Expressions.Add(expressionId);

    public bool StartMotionSilently(string motionRef)
    {
        SilentMotions.Add(motionRef);
        return true;
    }
}
