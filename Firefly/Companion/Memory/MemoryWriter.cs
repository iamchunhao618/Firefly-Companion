using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Firefly.Companion.Memory;

internal sealed record MemoryWriteResult(
    bool Attempted,
    int EpisodicWrites,
    int SemanticWrites,
    string? RejectionReason = null,
    int RejectedCandidates = 0,
    string ExtractionProvider = "none",
    string ExtractionModel = "none");

internal sealed record MemoryExtractionRequest(
    string UserText,
    IReadOnlyList<string> RecentConversation,
    IReadOnlyList<string> KnownSemanticBackground);

internal sealed record MemoryExtractionResponse(
    string Json,
    string Provider,
    string Model,
    string? FallbackReason = null);

internal interface IMemoryExtractionProvider
{
    Task<MemoryExtractionResponse> ExtractAsync(
        MemoryExtractionRequest request,
        CancellationToken cancellationToken);
}

/// <summary>
/// Turns selected user messages into compact, structured memory candidates.
/// The extraction provider is deliberately separate from persistence: it can be
/// replaced by a fast JSON-mode model once such a provider is configured.
/// </summary>
internal sealed class MemoryWriter
{
    private readonly IMemoryExtractionProvider _extractor;
    private readonly MemoryDiagnosticsLogger? _diagnostics;
    private readonly int _writeIntervalTurns;
    private readonly V4.MemoryGraphStore? _graph;
    private readonly string _perspective;
    private int _userTurnCount;

    public MemoryWriter(
        LongTermMemoryStore store,
        int writeIntervalTurns,
        IMemoryExtractionProvider? extractor = null,
        MemoryDiagnosticsLogger? diagnostics = null,
        V4.MemoryGraphStore? graph = null,
        string perspective = "none")
    {
        _ = store; // kept for constructor compatibility; messages are persisted by the caller
        _writeIntervalTurns = writeIntervalTurns;
        _extractor = extractor ?? new RuleBasedMemoryExtractionProvider();
        _diagnostics = diagnostics;
        _graph = graph;
        _perspective = perspective;
    }

    public Task<MemoryWriteResult> ConsolidateAsync(
        PersistedMessage sourceMessage,
        CancellationToken cancellationToken) =>
        ConsolidateAsync(sourceMessage, [], cancellationToken);

    public async Task<MemoryWriteResult> ConsolidateAsync(
        PersistedMessage sourceMessage,
        IReadOnlyList<string> recentConversation,
        CancellationToken cancellationToken)
    {
        MemoryWriteResult result = await ConsolidateCoreAsync(sourceMessage, recentConversation, cancellationToken);
        // Handled (written, skipped or rejected): a restart will not extract it again.
        // A cancelled extraction (app closed mid-way) leaves the cursor behind so it is caught up.
        if (_graph is not null && string.Equals(sourceMessage.Role, "user", StringComparison.Ordinal))
        {
            try
            {
                await _graph.AdvanceExtractionCursorAsync(sourceMessage.CreatedAt, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _diagnostics?.Record("extraction_cursor_failed", sourceMessage.Id, new Dictionary<string, object?> { ["message"] = ex.Message });
            }
        }
        return result;
    }

    private async Task<MemoryWriteResult> ConsolidateCoreAsync(
        PersistedMessage sourceMessage,
        IReadOnlyList<string> recentConversation,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(sourceMessage.Role, "user", StringComparison.Ordinal))
            return new(false, 0, 0);
        if (_graph is null)
        {
            _diagnostics?.Record("extraction_skipped", sourceMessage.Id, new Dictionary<string, object?> { ["reason"] = "no_memory_graph" });
            return new(false, 0, 0, "no_memory_graph");
        }

        // Every substantive user turn is extracted: v4 reconciliation de-duplicates,
        // so no keyword gate is needed (the old one missed "记住这个…" and project
        // changes in live testing). The interval still forces short turns through.
        _userTurnCount++;
        bool substantive = sourceMessage.Content.Trim().Length >= 6;
        bool scheduled = _userTurnCount % _writeIntervalTurns == 0;
        if (!substantive && !scheduled && !IsImportantEvent(sourceMessage.Content))
            return new(false, 0, 0);

        IReadOnlyList<string> background = await _graph.GetBackgroundFactsAsync(20, cancellationToken);
        MemoryExtractionResponse response = await _extractor.ExtractAsync(
            new MemoryExtractionRequest(sourceMessage.Content, recentConversation, background),
            cancellationToken);
        if (!TryParseStrictExtraction(response.Json, out MemoryExtraction? extraction, out string? reason))
        {
            _diagnostics?.Record("extraction_rejected", sourceMessage.Id, new Dictionary<string, object?>
            {
                ["provider"] = response.Provider,
                ["model"] = response.Model,
                ["reason"] = reason,
                ["fallback_reason"] = response.FallbackReason
            });
            return new(true, 0, 0, reason, 1, response.Provider, response.Model);
        }

        int episodicWrites = 0;
        int rejectedCandidates = 0;
        List<string> rejectionReasons = [];
        foreach (EpisodicMemoryCandidate candidate in extraction.Episodic)
        {
            // Strict durable events first, then any first-person statement (v4 decay absorbs noise).
            if (!MemoryCanonicalizer.TryNormalizeEpisodicForGraph(candidate, sourceMessage.Content, out EpisodicMemoryCandidate normalized))
            {
                rejectedCandidates++;
                rejectionReasons.Add("episodic_memory_is_not_a_first_person_statement");
                _diagnostics?.Record("candidate_rejected", sourceMessage.Id, new Dictionary<string, object?>
                {
                    ["provider"] = response.Provider,
                    ["model"] = response.Model,
                    ["kind"] = "episodic",
                    ["reason"] = "episodic_memory_is_not_a_first_person_statement"
                });
                continue;
            }
            if (await IngestGraphAsync(
                    graph => graph.IngestEpisodicAsync(normalized, sourceMessage.Id, sourceMessage.CreatedAt, _perspective, cancellationToken),
                    sourceMessage.Id))
                episodicWrites++;
        }

        int semanticWrites = 0;
        foreach (SemanticMemoryCandidate candidate in extraction.Semantic)
        {
            if (!MemoryCanonicalizer.TryNormalize(
                    candidate,
                    sourceMessage.Content,
                    recentConversation,
                    out SemanticMemoryCandidate? normalized,
                    out string normalizationReason))
            {
                rejectedCandidates++;
                rejectionReasons.Add(normalizationReason);
                _diagnostics?.Record("candidate_rejected", sourceMessage.Id, new Dictionary<string, object?>
                {
                    ["provider"] = response.Provider,
                    ["model"] = response.Model,
                    ["predicate"] = candidate.Predicate,
                    ["object"] = candidate.Object,
                    ["reason"] = normalizationReason
                });
                continue;
            }
            if (await IngestGraphAsync(
                    graph => graph.IngestSemanticAsync(normalized, sourceMessage.Id, sourceMessage.CreatedAt, cancellationToken),
                    sourceMessage.Id))
                semanticWrites++;
        }
        string? rejection = rejectionReasons.Count == 0 ? null : string.Join(';', rejectionReasons.Distinct());
        _diagnostics?.Record("extraction_complete", sourceMessage.Id, new Dictionary<string, object?>
        {
            ["provider"] = response.Provider,
            ["model"] = response.Model,
            ["fallback_reason"] = response.FallbackReason,
            ["episodic_candidates"] = extraction.Episodic.Count,
            ["semantic_candidates"] = extraction.Semantic.Count,
            ["episodic_writes"] = episodicWrites,
            ["semantic_writes"] = semanticWrites,
            ["rejected_candidates"] = rejectedCandidates,
            ["rejection_reason"] = rejection
        });
        return new(
            true,
            episodicWrites,
            semanticWrites,
            rejection,
            rejectedCandidates,
            response.Provider,
            response.Model);
    }

    /// <summary>Writes an accepted candidate into the memory graph (reconciled); returns false on failure.</summary>
    private async Task<bool> IngestGraphAsync(Func<V4.MemoryGraphStore, Task<V4.MemoryReconcileOutcome>> ingest, Guid sourceMessageId)
    {
        try
        {
            await ingest(_graph!);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _diagnostics?.Record("v4_ingest_failed", sourceMessageId, new Dictionary<string, object?> { ["message"] = ex.Message });
            return false;
        }
    }

    private static bool IsImportantEvent(string text)
        => MemoryCanonicalizer.LooksLikeMemoryBearing(text, []);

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
                version.ValueKind != JsonValueKind.Number || version.GetInt32() is not (1 or 2) ||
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
                string normalizedKey = string.Empty;
                string status = "active";
                if (version.GetInt32() == 2 &&
                    (!TryReadString(item, "normalized_key", 180, out normalizedKey) ||
                     !TryReadString(item, "status", 20, out status)))
                {
                    reason = "semantic memory did not match schema v2";
                    return false;
                }
                semanticCandidates.Add(new(subject, predicate, @object, confidence, importance, normalizedKey, status));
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
    public Task<MemoryExtractionResponse> ExtractAsync(
        MemoryExtractionRequest request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        List<object> episodic = [];
        List<object> semantic = [];
        string text = request.UserText.Trim();

        if (!LooksLikeQuestionOnly(text))
        {
            AddProject(text, semantic);
            AddName(text, semantic);
            AddPatternFacts(text, semantic, "preferred_drink", ["我平时特别喜欢喝", "我特别喜欢喝", "我平时喜欢喝", "我比较喜欢喝", "我很喜欢喝", "我喜欢喝", "我爱喝"]);
            AddPatternFacts(text, semantic, "disliked_drink", ["我不太喜欢喝", "我不喜欢喝", "不太喜欢", "我讨厌喝"]);
            AddPatternFacts(text, semantic, "preferred_food", ["我平时特别喜欢吃", "我特别喜欢吃", "我平时喜欢吃", "我比较喜欢吃", "我很喜欢吃", "我喜欢吃", "我爱吃"]);
            AddPatternFacts(text, semantic, "disliked_food", ["我不太喜欢吃", "我不喜欢吃", "我讨厌吃"]);
            AddPatternFacts(text, semantic, "preferred_software", ["我喜欢使用", "我喜欢用", "我平时用"]);
            AddPatternFacts(text, semantic, "location", ["我现在住在", "我住在", "我来自"]);
            AddPatternFacts(text, semantic, "occupation", ["我的职业是", "我的工作是", "我从事"]);
            AddPatternFacts(text, semantic, "birthday", ["我的生日是", "我生日是"]);
            AddPatternFacts(text, semantic, "hobby", ["我的爱好是", "我业余喜欢"]);
            AddPatternFacts(text, semantic, "goal", ["我的目标是", "我接下来的目标是", "我计划"]);
            AddGeneralPreference(text, semantic);
        }
        AddContextualAnswer(text, request.RecentConversation, semantic);

        if ((text.Contains("终于", StringComparison.Ordinal) ||
             text.Contains("完成了", StringComparison.Ordinal) ||
             text.Contains("解决了", StringComparison.Ordinal)) &&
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

        string json = JsonSerializer.Serialize(new { schema_version = 2, episodic, semantic });
        return Task.FromResult(new MemoryExtractionResponse(json, "local_rule_fallback", "rules-zh-v2"));
    }

    private static void AddProject(string text, List<object> semantic)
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
            string project = ReadClause(text, prefix.Length).TrimStart('一', '个', '的', '项', '目', '：', ':', ' ');
            if (project.Length is >= 3 and <= 300)
                AddSemantic(semantic, "current_project", project, 0.95, 0.9);
            return;
        }
    }

    private static void AddName(string text, List<object> semantic)
    {
        if (!text.StartsWith("我叫", StringComparison.Ordinal) || text.Length is <= 2 or > 40)
            return;
        string name = ReadClause(text, 2);
        if (name.Length is > 0 and <= 30)
            AddSemantic(semantic, "name", name, 0.95, 0.8);
    }

    private static void AddPatternFacts(
        string text,
        List<object> semantic,
        string predicate,
        IReadOnlyList<string> markers)
    {
        foreach (string marker in markers)
        {
            int start = text.IndexOf(marker, StringComparison.Ordinal);
            if (start < 0)
                continue;
            string value = ReadClause(text, start + marker.Length);
            if (value.Length is >= 1 and <= 200 && !ContainsQuestionPlaceholder(value))
                AddSemantic(semantic, predicate, value, 0.94, 0.76);
            return;
        }
    }

    private static void AddGeneralPreference(string text, List<object> semantic)
    {
        if (semantic.Count > 0)
            return;
        (string Marker, string Predicate)[] markers =
        [
            ("我比较喜欢", "preference"),
            ("我很喜欢", "preference"),
            ("我喜欢", "preference"),
            ("我不喜欢", "dislike"),
            ("我讨厌", "dislike")
        ];
        foreach ((string marker, string predicate) in markers)
        {
            if (!text.StartsWith(marker, StringComparison.Ordinal))
                continue;
            string value = ReadClause(text, marker.Length);
            if (value.Length is >= 1 and <= 200 && !ContainsQuestionPlaceholder(value))
                AddSemantic(semantic, predicate, value, 0.9, 0.7);
            return;
        }
    }

    private static void AddContextualAnswer(
        string text,
        IReadOnlyList<string> recentConversation,
        List<object> semantic)
    {
        if (semantic.Count > 0 || text.Length is < 1 or > 48 || text.Contains('？') || text.Contains('?'))
            return;

        (string Predicate, string[] Markers)[] slots =
        [
            ("preferred_drink", ["喜欢喝", "什么饮料", "喝什么", "喝冰的", "喝热的", "冰的还是", "热的还是"]),
            ("disliked_drink", ["不喜欢喝", "不喝什么", "讨厌什么饮料"]),
            ("preferred_food", ["喜欢吃", "什么食物", "吃什么"]),
            ("disliked_food", ["不喜欢吃", "不吃什么", "讨厌什么食物"]),
            ("preferred_software", ["喜欢用什么", "常用软件", "什么编辑器"]),
            ("name", ["怎么称呼", "叫什么", "名字"]),
            ("location", ["住在哪里", "哪里人", "来自哪里"]),
            ("occupation", ["什么工作", "什么职业", "做什么的"]),
            ("birthday", ["生日"]),
            ("hobby", ["爱好", "兴趣", "平时喜欢做什么"]),
            ("goal", ["目标", "计划"])
        ];

        int currentIndex = -1;
        for (int index = recentConversation.Count - 1; index >= 0; index--)
        {
            if (recentConversation[index].StartsWith("user:", StringComparison.OrdinalIgnoreCase) &&
                recentConversation[index].Contains(text, StringComparison.Ordinal))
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
            return;
        foreach ((string predicate, string[] markers) in slots)
        {
            if (!markers.Any(marker => context.Contains(marker, StringComparison.Ordinal)))
                continue;
            AddSemantic(semantic, predicate, text, 0.82, 0.68);
            return;
        }
    }

    private static void AddSemantic(
        List<object> semantic,
        string predicate,
        string value,
        double confidence,
        double importance)
    {
        semantic.Add(new
        {
            subject = "user",
            predicate,
            @object = TrimPunctuation(value),
            confidence,
            importance,
            normalized_key = $"user|{predicate}",
            status = "active"
        });
    }

    private static string ReadClause(string text, int start)
    {
        int end = text.Length;
        foreach (char separator in new[] { '，', ',', '。', '！', '？', '!', '?', '；', ';' })
        {
            int candidate = text.IndexOf(separator, start);
            if (candidate >= 0 && candidate < end)
                end = candidate;
        }
        return TrimPunctuation(text[start..end]);
    }

    private static bool LooksLikeQuestionOnly(string text) =>
        (text.Contains('？') || text.Contains('?') || ContainsQuestionPlaceholder(text)) &&
        !MemoryCanonicalizer.LooksLikeMemoryBearing(text, []);

    private static bool ContainsQuestionPlaceholder(string value) =>
        value.Contains("什么", StringComparison.Ordinal) ||
        value.Contains("谁", StringComparison.Ordinal) ||
        value.Contains("怎么", StringComparison.Ordinal) ||
        value.EndsWith("吗", StringComparison.Ordinal) ||
        value.EndsWith("呢", StringComparison.Ordinal);

    private static string TrimPunctuation(string value)
    {
        string result = value.Trim().TrimEnd('。', '！', '？', '!', '?', '，', ',', '；', ';');
        while (result.EndsWith("吗", StringComparison.Ordinal) || result.EndsWith("嘛", StringComparison.Ordinal) || result.EndsWith("呢", StringComparison.Ordinal))
            result = result[..^1].TrimEnd();
        return result;
    }
}
