using System;
using System.Collections.Generic;
using System.Linq;

namespace Firefly.Companion.Relationship;

internal sealed class RelationshipEvaluator
{
    private static readonly string[] MilestoneMarkers =
    [
        "我终于", "我完成了", "我做完了", "我成功", "我通过了", "我拿到了", "我毕业了", "项目完成", "调试完成"
    ];

    private static readonly string[] TechnicalMarkers =
    [
        "代码", "程序", "模型", "项目", "设计", "调试", "算法", "数据库", "机械", "电路", "STM", "CAD", "API", "编译"
    ];

    private static readonly string[] PersonalMarkers =
    [
        "我最近", "我觉得", "我有点", "我担心", "我希望", "我在想", "对我来说", "其实我"
    ];

    private static readonly string[] PlayfulMarkers =
    [
        "哈哈", "嘿嘿", "笑死", "开玩笑", "😂", "🤣", "233"
    ];

    private static readonly string[] DirectManipulationMarkers =
    [
        "好感度", "亲密度", "熟悉度", "信任值", "关系状态", "familiarity", "trust", "comfort", "attachment", "playfulness"
    ];

    public IReadOnlyList<RelationshipEvent> Evaluate(
        RelationshipState state,
        string userText,
        DateTimeOffset now)
    {
        List<RelationshipEvent> events = [];
        bool newActiveDay = state.LastInteractionAt is null
            || state.LastInteractionAt.Value.UtcDateTime.Date != now.UtcDateTime.Date;
        if (newActiveDay)
        {
            events.Add(new RelationshipEvent(
                RelationshipEventKinds.DailyInteraction,
                "当天首次自然交流",
                now,
                0.003,
                0.001,
                0.002,
                0,
                0.0015));
        }

        int nextTurn = state.InteractionCount + 1;
        if (nextTurn % 10 == 0)
        {
            events.Add(new RelationshipEvent(
                RelationshipEventKinds.LongConversation,
                "持续进行了一段对话",
                now,
                0.004,
                0.001,
                0.006,
                0.001,
                0.003));
        }

        string text = userText.Trim();
        if (text.Length < 4 || IsDirectManipulation(text))
            return events;

        bool statement = !text.EndsWith('?') && !text.EndsWith('？');
        if (statement
            && ContainsAny(text, MilestoneMarkers)
            && !HasRecent(state, RelationshipEventKinds.MilestoneShared, now, TimeSpan.FromHours(6)))
        {
            events.Add(new RelationshipEvent(
                RelationshipEventKinds.MilestoneShared,
                "用户分享了一个完成或进展里程碑",
                now,
                0.005,
                0.008,
                0.003,
                0,
                0.002));
        }

        if (text.Length >= 12
            && ContainsAny(text, TechnicalMarkers)
            && !HasRecent(state, RelationshipEventKinds.TechnicalDiscussion, now, TimeSpan.FromHours(2)))
        {
            events.Add(new RelationshipEvent(
                RelationshipEventKinds.TechnicalDiscussion,
                "进行了一次有内容的技术讨论",
                now,
                0.003,
                0.002,
                0.002,
                0,
                0));
        }

        if (text.Length >= 10
            && ContainsAny(text, PersonalMarkers)
            && !HasRecent(state, RelationshipEventKinds.PersonalSharing, now, TimeSpan.FromHours(4)))
        {
            events.Add(new RelationshipEvent(
                RelationshipEventKinds.PersonalSharing,
                "用户自然分享了近期想法",
                now,
                0.002,
                0.004,
                0.003,
                0,
                0.001));
        }

        if (ContainsAny(text, PlayfulMarkers)
            && !HasRecent(state, RelationshipEventKinds.PlayfulInteraction, now, TimeSpan.FromHours(2)))
        {
            events.Add(new RelationshipEvent(
                RelationshipEventKinds.PlayfulInteraction,
                "出现了轻松或玩笑式互动",
                now,
                0.001,
                0,
                0.002,
                0.006,
                0));
        }

        return events;
    }

    private static bool IsDirectManipulation(string text) =>
        ContainsAny(text, DirectManipulationMarkers)
        && (text.Contains("增加", StringComparison.OrdinalIgnoreCase)
            || text.Contains("修改", StringComparison.OrdinalIgnoreCase)
            || text.Contains("设置", StringComparison.OrdinalIgnoreCase)
            || text.Contains("变成", StringComparison.OrdinalIgnoreCase)
            || text.Contains("设为", StringComparison.OrdinalIgnoreCase));

    private static bool ContainsAny(string text, IEnumerable<string> markers) =>
        markers.Any(marker => text.Contains(marker, StringComparison.OrdinalIgnoreCase));

    private static bool HasRecent(
        RelationshipState state,
        string kind,
        DateTimeOffset now,
        TimeSpan window) =>
        state.RecentEvents.Any(item =>
            item.Kind == kind && now - item.OccurredAt < window);
}
