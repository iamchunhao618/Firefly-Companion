using Firefly.GameCaptureProbe.Core;

namespace Firefly.GameCaptureProbe.Observer;

public sealed class GameObserverCoordinator : IDisposable
{
    private static readonly TimeSpan MinimumRequestInterval = TimeSpan.FromSeconds(4);
    private readonly ProbeDiagnostics _diagnostics;
    private readonly string _sessionId;
    private readonly GameObserverClient _client;
    private readonly GameSessionStateReducer _stateReducer = new();
    private readonly SemaphoreSlim _singleWriter = new(1, 1);
    private readonly CancellationTokenSource _cancellation = new();
    private readonly object _requestGate = new();
    private CancellationTokenSource? _activeRequestCancellation;
    private DateTimeOffset _lastRequestAt = DateTimeOffset.MinValue;
    private volatile bool _enabled;
    private volatile bool _disposed;

    public GameObserverCoordinator(ProbeDiagnostics diagnostics, ObserverSettings settings, string sessionId)
    {
        _diagnostics = diagnostics;
        _sessionId = sessionId;
        _client = new GameObserverClient(settings.BaseUrl, settings.ApiKey, settings.Model);
    }

    public bool Enabled
    {
        get => _enabled;
        set
        {
            _enabled = value;
            if (!value)
            {
                lock (_requestGate)
                    _activeRequestCancellation?.Cancel();
            }
        }
    }

    public event EventHandler<GameObserverResult>? ObservationCompleted;
    public event EventHandler<GameSessionState>? StateChanged;
    public event EventHandler<string>? ObservationFailed;

    public void OnFrameSelected(IReadOnlyList<TemporalFrame> frames)
    {
        if (!_enabled || _disposed || frames.Count < 2)
            return;
        if (DateTimeOffset.UtcNow - _lastRequestAt < MinimumRequestInterval)
            return;
        if (!_singleWriter.Wait(0))
            return;

        _lastRequestAt = DateTimeOffset.UtcNow;
        _ = ObserveAsync(frames.ToArray());
    }

    private async Task ObserveAsync(IReadOnlyList<TemporalFrame> frames)
    {
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        CancellationTokenSource requestCancellation = CancellationTokenSource.CreateLinkedTokenSource(_cancellation.Token);
        lock (_requestGate)
            _activeRequestCancellation = requestCancellation;
        try
        {
            byte[] contactSheet = TemporalContactSheetBuilder.Build(frames);
            _diagnostics.Write("observer_request", new
            {
                session_id = _sessionId,
                frame_count = frames.Count,
                contact_sheet_bytes = contactSheet.Length,
                oldest_frame_id = frames[0].CaptureFrameId,
                newest_frame_id = frames[^1].CaptureFrameId
            });
            GameObserverResult result = await _client.AnalyzeAsync(contactSheet, frames.Count, requestCancellation.Token).ConfigureAwait(false);
            if (!_enabled || _disposed)
                return;
            GameSessionState state = _stateReducer.Apply(result);
            _diagnostics.Write("observer_result", new
            {
                session_id = _sessionId,
                observation_id = result.ObservationId,
                observer_latency_ms = result.TotalMilliseconds,
                observation_type = result.Observation.SceneType,
                salience = result.Observation.Salience,
                confidence = result.Observation.Confidence,
                death_count = state.DeathCount
            });
            ObservationCompleted?.Invoke(this, result);
            StateChanged?.Invoke(this, state);
        }
        catch (OperationCanceledException) when (requestCancellation.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _diagnostics.Write("observer_error", new
            {
                session_id = _sessionId,
                latency_ms = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                error = exception.Message
            });
            ObservationFailed?.Invoke(this, exception.Message);
        }
        finally
        {
            lock (_requestGate)
            {
                if (ReferenceEquals(_activeRequestCancellation, requestCancellation))
                    _activeRequestCancellation = null;
            }
            requestCancellation.Dispose();
            _singleWriter.Release();
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _enabled = false;
        _cancellation.Cancel();
        lock (_requestGate)
            _activeRequestCancellation?.Cancel();
        _client.Dispose();
    }
}
