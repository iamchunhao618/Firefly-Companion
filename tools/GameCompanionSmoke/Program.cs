using System.Collections.Concurrent;
using System.Text.Json;
using Firefly.Companion.Game;

// 1) rhythm policy unit checks  2) a compressed long session against the real coordinator
//    with a fake capture source and a fake vision API that is slow, flaky and sometimes dead.

int failures = 0;
void Check(bool condition, string name)
{
    Console.WriteLine($"{(condition ? "PASS" : "FAIL")}  {name}");
    if (!condition)
        failures++;
}

DateTimeOffset t0 = new(2026, 12, 14, 20, 0, 0, TimeSpan.Zero);
GameCompanionOptions normal = new(GameCommentaryMode.Normal, true, true);
GameSessionState empty = GameSessionState.Empty;

// ---------------------------------------------------------------- policy
{
    GameCommentaryPolicy policy = new();
    GameCommentaryDecision first = policy.Evaluate(Obs("exploration", 0.3, 0.8, "walking"), empty, normal, false, false, t0);
    Check(first.Accepted, $"first quiet exploration moment is talked about ({first.Reason})");
    policy.MarkSpoken(first, t0);
    Check(!policy.Evaluate(Obs("exploration", 0.3, 0.8, "walking on"), empty, normal, false, false, t0.AddSeconds(10)).Accepted, "not again 10 s later (minimum gap)");
    GameCommentaryDecision presence = policy.Evaluate(Obs("exploration", 0.2, 0.8, "still walking"), empty, normal, false, false, t0.AddSeconds(42));
    Check(presence.Accepted && presence.Reason == "keep_presence", $"a calm minute still gets a line at the target interval ({presence.Reason})");
    policy.MarkSpoken(presence, t0.AddSeconds(42));
    GameCommentaryDecision death = policy.Evaluate(Obs("death", 0.9, 0.9, "player died", dead: true), empty, normal, false, false, t0.AddSeconds(60));
    Check(death.Accepted && death.Recommendation.Contains("supportive"), $"a death after the minimum gap is reacted to ({death.Reason})");

    GameCommentaryPolicy story = new();
    story.MarkSpoken(new GameCommentaryDecision("x", true, 1, "x", "x", "y", null), t0);
    Check(!story.Evaluate(Obs("cutscene", 0.6, 0.9, "story scene", cutscene: true), empty, normal, false, false, t0.AddSeconds(45)).Accepted,
        "cutscenes slow the rhythm down (not at the normal 40 s)");
    GameCommentaryDecision storyLine = story.Evaluate(Obs("cutscene", 0.6, 0.9, "story scene", cutscene: true), empty, normal, false, false, t0.AddSeconds(65));
    Check(storyLine.Accepted && storyLine.Recommendation.Contains("story"), $"but she still reacts to the story after a while ({storyLine.Recommendation})");
    Check(!new GameCommentaryPolicy().Evaluate(Obs("cutscene", 0.9, 0.9, "story", cutscene: true), empty, normal with { TalkDuringCutscenes = false }, false, false, t0).Accepted,
        "\"talk during cutscenes\" off keeps cutscenes silent");
    Check(new GameCommentaryPolicy().Evaluate(Obs("menu", 0.2, 0.9, "inventory"), empty, normal, false, false, t0).Accepted, "menus are fine for casual chat");
    Check(!new GameCommentaryPolicy().Evaluate(Obs("battle", 0.9, 0.9, "fight"), empty, normal, false, false, t0, lastUserTurnAt: t0.AddSeconds(-5)).Accepted,
        "she does not talk over the user right after they spoke");
    Check(!new GameCommentaryPolicy().Evaluate(Obs("battle", 0.9, 0.9, "fight"), empty, normal, true, false, t0).Accepted, "not while the user is speaking");

    int Simulate(GameCompanionOptions options)
    {
        GameCommentaryPolicy simulated = new();
        int spoken = 0;
        for (int second = 0; second < 600; second += 8)
        {
            string[] scenes = ["exploration", "battle", "exploration", "menu", "dialogue", "exploration"];
            string scene = scenes[second / 8 % scenes.Length];
            GameCommentaryDecision decision = simulated.Evaluate(Obs(scene, 0.35 + (second % 3) * 0.1, 0.85, $"{scene} {second / 40}", dialogue: scene == "dialogue"), empty, options, false, false, t0.AddSeconds(second));
            if (decision.Accepted)
            {
                simulated.MarkSpoken(decision, t0.AddSeconds(second));
                spoken++;
            }
        }
        return spoken;
    }
    int quiet = Simulate(normal with { CommentaryMode = GameCommentaryMode.Quiet });
    int balanced = Simulate(normal);
    int chatty = Simulate(normal with { CommentaryMode = GameCommentaryMode.Chatty });
    Console.WriteLine($"      lines in 10 minutes of ordinary play: quiet {quiet}, normal {balanced}, chatty {chatty}");
    Check(quiet < balanced && balanced < chatty, "modes are clearly different");
    Check(balanced >= 10 && balanced <= 22, $"normal mode keeps talking through ordinary play ({balanced} lines / 10 min; was 0–3 before)");
}

// ---------------------------------------------------------------- story memory
{
    GameStoryMemory story = new(null, t0);
    for (int i = 0; i < 80; i++)
        story.Add(Result(Raw("exploration", 0.4, 0.8, $"event {i}"), t0.AddSeconds(i * 10), i));
    string context = story.BuildContext(t0.AddSeconds(800));
    Check(story.MomentCount <= 60 && context.Contains("event 79") && !context.Contains("event 40"), "story memory keeps recent moments and stays bounded");
    Check(story.BuildEpisode("测试游戏", t0.AddMinutes(30)).Contains("测试游戏"), "a long session produces an episode for long-term memory");
    Check(new GameStoryMemory(null, t0).BuildEpisode("x", t0.AddMinutes(2)) == string.Empty, "a two-minute session is not worth remembering");
}

// ---------------------------------------------------------------- long session (compressed 5x)
string root = Path.Combine(Path.GetTempPath(), "FireflyGameSmoke", Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
GameRuntimeTuning fast = new(0.2, TimeSpan.FromSeconds(25), TimeSpan.FromSeconds(45), 4, TimeSpan.FromMinutes(4));
{
    FakeSource source = new();
    FakeObserver observer = new();
    ConcurrentBag<string> spoken = [];
    int summaries = 0;
    GameCompanionOptions options = new(GameCommentaryMode.Normal, true, true, CustomFrequencyEnabled: true,
        TargetIntervalSeconds: 8, MinimumIntervalSeconds: 4, MaximumPerTenMinutes: 80, MinimumScore: 0.3,
        VisionIntervalSeconds: 1, VisionConcurrency: 2);
    GameCompanionDiagnostics diagnostics = new(root);
    GameCompanionCoordinator coordinator = new(
        options, observer, source, diagnostics,
        () => false, () => false,
        async (request, token) =>
        {
            if (request.UserPrompt.Contains("SILENCE"))
                throw new InvalidOperationException("SILENCE leaked into the direction");
            await Task.Delay(600, token);
            string line = $"（评论 {spoken.Count + 1}）";
            spoken.Add(request.UntrustedGameContext);
            return line;
        },
        summarize: async (previous, moments, token) =>
        {
            await Task.Delay(100, token);
            if (Interlocked.Increment(ref summaries) % 5 == 0)
                throw new HttpRequestException("summary service down");
            string merged = (previous.Length == 0 ? string.Empty : previous + " / ") + moments.Split('\n')[0];
            return merged.Length > 500 ? merged[^500..] : merged;
        },
        tuning: fast);
    source.Start();
    coordinator.StartOrchestrator("FakeGame");
    DateTimeOffset started = DateTimeOffset.UtcNow;
    // timeline (seconds): 0-20 normal · 20-32 frames freeze (needs a refresh) · 40-50 vision outage · 50-70 normal
    while (DateTimeOffset.UtcNow - started < TimeSpan.FromSeconds(70))
    {
        double t = (DateTimeOffset.UtcNow - started).TotalSeconds;
        source.Frozen = t is >= 20 and < 32 && !source.RefreshedDuringFreeze;
        if (t >= 32)
            source.RefreshedDuringFreeze = false;
        observer.Outage = t is >= 40 and < 50;
        await Task.Delay(200);
    }
    GameCompanionHealth health = coordinator.Health;
    System.Diagnostics.Stopwatch stopWatch = System.Diagnostics.Stopwatch.StartNew();
    await coordinator.StopAsync("test_end");
    stopWatch.Stop();
    string[] log;
    using (FileStream stream = new(Path.Combine(root, "logs", "game-companion.jsonl"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
    using (StreamReader reader = new(stream))
        log = reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
    int Count(string name) => log.Count(line => line.Contains($"\"event_name\":\"{name}\""));
    Console.WriteLine($"      70 s ≈ 6 min of play: vision ok {health.VisionSucceeded} / failed {health.VisionFailed} / superseded {health.VisionSuperseded}, " +
                      $"refreshes {health.CaptureRefreshes}, breaker trips {Count("vision_breaker_open")}, lines {spoken.Count}, summaries {summaries}");
    Check(health.VisionSucceeded >= 40, $"vision keeps running ({health.VisionSucceeded} results)");
    Check(health.VisionFailed > 0 && Count("vision_breaker_open") >= 1, "a vision outage opens the circuit breaker");
    Check(observer.CallsAfterOutage >= 5, $"vision recovers after the outage ({observer.CallsAfterOutage} calls after it)");
    Check(health.CaptureRefreshes >= 1 && source.FramesAfterFreeze > 20, $"a frozen capture is refreshed and frames resume ({source.FramesAfterFreeze} frames after)");
    Check(spoken.Count is >= 6 and <= 30, $"she keeps talking through the session ({spoken.Count} lines)");
    Check(spoken.Skip(3).Any(context => context.Contains("recent_moments")), "commentary carries the session story");
    Check(Count("orchestrator_error") == 0, "the orchestrator never crashed");
    Check(stopWatch.Elapsed < TimeSpan.FromSeconds(10), $"stop is prompt ({stopWatch.Elapsed.TotalSeconds:0.0} s) even with requests in flight");
    Check(Count("session_health") >= 2 && Count("session_health_final") == 1, "health is logged periodically and at the end");
    await coordinator.DisposeAsync();
}

// a capture that cannot be revived ends the session instead of hanging forever
{
    FakeSource dead = new() { RefreshWorks = false };
    GameCompanionCoordinator coordinator = new(
        normal, new FakeObserver(), dead, new GameCompanionDiagnostics(Path.Combine(root, "dead")),
        () => false, () => false, (_, _) => Task.FromResult<string?>(null), tuning: fast);
    string? endedWith = null;
    coordinator.SessionEnded += (_, reason) => endedWith = reason;
    dead.Start();
    coordinator.StartOrchestrator("DeadGame");
    await Task.Delay(1500);
    dead.Frozen = true;
    DateTimeOffset frozenAt = DateTimeOffset.UtcNow;
    while (endedWith is null && DateTimeOffset.UtcNow - frozenAt < TimeSpan.FromSeconds(40))
        await Task.Delay(200);
    Check(endedWith == "capture_failed", $"after three failed refreshes the session ends cleanly ({endedWith ?? "still running"})");
    await coordinator.DisposeAsync();
}

Console.WriteLine(failures == 0 ? "game-companion: all checks passed" : $"game-companion: {failures} check(s) failed");
return failures == 0 ? 0 : 1;

static GameObservation Raw(string scene, double salience, double confidence, string summary, bool dialogue = false, bool cutscene = false, bool? dead = null) =>
    new(scene, summary, [summary], new GamePlayerState("medium", dead), dialogue, cutscene, salience, confidence, []);

static GameObserverResult Obs(string scene, double salience, double confidence, string summary, bool dialogue = false, bool cutscene = false, bool? dead = null) =>
    Result(Raw(scene, salience, confidence, summary, dialogue, cutscene, dead), DateTimeOffset.UtcNow, 1);

static GameObserverResult Result(GameObservation observation, DateTimeOffset at, long frame) =>
    new(Guid.NewGuid().ToString("N"), at, observation, 100, 200, 2, frame - 1, frame);

/// <summary>Produces small frames every 150 ms unless frozen; a refresh unfreezes it (like WGC sending a fresh frame).</summary>
internal sealed class FakeSource : IGameFrameSource
{
    private readonly CancellationTokenSource _stop = new();
    private readonly Queue<GameTemporalFrame> _frames = new();
    private long _id;
    private long _lastTicks;
    private bool _frozenObserved;

    public event EventHandler<GameTemporalFrame>? FrameSelected;
    public event EventHandler<string>? CaptureEnded;
    public bool Frozen { get; set; }
    public bool RefreshedDuringFreeze { get; set; }
    public bool RefreshWorks { get; init; } = true;
    public int FramesAfterFreeze { get; private set; }
    public IReadOnlyList<GameTemporalFrame> TemporalFrames { get { lock (_frames) return _frames.ToArray(); } }
    public long CapturedFrames => Interlocked.Read(ref _id);
    public long AnalyzedFrames => CapturedFrames;
    public long SelectedFrames => CapturedFrames;
    public double CaptureFramesPerSecond => 6.6;
    public double AnalysisFramesPerSecond => 6.6;
    public DateTimeOffset? LastFrameAt => _lastTicks == 0 ? null : new DateTimeOffset(Interlocked.Read(ref _lastTicks), TimeSpan.Zero);

    public void Start() => _ = Task.Run(async () =>
    {
        while (!_stop.IsCancellationRequested)
        {
            if (!Frozen)
            {
                long id = Interlocked.Increment(ref _id);
                GameTemporalFrame frame = new(id, DateTimeOffset.UtcNow, 4, 4, new byte[64],
                    new GameFrameAnalysis(id, DateTimeOffset.UtcNow, 1, 0.1, 0.1, 0.2, id == 1), id % 25 == 0 ? "major_scene_change" : "active_interval");
                lock (_frames)
                {
                    _frames.Enqueue(frame);
                    while (_frames.Count > 4)
                        _frames.Dequeue();
                }
                Interlocked.Exchange(ref _lastTicks, DateTimeOffset.UtcNow.UtcTicks);
                if (_frozenObserved)
                    FramesAfterFreeze++;
                FrameSelected?.Invoke(this, frame);
            }
            else
            {
                _frozenObserved = true;
            }
            try { await Task.Delay(150, _stop.Token); } catch (OperationCanceledException) { }
        }
    });

    public void SetPaused(bool paused) { }

    public Task StopAsync(string reason)
    {
        _stop.Cancel();
        CaptureEnded?.Invoke(this, reason);
        return Task.CompletedTask;
    }

    public Task<bool> RefreshAsync()
    {
        if (!RefreshWorks)
            return Task.FromResult(false);
        if (Frozen)
        {
            RefreshedDuringFreeze = true;
            Frozen = false;
        }
        return Task.FromResult(true);
    }

    public ValueTask DisposeAsync()
    {
        _stop.Cancel();
        return ValueTask.CompletedTask;
    }
}

/// <summary>Slow and flaky: 100-900 ms, 12% errors, 4% hangs that time out, and a full outage on demand.</summary>
internal sealed class FakeObserver : IGameVisionObserver
{
    private readonly Random _random = new(7);
    private int _calls;
    private bool _outageSeen;
    public bool Outage { get; set; }
    public int CallsAfterOutage { get; private set; }

    public async Task<GameObserverResult> AnalyzeFramesAsync(IReadOnlyList<GameTemporalFrame> frames, GameSessionState previousState, CancellationToken cancellationToken)
    {
        int call = Interlocked.Increment(ref _calls);
        if (Outage)
        {
            _outageSeen = true;
            await Task.Delay(50, cancellationToken);
            throw new HttpRequestException("503 vision service unavailable");
        }
        if (_outageSeen)
            CallsAfterOutage++;
        double roll;
        int latency;
        lock (_random)
        {
            roll = _random.NextDouble();
            latency = _random.Next(100, 900);
        }
        if (roll < 0.04)
        {
            await Task.Delay(2000, cancellationToken);
            throw new TimeoutException("vision request timed out");
        }
        await Task.Delay(latency, cancellationToken);
        if (roll < 0.16)
            throw new HttpRequestException("transient vision error");
        string[] scenes = ["exploration", "battle", "exploration", "dialogue", "menu", "battle", "death", "boss_battle"];
        string scene = scenes[call % scenes.Length];
        GameObservation observation = new(scene, $"{scene} moment {call}", [$"{scene} event {call}"],
            new GamePlayerState("medium", scene == "death"), scene == "dialogue", false, 0.3 + (call % 5) * 0.15, 0.85, []);
        return new GameObserverResult(Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow, observation, latency * 0.8, latency,
            frames.Count, frames[0].CaptureFrameId, frames[^1].CaptureFrameId);
    }

    public void Dispose() { }
}
