using Firefly.Companion.Avatar;

if (args.Length != 1)
{
    Console.Error.WriteLine("Usage: AvatarPhase45Smoke <emotion-map-path>");
    return 2;
}

EmotionMap map = EmotionMap.Load(args[0]);
await VerifyFiveSegmentStabilityAsync(map);
VerifyExplicitTransition(map);
await VerifyStaleSidecarAndNewTurnIsolationAsync(map);
VerifyRareMotionPolicy(map);
VerifyConservativePunctuationPolicy();

Console.WriteLine("avatar phase 4.5: response stability, transition, stale-work isolation, and rare motion passed");
return 0;

static async Task VerifyFiveSegmentStabilityAsync(EmotionMap map)
{
    RecordingAvatarDriver driver = new();
    using AvatarController controller = new(map, driver, action => action());
    AvatarBehaviorCoordinator coordinator = new(controller);
    Guid turn = Guid.CreateVersion7();
    coordinator.BeginTurn(turn);
    AvatarResponseBehaviorPolicy policy = new("继续说吧");
    string[] segments =
    [
        "今天真的很开心！",
        "你觉得怎么样？",
        "我们可以慢慢聊。",
        "不用因此害羞。",
        "我会一直听着。"
    ];

    for (int index = 0; index < segments.Length; index++)
    {
        AvatarPolicyDecision decision = policy.Decide(index + 1, segments[index]);
        Assert(decision.Selected.Emotion == "happy", "A long happy reply must keep one response-level emotion.");
        coordinator.Handle(Command(turn, index + 1, decision.Selected));
        coordinator.EndSpeech(turn, index + 1);
    }

    Assert(driver.Expressions.Count(expression => expression == "expression10.exp3") == 1,
        "Five happy segments must apply the happy expression only once.");
    await Task.CompletedTask;
}

static void VerifyExplicitTransition(EmotionMap map)
{
    RecordingAvatarDriver driver = new();
    using AvatarController controller = new(map, driver, action => action());
    AvatarBehaviorCoordinator coordinator = new(controller);
    Guid turn = Guid.CreateVersion7();
    coordinator.BeginTurn(turn);
    AvatarResponseBehaviorPolicy policy = new("说说你的感受");

    AvatarPolicyDecision first = policy.Decide(1, "一开始确实有点难过。");
    AvatarPolicyDecision second = policy.Decide(2, "不过现在好多了！");
    Assert(first.Selected.Emotion == "concerned", "The opening should be concerned.");
    Assert(second.IsExplicitTransition && second.Selected.Emotion == "happy",
        "An explicit semantic transition should be allowed.");
    coordinator.Handle(Command(turn, 1, first.Selected));
    coordinator.EndSpeech(turn, 1);
    coordinator.Handle(Command(turn, 2, second.Selected));
    Assert(driver.Expressions.SequenceEqual(["expression3.exp3", "expression10.exp3"]),
        "Only the explicit concerned-to-happy transition should change expression.");
}

static async Task VerifyStaleSidecarAndNewTurnIsolationAsync(EmotionMap map)
{
    RecordingAvatarDriver driver = new();
    using AvatarController controller = new(map, driver, action => action());
    AvatarBehaviorCoordinator coordinator = new(controller);
    Guid turnA = Guid.CreateVersion7();
    Guid turnB = Guid.CreateVersion7();
    coordinator.BeginTurn(turnA);
    coordinator.Handle(Command(turnA, 1, new AvatarBehavior("happy", 0.6, AvatarBehavior.NoAction)));
    coordinator.EndSpeech(turnA, 1);
    coordinator.BeginTurn(turnB);
    coordinator.Handle(new AvatarBehaviorCommand(
        turnA, 1, "llm_sidecar", new AvatarBehavior("embarrassed", 0.8, AvatarBehavior.NoAction), "late_turn_a"));
    coordinator.Handle(Command(turnB, 1, new AvatarBehavior("annoyed", 0.7, AvatarBehavior.NoAction)));

    await Task.Delay(1100);

    Assert(driver.Expressions[^1] == "expression5.exp3", "Turn A sidecar/reset must not overwrite turn B.");
    Assert(!driver.Expressions.Contains("expression8.exp3"), "Stale sidecar must never reach the driver.");
}

static void VerifyRareMotionPolicy(EmotionMap map)
{
    RecordingAvatarDriver driver = new();
    using AvatarController controller = new(map, driver, action => action());
    AvatarBehaviorCoordinator coordinator = new(controller);
    Guid turn = Guid.CreateVersion7();
    coordinator.BeginTurn(turn);
    AvatarBehavior celebration = new("excited", 0.9, AvatarBehavior.Celebrate);
    for (int segment = 1; segment <= 5; segment++)
    {
        coordinator.Handle(Command(turn, segment, celebration));
        coordinator.EndSpeech(turn, segment);
    }
    Assert(driver.Motions.Count == 1, "A response may start the celebration motion at most once.");
}

static void VerifyConservativePunctuationPolicy()
{
    AvatarBehavior question = AvatarHeuristicPlanner.Plan("你今天怎么样？", "我很好，你呢？");
    AvatarBehavior mention = AvatarHeuristicPlanner.Plan("继续说吧", "不用因为这件事害羞。你觉得呢？");
    Assert(question.Emotion != "confused", "Question punctuation alone must not mean confused.");
    Assert(mention.Emotion != "embarrassed" && mention.Emotion != "confused",
        "Generic mention/punctuation must not trigger embarrassed or confused.");
}

static AvatarBehaviorCommand Command(Guid turn, int segment, AvatarBehavior behavior) =>
    new(turn, segment, "speech_begin", behavior, "phase45_smoke");

static void Assert(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}

sealed class RecordingAvatarDriver : IAvatarDriver
{
    public List<string> Expressions { get; } = [];
    public List<string> Motions { get; } = [];

    public void SetExpression(string expressionId) => Expressions.Add(expressionId);

    public bool StartMotionSilently(string motionRef)
    {
        Motions.Add(motionRef);
        return true;
    }
}
