using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Firefly.Companion.Vision;

internal sealed class VisionCoordinator : IDisposable
{
    private readonly CompanionSettings _settings;
    private readonly IVisionProvider _provider;
    private readonly ImageProcessor _processor;
    private readonly LatencyLogger _latencyLogger;
    private readonly SemaphoreSlim _requestLock = new(1, 1);

    public VisionCoordinator(
        CompanionSettings settings,
        IVisionProvider provider,
        LatencyLogger latencyLogger)
    {
        _settings = settings;
        _provider = provider;
        _processor = new ImageProcessor(
            settings.VisionMaxWidth,
            settings.VisionMaxHeight,
            settings.VisionJpegQuality,
            settings.VisionMaxInputMb);
        _latencyLogger = latencyLogger;
    }

    public async Task<VisionResult> AnalyzeAsync(
        Stream imageStream,
        VisionImageSource source,
        IReadOnlyList<VisionContextMessage> context,
        Guid turnId,
        long turnStartedTimestamp,
        CancellationToken cancellationToken)
    {
        if (!await _requestLock.WaitAsync(0, cancellationToken))
            throw new InvalidOperationException("A vision request is already running.");

        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(_settings.VisionTimeoutSeconds));
        try
        {
            long processingStarted = Stopwatch.GetTimestamp();
            PreparedVisionImage image = await _processor.PrepareAsync(imageStream, source, timeout.Token);
            await _latencyLogger.WriteAsync(
                turnId,
                "VISION",
                "image_prepared",
                Stopwatch.GetElapsedTime(processingStarted).TotalMilliseconds,
                new Dictionary<string, object?>
                {
                    ["source"] = source.ToString(),
                    ["original_bytes"] = image.OriginalBytes,
                    ["encoded_bytes"] = image.JpegBytes.Length,
                    ["width"] = image.Width,
                    ["height"] = image.Height,
                });

            if (_settings.VisionSaveImages)
                await SaveImageAsync(image, turnId, timeout.Token);

            long requestStarted = Stopwatch.GetTimestamp();
            VisionProviderResponse response = await _provider.AnalyzeAsync(
                new VisionAnalysisRequest(
                    image,
                    "请分析这张图片，识别主要内容、重要物体和可见文字，并按照要求返回 JSON。",
                    context),
                timeout.Token);
            double totalMs = Stopwatch.GetElapsedTime(requestStarted).TotalMilliseconds;
            await _latencyLogger.WriteAsync(
                turnId,
                "VISION",
                "provider_ttft",
                response.TimeToHeadersMilliseconds,
                new Dictionary<string, object?> { ["model"] = _settings.VisionModel });
            await _latencyLogger.WriteAsync(
                turnId,
                "VISION",
                "provider_complete",
                totalMs,
                new Dictionary<string, object?>
                {
                    ["model"] = _settings.VisionModel,
                    ["description_characters"] = response.Result.Description.Length,
                    ["ocr_characters"] = response.Result.Ocr.Length,
                    ["turn_elapsed_ms"] = Stopwatch.GetElapsedTime(turnStartedTimestamp).TotalMilliseconds,
                });
            return response.Result;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"视觉模型在 {_settings.VisionTimeoutSeconds} 秒内没有返回结果。");
        }
        finally
        {
            _requestLock.Release();
        }
    }

    public void Dispose()
    {
        if (_provider is IDisposable disposable)
            disposable.Dispose();
        _requestLock.Dispose();
    }

    private static async Task SaveImageAsync(
        PreparedVisionImage image,
        Guid turnId,
        CancellationToken cancellationToken)
    {
        string directory = Path.Combine(Environment.CurrentDirectory, "artifacts", "vision");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, $"{DateTime.UtcNow:yyyyMMdd-HHmmss}-{turnId:N}.jpg");
        await File.WriteAllBytesAsync(path, image.JpegBytes, cancellationToken);
    }
}
