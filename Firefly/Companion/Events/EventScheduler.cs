using System;
using System.Threading;
using System.Threading.Tasks;

namespace Firefly.Companion.Events;

internal sealed class EventScheduler : IDisposable
{
    private readonly TimeSpan _initialDelay;
    private readonly TimeSpan _interval;
    private readonly Func<CancellationToken, Task> _check;
    private readonly CancellationTokenSource _lifetime = new();
    private Task? _loop;
    private volatile bool _paused = true;

    public EventScheduler(
        Func<CancellationToken, Task> check,
        TimeSpan? initialDelay = null,
        TimeSpan? interval = null)
    {
        _check = check;
        _initialDelay = initialDelay ?? TimeSpan.FromSeconds(60);
        _interval = interval ?? TimeSpan.FromMinutes(15);
    }

    public DateTimeOffset? NextCheckAt { get; private set; }

    public void Start()
    {
        if (_loop is not null)
            return;
        _paused = false;
        _loop = RunAsync(_lifetime.Token);
    }

    public void Pause()
    {
        _paused = true;
        NextCheckAt = null;
    }

    public void Resume()
    {
        _paused = false;
        if (_loop is null)
            Start();
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            NextCheckAt = DateTimeOffset.UtcNow + _initialDelay;
            await Task.Delay(_initialDelay, cancellationToken);
            while (!cancellationToken.IsCancellationRequested)
            {
                if (!_paused)
                {
                    try
                    {
                        await _check(cancellationToken);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }
                    catch
                    {
                        // A proactive check is optional and must never stop the companion.
                    }
                }
                NextCheckAt = _paused ? null : DateTimeOffset.UtcNow + _interval;
                await Task.Delay(_interval, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public void Dispose()
    {
        _lifetime.Cancel();
        _lifetime.Dispose();
    }
}
