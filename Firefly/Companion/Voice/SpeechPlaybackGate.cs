using System;
using System.Threading;

namespace Firefly.Companion.Voice;

/// <summary>
/// Owns cancellation for speech only. Skipping audio must not cancel the LLM,
/// text delivery, memory updates, or an external game task sharing the turn.
/// </summary>
internal sealed class SpeechPlaybackGate : IDisposable
{
    private readonly object _gate = new();
    private CancellationTokenSource? _active;

    public SpeechPlaybackLease Begin(CancellationToken turnCancellation)
    {
        CancellationTokenSource source = CancellationTokenSource.CreateLinkedTokenSource(turnCancellation);
        lock (_gate)
        {
            if (_active is not null)
                throw new InvalidOperationException("A speech playback lease is already active.");
            _active = source;
        }
        return new SpeechPlaybackLease(this, source, turnCancellation);
    }

    public bool Skip()
    {
        lock (_gate)
        {
            if (_active is null || _active.IsCancellationRequested)
                return false;
            _active.Cancel();
            return true;
        }
    }

    internal void Complete(CancellationTokenSource source)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_active, source))
                _active = null;
        }
    }

    public void Dispose()
    {
        CancellationTokenSource? source;
        lock (_gate)
        {
            source = _active;
            _active = null;
        }
        source?.Cancel();
    }
}

internal sealed class SpeechPlaybackLease : IDisposable
{
    private readonly SpeechPlaybackGate _owner;
    private readonly CancellationTokenSource _source;
    private readonly CancellationToken _turnCancellation;
    private bool _completed;

    internal SpeechPlaybackLease(SpeechPlaybackGate owner, CancellationTokenSource source, CancellationToken turnCancellation)
    {
        _owner = owner;
        _source = source;
        _turnCancellation = turnCancellation;
    }

    public CancellationToken Token => _source.Token;

    public bool WasSkipped => _source.IsCancellationRequested && !_turnCancellation.IsCancellationRequested;

    public void Complete()
    {
        if (_completed)
            return;
        _completed = true;
        _owner.Complete(_source);
    }

    public void Dispose()
    {
        Complete();
        _source.Dispose();
    }
}
