using System;
using System.Collections.Generic;

namespace Firefly.Companion.Memory;

internal static class MemoryCanonicalizer
{
    private static readonly IReadOnlyDictionary<string, string> PredicateAliases =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["name"] = "name",
            ["称呼"] = "name",
            ["project"] = "current_project",
            ["current_project"] = "current_project",
            ["近期项目"] = "current_project",
            ["preferred_drink"] = "preferred_drink",
            ["喜欢的饮料"] = "preferred_drink",
            ["disliked_drink"] = "disliked_drink",
            ["不喜欢的饮料"] = "disliked_drink",
            ["preferred_food"] = "preferred_food",
            ["disliked_food"] = "disliked_food",
            ["preferred_software"] = "preferred_software",
            ["preference"] = "preference",
            ["偏好"] = "preference",
            ["dislike"] = "dislike",
            ["不偏好"] = "dislike"
        };

    public static bool TryNormalize(
        SemanticMemoryCandidate candidate,
        string sourceText,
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
        if (IsQuestionLike(sourceText) && !HasExplicitSelfAssertion(sourceText))
        {
            reason = "question_without_explicit_self_assertion";
            return false;
        }
        if (!sourceText.Contains(value, StringComparison.OrdinalIgnoreCase))
        {
            reason = "semantic_object_is_not_grounded_in_source_message";
            return false;
        }

        string normalizedKey = $"{subject}|{predicate}";
        if (!string.IsNullOrWhiteSpace(candidate.NormalizedKey) &&
            !string.Equals(candidate.NormalizedKey.Trim(), normalizedKey, StringComparison.OrdinalIgnoreCase))
        {
            reason = "normalized_key_does_not_match_canonical_fact_slot";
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
            NormalizedKey = normalizedKey,
            Status = "active"
        };
        return true;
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
        if ((query.Contains("项目", StringComparison.Ordinal) || query.Contains("在做什么", StringComparison.Ordinal)) &&
            predicate == "current_project")
            return 1;
        if ((query.Contains("名字", StringComparison.Ordinal) || query.Contains("叫我", StringComparison.Ordinal)) &&
            predicate == "name")
            return 1;
        if ((query.Contains("软件", StringComparison.Ordinal) || query.Contains("编辑器", StringComparison.Ordinal)) &&
            predicate == "preferred_software")
            return 1;
        if ((query.Contains("喜欢", StringComparison.Ordinal) || query.Contains("偏好", StringComparison.Ordinal)) &&
            predicate is "preference" or "preferred_food" or "preferred_drink" or "preferred_software")
            return 0.75;
        return 0;
    }

    private static string TrimLeadingRelationVerb(string predicate, string value)
    {
        string[] prefixes = predicate switch
        {
            "preferred_drink" or "disliked_drink" => ["喜欢喝", "不喜欢喝", "喝"],
            "preferred_food" or "disliked_food" => ["喜欢吃", "不喜欢吃", "吃"],
            "preferred_software" => ["喜欢使用", "喜欢用", "使用", "用"],
            _ => []
        };
        foreach (string prefix in prefixes)
        {
            if (value.StartsWith(prefix, StringComparison.Ordinal))
                return value[prefix.Length..].Trim();
        }
        return value;
    }

    private static bool HasExplicitSelfAssertion(string text) =>
        text.Contains("我喜欢", StringComparison.Ordinal) ||
        text.Contains("我平时喜欢", StringComparison.Ordinal) ||
        text.Contains("我不喜欢", StringComparison.Ordinal) ||
        text.Contains("我正在", StringComparison.Ordinal) ||
        text.Contains("我叫", StringComparison.Ordinal);

    private static bool IsQuestionLike(string text) =>
        text.Contains('？') || text.Contains('?') ||
        text.Contains("什么", StringComparison.Ordinal) ||
        text.Contains("谁", StringComparison.Ordinal) ||
        text.Contains("是否", StringComparison.Ordinal) ||
        text.Contains("怎么", StringComparison.Ordinal) ||
        text.EndsWith("吗", StringComparison.Ordinal) ||
        text.EndsWith("呢", StringComparison.Ordinal);

    private static bool IsLowSignalObject(string value) =>
        value is "这个" or "那个" or "东西" or "都行" or "随便" or "不知道" or "没有";

    private static string TrimPunctuation(string value) =>
        value.Trim().Trim('“', '”', '\'', '"').TrimEnd('。', '！', '？', '!', '?', '，', ',', '；', ';');
}
