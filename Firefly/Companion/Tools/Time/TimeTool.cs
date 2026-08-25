using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Firefly.Companion.Tools.Time;

internal sealed class TimeTool : ICompanionTool
{
    public string Name => ToolNames.Time;
    public string DisplayName => "时间与日期";
    public string Description => "读取本机当前日期、时间和时区。";
    public string DataDisclosure => "只读取本机时钟，不联网，也不读取私人文件。";
    public bool RequiresPermission => false;

    public Task<ToolResult> ExecuteAsync(ToolRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        DateTimeOffset now = DateTimeOffset.Now;
        string payload = JsonSerializer.Serialize(new
        {
            local_time = now,
            date = now.ToString("yyyy-MM-dd"),
            time = now.ToString("HH:mm:ss"),
            day_of_week = now.DayOfWeek.ToString(),
            timezone_id = TimeZoneInfo.Local.Id,
            utc_offset = now.Offset.ToString()
        });
        return Task.FromResult(new ToolResult(Name, true, payload, null, DateTimeOffset.UtcNow, TimeSpan.Zero));
    }
}
