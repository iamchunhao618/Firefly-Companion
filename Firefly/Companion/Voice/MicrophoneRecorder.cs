using NAudio.Wave;
using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;

namespace Firefly.Companion.Voice;

/// <summary>
/// Captures one push-to-talk turn as a compact, Whisper-friendly 16 kHz mono WAV.
/// It owns the hardware only between Start and Stop, so it cannot continuously
/// listen to the microphone.
/// </summary>
internal sealed class MicrophoneRecorder : IDisposable
{
    private static readonly WaveFormat CaptureFormat = new(16_000, 16, 1);
    private readonly object _gate = new();
    private WaveInEvent? _waveIn;
    private MemoryStream? _stream;
    private WaveFileWriter? _writer;
    private Stopwatch? _stopwatch;
    private TaskCompletionSource<VoiceCapture?>? _completion;
    private bool _disposed;

    public bool IsRecording
    {
        get
        {
            lock (_gate)
                return _waveIn is not null;
        }
    }

    public void Start()
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            if (_waveIn is not null)
                return;

            _stream = new MemoryStream();
            _writer = new WaveFileWriter(_stream, CaptureFormat);
            _completion = null;
            _waveIn = new WaveInEvent
            {
                WaveFormat = CaptureFormat,
                BufferMilliseconds = 50,
                NumberOfBuffers = 3
            };
            _waveIn.DataAvailable += OnDataAvailable;
            _waveIn.RecordingStopped += OnRecordingStopped;
            _stopwatch = Stopwatch.StartNew();
            try
            {
                _waveIn.StartRecording();
            }
            catch
            {
                DisposeActiveRecording();
                throw;
            }
        }
    }

    public Task<VoiceCapture?> StopAsync()
    {
        lock (_gate)
        {
            if (_waveIn is null)
                return Task.FromResult<VoiceCapture?>(null);

            TaskCompletionSource<VoiceCapture?> completion = _completion ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                _waveIn.StopRecording();
            }
            catch (Exception ex)
            {
                CompleteRecording(ex);
            }
            return completion.Task;
        }
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        lock (_gate)
        {
            _writer?.Write(e.Buffer, 0, e.BytesRecorded);
        }
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        lock (_gate)
        {
            CompleteRecording(e.Exception);
        }
    }

    private void CompleteRecording(Exception? exception)
    {
        TaskCompletionSource<VoiceCapture?>? completion = _completion;
        _completion = null;
        if (_waveIn is null)
        {
            completion?.TrySetException(exception ?? new InvalidOperationException("The microphone recording was already stopped."));
            return;
        }

        TimeSpan duration = _stopwatch?.Elapsed ?? TimeSpan.Zero;
        byte[] wav = [];
        try
        {
            _writer?.Dispose(); // Writes the final RIFF sizes before the bytes are read.
            if (exception is null && _stream is not null)
                wav = _stream.ToArray();
        }
        finally
        {
            DisposeActiveRecording();
        }

        if (exception is not null)
            completion?.TrySetException(exception);
        else
            completion?.TrySetResult(new VoiceCapture(wav, duration));
    }

    private void DisposeActiveRecording()
    {
        if (_waveIn is not null)
        {
            _waveIn.DataAvailable -= OnDataAvailable;
            _waveIn.RecordingStopped -= OnRecordingStopped;
            _waveIn.Dispose();
            _waveIn = null;
        }
        _writer?.Dispose();
        _writer = null;
        _stream?.Dispose();
        _stream = null;
        _stopwatch = null;
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(MicrophoneRecorder));
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            if (_waveIn is not null)
            {
                _completion ??= new TaskCompletionSource<VoiceCapture?>(TaskCreationOptions.RunContinuationsAsynchronously);
                try
                {
                    _waveIn.StopRecording();
                }
                catch
                {
                    DisposeActiveRecording();
                }
            }
        }
    }
}

internal sealed record VoiceCapture(byte[] Wav, TimeSpan Duration);
