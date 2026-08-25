using System;
using System.Collections.Generic;
using System.Linq;

namespace Firefly.Companion.Tools;

internal sealed class ToolRouter
{
    private static readonly string[] SearchMarkers =
    [
        "搜索", "搜一下", "查一下", "查查", "新闻", "最新", "价格", "多少钱",
        "版本更新", "当前版本", "版本怎么样", "实时", "刚刚发生", "最近发布"
    ];

    private static readonly string[] WeatherMarkers = ["天气", "气温", "下雨", "降雨", "带伞", "温度", "天气预报"];
    private static readonly string[] CalendarMarkers = ["日程", "日历", "安排", "会议", "行程", "有什么事", "有什么事情"];
    private static readonly string[] TimeMarkers = ["几点", "当前时间", "现在时间", "今天几号", "日期", "星期几", "周几"];

    public ToolRouteDecision Route(string userText)
    {
        string text = userText.Trim();
        if (text.Length == 0)
            return ToolRouteDecision.None("空输入");

        if (ContainsAny(text, WeatherMarkers))
            return Decision(ToolNames.Weather, text, "问题明确涉及实时天气");

        if (ContainsAny(text, CalendarMarkers) &&
            (text.Contains("今天", StringComparison.OrdinalIgnoreCase) ||
             text.Contains("明天", StringComparison.OrdinalIgnoreCase) ||
             text.Contains("接下来", StringComparison.OrdinalIgnoreCase) ||
             text.Contains("未来", StringComparison.OrdinalIgnoreCase) ||
             text.Contains("日程", StringComparison.OrdinalIgnoreCase) ||
             text.Contains("日历", StringComparison.OrdinalIgnoreCase)))
        {
            return Decision(ToolNames.Calendar, text, "问题明确询问用户授权的日历安排");
        }

        if (ContainsAny(text, SearchMarkers) ||
            (text.Contains("版本", StringComparison.OrdinalIgnoreCase) &&
             (text.Contains("现在", StringComparison.OrdinalIgnoreCase) ||
              text.Contains("目前", StringComparison.OrdinalIgnoreCase) ||
              text.Contains("当前", StringComparison.OrdinalIgnoreCase))))
            return Decision(ToolNames.WebSearch, text, "问题包含新闻、最新状态、价格、版本或明确搜索意图");

        if (ContainsAny(text, TimeMarkers))
            return Decision(ToolNames.Time, text, "问题明确询问当前日期或时间");

        return ToolRouteDecision.None("规则判断不需要实时外部信息");
    }

    private static ToolRouteDecision Decision(string tool, string query, string reason) => new(
        true,
        new ToolRequest(tool, new Dictionary<string, string> { ["query"] = query }, reason),
        reason);

    private static bool ContainsAny(string text, IEnumerable<string> markers) =>
        markers.Any(marker => text.Contains(marker, StringComparison.OrdinalIgnoreCase));
}
