using Microsoft.Graphics.Canvas;
using System.Diagnostics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace Firefly.GameCaptureProbe.Core;

public sealed record CaptureProbeSnapshot(
    string SessionId,
    string WindowName,
    string State,
    long CapturedFrames,
    long DroppedFrames,
    long AnalyzedFrames,
    long SelectedFrames,
    double CaptureFramesPerSecond,
    double AnalysisFramesPerSecond,
    double LastSceneChangeScore,
    string LastSelectionReason,
    int Width,
    int Height);

public sealed class GameCaptureProbeSession : IAsyncDisposable
{
    private sealed record PendingCaptureFrame(
        Direct3D11CaptureFrame Frame,
        long CaptureFrameId,
        DateTimeOffset CapturedAt);

    private static readonly TimeSpan AnalysisPeriod = TimeSpan.FromMilliseconds(200);
    private readonly ProbeDiagnostics _diagnostics;
    private readonly FrameAnalyzer _analyzer = new();
    private readonly AdaptiveSampler _sampler = new();
    private readonly TemporalFrameBuffer _temporalFrames = new(4);
    private readonly SemaphoreSlim _frameSignal = new(0, 1);
    private readonly SemaphoreSlim _stopGate = new(1, 1);
    private readonly Stopwatch _runtime = new();
    private readonly string _sessionId = Guid.NewGuid().ToString("N");
    private CancellationTokenSource? _cancellation;
    private Task? _worker;
    private CanvasDevice? _canvasDevice;
    private Direct3D11CaptureFramePool? _framePool;
    private GraphicsCaptureSession? _captureSession;
    private GraphicsCaptureItem? _captureItem;
    private PendingCaptureFrame? _latestFrame;
    private volatile bool _acceptFrames;
    private volatile bool _paused;
    private volatile bool _recreating;
    private int _width;
    private int _height;
    private long _capturedFrames;
    private long _droppedFrames;
    private long _analyzedFrames;
    private long _selectedFrames;
    private double _lastSceneChangeScore;
    private string _lastSelectionReason = "none";
    private string _state = "idle";

    public GameCaptureProbeSession(ProbeDiagnostics diagnostics)
    {
        _diagnostics = diagnostics;
    }

    public event EventHandler<CaptureProbeSnapshot>? SnapshotChanged;
    public event EventHandler<TemporalFrame>? FrameSelected;
    public event EventHandler<string>? SessionStopped;

    public string SessionId => _sessionId;

    public IReadOnlyList<TemporalFrame> TemporalFrames => _temporalFrames.Snapshot();

    public async Task StartAsync(GraphicsCaptureItem item, CancellationToken cancellationToken = default)
    {
        if (!GraphicsCaptureSession.IsSupported())
            throw new NotSupportedException("Windows.Graphics.Capture is not supported on this system.");
        if (_captureSession is not null)
            throw new InvalidOperationException("A capture session is already running.");

        cancellationToken.ThrowIfCancellationRequested();
        _captureItem = item;
        _width = Math.Max(1, item.Size.Width);
        _height = Math.Max(1, item.Size.Height);
        _canvasDevice = new CanvasDevice();
        _framePool = Direct3D11CaptureFramePool.CreateFreeThreaded(
            _canvasDevice,
            DirectXPixelFormat.B8G8R8A8UIntNormalized,
            2,
            item.Size);
        _captureSession = _framePool.CreateCaptureSession(item);
        try
        {
            _captureSession.IsCursorCaptureEnabled = false;
        }
        catch
        {
            // Cursor capture control is not available on every supported Windows build.
        }

        _cancellation = new CancellationTokenSource();
        _acceptFrames = true;
        _paused = false;
        _state = "capturing";
        _framePool.FrameArrived += OnFrameArrived;
        item.Closed += OnCaptureItemClosed;
        _worker = Task.Run(() => ProcessFramesAsync(_cancellation.Token));
        _runtime.Restart();
        _captureSession.StartCapture();
        _diagnostics.Write("session_started", new
        {
            session_id = _sessionId,
            selected_window = item.DisplayName,
            width = _width,
            height = _height,
            raw_frames_saved = false
        });
        PublishSnapshot();
        await Task.CompletedTask;
    }

    public void SetPaused(bool paused)
    {
        _paused = paused;
        if (paused)
        {
            PendingCaptureFrame? pending = Interlocked.Exchange(ref _latestFrame, null);
            if (pending is not null)
            {
                pending.Frame.Dispose();
                Interlocked.Increment(ref _droppedFrames);
            }
        }
        _state = paused ? "paused" : "capturing";
        _diagnostics.Write(paused ? "observation_paused" : "observation_resumed", new { session_id = _sessionId });
        PublishSnapshot();
    }

    public async Task StopAsync(string reason = "user_stop")
    {
        await _stopGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_captureSession is null && _framePool is null && _worker is null)
                return;

            _acceptFrames = false;
            _state = "stopping";
            GraphicsCaptureItem? item = _captureItem;
            Direct3D11CaptureFramePool? framePool = _framePool;
            GraphicsCaptureSession? captureSession = _captureSession;
            _captureItem = null;
            _framePool = null;
            _captureSession = null;

            if (framePool is not null)
                framePool.FrameArrived -= OnFrameArrived;
            if (item is not null)
                item.Closed -= OnCaptureItemClosed;
            captureSession?.Dispose();
            framePool?.Dispose();

            _cancellation?.Cancel();
            TrySignalWorker();
            Task? worker = _worker;
            _worker = null;
            if (worker is not null)
            {
                try
                {
                    await worker.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
            }

            Interlocked.Exchange(ref _latestFrame, null)?.Frame.Dispose();
            _cancellation?.Dispose();
            _cancellation = null;
            _canvasDevice?.Dispose();
            _canvasDevice = null;
            _temporalFrames.Clear();
            _runtime.Stop();
            _state = "stopped";
            _diagnostics.Write("session_stopped", new
            {
                session_id = _sessionId,
                reason,
                captured_frames = Interlocked.Read(ref _capturedFrames),
                dropped_frames = Interlocked.Read(ref _droppedFrames),
                analyzed_frames = Interlocked.Read(ref _analyzedFrames),
                selected_frames = Interlocked.Read(ref _selectedFrames)
            });
            PublishSnapshot();
            SessionStopped?.Invoke(this, reason);
        }
        finally
        {
            _stopGate.Release();
        }
    }

    private void OnFrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        Direct3D11CaptureFrame? frame = null;
        try
        {
            frame = sender.TryGetNextFrame();
            if (frame is null)
                return;
            long frameId = Interlocked.Increment(ref _capturedFrames);
            if (!_acceptFrames || _paused || _recreating)
            {
                Interlocked.Increment(ref _droppedFrames);
                frame.Dispose();
                return;
            }

            PendingCaptureFrame pending = new(frame, frameId, DateTimeOffset.UtcNow);
            PendingCaptureFrame? dropped = Interlocked.Exchange(ref _latestFrame, pending);
            frame = null;
            if (dropped is not null)
            {
                dropped.Frame.Dispose();
                Interlocked.Increment(ref _droppedFrames);
            }
            TrySignalWorker();
        }
        catch (ObjectDisposedException)
        {
            frame?.Dispose();
        }
        catch (Exception exception)
        {
            frame?.Dispose();
            _diagnostics.Write("frame_arrived_error", new { session_id = _sessionId, error = exception.Message });
        }
    }

    private async Task ProcessFramesAsync(CancellationToken cancellationToken)
    {
        DateTimeOffset nextAnalysisAt = DateTimeOffset.MinValue;
        while (!cancellationToken.IsCancellationRequested)
        {
            await _frameSignal.WaitAsync(cancellationToken).ConfigureAwait(false);
            TimeSpan delay = nextAnalysisAt - DateTimeOffset.UtcNow;
            if (delay > TimeSpan.Zero)
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);

            PendingCaptureFrame? pending = Interlocked.Exchange(ref _latestFrame, null);
            if (pending is null)
                continue;

            try
            {
                using (Direct3D11CaptureFrame frame = pending.Frame)
                {
                    int frameWidth = frame.ContentSize.Width;
                    int frameHeight = frame.ContentSize.Height;
                    if (frameWidth <= 0 || frameHeight <= 0)
                        continue;
                    if (frameWidth != _width || frameHeight != _height)
                    {
                        RecreateFramePool(frameWidth, frameHeight);
                        nextAnalysisAt = DateTimeOffset.UtcNow + AnalysisPeriod;
                        continue;
                    }

                    long frameId = pending.CaptureFrameId;
                    DateTimeOffset capturedAt = pending.CapturedAt;
                    using SoftwareBitmap source = await SoftwareBitmap.CreateCopyFromSurfaceAsync(
                        frame.Surface,
                        BitmapAlphaMode.Ignore);
                    using SoftwareBitmap converted = SoftwareBitmap.Convert(
                        source,
                        BitmapPixelFormat.Bgra8,
                        BitmapAlphaMode.Ignore);
                    CapturedPixels pixels = CopyPixels(frameId, capturedAt, converted);
                    FrameAnalysis analysis = _analyzer.Analyze(pixels);
                    SamplingDecision decision = _sampler.Decide(analysis);
                    Interlocked.Increment(ref _analyzedFrames);
                    _lastSceneChangeScore = analysis.SceneChangeScore;
                    _lastSelectionReason = decision.Reason;

                    if (decision.Selected)
                    {
                        byte[] resized = FrameAnalyzer.ResizeBgra(pixels.BgraPixels, pixels.Width, pixels.Height);
                        double scale = Math.Min(1d, Math.Min(320d / pixels.Width, 180d / pixels.Height));
                        int resizedWidth = Math.Max(1, (int)Math.Round(pixels.Width * scale));
                        int resizedHeight = Math.Max(1, (int)Math.Round(pixels.Height * scale));
                        TemporalFrame selected = new(
                            pixels.CaptureFrameId,
                            pixels.CapturedAt,
                            resizedWidth,
                            resizedHeight,
                            resized,
                            analysis);
                        _temporalFrames.Add(selected);
                        Interlocked.Increment(ref _selectedFrames);
                        _diagnostics.Write("frame_selected", new
                        {
                            session_id = _sessionId,
                            capture_frame_id = frameId,
                            scene_change_score = analysis.SceneChangeScore,
                            selection_reason = decision.Reason,
                            source_width = pixels.Width,
                            source_height = pixels.Height
                        });
                        FrameSelected?.Invoke(this, selected);
                    }

                    PublishSnapshot();
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                _diagnostics.Write("frame_processing_error", new
                {
                    session_id = _sessionId,
                    capture_frame_id = pending.CaptureFrameId,
                    error = exception.Message
                });
            }
            nextAnalysisAt = DateTimeOffset.UtcNow + AnalysisPeriod;
        }
    }

    private void RecreateFramePool(int width, int height)
    {
        Direct3D11CaptureFramePool? framePool = _framePool;
        CanvasDevice? canvasDevice = _canvasDevice;
        if (framePool is null || canvasDevice is null || !_acceptFrames)
            return;

        _recreating = true;
        try
        {
            Interlocked.Exchange(ref _latestFrame, null)?.Frame.Dispose();
            framePool.Recreate(
                canvasDevice,
                DirectXPixelFormat.B8G8R8A8UIntNormalized,
                2,
                new Windows.Graphics.SizeInt32(width, height));
            _width = width;
            _height = height;
            _diagnostics.Write("frame_pool_recreated", new { session_id = _sessionId, width, height });
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            _recreating = false;
        }
    }

    private static CapturedPixels CopyPixels(long frameId, DateTimeOffset capturedAt, SoftwareBitmap bitmap)
    {
        int byteCount = checked(bitmap.PixelWidth * bitmap.PixelHeight * 4);
        Windows.Storage.Streams.Buffer buffer = new((uint)byteCount);
        bitmap.CopyToBuffer(buffer);
        byte[] pixels = new byte[byteCount];
        using DataReader reader = DataReader.FromBuffer(buffer);
        reader.ReadBytes(pixels);
        return new CapturedPixels(frameId, capturedAt, bitmap.PixelWidth, bitmap.PixelHeight, pixels);
    }

    private void OnCaptureItemClosed(GraphicsCaptureItem sender, object args)
    {
        _ = StopAsync("window_closed");
    }

    private void TrySignalWorker()
    {
        try
        {
            _frameSignal.Release();
        }
        catch (SemaphoreFullException)
        {
        }
    }

    private void PublishSnapshot()
    {
        double seconds = Math.Max(0.001, _runtime.Elapsed.TotalSeconds);
        SnapshotChanged?.Invoke(this, new CaptureProbeSnapshot(
            _sessionId,
            _captureItem?.DisplayName ?? string.Empty,
            _state,
            Interlocked.Read(ref _capturedFrames),
            Interlocked.Read(ref _droppedFrames),
            Interlocked.Read(ref _analyzedFrames),
            Interlocked.Read(ref _selectedFrames),
            Interlocked.Read(ref _capturedFrames) / seconds,
            Interlocked.Read(ref _analyzedFrames) / seconds,
            _lastSceneChangeScore,
            _lastSelectionReason,
            _width,
            _height));
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync("dispose").ConfigureAwait(false);
        _frameSignal.Dispose();
        _stopGate.Dispose();
    }
}
