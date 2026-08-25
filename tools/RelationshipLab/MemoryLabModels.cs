using System;
using System.Collections.Generic;

namespace Firefly.RelationshipLab;

/// <summary>
/// A presentation-safe view of a row in Firefly's memory tables.  This is
/// deliberately separate from the runtime retrieval model so the Lab can
/// evolve without coupling the companion UI to a debug tool.
/// </summary>
internal sealed record MemoryLabItem(
    string Id,
    string Kind,
    string Content,
    string? Subject,
    string? Predicate,
    string? Object,
    string? NormalizedKey,
    string Status,
    string? SupersededBy,
    int Version,
    double Confidence,
    double Importance,
    string? Emotion,
    IReadOnlyList<string> Tags,
    Guid SourceMessageId,
    string? SourceRole,
    string? SourceContent,
    string EmbeddingModel,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset LastAccessedAt)
{
    public bool IsSemantic => Kind == "semantic";
    public bool IsCurrent => !IsSemantic || Status == "active";
    public string KindLabel => IsSemantic ? "认识" : "事件";
    public string StatusLabel => IsSemantic
        ? (Status == "active" ? "当前有效" : "已被覆盖")
        : "长期事件";
    public string ConfidenceText => IsSemantic ? Confidence.ToString("P0") : "—";
    public string ImportanceText => Importance.ToString("P0");
    public string UpdatedText => UpdatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    public string DisplayText => IsSemantic
        ? $"用户{Firefly.Companion.Memory.MemoryCanonicalizer.DisplayPredicate(Predicate ?? string.Empty)} {Object}"
        : Content;
    public string RuntimeRetrievalContent => IsSemantic
        ? $"用户 {Firefly.Companion.Memory.MemoryCanonicalizer.DisplayPredicate(Predicate ?? string.Empty)} {Object}"
        : Content;
    public string SourceDisplay => string.IsNullOrWhiteSpace(SourceContent)
        ? "原始对话已不可用（旧数据或手动移除）"
        : $"{(SourceRole == "assistant" ? "流萤" : "用户")}：{SourceContent}";
}

internal sealed record MemoryLabSummary(
    int CurrentFacts,
    int HistoricalFacts,
    int EpisodicEvents,
    IReadOnlyList<MemoryLabItem> CurrentUnderstanding);

internal sealed record MemoryLabEdit(
    string Kind,
    string Subject,
    string Predicate,
    string Object,
    string Content,
    double Confidence,
    double Importance,
    string Emotion,
    IReadOnlyList<string> Tags);

internal sealed record MemoryReorganizeReport(
    int KeysNormalized,
    int ActiveConflictsResolved);

internal sealed record MemoryRecallDiagnostic(
    DateTimeOffset Timestamp,
    string Query,
    string Content,
    double Semantic,
    double Lexical,
    double Entity,
    double Importance,
    double Score,
    bool IsSelectedMemory)
{
    public string DisplayText =>
        $"{Timestamp.ToLocalTime():MM-dd HH:mm} · 问题：{Query}\n" +
        $"{Content}\n" +
        $"得分 {Score:F3} ＝ 语义 {Semantic:F3} · 词面 {Lexical:F3} · 槽位 {Entity:F3} · 重要度 {Importance:F3}";
}
