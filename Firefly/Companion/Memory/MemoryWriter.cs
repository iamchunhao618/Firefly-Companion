using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace Firefly.Companion.Memory;

internal sealed record MemoryWriteResult(bool Attempted, int EpisodicWrites, int SemanticWrites, string? RejectionReason = null);

internal interface IMemoryExtractionProvider
{
    string ExtractJson(string userText);
}

/// <summary>
/// Turns selected user messages into compact, structured memory candidates.
/// The extraction provider is deliberately separate from persistence: it can be
/// replaced by a fast JSON-mode model once such a provider is configured.
/// </summary>
internal sealed class MemoryWriter
{
    private readonly LongTermMemoryStore _store;
    private readonly IMemoryExtractionProvider _extractor;
    private readonly int _writeIntervalTurns;
    private int _userTurnCount;

    public MemoryWriter(
        LongTermMemoryStore store,
        int writeIntervalTurns,
        IMemoryExtractionProvider? extractor = null)
    {
        _store = store;
        _writeIntervalTurns = writeIntervalTurns;
        _extractor = extractor ?? new RuleBasedMemoryExtractionProvider();
    }

    public async System.Threading.Tasks.Task<MemoryWriteResult> ConsolidateAsync(
        PersistedMessage sourceMessage,
        System.Threading.CancellationToken cancellationToken)
    {
        if (!string.Equals(sourceMessage.Role, "user", StringComparison.Ordinal))
            return new(false, 0, 0);

        _userTurnCount++;
        bool importantEvent = IsImportantEvent(sourceMessage.Content);
        bool scheduled = _userTurnCount % _writeIntervalTurns == 0;
        if (!importantEvent && !scheduled)
            return new(false, 0, 0);

        if (!TryParseStrictExtraction(_extractor.ExtractJson(sourceMessage.Content), out MemoryExtraction? extraction, out string? reason))
            return new(true, 0, 0, reason);

        int episodicWrites = 0;
        foreach (EpisodicMemoryCandidate candidate in extraction.Episodic)
        {
            await _store.UpsertEpisodicAsync(candidate, sourceMessage.Id, cancellationToken);
            episodicWrites++;
        }

        int semanticWrites = 0;
        foreach (SemanticMemoryCandidate candidate in extraction.Semantic)
        {
            await _store.UpsertSemanticAsync(candidate, sourceMessage.Id, cancellationToken);
            semanticWrites++;
        }
        return new(true, episodicWrites, semanticWrites);
    }

    private static bool IsImportantEvent(string text)
    {
        string value = text.Trim();
        if (value.Length < 5 || IsLowSignal(value))
            return false;

        return value.StartsWith("我最近正在", StringComparison.Ordinal) ||
               value.StartsWith("我正在", StringComparison.Ordinal) ||
               value.StartsWith("我最近在做", StringComparison.Ordinal) ||
               value.StartsWith("我在做", StringComparison.Ordinal) ||
               value.StartsWith("我喜欢", StringComparison.Ordinal) ||
               value.StartsWith("我不喜欢", StringComparison.Ordinal) ||
               value.StartsWith("我叫", StringComparison.Ordinal) ||
               value.Contains("终于", StringComparison.Ordinal) ||
               value.Contains("完成了", StringComparison.Ordinal) ||
               value.Contains("解决了", StringComparison.Ordinal);
    }

    private static bool TryParseStrictExtraction(string json, out MemoryExtraction extraction, out string? reason)
    {
        extraction = new([], []);
        reason = null;
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("schema_version", out JsonElement version) ||
                version.ValueKind != JsonValueKind.Number || version.GetInt32() != 1 ||
                !root.TryGetProperty("episodic", out JsonElement episodic) || episodic.ValueKind != JsonValueKind.Array ||
                !root.TryGetProperty("semantic", out JsonElement semantic) || semantic.ValueKind != JsonValueKind.Array)
            {
                reason = "memory extraction did not match schema v1";
                return false;
            }

            List<EpisodicMemoryCandidate> episodicCandidates = [];
            foreach (JsonElement item in episodic.EnumerateArray())
            {
                if (!TryReadString(item, "content", 500, out string? content) ||
                    !TryReadScore(item, "importance", out double importance) ||
                    !TryReadString(item, "emotion", 64, out string? emotion) ||
                    !TryReadTags(item, out IReadOnlyList<string>? tags))
                {
                    reason = "episodic memory did not match schema v1";
                    return false;
                }
                episodicCandidates.Add(new(content, importance, emotion, tags));
            }

            List<SemanticMemoryCandidate> semanticCandidates = [];
            foreach (JsonElement item in semantic.EnumerateArray())
            {
                if (!TryReadString(item, "subject", 80, out string? subject) ||
                    !TryReadString(item, "predicate", 80, out string? predicate) ||
                    !TryReadString(item, "object", 300, out string? @object) ||
                    !TryReadScore(item, "confidence", out double confidence) ||
                    !TryReadScore(item, "importance", out double importance))
                {
                    reason = "semantic memory did not match schema v1";
                    return false;
                }
                semanticCandidates.Add(new(subject, predicate, @object, confidence, importance));
            }

            extraction = new(episodicCandidates, semanticCandidates);
            return true;
        }
        catch (JsonException)
        {
            reason = "memory extraction was not valid JSON";
            return false;
        }
    }

    private static bool TryReadString(JsonElement item, string name, int maximumLength, out string value)
    {
        value = string.Empty;
        if (item.ValueKind != JsonValueKind.Object ||
            !item.TryGetProperty(name, out JsonElement property) ||
            property.ValueKind != JsonValueKind.String)
            return false;
        value = property.GetString()?.Trim() ?? string.Empty;
        return value.Length > 0 && value.Length <= maximumLength;
    }

    private static bool TryReadScore(JsonElement item, string name, out double value)
    {
        value = 0;
        return item.ValueKind == JsonValueKind.Object &&
               item.TryGetProperty(name, out JsonElement property) &&
               property.ValueKind == JsonValueKind.Number &&
               property.TryGetDouble(out value) && value is >= 0 and <= 1;
    }

    private static bool TryReadTags(JsonElement item, out IReadOnlyList<string> tags)
    {
        tags = [];
        if (!item.TryGetProperty("tags", out JsonElement property) || property.ValueKind != JsonValueKind.Array || property.GetArrayLength() > 12)
            return false;

        List<string> values = [];
        foreach (JsonElement tag in property.EnumerateArray())
        {
            if (tag.ValueKind != JsonValueKind.String)
                return false;
            string value = tag.GetString()?.Trim() ?? string.Empty;
            if (value.Length is 0 or > 48)
                return false;
            values.Add(value);
        }
        tags = values;
        return true;
    }

    private static bool IsLowSignal(string text) =>
        text is "哈哈" or "哈哈哈" or "行" or "好" or "好的" or "嗯" or "嗯嗯" or "知道了" or "谢谢";
}

internal sealed class RuleBasedMemoryExtractionProvider : IMemoryExtractionProvider
{
    public string ExtractJson(string userText)
    {
        List<object> episodic = [];
        List<object> semantic = [];
        string text = userText.Trim();

        if (TryExtractProject(text, out string? project))
        {
            semantic.Add(new
            {
                subject = "用户",
                predicate = "近期项目",
                @object = project,
                confidence = 0.95,
                importance = 0.9
            });
        }
        else if (TryExtractPreference(text, out string? predicate, out string? preference))
        {
            semantic.Add(new
            {
                subject = "用户",
                predicate,
                @object = preference,
                confidence = 0.9,
                importance = 0.7
            });
        }
        else if (text.StartsWith("我叫", StringComparison.Ordinal) && text.Length is > 2 and <= 40)
        {
            semantic.Add(new
            {
                subject = "用户",
                predicate = "称呼",
                @object = TrimPunctuation(text[2..]),
                confidence = 0.9,
                importance = 0.75
            });
        }

        if ((text.Contains("终于", StringComparison.Ordinal) || text.Contains("完成了", StringComparison.Ordinal) || text.Contains("解决了", StringComparison.Ordinal)) &&
            text.Length is >= 8 and <= 500)
        {
            episodic.Add(new
            {
                content = TrimPunctuation(text),
                importance = 0.72,
                emotion = "positive",
                tags = new[] { "milestone" }
            });
        }

        return JsonSerializer.Serialize(new { schema_version = 1, episodic, semantic });
    }

    private static bool TryExtractProject(string text, out string project)
    {
        string[] prefixes =
        [
            "我最近正在做", "我正在做", "我最近在做", "我在做",
            "我最近正在开发", "我正在开发", "我最近在开发", "我在开发",
            "我最近正在研究", "我正在研究", "我最近在研究", "我在研究"
        ];
        foreach (string prefix in prefixes)
        {
            if (!text.StartsWith(prefix, StringComparison.Ordinal))
                continue;
            project = text[prefix.Length..].TrimStart('一', '个', '的', '项', '目', '：', ':', ' ');
            project = TrimPunctuation(project);
            if (project.Length is >= 3 and <= 300)
                return true;
        }
        project = string.Empty;
        return false;
    }

    private static bool TryExtractPreference(string text, out string predicate, out string preference)
    {
        string[] positive = ["我喜欢", "我比较喜欢", "我很喜欢"];
        foreach (string prefix in positive)
        {
            if (text.StartsWith(prefix, StringComparison.Ordinal))
            {
                predicate = "偏好";
                preference = TrimPunctuation(text[prefix.Length..]);
                return preference.Length is >= 2 and <= 200;
            }
        }

        string[] negative = ["我不喜欢", "我讨厌"];
        foreach (string prefix in negative)
        {
            if (text.StartsWith(prefix, StringComparison.Ordinal))
            {
                predicate = "不偏好";
                preference = TrimPunctuation(text[prefix.Length..]);
                return preference.Length is >= 2 and <= 200;
            }
        }

        predicate = string.Empty;
        preference = string.Empty;
        return false;
    }

    private static string TrimPunctuation(string value) =>
        value.Trim().TrimEnd('。', '！', '？', '!', '?', '，', ',', '；', ';');
}
