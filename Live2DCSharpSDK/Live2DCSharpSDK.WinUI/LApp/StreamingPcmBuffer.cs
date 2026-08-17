using System;
using System.IO;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Live2DCSharpSDK.WinUI.LApp;

/// <summary>
/// A bounded-in-time PCM producer/consumer buffer for streamed speech. The
/// producer is the TTS HTTP response; the consumer is the media source used by
/// the Live2D voice player.
/// </summary>
public sealed class StreamingPcmBuffer
{
    private readonly Channel<byte[]> _chunks = Channel.CreateUnbounded<byte[]>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
    private readonly TaskCompletionSource<PcmAudioFormat> _formatReady = new(
        TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _firstPcmReady = new(
        TaskCreationOptions.RunContinuationsAsynchronously);
    private long _audioBytes;
    private int _completed;

    public Task<PcmAudioFormat> FormatReady => _formatReady.Task;

    public Task FirstPcmReady => _firstPcmReady.Task;

    public Task Completion => _chunks.Reader.Completion;

    public long AudioBytes => Interlocked.Read(ref _audioBytes);

    public void SetFormat(PcmAudioFormat format) => _formatReady.TrySetResult(format);

    public ValueTask WriteAsync(byte[] pcm, CancellationToken cancellationToken)
    {
        if (pcm.Length == 0)
            return ValueTask.CompletedTask;

        _firstPcmReady.TrySetResult();
        Interlocked.Add(ref _audioBytes, pcm.Length);
        return _chunks.Writer.WriteAsync(pcm, cancellationToken);
    }

    public async ValueTask<byte[]?> ReadAsync(CancellationToken cancellationToken)
    {
        while (await _chunks.Reader.WaitToReadAsync(cancellationToken))
        {
            if (_chunks.Reader.TryRead(out byte[]? chunk))
                return chunk;
        }

        return null;
    }

    public void Complete(Exception? error = null)
    {
        if (Interlocked.Exchange(ref _completed, 1) != 0)
            return;

        if (error is not null)
        {
            _formatReady.TrySetException(error);
            _firstPcmReady.TrySetException(error);
        }
        else if (!_formatReady.Task.IsCompleted)
        {
            InvalidDataException invalidStream = new("The streamed audio response did not contain a PCM WAV header.");
            _formatReady.TrySetException(invalidStream);
            _firstPcmReady.TrySetException(invalidStream);
        }

        _chunks.Writer.TryComplete(error);
    }
}

public readonly record struct PcmAudioFormat(int SampleRate, int Channels, int BitsPerSample)
{
    public int BytesPerSecond => SampleRate * Channels * (BitsPerSample / 8);
}
