using System;
using System.Threading;
using System.Threading.Tasks;

namespace Firefly.Companion.Events;

internal sealed class EventDispatcher
{
    private readonly EventStore _store;
    private readonly Func<CompanionEventRecord, CancellationToken, Task<ProactiveCompositionResult>> _compose;
    private readonly Func<CompanionEventRecord, string, CancellationToken, Task> _display;

    public EventDispatcher(
        EventStore store,
        Func<CompanionEventRecord, CancellationToken, Task<ProactiveCompositionResult>> compose,
        Func<CompanionEventRecord, string, CancellationToken, Task> display)
    {
        _store = store;
        _compose = compose;
        _display = display;
    }

    public async Task<bool> DispatchAsync(CompanionEventRecord eventRecord, CancellationToken cancellationToken)
    {
        ProactiveCompositionResult result = await _compose(eventRecord, cancellationToken);
        if (!result.Composed || string.IsNullOrWhiteSpace(result.Content))
        {
            await _store.MarkAsync(
                eventRecord.Id,
                CompanionEventStatuses.Ignored,
                null,
                result.Reason,
                cancellationToken);
            return false;
        }

        await _display(eventRecord, result.Content, cancellationToken);
        await _store.MarkAsync(
            eventRecord.Id,
            CompanionEventStatuses.Sent,
            result.Content,
            null,
            cancellationToken);
        return true;
    }
}
