using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.Graphics.Capture;

namespace Firefly.Companion.Game;

internal sealed class GameCompanionCoordinator : IAsyncDisposable
{
    private static readonly TimeSpan StableObservationInterval = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ActiveObservationInterval = TimeSpan.FromSeconds(12);
    private readonly object _gate = new();
    private readonly SemaphoreSlim _stopGate = new(1, 1);
    private readonly string _sessionId = Guid.NewGuid().ToString("N");
    private readonly GameCompanionOptions _options;
    private readonly GameCompanionDiagnostics _diagnostics;
    private readonly IGameVisionObserver _observer;
    private readonly GameCaptureSession _capture;
    private readonly GameSessionStateReducer _stateReducer = new();
    private readonly GameCommentaryPolicy _policy = new();
    private readonly Func<bool> _isUserSpeaking;
    private readonly Func<bool> _isCompanionBusy;
    private readonly Func<GameCommentaryRequest, CancellationToken, Task<string?>> _speakCommentary;
    private readonly CancellationTokenSource _lifetimeCancellation = new();
    private CancellationTokenSource? _activePipelineCancellation;
    private Task? _activePipelineTask;
    private IReadOnlyList<GameTemporalFrame>? _pendingMajorFrames;
    private DateTimeOffset _lastVisionRequestAt = DateTimeOffset.MinValue;
    private long _lastMajorFrameId;
    private long _visionCalls;
    private bool _pipelineRunning;
    private bool _running;
    private bool _paused;
    private double _lastSalience;
    private double _lastPolicyScore;
    private string _lastDecision = "waiting_for_observation";
    private string _windowName = string.Empty;

    public GameCompanionCoordinator(
        CompanionSettings settings,
        GameCompanionOptions options,
        Func<bool> isUserSpeaking,
        Func<bool> isCompanionBusy,
        Func<GameCommentaryRequest, CancellationToken, Task<string?>> speakCommentary)
    {
        if (!settings.IsVisionConfigured)
            throw new InvalidOperationException("Game Companion requires a configured Vision provider.");
        _options = options;
        _isUserSpeaking = isUserSpeaking;
        _isCompanionBusy = isCompanionBusy;
        _speakCommentary = speakCommentary;
        _diagnostics = new GameCompanionDiagnostics(settings.ProjectRoot);
        _observer = new OpenAICompatibleGameVisionObserver(settings);
        _capture = new GameCaptureSession(_sessionId, _diagnostics);
        _capture.FrameSelected += OnFrameSelected;
        _capture.CaptureEnded += OnCaptureEnded;
    }

    public event EventHandler<GameCompanionSnapshot>? SnapshotChanged;
    public event EventHandler<string>? SessionEnded;

    public string SessionId => _sessionId;
    public bool IsRunning => _running;
    public bool IsPaused => _paused;

    public string BuildConversationContext() =>
        GameCommentaryContextComposer.BuildConversationContext(_stateReducer.Current, _options);

    public async Task StartAsync(GraphicsCaptureItem item, CancellationToken cancellationToken = default)
    {
        if (_running)
            throw new InvalidOperationException("Game Companion is already running.");
        _windowName = item.DisplayName;
        _running = true;
        _paused = false;
        try
        {
            await _capture.StartAsync(item, cancellationToken).ConfigureAwait(false);
            _diagnostics.Write("commentary_policy_config", _sessionId, new
            {
                custom_frequency_enabled = _options.CustomFrequencyEnabled,
                target_interval_seconds = _options.TargetIntervalSeconds,
                minimum_interval_seconds = _options.MinimumIntervalSeconds,
                maximum_per_ten_minutes = _options.MaximumPerTenMinutes,
                minimum_score = _options.MinimumScore,
                experimental_always_respond = _options.ExperimentalAlwaysRespond,
                experimental_disable_stale_rejection = _options.ExperimentalDisableStaleRejection,
                preset = _options.CommentaryMode.ToString()
            });
            PublishSnapshot();
        }
        catch
        {
            _running = false;
            throw;
        }
    }

    public void SetPaused(bool paused)
    {
        if (!_running || _paused == paused)
            return;
        _paused = paused;
        _capture.SetPaused(paused);
        if (paused)
        {
            lock (_gate)
            {
                _pendingMajorFrames = null;
                _activePipelineCancellation?.Cancel();
            }
            _lastDecision = "paused";
        }
        else
        {
            _lastDecision = "resumed_waiting_for_event";
        }
        PublishSnapshot();
    }

    public async Task StopAsync(string reason = "user_stop")
    {
        await _stopGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!_running && _activePipelineTask is null)
                return;
            _running = false;
            _paused = false;
            _lifetimeCancellation.Cancel();
            Task? pipeline;
            lock (_gate)
            {
                _pendingMajorFrames = null;
                _activePipelineCancellation?.Cancel();
                pipeline = _activePipelineTask;
            }
            await _capture.StopAsync(reason).ConfigureAwait(false);
            if (pipeline is not null)
            {
                try
                {
                    await pipeline.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
            }
            _lastDecision = $"stopped:{reason}";
            PublishSnapshot();
            SessionEnded?.Invoke(this, reason);
        }
        finally
        {
            _stopGate.Release();
        }
    }

    private void OnFrameSelected(object? sender, GameTemporalFrame frame)
    {
        if (!_running || _paused)
            return;
        IReadOnlyList<GameTemporalFrame> frames = _capture.TemporalFrames;
        if (frame.SelectionReason == "major_scene_change")
            Interlocked.Exchange(ref _lastMajorFrameId, frame.CaptureFrameId);
        PublishSnapshot();
        TryStartPipeline(frames, frame.SelectionReason == "major_scene_change");
    }

    private void TryStartPipeline(IReadOnlyList<GameTemporalFrame> frames, bool major)
    {
        if (!_running || _paused || frames.Count < 2)
            return;
        lock (_gate)
        {
            if (_pipelineRunning)
            {
                if (major)
                    _pendingMajorFrames = frames.ToArray();
                return;
            }

            TimeSpan elapsed = DateTimeOffset.UtcNow - _lastVisionRequestAt;
            string newestReason = frames[^1].SelectionReason;
            TimeSpan minimumInterval = ResolveObservationInterval(newestReason);
            if (_visionCalls > 0 && !major && elapsed < minimumInterval)
                return;

            _pipelineRunning = true;
            _lastVisionRequestAt = DateTimeOffset.UtcNow;
            _activePipelineTask = RunPipelineAsync(frames.ToArray());
        }
    }

    private async Task RunPipelineAsync(IReadOnlyList<GameTemporalFrame> frames)
    {
        CancellationTokenSource pipelineCancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCancellation.Token);
        lock (_gate)
            _activePipelineCancellation = pipelineCancellation;
        try
        {
            long visionCall = Interlocked.Increment(ref _visionCalls);
            _diagnostics.Write("observer_request", _sessionId, new
            {
                observer_request = visionCall,
                frame_count = frames.Count,
                oldest_frame_id = frames[0].CaptureFrameId,
                newest_frame_id = frames[^1].CaptureFrameId,
                newest_selection_reason = frames[^1].SelectionReason
            });
            PublishSnapshot();
            GameObserverResult result = await _observer.AnalyzeFramesAsync(
                frames,
                _stateReducer.Current,
                pipelineCancellation.Token).ConfigureAwait(false);
            if (!_running || _paused)
                return;

            long newestMajorFrame = Interlocked.Read(ref _lastMajorFrameId);
            string requestSelectionReason = frames[^1].SelectionReason;
            if (!_options.ExperimentalDisableStaleRejection &&
                GameObservationFreshnessPolicy.ShouldRejectAfterNewerMajorFrame(
                result.NewestFrameId,
                newestMajorFrame,
                requestSelectionReason))
            {
                _lastDecision = "stale_observation_after_major_event";
                _diagnostics.Write("observation_rejected", _sessionId, new
                {
                    observation_id = result.ObservationId,
                    reason = _lastDecision,
                    request_selection_reason = requestSelectionReason,
                    observation_newest_frame_id = result.NewestFrameId,
                    newest_major_frame_id = newestMajorFrame
                });
                PublishSnapshot();
                return;
            }

            GameSessionState state = _stateReducer.Apply(result);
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
                uncertainty = result.Observation.Uncertainty,
                death_count = state.DeathCount
            });

            GameCommentaryDecision decision = _policy.Evaluate(
                result,
                state,
                _options,
                _isUserSpeaking(),
                _isCompanionBusy(),
                DateTimeOffset.UtcNow);
            _lastPolicyScore = decision.Score;
            _lastDecision = decision.Accepted ? "accepted_waiting_for_character" : decision.Reason;
            _diagnostics.Write("commentary_candidate", _sessionId, new
            {
                observation_id = result.ObservationId,
                candidate_id = decision.CandidateId,
                policy_score = decision.Score,
                accepted = decision.Accepted,
                rejection_reason = decision.Accepted ? string.Empty : decision.Reason,
                recommendation = decision.Recommendation
            });
            PublishSnapshot();
            if (!decision.Accepted)
                return;

            if (_isUserSpeaking() || _isCompanionBusy())
            {
                _lastDecision = "dropped_before_character_turn_busy";
                _diagnostics.Write("commentary_rejected", _sessionId, new
                {
                    observation_id = result.ObservationId,
                    candidate_id = decision.CandidateId,
                    reason = _lastDecision
                });
                PublishSnapshot();
                return;
            }

            GameCommentaryRequest request = GameCommentaryContextComposer.Build(
                _sessionId,
                result,
                state,
                decision,
                _options);
            string? response = await _speakCommentary(request, pipelineCancellation.Token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(response))
            {
                _lastDecision = "character_turn_not_started";
                PublishSnapshot();
                return;
            }
            _policy.MarkSpoken(decision, DateTimeOffset.UtcNow);
            _lastDecision = "commentary_spoken";
            _diagnostics.Write("commentary_spoken", _sessionId, new
            {
                observation_id = result.ObservationId,
                candidate_id = decision.CandidateId,
                character_response = response,
                next_commentary_allowed_at = _policy.GetNextAllowedAt(_options)
            });
            PublishSnapshot();
        }
        catch (OperationCanceledException) when (pipelineCancellation.IsCancellationRequested)
        {
            _diagnostics.Write("pipeline_cancelled", _sessionId, new { });
        }
        catch (Exception exception)
        {
            _lastDecision = "pipeline_error";
            _diagnostics.Write("pipeline_error", _sessionId, new { error = exception.Message });
            PublishSnapshot();
        }
        finally
        {
            IReadOnlyList<GameTemporalFrame>? pending;
            lock (_gate)
            {
                if (ReferenceEquals(_activePipelineCancellation, pipelineCancellation))
                    _activePipelineCancellation = null;
                _pipelineRunning = false;
                _activePipelineTask = null;
                pending = _pendingMajorFrames;
                _pendingMajorFrames = null;
            }
            pipelineCancellation.Dispose();
            if (pending is not null && _running && !_paused)
                TryStartPipeline(pending, major: true);
        }
    }

    private void OnCaptureEnded(object? sender, string reason)
    {
        if (reason == "window_closed" && _running)
            _ = StopAsync(reason);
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
            _policy.GetNextAllowedAt(_options)));
    }

    private TimeSpan ResolveObservationInterval(string newestReason)
    {
        if (!_options.CustomFrequencyEnabled)
            return newestReason == "stable_heartbeat" ? StableObservationInterval : ActiveObservationInterval;

        double targetSeconds = Math.Clamp(_options.TargetIntervalSeconds, 10, 600);
        if (newestReason == "stable_heartbeat")
            return TimeSpan.FromSeconds(Math.Min(StableObservationInterval.TotalSeconds, targetSeconds));

        return TimeSpan.FromSeconds(Math.Min(
            ActiveObservationInterval.TotalSeconds,
            Math.Max(6, targetSeconds / 2)));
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
