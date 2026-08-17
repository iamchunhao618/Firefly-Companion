using System;
using System.Diagnostics;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Firefly.Companion.Voice;

/// <summary>
/// Coordinates a single explicit push-to-talk turn. The caller controls the UI;
/// this class controls only microphone lifetime, local transcription and timing.
/// </summary>
internal sealed class VoiceInputController : IDisposable
{
    private readonly MicrophoneRecorder _recorder = new();
    private readonly WhisperClient _whisperClient;
    private readonly LatencyLogger _latencyLogger;
    private readonly int _minimumRecordingMilliseconds;
    private Guid? _turnId;
    private long _turnStarted;
    private bool _disposed;

    public VoiceInputController(CompanionSettings settings, LatencyLogger latencyLogger)
    {
        _whisperClient = new WhisperClient(settings);
        _latencyLogger = latencyLogger;
        _minimumRecordingMilliseconds = settings.WhisperMinimumRecordingMilliseconds;
    }

    public bool IsRecording => _recorder.IsRecording;

    public async Task<bool> StartAsync(Func<string, Task> onStatus)
    {
        ThrowIfDisposed();
        if (_recorder.IsRecording)
            return false;

        _turnId = Guid.CreateVersion7();
        _turnStarted = Stopwatch.GetTimestamp();
        _recorder.Start();
        await _latencyLogger.WriteAsync(_turnId.Value, "VOICE", "record_start", 0);
        await onStatus("正在听…松开 F2 后发送");
        return true;
    }

    public async Task StopAndTranscribeAsync(
        Func<string, Guid, long, Task> onTranscription,
        Func<string, Task> onStatus,
        CancellationToken cancellationToken)
    {
        if (!_recorder.IsRecording || _turnId is not Guid turnId)
            return;

        VoiceCapture? capture = await _recorder.StopAsync();
        double recordEnd = Stopwatch.GetElapsedTime(_turnStarted).TotalMilliseconds;
        await _latencyLogger.WriteAsync(
            turnId,
            "VOICE",
            "record_end",
            recordEnd,
            new System.Collections.Generic.Dictionary<string, object?>
            {
                ["duration_ms"] = Math.Round(capture?.Duration.TotalMilliseconds ?? 0, 3),
                ["wav_bytes"] = capture?.Wav.Length ?? 0
            });

        _turnId = null;
        if (capture is null || capture.Wav.Length == 0 || capture.Duration.TotalMilliseconds < _minimumRecordingMilliseconds)
        {
            await onStatus("录音太短了，请按住 F2 说完再松开。");
            return;
        }

        await onStatus("正在识别语音…");
        await _latencyLogger.WriteAsync(turnId, "STT", "request_start", recordEnd);
        WhisperTranscription transcription;
        try
        {
            transcription = await _whisperClient.TranscribeAsync(capture.Wav, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or System.IO.InvalidDataException)
        {
            await _latencyLogger.WriteAsync(
                turnId,
                "STT",
                "error",
                Stopwatch.GetElapsedTime(_turnStarted).TotalMilliseconds,
                new System.Collections.Generic.Dictionary<string, object?> { ["message"] = ex.Message });
            await onStatus("语音识别暂不可用，请确认 Whisper 正在启动后重试。");
            return;
        }

        await _latencyLogger.WriteAsync(
            turnId,
            "STT",
            "final",
            Stopwatch.GetElapsedTime(_turnStarted).TotalMilliseconds,
            new System.Collections.Generic.Dictionary<string, object?>
            {
                ["characters"] = transcription.Text.Length,
                ["language"] = transcription.Language
            });
        await onTranscription(transcription.Text, turnId, _turnStarted);
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(VoiceInputController));
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _recorder.Dispose();
        _whisperClient.Dispose();
    }
}
