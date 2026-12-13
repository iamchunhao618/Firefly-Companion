using System;
using System.Collections.Generic;
using System.Linq;

namespace Firefly.Companion.Memory;

internal static class MemoryCanonicalizer
{
    private static readonly IReadOnlyDictionary<string, string> PredicateAliases =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["name"] = "name",
            ["称呼"] = "name",
            ["名字"] = "name",
            ["project"] = "current_project",
            ["current_project"] = "current_project",
            ["近期项目"] = "current_project",
            ["preferred_drink"] = "preferred_drink",
            ["喜欢的饮料"] = "preferred_drink",
            ["disliked_drink"] = "disliked_drink",
            ["不喜欢的饮料"] = "disliked_drink",
            ["preferred_food"] = "preferred_food",
            ["喜欢的食物"] = "preferred_food",
            ["disliked_food"] = "disliked_food",
            ["不喜欢的食物"] = "disliked_food",
            ["preferred_software"] = "preferred_software",
            ["喜欢使用的软件"] = "preferred_software",
            ["preference"] = "preference",
            ["偏好"] = "preference",
            ["dislike"] = "dislike",
            ["不偏好"] = "dislike",
            ["location"] = "location",
            ["所在地"] = "location",
            ["来自"] = "location",
            ["occupation"] = "occupation",
            ["职业"] = "occupation",
            ["工作"] = "occupation",
            ["birthday"] = "birthday",
            ["生日"] = "birthday",
            ["hobby"] = "hobby",
            ["爱好"] = "hobby",
            ["interest"] = "interest",
            ["兴趣"] = "interest",
            ["goal"] = "goal",
            ["目标"] = "goal",
            ["important_fact"] = "important_fact",
            ["重要信息"] = "important_fact"
        };

    private static readonly HashSet<string> ValueScopedPredicates = new(StringComparer.Ordinal)
    {
        "preference", "dislike", "hobby", "interest", "goal", "important_fact"
    };

    public static bool TryNormalize(
        SemanticMemoryCandidate candidate,
        string sourceText,
        out SemanticMemoryCandidate normalized,
        out string reason) =>
        TryNormalize(candidate, sourceText, [], out normalized, out reason);

    public static bool TryNormalize(
        SemanticMemoryCandidate candidate,
        string sourceText,
        IReadOnlyList<string> recentConversation,
        out SemanticMemoryCandidate normalized,
        out string reason)
    {
        normalized = candidate;
        reason = string.Empty;
        string subject = candidate.Subject.Trim() switch
        {
            "我" or "用户" or "user" or "User" => "user",
            _ => string.Empty
        };
        if (subject.Length == 0)
        {
            reason = "semantic_subject_is_not_the_user";
            return false;
        }
        if (!PredicateAliases.TryGetValue(candidate.Predicate.Trim(), out string? predicate))
        {
            reason = "semantic_predicate_is_not_canonical";
            return false;
        }

        string value = TrimPunctuation(candidate.Object);
        value = TrimLeadingRelationVerb(predicate, value);
        if (value.Length is < 1 or > 300 || IsQuestionLike(value) || IsLowSignalObject(value))
        {
            reason = "semantic_object_is_question_like_or_low_signal";
            return false;
        }

        // Identity slots hold a short value, never a clause: live testing stored
        // "name = 今天真的好累，加班到很晚…" from an LLM extraction.
        if (predicate is "name" or "birthday" or "location" or "occupation" &&
            (value.Length > 20 || value.IndexOfAny(['，', ',', '。', '！', '？', '我']) >= 0))
        {
            reason = "semantic_slot_value_is_not_a_short_value";
            return false;
        }

        bool contextualAnswer = IsContextualAnswer(sourceText, predicate, recentConversation);
        if (IsQuestionLike(sourceText) && !HasExplicitSelfAssertion(sourceText))
        {
            reason = "question_without_explicit_self_assertion";
            return false;
        }
        if (!HasPredicateEvidence(sourceText, predicate) && !contextualAnswer)
        {
            reason = "semantic_predicate_is_not_grounded_in_source_message";
            return false;
        }
        if (!IsObjectGrounded(sourceText, value, predicate) && !contextualAnswer)
        {
            reason = "semantic_object_is_not_grounded_in_source_message";
            return false;
        }
        if (!string.Equals(candidate.Status, "active", StringComparison.Ordinal))
        {
            reason = "new_memory_status_must_be_active";
            return false;
        }

        normalized = candidate with
        {
            Subject = subject,
            Predicate = predicate,
            Object = value,
            NormalizedKey = BuildNormalizedKey(subject, predicate, value),
            Status = "active"
        };
        return true;
    }

    public static bool TryNormalizeEpisodic(
        EpisodicMemoryCandidate candidate,
        string sourceText,
        out EpisodicMemoryCandidate normalized,
        out string reason)
    {
        normalized = candidate;
        reason = string.Empty;
        string source = TrimPunctuation(sourceText);
        if (source.Length is < 8 or > 500 || !LooksLikeDurableEvent(source))
        {
            reason = "episodic_memory_is_not_a_grounded_durable_event";
            return false;
        }

        string emotion = candidate.Emotion.Trim().ToLowerInvariant() switch
        {
            "positive" => "positive",
            "negative" => "negative",
            _ => "neutral"
        };
        normalized = candidate with
        {
            // Store the user's own statement, never an LLM-authored summary.
            Content = source,
            Importance = Math.Clamp(candidate.Importance, 0.45, 1),
            Emotion = emotion,
            Tags = candidate.Tags
                .Select(tag => tag.Trim())
                .Where(tag => tag.Length is > 0 and <= 48)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(12)
                .ToArray()
        };
        return true;
    }

    /// <summary>
    /// Looser episodic check for memory v4, whose reconciliation and decay absorb
    /// noise: any first-person statement of 8-500 characters the extractor marked
    /// as an event. Content is still the user's own words.
    /// </summary>
    public static bool TryNormalizeEpisodicForGraph(
        EpisodicMemoryCandidate candidate,
        string sourceText,
        out EpisodicMemoryCandidate normalized)
    {
        if (TryNormalizeEpisodic(candidate, sourceText, out normalized, out _))
            return true;
        string source = TrimPunctuation(sourceText);
        normalized = candidate;
        if (source.Length is < 8 or > 500 || !source.Contains('我') || IsLowSignalObject(source))
            return false;
        normalized = candidate with
        {
            Content = source,
            Importance = Math.Clamp(candidate.Importance, 0.3, 0.8),
            Emotion = candidate.Emotion.Trim().ToLowerInvariant() is "positive" or "negative"
                ? candidate.Emotion.Trim().ToLowerInvariant()
                : "neutral",
            Tags = candidate.Tags
                .Select(tag => tag.Trim())
                .Where(tag => tag.Length is > 0 and <= 48)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(12)
                .ToArray()
        };
        return true;
    }

    public static bool LooksLikeMemoryBearing(
        string text,
        IReadOnlyList<string> recentConversation)
    {
        string value = text.Trim();
        if (value.Length < 2 || IsLowSignalObject(value))
            return false;
        if (LooksLikeDurableEvent(value) || HasExplicitSelfAssertion(value))
            return true;
        return PredicateAliases.Values
            .Distinct(StringComparer.Ordinal)
            .Any(predicate => IsContextualAnswer(value, predicate, recentConversation));
    }

    public static bool LooksLikeDurableEvent(string text)
    {
        string value = text.Trim();
        if (value.Length < 8)
            return false;
        bool hasEvent = value.Contains("终于", StringComparison.Ordinal) ||
                        value.Contains("完成了", StringComparison.Ordinal) ||
                        value.Contains("做完了", StringComparison.Ordinal) ||
                        value.Contains("解决了", StringComparison.Ordinal) ||
                        value.Contains("通过了", StringComparison.Ordinal) ||
                        value.Contains("拿到了", StringComparison.Ordinal) ||
                        value.Contains("毕业了", StringComparison.Ordinal) ||
                        value.Contains("成功了", StringComparison.Ordinal) ||
                        value.Contains("第一次", StringComparison.Ordinal);
        if (!hasEvent)
            return false;
        return value.Contains('我') || value.StartsWith("终于", StringComparison.Ordinal);
    }

    public static string DisplayPredicate(string predicate) => predicate switch
    {
        "name" => "称呼",
        "current_project" => "最近在做的项目",
        "preferred_drink" => "喜欢喝的饮料",
        "disliked_drink" => "不喜欢喝的饮料",
        "preferred_food" => "喜欢吃的食物",
        "disliked_food" => "不喜欢吃的食物",
        "preferred_software" => "喜欢使用的软件",
        "preference" => "偏好",
        "dislike" => "不喜欢",
        "location" => "所在地",
        "occupation" => "职业",
        "birthday" => "生日",
        "hobby" => "爱好",
        "interest" => "兴趣",
        "goal" => "目标",
        "important_fact" => "重要信息",
        _ => predicate
    };

    public static double QuerySlotMatch(string query, string? predicate)
    {
        if (predicate is null)
            return 0;
        if ((query.Contains("喝", StringComparison.Ordinal) || query.Contains("饮料", StringComparison.Ordinal)) &&
            predicate is "preferred_drink" or "disliked_drink")
        {
            bool asksDislike = query.Contains("不喜欢", StringComparison.Ordinal) || query.Contains("讨厌", StringComparison.Ordinal);
            return asksDislike == (predicate == "disliked_drink") ? 1 : 0.2;
        }
        if ((query.Contains("吃", StringComparison.Ordinal) || query.Contains("食物", StringComparison.Ordinal)) &&
            predicate is "preferred_food" or "disliked_food")
        {
            bool asksDislike = query.Contains("不喜欢", StringComparison.Ordinal) || query.Contains("讨厌", StringComparison.Ordinal);
            return asksDislike == (predicate == "disliked_food") ? 1 : 0.2;
        }
        if ((query.Contains("项目", StringComparison.Ordinal) || query.Contains("在做什么", StringComparison.Ordinal) ||
             query.Contains("在忙", StringComparison.Ordinal) || query.Contains("忙什么", StringComparison.Ordinal)) &&
            predicate == "current_project")
            return 1;
        if ((query.Contains("名字", StringComparison.Ordinal) || query.Contains("称呼", StringComparison.Ordinal) ||
             query.Contains("叫我", StringComparison.Ordinal) || query.Contains("我叫", StringComparison.Ordinal)) &&
            !query.Contains("你叫", StringComparison.Ordinal) && !query.Contains("你的名字", StringComparison.Ordinal) &&
            predicate == "name")
            return 1;
        if ((query.Contains("软件", StringComparison.Ordinal) || query.Contains("编辑器", StringComparison.Ordinal)) &&
            predicate == "preferred_software")
            return 1;
        if ((query.Contains("住", StringComparison.Ordinal) || query.Contains("来自", StringComparison.Ordinal) || query.Contains("哪里人", StringComparison.Ordinal)) &&
            predicate == "location")
            return 1;
        if ((query.Contains("工作", StringComparison.Ordinal) || query.Contains("职业", StringComparison.Ordinal) || query.Contains("做什么的", StringComparison.Ordinal)) &&
            predicate == "occupation")
            return 1;
        if (query.Contains("生日", StringComparison.Ordinal) && predicate == "birthday")
            return 1;
        if ((query.Contains("爱好", StringComparison.Ordinal) || query.Contains("兴趣", StringComparison.Ordinal)) &&
            predicate is "hobby" or "interest" or "preference")
            return 1;
        if ((query.Contains("目标", StringComparison.Ordinal) || query.Contains("计划", StringComparison.Ordinal)) && predicate == "goal")
            return 1;
        if ((query.Contains("喜欢", StringComparison.Ordinal) || query.Contains("偏好", StringComparison.Ordinal)) &&
            predicate is "preference" or "preferred_food" or "preferred_drink" or "preferred_software" or "hobby" or "interest")
            return 0.75;
        return 0;
    }

    public static bool IsOverviewQuery(string query) =>
        query.Contains("了解我", StringComparison.Ordinal) ||
        query.Contains("关于我", StringComparison.Ordinal) ||
        query.Contains("记得我什么", StringComparison.Ordinal) ||
        query.Contains("知道我什么", StringComparison.Ordinal) ||
        query.Contains("对我有什么了解", StringComparison.Ordinal);

    private static string BuildNormalizedKey(string subject, string predicate, string value)
    {
        if (!ValueScopedPredicates.Contains(predicate))
            return $"{subject}|{predicate}";
        string valueKey = new(value
            .ToLowerInvariant()
            .Where(char.IsLetterOrDigit)
            .Take(80)
            .ToArray());
        return $"{subject}|{predicate}|{valueKey}";
    }

    private static bool HasPredicateEvidence(string text, string predicate)
    {
        bool self = text.Contains('我');
        return predicate switch
        {
            "name" => text.Contains("我叫", StringComparison.Ordinal) ||
                      text.Contains("我的名字", StringComparison.Ordinal) ||
                      text.Contains("叫我", StringComparison.Ordinal),
            "current_project" => self && ContainsAny(text, ["在做", "开发", "研究", "项目", "设计"]),
            "preferred_drink" => self && ContainsAny(text, ["喜欢喝", "爱喝", "常喝", "首选", "最喜欢的饮料"]),
            "disliked_drink" => self && (ContainsAny(text, ["不喜欢喝", "讨厌喝", "不喝"]) ||
                                           text.Contains("不太喜欢", StringComparison.Ordinal) && text.Contains("饮料", StringComparison.Ordinal)),
            "preferred_food" => self && ContainsAny(text, ["喜欢吃", "爱吃", "常吃", "最喜欢的食物"]),
            "disliked_food" => self && ContainsAny(text, ["不喜欢吃", "讨厌吃", "不吃"]),
            "preferred_software" => self && ContainsAny(text, ["喜欢用", "喜欢使用", "常用", "一直用"]),
            "location" => self && ContainsAny(text, ["住在", "来自", "搬到", "定居"]),
            "occupation" => self && ContainsAny(text, ["职业", "工作是", "从事", "上班", "学生"]),
            "birthday" => self && text.Contains("生日", StringComparison.Ordinal),
            "hobby" => self && ContainsAny(text, ["爱好", "平时喜欢", "业余喜欢"]),
            "interest" => self && ContainsAny(text, ["感兴趣", "兴趣", "关注"]),
            "goal" => self && ContainsAny(text, ["目标", "打算", "计划", "希望以后"]),
            "preference" => self && ContainsAny(text, ["喜欢", "偏好", "首选"]),
            "dislike" => self && ContainsAny(text, ["不喜欢", "讨厌", "不想"]),
            "important_fact" => self && ContainsAny(text, ["对我很重要", "请记住", "需要记得"]),
            _ => false
        };
    }

    private static bool IsContextualAnswer(
        string sourceText,
        string predicate,
        IReadOnlyList<string> recentConversation)
    {
        string value = TrimPunctuation(sourceText);
        if (value.Length is < 1 or > 48 || value.Contains('？') || value.Contains('?') || value.Contains('我') || value.Contains('你'))
            return false;

        int currentIndex = -1;
        for (int index = recentConversation.Count - 1; index >= 0; index--)
        {
            if (recentConversation[index].StartsWith("user:", StringComparison.OrdinalIgnoreCase) &&
                recentConversation[index].Contains(value, StringComparison.Ordinal))
            {
                currentIndex = index;
                break;
            }
        }
        string? context = currentIndex > 0
            ? recentConversation[currentIndex - 1]
            : recentConversation.LastOrDefault();
        if (context is null ||
            !context.StartsWith("assistant:", StringComparison.OrdinalIgnoreCase) ||
            !context.Contains('？') && !context.Contains('?'))
            return false;
        return predicate switch
        {
            "name" => ContainsAny(context, ["怎么称呼", "叫什么", "名字"]),
            "preferred_drink" => ContainsAny(context, ["喜欢喝", "什么饮料", "喝什么", "喝冰的", "喝热的", "冰的还是", "热的还是"]),
            "disliked_drink" => ContainsAny(context, ["不喜欢喝", "不喝什么", "讨厌什么饮料"]),
            "preferred_food" => ContainsAny(context, ["喜欢吃", "什么食物", "吃什么"]),
            "disliked_food" => ContainsAny(context, ["不喜欢吃", "不吃什么", "讨厌什么食物"]),
            "preferred_software" => ContainsAny(context, ["喜欢用什么", "常用软件", "什么编辑器"]),
            "location" => ContainsAny(context, ["住在哪里", "哪里人", "来自哪里"]),
            "occupation" => ContainsAny(context, ["什么工作", "什么职业", "做什么的"]),
            "birthday" => context.Contains("生日", StringComparison.Ordinal),
            "hobby" or "interest" => ContainsAny(context, ["爱好", "兴趣", "平时喜欢做什么"]),
            "goal" => ContainsAny(context, ["目标", "计划"]),
            _ => false
        };
    }

    private static bool IsObjectGrounded(string sourceText, string value, string predicate)
    {
        string source = NormalizeComparable(sourceText);
        string candidate = NormalizeComparable(value);
        if (candidate.Length == 0)
            return false;
        if (source.Contains(candidate, StringComparison.OrdinalIgnoreCase))
            return true;
        if (!HasPredicateEvidence(sourceText, predicate) || candidate.Length < 3)
            return false;
        int longest = LongestCommonSubstringLength(source, candidate);
        int minimum = Math.Max(2, (int)Math.Ceiling(candidate.Length * 0.5));
        return longest >= minimum;
    }

    private static int LongestCommonSubstringLength(string left, string right)
    {
        int[] previous = new int[right.Length + 1];
        int best = 0;
        foreach (char leftCharacter in left)
        {
            int[] current = new int[right.Length + 1];
            for (int index = 1; index <= right.Length; index++)
            {
                if (char.ToLowerInvariant(leftCharacter) != char.ToLowerInvariant(right[index - 1]))
                    continue;
                current[index] = previous[index - 1] + 1;
                best = Math.Max(best, current[index]);
            }
            previous = current;
        }
        return best;
    }

    private static string NormalizeComparable(string value) => new(value
        .ToLowerInvariant()
        .Where(char.IsLetterOrDigit)
        .ToArray());

    private static string TrimLeadingRelationVerb(string predicate, string value)
    {
        string[] prefixes = predicate switch
        {
            "preferred_drink" or "disliked_drink" => ["特别喜欢喝", "平时喜欢喝", "比较喜欢喝", "很喜欢喝", "喜欢喝", "不喜欢喝", "讨厌喝", "喝"],
            "preferred_food" or "disliked_food" => ["特别喜欢吃", "平时喜欢吃", "比较喜欢吃", "很喜欢吃", "喜欢吃", "不喜欢吃", "讨厌吃", "吃"],
            "preferred_software" => ["喜欢使用", "喜欢用", "平时用", "使用", "用"],
            _ => []
        };
        foreach (string prefix in prefixes.OrderByDescending(item => item.Length))
        {
            if (value.StartsWith(prefix, StringComparison.Ordinal))
                return value[prefix.Length..].Trim();
        }
        return value;
    }

    private static bool HasExplicitSelfAssertion(string text) =>
        text.Contains('我') && ContainsAny(text,
        [
            "我叫", "我的名字", "叫我", "我喜欢", "我特别喜欢", "我平时喜欢", "我比较喜欢",
            "我不喜欢", "我讨厌", "我正在", "我在做", "我最近", "我住在", "我来自",
            "我的生日", "我的工作", "我的职业", "我的爱好", "我的目标", "我打算", "我计划",
            "我完成了", "我做完了", "我解决了", "我通过了", "我拿到了", "我毕业了", "我成功了"
        ]);

    private static bool IsQuestionLike(string text) =>
        text.Contains('？') || text.Contains('?') ||
        text.Contains("什么", StringComparison.Ordinal) ||
        text.Contains("谁", StringComparison.Ordinal) ||
        text.Contains("是否", StringComparison.Ordinal) ||
        text.Contains("怎么", StringComparison.Ordinal) ||
        text.EndsWith("吗", StringComparison.Ordinal) ||
        text.EndsWith("呢", StringComparison.Ordinal);

    private static bool IsLowSignalObject(string value) =>
        value is "这个" or "那个" or "东西" or "都行" or "随便" or "不知道" or "没有" or
        "吃" or "喝" or "用" or "做" or
        "哈哈" or "哈哈哈" or "行" or "好" or "好的" or "嗯" or "嗯嗯" or "谢谢";

    private static bool ContainsAny(string text, IEnumerable<string> markers) =>
        markers.Any(marker => text.Contains(marker, StringComparison.OrdinalIgnoreCase));

    private static string TrimPunctuation(string value)
    {
        string result = value.Trim().Trim('“', '”', '\'', '"').TrimEnd('。', '！', '？', '!', '?', '，', ',', '；', ';');
        while (result.EndsWith("吗", StringComparison.Ordinal) || result.EndsWith("嘛", StringComparison.Ordinal) || result.EndsWith("呢", StringComparison.Ordinal))
            result = result[..^1].TrimEnd();
        return result;
    }
}
