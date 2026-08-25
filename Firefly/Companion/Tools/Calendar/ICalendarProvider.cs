using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Firefly.Companion.Tools.Calendar;

internal sealed record CalendarEventItem(
    string Id,
    string Title,
    DateTimeOffset Start,
    DateTimeOffset? End,
    string? Location,
    string? Description);

internal interface ICalendarProvider
{
    Task<IReadOnlyList<CalendarEventItem>> ListAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        string? search,
        CancellationToken cancellationToken);
}
