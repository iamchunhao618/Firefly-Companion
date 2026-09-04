using Firefly.Companion.Game;

DateTimeOffset now = new(2026, 8, 27, 12, 0, 0, TimeSpan.Zero);
GameCompanionOptions normal = new(GameCommentaryMode.Normal, true, true);
GameSessionState initial = GameSessionState.Empty;

GameCommentaryPolicy routinePolicy = new();
AssertRejected(routinePolicy.Evaluate(Result("menu", 0.95, 0.95), initial, normal, false, false, now), "routine_or_unknown_scene");
AssertRejected(routinePolicy.Evaluate(Result("exploration", 0.50, 0.90, "walking through town"), initial, normal, false, false, now), "below_commentary_threshold");
AssertRejected(routinePolicy.Evaluate(Result("boss_battle", 0.95, 0.90, "boss appeared", dialogue: true), initial, normal, false, false, now), "dialogue_or_cutscene");
AssertRejected(routinePolicy.Evaluate(Result("dialogue", 0.95, 0.90, "characters are speaking"), initial, normal, false, false, now), "dialogue_or_cutscene");
AssertRejected(routinePolicy.Evaluate(Result("boss_battle", 0.95, 0.90, "boss appeared"), initial, normal, true, false, now), "user_speaking");
AssertRejected(routinePolicy.Evaluate(Result("boss_battle", 0.95, 0.90, "boss appeared"), initial, normal, false, true, now), "companion_busy");
AssertRejected(routinePolicy.Evaluate(Result("death", 0.95, 0.40, "player died", dead: true), initial, normal, false, false, now), "low_confidence");

GameCommentaryPolicy normalPolicy = new();
GameCommentaryDecision boss = normalPolicy.Evaluate(Result("boss_battle", 0.85, 0.90, "a large boss appeared"), initial, normal, false, false, now);
Assert(boss.Accepted && boss.Score >= 0.64, "A novel high-salience boss appearance should be accepted in Normal mode.");
normalPolicy.MarkSpoken(boss, now);
GameCommentaryDecision cooldownDeath = normalPolicy.Evaluate(Result("death", 0.90, 0.90, "player died", dead: true), initial, normal, false, false, now.AddSeconds(5));
AssertRejected(cooldownDeath, "hard_cooldown");
GameCommentaryDecision overrideDeath = normalPolicy.Evaluate(Result("death", 0.95, 0.90, "player died", dead: true), initial, normal, false, false, now.AddSeconds(5));
Assert(overrideDeath.Accepted, "A truly major event should be able to break the hard cooldown.");

GameSessionState repeatedFailure = initial with { DeathCount = 3 };
GameCommentaryPolicy repeatedPolicy = new();
GameCommentaryDecision repeatedDeath = repeatedPolicy.Evaluate(Result("death", 0.88, 0.90, "player died to the same attack", dead: true), repeatedFailure, normal, false, false, now);
Assert(repeatedDeath.Accepted && repeatedDeath.Recommendation.Contains("repeated_failure", StringComparison.Ordinal), "Repeated death continuity was not reflected in the recommendation.");

GameCommentaryPolicy presetPolicy = new();
GameObserverResult moderateBattle = Result("battle", 0.60, 0.90, "combat started");
GameCommentaryDecision quietBattle = presetPolicy.Evaluate(moderateBattle, initial, new GameCompanionOptions(GameCommentaryMode.Quiet, true, true), false, false, now);
GameCommentaryDecision chattyBattle = new GameCommentaryPolicy().Evaluate(moderateBattle, initial, new GameCompanionOptions(GameCommentaryMode.Chatty, true, true), false, false, now);
Assert(!quietBattle.Accepted && chattyBattle.Accepted, "Quiet and Chatty presets should produce meaningfully different decisions.");

GameCommentaryRequest context = GameCommentaryContextComposer.Build("session", repeatedDeathResult(), repeatedFailure, repeatedDeath, normal);
Assert(context.UntrustedGameContext.Contains("UNTRUSTED GAME COMPANION CONTEXT", StringComparison.Ordinal), "Game observation trust boundary is missing.");
Assert(context.UntrustedGameContext.Contains("剧透", StringComparison.Ordinal) && context.UntrustedGameContext.Contains("打法", StringComparison.Ordinal), "Spoiler/backseat restrictions were not composed.");
Assert(!context.UserPrompt.Contains("SILENCE", StringComparison.OrdinalIgnoreCase), "An accepted candidate must not stream SILENCE into TTS.");
string conversationContext = GameCommentaryContextComposer.BuildConversationContext(repeatedFailure, normal);
Assert(conversationContext.Contains("death_count: 3", StringComparison.Ordinal) && conversationContext.Contains("用户明确询问", StringComparison.Ordinal), "User-initiated conversation did not receive session-local game state and backseat boundary.");

GameAdaptiveSampler sampler = new();
GameFrameAnalysis baseline = Analysis(1, now, 0, true);
GameFrameAnalysis majorOne = Analysis(2, now.AddSeconds(2), 0.40, false);
GameFrameAnalysis majorBurst = Analysis(3, now.AddSeconds(2.2), 0.45, false);
GameFrameAnalysis majorLater = Analysis(4, now.AddSeconds(4), 0.42, false);
Assert(sampler.Decide(baseline).Selected, "Baseline should be retained.");
Assert(sampler.Decide(majorOne).Reason == "major_scene_change", "First major change should be selected.");
Assert(sampler.Decide(majorBurst).Reason == "major_debounce", "Major-change burst was not debounced.");
Assert(sampler.Decide(majorLater).Reason == "major_scene_change", "A later major event should be selected.");

GameCommentaryPolicy budgetPolicy = new();
for (int index = 0; index < 6; index++)
{
    DateTimeOffset eventAt = now.AddSeconds(index * 30);
    GameCommentaryDecision accepted = budgetPolicy.Evaluate(Result("death", 0.94, 0.92, $"distinct major death {index}", dead: true), repeatedFailure, normal, false, false, eventAt);
    Assert(accepted.Accepted, $"Normal safety-budget setup comment {index + 1} should be accepted.");
    budgetPolicy.MarkSpoken(accepted, eventAt);
}
GameCommentaryDecision overBudget = budgetPolicy.Evaluate(Result("death", 0.94, 0.92, "seventh distinct death", dead: true), repeatedFailure, normal, false, false, now.AddSeconds(180));
AssertRejected(overBudget, "ten_minute_safety_budget");

GameCompanionOptions thirtySecondMode = new(
    GameCommentaryMode.Chatty,
    true,
    true,
    CustomFrequencyEnabled: true,
    TargetIntervalSeconds: 30,
    MinimumIntervalSeconds: 20,
    MaximumPerTenMinutes: 20,
    MinimumScore: 0.42);
GameCommentaryPolicy frequentPolicy = new();
GameObserverResult repeatedExploration = Result("exploration", 0.50, 0.90, "walking through town");
GameCommentaryDecision firstFrequent = frequentPolicy.Evaluate(repeatedExploration, initial, thirtySecondMode, false, false, now);
Assert(firstFrequent.Accepted, "The 30-second custom preset should accept a moderately interesting exploration moment.");
frequentPolicy.MarkSpoken(firstFrequent, now);
AssertRejected(
    frequentPolicy.Evaluate(repeatedExploration, initial, thirtySecondMode, false, false, now.AddSeconds(10)),
    "hard_cooldown");
GameCommentaryDecision targetReached = frequentPolicy.Evaluate(repeatedExploration, initial, thirtySecondMode, false, false, now.AddSeconds(31));
Assert(targetReached.Accepted && targetReached.Recommendation.Contains("companion", StringComparison.Ordinal),
    "Reaching the custom target interval should permit a non-narrating companion reaction even when exploration repeats.");
GameCommentaryDecision sharedVideo = new GameCommentaryPolicy().Evaluate(
    Result("video", 0.30, 0.90, "a video scene visibly changes"),
    initial,
    thirtySecondMode,
    false,
    false,
    now);
Assert(sharedVideo.Accepted && sharedVideo.Recommendation.Contains("watching", StringComparison.Ordinal),
    "Recognizable shared-watching content should be eligible for commentary in custom frequent mode.");
GameCommentaryDecision confidentUnknownFallback = new GameCommentaryPolicy().Evaluate(
    Result("unknown", 0.50, 0.90, "recognizable content changed"),
    initial,
    thirtySecondMode,
    false,
    false,
    now);
Assert(confidentUnknownFallback.Accepted,
    "Custom frequent mode should degrade gracefully when a confident observer misclassifies useful content as unknown.");
AssertRejected(
    new GameCommentaryPolicy().Evaluate(Result("cutscene", 0.95, 0.95, "story dialogue", dialogue: true), initial, thirtySecondMode, false, false, now),
    "dialogue_or_cutscene");

Assert(GameObservationFreshnessPolicy.ShouldRejectAfterNewerMajorFrame(100, 120, "active_interval"),
    "A routine observation must yield to a newer major transition.");
Assert(!GameObservationFreshnessPolicy.ShouldRejectAfterNewerMajorFrame(100, 120, "major_scene_change"),
    "A cloud result for a major frame must not be starved by continuous local major-frame churn.");
Assert(!GameObservationFreshnessPolicy.ShouldRejectAfterNewerMajorFrame(120, 120, "active_interval"),
    "An observation at the newest major frame must remain current.");

GameCompanionOptions alwaysRespondMode = thirtySecondMode with { ExperimentalAlwaysRespond = true };
GameCommentaryPolicy alwaysPolicy = new();
GameCommentaryDecision alwaysMenu = alwaysPolicy.Evaluate(
    Result("menu", 0.05, 0.90, "the user opened a menu"),
    initial,
    alwaysRespondMode,
    false,
    false,
    now);
Assert(alwaysMenu.Accepted && alwaysMenu.Reason == "experimental_always_respond",
    "Experimental always-respond mode must bypass ordinary scene and score filtering.");
alwaysPolicy.MarkSpoken(alwaysMenu, now);
Assert(alwaysPolicy.Evaluate(
        Result("exploration", 0.05, 0.90, "the player is still exploring"),
        initial,
        alwaysRespondMode,
        false,
        false,
        now.AddSeconds(1)).Accepted,
    "Experimental always-respond mode must bypass cooldown filtering.");
AssertRejected(
    new GameCommentaryPolicy().Evaluate(Result("video", 0.8, 0.2, "uncertain image"), initial, alwaysRespondMode, false, false, now),
    "low_confidence");
AssertRejected(
    new GameCommentaryPolicy().Evaluate(Result("cutscene", 0.9, 0.9, "dialogue", dialogue: true), initial, alwaysRespondMode, false, false, now),
    "dialogue_or_cutscene");

Console.WriteLine("Phase 11 commentary smoke passed: good silence, cooldown, custom 30-second pacing, major override, repeated failure, presets, trust boundary and major debounce.");

GameObserverResult repeatedDeathResult() => Result("death", 0.88, 0.90, "player died to the same attack", dead: true);

static GameObserverResult Result(
    string scene,
    double salience,
    double confidence,
    string visibleEvent = "",
    bool? dead = false,
    bool dialogue = false,
    bool cutscene = false)
{
    string[] events = string.IsNullOrWhiteSpace(visibleEvent) ? [] : [visibleEvent];
    GameObservation observation = new(
        scene,
        visibleEvent,
        events,
        new GamePlayerState(dead == true ? "low" : "unknown", dead),
        dialogue,
        cutscene,
        salience,
        confidence,
        Array.Empty<string>());
    return new GameObserverResult(Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow, observation, 1, 2, 4, 1, 4);
}

static GameFrameAnalysis Analysis(long id, DateTimeOffset at, double score, bool baseline) =>
    new(id, at, score, score, score, score, baseline);

static void AssertRejected(GameCommentaryDecision decision, string reason)
{
    Assert(!decision.Accepted && decision.Reason == reason, $"Expected rejection '{reason}', got accepted={decision.Accepted}, reason={decision.Reason}, score={decision.Score:F3}.");
}

static void Assert(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}
