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
    public const string Replied = "replied";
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
        _ => Firefly.Companion.Proactive.InitiativeIntents.Label(Type)
    };

    public string StatusLabel => Status switch
    {
        CompanionEventStatuses.Generated => "已生成",
        CompanionEventStatuses.Pending => "待发送",
        CompanionEventStatuses.Sent => "已发送",
        CompanionEventStatuses.Ignored => "已忽略",
        CompanionEventStatuses.Expired => "已过期",
        CompanionEventStatuses.Replied => "已回应",
        _ => Status
    };

    public string CreatedText => CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    public string DisplayContent => string.IsNullOrWhiteSpace(DeliveredContent) ? TriggerReason : DeliveredContent;
}

internal sealed record CompanionInteractionCompleted(
    Guid SourceMessageId,
    string UserText,
    DateTimeOffset CompletedAt,
    IReadOnlyList<RelationshipEvent> RelationshipEvents);
