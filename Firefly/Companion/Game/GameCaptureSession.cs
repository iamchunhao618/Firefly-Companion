using Microsoft.Graphics.Canvas;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace Firefly.Companion.Game;

internal sealed class GameCaptureSession : IGameFrameSource
{
    private sealed record PendingFrame(Direct3D11CaptureFrame Frame, long FrameId, DateTimeOffset CapturedAt);

    private static readonly TimeSpan AnalysisPeriod = TimeSpan.FromMilliseconds(250);
    private readonly string _sessionId;
    private readonly GameCompanionDiagnostics _diagnostics;
    private readonly GameFrameAnalyzer _analyzer = new();
    private readonly GameAdaptiveSampler _sampler = new();
    private readonly GameTemporalFrameBuffer _temporalFrames = new();
    private readonly SemaphoreSlim _frameSignal = new(0, 1);
    private readonly SemaphoreSlim _stopGate = new(1, 1);
    private readonly Stopwatch _runtime = new();
    private CancellationTokenSource? _cancellation;
    private Task? _worker;
    private CanvasDevice? _canvasDevice;
    private Direct3D11CaptureFramePool? _framePool;
    private GraphicsCaptureSession? _captureSession;
    private GraphicsCaptureItem? _captureItem;
    private PendingFrame? _latestFrame;
    private volatile bool _acceptFrames;
    private volatile bool _paused;
    private volatile bool _recreating;
    private int _width;
    private int _height;
    private long _capturedFrames;
    private long _droppedFrames;
    private long _analyzedFrames;
    private long _selectedFrames;
    private long _lastFrameTicks;

    public GameCaptureSession(string sessionId, GameCompanionDiagnostics diagnostics)
    {
        _sessionId = sessionId;
        _diagnostics = diagnostics;
    }

    public event EventHandler<GameTemporalFrame>? FrameSelected;
    public event EventHandler<string>? CaptureEnded;

    public IReadOnlyList<GameTemporalFrame> TemporalFrames => _temporalFrames.Snapshot();
    public long CapturedFrames => Interlocked.Read(ref _capturedFrames);
    public long AnalyzedFrames => Interlocked.Read(ref _analyzedFrames);
    public long SelectedFrames => Interlocked.Read(ref _selectedFrames);
    public double CaptureFramesPerSecond => CapturedFrames / Math.Max(0.001, _runtime.Elapsed.TotalSeconds);
    public double AnalysisFramesPerSecond => AnalyzedFrames / Math.Max(0.001, _runtime.Elapsed.TotalSeconds);

    public DateTimeOffset? LastFrameAt
    {
        get
        {
            long ticks = Interlocked.Read(ref _lastFrameTicks);
            return ticks == 0 ? null : new DateTimeOffset(ticks, TimeSpan.Zero);
        }
    }

    /// <summary>
    /// Rebuilds device, frame pool and capture session for the same window. Windows Graphics
    /// Capture sends no frames for an unchanged screen, so a refresh also yields a current frame.
    /// </summary>
    public async Task<bool> RefreshAsync()
    {
        await _stopGate.WaitAsync().ConfigureAwait(false);
        try
        {
            GraphicsCaptureItem? item = _captureItem;
            if (item is null || !_acceptFrames)
                return false;
            _recreating = true;
            try
            {
                Direct3D11CaptureFramePool? oldPool = _framePool;
                GraphicsCaptureSession? oldSession = _captureSession;
                CanvasDevice? oldDevice = _canvasDevice;
                if (oldPool is not null)
                    oldPool.FrameArrived -= OnFrameArrived;
                oldSession?.Dispose();
                oldPool?.Dispose();
                oldDevice?.Dispose();
                Interlocked.Exchange(ref _latestFrame, null)?.Frame.Dispose();

                _width = Math.Max(1, item.Size.Width);
                _height = Math.Max(1, item.Size.Height);
                _canvasDevice = new CanvasDevice();
                _framePool = Direct3D11CaptureFramePool.CreateFreeThreaded(
                    _canvasDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, item.Size);
                _captureSession = _framePool.CreateCaptureSession(item);
                try
                {
                    if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
                        _captureSession.IsCursorCaptureEnabled = false;
                }
                catch
                {
                }
                _framePool.FrameArrived += OnFrameArrived;
                _captureSession.StartCapture();
                _diagnostics.Write("capture_refreshed", _sessionId, new { width = _width, height = _height });
                return true;
            }
            catch (Exception exception)
            {
                _diagnostics.Write("capture_refresh_failed", _sessionId, new { error = exception.Message });
                return false;
            }
            finally
            {
                _recreating = false;
            }
        }
        finally
        {
            _stopGate.Release();
        }
    }

    public Task StartAsync(GraphicsCaptureItem item, CancellationToken cancellationToken)
    {
        if (!GraphicsCaptureSession.IsSupported())
            throw new NotSupportedException("Windows.Graphics.Capture is unavailable on this system.");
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
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
                _captureSession.IsCursorCaptureEnabled = false;
        }
        catch
        {
        }
        _cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _acceptFrames = true;
        _framePool.FrameArrived += OnFrameArrived;
        item.Closed += OnCaptureItemClosed;
        _worker = Task.Run(() => ProcessFramesAsync(_cancellation.Token));
        _runtime.Restart();
        _captureSession.StartCapture();
        _diagnostics.Write("session_started", _sessionId, new
        {
            selected_window = item.DisplayName,
            width = _width,
            height = _height,
            save_frames = false,
            local_analysis_target_fps = 4
        });
        return Task.CompletedTask;
    }

    public void SetPaused(bool paused)
    {
        _paused = paused;
        if (paused)
        {
            PendingFrame? pending = Interlocked.Exchange(ref _latestFrame, null);
            if (pending is not null)
            {
                pending.Frame.Dispose();
                Interlocked.Increment(ref _droppedFrames);
            }
        }
        _diagnostics.Write(paused ? "capture_paused" : "capture_resumed", _sessionId, new { });
    }

    public async Task StopAsync(string reason)
    {
        await _stopGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_captureSession is null && _framePool is null && _worker is null)
                return;
            _acceptFrames = false;
            GraphicsCaptureItem? item = _captureItem;
            Direct3D11CaptureFramePool? pool = _framePool;
            GraphicsCaptureSession? session = _captureSession;
            _captureItem = null;
            _framePool = null;
            _captureSession = null;
            if (pool is not null)
                pool.FrameArrived -= OnFrameArrived;
            if (item is not null)
                item.Closed -= OnCaptureItemClosed;
            session?.Dispose();
            pool?.Dispose();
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
            _diagnostics.Write("session_stopped", _sessionId, new
            {
                reason,
                captured_frames = CapturedFrames,
                dropped_frames = Interlocked.Read(ref _droppedFrames),
                analyzed_frames = AnalyzedFrames,
                selected_frames = SelectedFrames
            });
            CaptureEnded?.Invoke(this, reason);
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
            Interlocked.Exchange(ref _lastFrameTicks, DateTimeOffset.UtcNow.UtcTicks);
            if (!_acceptFrames || _paused || _recreating)
            {
                Interlocked.Increment(ref _droppedFrames);
                frame.Dispose();
                return;
            }
            PendingFrame pending = new(frame, frameId, DateTimeOffset.UtcNow);
            PendingFrame? dropped = Interlocked.Exchange(ref _latestFrame, pending);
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
            _diagnostics.Write("capture_error", _sessionId, new { stage = "frame_arrived", error = exception.Message });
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
            PendingFrame? pending = Interlocked.Exchange(ref _latestFrame, null);
            if (pending is null)
                continue;
            try
            {
                using Direct3D11CaptureFrame frame = pending.Frame;
                int width = frame.ContentSize.Width;
                int height = frame.ContentSize.Height;
                if (width <= 0 || height <= 0)
                    continue;
                if (width != _width || height != _height)
                {
                    RecreateFramePool(width, height);
                    continue;
                }
                using SoftwareBitmap source = await SoftwareBitmap.CreateCopyFromSurfaceAsync(frame.Surface, BitmapAlphaMode.Ignore);
                using SoftwareBitmap converted = SoftwareBitmap.Convert(source, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore);
                GameCapturedPixels pixels = CopyPixels(pending.FrameId, pending.CapturedAt, converted);
                GameFrameAnalysis analysis = _analyzer.Analyze(pixels);
                GameSamplingDecision decision = _sampler.Decide(analysis);
                Interlocked.Increment(ref _analyzedFrames);
                if (decision.Selected)
                {
                    (byte[] resized, int resizedWidth, int resizedHeight) = GameFrameAnalyzer.ResizeBgra(pixels.BgraPixels, pixels.Width, pixels.Height);
                    GameTemporalFrame selected = new(
                        pixels.CaptureFrameId,
                        pixels.CapturedAt,
                        resizedWidth,
                        resizedHeight,
                        resized,
                        analysis,
                        decision.Reason);
                    _temporalFrames.Add(selected);
                    Interlocked.Increment(ref _selectedFrames);
                    _diagnostics.Write("frame_selected", _sessionId, new
                    {
                        capture_frame_id = selected.CaptureFrameId,
                        scene_change_score = selected.Analysis.SceneChangeScore,
                        selection_reason = selected.SelectionReason,
                        source_width = pixels.Width,
                        source_height = pixels.Height
                    });
                    FrameSelected?.Invoke(this, selected);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                _diagnostics.Write("capture_error", _sessionId, new
                {
                    stage = "frame_processing",
                    capture_frame_id = pending.FrameId,
                    error = exception.Message
                });
            }
            finally
            {
                nextAnalysisAt = DateTimeOffset.UtcNow + AnalysisPeriod;
            }
        }
    }

    private void RecreateFramePool(int width, int height)
    {
        Direct3D11CaptureFramePool? pool = _framePool;
        CanvasDevice? device = _canvasDevice;
        if (pool is null || device is null || !_acceptFrames)
            return;
        _recreating = true;
        try
        {
            Interlocked.Exchange(ref _latestFrame, null)?.Frame.Dispose();
            pool.Recreate(device, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, new Windows.Graphics.SizeInt32(width, height));
            _width = width;
            _height = height;
            _diagnostics.Write("frame_pool_recreated", _sessionId, new { width, height });
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            _recreating = false;
        }
    }

    private static GameCapturedPixels CopyPixels(long frameId, DateTimeOffset capturedAt, SoftwareBitmap bitmap)
    {
        int byteCount = checked(bitmap.PixelWidth * bitmap.PixelHeight * 4);
        Windows.Storage.Streams.Buffer buffer = new((uint)byteCount);
        bitmap.CopyToBuffer(buffer);
        byte[] pixels = new byte[byteCount];
        using DataReader reader = DataReader.FromBuffer(buffer);
        reader.ReadBytes(pixels);
        return new GameCapturedPixels(frameId, capturedAt, bitmap.PixelWidth, bitmap.PixelHeight, pixels);
    }

    private void OnCaptureItemClosed(GraphicsCaptureItem sender, object args) => _ = StopAsync("window_closed");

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

    public async ValueTask DisposeAsync()
    {
        await StopAsync("dispose").ConfigureAwait(false);
        _frameSignal.Dispose();
        _stopGate.Dispose();
    }
}
