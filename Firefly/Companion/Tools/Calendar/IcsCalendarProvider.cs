using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Firefly.Companion.Tools.Calendar;

internal sealed class IcsCalendarProvider : ICalendarProvider
{
    private readonly string _path;

    public IcsCalendarProvider(string path) => _path = System.IO.Path.GetFullPath(path);

    public async Task<IReadOnlyList<CalendarEventItem>> ListAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        string? search,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(_path))
            throw new FileNotFoundException("配置的只读 ICS 日历文件不存在。", _path);
        string content = await File.ReadAllTextAsync(_path, cancellationToken);
        IReadOnlyList<string> lines = Unfold(content);
        List<CalendarEventItem> events = [];
        Dictionary<string, string>? current = null;
        foreach (string line in lines)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (line.Equals("BEGIN:VEVENT", StringComparison.OrdinalIgnoreCase))
            {
                current = new(StringComparer.OrdinalIgnoreCase);
                continue;
            }
            if (line.Equals("END:VEVENT", StringComparison.OrdinalIgnoreCase))
            {
                if (current is not null && TryBuild(current, out CalendarEventItem? item) && item is not null && item.Start < to && (item.End ?? item.Start) >= from)
                {
                    if (string.IsNullOrWhiteSpace(search) ||
                        item.Title.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                        (item.Description?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false) ||
                        (item.Location?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false))
                    {
                        events.Add(item);
                    }
                }
                current = null;
                continue;
            }
            if (current is null)
                continue;
            int separator = line.IndexOf(':');
            if (separator <= 0)
                continue;
            string key = line[..separator].Split(';', 2)[0];
            current[key] = Unescape(line[(separator + 1)..]);
        }
        return events.OrderBy(item => item.Start).Take(50).ToArray();
    }

    private static bool TryBuild(IReadOnlyDictionary<string, string> values, out CalendarEventItem? item)
    {
        item = null;
        if (!values.TryGetValue("DTSTART", out string? startValue) || !TryParseDate(startValue, out DateTimeOffset start))
            return false;
        DateTimeOffset? end = values.TryGetValue("DTEND", out string? endValue) && TryParseDate(endValue, out DateTimeOffset parsedEnd)
            ? parsedEnd
            : null;
        values.TryGetValue("UID", out string? id);
        values.TryGetValue("SUMMARY", out string? title);
        values.TryGetValue("LOCATION", out string? location);
        values.TryGetValue("DESCRIPTION", out string? description);
        item = new(
            string.IsNullOrWhiteSpace(id) ? Guid.CreateVersion7().ToString("N") : id,
            string.IsNullOrWhiteSpace(title) ? "未命名日程" : title,
            start,
            end,
            NullIfEmpty(location),
            NullIfEmpty(description));
        return true;
    }

    private static bool TryParseDate(string value, out DateTimeOffset result)
    {
        if (value.EndsWith('Z') && DateTime.TryParseExact(
            value,
            "yyyyMMdd'T'HHmmss'Z'",
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out DateTime utc))
        {
            result = new DateTimeOffset(utc);
            return true;
        }
        string[] localFormats = ["yyyyMMdd'T'HHmmss", "yyyyMMdd'T'HHmm", "yyyyMMdd"];
        if (DateTime.TryParseExact(
            value,
            localFormats,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeLocal,
            out DateTime local))
        {
            result = new DateTimeOffset(local);
            return true;
        }
        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out result);
    }

    private static IReadOnlyList<string> Unfold(string content)
    {
        List<string> result = [];
        foreach (string raw in content.Replace("\r\n", "\n").Split('\n'))
        {
            if ((raw.StartsWith(' ') || raw.StartsWith('\t')) && result.Count > 0)
                result[^1] += raw[1..];
            else
                result.Add(raw.TrimEnd('\r'));
        }
        return result;
    }

    private static string Unescape(string value) => value
        .Replace("\\n", "\n", StringComparison.OrdinalIgnoreCase)
        .Replace("\\,", ",", StringComparison.Ordinal)
        .Replace("\\;", ";", StringComparison.Ordinal)
        .Replace("\\\\", "\\", StringComparison.Ordinal);

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
