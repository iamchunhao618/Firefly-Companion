using System;

namespace Firefly.Companion.Avatar;

/// <summary>
/// Immediate, offline fallback for the short interval before the optional LLM
/// JSON planner returns. It is intentionally conservative and only recognizes
/// clear emotional language.
/// </summary>
internal static class AvatarHeuristicPlanner
{
    public static AvatarBehavior Plan(string userText, string assistantText)
    {
        string combined = $"{userText}\n{assistantText}";
        if (ContainsAny(combined, "假装生气", "生气", "哼", "真是的", "烦死"))
            return new("annoyed", 0.72, AvatarBehavior.NoAction);
        if (ContainsAny(combined, "终于", "太好了", "修好了", "完成了", "成功了", "庆祝", "好耶"))
            return new("excited", 0.88, AvatarBehavior.Celebrate);
        if (ContainsAny(combined, "难受", "难过", "伤心", "想哭", "哭", "心情不好", "不开心"))
            return new("concerned", 0.70, AvatarBehavior.NoAction);
        if (ContainsAny(combined, "怎么了", "担心", "小心", "没事吧"))
            return new("concerned", 0.58, AvatarBehavior.NoAction);
        if (ContainsAny(assistantText, "我不太明白", "我没听懂", "是什么意思", "能再说清楚", "有点疑惑"))
            return new("confused", 0.58, AvatarBehavior.NoAction);
        if (ContainsAny(assistantText, "我有点害羞", "有点不好意思", "脸红了", "才、才没有", "别盯着我"))
            return new("embarrassed", 0.60, AvatarBehavior.NoAction);
        if (ContainsAny(assistantText, "真的吗", "居然", "惊讶", "没想到"))
            return new("surprised", 0.58, AvatarBehavior.NoAction);
        if (ContainsAny(combined, "开心", "高兴", "笑", "喜欢", "谢谢", "好多了", "放心啦", "已经没事", "还不错"))
            return new("happy", 0.54, AvatarBehavior.NoAction);
        return AvatarBehavior.NeutralBehavior;
    }

    public static AvatarBehavior PlanAssistantText(string assistantText) => Plan(string.Empty, assistantText);

    public static bool HasExplicitTransitionMarker(string assistantText) =>
        ContainsAny(assistantText, "不过", "但是", "好在", "幸好", "转念", "现在已经", "后来");

    public static bool ShouldRequestLlmRefinement(AvatarBehavior behavior) =>
        behavior.Emotion != AvatarBehavior.Neutral && behavior.Intensity >= 0.5;

    private static bool ContainsAny(string text, params string[] values)
    {
        foreach (string value in values)
        {
            if (text.Contains(value, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
