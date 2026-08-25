using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Firefly.Companion.Tools.Calendar;

internal sealed class CalendarTool : ICompanionTool
{
    private readonly ICalendarProvider _provider;

    public CalendarTool(ICalendarProvider provider) => _provider = provider;

    public string Name => ToolNames.Calendar;
    public string DisplayName => "只读日历";
    public string Description => "读取用户明确配置的 ICS 文件中的今天、明天或近期日程，不会创建或修改事件。";
    public string DataDisclosure => "匹配到的日程标题、时间、地点和描述会作为临时上下文发送给当前 LLM；日历文件不会上传。";
    public bool RequiresPermission => true;

    public async Task<ToolResult> ExecuteAsync(ToolRequest request, CancellationToken cancellationToken)
    {
        string query = request.Arguments.TryGetValue("query", out string? value) ? value : string.Empty;
        DateTimeOffset now = DateTimeOffset.Now;
        DateTimeOffset today = new(now.Year, now.Month, now.Day, 0, 0, 0, now.Offset);
        DateTimeOffset from;
        DateTimeOffset to;
        if (query.Contains("明天", StringComparison.Ordinal))
        {
            from = today.AddDays(1);
            to = today.AddDays(2);
        }
        else if (query.Contains("今天", StringComparison.Ordinal))
        {
            from = today;
            to = today.AddDays(1);
        }
        else
        {
            from = now;
            to = now.AddDays(7);
        }

        string? search = ExtractSearchTerm(query);
        IReadOnlyList<CalendarEventItem> events = await _provider.ListAsync(from, to, search, cancellationToken);
        string payload = JsonSerializer.Serialize(new
        {
            range = new { from, to },
            events = events.Select(item => new
            {
                title = item.Title,
                start = item.Start,
                end = item.End,
                location = item.Location,
                description = item.Description
            }),
            read_only = true,
            timestamp = DateTimeOffset.UtcNow
        });
        return new(Name, true, payload, null, DateTimeOffset.UtcNow, TimeSpan.Zero);
    }

    private static string? ExtractSearchTerm(string query)
    {
        if (!query.Contains("搜索", StringComparison.Ordinal) && !query.Contains("查找", StringComparison.Ordinal))
            return null;
        string result = query;
        foreach (string word in new[] { "搜索", "查找", "日历", "日程", "里的", "中", "一下" })
            result = result.Replace(word, string.Empty, StringComparison.OrdinalIgnoreCase);
        return string.IsNullOrWhiteSpace(result) ? null : result.Trim();
    }
}
