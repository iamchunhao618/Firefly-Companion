using Firefly.Companion.Memory;
using Firefly.Companion.Relationship;
using System;
using System.Collections.Generic;

namespace Firefly.Companion.Events;

internal static class CompanionEventTypes
{
    public const string Milestone = "milestone";
    public const string MemoryCallback = "memory_callback";
    public const string Absence = "absence";
    public const string Preset = "preset";
}

internal static class CompanionEventStatuses
{
    public const string Generated = "generated";
    public const string Pending = "pending";
    public const string Sent = "sent";
    public const string Ignored = "ignored";
    public const string Expired = "expired";
}

internal sealed record EventCandidate(
    string Type,
    int Priority,
    string TriggerReason,
    string PayloadJson,
    string DedupKey,
    DateTimeOffset CreatedAt,
    double DispatchProbability = 1,
    DateTimeOffset? ScheduledFor = null);

internal sealed record CompanionEventRecord(
    string Id,
    string Type,
    int Priority,
    string Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? ScheduledFor,
    string TriggerReason,
    string PayloadJson,
    string DedupKey,
    string? DeliveredContent,
    DateTimeOffset? HandledAt,
    string? RejectionReason)
{
    public string TypeLabel => Type switch
    {
        CompanionEventTypes.Milestone => "里程碑",
        CompanionEventTypes.MemoryCallback => "记忆回顾",
        CompanionEventTypes.Absence => "重新问候",
        CompanionEventTypes.Preset => "预设互动",
        _ => Type
    };

    public string StatusLabel => Status switch
    {
        CompanionEventStatuses.Generated => "已生成",
        CompanionEventStatuses.Pending => "待发送",
        CompanionEventStatuses.Sent => "已发送",
        CompanionEventStatuses.Ignored => "已忽略",
        CompanionEventStatuses.Expired => "已过期",
        _ => Status
    };

    public string CreatedText => CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    public string DisplayContent => string.IsNullOrWhiteSpace(DeliveredContent) ? TriggerReason : DeliveredContent;
}

internal sealed record EventEvaluationContext(
    DateTimeOffset Now,
    RelationshipState Relationship,
    IReadOnlyList<MemoryEventCandidate> Memories,
    bool IsPetVisible,
    bool IsSessionBusy);

internal sealed record CompanionEventContextData(
    RelationshipState Relationship,
    IReadOnlyList<MemoryEventCandidate> Memories);

internal sealed record EventPolicySettings(
    bool Enabled,
    int MaxEventsPerDay,
    double MinimumIntervalHours,
    TimeOnly QuietHoursStart,
    TimeOnly QuietHoursEnd,
    double MemoryCallbackProbability,
    double AbsenceProbability)
{
    public static EventPolicySettings Default { get; } = new(
        true, 2, 8, new TimeOnly(23, 0), new TimeOnly(8, 0), 0.35, 0.18);

    public EventPolicySettings Normalize() => this with
    {
        MaxEventsPerDay = Math.Clamp(MaxEventsPerDay, 0, 12),
        MinimumIntervalHours = Math.Clamp(MinimumIntervalHours, 0.25, 168),
        MemoryCallbackProbability = Math.Clamp(MemoryCallbackProbability, 0, 1),
        AbsenceProbability = Math.Clamp(AbsenceProbability, 0, 1)
    };
}

internal sealed record EventPolicyDecision(bool Allowed, string Reason)
{
    public static EventPolicyDecision Allow(string reason = "策略允许") => new(true, reason);
    public static EventPolicyDecision Reject(string reason) => new(false, reason);
}

internal sealed record EventDiagnosticEntry(
    DateTimeOffset Timestamp,
    string CandidateType,
    string DedupKey,
    bool Accepted,
    string Reason)
{
    public string DisplayText =>
        $"{Timestamp.ToLocalTime():MM-dd HH:mm:ss} · {(Accepted ? "允许" : "拒绝")} · {CandidateType}\n{Reason}\n{DedupKey}";
}

internal sealed record EventEngineSnapshot(
    DateTimeOffset Timestamp,
    DateTimeOffset? LastCheckAt,
    DateTimeOffset? NextCheckAt,
    IReadOnlyList<EventDiagnosticEntry> Diagnostics);

internal sealed record ProactiveCompositionResult(bool Composed, string Content, string Reason)
{
    public static ProactiveCompositionResult Busy { get; } = new(false, string.Empty, "普通对话或视觉请求正在进行");
}

internal sealed record CompanionInteractionCompleted(
    Guid SourceMessageId,
    string UserText,
    DateTimeOffset CompletedAt,
    IReadOnlyList<RelationshipEvent> RelationshipEvents);
