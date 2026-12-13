using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Firefly.Companion.Game;

/// <summary>
/// Runs one game (or video) companion session for as long as the user plays.
///
/// A single orchestrator loop decides when to look at the screen: up to
/// <see cref="GameCompanionOptions.VisionConcurrency"/> vision requests run in parallel at the
/// configured interval, also on static screens (Windows Graphics Capture sends no frames when
/// nothing changes). Results that arrive out of order are skipped as superseded instead of
/// starving the pipeline. Repeated vision failures open a circuit breaker with backoff; a capture
/// that stops delivering frames is refreshed, and the session ends cleanly only after repeated
/// refresh failures. Speaking never blocks the vision slots, and a story memory keeps the
/// session's history so long sessions stay coherent.
/// </summary>
internal sealed partial class GameCompanionCoordinator : IAsyncDisposable
{
    private static readonly TimeSpan OrchestratorTick = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan HealthEvery = TimeSpan.FromSeconds(60);
    private readonly object _gate = new();
    private readonly SemaphoreSlim _stopGate = new(1, 1);
    private readonly string _sessionId;
    private readonly GameCompanionOptions _options;
    private readonly GameCompanionDiagnostics _diagnostics;
    private readonly IGameVisionObserver _observer;
    private readonly IGameFrameSource _capture;
    private readonly GameSessionStateReducer _stateReducer = new();
    private readonly GameCommentaryPolicy _policy = new();
    private readonly GameStoryMemory _story;
    private readonly GameRuntimeTuning _tuning;
    private readonly Func<bool> _isUserSpeaking;
    private readonly Func<bool> _isCompanionBusy;
    private readonly Func<DateTimeOffset?> _lastUserTurnAt;
    private readonly Func<GameCommentaryRequest, CancellationToken, Task<string?>> _speakCommentary;
    private readonly CancellationTokenSource _lifetimeCancellation = new();
    private readonly List<Task> _inFlight = [];
    private Task? _orchestrator;
    private DateTimeOffset _startedAt;
    private DateTimeOffset _lastVisionRequestAt = DateTimeOffset.MinValue;
    private DateTimeOffset _lastRefreshAt = DateTimeOffset.MinValue;
    private DateTimeOffset _lastHealthAt = DateTimeOffset.MinValue;
    private DateTimeOffset? _breakerOpenUntil;
    private long _lastRequestedFrameId;
    private long _lastAppliedFrameId;
    private long _lastMajorFrameId;
    private long _visionCalls;
    private long _visionSucceeded;
    private long _visionFailed;
    private long _visionSuperseded;
    private double _averageVisionMs;
    private int _consecutiveVisionFailures;
    private int _breakerTrips;
    private int _captureRefreshes;
    private int _consecutiveRefreshFailures;
    private int _speaking;
    private bool _running;
    private bool _paused;
    private double _lastSalience;
    private double _lastPolicyScore;
    private string _lastDecision = "waiting_for_observation";
    private string _windowName = string.Empty;

    /// <summary>Testable core: any frame source and observer, with timing scaled by <paramref name="tuning"/>.</summary>
    internal GameCompanionCoordinator(
        GameCompanionOptions options,
        IGameVisionObserver observer,
        IGameFrameSource capture,
        GameCompanionDiagnostics diagnostics,
        Func<bool> isUserSpeaking,
        Func<bool> isCompanionBusy,
        Func<GameCommentaryRequest, CancellationToken, Task<string?>> speakCommentary,
        Func<DateTimeOffset?>? lastUserTurnAt = null,
        Func<string, string, CancellationToken, Task<string>>? summarize = null,
        GameRuntimeTuning? tuning = null,
        string? sessionId = null)
    {
        _sessionId = sessionId ?? Guid.NewGuid().ToString("N");
        _options = options;
        _observer = observer;
        _capture = capture;
        _diagnostics = diagnostics;
        _isUserSpeaking = isUserSpeaking;
        _isCompanionBusy = isCompanionBusy;
        _speakCommentary = speakCommentary;
        _lastUserTurnAt = lastUserTurnAt ?? (() => null);
        _tuning = tuning ?? GameRuntimeTuning.Default;
        _story = new GameStoryMemory(summarize, DateTimeOffset.UtcNow, _tuning.StorySummaryEvery, _tuning.Scale(_tuning.StorySummaryAtLeastEvery));
        _capture.FrameSelected += OnFrameSelected;
        _capture.CaptureEnded += OnCaptureEnded;
    }

    public event EventHandler<GameCompanionSnapshot>? SnapshotChanged;
    public event EventHandler<string>? SessionEnded;

    public string SessionId => _sessionId;
    public bool IsRunning => _running;
    public bool IsPaused => _paused;
    public string WindowName => _windowName;
    public GameStoryMemory Story => _story;
    public int CommentaryCount => _policy.SpokenCount;

    public string BuildConversationContext() =>
        GameCommentaryContextComposer.BuildConversationContext(_stateReducer.Current, _options, _story.BuildContext(DateTimeOffset.UtcNow));

    /// <summary>One sentence for long-term memory when the session ends (empty for short sessions).</summary>
    public string BuildEpisode() => _story.BuildEpisode(_windowName, DateTimeOffset.UtcNow);

    /// <summary>Starts the orchestrator for a frame source that is already delivering frames.</summary>
    internal void StartOrchestrator(string windowName)
    {
        _windowName = windowName;
        _startedAt = DateTimeOffset.UtcNow;
        _running = true;
        _paused = false;
        _diagnostics.Write("commentary_policy_config", _sessionId, new
        {
            window = windowName,
            preset = _options.CommentaryMode.ToString(),
            custom_frequency_enabled = _options.CustomFrequencyEnabled,
            target_interval_seconds = _options.TargetIntervalSeconds,
            minimum_interval_seconds = _options.MinimumIntervalSeconds,
            vision_interval_seconds = _options.EffectiveVisionIntervalSeconds,
            vision_concurrency = _options.VisionConcurrency,
            talk_during_cutscenes = _options.TalkDuringCutscenes,
            experimental_always_respond = _options.ExperimentalAlwaysRespond,
        });
        _orchestrator = Task.Run(() => RunAsync(_lifetimeCancellation.Token));
        PublishSnapshot();
    }

    public void SetPaused(bool paused)
    {
        if (!_running || _paused == paused)
            return;
        _paused = paused;
        _capture.SetPaused(paused);
        _lastDecision = paused ? "paused" : "resumed_waiting_for_event";
        PublishSnapshot();
    }

    public async Task StopAsync(string reason = "user_stop")
    {
        await _stopGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!_running && _orchestrator is null)
                return;
            _running = false;
            _paused = false;
            _lifetimeCancellation.Cancel();
            Task[] pending;
            lock (_gate)
                pending = [.. _inFlight, .. _orchestrator is null ? Array.Empty<Task>() : [_orchestrator]];
            await _capture.StopAsync(reason).ConfigureAwait(false);
            try
            {
                await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is OperationCanceledException or TimeoutException)
            {
            }
            _orchestrator = null;
            _lastDecision = $"stopped:{reason}";
            WriteHealth("session_health_final");
            PublishSnapshot();
            SessionEnded?.Invoke(this, reason);
        }
        finally
        {
            _stopGate.Release();
        }
    }

    // ------------------------------------------------------------------ orchestrator

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        DateTimeOffset lastPublish = DateTimeOffset.MinValue;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                DateTimeOffset now = DateTimeOffset.UtcNow;
                await WatchCaptureAsync(now).ConfigureAwait(false);
                if (!_running)
                    break;
                if (!_paused)
                    TryStartVisionRequest(now);
                if (now - _lastHealthAt >= _tuning.Scale(HealthEvery))
                {
                    _lastHealthAt = now;
                    WriteHealth("session_health");
                }
                if (now - lastPublish >= TimeSpan.FromSeconds(2))
                {
                    lastPublish = now;
                    PublishSnapshot();
                }
                await Task.Delay(_tuning.Scale(OrchestratorTick), cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                // the orchestrator must survive anything a single iteration throws
                _diagnostics.Write("orchestrator_error", _sessionId, new { error = exception.Message });
                await Task.Delay(TimeSpan.FromSeconds(1), CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Refreshes a capture that stopped delivering frames; ends the session after repeated failures.</summary>
    private async Task WatchCaptureAsync(DateTimeOffset now)
    {
        if (_paused)
            return;
        DateTimeOffset lastFrame = _capture.LastFrameAt ?? _startedAt;
        if (now - lastFrame < _tuning.Scale(_tuning.FrameStall) || now - _lastRefreshAt < _tuning.Scale(_tuning.RefreshEvery))
            return;
        _lastRefreshAt = now;
        bool refreshed = await _capture.RefreshAsync().ConfigureAwait(false);
        _captureRefreshes++;
        _consecutiveRefreshFailures = refreshed ? 0 : _consecutiveRefreshFailures + 1;
        _diagnostics.Write(refreshed ? "capture_refresh" : "capture_refresh_failed", _sessionId, new
        {
            seconds_without_frames = Math.Round((now - lastFrame).TotalSeconds),
            consecutive_failures = _consecutiveRefreshFailures,
        });
        if (_consecutiveRefreshFailures >= 3)
            _ = StopAsync("capture_failed");
    }

    private void TryStartVisionRequest(DateTimeOffset now)
    {
        IReadOnlyList<GameTemporalFrame> frames = _capture.TemporalFrames;
        if (frames.Count < 2)
            return;
        if (_breakerOpenUntil is DateTimeOffset open && now < open)
            return;
        long newest = frames[^1].CaptureFrameId;
        bool major = Interlocked.Read(ref _lastMajorFrameId) > _lastRequestedFrameId;
        TimeSpan interval = _tuning.Scale(TimeSpan.FromSeconds(_options.EffectiveVisionIntervalSeconds));
        TimeSpan sinceLast = now - _lastVisionRequestAt;
        bool due = major ? sinceLast >= _tuning.Scale(TimeSpan.FromSeconds(2)) : sinceLast >= interval;
        // unchanged screen: still look now and then, so a paused or slow scene keeps company too
        bool stale = newest <= _lastRequestedFrameId;
        if (!due || stale && sinceLast < TimeSpan.FromTicks(Math.Max(interval.Ticks * 3, _tuning.Scale(TimeSpan.FromSeconds(30)).Ticks)))
            return;
        lock (_gate)
        {
            _inFlight.RemoveAll(task => task.IsCompleted);
            if (_inFlight.Count >= Math.Clamp(_options.VisionConcurrency, 1, 4))
                return;
            _lastVisionRequestAt = now;
            _lastRequestedFrameId = newest;
            GameTemporalFrame[] snapshot = frames.ToArray();
            _inFlight.Add(Task.Run(() => RunVisionAsync(snapshot)));
        }
    }

    private async Task RunVisionAsync(IReadOnlyList<GameTemporalFrame> frames)
    {
        CancellationToken cancellationToken = _lifetimeCancellation.Token;
        long call = Interlocked.Increment(ref _visionCalls);
        _diagnostics.Write("observer_request", _sessionId, new
        {
            observer_request = call,
            frame_count = frames.Count,
            oldest_frame_id = frames[0].CaptureFrameId,
            newest_frame_id = frames[^1].CaptureFrameId,
            newest_selection_reason = frames[^1].SelectionReason,
        });
        GameObserverResult result;
        try
        {
            result = await _observer.AnalyzeFramesAsync(frames, _stateReducer.Current, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception exception)
        {
            RecordVisionFailure(exception.Message);
            return;
        }
        RecordVisionSuccess(result.TotalMilliseconds);
        if (!_running || _paused)
            return;

        GameSessionState state;
        lock (_gate)
        {
            if (result.NewestFrameId <= _lastAppliedFrameId)
            {
                // a parallel request with newer frames already answered
                Interlocked.Increment(ref _visionSuperseded);
                _diagnostics.Write("observation_superseded", _sessionId, new { observation_id = result.ObservationId, newest_frame_id = result.NewestFrameId });
                return;
            }
            _lastAppliedFrameId = result.NewestFrameId;
            state = _stateReducer.Apply(result);
        }
        _story.Add(result);
        _story.MaybeSummarize(DateTimeOffset.UtcNow, cancellationToken);
        _lastSalience = result.Observation.Salience;
        _diagnostics.Write("observer_result", _sessionId, new
        {
            observation_id = result.ObservationId,
            observer_latency_ms = result.TotalMilliseconds,
            observation_type = result.Observation.SceneType,
            scene_summary = result.Observation.SceneSummary,
            visible_events = result.Observation.VisibleEvents,
            salience = result.Observation.Salience,
            confidence = result.Observation.Confidence,
            death_count = state.DeathCount,
        });
        await ConsiderCommentaryAsync(result, state, cancellationToken).ConfigureAwait(false);
        PublishSnapshot();
    }

    private async Task ConsiderCommentaryAsync(GameObserverResult result, GameSessionState state, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _speaking) == 1)
        {
            _lastDecision = "already_speaking";
            return;
        }
        GameCommentaryDecision decision = _policy.Evaluate(
            result, state, _options, _isUserSpeaking(), _isCompanionBusy(), DateTimeOffset.UtcNow, _lastUserTurnAt());
        _lastPolicyScore = decision.Score;
        _lastDecision = decision.Accepted ? "accepted_waiting_for_character" : decision.Reason;
        _diagnostics.Write("commentary_candidate", _sessionId, new
        {
            observation_id = result.ObservationId,
            candidate_id = decision.CandidateId,
            policy_score = decision.Score,
            accepted = decision.Accepted,
            reason = decision.Reason,
            recommendation = decision.Recommendation,
        });
        if (!decision.Accepted || Interlocked.CompareExchange(ref _speaking, 1, 0) != 0)
            return;
        try
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            GameCommentaryRequest request = GameCommentaryContextComposer.Build(
                _sessionId, result, state, decision, _options, _story.BuildContext(now), now - result.ObservedAt);
            string? response = await _speakCommentary(request, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(response))
            {
                _lastDecision = "character_turn_not_started_or_skipped";
                return;
            }
            DateTimeOffset spokenAt = DateTimeOffset.UtcNow;
            _policy.MarkSpoken(decision, spokenAt);
            _story.AddSpoken(spokenAt, response);
            _lastDecision = "commentary_spoken";
            _diagnostics.Write("commentary_spoken", _sessionId, new
            {
                observation_id = result.ObservationId,
                candidate_id = decision.CandidateId,
                reason = decision.Reason,
                recommendation = decision.Recommendation,
                character_response = response,
            });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _lastDecision = "commentary_error";
            _diagnostics.Write("commentary_error", _sessionId, new { error = exception.Message });
        }
        finally
        {
            Volatile.Write(ref _speaking, 0);
        }
    }

    private void RecordVisionSuccess(double milliseconds)
    {
        Interlocked.Increment(ref _visionSucceeded);
        lock (_gate)
        {
            _consecutiveVisionFailures = 0;
            _breakerTrips = 0;
            _breakerOpenUntil = null;
            _averageVisionMs = _averageVisionMs <= 0 ? milliseconds : _averageVisionMs * 0.8 + milliseconds * 0.2;
        }
    }

    private void RecordVisionFailure(string error)
    {
        Interlocked.Increment(ref _visionFailed);
        DateTimeOffset? openUntil = null;
        lock (_gate)
        {
            _consecutiveVisionFailures++;
            if (_consecutiveVisionFailures >= 3)
            {
                double seconds = Math.Min(160, 20 * Math.Pow(2, _breakerTrips));
                _breakerTrips++;
                _consecutiveVisionFailures = 0;
                _breakerOpenUntil = DateTimeOffset.UtcNow + _tuning.Scale(TimeSpan.FromSeconds(seconds));
                openUntil = _breakerOpenUntil;
            }
        }
        _lastDecision = "vision_error";
        _diagnostics.Write("pipeline_error", _sessionId, new { error });
        if (openUntil is DateTimeOffset until)
            _diagnostics.Write("vision_breaker_open", _sessionId, new { until, trips = _breakerTrips });
    }

    private void OnFrameSelected(object? sender, GameTemporalFrame frame)
    {
        if (frame.SelectionReason == "major_scene_change")
            Interlocked.Exchange(ref _lastMajorFrameId, frame.CaptureFrameId);
    }

    private void OnCaptureEnded(object? sender, string reason)
    {
        if (reason == "window_closed" && _running)
            _ = StopAsync(reason);
    }

    public GameCompanionHealth Health
    {
        get
        {
            lock (_gate)
            {
                return new GameCompanionHealth(
                    _capture.LastFrameAt,
                    Interlocked.Read(ref _visionSucceeded),
                    Interlocked.Read(ref _visionFailed),
                    Interlocked.Read(ref _visionSuperseded),
                    _averageVisionMs,
                    _inFlight.Count(task => !task.IsCompleted),
                    _breakerOpenUntil,
                    _captureRefreshes,
                    _policy.SpokenCount,
                    _story.StorySoFar);
            }
        }
    }

    private void WriteHealth(string name)
    {
        GameCompanionHealth health = Health;
        _diagnostics.Write(name, _sessionId, new
        {
            minutes = Math.Round((DateTimeOffset.UtcNow - _startedAt).TotalMinutes, 1),
            captured_frames = _capture.CapturedFrames,
            last_frame_seconds_ago = health.LastFrameAt is DateTimeOffset frame ? Math.Round((DateTimeOffset.UtcNow - frame).TotalSeconds) : -1,
            vision_succeeded = health.VisionSucceeded,
            vision_failed = health.VisionFailed,
            vision_superseded = health.VisionSuperseded,
            vision_average_ms = Math.Round(health.AverageVisionMilliseconds),
            breaker_open = health.BreakerOpenUntil is DateTimeOffset until && until > DateTimeOffset.UtcNow,
            capture_refreshes = health.CaptureRefreshes,
            commentary = health.CommentaryCount,
            story_moments = _story.MomentCount,
            story_summary_failures = _story.SummaryFailures,
            story_chars = health.Story.Length,
        });
    }

    private void PublishSnapshot()
    {
        GameSessionState state = _stateReducer.Current;
        SnapshotChanged?.Invoke(this, new GameCompanionSnapshot(
            _sessionId,
            _windowName,
            _running,
            _paused,
            _capture.CapturedFrames,
            _capture.AnalyzedFrames,
            _capture.SelectedFrames,
            _capture.CaptureFramesPerSecond,
            _capture.AnalysisFramesPerSecond,
            Interlocked.Read(ref _visionCalls),
            state.CurrentScene,
            state.DeathCount,
            _lastSalience,
            _lastPolicyScore,
            _lastDecision,
            _policy.GetNextAllowedAt(_options)) { Health = Health });
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync("dispose").ConfigureAwait(false);
        _capture.FrameSelected -= OnFrameSelected;
        _capture.CaptureEnded -= OnCaptureEnded;
        await _capture.DisposeAsync().ConfigureAwait(false);
        _observer.Dispose();
        _diagnostics.Dispose();
        _lifetimeCancellation.Dispose();
        _stopGate.Dispose();
    }
}

/// <summary>Timing knobs; tests shrink them with <see cref="TimeScale"/> to simulate hours in seconds.</summary>
internal sealed record GameRuntimeTuning(
    double TimeScale,
    TimeSpan FrameStall,
    TimeSpan RefreshEvery,
    int StorySummaryEvery,
    TimeSpan StorySummaryAtLeastEvery)
{
    public static GameRuntimeTuning Default { get; } = new(1, TimeSpan.FromSeconds(25), TimeSpan.FromSeconds(45), 8, TimeSpan.FromMinutes(4));

    public TimeSpan Scale(TimeSpan span) => TimeSpan.FromTicks((long)(span.Ticks * TimeScale));
}
