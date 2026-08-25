using System;
using System.Collections.Generic;
using System.Linq;

namespace Firefly.Companion.Relationship;

internal static class RelationshipEventKinds
{
    public const string DailyInteraction = "daily_interaction";
    public const string LongConversation = "long_conversation";
    public const string MilestoneShared = "milestone_shared";
    public const string TechnicalDiscussion = "technical_discussion";
    public const string PersonalSharing = "personal_sharing";
    public const string PlayfulInteraction = "playful_interaction";
}

internal sealed record RelationshipEvent(
    string Kind,
    string Label,
    DateTimeOffset OccurredAt,
    double FamiliarityDelta,
    double TrustDelta,
    double ComfortDelta,
    double PlayfulnessDelta,
    double AttachmentDelta);

internal sealed record RelationshipState(
    double Familiarity,
    double Trust,
    double Comfort,
    double Playfulness,
    double Attachment,
    int InteractionCount,
    int ActiveDays,
    DateTimeOffset? LastInteractionAt,
    DateTimeOffset LastDecayAt,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<RelationshipEvent> RecentEvents)
{
    public static RelationshipState CreateNew(DateTimeOffset now) => new(
        Familiarity: 0.06,
        Trust: 0.04,
        Comfort: 0.06,
        Playfulness: 0.04,
        Attachment: 0.02,
        InteractionCount: 0,
        ActiveDays: 0,
        LastInteractionAt: null,
        LastDecayAt: now,
        CreatedAt: now,
        UpdatedAt: now,
        RecentEvents: Array.Empty<RelationshipEvent>());

    public RelationshipState Normalize() => this with
    {
        Familiarity = Clamp(Familiarity),
        Trust = Clamp(Trust),
        Comfort = Clamp(Comfort),
        Playfulness = Clamp(Playfulness),
        Attachment = Math.Clamp(Attachment, 0, 0.75),
        InteractionCount = Math.Max(0, InteractionCount),
        ActiveDays = Math.Max(0, ActiveDays),
        RecentEvents = RecentEvents
            .OrderByDescending(item => item.OccurredAt)
            .Take(12)
            .ToArray()
    };

    private static double Clamp(double value) => Math.Clamp(value, 0, 0.9);
}

internal sealed record RelationshipUpdateResult(
    RelationshipState State,
    IReadOnlyList<RelationshipEvent> Events);
